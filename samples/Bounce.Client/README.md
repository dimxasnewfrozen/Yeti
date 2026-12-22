# Bounce

Hundreds of bouncing balls, some with orbiting moons, simulated at a fixed rate. It runs offline on its own, or
networked: a dedicated server plus any number of clients, each steering its own player ball.

| Project | What |
|---|---|
| `Bounce.Shared` | Gameplay (`BouncePlugin`), the network contract (`BounceNet.Configure`: replicated `Transform2D` and `Ball`, the `BounceInput` command) and the server gameplay (`BounceServerPlugin`: player balls, input, replication tags). Core + Net only, no graphics. |
| `Bounce.Server` | Headless dedicated server: `NetServerPlugin` + `BouncePlugin` + `BounceServerPlugin`. Logs connections, entities and traffic every second. |
| `Bounce.Client` | The window. Offline it simulates locally; with `--connect` it draws what the server replicates and predicts its own ball. |

## Offline

```sh
cd samples/Bounce.Client
dotnet run
```

WASD / arrows / left stick push every ball. P pauses, `.` single-steps while paused, `[` `]` change the time scale,
clicking spawns a ball.

## Networked

Start the server, using any of these:

```sh
dotnet run --project samples/Bounce.Server                 # UDP port 7777; add --port P for another
deploy/run-server.ps1                                      # or deploy/run-server.sh: publish + run
docker build -f deploy/Dockerfile -t bounce-server . && docker run --rm -p 7777:7777/udp bounce-server
```

Then start two (or more) clients:

```sh
cd samples/Bounce.Client
dotnet run -- --connect localhost
dotnet run -- --connect localhost:7777 --latency 100 --loss 0.05
```

Each client gets a bigger player ball in its own colour; yours has a gold ring. WASD / arrows / left stick push it,
Space (or the bottom face button) brakes. The HUD shows the connection state, round trip, traffic and player count.

- The server is authoritative. The client draws the replicated balls about 100 ms behind (interpolated), and
  **predicts its own ball**: it reacts at once, and is corrected when the server disagrees. `--no-predict` turns that
  off, so you can feel the round trip.
- **Pause, single-step, time scale and click-to-spawn are offline only**, because time belongs to the server.
- `--latency ms` and `--loss 0..1` simulate a bad network on the client's receive side (`NetClientConfig.SimulateLatencyMs` / `SimulatePacketLoss`).
- The full world (about 540 entities) costs roughly 270 KB/s per client at 20 snapshots/s. That is fine on a LAN;
  it's a stress demo, not a bandwidth budget.

## Secure: login service and connect tokens

A server started with `--key` only admits clients with a connect token from the login service, and encrypts
every packet. Locally, with one key for both:

```sh
export YETI_NET_KEY=$(openssl rand -base64 32)       # PowerShell: see deploy/README.md
dotnet run --project samples/LoginService             # http://localhost:5000, users demo/demo and demo2/demo2
dotnet run --project samples/Bounce.Server -- --key env
cd samples/Bounce.Client
dotnet run -- --login http://localhost:5000 --user demo --password demo
```

Without `YETI_NET_KEY`, the login service generates a development key, saves it in your user profile and logs the
path: start the server with `--key file:<that path>`. `--connect` against a secure server is rejected with "This
server requires a connect token from the game's login service."; the server log names each player's user id.

## Host and play (listen server)

`--host` runs the server inside the client and plays as well (`NetServerConfig.LocalPlayer`): the host's ball is an
ordinary player ball driven by the same server gameplay, with its input applied at once. Other clients join with
`--connect`:

```sh
cd samples/Bounce.Client
dotnet run -- --host                     # UDP port 7777; --port P for another
dotnet run -- --connect localhost        # in a second terminal
```

## Interest management

`--relevance R` (on `Bounce.Server`, or with `--host`) sends each client only the balls within `R` pixels of its own
player ball, plus every player ball (`NearPlayerRelevance` in Bounce.Shared, an `IRelevanceFilter`). Balls leaving
the circle disappear on that client and reappear with their full state when they come back. With `--relevance 200`
a client receives about a sixth of the traffic.

## Command line

| Flag | Where | What |
|---|---|---|
| `--smoke <s>` | client | Screenshot after `s` seconds, then exit: `bounce-smoke.png` offline, `bounce-smoke-<client id>.png` networked, `bounce-smoke-host.png` hosting |
| `--smoke-pause` | client, offline | Also pause at 1 s |
| `--connect host[:port]` | client | Play networked against a server without security |
| `--host` | client | Run the server in this app and play too (listen server); `--port`, `--relevance` apply |
| `--login <url>`, `--user <u>`, `--password <p>` | client | Sign in at a login service and connect with its token (default user demo/demo) |
| `--latency <ms>`, `--loss <0..1>` | client, networked | Simulated latency / packet loss |
| `--no-predict` | client, networked | Don't predict the own ball |
| `--bot` | client, networked or hosting | Steer by itself |
| `--backend vulkan\|sdl3\|raylib`, `--window WxH` | client | The rendering backend and the window size |
| `--ticks <n>` | server | Exit after `n` fixed ticks |
| `--port <p>` | server, host | UDP port (default 7777) |
| `--relevance <r>` | server, host | Send each client only balls within `r` pixels of its player ball |
| `--key <base64\|env\|env:NAME\|file:PATH>` | server | Require connect tokens sealed with this key; `env` reads `YETI_NET_KEY` |
| `--public <host:port>` | server, with `--key` | The address tokens must name (default `127.0.0.1:<port>`; repeatable) |
