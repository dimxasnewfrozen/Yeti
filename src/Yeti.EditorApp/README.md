# YetiEditor (src/Yeti.EditorApp)

The standalone Yeti editor (M12, D-036, D-045): a project hub, and an editor that builds the game's gameplay
library, loads it, and rebuilds and reloads it after code changes. It uses `Yeti.Editor`'s panels and its extension API
(D-040), so the in-game editor (F2) and this app share one codebase. Windows and Linux. A tool, not packed as a NuGet
package.

## Run
```sh
dotnet run --project src/Yeti.EditorApp                       # the hub
dotnet run --project src/Yeti.EditorApp -- path/to/MyGame     # build and open a project (folder or yeti.project.json)
src/Yeti.EditorApp/bin/Debug/net10.0/YetiEditor[.exe]         # the same, from the build output
```
It needs the .NET 10 SDK on PATH (the hub checks): it runs `dotnet new`, `dotnet build` and `dotnet run`.

## Hub
- **New project:** name, location, template (`yeti-2d`, `yeti-3d`, `yeti-net`), and the engine: NuGet packages of a
  version, or **local engine source**, meaning project references to the `src/` this editor was built from (the default
  when that folder exists). It installs the templates shipped next to the app (`dotnet new install <app>/templates`),
  runs `dotnet new`, then opens the project.
- **Open:** a project folder or its `yeti.project.json`. **Recent:** stored in `%APPDATA%/Yeti/editor/recent.json`
  (`~/.config/Yeti/editor` on Linux).
- **Checks:** the .NET SDK is present and at least version 10, the name is a C# identifier, the target folder is empty,
  and the engine source folder is valid.
- Build output streams into the hub. If the build fails, the hub stays open with the errors; double-click an error to
  open its file.

## The project file: yeti.project.json
```json
{
  "name": "MyGame",
  "gameplayProject": "MyGame.Shared/MyGame.Shared.csproj",
  "gamePlugin": "MyGame.MyGamePlugin",
  "assets": "assets",
  "startupScene": "main.scene.json",
  "clientProject": "MyGame.Client/MyGame.Client.csproj",
  "serverProject": "MyGame.Server/MyGame.Server.csproj"
}
```
- Paths are relative to the file.
- `gamePlugin` is an `IPlugin` with a parameterless constructor in the gameplay assembly.
- `assets` is the **source** asset folder. It is the editor's asset root, so Save writes into the project, not `bin/`.
- `clientProject` and `serverProject` are optional. They enable Run and Server + Clients.

## Project editor
- **The app:**
  1. Builds an `App` with `ClientPlugin`, the game plugin and `EditorPlugin`, starting in edit mode.
  2. Opens `startupScene`.
- **Menus:** **File** (New/Open Project, Recent, Save Scene Ctrl+S, Open Project Folder, Exit) and **Game** (Rebuild &
  Reload Ctrl+R, Build & Run, Run Server + Clients, Stop Running Games) come first in the editor's menu bar.
- **Toolbar buttons:** Reload, Run and Server+Clients.
- **Output panel:** docked with Assets. It shows the log, build output and the output of the games you started; double-click
  an error to open it (VS Code through `code --goto` when installed, otherwise the system's editor).
- **Change detection:** the editor watches the gameplay project's `.cs` files. After a change, the Reload button lights up.
- **Build & Run** builds the client project and starts it (`dotnet run`) in its own window.
- **Run Server + Clients** asks for N, the port and extra client arguments. It builds both projects, starts the server
  (`--port P`), then starts N clients (`--connect localhost:P`).
- **Cleanup:** every game process started from the editor is stopped on exit, on reload and on switching projects.
- **Window:** the title shows the project and scene. It scales with the display (D-042), and the layout is kept per
  project in `.yeti/layout.ini`.

## The reload model (D-045)
The plan (D-036) was a collectible `AssemblyLoadContext` reloaded in-process. A spike showed it can't work with
Friflo.Engine.ECS 3.6:
- **The schema is fixed once.** Friflo builds its component schema once per process, from the assemblies loaded when
  the first `EntityStore` is created.
- **Later types fail.** A component type from an assembly loaded later throws in `StructInfo<T>`'s type initializer
  ("ITag/IComponent type not found").
- **The context can't be collected.** Loaded before the schema exists, the game's types register, but the static schema
  (and Yeti's `SceneSchema` cache) then keep the context alive. A second version of the DLL never registers.

So **one game DLL per process**, and a reload is a **fast process restart**:
1. `YetiEditor` (the process you start) is a small **supervisor**. It runs the editor as a child process, and starts a
   new one when the editor exits with the relaunch code (75) and writes the next command line to a file.
2. **Ctrl+R** builds the gameplay project while the editor keeps running, with the output in the panel. If the build
   fails, nothing restarts.
3. When the build succeeds, the editor:
   1. stops Play;
   2. saves the world to `.yeti/session.scene.json`;
   3. saves the scene path, editor camera and window size to `.yeti/session.json`;
   4. stops the games it started;
   5. exits.
4. The new process loads the engine assemblies and the game DLL **before** the first world exists, opens the saved
   world, and restores the scene path, camera and window size.

**Timing:** about 3.7 s on the 2D template, measured by `--smoke-reload` (build 2.2 s, restart 1.6 s). The Output panel
prints each reload's timing.

**Kept across a reload:** the world (as scene JSON), the open scene's path, the editor camera (2D/3D, position, zoom,
orbit) and the window size.

**Lost:** undo history, the selection, Play state (Stop first), the window position, and anything scenes can't store.
Code-made asset handles are saved empty, and `[Transient]` components are dropped. M12's authored-only saves (Core)
will tighten this.

**Loading details:**
- Assemblies are read into memory (`LoadFromStream`, with their .pdb), so `dotnet build` can overwrite them while the
  editor runs.
- Engine assemblies (`Yeti.*`) bind to the editor's own copies, so the game must be built against the same Yeti
  version: local source, or the editor's package version.
- Other dependencies come from the game's output folder and are loaded up front, so their component types register too.

## Crashes
If a project editor process crashes (game code threw, say), the supervisor reopens the hub with the exit code.

## Hidden test flags
- `--smoke <s>`: screenshot the hub (`yeti-editor-hub.png`) and the opened project (`yeti-editor-project.png`) in the
  working folder, then exit. Combine it with one of:
  - a project path, to open that project;
  - `--smoke-new <yeti-2d|yeti-3d|yeti-net>`, to create a project in the working folder instead.
- `--smoke-reload`:
  1. adds a source file with a new component type;
  2. rebuilds and reloads;
  3. checks that the type is in the reloaded game and registered with the ECS, and that the world came back;
  4. screenshots `yeti-editor-reload.png`;
  5. removes the file.
- `--smoke-multiplayer N`: Run Server + N Clients. Waits until the server logs N connections (the clients get
  `--smoke 8`), screenshots `yeti-editor-multiplayer.png`, and stops everything.

The exit code is 0 for a pass. The output says `SMOKE PASS` or `SMOKE FAIL`.
