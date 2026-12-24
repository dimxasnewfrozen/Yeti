# Yeti project templates

The `dotnet new` templates for Yeti games: `yeti-2d`, `yeti-3d` and `yeti-net`. The Yeti editor's hub uses these same
templates. They are examples: the engine assumes nothing about them.

## Use
```sh
dotnet new install templates/content                  # from this repo
dotnet new yeti-3d -n MyGame --YetiSource <repo>/src  # project references to this checkout
dotnet new yeti-2d -n MyGame                          # or NuGet packages (--YetiVersion, default 0.1.0-preview.1; from a feed of your own)
dotnet build MyGame/MyGame.slnx
```
That installs them into your global `dotnet new` template list, which is the way to use them from the command line.
The editor's hub doesn't touch that list: it installs and uses them from a private template store in its own data
folder (`dotnet new --debug:custom-hive <editor data>/templates-hive`).
To pack them: `dotnet pack templates/Yeti.Templates.csproj -c Release` writes `Yeti.Templates.<version>.nupkg` to
`artifacts/packages`. The pack is content only; nothing in `content/` is compiled by the repo build.

## Layout of a generated game
| Path | What |
|---|---|
| `<Name>.Shared` | Gameplay: components, systems, the game plugin (`<Name>Plugin`) and an example system. Headless (Core, plus Physics2D or Net), so the server runs it and the editor loads it. |
| `<Name>.Client` | The windowed game; Debug builds add the in-game editor (F2). `--smoke <s>` writes a screenshot and exits. |
| `<Name>.Server` | Headless. `--ticks N`; the networked one also takes `--port P`. Sets `YetiHeadless`: its publish fails if graphics libraries reach the output, and a Linux publish gets a `Dockerfile`. |
| `assets/main.scene.json` | The starter scene. The client and server copy `assets/` to their output; the editor edits it in place. |
| `yeti.project.json` | What the Yeti editor opens: gameplay project, plugin type, assets, startup scene, client and server projects; also the packages added in the editor. |
| `Directory.Build.props/.targets` | `YetiVersion` / `YetiSource`, the `<YetiReference Include="Yeti.X" />` items that become package or project references, and `Yeti.Build` (the `Yeti.Build` package, or its `build/` files from `YetiSource`). |
| `publish.cmd`, `publish.ps1`, `publish.sh` | One-command publish to `dist/`: a self-contained client per OS and the server. Wrappers over Yeti.Build's `YetiPublish` target (`publish.cmd` runs `publish.ps1` past the execution policy); see `docs/PUBLISHING.md`. |
| `<Name>.slnx`, `.gitignore`, `README.md` | Solution, ignores (`bin/`, `obj/`, `.yeti/` editor state), and how to run. |

## The templates
- **yeti-2d:** a `Camera2D`; a ground with a static `Collider2D`; a ball with a dynamic body. The example component is
  `Jumper`, and `JumpSystem` makes the ball jump on Space or the gamepad's A button.
- **yeti-3d:** a `Camera3D`, a `DirectionalLight`, a ground plane and a cube. The example component is `Spin`, which
  `SpinSystem` uses to turn the cube.
- **yeti-net:** a Bounce-like arena, server-authoritative with prediction off:
  - **Server:** loads the scene, gives each client a ball that it steers with `PlayerInput`, and replicates
    `Transform2D` and `Ball`.
  - **Client:** sends its input and draws what it receives (`--connect host[:port]`).
  - **Editor:** Play runs the scene offline with `<Name>Plugin`.

Any of them can take more engine packages (physics, navigation, AI, ...) from the editor's Packages panel, with no code.
The 2D template's physics and the networked one's networking are added in code, because the example code needs them while
it is being set up; the panel shows them as "added in code".

## Parameters
- `--YetiVersion <v>`: the package version (`YetiVersion` in `Directory.Build.props`).
- `--YetiSource <path>`: a Yeti `src` folder. When set, the projects use project references instead of packages. Edit it
  later in `Directory.Build.props` to switch.

Both values are taken literally: the templates write them through derived symbols (`YetiVersionEscaped`,
`YetiSourceEscaped`) that XML-encode them and MSBuild-escape `% $ @ ; ' * ?` as `%XX`, so a path such as
`C:/a&b;c/$(x)` doesn't break `Directory.Build.props` or expand as MSBuild syntax.

## Publishing a generated game
```sh
publish.cmd --rid win-x64 --pack-assets --version 1.0.0       # Windows; elsewhere: bash publish.sh ...
```
Flags: `--rid` (repeat; default `win-x64` and `linux-x64`, also `osx-arm64`), `--version`, `--pack-assets`,
`--no-server`, `--no-client`, `--zip`, `--docker`, `--output`, `-c`, `--prop Name=value` (or `-p:Name=value`). The editor's **Game > Publish...**
runs the same target. Output layout, defaults and limits: `docs/PUBLISHING.md`.

## Changing a template
Edit the files under `content/<id>/`. `YetiGame` is the name placeholder (`sourceName`), and `YETI_VERSION` and
`YETI_SOURCE` are replaced by the escaped forms of the parameters (the `forms` in `template.json`). `dotnet new` would
also evaluate MSBuild `Condition`s that name a template symbol (`'$(YetiSource)' != ''`) and keep only one branch, which
breaks switching engine modes later; `SpecialCustomOperations` turns that off for `Directory.Build.*`, so both branches
ship (`tests/Yeti.Editor.Tests` `TemplateTests` checks it). To check a change:
1. `dotnet new install templates/content --force`
2. Create a game in a folder outside the repo.
3. Build that game and run its client with `--smoke 2`.
4. If you changed publishing: run its `publish.cmd` (or `bash publish.sh`) and start the published client with `--smoke 2`.
