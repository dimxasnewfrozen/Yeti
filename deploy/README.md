# Deploying a Yeti dedicated server

A Yeti dedicated server is a headless `*.Server` project: `HeadlessRunner` + `NetServerPlugin` + the game's shared
plugin. It references no graphics libraries, so it runs on the plain .NET runtime: on a Linux box, in a container,
or on Windows.

Everything here works for any `*.Server` project. The default is `samples/Bounce.Server`.

| File | What it does |
|---|---|
| `Dockerfile` | A multi-stage image: builds on `mcr.microsoft.com/dotnet/sdk:10.0`, publishes `linux-x64`, runs on `mcr.microsoft.com/dotnet/runtime:10.0` as a non-root user |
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

See `samples/Bounce.Client/README.md` for controls and flags.

## Docker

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

To run on a box without the SDK, publish once with `dotnet publish <project> -c Release -r linux-x64` and copy the
output. That box then needs only the .NET 10 runtime. Add `--self-contained` to drop the runtime requirement too.

## Things to know

- **The game port is UDP.** Open it in the host firewall and the cloud security group: `ufw allow 7777/udp`, or an
  inbound UDP rule. TCP rules don't help.
- **Shutting down cleanly.** `HeadlessRunner` exits cleanly on Ctrl+C (SIGINT), and connected clients get "The
  server shut down." right away instead of timing out. The image sets `STOPSIGNAL SIGINT`, so `docker stop` and
  `docker compose down` do the same. A plain SIGTERM skips the clean shutdown, and clients then time out after
  `DisconnectTimeout`.
- **Client and server must match.** They must agree on `GameId`, `ProtocolVersion`, `FixedHz` and the list of
  registered message types (D-023). Deploy the server whenever you ship a client that changes any of these, and bump
  `ProtocolVersion` when you change messages. Mismatched clients are rejected with a reason that says what differs.
- **Logs** go to stdout, one line each (`docker logs`, `journalctl`).
- **systemd.** Run `dotnet /opt/<game>/<Name>.dll` as the service's `ExecStart`, and set `KillSignal=SIGINT` for a
  clean shutdown.
