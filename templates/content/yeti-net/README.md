# YetiGame

A networked game made with [Yeti](https://github.com/dimxasnewfrozen/Yeti), from the `yeti-net` template. The server
is authoritative: it simulates everything and replicates it; clients send their input and draw what they receive
(no client-side prediction, so movement shows one round trip later; see Yeti's Bounce sample for prediction).

| Project | What |
|---|---|
| `YetiGame.Shared` | Gameplay and the network contract (`GameNet`): components, movement, the player input command, `GameServerPlugin`. Headless. |
| `YetiGame.Server` | The dedicated server: `--port P` (default 7777), `--ticks N`. Runs on Windows and Linux. |
| `YetiGame.Client` | The game window: `--connect host[:port]` (default localhost). Steers its own ball with WASD, the arrows or a stick. |
| `assets/` | `main.scene.json`, loaded by the server (and edited in the editor): a camera and a ball. |
| `yeti.project.json` | Tells the Yeti editor which project and plugin to load. |

## Run
```sh
dotnet run --project YetiGame.Server
dotnet run --project YetiGame.Client -- --connect localhost   # once per player
```
In the Yeti editor, **Game > Run Server + Clients** does both (choose the number of clients and the port).
In the editor itself the scene runs offline: Play moves the ball with `YetiGamePlugin`, without a network.

## Engine packages
`Directory.Build.props` sets the Yeti package version (`YetiVersion`). To work against a Yeti checkout instead, set
`YetiSource` to its `src` folder; every `<YetiReference>` then becomes a project reference.
