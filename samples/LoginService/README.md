# LoginService

A minimal login service for connect tokens (D-024): players sign in here, and game servers never see credentials.
It is an ASP.NET Core minimal API. ASP.NET Core is MIT-licensed and ships in the .NET shared framework
(`Microsoft.NET.Sdk.Web`), so it adds no NuGet packages.

```sh
dotnet run --project samples/LoginService       # http://localhost:5000
curl -X POST http://localhost:5000/token -H "Content-Type: application/json" -d '{"username":"demo","password":"demo"}'
# {"token":"<base64>","expiresAt":"...","servers":["127.0.0.1:7777"]}
```

`POST /token` checks the user against `Login:Users` in `appsettings.json` (demo/demo, demo2/demo2), then issues a
token with `ConnectTokenIssuer.Create` for the servers in `Login:Servers`, valid for `Login:TokenLifetimeSeconds`
(45). The user name goes in the token's user data, which the game server reads with `NetServer.GetUser`.
`Bounce.Client --login http://localhost:5000` uses it; see `samples/Bounce.Client/README.md`. The login logic lives in
`TokenService.cs`, apart from the HTTP host, and `tests/LoginService.Tests` tests it directly.

**The key.** Set `YETI_NET_KEY` (base64, 32 bytes) as an environment variable, or in Development with
`dotnet user-secrets set YETI_NET_KEY <base64> --project samples/LoginService`. The game servers need the same key.
Without one, in Development, the service generates a key, saves it to `dev-net-key.txt` under the user profile
(`%APPDATA%\Yeti` on Windows; `~/.config/yeti`, mode 0600, on Linux and macOS), and logs the path (never the key), so
a local server can use `--key file:<path>`. On Unix it refuses an existing key file it doesn't own; on Windows it
relies on the profile folder's default permissions. Outside Development a missing key
is an error. See `deploy/README.md` for generating keys and passing them as Docker secrets.

**This is a demo.** A real login service checks a user database or a platform ticket (Steam, Epic, ...), rate-limits
attempts, and is served over **HTTPS**: a token contains its session keys, so it must never travel in the clear or be
logged.
