using System.Text;
using LoginService;
using Yeti.Net;

// A demo login service (D-024). Players sign in here over HTTPS; the game servers never see credentials. On success
// it returns a connect token: single-use, valid for about 45 s, for the configured game servers, and sealed with the
// network key that only this service and the game servers know.
//
//   POST /token  {"username":"demo","password":"demo"}  ->  {"token":"<base64>","expiresAt":"...","servers":[...]}
//
// The key comes from configuration key YETI_NET_KEY: an environment variable, or user secrets in Development
// (`dotnet user-secrets set YETI_NET_KEY <base64>`). Without one, a development key is generated and saved under
// the user profile (%APPDATA%\Yeti on Windows, ~/.config/yeti on Linux and macOS), so a local Bounce.Server can use
// it with `--key file:<path>` (the path is logged; the key never is). Demo users are plain-text in appsettings.json:
// a real service checks a user database (with salted password hashes) or a platform ticket (Steam, Epic, ...).
var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration.GetSection("Login");
var app = builder.Build();

var key = LoadKey(app.Configuration, app.Environment, app.Logger);
var service = new TokenService(key, LoginSettings.From(config)); // the login logic, testable without HTTP (TokenService.cs)
var settings = service.Settings;
app.Logger.LogInformation("Issuing tokens for {GameId} protocol {Protocol}, servers {Servers}, {Users} demo users",
    settings.GameId, settings.ProtocolVersion, string.Join(", ", settings.Servers), settings.Users.Count);
if (!app.Environment.IsDevelopment())
    app.Logger.LogWarning("Serve this over HTTPS (a reverse proxy, or Kestrel with a certificate): a connect token carries its session keys.");

app.MapPost("/token", (LoginRequest request) =>
{
    if (service.Login(request.Username, request.Password, out var userId) is not { } response)
        return Results.Unauthorized();
    app.Logger.LogInformation("Issued a token to {User} (id {UserId})", request.Username, userId);
    return Results.Ok(response);
});
app.MapGet("/", () => "Yeti login service sample. POST /token {\"username\":\"demo\",\"password\":\"demo\"}");

app.Run();

static NetSecurityKey LoadKey(IConfiguration configuration, IWebHostEnvironment environment, ILogger log)
{
    if (configuration["YETI_NET_KEY"] is { Length: > 0 } configured)
        return NetSecurityKey.FromBase64(configured);
    if (!environment.IsDevelopment())
        throw new InvalidOperationException("Set the network key in YETI_NET_KEY (environment variable or secret store).");
    var path = DevKeyPath();
    NetSecurityKey key;
    if (File.Exists(path))
    {
        if (!OperatingSystem.IsWindows())
        {
            // chmod only succeeds for the file's owner: refuse a key file someone else planted, and make sure it is
            // private (0600) either way.
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"The development key file {path} isn't owned by the current user; delete it or set YETI_NET_KEY.");
            }
        }
        key = NetSecurityKey.FromBase64(File.ReadAllText(path));
    }
    else
    {
        key = NetSecurityKey.Generate();
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new StreamWriter(path, Encoding.ASCII, options);
        file.Write(key.ToBase64());
    }
    log.LogWarning("YETI_NET_KEY is not set: using the development key in {Path}. Start game servers with --key file:{Path}.", path, path);
    return key;
}

// The development key file: under the user profile, private to the user. On Linux and macOS the folder is 0700 and
// the file 0600. On Windows it relies on the profile's default ACLs (%APPDATA% is readable only by the user and
// administrators); ownership of an existing file isn't checked there.
static string DevKeyPath()
{
    var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
    if (string.IsNullOrEmpty(root))
        root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
    var dir = Path.Combine(root, OperatingSystem.IsWindows() ? "Yeti" : "yeti");
    if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
    else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return Path.Combine(dir, "dev-net-key.txt");
}

internal sealed record LoginRequest(string? Username, string? Password);
