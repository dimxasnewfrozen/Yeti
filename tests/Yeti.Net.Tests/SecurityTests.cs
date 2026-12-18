using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using LiteNetLib;
using Microsoft.Extensions.Logging;

namespace Yeti.Net.Tests;

/// <summary>Shared setup for the connect-token and encrypted-session tests (D-024).</summary>
internal static class Sec
{
    public const string Generic = NetServer.InvalidTokenReason;

    /// <summary>A clock shifted from the system clock, to issue expired or future tokens.</summary>
    public sealed class Shifted(TimeSpan by) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + by;
    }

    public static int FreePort()
    {
        using var u = new UdpClient(0);
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    public sealed record Server(App App, NetServer S, NetSecurityKey Key, string Address, LogCapture Log);

    /// <summary>A token server in <paramref name="net"/> on a fixed free port, logging into a capture.</summary>
    public static Server Start(NetHarness net, NetSecurityKey? key = null, string? publicAddress = null,
        Func<NetServerConfig, NetServerConfig>? extra = null, Action<App>? build = null)
    {
        key ??= NetSecurityKey.Generate();
        var port = FreePort();
        var address = $"127.0.0.1:{port}";
        var log = new LogCapture();
        var app = net.Server(a => { Proto.Build(a); build?.Invoke(a); }, c =>
        {
            c = c with { Port = port, Security = NetSecurity.Tokens(key, publicAddress ?? address) };
            return extra != null ? extra(c) : c;
        }, logging: log.Configure);
        return new Server(app, app.Resources.Get<NetServer>(), key, address, log);
    }

    public static ConnectToken Token(NetSecurityKey key, string address, ulong user = 42, TimeProvider? time = null,
        string[]? addresses = null, string gameId = NetHarness.GameId, int protocol = 1, int lifetimeSeconds = 30) =>
        new ConnectTokenIssuer(key, time).Create(user, "hello"u8, addresses ?? [address], TimeSpan.FromSeconds(lifetimeSeconds), gameId, protocol);

    public static (App App, NetClient C) Connect(NetHarness net, ConnectToken token, Func<NetClientConfig, NetClientConfig>? config = null)
    {
        var app = net.Client(null, Proto.Build, config);
        var c = app.Resources.Get<NetClient>();
        c.Connect(token);
        return (app, c);
    }

    public static void WaitConnected(NetHarness net, NetServer s, NetClient c, string what = "connected") =>
        net.WaitFor(() => c.State == NetClientState.Connected && s.IsConnected(c.ConnectionId), what, 10);

    /// <summary>Connects with <paramref name="token"/> and checks the generic rejection on the client and the precise reason in the log.</summary>
    public static NetClient Rejected(NetHarness net, Server server, ConnectToken token, string logged)
    {
        var (_, c) = Connect(net, token);
        net.WaitFor(() => c.State == NetClientState.Disconnected, "rejection: " + logged, 10);
        Assert.Equal(DisconnectCause.Rejected, c.DisconnectCause);
        Assert.Equal(Generic, c.DisconnectReason);
        net.WaitFor(() => server.Log.Has("Rejected", logged), "log line: " + logged, 2);
        return c;
    }

    public static SecureLayer Layer(NetEndpoint e)
    {
        var transport = Internals.Field(e, "_net")!;
        return (SecureLayer)transport.GetType().GetProperty("Secure", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(transport)!;
    }

    /// <summary>The token's request form, as the server's validator sees it: header, sealed length, sealed part, address index.</summary>
    public static byte[] Request(ConnectToken token, byte addressIndex = 0)
    {
        var bytes = new byte[token.Header.Length + 2 + token.Sealed.Length + 1];
        token.Header.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(token.Header.Length), (ushort)token.Sealed.Length);
        token.Sealed.CopyTo(bytes, token.Header.Length + 2);
        bytes[^1] = addressIndex;
        return bytes;
    }
}

/// <summary>Collects formatted log lines (servers in these tests log into one).</summary>
internal sealed class LogCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyCollection<string> Lines => _lines;

    public void Configure(ILoggingBuilder b)
    {
        b.ClearProviders();
        b.SetMinimumLevel(LogLevel.Information);
        b.AddProvider(this);
    }

    public bool Has(string a, string b) => _lines.Any(l => l.Contains(a, StringComparison.Ordinal) && l.Contains(b, StringComparison.Ordinal));

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose() { }

    private sealed class Logger(LogCapture owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner._lines.Enqueue($"{logLevel}: {formatter(state, exception)}");
    }
}

public class SecureConnectionTests
{
    [Fact]
    public void Valid_token_connects_and_GetUser_returns_the_identity()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 1234));
        Sec.WaitConnected(net, srv.S, c);
        var user = srv.S.GetUser(c.ConnectionId);
        Assert.Equal(1234UL, user.UserId);
        Assert.Equal("hello"u8.ToArray(), user.UserData.ToArray());
        Assert.Equal(1, Sec.Layer(srv.S).SessionCount);
        Assert.Equal(0UL, srv.S.GetUser(new ConnectionId(999)).UserId); // unknown connection: default
        Assert.True(srv.Log.Has("Connect tokens required", srv.Address));
        Assert.False(srv.Log.Has("SECURITY IS OFF", ""));
    }

    [Fact]
    public void Plain_server_warns_loudly_at_startup()
    {
        using var net = new NetHarness();
        var log = new LogCapture();
        net.Server(Proto.Build, logging: log.Configure);
        // At Error level, so a typical Warning threshold can't filter it away.
        Assert.Contains(log.Lines, l => l.StartsWith("Error:", StringComparison.Ordinal) && l.Contains("SECURITY IS OFF") && l.Contains("unauthenticated and unencrypted"));
    }

    [Fact]
    public void Token_within_clock_skew_is_accepted()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, time: new Sec.Shifted(TimeSpan.FromSeconds(5))));
        Sec.WaitConnected(net, srv.S, c);
    }

    [Fact]
    public void Forged_token_is_rejected()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        Sec.Rejected(net, srv, Sec.Token(NetSecurityKey.Generate(), srv.Address), "failed authentication");
        Assert.Equal(0, srv.S.ConnectionCount);
        Assert.Equal(0, Sec.Layer(srv.S).SessionCount); // a rejection leaves no session behind
    }

    [Fact]
    public void Expired_token_is_rejected()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        Sec.Rejected(net, srv, Sec.Token(srv.Key, srv.Address, time: new Sec.Shifted(TimeSpan.FromMinutes(-2))), "expired");
    }

    [Fact]
    public void Token_created_too_far_in_the_future_is_rejected()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        Sec.Rejected(net, srv, Sec.Token(srv.Key, srv.Address, time: new Sec.Shifted(TimeSpan.FromMinutes(2))), "in the future");
    }

    [Fact]
    public void Replayed_token_is_rejected_while_connected_and_after_disconnect()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var token = Sec.Token(srv.Key, srv.Address);
        var (_, c1) = Sec.Connect(net, token);
        Sec.WaitConnected(net, srv.S, c1, "first use");

        Sec.Rejected(net, srv, ConnectToken.FromBytes(token.ToBytes()), "already used");
        Assert.Equal(1, srv.S.ConnectionCount);
        Assert.Equal(NetClientState.Connected, c1.State);

        c1.Disconnect();
        net.WaitFor(() => srv.S.ConnectionCount == 0, "first connection gone");
        Sec.Rejected(net, srv, token, "already used");
        Assert.Equal(0, srv.S.ConnectionCount);

        // The same client object refuses to reuse its token (it would otherwise fall back to another server).
        Assert.Throws<InvalidOperationException>(() => c1.Connect(token));
        Assert.Equal(NetClientState.Disconnected, c1.State);
    }

    [Fact]
    public void Token_for_another_server_address_is_rejected()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net, publicAddress: "game.example.com:7777");
        Sec.Rejected(net, srv, Sec.Token(srv.Key, $"127.0.0.1:{srv.S.Port}"), "isn't issued for this server");
    }

    public static TheoryData<string> TamperSpots => ["header-nonce", "header-address", "sealed", "tag"];

    [Theory]
    [MemberData(nameof(TamperSpots))]
    public void A_flipped_byte_anywhere_in_the_token_is_rejected(string spot)
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var token = Sec.Token(srv.Key, srv.Address);
        var bytes = token.ToBytes();
        var at = spot switch
        {
            "header-nonce" => 1 + 8 + 8 + 8 + 3,          // the AEAD nonce, in the public header
            "header-address" => token.Header.Length - 1,  // the last character of the server address (associated data)
            "sealed" => bytes.Length - ConnectToken.TagSize - 5,
            _ => bytes.Length - 1,                        // the tag
        };
        // For the address, flip the low bit of its last digit so it still parses.
        bytes[at] ^= spot == "header-address" ? (byte)0x01 : (byte)0x40;
        var tampered = ConnectToken.FromBytes(bytes);
        if (spot == "header-address")
        {
            // The client would now target another port, so check the seal at the validator the server runs.
            using var v = new TokenValidator(NetSecurity.Tokens(srv.Key, tampered.ServerAddresses[0]), NetHarness.GameId, 1);
            Assert.Contains("failed authentication", v.Validate(Sec.Request(tampered), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out var g));
            Assert.Null(g);
            return;
        }
        Sec.Rejected(net, srv, tampered, "failed authentication");
    }

    [Fact]
    public void Token_for_another_game_or_protocol_is_refused_by_client_and_server()
    {
        var key = NetSecurityKey.Generate();
        using var net = new NetHarness();
        var app = net.Client(null, Proto.Build);
        var c = app.Resources.Get<NetClient>();
        Assert.Throws<ArgumentException>(() => c.Connect(Sec.Token(key, "127.0.0.1:7777", gameId: "other.game")));
        Assert.Throws<ArgumentException>(() => c.Connect(Sec.Token(key, "127.0.0.1:7777", protocol: 2)));
        Assert.Equal(NetClientState.Disconnected, c.State);

        // A hostile client could skip that check; the server's validator catches it (the handshake game id check
        // usually rejects such a client first, with its own reason).
        using var v = new TokenValidator(NetSecurity.Tokens(key, "127.0.0.1:7777"), NetHarness.GameId, 1);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.Contains("another game id", v.Validate(Sec.Request(Sec.Token(key, "127.0.0.1:7777", gameId: "other.game")), now, out _));
        Assert.Contains("another game id", v.Validate(Sec.Request(Sec.Token(key, "127.0.0.1:7777", protocol: 2)), now, out _));
        Assert.Null(v.Validate(Sec.Request(Sec.Token(key, "127.0.0.1:7777")), now, out var grant));
        Assert.Equal(42UL, grant!.UserId);
    }

    [Fact]
    public void Plain_client_against_token_server_and_token_client_against_plain_server_get_clear_reasons()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var plain = net.Client(srv.App, Proto.Build).Resources.Get<NetClient>();
        net.WaitFor(() => plain.State == NetClientState.Disconnected, "plain rejected", 10);
        Assert.Equal(DisconnectCause.Rejected, plain.DisconnectCause);
        Assert.Contains("requires a connect token", plain.DisconnectReason);

        var open = net.Server(Proto.Build);
        var port = open.Resources.Get<NetServer>().Port;
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, $"127.0.0.1:{port}"));
        net.WaitFor(() => c.State == NetClientState.Disconnected, "token client rejected by plain server", 10);
        Assert.Equal(DisconnectCause.Rejected, c.DisconnectCause);
        Assert.Contains("doesn't use connect tokens", c.DisconnectReason);
    }

    [Fact]
    public void One_client_switches_between_plain_and_token_connections()
    {
        using var net = new NetHarness();
        var open = net.Server(Proto.Build);
        var srv = Sec.Start(net);
        var c = net.Client(null, Proto.Build).Resources.Get<NetClient>();
        for (var round = 0; round < 2; round++)
        {
            c.Connect("127.0.0.1", open.Resources.Get<NetServer>().Port);
            net.WaitFor(() => c.State == NetClientState.Connected, "plain", 10);
            c.Disconnect();
            net.Frames(2);
            c.Connect(Sec.Token(srv.Key, srv.Address, user: 5));
            Sec.WaitConnected(net, srv.S, c, "token");
            Assert.Equal(5UL, srv.S.GetUser(c.ConnectionId).UserId);
            c.Disconnect();
            net.Frames(2);
        }
    }

    [Fact]
    public void Polite_disconnects_get_through_the_encrypted_session_both_ways()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address));
        Sec.WaitConnected(net, srv.S, c);
        c.Disconnect();
        net.WaitFor(() => srv.S.ConnectionCount == 0, "server saw the disconnect quickly", 2);

        var (_, c2) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address));
        Sec.WaitConnected(net, srv.S, c2);
        srv.S.Disconnect(c2.ConnectionId, "bye now");
        net.WaitFor(() => c2.State == NetClientState.Disconnected, "kicked", 5);
        Assert.Equal("bye now", c2.DisconnectReason);
    }

    [Fact]
    public void Duplicate_user_KickOld_replaces_the_old_connection()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (_, a) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 9));
        Sec.WaitConnected(net, srv.S, a, "a");
        var (_, b) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 9));
        net.WaitFor(() => b.State == NetClientState.Connected && a.State == NetClientState.Disconnected, "b replaces a", 10);
        Assert.Equal("Signed in from another connection.", a.DisconnectReason);
        Assert.Equal(1, srv.S.ConnectionCount);
        Assert.Equal(9UL, srv.S.GetUser(b.ConnectionId).UserId);
    }

    [Fact]
    public void Duplicate_user_RejectNew_keeps_the_old_connection()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net, extra: c => c with { DuplicateUserPolicy = DuplicateUserPolicy.RejectNew });
        var (_, a) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 9));
        Sec.WaitConnected(net, srv.S, a, "a");
        var (_, b) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 9));
        net.WaitFor(() => b.State == NetClientState.Disconnected, "b rejected", 10);
        Assert.Equal("This account is already connected.", b.DisconnectReason);
        net.Frames(10);
        Assert.Equal(NetClientState.Connected, a.State);

        // Once a leaves, the user may connect again.
        a.Disconnect();
        net.WaitFor(() => srv.S.ConnectionCount == 0, "a gone");
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 9));
        Sec.WaitConnected(net, srv.S, c, "c");
    }

    [Fact]
    public void User_id_zero_reconnecting_keeps_counts_and_events_consistent()
    {
        // User id 0 means anonymous (NetSecurity.None): the issuer refuses it and a server rejects a token carrying it.
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectTokenIssuer(NetSecurityKey.Generate())
            .Create(0, default, ["127.0.0.1:7777"], TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
        using var net = new NetHarness();
        EventLog? events = null;
        var srv = Sec.Start(net, extra: c => c with { MaxClients = 1 }, build: a => events = EventLog.Attach(a));
        var zero = new ConnectTokenIssuer(srv.Key).Issue(0, default, [srv.Address], TimeSpan.FromSeconds(30), NetHarness.GameId, 1);
        Sec.Rejected(net, srv, zero, "user id 0");
        Assert.Equal(0, srv.S.ConnectionCount);

        // A user reconnecting: tracked by its token grant, so the old connection is counted out exactly once.
        var (_, a) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 1));
        Sec.WaitConnected(net, srv.S, a, "a");
        var aId = a.ConnectionId;
        a.Disconnect();
        net.WaitFor(() => srv.S.ConnectionCount == 0, "a gone");
        var (_, b) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 1));
        Sec.WaitConnected(net, srv.S, b, "b");
        net.Frames(5);
        Assert.Equal(1, events!.Disconnected.Count(e => e.Connection == aId));

        // MaxClients = 1 and b is connected: another user must be turned away.
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, user: 7));
        net.WaitFor(() => c.State != NetClientState.Connecting, "c decided", 10);
        Assert.Equal(NetClientState.Disconnected, c.State);
        Assert.Contains("full", c.DisconnectReason);
    }

    [Fact]
    public void Token_falls_back_to_the_next_server_after_a_rejection_or_a_dead_address()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var plain = net.Server(Proto.Build); // rejects token clients at once
        var rejecting = $"127.0.0.1:{plain.Resources.Get<NetServer>().Port}";
        var dead = $"127.0.0.1:{Sec.FreePort()}";
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address, addresses: [rejecting, dead, srv.Address]),
            cfg => cfg with { DisconnectTimeout = 1.5 });
        Sec.WaitConnected(net, srv.S, c, "third server");
        Assert.Equal(1, srv.S.ConnectionCount);
    }

    [Fact]
    public void A_token_accepted_once_never_opens_a_second_session_with_the_same_keys()
    {
        using var net = new NetHarness();
        var key = NetSecurityKey.Generate();
        var a = Sec.Start(net, key);
        var b = Sec.Start(net, key);
        var token = Sec.Token(key, a.Address, addresses: [a.Address, b.Address]);
        var (_, c) = Sec.Connect(net, token);
        Sec.WaitConnected(net, a.S, c, "first session on A");
        net.Frames(10); // sealed traffic from sequence 0
        c.Disconnect();
        net.WaitFor(() => a.S.ConnectionCount == 0, "A saw the disconnect");

        // The client refuses the spent token (it would otherwise fall back to B after A rejects the replay).
        Assert.Throws<InvalidOperationException>(() => c.Connect(token));
        Assert.Throws<InvalidOperationException>(() => c.Connect(ConnectToken.FromBytes(token.ToBytes())));
        Assert.Equal(0, b.S.ConnectionCount);

        // A copy elsewhere (what forwarding the captured request to B amounts to): A rejects the replay and B, with
        // its own replay cache, accepts. Its session keys are derived for B's address, though, so nothing is sealed
        // twice under one key and nonce.
        var (_, copy) = Sec.Connect(net, ConnectToken.FromBytes(token.ToBytes()));
        Sec.WaitConnected(net, b.S, copy, "the copy on B");
        Assert.Equal(0, a.S.ConnectionCount);

        byte[] Derived(byte[] tokenKey, byte direction, string address) => SessionKeys.Derive(tokenKey, direction, SessionKeys.Canonical(address));
        var serverEp = (IPEndPoint)Internals.Peer(copy);
        var salt = Sec.Layer(b.S).SaltOf((IPEndPoint)Internals.Peer(b.S, copy.ConnectionId))!; // B's salt for this session
        Assert.Equal(SessionKeys.SaltSize, salt.Length);
        var packet = new byte[64];
        int offset = 0, length = 8;
        Sec.Layer(copy).ProcessOutBoundPacket(ref serverEp, ref packet, ref offset, ref length);
        var captured = packet[..length];
        bool Opens(byte[] c2s, byte[] s2c, byte[]? withSalt = null)
        {
            withSalt ??= salt;
            using var probe = new ProbeLayer(SessionKeys.Salt(c2s, SessionKeys.ClientToServer, withSalt), SessionKeys.Salt(s2c, SessionKeys.ServerToClient, withSalt), withSalt);
            return probe.Open(captured);
        }
        Assert.True(Opens(Derived(token.ClientToServerKey, SessionKeys.ClientToServer, b.Address), Derived(token.ServerToClientKey, SessionKeys.ServerToClient, b.Address)));
        // The server's salt is part of the keys: the per-server keys with another salt don't open it.
        Assert.False(Opens(Derived(token.ClientToServerKey, SessionKeys.ClientToServer, b.Address), Derived(token.ServerToClientKey, SessionKeys.ServerToClient, b.Address),
            SessionKeys.NewSalt()));
        Assert.False(Opens(token.ClientToServerKey, token.ServerToClientKey)); // never the token's own keys
        Assert.False(Opens(Derived(token.ClientToServerKey, SessionKeys.ClientToServer, a.Address), Derived(token.ServerToClientKey, SessionKeys.ServerToClient, a.Address)));
        Assert.NotEqual(Derived(token.ServerToClientKey, SessionKeys.ServerToClient, a.Address), Derived(token.ServerToClientKey, SessionKeys.ServerToClient, b.Address));
        // Canonical: case and surrounding spaces don't change the keys.
        Assert.Equal(Derived(token.ClientToServerKey, 0, "Game.Example.COM:7777"), Derived(token.ClientToServerKey, 0, " game.example.com:7777 "));
    }

    /// <summary>A server-side session layer with chosen keys, to test which keys a captured client packet opens with.</summary>
    private sealed class ProbeLayer : IDisposable
    {
        private readonly SecureLayer _layer = new(isServer: true, 0);
        private readonly IPEndPoint _ep = new(IPAddress.Loopback, 1);

        public ProbeLayer(byte[] c2s, byte[] s2c, byte[] salt) => _layer.SetSession(_ep, new NetSessionKeys(c2s, s2c, salt));

        public bool Open(byte[] packet)
        {
            var bytes = (byte[])packet.Clone();
            var ep = _ep;
            var n = bytes.Length;
            _layer.ProcessInboundPacket(ref ep, ref bytes, ref n);
            return n == packet.Length - SecureLayer.Overhead;
        }

        public void Dispose() => _layer.Clear();
    }

    [Fact]
    public void Tokens_living_longer_than_MaxTokenLifetime_are_rejected_and_not_issued()
    {
        var key = NetSecurityKey.Generate();
        var issuer = new ConnectTokenIssuer(key);
        string[] at = ["127.0.0.1:7777"];
        ConnectToken Token(TimeSpan lifetime) => issuer.Issue(1, default, at, lifetime, NetHarness.GameId, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => issuer.Create(1, default, at, ConnectTokenIssuer.MaxLifetime + TimeSpan.FromSeconds(1), NetHarness.GameId, 1));
        issuer.Create(1, default, at, ConnectTokenIssuer.MaxLifetime, NetHarness.GameId, 1);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var security = NetSecurity.Tokens(key, at);
        Assert.Equal(TimeSpan.FromMinutes(5), security.MaxTokenLifetime);
        using (var v = new TokenValidator(security, NetHarness.GameId, 1))
        {
            Assert.Null(v.Validate(Sec.Request(Token(TimeSpan.FromMinutes(5))), now, out _));
            Assert.Contains("exceeds MaxTokenLifetime", v.Validate(Sec.Request(Token(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1))), now, out _));
            Assert.Contains("exceeds MaxTokenLifetime", v.Validate(Sec.Request(Token(TimeSpan.FromDays(365))), now, out _));
        }
        using (var v = new TokenValidator(security.WithMaxTokenLifetime(TimeSpan.FromSeconds(30)), NetHarness.GameId, 1))
        {
            Assert.Null(v.Validate(Sec.Request(Token(TimeSpan.FromSeconds(30))), now, out _));
            Assert.Contains("exceeds MaxTokenLifetime", v.Validate(Sec.Request(Token(TimeSpan.FromSeconds(31))), now, out _));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => security.WithMaxTokenLifetime(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => security.WithMaxTokenLifetime(ConnectTokenIssuer.MaxLifetime + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Server_warns_when_the_replay_cache_evicts_unexpired_tokens()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var validator = (TokenValidator)Internals.Field(srv.S, "_tokens")!;
        var replay = (ReplayCache)Internals.Field(validator, "_replay")!;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (ulong i = 1; i <= TokenValidator.ReplayCapacity; i++) replay.Add(i, now + 60, now);
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address));
        Sec.WaitConnected(net, srv.S, c);
        Assert.Equal(1, validator.ReplayEvictions);
        Assert.True(srv.Log.Has("Warning:", "replay cache is full"));
    }
}

public class SecureSessionTests
{
    [Fact]
    public void Captured_packets_replayed_flipped_or_injected_are_dropped_and_the_session_survives()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (app, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address));
        Sec.WaitConnected(net, srv.S, c);
        var clientLayer = Sec.Layer(c);
        var serverLayer = Sec.Layer(srv.S);
        var serverEp = (IPEndPoint)Internals.Peer(c);
        var clientEp = (IPEndPoint)Internals.Peer(srv.S, c.ConnectionId);

        // "Capture" a sealed packet: seal an Unreliable packet with the client's session, as it would go on the wire.
        var packet = new byte[64];
        packet[0] = 0; // Unreliable
        packet[1] = 0xAB;
        int offset = 0, length = 8;
        clientLayer.ProcessOutBoundPacket(ref serverEp, ref packet, ref offset, ref length);
        Assert.Equal(8 + SecureLayer.Overhead, length);
        Assert.Equal(SecureLayer.Marker, packet[0]);
        var captured = packet[..length];

        int Deliver(byte[] bytes, IPEndPoint from)
        {
            var copy = (byte[])bytes.Clone();
            var ep = from;
            var n = copy.Length;
            serverLayer.ProcessInboundPacket(ref ep, ref copy, ref n);
            return n;
        }

        var dropped = serverLayer.Dropped;
        Assert.Equal(8, Deliver(captured, clientEp)); // the first delivery opens
        Assert.Equal(0, Deliver(captured, clientEp)); // a replay doesn't
        for (var i = 1; i < captured.Length; i++)     // nor does any single-bit flip (sequence, ciphertext or tag)
        {
            var flipped = (byte[])captured.Clone();
            flipped[i] ^= 0x10;
            Assert.Equal(0, Deliver(flipped, clientEp));
        }
        Assert.Equal(dropped + captured.Length, serverLayer.Dropped);

        // A plain packet other than a connect request is dropped before LiteNetLib sees it.
        Assert.Equal(0, Deliver([0, 1, 2, 3], clientEp));
        Assert.Equal(0, Deliver([8, 0, 0, 0, 0, 0, 0, 0, 0], clientEp)); // a plain Disconnect
        dropped += 2;

        // The captured packet sent from another socket (no session there) is dropped too, on the real socket path.
        using (var raw = new UdpClient(0))
            raw.Send(captured, captured.Length, new IPEndPoint(IPAddress.Loopback, serverEp.Port));
        net.WaitFor(() => serverLayer.Dropped == dropped + captured.Length + 1, "injected packet dropped", 2);

        // The real session is unaffected.
        var e = srv.App.World.CreateEntity(new Health { Value = 3 });
        e.AddTag<Replicated>();
        net.WaitFor(() => Proto.TryGet<Health>(app, e, out var h) && h.Value == 3, "still replicating");
        net.Frames(30);
        Assert.Equal(NetClientState.Connected, c.State);
        Assert.Equal(dropped + captured.Length + 1, serverLayer.Dropped);
    }

    [Fact]
    public void Old_sequences_outside_the_replay_window_are_dropped()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address));
        Sec.WaitConnected(net, srv.S, c);
        var clientLayer = Sec.Layer(c);
        var serverLayer = Sec.Layer(srv.S);
        var serverEp = (IPEndPoint)Internals.Peer(c);
        var clientEp = (IPEndPoint)Internals.Peer(srv.S, c.ConnectionId);

        byte[] Seal()
        {
            var packet = new byte[64];
            int offset = 0, length = 4;
            clientLayer.ProcessOutBoundPacket(ref serverEp, ref packet, ref offset, ref length);
            return packet[..length];
        }

        int Deliver(byte[] bytes)
        {
            var copy = (byte[])bytes.Clone();
            var ep = clientEp;
            var n = copy.Length;
            serverLayer.ProcessInboundPacket(ref ep, ref copy, ref n);
            return n;
        }

        var old = Seal();
        var held = new List<byte[]>();
        for (var i = 0; i < 300; i++) held.Add(Seal());
        Assert.Equal(4, Deliver(held[^1]));      // the newest moves the window
        Assert.Equal(4, Deliver(held[^100]));    // out of order but inside the window: fine, once
        Assert.Equal(0, Deliver(held[^100]));
        Assert.Equal(0, Deliver(old));           // more than 256 behind
    }

    [Fact]
    public void Replication_messages_and_a_near_max_fragmented_message_work_through_encryption()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (app, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address));
        Sec.WaitConnected(net, srv.S, c);

        var e = srv.App.World.CreateEntity(new Health { Value = 7, Name = "enc" });
        e.AddTag<Replicated>();
        net.WaitFor(() => Proto.TryGet<Health>(app, e, out var h) && h.Value == 7, "replicated through encryption");
        for (var i = 0; i < 50; i++)
        {
            e.Get<Health>().Value = i;
            net.Frame();
        }
        net.WaitFor(() => Proto.TryGet<Health>(app, e, out var h) && h.Value == 49, "updates");

        c.Send(new Bump { A = 5 }, Delivery.ReliableOrdered);
        var got = 0;
        net.WaitFor(() => (got += srv.S.Received<Bump>().Length) > 0, "message c->s");

        // Fragments are sealed one by one; the fragment cap allows for the layer's overhead.
        var big = new string('x', NetLimits.DefaultMaxReliableMessageBytes - 64);
        srv.S.Send(c.ConnectionId, new Chat { Text = big }, Delivery.ReliableOrdered);
        var received = false;
        net.WaitFor(() =>
        {
            foreach (var m in c.Received<Chat>()) received |= m.Message.Text == big;
            return received;
        }, "fragmented message s->c", 10);
        c.Send(new Chat { Text = big }, Delivery.ReliableOrdered);
        received = false;
        net.WaitFor(() =>
        {
            foreach (var m in srv.S.Received<Chat>()) received |= m.Message.Text == big;
            return received;
        }, "fragmented message c->s", 10);

        Assert.Equal(0, Sec.Layer(srv.S).Dropped);
        Assert.Equal(0, Sec.Layer(c).Dropped);
        Assert.Equal(NetClientState.Connected, c.State);
    }

    [Fact]
    public void A_spoofed_connect_request_from_a_connected_address_does_not_kick_it()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (_, victim) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address));
        Sec.WaitConnected(net, srv.S, victim, "victim");
        var target = new IPEndPoint(IPAddress.Loopback, srv.S.Port);
        var request = ForgedConnectRequest(target);

        // The crafted request is well-formed: from a fresh socket, the server rejects it on its token.
        var other = net.Client(null, Proto.Build).Resources.Get<NetClient>();
        other.Connect("127.0.0.1", Sec.FreePort()); // just to open its socket
        net.Frames(2);
        SendRaw(Internals.Manager(other), request, target);
        net.WaitFor(() => srv.Log.Has("Rejected", "failed authentication"), "crafted request reached validation", 2);

        // Sent from the victim's own endpoint (what a spoofer does), it must not end the victim's session.
        SendRaw(Internals.Manager(victim), ForgedConnectRequest(target), target);
        net.Frames(60);
        Assert.Equal(NetClientState.Connected, victim.State);
        Assert.True(srv.S.IsConnected(victim.ConnectionId));
    }

    /// <summary>A LiteNetLib ConnectRequest packet carrying a Yeti handshake with a forged token.</summary>
    private static byte[] ForgedConnectRequest(IPEndPoint target)
    {
        var asm = typeof(LiteNetManager).Assembly;
        var protocolId = (int)asm.GetType("LiteNetLib.NetConstants")!.GetField("ProtocolId", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
        var headerSize = (int)asm.GetType("LiteNetLib.NetConnectRequestPacket")!.GetField("HeaderSize", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;

        var probe = new App(new AppConfig { Name = "probe", ConfigureLogging = NetHarness.Quiet });
        probe.AddPlugin(new NetClientPlugin(new NetClientConfig { GameId = NetHarness.GameId }));
        Proto.Build(probe);
        var endpoint = probe.Resources.Get<NetClient>();
        var forged = Sec.Token(NetSecurityKey.Generate(), $"127.0.0.1:{target.Port}");
        var buffer = new ByteBuffer();
        new Handshake(NetHarness.GameId, 1, 60, Internals.ProtocolHash(endpoint), endpoint.ProtocolCount).Write(buffer, forged);
        var data = buffer.Span.ToArray();

        var address = target.Serialize();
        var bytes = new byte[headerSize + address.Size + data.Length];
        bytes[0] = 6; // PacketProperty.ConnectRequest
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), protocolId);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(5), DateTime.UtcNow.Ticks + TimeSpan.TicksPerSecond); // newer than the victim's
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(13), 777);
        bytes[headerSize - 1] = (byte)address.Size;
        for (var i = 0; i < address.Size; i++) bytes[headerSize + i] = address[i];
        data.CopyTo(bytes, headerSize + address.Size);
        return bytes;
    }

    private static void SendRaw(LiteNetManager manager, byte[] bytes, IPEndPoint to)
    {
        var send = typeof(LiteNetManager).GetMethod("SendRaw", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            [typeof(byte[]), typeof(int), typeof(int), typeof(IPEndPoint)])!;
        send.Invoke(manager, [bytes, 0, bytes.Length, to]);
    }
}

public class TokenFormatTests
{
    private static readonly NetSecurityKey Key = NetSecurityKey.Generate();

    [Fact]
    public void Issuer_rejects_oversized_user_data_and_bad_arguments()
    {
        var issuer = new ConnectTokenIssuer(Key);
        string[] one = ["127.0.0.1:7777"];
        Assert.Throws<ArgumentException>(() => issuer.Create(1, new byte[ConnectTokenIssuer.MaxUserDataBytes + 1], one, TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
        issuer.Create(1, new byte[ConnectTokenIssuer.MaxUserDataBytes], one, TimeSpan.FromSeconds(30), NetHarness.GameId, 1);
        Assert.Throws<ArgumentException>(() => issuer.Create(1, default, [], TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
        Assert.Throws<ArgumentException>(() => issuer.Create(1, default, Enumerable.Repeat("127.0.0.1:7777", 9).ToArray(), TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
        Assert.Throws<ArgumentException>(() => issuer.Create(1, default, ["no-port"], TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
        Assert.Throws<ArgumentException>(() => issuer.Create(1, default, [new string('a', 300) + ":1"], TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => issuer.Create(1, default, one, TimeSpan.Zero, NetHarness.GameId, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => issuer.Create(0, default, one, TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
        // Too large for the unfragmented connect packet.
        var longNames = Enumerable.Range(0, 8).Select(i => new string('h', 200) + $"{i}:7777").ToArray();
        Assert.Throws<ArgumentException>(() => issuer.Create(1, new byte[256], longNames, TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
    }

    [Fact]
    public void Token_round_trips_and_never_shows_its_keys()
    {
        var t = Sec.Token(Key, "127.0.0.1:7777");
        var back = ConnectToken.FromBase64(t.ToBase64());
        Assert.Equal(t.ToBytes(), back.ToBytes());
        Assert.Equal(t.ExpiresAt, back.ExpiresAt);
        Assert.Equal(["127.0.0.1:7777"], back.ServerAddresses);
        var text = t.ToString();
        Assert.DoesNotContain(Convert.ToBase64String(t.ClientToServerKey), text);
        Assert.DoesNotContain("Key", text);
        Assert.DoesNotContain(Convert.ToBase64String(t.ClientToServerKey), Convert.ToBase64String(Sec.Request(t)));
    }

    [Fact]
    public void Malformed_token_bytes_throw_only_FormatException()
    {
        var bytes = Sec.Token(Key, "127.0.0.1:7777").ToBytes();
        for (var n = 0; n < bytes.Length; n++)
            Assert.Throws<FormatException>(() => ConnectToken.FromBytes(bytes.AsSpan(0, n)));
        Assert.Throws<FormatException>(() => ConnectToken.FromBytes([.. bytes, 0]));
        Assert.Throws<FormatException>(() => ConnectToken.FromBase64("not base64!"));
        var random = new Random(1);
        for (var i = 0; i < 2000; i++)
        {
            var junk = new byte[random.Next(0, 1200)];
            random.NextBytes(junk);
            try { ConnectToken.FromBytes(junk); }
            catch (FormatException) { }
        }
    }

    [Fact]
    public void Token_with_an_out_of_range_time_throws_FormatException()
    {
        var bytes = Sec.Token(Key, "127.0.0.1:7777").ToBytes();
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1 + 8 + 8), long.MaxValue); // expiry
        Assert.Throws<FormatException>(() => ConnectToken.FromBytes(bytes));
    }

    [Fact]
    public void Validator_never_throws_and_stays_bounded_on_malformed_or_huge_requests()
    {
        using var v = new TokenValidator(NetSecurity.Tokens(Key, "127.0.0.1:7777"), NetHarness.GameId, 1);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var valid = Sec.Request(Sec.Token(Key, "127.0.0.1:7777", addresses: ["127.0.0.1:7777", "10.0.0.1:1"]));

        string? Check(byte[] request)
        {
            v.Validate(request, now, out _); // warm: the first exception of a kind initializes its stack-trace machinery
            // The least of a few calls: a one-off runtime cost on this thread (tiered recompilation or OSR kicking in
            // mid-call under load, exception-dispatch setup) shows once; an allocation the request causes shows every time.
            string? reason = null;
            TokenGrant? grant = null;
            var allocated = long.MaxValue;
            for (var i = 0; i < 3; i++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                reason = v.Validate(request, now, out grant);
                allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            if (reason != null)
            {
                Assert.Null(grant);
                Assert.True(allocated < 2048, $"a rejection allocated {allocated} B for a {request.Length} B request ({reason})");
            }
            return reason;
        }

        // Every truncation and extension.
        for (var n = 0; n < valid.Length; n++) Assert.NotNull(Check(valid[..n]));
        Assert.NotNull(Check([.. valid, 0]));
        // Every single-byte flip.
        for (var i = 0; i < valid.Length; i++)
        {
            var copy = (byte[])valid.Clone();
            copy[i] ^= 0x80;
            Assert.NotNull(Check(copy));
        }
        // Hostile lengths: address count 0/255, address length 255, sealed length 65535, huge junk.
        var header = 1 + 8 + 8 + 8 + ConnectToken.NonceSize;
        foreach (var count in new byte[] { 0, 9, 255 })
        {
            var copy = (byte[])valid.Clone();
            copy[header] = count;
            Assert.NotNull(Check(copy));
        }
        var longAddress = (byte[])valid.Clone();
        longAddress[header + 1] = 255;
        Assert.NotNull(Check(longAddress));
        var hugeSealed = new byte[valid.Length + 70000];
        valid.CopyTo(hugeSealed, 0);
        Assert.NotNull(Check(hugeSealed));
        var sealedLength = (byte[])valid.Clone(); // the sealed-length field claims 65535 bytes
        BinaryPrimitives.WriteUInt16LittleEndian(sealedLength.AsSpan(valid.Length - Sec.Token(Key, "127.0.0.1:7777").Sealed.Length - 3), ushort.MaxValue);
        Assert.NotNull(Check(sealedLength));
        var random = new Random(7);
        for (var i = 0; i < 3000; i++)
        {
            var junk = new byte[random.Next(0, 2000)];
            random.NextBytes(junk);
            if (junk.Length > 0) junk[0] = ConnectToken.FormatVersion;
            Assert.NotNull(Check(junk));
        }
        // And the untouched request still validates (nothing above was consumed).
        Assert.Null(v.Validate(valid, now, out var ok));
        Assert.NotNull(ok);
    }

    [Fact]
    public void Handshake_parser_never_throws_on_junk()
    {
        var random = new Random(3);
        for (var i = 0; i < 5000; i++)
        {
            var junk = new byte[random.Next(0, 600)];
            random.NextBytes(junk);
            if (junk.Length >= 6 && i % 2 == 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(junk, Wire.Magic);
                BinaryPrimitives.WriteUInt16LittleEndian(junk.AsSpan(4), Wire.Version);
            }
            Handshake.TryRead(junk, out _, out _);
        }
    }

    [Fact]
    public void Replay_cache_is_bounded_and_evicts_the_oldest()
    {
        var cache = new ReplayCache(3);
        cache.Add(1, 1000, 0);
        cache.Add(2, 1000, 0);
        cache.Add(3, 1000, 0);
        cache.Add(4, 1000, 0);
        Assert.Equal(3, cache.Count);
        Assert.Equal(1, cache.Evictions);
        Assert.False(cache.Contains(1, 0));
        Assert.True(cache.Contains(2, 0) && cache.Contains(3, 0) && cache.Contains(4, 0));
        cache.Add(4, 1000, 0); // already there: no eviction
        Assert.Equal(1, cache.Evictions);

        var big = new ReplayCache(4);
        for (ulong i = 0; i < 100; i++) big.Add(i, 1000, 0);
        Assert.Equal(4, big.Count);
        Assert.Equal(96, big.Evictions);
        Assert.True(big.Contains(99, 0));
        Assert.False(big.Contains(0, 0));
        Assert.False(big.Contains(99, 1000)); // expired entries are purged
        Assert.Equal(0, big.Count);
    }

    [Fact]
    public void Connect_rate_limit_allows_a_burst_then_five_a_second_per_ip_in_a_bounded_lru_table()
    {
        var l = new ConnectRateLimiter(2);
        var a = new EndpointKey(0, 1, 0);
        var b = new EndpointKey(0, 2, 0);
        var c = new EndpointKey(0, 3, 0);
        for (var i = 0; i < 10; i++) Assert.True(l.Allow(a, 0));
        Assert.False(l.Allow(a, 0));
        Assert.False(l.Allow(a, 0.1));  // half a request refilled
        Assert.True(l.Allow(a, 0.2));   // one
        Assert.False(l.Allow(a, 0.2));
        Assert.True(l.Allow(b, 0.2));   // other IPs have their own bucket
        Assert.False(l.Allow(a, 0.2));  // touches a: b is now the least recently seen
        Assert.True(l.Allow(c, 0.2));   // the table is full: b is evicted, not a
        Assert.Equal(2, l.Count);
        Assert.Equal(1, l.Evictions);
        Assert.False(l.Allow(a, 0.2));  // a kept its empty bucket
        for (ulong i = 10; i < 1000; i++) l.Allow(new EndpointKey(0, i, 0), 1);
        Assert.Equal(2, l.Count);
    }

    [Fact]
    public void Replay_cache_keeps_ids_until_expiry_without_evicting()
    {
        var cache = new ReplayCache(4);
        cache.Add(1, 10, 0);
        cache.Add(2, 20, 0);
        Assert.True(cache.Contains(1, 9));
        Assert.False(cache.Contains(1, 10));
        Assert.True(cache.Contains(2, 10));
        for (ulong i = 10; i < 14; i++) cache.Add(i, 100, 30); // 1 and 2 expired: purged, not evicted
        Assert.Equal(0, cache.Evictions);
        Assert.Equal(4, cache.Count);
    }
}

public class NetSecurityKeyTests
{
    [Fact]
    public void Key_round_trips_base64_and_is_redacted()
    {
        var key = NetSecurityKey.Generate();
        Assert.Equal("NetSecurityKey(redacted)", key.ToString());
        Assert.Equal($"{key}", key.ToString());
        Assert.Equal(key.ToBase64(), NetSecurityKey.FromBase64(key.ToBase64()).ToBase64());
        Assert.Equal(key.ToBase64(), NetSecurityKey.FromBase64("  " + key.ToBase64() + "\n").ToBase64());
        Assert.NotEqual(key.ToBase64(), NetSecurityKey.Generate().ToBase64());
        Assert.DoesNotContain(key.ToBase64(), NetSecurity.Tokens(key, "127.0.0.1:7777").ToString());
    }

    [Fact]
    public void Bad_keys_throw_FormatException_without_echoing_the_input()
    {
        var shortKey = Convert.ToBase64String(new byte[16]);
        var e1 = Assert.Throws<FormatException>(() => NetSecurityKey.FromBase64(shortKey));
        Assert.DoesNotContain(shortKey, e1.Message);
        var e2 = Assert.Throws<FormatException>(() => NetSecurityKey.FromBase64("secret-but-not-base64!"));
        Assert.DoesNotContain("secret-but-not-base64", e2.Message);
        Assert.Throws<FormatException>(() => NetSecurityKey.Load("env:YETI_TEST_DOES_NOT_EXIST_" + Guid.NewGuid().ToString("N")));
        Assert.Throws<FormatException>(() => NetSecurityKey.Load("file:" + Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void Load_reads_env_and_file_sources_and_plain_base64()
    {
        var key = NetSecurityKey.Generate();
        var name = "YETI_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, key.ToBase64());
        try
        {
            Assert.Equal(key.ToBase64(), NetSecurityKey.Load("env:" + name).ToBase64());
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        var path = Path.Combine(Path.GetTempPath(), "yeti-test-key-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, key.ToBase64() + Environment.NewLine); // Docker secrets often end with a newline
        try
        {
            Assert.Equal(key.ToBase64(), NetSecurityKey.Load("file:" + path).ToBase64());
        }
        finally
        {
            File.Delete(path);
        }

        Assert.Equal(key.ToBase64(), NetSecurityKey.Load(key.ToBase64()).ToBase64());
    }
}

public class SecureAllocationTests
{
    [Fact]
    public void Encrypted_steady_state_allocates_nothing_per_frame()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        for (var i = 0; i < 300; i++)
        {
            var e = srv.App.World.CreateEntity(new Yeti.Transforms.Transform2D(new System.Numerics.Vector2(i, i)), new Health { Value = i, Name = "static " + i });
            e.AddTag<Replicated>();
        }
        var (app, c) = Sec.Connect(net, new ConnectTokenIssuer(srv.Key).Create(1, default, [srv.Address], TimeSpan.FromSeconds(30), NetHarness.GameId, 1));
        net.WaitFor(() => c.IsServerTickSynced && Proto.All<Health>(app.World).Count == 300, "mirrors", 10);
        for (var i = 0; i < 150; i++) net.MeasuredFrame();
        // A per-frame allocation shows in every window. A rare one-off (LiteNetLib's packet pool missing once, which
        // the plain AllocationTests also hit) shows in one, so a later clean on-time window passes.
        string? failure = null;
        for (var window = 0; window < 5; window++)
        {
            long s = 0, cl = 0;
            var hitched = false;
            var frames = new List<string>();
            for (var i = 0; i < 120; i++)
            {
                var bytes = net.MeasuredFrame();
                s += bytes[0];
                cl += bytes[1];
                if (bytes[0] + bytes[1] > 0) frames.Add($"#{window * 120 + i}: {bytes[0]}/{bytes[1]} B");
                hitched |= net.LastFrameHitched;
            }
            if (hitched) continue; // a late frame may legitimately do catch-up work; measure an on-time window
            if (s == 0 && cl == 0)
            {
                Assert.Equal(0, Sec.Layer(srv.S).Dropped);
                return;
            }
            failure = $"allocated over 120 on-time frames: server {s} B, client {cl} B ({string.Join(", ", frames)})";
        }
        Assert.True(failure == null, failure);
        Assert.Skip("The machine was too busy for an on-time 120-frame window.");
    }
}

