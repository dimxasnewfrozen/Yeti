using System.Security.Cryptography;
using System.Text;
using Yeti.Net;

// A demo login service (D-024). Players sign in here over HTTPS; the game servers never see credentials. On success
// it returns a connect token: single-use, valid for about 45 s, for the configured game servers, and sealed with the
// network key that only this service and the game servers know.
//
//   POST /token  {"username":"demo","password":"demo"}  ->  {"token":"<base64>","expiresAt":"...","servers":[...]}
//
// The key comes from configuration key YETI_NET_KEY: an environment variable, or user secrets in Development
// (`dotnet user-secrets set YETI_NET_KEY <base64>`). Without one, a development key is generated and saved to
// a file in the temp folder, so a local Bounce.Server can use it with `--key file:<path>` (the path is logged; the
// key never is). Demo users are plain-text in appsettings.json: a real service checks a user database or a
// platform ticket (Steam, Epic, ...) instead.
var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration.GetSection("Login");
var app = builder.Build();

var key = LoadKey(app.Configuration, app.Environment, app.Logger);
var issuer = new ConnectTokenIssuer(key);
var gameId = config["GameId"] ?? throw new InvalidOperationException("Login:GameId is not configured.");
var protocol = config.GetValue("ProtocolVersion", 1);
var lifetime = TimeSpan.FromSeconds(config.GetValue("TokenLifetimeSeconds", 45));
var servers = config.GetSection("Servers").Get<string[]>() is { Length: > 0 } s ? s
    : throw new InvalidOperationException("Login:Servers lists no game servers.");
var users = config.GetSection("Users").GetChildren().ToDictionary(
    u => u.Key,
    u => (Password: u["Password"] ?? "", UserId: u.GetValue<ulong>("UserId")),
    StringComparer.OrdinalIgnoreCase);
app.Logger.LogInformation("Issuing tokens for {GameId} protocol {Protocol}, servers {Servers}, {Users} demo users",
    gameId, protocol, string.Join(", ", servers), users.Count);
if (!app.Environment.IsDevelopment())
    app.Logger.LogWarning("Serve this over HTTPS (a reverse proxy, or Kestrel with a certificate): a connect token carries its session keys.");

app.MapPost("/token", (LoginRequest request) =>
{
    if (string.IsNullOrEmpty(request.Username) || !users.TryGetValue(request.Username, out var user)
        || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Password ?? ""), Encoding.UTF8.GetBytes(user.Password)))
        return Results.Unauthorized();
    // User data travels sealed to the game server (NetServer.GetUser): here, the display name.
    var token = issuer.Create(user.UserId, Encoding.UTF8.GetBytes(request.Username), servers, lifetime, gameId, protocol);
    app.Logger.LogInformation("Issued a token to {User} (id {UserId})", request.Username, user.UserId);
    return Results.Ok(new TokenResponse(token.ToBase64(), token.ExpiresAt, token.ServerAddresses));
});
app.MapGet("/", () => "Yeti login service sample. POST /token {\"username\":\"demo\",\"password\":\"demo\"}");

app.Run();

static NetSecurityKey LoadKey(IConfiguration configuration, IWebHostEnvironment environment, ILogger log)
{
    if (configuration["YETI_NET_KEY"] is { Length: > 0 } configured)
        return NetSecurityKey.FromBase64(configured);
    if (!environment.IsDevelopment())
        throw new InvalidOperationException("Set the network key in YETI_NET_KEY (environment variable or secret store).");
    var path = Path.Combine(Path.GetTempPath(), "yeti-dev-net-key.txt");
    NetSecurityKey key;
    if (File.Exists(path)) key = NetSecurityKey.FromBase64(File.ReadAllText(path));
    else
    {
        key = NetSecurityKey.Generate();
        File.WriteAllText(path, key.ToBase64());
    }
    log.LogWarning("YETI_NET_KEY is not set: using the development key in {Path}. Start game servers with --key file:{Path}.", path, path);
    return key;
}

record LoginRequest(string? Username, string? Password);

record TokenResponse(string Token, DateTimeOffset ExpiresAt, IReadOnlyList<string> Servers);
