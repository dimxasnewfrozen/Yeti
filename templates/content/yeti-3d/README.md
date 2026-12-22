# YetiGame

A 3D game made with [Yeti](https://github.com/dimxasnewfrozen/Yeti), from the `yeti-3d` template.

| Project | What |
|---|---|
| `YetiGame.Shared` | Gameplay: components, systems and `YetiGamePlugin`. Headless, so the server runs it too. |
| `YetiGame.Client` | The windowed game. Debug builds include the in-game editor (F2) and stats overlay (F1). |
| `YetiGame.Server` | The same gameplay without a window (`--ticks N` exits after N fixed ticks). |
| `assets/` | Scenes and other assets. `main.scene.json` is the first scene. |
| `yeti.project.json` | Tells the Yeti editor which project and plugin to load. |

## Run
```sh
dotnet run --project YetiGame.Client                # the game
dotnet run --project YetiGame.Client -- --editor    # start in the in-game editor (Debug)
dotnet run --project YetiGame.Server -- --ticks 300 # headless
```
Or open the folder in the Yeti editor (`YetiEditor`): it builds `YetiGame.Shared`, loads `YetiGamePlugin`, and edits
`assets/main.scene.json` in place. After changing code, press **Ctrl+R** (Rebuild & Reload); the world is kept.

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

## Next steps
- Scripts: `Bob.cs` is an example `Script`. Select an entity in the editor, **Add Script > Bob**, tune `Height` and
  `Speed` in the inspector, press Play.
- Data assets: `GameSettings` (in `Bob.cs`) is a `[DataAsset]` type. In the Assets panel, **Create Data Asset... >
  GameSettings** makes a `.data.json` file to edit in the inspector.
- Select the cube in the editor and change `Spin.Speed` or `Spin.Axis`; press Play to see it.
- For physics add `<YetiReference Include="Yeti.Physics3D" />` to `YetiGame.Shared` and `app.AddPlugin<Yeti.Physics3D.Physics3DPlugin>()`
  to `YetiGamePlugin`, then give entities `RigidBody3D` and `Collider3D`.
