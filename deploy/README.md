# Deploying a Yeti dedicated server

A Yeti dedicated server is a headless `*.Server` project: `HeadlessRunner` + `NetServerPlugin` + the game's shared
plugin. It references no graphics libraries, so it runs on the plain .NET runtime: on a Linux box, in a container,
or on Windows.

Everything here works for any `*.Server` project. The default is `samples/Bounce.Server`.

| File | What it does |
|---|---|
| `Dockerfile` | A multi-stage image: builds on `mcr.microsoft.com/dotnet/sdk:10.0`, publishes `linux-x64` with Yeti.Build's defaults (self-contained, ReadyToRun, headless check), runs on `mcr.microsoft.com/dotnet/runtime-deps:10.0` as a non-root user |
| `Dockerfile.dockerignore` | Keeps `bin/`, `obj/` and other local clutter out of the build context (BuildKit picks it up automatically) |
| `docker-compose.yml` | Builds and runs one server with the UDP port mapped and a restart policy |
| `run-server.sh` / `run-server.ps1` | Publishes the server and runs it without Docker |

## Quick start: networked Bounce

Start the server, using any one of these:

```sh
dotnet run --project samples/Bounce.Server            # add --port P to change the UDP port
deploy/run-server.ps1                                 # or deploy/run-server.sh
docker build -f deploy/Dockerfile -t bounce-server . && docker run --rm -p 7777:7777/udp bounce-server
```

Then connect two clients from another terminal each:

```sh
cd samples/Bounce.Client
dotnet run -- --connect localhost
dotnet run -- --connect localhost --latency 100 --loss 0.05     # simulated bad network
```

See [Bounce](../samples/Bounce.Client/README.md) for controls and flags.

## Docker

There are two ways to build the image:
- **From a published folder** (no SDK image): `bash samples/publish.sh Bounce --no-client --rid linux-x64 --docker` (or a
  game's `bash publish.sh --no-client --rid linux-x64 --docker`; on Windows `publish.cmd`) publishes the server to
  `dist/Bounce.Server-<version>-linux-x64/`, writes a `Dockerfile` there and, when Docker runs, builds
  `bounce.server:<version>-linux-x64` (and `bounce.server:<version>`). Without Docker it prints the `docker build` command for later. See [Publishing](../docs/PUBLISHING.md).
- **From source**, with `deploy/Dockerfile` and `docker-compose.yml` below. Both produce the same layout: the same
  self-contained server on the same `runtime-deps` base image.

Run these from the **repo root**, which is the build context:

```sh
docker build -f deploy/Dockerfile -t bounce-server .
docker run --rm -p 7777:7777/udp bounce-server

# another server project
docker build -f deploy/Dockerfile --build-arg PROJECT=samples/Platformer.Server -t platformer-server .

# arguments after the image name go to the server
docker run --rm bounce-server --ticks 600
```

`PROJECT` is the project's folder relative to the repo root, and the `.csproj` inside it must have the folder's
name.

With Compose:

```sh
docker compose -f deploy/docker-compose.yml up --build -d
SERVER_PROJECT=samples/Platformer.Server SERVER_PORT=7778 docker compose -f deploy/docker-compose.yml up --build -d
docker compose -f deploy/docker-compose.yml logs -f
docker compose -f deploy/docker-compose.yml down
```

`SERVER_PORT` is the host port. The container always listens on 7777, or on whatever the game sets in
`NetServerConfig.Port`.

## Without Docker

You need the .NET 10 SDK. The scripts publish to `artifacts/servers/<Name>/` and run the result:

```sh
deploy/run-server.sh                                    # Linux / macOS
deploy/run-server.sh samples/Platformer.Server --ticks 600
```

```powershell
deploy/run-server.ps1                                   # Windows (or pwsh on Linux)
deploy/run-server.ps1 samples/Platformer.Server --ticks 600
```

To run on a box without the SDK, publish once and copy the folder: `bash samples/publish.sh Bounce --no-client --rid
linux-x64` (or `dotnet publish <project> -c Release -r linux-x64`, which uses the same Yeti.Build defaults). The output
is self-contained, so that box doesn't need .NET at all; `-p:SelfContained=false` makes it smaller but needs the .NET 10
runtime there. Start it with `./<Name>`.

## Security: connect tokens

By default a server runs with `NetSecurity.None`: anyone who can reach the port connects, traffic isn't encrypted,
and the server logs a loud warning. That's fine for development and a LAN. **Production servers turn on connect
tokens**: players sign in at a login service (HTTPS), which hands them a short-lived connect token sealed with a
private key. Only the login service and the game servers know that key. The server accepts only valid, unexpired,
unused tokens issued for its own address, and encrypts and authenticates every packet of the session.

**1. Generate a key once** (32 random bytes, base64). Keep it in your secret store, never in git or a client build:

```sh
openssl rand -base64 32
```

```powershell
$b = [byte[]]::new(32); [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)
```

(or in code: `NetSecurityKey.Generate().ToBase64()`).

**2. Give it to the login service and every game server.** In code, `NetSecurityKey.Load(source)` reads
`env:NAME` (an environment variable), `file:PATH` (a file, such as a Docker secret) or the base64 itself, and the
key never appears in logs (`ToString()` is redacted). The server also needs its **public** `host:port`: tokens
name the servers they're valid for.

```csharp
Security = NetSecurity.Tokens(NetSecurityKey.Load("env:YETI_NET_KEY"), "play.example.com:7777"),
```

For Bounce: `--key env` (reads `YETI_NET_KEY`), `--key env:NAME`, `--key file:PATH` or `--key <base64>`, plus
`--public host:port` (default `127.0.0.1:<port>`):

```sh
YETI_NET_KEY=... dotnet run --project samples/Bounce.Server -- --key env --public play.example.com:7777
docker run --rm -p 7777:7777/udp -e YETI_NET_KEY bounce-server --key env --public play.example.com:7777
```

With Docker secrets (Compose or Swarm), the key is a file under `/run/secrets/`, not an environment variable that
`docker inspect` would show:

```yaml
services:
  server:
    command: ["--key", "file:/run/secrets/yeti_net_key", "--public", "play.example.com:7777"]
    secrets: [yeti_net_key]
secrets:
  yeti_net_key:
    file: ./yeti_net_key.txt      # or `external: true` with `docker secret create yeti_net_key -`
```

**3. Run a login service.** `samples/LoginService` is a minimal ASP.NET Core example (`POST /token` with a demo
username and password); a real one checks your accounts or a platform ticket. It reads the key from `YETI_NET_KEY`
(environment variable, or user secrets in Development) and must be served over **HTTPS**, because a token carries its
session keys. Tokens live about 45 s and can be used once, so clients fetch a new one for every connection.

Things to know:
- **Rotating the key** means restarting the login service and the servers with the new key; tokens issued with the
  old key stop working at once (they expire within a minute anyway).
- **Clocks** must be roughly in sync (NTP): servers reject tokens that have expired or that were created more than
  10 s in the future.
- **Rejections** tell the client only "Invalid or expired connect token."; the server log has the precise reason
  (forged, expired, replayed, wrong server, ...), at most 10 lines a second.
- **Not covered:** volumetric DDoS (use your host's or a relay's protection) and cheating (the server is
  authoritative; validate inputs).

## Things to know

- **The game port is UDP.** Open it in the host firewall and the cloud security group: `ufw allow 7777/udp`, or an
  inbound UDP rule. TCP rules don't help.
- **Shutting down cleanly.** `HeadlessRunner` exits cleanly on both Ctrl+C (SIGINT) and SIGTERM, so `docker stop`,
  `docker compose down` and systemd all shut it down properly. Connected clients get "The server shut down." right
  away instead of timing out. The image still sets `STOPSIGNAL SIGINT`, which is harmless.
- **Client and server must match.** They must agree on `GameId`, `ProtocolVersion`, `FixedHz` and the list of
  registered message types. Deploy the server whenever you ship a client that changes any of these, and bump
  `ProtocolVersion` when you change messages. Mismatched clients are rejected with a reason that says what differs.
- **Logs** go to stdout, one line each (`docker logs`, `journalctl`).
- **systemd.** Run `/opt/<game>/<Name>` (a self-contained publish) or `dotnet /opt/<game>/<Name>.dll` (the
  `run-server` output) as the service's `ExecStart`. The default SIGTERM shuts it down cleanly.
