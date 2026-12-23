# YetiEditor (src/Yeti.EditorApp)

The standalone Yeti editor: a project hub, and an editor that builds the game's gameplay library, loads it, and rebuilds and
reloads it after code changes. It uses `Yeti.Editor`'s panels and its extension API, so the in-game editor (F2) and this
app share one codebase. Windows and Linux. A tool, not packed as a NuGet package.

To learn the editor, read [the guide](../../docs/guides/editor.md). This file is about how the app works.

## Run

```sh
dotnet run --project src/Yeti.EditorApp                       # the hub
dotnet run --project src/Yeti.EditorApp -- path/to/MyGame     # build and open a project (folder or yeti.project.json)
src/Yeti.EditorApp/bin/Debug/net10.0/YetiEditor[.exe]         # the same, from the build output
dotnet run --project src/Yeti.EditorApp -- --backend sdl3      # the editor's window on another backend
```
`--backend vulkan|sdl3|raylib` picks the editor window's backend. Without it the editor uses the engine's default: native
Vulkan, else SDL3, else raylib, whichever the machine can run first. The supervisor passes it on to every
editor process it starts (`YETI_EDITOR_BACKEND`), so it holds across project switches and Rebuild & Reload. Games the
editor runs pick their own backend.
It needs the .NET 10 SDK (the hub checks): it runs `dotnet new`, `dotnet build` and `dotnet run`. It always runs
`dotnet` by an absolute path, never a bare name, so a `dotnet.exe` in the current or a project folder is never picked:
`DOTNET_HOST_PATH`, the host running the app, `DOTNET_ROOT`, the absolute PATH entries other than the current folder,
then the usual install locations. The version check runs from the user's profile folder.

## Hub
- **New project:** name, location, template (`yeti-2d`, `yeti-3d`, `yeti-net`), and the engine: NuGet packages of a
  version, or **local engine source**, meaning project references to the `src/` this editor was built from (the default
  when that folder exists). It installs the templates shipped next to the app into a **private template store**
  (`dotnet new install <app>/templates --debug:custom-hive <data>/templates-hive`, where `<data>` is the folder that
  holds `recent.json`), runs `dotnet new` from there, then opens the project. Your global `dotnet new` template list
  is never changed; to use the templates from the command line, install them yourself (`templates/README.md`).
  Before installing, it prunes that store: registrations of template folders that no longer exist (other editor
  builds' deleted worktrees or temp folders) and folders whose template identities duplicate the editor's own are
  removed, so `dotnet new` doesn't warn about duplicate identities.
- **Trust:** opening a project builds and runs its code. The first time a project folder is opened, the hub asks:
  "Opening this project builds and runs its code. Only open projects you trust." **Trust and Open** remembers the
  folder in `trusted.json`, next to `recent.json`; **Cancel** opens nothing. Projects the hub creates are trusted
  automatically. Recent projects opened before this check existed are asked about once.
- **Open:** a project folder or its `yeti.project.json`. **Recent:** stored in `%APPDATA%/Yeti/editor/recent.json`
  (`~/.config/Yeti/editor` on Linux). `YETI_EDITOR_DATA` (a full path) moves this data folder (recent and trusted
  projects, preferences, the template store); the tests use it so they never touch yours.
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
  "serverProject": "MyGame.Server/MyGame.Server.csproj",
  "editorPlugins": {
    "project": "MyGame.Editor/MyGame.Editor.csproj",
    "types": ["MyGame.Editor.MyGameEditorPlugin"]
  },
  "packages": [
    { "id": "physics3d", "settings": { "Yeti.Physics3D.Physics3DConfig": { "Gravity": [0, -20, 0] } } },
    { "id": "physics2d", "inCode": true, "settings": { "Yeti.Physics2D.Physics2DConfig": { "SubSteps": 8 } } }
  ]
}
```
- Paths are relative to the file, and must stay inside the project folder: an `assets`, `gameplayProject`,
  `clientProject` or `serverProject` that resolves outside it (through `..`, an absolute path or a link) is refused with
  an error, and so is a `startupScene` outside the asset folder.
- `gamePlugin` is an `IPlugin` with a parameterless constructor in the gameplay assembly.
- `assets` is the **source** asset folder. It is the editor's asset root, so Save writes into the project, not `bin/`.
- `clientProject` and `serverProject` are optional. They enable Run and Server + Clients.
- `editorPlugins` is optional: the game's editor extensions (see below). Its `project` follows the same path rules.
- `packages` is optional: what the Packages panel added, and the settings that differ from the defaults. `inCode` marks
  a package the game adds itself, so the entry holds only settings. Before every build the editor brings the project
  references and the generated `YetiPackages.g.cs` files in line with it. The design is in `docs/design/packages.md`, and
  each package describes itself in `src/<package>/yeti.package.json`; a new one is added to the list of
  `EmbeddedResource`s in `Yeti.EditorApp.csproj`, and its assemblies to the project references.

## Game editor extensions (editorPlugins)
The gameplay project can't reference `Yeti.Editor` (it is headless), so a game's panels, inspectors and menu
items live in their own class library, which references `Yeti.Editor` and the gameplay project and is referenced by
nothing (the client and server never ship it). The templates don't include one; add it when you need it:

```xml
<!-- MyGame.Editor/MyGame.Editor.csproj -->
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <ProjectReference Include="../MyGame.Shared/MyGame.Shared.csproj" />
    <YetiReference Include="Yeti.Editor" />
  </ItemGroup>
</Project>
```

```csharp
using Yeti;
using Yeti.Editor;

namespace MyGame.Editor;

public sealed class MyGameEditorPlugin : IPlugin
{
    public void Build(App app) => app.Resources.Get<EditorExtensions>().AddPanel(new HelloPanel(), EditorDock.Right);
}

sealed class HelloPanel : IEditorPanel
{
    public string Title => "Hello";
    public void Draw(EditorContext context) => context.Gui.Label($"{context.App.World.Count} entities");
}
```

Then name it in `yeti.project.json` (`editorPlugins` above). With it:
- **Build:** the hub, a command-line open and Rebuild & Reload build the editor project instead of the gameplay
  project (it builds the gameplay project through its reference), and the change watcher covers both folders.
- **Load:** the editor DLL is loaded like the gameplay DLL: from bytes, before the first world (so component types in
  it register too), with its own dependencies from its output folder. The gameplay assembly is shared, not loaded twice.
  A reload passes the path on (`--editor-dll`).
- **Plugins:** each type in `types` (a public `IPlugin` with a parameterless constructor) is added in order after
  `EditorPlugin`, so `EditorExtensions` exists when it builds. The Output panel lists them.

## Project editor
- **The app:**
  1. Builds an `App` with `ClientPlugin`, the game plugin and `EditorPlugin`, starting in edit mode.
  2. Opens `startupScene`.
- **Menus:** **File** (New/Open Project, Recent, New Scene..., Save Scene Ctrl+S, Save Scene As..., Open Project
  Folder, Exit) and **Game** (Rebuild & Reload Ctrl+R, Build & Run, Run Server + Clients, Stop Running Games,
  Publish..., Open Publish Folder) come first in the editor's toolbar, before Edit, View and Window. The editor's own toolbar File menu is off
  (`EditorConfig.ShowFileMenu = false`); the scene commands are the same ones. Ctrl+S and Ctrl+R are
  `EditorConfig.Keys.SaveScene` and `.RebuildAndReload`.
- **Toolbar buttons:** Rebuild & Reload, Build & Run and Run Server + Clients, as icons with tooltips. In a narrow window
  they fold into the toolbar's menu (the three lines).
- **Output panel:** docked with Assets. It shows the log, build output and the output of the games you started; double-click
  an error to open it (VS Code through `code --goto` when installed, otherwise the system's editor).
- **Change detection:** the editor watches the gameplay project's `.cs` files. After a change, the Reload button lights up.
- **Build & Run** builds the client project and starts it (`dotnet run`) in its own window.
- **Run Server + Clients** asks for N, the port and extra client arguments (split like a shell: quote an argument with
  spaces, `--name "Big Bob"`). It builds both projects, starts the server (`--port P`), then starts N clients
  (`--connect localhost:P`). Stop Running Games (or a reload) while it builds or waits cancels what hasn't started.
- **Publish...:** a dialog with the platforms (`win-x64`, `linux-x64`, `osx-arm64`), the version (empty: the
  project's `Version`), pack assets into `assets.yetipak`, the server, its Docker image, zip each folder, and the output
  folder (default `<project>/dist`). It runs Yeti.Build's `YetiPublish` target on the client project, the same as the
  project's `publish.ps1`/`publish.sh` (`dotnet msbuild <client> -restore -t:YetiPublish -p:...`, with the client,
  server and game name from `yeti.project.json`), and streams the output into the Output panel. See
  `docs/PUBLISHING.md`.
  - **One at a time:** Publish is off while a build, Build & Run, Server + Clients or a reload is under way, and
    those are off while a publish runs. Ctrl+R or the Reload button during a publish, a project switch and Exit ask
    "Cancel it and ...?" first.
  - **Cancel:** while it runs, the menu item is **Cancel Publish**. The publish runs in its own kill-on-close Job
    Object on Windows, so cancelling (and the editor dying) ends the whole process tree at once; on Linux the tree is
    killed from a worker thread. The UI never waits more than a moment (one second on exit).
  - **Output folder:** must not contain `; " % $ @` (MSBuild would split or expand it) and must be writable (checked
    when you press Publish); a folder inside the asset folder gets a warning.
  - **Open Publish Folder** offers the last publish that succeeded; a failed or cancelled one is reported as
    incomplete in the Output panel and not offered.
- **Cleanup:** every game process started from the editor is stopped on exit, on reload and on switching projects,
  and also when the editor crashes or is killed (see Crashes).
- **Window:** the title shows the project and scene, with `*` while the scene has unsaved changes. It scales with the
  display, and the layout is kept per project in `.yeti/layout.ini`.
- **Unsaved changes:** opening another scene, switching projects, Exit and Rebuild & Reload ask Save / Don't Save /
  Cancel first (`EditorConfig.ConfirmUnsavedChanges`). For a reload, Don't Save carries the changes over, still unsaved.

## Authoring
The editing tools live in `Yeti.Editor`, so the in-game editor (F2) has them too.
- **Authored entities:** opening a scene spawns it with `SpawnOptions.Authored`. Create, child, duplicate, paste and
  placement mark what they make `Authored` (fresh ids). Save uses `SceneSaveOptions.Editor`, so entities game code made
  are left out. The Hierarchy greys them and marks them `</>` ("created by code, not saved"). A world with no authored entity at all, such as
  a game's own scene seen through F2, is saved whole, with a warning.
- **Linked scenes:** a scene dragged from Assets into the view is placed **linked** (`EditorConfig.PlaceLinkedByDefault`,
  default true); hold Alt for a flat copy. A drop that would make the edited scene contain itself is refused, and the
  chain is shown. Instance roots show a chain icon. Their content is read-only, and a click in the view selects the root.
  Right-click (or the Inspector) offers **Make Local** (undoable) and **Open Source Scene**. Saving a nested scene
  refreshes its instances: through hot reload, or `AssetServer.ReloadFile` when hot reload is off.
- **Scene files:** **File > New Scene...** asks for a path inside the asset folder, asks about unsaved changes, writes
  an empty scene there (never over an existing file) and opens it. **Save Scene As...** saves under a new path and
  edits that file from then on. The Hierarchy's **Save as Prefab...** writes the entity and its children as a
  `.prefab.json` (authored ids, the root at the origin), then replaces them with a linked instance of the new file in
  the same place (parent, local transform, name and id), selected, as one undoable step; undo leaves the file.
  `EditorState.NewScene`, `SaveSceneAs` and `SaveAsPrefab` are the same commands in code.
- **Inspector:** Add Component (components and tags) and Add Script are searchable lists, grouped by namespace, with
  recent picks on top (saved in the preferences file). Each script is its own section, with an enable toggle, its fields
  (entity fields take drops from the Hierarchy, asset fields from Assets), Up/Down, remove, and a hint listing unsaved
  field types. Script edits change the live object and are undoable. Scripts don't run in edit mode.
- **Rendering:** `MaterialUniforms` has a drawer with named slots and typed editors; texture slots take drops. Shader
  fields load surface shaders (`?surface`). PostProcess lists its runtime effects with toggles. **Window > Lighting**
  shows the light limits against the uniform budget, plus ambient, the default light and the global surface shader.
- **Assets:** click a file to inspect it. Data assets (`.data.json`) are edited there, with Save, Revert and an unsaved
  marker. Other files get a preview: a texture (with a sprite-sheet frame grid), a model turntable (rendered offscreen,
  only while shown), audio play/stop, the first lines of text files, and a scene summary. **Create Data Asset...** lists
  the game's `[DataAsset]` types.
- **Renames and moves:** use Rename in the right-click menu, or drag onto a folder. All checks run before any file
  changes: the target must not exist, the name must not leave the asset folder (`..` segments; `a..b.png` is fine),
  and no asset in use may be cached under the new path (an unused or failed one there is evicted). Then
  `AssetReferences.Rewrite` updates scenes, prefabs and data assets, the file moves, and loaded assets are re-keyed
  (`AssetServer.Rename`), so the open scene keeps its unsaved edits and is never reopened. Nothing is overwritten, and
  warnings are listed; a hand-written file with JSON comments isn't rewritten (it would lose them) and is listed to
  fix by hand. With hot reload off, the rewritten files are reloaded from their new paths.
- **Play mode "keep changes":** while playing, a component's right-click menu has "Keep component values after Stop".
  The entity's has "Keep entity state after Stop". The Inspector lists the kept items. Stop restores the snapshot,
  then re-applies them onto the restored entities, matched by `Authored.Id`, as one undoable step. The hierarchy and
  children aren't kept.

## The reload model

Reloading the game DLL inside the running editor (a collectible `AssemblyLoadContext`) can't work with
Friflo.Engine.ECS:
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

**Kept across a reload:** the world (as scene JSON, `SceneSaveOptions.Session`, so authored marks and ids survive, and
runtime entities stay runtime), the open scene's path and whether it had unsaved changes, the editor camera (2D/3D,
position, zoom, orbit) and the window size.

**Also kept:** the selection and the undo/redo history, keyed by `Authored` id in `.yeti/session.history.json`. Create, delete, paste, Make Local and script edits can't carry over, so history stops at the newest one of those.
**Lost:** Play state (Stop first), the window position, and anything scenes can't store.
Code-made asset handles are saved empty, and `[Transient]` components are dropped.

**Loading details:**
- Assemblies are read into memory (`LoadFromStream`, with their .pdb), so `dotnet build` can overwrite them while the
  editor runs.
- Engine assemblies (`Yeti.*`) bind to the editor's own copies, so the game must be built against the same Yeti
  version: local source, or the editor's package version.
- Other dependencies come from the game's output folder and are loaded up front, so their component types register too.

## Crashes
- If a project editor process crashes (game code threw, say), the supervisor reopens the hub with the exit code.
- **Games don't outlive the editor.** On Windows, each editor process runs in a Job Object that is killed when the
  supervisor goes away, and the games it starts (`dotnet run` and the game under it) run in the editor process's own
  kill-on-close job, so they end when the editor process ends, crash included. On Linux the editor records the games
  it starts in `.yeti/children.json`; when an editor process exits, the supervisor stops any recorded game still
  running (checked by pid and start time). The editor process also asks for SIGTERM when the supervisor dies
  (`PR_SET_PDEATHSIG`), and stops its games on the way out.
- **Unsaved changes after a failed reload.** If the reloaded editor never comes back (the new game code throws on
  start), the unsaved changes stay in `.yeti/session.scene.json`. The next time the project opens, if that snapshot is
  marked unsaved and is newer than the scene file, the editor asks "Restore unsaved changes from the last session?"
  (**Restore** or **Discard**). A clean exit, Discard, or saving the scene settles it.
- **The relaunch file** (the supervisor's next command line) lives in a per-user private folder:
  `$XDG_RUNTIME_DIR/yeti-editor` on Linux when set, else `LocalApplicationData/Yeti/editor/run` (also on Windows). On
  Linux it is owner-only (0700), a symbolic link in its place is refused, and the file is created fresh each time.
  It holds one argument per line; a backslash inside an argument is written as two, and line breaks as `\n` and `\r`, so
  a multi-line error message from game code stays one argument.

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
- `--smoke-reload-fail`: adds a source file that doesn't compile, then Rebuild & Reload; passes when the build fails
  and nothing restarts (no relaunch asked of the supervisor), the error reached the Output panel and the world is
  intact. Removes the file.
- `--smoke-authoring`: after the project screenshot, drives the authoring flows through the editor's tools and fails
  at the first check that doesn't hold. It covers: Add Component and Add Script (plus a script field edit with undo);
  a refused self-link; a linked prefab placed, then refreshed after its source is rewritten; Make Local with undo; Create
  Data Asset, then edit and save it; a rename that rewrites the saved scene's reference; keep a component after
  Play/Stop, then undo it; the unsaved prompt (Cancel, then Don't Save); Save as Prefab (the file, the linked instance
  in place, undo and redo); New Scene (the unsaved prompt, an empty world, an existing file refused) and Save Scene As.
  Then it does Rebuild & Reload and, in the
  restored editor (`--smoke-authoring-reload`): Make Local on the restored linked instance, then Save, keeps its
  children; a rename onto an asset in use is refused and one onto an unused cached asset evicts it, both keeping an
  unsaved edit; then, when the project has a server, it starts Server + 1 client and kills its own process: the
  supervisor checks that no game process survives (`SMOKE PASS: editor crash with Server + Clients running`). It
  needs a project with a `Script` and a `[DataAsset]` type (the templates have `Bob` and `GameSettings`). It writes
  `yeti-editor-addcomponent.png`, `-script`, `-data`, `-keep`, `-unsaved` and `-prefab` (the Save as Prefab dialog)
  screenshots. It saves the startup scene,
  so run it on a scratch project (`--smoke-new`).
- With a project path that isn't trusted yet, the hub smoke screenshots the trust prompt (`yeti-editor-trust.png`),
  then answers Trust and Open.
- `--smoke-publish <rid>`: opens Game > Publish..., screenshots the dialog (`yeti-editor-publish.png`), then publishes
  that RID with an asset pack, the server and version `0.0.1-smoke` to `<project>/dist`, and checks that the client
  folder has `assets.yetipak` and the server folder exists.
- `--smoke-close`: with unsaved changes, asks for the window to close. The prompt's Cancel keeps the editor open; Don't Save
  exits.
- `--smoke-gameplay`: makes the project use 3D physics and navigation, reloads, bakes the navmesh and shows it with the
  Animation Graph panel (`yeti-editor-navmesh.png`, `yeti-editor-animgraph.png`), then restores the project's files.
- `--smoke-packages`: adds 3D physics to a project without it, as the Packages panel does, reloads, changes its gravity in
  the settings form, reloads and checks it (`yeti-editor-package-needed.png`, `yeti-editor-packages.png`,
  `yeti-editor-package-settings.png`). The project keeps the package, so use a scratch one: `--smoke-new yeti-3d`.
- `--smoke-scripts` (with `yeti-3d`): imports the Forest sample's robot, places it, and creates a script for it while the game has
  a mistake in it; then repairs the game and checks after the reload that the script is attached
  (`yeti-editor-create-script.png`, `yeti-editor-script.png`). The project keeps all of it.
- `--smoke-starters` (with `yeti-3d`): makes a small game with the Create menu, adding Gameplay, 3D physics, AI and Navigation
  first, saves it, and plays it with a scripted gamepad: the player collects the coin, passes the door and defeats the enemy
  (`yeti-editor-create-missing.png`, `yeti-editor-starters.png`, `yeti-editor-starters-door.png`,
  `yeti-editor-starters-fight.png`). The project keeps it.
- `--smoke-multiplayer N`: Run Server + N Clients. Waits until the server logs N connections (the clients get
  `--smoke 8`), screenshots `yeti-editor-multiplayer.png`, and stops everything.

**Working the editor from a script:** with `YETI_EDITOR_DRIVE` set to a folder, YetiEditor reads clicks, drags, keys and typing
from `in.txt` in it and writes what each line gave to `out.txt`, through the same input devices a mouse and keyboard fill. A place is
a point or a text on screen (`click "Create Terrain..."`), and `dump` lists every text with its position. The guide "Build
Forest" is checked with it. The commands are in `UiDriver.cs`.

The exit code is 0 for a pass. The output says `SMOKE PASS` or `SMOKE FAIL`. `tests/Yeti.Editor.Tests`
(`YetiEditorSmokeTests`, with `YETI_GUI_TESTS=1`) runs `--smoke-new yeti-2d` with `--smoke-authoring`,
`--smoke-reload`, `--smoke-reload-fail` and `--smoke-publish <this OS's RID>`; the same project has unit tests of the
supervision, relaunch, trust and project-path logic.
