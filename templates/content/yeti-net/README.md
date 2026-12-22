# YetiGame

A networked game made with [Yeti](https://github.com/dimxasnewfrozen/Yeti), from the `yeti-net` template. The server
is authoritative: it simulates everything and replicates it; clients send their input and draw what they receive
(no client-side prediction, so movement shows one round trip later; the
[Multiplayer guide](https://dimxasnewfrozen.github.io/Yeti/guides/multiplayer.html#prediction) adds it).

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

## Publish
```sh
publish.cmd                                       # Windows (Linux, macOS: bash publish.sh)
publish.cmd --rid win-x64 --version 1.0.0 --pack-assets --zip
```
Writes `dist/YetiGame-<version>-<rid>/` (a self-contained client, no .NET install needed) for `win-x64` and
`linux-x64`, and `dist/YetiGame.Server-<version>-<rid>/` (a Linux one has a `Dockerfile`). Flags: `--rid`
(also `osx-arm64`: offered, but untested and unsigned), `--version`, `--pack-assets` (one `assets.yetipak` instead of loose files), `--no-server`,
`--no-client`, `--zip`, `--docker`, `--output`, `--prop Name=value`. In the Yeti editor: **Game > Publish...**. The
`Yeti.Build` package does the work; every setting is in
[docs/PUBLISHING.md](https://github.com/dimxasnewfrozen/Yeti/blob/main/docs/PUBLISHING.md).

## Learn more
- [How-to guides](https://dimxasnewfrozen.github.io/Yeti/guides/how-to/index.html): a character, enemies, menus, saving, a
  forest, multiplayer, with the full code.
- [All guides](https://dimxasnewfrozen.github.io/Yeti/guides/index.html) and the
  [API reference](https://dimxasnewfrozen.github.io/Yeti/api/index.html).

## Engine packages
`Directory.Build.props` sets the Yeti package version (`YetiVersion`, also used for `Yeti.Build`). To work against a
Yeti checkout instead, set `YetiSource` to its `src` folder; every `<YetiReference>` then becomes a project reference,
and `Yeti.Build` is imported from that `src` folder.
