using System.Security.Cryptography;
using System.Text;
using Yeti.Net;

namespace LoginService;

/// <summary>A demo user: a plain-text password (a real service stores salted hashes) and the game's user id.</summary>
public sealed record DemoUser(string Password, ulong UserId);

/// <summary>What the service issues tokens for: the game servers' identity and addresses, and the demo users.</summary>
public sealed record LoginSettings
{
    /// <summary>The game id the servers check (<c>NetServerConfig.GameId</c>).</summary>
    public required string GameId { get; init; }
    /// <summary>The protocol version the servers check (<c>NetServerConfig.ProtocolVersion</c>).</summary>
    public int ProtocolVersion { get; init; } = 1;
    /// <summary>How long an issued token stays valid. Short: a token is used once, right after login.</summary>
    public TimeSpan TokenLifetime { get; init; } = TimeSpan.FromSeconds(45);
    /// <summary>The game server addresses a token is valid for, as <c>host:port</c>.</summary>
    public required IReadOnlyList<string> Servers { get; init; }
    /// <summary>The demo users, by user name (matched ignoring case).</summary>
    public required IReadOnlyDictionary<string, DemoUser> Users { get; init; }

    /// <summary>Reads the <c>Login</c> configuration section.</summary>
    /// <exception cref="InvalidOperationException">GameId or Servers is missing.</exception>
    public static LoginSettings From(IConfiguration login) => new()
    {
        GameId = login["GameId"] ?? throw new InvalidOperationException("Login:GameId is not configured."),
        ProtocolVersion = login.GetValue("ProtocolVersion", 1),
        TokenLifetime = TimeSpan.FromSeconds(login.GetValue("TokenLifetimeSeconds", 45)),
        Servers = login.GetSection("Servers").Get<string[]>() is { Length: > 0 } s ? s
            : throw new InvalidOperationException("Login:Servers lists no game servers."),
        Users = login.GetSection("Users").GetChildren().ToDictionary(
            u => u.Key,
            u => new DemoUser(u["Password"] ?? "", u.GetValue<ulong>("UserId")),
            StringComparer.OrdinalIgnoreCase),
    };
}

/// <summary>The body of a successful <c>POST /token</c>.</summary>
public sealed record TokenResponse(string Token, DateTimeOffset ExpiresAt, IReadOnlyList<string> Servers);

/// <summary>
/// The login logic behind <c>POST /token</c>, without HTTP: checks a username and password and issues a connect token
/// (D-024) for the configured game servers, with the username as the token's user data.
/// </summary>
public sealed class TokenService
{
    private readonly LoginSettings _settings;
    private readonly ConnectTokenIssuer _issuer;
    private readonly Dictionary<string, DemoUser> _users;

    // An unknown user is checked against a dummy password, the same way as a known one, so the response time doesn't
    // reveal which usernames exist. Comparing SHA-256 digests keeps the comparison fixed-length (FixedTimeEquals
    // returns early on a length mismatch).
    private readonly byte[] _dummyPassword = SHA256.HashData(RandomNumberGenerator.GetBytes(32));

    /// <param name="key">The network key the game servers use.</param>
    /// <param name="settings">Game id, protocol, lifetime, servers and users.</param>
    /// <param name="time">The clock for token times; the system clock by default.</param>
    public TokenService(NetSecurityKey key, LoginSettings settings, TimeProvider? time = null)
    {
        _settings = settings;
        _issuer = new ConnectTokenIssuer(key, time);
        _users = new Dictionary<string, DemoUser>(settings.Users, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The settings the service was created with.</summary>
    public LoginSettings Settings => _settings;

    /// <summary>A token for valid credentials; null for an unknown user or a wrong password.</summary>
    public TokenResponse? Login(string? username, string? password) => Login(username, password, out _);

    /// <summary>As <see cref="Login(string?, string?)"/>, also giving the user id the token was issued to (0 if none).</summary>
    public TokenResponse? Login(string? username, string? password, out ulong userId)
    {
        userId = 0;
        var known = _users.TryGetValue(username ?? "", out var user);
        var expected = known ? SHA256.HashData(Encoding.UTF8.GetBytes(user!.Password)) : _dummyPassword;
        var match = CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(password ?? "")), expected);
        if (!(known & match)) return null;
        userId = user!.UserId;
        // User data travels sealed to the game server (NetServer.GetUser): here, the display name.
        var token = _issuer.Create(user!.UserId, Encoding.UTF8.GetBytes(username!), _settings.Servers, _settings.TokenLifetime,
            _settings.GameId, _settings.ProtocolVersion);
        return new TokenResponse(token.ToBase64(), token.ExpiresAt, token.ServerAddresses);
    }
}
