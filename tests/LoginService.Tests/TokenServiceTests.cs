using System.Text;
using LoginService;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Net;

namespace LoginService.Tests;

/// <summary>
/// The login service's token logic (<see cref="TokenService"/>), tested without HTTP. Tokens are validated by a real
/// <see cref="NetServer"/> over a <see cref="LoopbackNetwork"/>, stepped frame by frame (no sockets, no sleeps).
/// </summary>
public class TokenServiceTests
{
    private const string GameId = "yeti.login.tests";
    private const int Port = 5100;
    private const string Address = "game.example:5100";

    private sealed class Shifted(TimeSpan by) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + by;
    }

    private static LoginSettings Settings(params string[] servers) => new()
    {
        GameId = GameId,
        ProtocolVersion = 2,
        TokenLifetime = TimeSpan.FromSeconds(45),
        Servers = servers.Length > 0 ? servers : [Address],
        Users = new Dictionary<string, DemoUser>
        {
            ["demo"] = new("demo", 1001),
            ["Zoë"] = new("pässwörd", 1002),
        },
    };

    /// <summary>A token server and a way to connect clients to it, on one loopback network.</summary>
    private sealed class GameServer : IDisposable
    {
        private readonly LoopbackNetwork _network = new();
        private readonly List<App> _apps = new();
        public readonly NetServer S;

        public GameServer(NetSecurityKey key, string address = Address)
        {
            var app = new App(new AppConfig { Name = "server", ConfigureLogging = b => b.ClearProviders() });
            app.AddPlugin(new NetServerPlugin(new NetServerConfig
            {
                GameId = GameId,
                ProtocolVersion = 2,
                Port = Port,
                Security = NetSecurity.Tokens(key, address),
                Transport = _network.CreateTransport,
            }));
            app.Startup();
            _apps.Add(app);
            S = app.Resources.Get<NetServer>();
            Step();
        }

        public NetClient Connect(ConnectToken token)
        {
            var app = new App(new AppConfig { Name = "client", ConfigureLogging = b => b.ClearProviders() });
            app.AddPlugin(new NetClientPlugin(new NetClientConfig { GameId = GameId, ProtocolVersion = 2, Transport = _network.CreateTransport }));
            app.Startup();
            _apps.Add(app);
            var c = app.Resources.Get<NetClient>();
            c.Connect(token);
            for (var i = 0; i < 50 && c.State == NetClientState.Connecting; i++) Step();
            Step();
            return c;
        }

        private void Step()
        {
            foreach (var app in _apps) app.Update(1.0 / 60);
        }

        public void Dispose()
        {
            for (var i = _apps.Count - 1; i >= 0; i--) _apps[i].Shutdown();
        }
    }

    private static ConnectToken Parse(TokenResponse response) => ConnectToken.FromBase64(response.Token);

    [Fact]
    public void Issued_token_connects_and_the_server_sees_the_user()
    {
        var key = NetSecurityKey.Generate();
        var service = new TokenService(key, Settings());
        var response = service.Login("DEMO", "demo", out var userId); // user names are case-insensitive
        Assert.NotNull(response);
        Assert.Equal(1001u, userId);
        Assert.Equal([Address], response.Servers);
        Assert.InRange(response.ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(46));

        using var server = new GameServer(key);
        var c = server.Connect(Parse(response));
        Assert.Equal(NetClientState.Connected, c.State);
        var user = server.S.GetUser(c.ConnectionId);
        Assert.Equal(1001u, user.UserId);
        Assert.Equal("DEMO", Encoding.UTF8.GetString(user.UserData.Span)); // the name as typed
    }

    [Theory]
    [InlineData("demo", "wrong")]
    [InlineData("demo", "")]
    [InlineData("demo", null)]
    [InlineData("nobody", "demo")]
    [InlineData(null, null)]
    [InlineData("", "")]
    public void Wrong_credentials_get_no_token(string? user, string? password)
    {
        var service = new TokenService(NetSecurityKey.Generate(), Settings());
        Assert.Null(service.Login(user, password, out var id));
        Assert.Equal(0u, id);
    }

    [Fact]
    public void Non_ascii_credentials_work()
    {
        var service = new TokenService(NetSecurityKey.Generate(), Settings());
        Assert.NotNull(service.Login("zoë", "pässwörd"));
        Assert.Null(service.Login("zoë", "passwort"));
    }

    [Fact]
    public void Expired_token_is_rejected_by_the_server()
    {
        var key = NetSecurityKey.Generate();
        var service = new TokenService(key, Settings(), new Shifted(TimeSpan.FromSeconds(-60))); // issued a minute ago
        var response = service.Login("demo", "demo")!;
        Assert.True(response.ExpiresAt < DateTimeOffset.UtcNow);
        using var server = new GameServer(key);
        var c = server.Connect(Parse(response));
        Assert.Equal(NetClientState.Disconnected, c.State);
        Assert.Equal(DisconnectCause.Rejected, c.DisconnectCause);
        Assert.Equal("Invalid or expired connect token.", c.DisconnectReason);
    }

    [Fact]
    public void Token_for_another_server_address_is_rejected()
    {
        var key = NetSecurityKey.Generate();
        var service = new TokenService(key, Settings("other.example:5100"));
        using var server = new GameServer(key, address: Address);
        var c = server.Connect(Parse(service.Login("demo", "demo")!));
        Assert.Equal(DisconnectCause.Rejected, c.DisconnectCause);
        Assert.Equal("Invalid or expired connect token.", c.DisconnectReason);
    }

    [Fact]
    public void A_token_connects_once_the_replay_cache_refuses_it_again()
    {
        var key = NetSecurityKey.Generate();
        var service = new TokenService(key, Settings());
        var response = service.Login("demo", "demo")!;
        using var server = new GameServer(key);
        var first = server.Connect(Parse(response));
        Assert.Equal(NetClientState.Connected, first.State);
        var copy = server.Connect(Parse(response)); // another client replaying the same token
        Assert.Equal(DisconnectCause.Rejected, copy.DisconnectCause);
        Assert.Equal(NetClientState.Connected, first.State);

        // A fresh login works; each token is unique.
        var again = service.Login("demo", "demo")!;
        Assert.NotEqual(response.Token, again.Token);
        Assert.Equal(NetClientState.Connected, server.Connect(Parse(again)).State);
    }

    /// <summary>The public header's length in <see cref="ConnectToken.ToBytes"/>: version, game hash, created, expires, nonce, addresses.</summary>
    private static int HeaderLength(byte[] token)
    {
        var pos = 1 + 8 + 8 + 8 + 12;
        var count = token[pos++];
        for (var i = 0; i < count; i++) pos += 1 + token[pos];
        return pos;
    }

    public static TheoryData<string> TamperSpots => ["expiry", "nonce", "address", "sealed", "tag"];

    /// <summary>A byte changed in the public header or the sealed part: the server's AEAD check rejects the token.</summary>
    [Theory]
    [MemberData(nameof(TamperSpots))]
    public void A_tampered_token_is_rejected(string spot)
    {
        var key = NetSecurityKey.Generate();
        var service = new TokenService(key, Settings());
        var token = Parse(service.Login("demo", "demo")!);
        var bytes = token.ToBytes();
        var header = HeaderLength(bytes);
        var at = spot switch
        {
            "expiry" => 1 + 8 + 8,          // version, game hash, created, then expires
            "nonce" => 1 + 8 + 8 + 8 + 3,
            "address" => header - 12,       // the host of "game.example:5100" (the port must still reach the server)
            "sealed" => header + 64 + 2 + 5,
            _ => bytes.Length - 1,           // the tag's last byte
        };
        bytes[at] ^= spot == "address" ? (byte)0x01 : (byte)0x20; // 'e' -> 'd' for the host (0x20 would only change its case)
        var tampered = ConnectToken.FromBytes(bytes);
        using var server = new GameServer(key, address: spot == "address" ? tampered.ServerAddresses[0] : Address);
        var c = server.Connect(tampered);
        Assert.Equal(DisconnectCause.Rejected, c.DisconnectCause);
        Assert.Equal("Invalid or expired connect token.", c.DisconnectReason);
        Assert.Equal(0, server.S.ConnectionCount);
    }

    /// <summary>The client's copy of the session keys isn't sealed: changing it only breaks that client's own session.</summary>
    [Fact]
    public void Changed_client_keys_never_get_a_working_session()
    {
        var key = NetSecurityKey.Generate();
        var service = new TokenService(key, Settings());
        var token = Parse(service.Login("demo", "demo")!);
        var bytes = token.ToBytes();
        bytes[HeaderLength(bytes) + 32 + 1] ^= 1; // the server-to-client key
        using var server = new GameServer(key);
        var c = server.Connect(ConnectToken.FromBytes(bytes));
        Assert.NotEqual(NetClientState.Connected, c.State); // the welcome can't be opened
    }

    [Fact]
    public void Malformed_tokens_never_parse()
    {
        Assert.Throws<FormatException>(() => ConnectToken.FromBase64("not base64!"));
        Assert.Throws<FormatException>(() => ConnectToken.FromBytes(new byte[10]));
        var token = Parse(new TokenService(NetSecurityKey.Generate(), Settings()).Login("demo", "demo")!).ToBytes();
        Assert.Throws<FormatException>(() => ConnectToken.FromBytes(token.AsSpan(0, token.Length - 1)));
        Assert.Throws<FormatException>(() => ConnectToken.FromBytes([.. token, 0]));
    }

    [Fact]
    public void A_token_sealed_with_another_key_is_rejected()
    {
        var service = new TokenService(NetSecurityKey.Generate(), Settings());
        using var server = new GameServer(NetSecurityKey.Generate());
        var c = server.Connect(Parse(service.Login("demo", "demo")!));
        Assert.Equal(DisconnectCause.Rejected, c.DisconnectCause);
    }

    [Fact]
    public void Settings_come_from_the_Login_section_and_bad_ones_fail_early()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Login:GameId"] = GameId,
            ["Login:ProtocolVersion"] = "3",
            ["Login:TokenLifetimeSeconds"] = "30",
            ["Login:Servers:0"] = "a.example:1",
            ["Login:Servers:1"] = "b.example:2",
            ["Login:Users:Demo:Password"] = "pw",
            ["Login:Users:Demo:UserId"] = "7",
        }).Build();
        var s = LoginSettings.From(config.GetSection("Login"));
        Assert.Equal((GameId, 3, TimeSpan.FromSeconds(30)), (s.GameId, s.ProtocolVersion, s.TokenLifetime));
        Assert.Equal(["a.example:1", "b.example:2"], s.Servers);
        Assert.Equal(new DemoUser("pw", 7), s.Users["demo"]);

        var service = new TokenService(NetSecurityKey.Generate(), s);
        var token = Parse(service.Login("demo", "pw")!);
        Assert.Equal(["a.example:1", "b.example:2"], token.ServerAddresses);
        Assert.InRange((token.ExpiresAt - token.CreatedAt).TotalSeconds, 30, 31);

        Assert.Throws<InvalidOperationException>(() => LoginSettings.From(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Login:GameId"] = GameId }).Build().GetSection("Login")));
        Assert.Throws<InvalidOperationException>(() => LoginSettings.From(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Login:Servers:0"] = "a:1" }).Build().GetSection("Login")));
    }

    [Fact]
    public void The_sample_appsettings_load_and_issue_tokens()
    {
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build();
        var s = LoginSettings.From(config.GetSection("Login"));
        var service = new TokenService(NetSecurityKey.Generate(), s);
        Assert.NotNull(service.Login("demo", "demo"));
        Assert.NotNull(service.Login("demo2", "demo2"));
    }
}
