# The editor

Yeti's editor comes in two forms that share the same panels and tools:

- **YetiEditor** (`src/Yeti.EditorApp`): the standalone app with a project hub, Rebuild & Reload, Run, and Run Server + Clients. This is where you'll spend most of your time.
- **The in-game editor**: `EditorPlugin` inside your game's client, in Debug builds. Press **F2** to switch between playing and editing, or start with `--editor`. Handy for poking at a running game.

Both edit the same runtime: the editor runs your real game code, not a separate editor-only version of it.

[Getting started](getting-started.md) has a tour of the panels. This page is the reference.

## The window

**The toolbar**, left to right:

- **Menus.** In YetiEditor, **File** and **Game** come first; the in-game editor has its own **File**. **Edit** has Undo, Redo, Cut, Copy, Paste, Duplicate, Delete, **Align** (align and distribute two or more selected entities), **Align With View** (put the selected object, such as the game's camera, where you are looking from), **Drop to Ground** (put the selected objects on what is under them) and **Make Solid** (give them colliders like their models, with the 3D physics package). **View** has the grid, the game's HUD and whether particles move while you edit, and the UI zoom ([below](#shortcuts)). **Window** opens and closes panels.
- **Move, Rotate, Scale**, then **World/Local** (the gizmo's axes) and **Centre/Active** (its pivot).
- **Snap** (the magnet) and, next to it, the arrow with the snap steps. Hold Ctrl while dragging to invert it.
- **3D/2D** switches the editor camera.
- **Play/Stop, Pause and Step.** The text after them says whether the game is playing or paused, and what the last command did.
- **YetiEditor's buttons:** Rebuild & Reload, Build & Run, and Run Server + Clients. They're in the Game menu too.
- **The open scene**, with a `*` while it has unsaved changes. Click it to type the path of another and open it. The disk saves.

Hover a button to see what it does and its shortcut. When the window is too narrow for the whole toolbar, at a high zoom say, the menus and YetiEditor's buttons fold into one menu (the three lines).

**The Hierarchy** shows an icon for what each entity is: a light, a camera, a prefab. Hover a row to see its components; the search box looks through names and components. A chain at the right marks a linked prefab or scene, a pencil a part of one that differs from its prefab, and `</>` with a grey name an entity that your code made, which isn't saved.

**The Inspector** starts with the entity's icon, its name (click to edit it) and what it is to the scene file, such as **prefab**. Each component is a section you can collapse. Drag a number to change it, or double-click to type one (sliders too). A field that has a range is filled up to its value. Click a colour to open the picker.

**Assets** shows one folder at a time as tiles. Double-click a folder to go in, and click a folder in the path to go back. The button next to the filter switches to a list of all folders and remembers your choice.

Drag a tab to dock its panel elsewhere. The layout is saved.

## Shortcuts

All of these are settings in `EditorConfig.Keys` (and `EditorConfig.Tiles` for the tile tools), so a game can change them. YetiEditor uses the same defaults.

| Keys | Does |
|---|---|
| **F2** | In-game editor only: switch between the game and the editor |
| **F1** | Stats overlay (`DebugOverlayConfig.ToggleKey`; hidden at start unless `StartVisible`) |
| **W / E / R** | Move / rotate / scale gizmo |
| **F** | Frame the selection |
| Ctrl while dragging | Snap to the grid |
| Click, Ctrl/Shift+click, drag a box | Select, add to the selection, box select |
| **Ctrl+Z**, **Ctrl+Y** or **Ctrl+Shift+Z** | Undo, redo |
| **Ctrl+D**, **Delete** | Duplicate, delete the selection |
| **Ctrl+C / Ctrl+X / Ctrl+V** | Copy, cut, paste (as scene JSON, through the system clipboard) |
| **Ctrl+Shift+V** | Paste at the cursor |
| **Ctrl+= / Ctrl+- / Ctrl+0** | Editor UI zoom in / out / reset (saved between sessions) |
| **End** | Drop the selected objects to the ground |
| **Ctrl+S** | Save the scene, and every open file with unsaved changes (`EditorKeys.SaveScene`) |
| **Ctrl+R** | YetiEditor only: Rebuild & Reload (`EditorKeys.RebuildAndReload`) |
| **B / E / U / G / I** | Tile tools: paint, erase, rectangle, fill, pick (while a tile map is selected in a 2D view; see [Tile maps](tile-maps.md)) |
| **Esc** | Tile, terrain and scatter tools: back to Select ([Painting tools](painting-tools.md)) |

**The view:** middle- or right-drag pans; the wheel zooms. In 3D, right-drag orbits, middle-drag pans, and the wheel moves towards what is under the cursor. The view stays above terrains. Game input is turned off while you're editing.

**The View menu:** the grid, **Camera's Look** (the 3D view shows the sky and post-processing of the game's camera), **Hide HUD** (the game's immediate `Draw.Screen` drawing; UI canvases stay), **Game View** (F2), UI zoom, and:

- **Physics > Joints** draws every acting physics joint (anchors, axes, limits, lengths) in edit mode and during Play.
- **Physics > Controllers** draws every character controller, not only the selected ones (see [Gameplay tools](#gameplay-tools)).
- **Navigation** draws the navmesh, its links, the agents and their paths.

The Physics entries are there when the game uses `Yeti.Physics2D` or `Yeti.Physics3D`, and Navigation when it uses `Yeti.Navigation`.

**The hierarchy:** drag to reparent (keeps the world position; hold Alt to keep the local transform instead). Right-click for Duplicate, Delete, **Save as Prefab...**, Make Local and Open Source Scene.

**Placing things:** drag a scene, a prefab or, in 3D, a **model** from Assets into the view. In 3D it lands on the surface under the cursor: a mesh, a model or a terrain. A model becomes an object with a `ModelRenderer`, and an `Animator` that plays its idle (or first) animation when the file has any. In 2D you can also drop a texture to make a sprite. Drop any of them on the Hierarchy instead to place it in the middle of the view, or on an object to put it under that one. Hold Alt while you drop a scene or prefab in the view to place an unlinked copy. In 3D, drop a [material file](rendering-and-shadows.md#material-files) on an object to give it that material.

## Creating things

The **Create** menu, and the **+** in the Hierarchy, make ready objects to build on: a player, an enemy, a pickup, a door, a lift and more ([Ready-made behaviours](gameplay.md)). They appear on the surface in the middle of the view, between the panels, in the 2D or 3D kind by the view you are in, as one undo step. When one needs packages the project doesn't have, the editor offers to add them first. **Create > UI** has the pieces of a HUD, and whole [menus](menus.md).

**Empty Entity** makes a plain one, with only a place. A game adds its own with [`EditorExtensions.AddCreateItem`](#extending-the-editor).

## Controls

**Window > Input** edits the game's actions and their keys, buttons and sticks, saved as `assets/controls.input.json`. See [Controls](gameplay.md#controls).

## Importing files

**Import...** in the Assets panel opens your system's file dialog and copies the files you choose into the folder shown. Dropping files or folders on the window from Explorer or a file manager does the same.

- What a file needs comes along: a `.gltf`'s buffers and textures, and an `.obj`'s materials.
- When the project has another file with that name, the editor asks whether to **Replace** it, **Keep Both** or **Cancel**.
- Yeti says so when it can't use a file, and what to do instead. For a `.blend`, export a `.glb` from Blender.

The folder button beside an asset field in the Inspector lists the project's files that fit it. **Import...** at its top brings in a new one and puts it in the field.

## The Inspector

The Inspector shows the selected object's components and scripts. Field names are written as words: `AmbientIntensity` reads **Ambient intensity**. Hover one for its help: what it does, its limits, and its name in code. Searches find both spellings.

**Right-click a field's name** to set it back to its default. **Right-click a component's or script's header** for:

| Menu item | Does |
|---|---|
| **Copy Values** | Copies the whole component |
| **Paste Values** | Gives those values to the same component on another object. On any other component's menu, and on **Add Component**, it reads **Paste (name)** and adds the copied component |
| **Reset to Default** | Sets every field to what a new one starts with |
| **Remove Component** | Takes it off the object |

Each is one undo step.

In a linked prefab, a bar marks what differs from the prefab, and the same menus have **Revert to Prefab** and **Apply to Prefab**: see [Change one instance of a prefab](scenes-and-prefabs.md#change-one-instance-of-a-prefab).

### Several objects at once

Select several objects (Ctrl+click, or drag a box) and the Inspector edits all of them. It shows the components, tags and scripts they all have, with the values of the last one you selected. A field reads **—** where they differ.

- **An edit changes only that field**, on every object, down to one axis of a vector.
- **Dragging a transform's numbers** moves, turns or scales each object by the same amount, so they keep their arrangement. Typing a number gives it to all of them.
- **Set All to This Value**, in a field's right-click menu, gives the others the value of the object the Inspector shows.
- Adding, removing, pasting and resetting work on all of them, and each is one undo step.

Read-only objects in the selection (replicated ones, in a networked game) are left out. A game's own inspector drawer (`AddInspector`) shows the last object's values without the **—** marks; its edits reach every object all the same.

### Fields of your own

Attributes on your fields set the slider, the unit and the help: see [How fields look in the Inspector](scripts-and-data-assets.md#how-fields-look-in-the-inspector).

## Packages

Physics, navigation, AI, dialogue, networking and Tiled maps are packages: a game only has the ones it uses. In YetiEditor, **Packages** (a tab beside the Inspector, also **Game > Packages...**) lists them with what each is for.

- **Add** puts a package in your project, builds, and reloads with your scene as it was. It needs no code. What belongs together comes together: with both 3D physics and Navigation in the project, navmeshes bake from your colliders.
- **Settings** are the form under an added package. Hover a name for its help. **Save and Reload** saves them with the project, and the game, the server and the editor all use them.
- **Remove** first lists the scenes, prefabs, data assets and code that still use the package.
- **If the game doesn't build after a change**, the panel says why. **Undo the Change** puts your files back; **Keep It** leaves them for you to fix.

You can also start from an object. Search "rigid body" in **Add Component** and add it: if the project doesn't have 3D physics, the component says so and has a button that adds the package. A scene that uses a missing package says so when it opens, and the package is marked in the panel.

### What it changes in your project

| File | What |
|---|---|
| `yeti.project.json` | `"packages"`: what you added, and the settings that differ from the defaults |
| the `.csproj` files | the references, written the way your project already writes them |
| `YetiPackages.g.cs` | generated code that adds the plugins; the editor writes it, so don't edit it |

Keep all three in source control. The published game needs neither the editor nor `yeti.project.json`. If you edit `"packages"` by hand or merge it, the editor updates the other files the next time it opens or reloads the project.

### Doing it in code

A package is a reference and a plugin, so you can add one yourself. In the shared project:

```xml
<YetiReference Include="Yeti.Physics3D" />
```

and in your plugin's `Build`:

```csharp
app.AddPlugin<Yeti.Physics3D.Physics3DPlugin>();
```

Code and the panel work together, and code wins:

- The panel shows such a package as **added in code**. It doesn't add or remove it, but you can still use the settings form.
- Settings you pass to the plugin (`new Physics3DPlugin(new Physics3DConfig { ... })`) are used instead of the form's.
- A plugin is never added twice. The panel's are added when the app starts, after everything your code adds.
- When your `Build` needs something from a package, such as `PhysicsWorld3D`, call `app.AddPlugin<Physics3DPlugin>()` first, also if you added the package in the panel. It uses the form's settings.
- `AppConfig.UseProjectPackages = false` leaves the panel's packages out of one app, such as a test.

## The scene's look

**Window > Lighting** edits how the open scene looks: ambient light, fog, shadows, contact shadows, wind, ray tracing and default post-processing. It is saved with the scene. See [A scene's look](rendering-and-shadows.md#a-scenes-look).

## Gameplay tools

The editor finds the optional packages at run time, so these tools appear only when your game uses them.

### The Animation Graph panel

**Window > Animation Graph** edits an animation graph (`.animgraph.data.json`, see [Animation](animation.md#animation-graphs)). It opens the graph selected in Assets (or **Open in Animation Graph** in its inspector), or the one the selected entity's `AnimationGraphPlayer` plays. **New** creates a graph at the path next to it, and the selected character plays it if it has none yet.

- **The canvas** shows one layer: states as nodes, transitions as arrows, the **Any State** node for `From: "*"` transitions, and the **Entry** marker pointing at the state the layer starts in. Blend-tree states are tinted.
  - Drag nodes to arrange them. Middle-drag pans, the wheel zooms, and **Frame All** (right-click empty space) fits the layer.
  - Right-click empty space to add a state (empty, playing a clip, or with a new blend tree). Right-click a state for **Add Transition** (then click the target), **Set as Entry**, **Play** and **Delete State**. Right-click an arrow to delete it.
  - Click a node or an arrow to edit it on the right.
- **A state:** its name (renaming updates every transition), the clip (a list of the character's clips) or blend tree, speed and speed parameter, loop and mirror, and its transitions.
- **A transition:** from, to, the conditions (a parameter, the test, and the value for comparisons), exit time, duration, offset, interruption and the order transitions are tried in.
- **The left column:**
  - **Layers:** add, reorder and remove them. Each layer above the base has a weight, a weight parameter, a blend mode, and a **mask** picker. The picker shows the character's bone tree: tick **B** for a bone alone, or **R** for a bone and everything below it.
  - **Blend trees:** a 1D tree shows its thresholds on a strip, and a 2D tree its children on a plot. Both show each child's weight live, at the character's parameter values, or wherever you drag the preview cross. Drag a 2D point to move that child.
  - **Parameters:** the character's `AnimationParameters`, editable.
- **Live:** while the character's graph runs, its current state is highlighted, with a bar for its normalized time and the transition in progress filling its arrow. **Play**, a double-click or the **Scrub** slider jump to a state with `Animators.PlayState`.

The character is the selected entity with an `Animator`, or else the first entity playing the graph. Edits are undoable with Ctrl+Z like any other edit, and they're recorded during Play too, because Stop doesn't undo asset changes. Saving the scene saves the graph too; the panel also has its own **Save** (`DataAssets.Save`) and **Revert**. Node positions are kept in a sidecar file next to the graph, `<name>.animgraph.layout.json`, so the graph itself stays clean. Commit both files.

### Character controller gizmos

Selecting an entity with a `CharacterController2D` or `CharacterController3D` draws it:

- its shape at the entity's position plus `Offset`, turned to `Up`;
- the `StepHeight` band (orange) and the `SnapToGround` band (violet) at its feet;
- while grounded, `GroundNormal` at `GroundPoint` (yellow);
- the normals of its recent `ControllerHits` (red).

**View > Physics > Controllers** draws every controller, including during Play. The colours are `EditorConfig.Colors` settings (`Controller`, `ControllerStep`, `ControllerSnap`, `ControllerGround`, `ControllerHit`). The Inspector shows `SlopeLimit` as a slider in degrees.

A physics world keeps only the hits of the last `Move`, so the editor samples them once per frame. With several controllers, only the one moved last shows its hits in a given frame.

### Navigation

**View > Navigation** draws the navmesh's triangles (coloured by area), its outline, off-mesh links as arcs, every agent with its steering target and path, and a 2D grid's blocked and costly cells.

The **Navigation** panel (Window menu) bakes the navmesh:

1. Set the agent radius, height, max climb, max slope and cell size.
2. Press **Bake**. It runs `NavMesh3D.BakeAsync()` in the background, from the scene's static colliders (with `NavigationPhysics3DPlugin`) and `NavOffMeshLink` components, and shows progress and errors.
3. The result is written to `<scene>.navmesh` next to the open scene, for example `levels/arena.navmesh` for `levels/arena.scene.json`.
4. **Use this navmesh** loads that file into the running navmesh and follows changes to it.

Your game loads the file the same way, with `NavMeshAsset.Load` and `NavMesh3D.Use` ([Navigation](navigation.md)).

During Play, **Click to set destination** (in the panel) sends the selected agents to the point you click. The click is snapped to the nearest navmesh point.

### The Dialogue panel

With the optional `Yeti.Dialogue.Editor` package, **Window > Dialogue** edits dialogue assets (`.dialogue.data.json`) on a node canvas, checks them, and plays them from any node. See [Dialogue](dialogue.md#the-dialogue-panel).

### The Profiler

**Window > Profiler** shows where each frame's time goes. It's built on the public extension API, like a game's panel.

- **Profile** turns the app's `FrameProfiler` on. Off (the default), profiling costs one flag test per phase and nothing per system.
- On, the app times every phase and every system with a high-resolution timestamp and allocates nothing after the first frame. The client also times its render passes: shadows, the scene, and post-processing.
- **GPU timings** adds the GPU time of those passes. It reads them back a few frames later, so it never stalls. It works on native Vulkan and raylib. SDL3 has no GPU timers, so it shows "GPU n/a"; there, measure a feature's cost with the A/B [frame-time probe](rendering-performance.md#measuring-what-a-feature-costs) instead.
- **The graph** shows frame times over the history, the last 120 frames by default (`FrameProfiler.HistoryLength`).
- **The table** lists each phase with its systems under it, then the render passes (CPU, then GPU), then your own scopes. Each row has the last, average, min and max milliseconds per frame. **Sort by average** puts the costliest systems first. FixedUpdate sums its steps.
- **Capture** records every scope of the next N frames. When they're in, it saves them as a Chrome trace (`profiler-capture.json` by default). Open the file in `chrome://tracing`, `ui.perfetto.dev` or Speedscope.

While the profiler is on, the **F1 overlay** adds a summary below the stats: the frame time (last, average, max), the render passes' CPU and GPU totals, and the five costliest systems on average.

Your game can measure its own work and capture from code. That works in Release builds and on servers too, since the profiler is part of Core:

```csharp
var profiler = app.Profiler;
var pathfinding = profiler.Register("Game.Pathfinding");
profiler.Enabled = true;
using (profiler.Scope(pathfinding))
{
    // ... the work to measure
}
var stats = profiler.GetStats(pathfinding);
profiler.StartCapture(frames: 2);
profiler.WriteChromeTrace(trace); // SaveChromeTrace("capture.json") writes a file
```

Scopes nest up to 64 deep; a deeper one isn't timed, and its `End` is ignored too, so it never closes an outer scope. Timestamps are wall-clock time, so the profiler only measures: it never feeds the simulation. `samples/Sandbox3D.Client --profiler` turns it on and saves 120 frames to `sandbox3d-profile.json`.

## Play and Stop

**Play** snapshots the world in memory and runs the game: your systems, scripts, physics and cameras. **Stop** throws away everything that happened and restores the snapshot. **Pause** and **Step** freeze the game and advance it one fixed step at a time.

Scripts don't run in edit mode, only during Play.

### Keeping changes made during Play

Tuning values while the game runs, then losing them on Stop, is a classic pain. In Yeti you pick what to keep:

- **A component:** right-click its header in the Inspector and choose **Keep component values after Stop**.
- **A script:** **Keep script values after Stop** in the script section's menu.
- **A whole entity:** right-click it in the Hierarchy and choose **Keep entity state after Stop**.

The Inspector lists what's kept, and the Stop button reads **Stop (keep)**. When you stop, the editor restores the snapshot and then re-applies the kept values to the same entities (matched by their scene id), as one undoable step. Children and hierarchy changes aren't kept.

## Saving

**Save** (File > Save Scene, the disk in the toolbar, or Ctrl+S) writes the open scene: only the entities you placed, not the ones your code made ([Scenes and prefabs](scenes-and-prefabs.md#authored-and-runtime-entities) explains this).

The **File** menu also has:

- **New Scene...** asks for a path inside the asset folder, such as `levels/level3.scene.json`, writes an empty scene there and opens it. If the open scene has unsaved changes, it asks first. It won't overwrite an existing file.
- **Save Scene As...** saves the open scene under a new path, and you go on editing the new file.

**Save as Prefab...** (right-click an entity in the Hierarchy) writes that entity and its children to a `.prefab.json`, with the entity at the origin, then puts a linked instance of the new prefab where it was: same parent, position, name, id and place among its siblings. References from the rest of the scene to the entity (a script's `Entity` field, a joint's body) now point at the new instance's root; references to its children, which are now read-only prefab content, can't be kept. It's one undo step; undo brings the original entities back and leaves the file. Linked content can't be saved this way (open its source scene instead).

`EditorConfig.ShowFileMenu = false` hides the in-game editor's File menu.

YetiEditor edits your project's source `assets/` folder directly. The in-game editor works on the copies in `bin/.../assets`, so copy any files you change back to your source folder.

The window title shows `*` while the scene has unsaved changes. Opening another scene, switching projects, exiting and reloading all ask **Save / Don't Save / Cancel** first (`EditorConfig.ConfirmUnsavedChanges`). That includes the window's close button (X) and Alt+F4, in both YetiEditor and the in-game editor; in YetiEditor it also asks before stopping a publish that's running.

### Opening a scene

**Open** (and **New Scene**) replaces the world with the scene file, with two exceptions:

- **Play stops first.** Opening during Play restores the pre-Play snapshot, then opens the file.
- **Your game's persistent roots stay.** Root entities tagged `Persistent` that your code made (a camera, a UI root, a music player) survive, as they do across a `SceneManager` level change. Persistent entities that came from a scene file are replaced, since the new file brings its own copy.

## Rebuild & Reload (Ctrl+R)

When you change code in your gameplay project, the editor notices and the **Reload** button lights up. Press it, or Ctrl+R:

1. **Build.** The editor builds your gameplay project (`<Game>.Shared`) while it keeps running. The output goes to the Output panel. If the build fails, the errors stay there (double-click one to open the file) and nothing restarts.
2. **Save the session.** It stops Play, saves the whole world to `.yeti/session.scene.json`, and saves the open scene's path, the editor camera and the window size to `.yeti/session.json`. It also stops any games it started.
3. **Restart.** The editor process exits, and the small supervisor process you launched starts a fresh one. The new process loads the engine and your new game DLL first, then restores the world, camera and window.

It takes about four seconds on the 2D template; the Output panel prints the timing of each reload.

**Kept:** the world, including unsaved edits and which entities are authored; the open scene and whether it had unsaved changes; the editor camera; the window size; the **selection**; and the **undo history**, as far as it can be carried over.

**Undo across a reload:** the history is saved to `.yeti/session.history.json` and matched to entities by their authored id. Component edits, tag changes and reparenting carry over. Creating, deleting, pasting, Make Local, script edits and edits inside a linked prefab don't (the changes themselves are kept), so undo after a reload goes back as far as the most recent step of that kind; it and everything older are dropped (redo works the same way). If the history file doesn't match the restored world, it's dropped with a warning and the world is still restored.

**Lost:** Play state (Stop first), the window position, the undo steps that can't be carried, and anything a scene file can't store (for example, handles to assets made in code).

### Why a restart?

The ECS library under Yeti builds its table of component types once per process, when the first world is created. A game DLL loaded later can't add new types to it, and a loaded DLL can never be unloaded. So instead of reloading code inside the running editor, YetiEditor restarts itself quickly and carries the world across. One consequence: your game and the editor must be built against the same Yeti version.

If a reload never comes back, for example because your new code throws on startup, the supervisor reopens the hub with the error. Your unsaved changes are still in the session file: the next time you open the project, the editor offers to restore them.

## Running the game

- **Game > Build & Run** (the gamepad in the toolbar) builds the client project and starts the game in its own window.
- **Game > Run Server + Clients...** (also in the toolbar) starts a headless server and N clients connected to it. See [Multiplayer](multiplayer.md).
- **Game > Add Tests** makes a test project with a first test in it, and is **Game > Run Tests** from then on: the results are in **Output**. See [Testing](testing.md).
- **Game > Stop Running Games** stops them. They're also stopped when you reload, switch projects or exit, and even if the editor crashes.

## Publishing

**Game > Publish...** builds a ready-to-ship copy of your game: a self-contained client per platform (`win-x64`, `linux-x64`; `osx-arm64` is offered but untested and unsigned), the headless server with a Dockerfile, optionally one `assets.yetipak` instead of loose asset files, and a zip per folder. It runs the same Yeti.Build target as the project's `publish.cmd` and `publish.sh`, and streams the output into the Output panel. [Publishing](../PUBLISHING.md) has the details.

- **One thing at a time.** Publish waits until a build, run or reload has finished, and Build & Run, Run Server + Clients and Rebuild & Reload are off while a publish runs.
- **Cancel Publish** (the same menu item while it runs) stops it at once, with every process it started. Reloading, switching projects or exiting during a publish asks first.
- **Open Publish Folder** opens the last publish that finished. A failed or cancelled one isn't offered: its folders are incomplete.
- The output folder defaults to `dist/` in the project. It can't contain `;`, `"`, `%`, `$` or `@`, has to be writable, and you get a warning if it's inside the asset folder (the next publish would ship the last one).

## Settings

`EditorConfig` holds every key, colour, the grid, gizmo and camera defaults, and the undo and clipboard limits. Pass it to `EditorPlugin` in your client's Debug build:

```csharp
#if DEBUG
app.AddPlugin(new Yeti.Editor.EditorPlugin(new Yeti.Editor.EditorConfig
{
    ScenePath = "main.scene.json",
    StartInEditMode = true,
}));
#endif
```

## How the editor draws

The editor runs on whichever backend the game uses. Text is [Inter](https://github.com/rsms/inter) and the icons are Font Awesome 6 Free Solid; both are SIL OFL 1.1 and embedded in `Yeti.Editor` with their licences. Fonts are rebuilt at the size the display and zoom need, so text stays sharp.

Every colour and size of the panels is in one theme, so your panels match the editor without any styling. `DebugOverlayConfig.DarkTheme = false` uses Dear ImGui's light colours instead. The viewport's colours (gizmos, selection, grid) are `EditorConfig.Colors`.

## Extending the editor

Games can add their own panels, inspector drawers, menu items, toolbar buttons, viewport gizmos and per-frame hooks through the `EditorExtensions` resource. Extensions draw with `EditorGui`, a small widget API in Yeti types, and edit through `EditorContext`, so their changes are undoable. One that edits files of its own writes them in `EditorExtensions.AddSaveHook`, so that Ctrl+S saves them, and calls `EditorContext.MarkUnsaved` when it has something to save. The editor's own Scene Settings panel is built this way.

Editor code needs `Yeti.Editor`, which is a client-only Debug package. Put it in your client project behind `#if DEBUG`:

```csharp
#if DEBUG
using Yeti;
using Yeti.Editor;

/// <summary>A panel that shows and resets the coin count.</summary>
sealed class ScorePanel : IEditorPanel
{
    public string Title => "Score";

    public void Draw(EditorContext context)
    {
        var score = context.App.Resources.Get<Score>();
        context.Gui.IntField("Coins", ref score.Coins);
        if (context.Gui.Button("Reset")) score.Coins = 0;
    }
}
#endif
```

Register it after `EditorPlugin` has been added:

```csharp
#if DEBUG
var editor = app.Resources.Get<EditorExtensions>();
editor.AddPanel(new ScorePanel(), EditorDock.Right);
editor.AddMenuItem("Tools/Reset score", ctx => ctx.App.Resources.Get<Score>().Coins = 0);
editor.AddInspector<Health>((EditorContext ctx, Entity e, ref Health h) => ctx.Gui.IntField("HP", ref h.Value));
#endif
```

| Extension point | Method |
|---|---|
| A dockable window | `AddPanel(IEditorPanel, EditorDock)` |
| Custom inspector for a component | `AddInspector<T>(ComponentDrawer<T>)` |
| Custom widget for a field type | `AddFieldDrawer<T>(FieldDrawer<T>)` |
| A menu item (with an optional shortcut) | `AddMenuItem(path, onClick, EditorShortcut)` |
| A toolbar button or toggle | `AddToolbarButton(label, onClick, tooltip, isOn)` |
| An icon for entities with a component | `AddEntityIcon<T>(icon)`, one Font Awesome 6 Free Solid character |
| Drawing in the viewport | `AddGizmo(IEditorGizmo)`, mapping positions with `context.Viewport` |
| Code that runs every editor frame | `AddUpdate(Action<EditorContext>)` |

To change a component through undo from your own code, call `context.SetComponent(entity, value)` rather than writing to the entity directly.

An extension that edits something other than the scene (an asset of its own, its own settings) records each edit with `context.Execute(apply, revert, mergeKey)`: it runs `apply` now, and Ctrl+Z and Ctrl+Y run `revert` and `apply` in the editor's one history. Make both set whole states (snapshots), so edits with the same `mergeKey` (typing into one field) merge into one step. These edits don't mark the scene unsaved and are recorded during Play too. The Dialogue panel ([Dialogue](dialogue.md#the-dialogue-panel)) is built this way.

### Extensions in YetiEditor

The registration above runs in your client, so it reaches the in-game editor (F2). YetiEditor doesn't run your client; it loads your gameplay project. To give YetiEditor your extensions, put them in an **editor project** and name it in `yeti.project.json`:

1. Make a class library next to the others, for example `MyGame.Editor/MyGame.Editor.csproj`. It references the gameplay project and the editor package, and nothing references it (the client and server never ship it):

   ```xml
   <Project Sdk="Microsoft.NET.Sdk">
     <ItemGroup>
       <ProjectReference Include="../MyGame.Shared/MyGame.Shared.csproj" />
       <YetiReference Include="Yeti.Editor" />
     </ItemGroup>
   </Project>
   ```

2. Put your panels in it, and a plugin that registers them:

   ```csharp
   using Yeti;
   using Yeti.Editor;

   namespace MyGame.Editor;

   public sealed class MyGameEditorPlugin : IPlugin
   {
       public void Build(App app) =>
           app.Resources.Get<EditorExtensions>().AddPanel(new ScorePanel(), EditorDock.Right);
   }

   sealed class ScorePanel : IEditorPanel
   {
       public string Title => "Score";

       public void Draw(EditorContext context)
       {
           var score = context.App.Resources.Get<Score>();
           context.Gui.IntField("Coins", ref score.Coins);
           if (context.Gui.Button("Reset")) score.Coins = 0;
       }
   }
   ```

3. Add `editorPlugins` to `yeti.project.json`:

   ```json
   "editorPlugins": {
     "project": "MyGame.Editor/MyGame.Editor.csproj",
     "types": ["MyGame.Editor.MyGameEditorPlugin"]
   }
   ```

YetiEditor then builds the editor project (which builds the gameplay project too), loads both before the first world, and adds each listed plugin after its own `EditorPlugin`, so `EditorExtensions` is there when they build. Rebuild & Reload picks up changes to either project. A plugin type needs a public parameterless constructor. To use the same extensions in the in-game editor, add the editor project to your client's Debug build and add the plugin after `EditorPlugin` there.

### Playing the whole game in YetiEditor

For the same reason, Play in YetiEditor lacks whatever only your client's `Program.cs` adds: the camera, the controls, the HUD, sounds. Client-only components in a scene are skipped too, with a warning in Output that no loaded type matches them. To play the whole game there:

1. Move those systems from `Program.cs` into a public plugin in the client project, with a public parameterless constructor. `Program.cs` adds it after the gameplay plugin.
2. Name the client project and that plugin under `editorPlugins`:

   ```json
   "editorPlugins": {
     "project": "MyGame.Client/MyGame.Client.csproj",
     "types": ["MyGame.Client.MyGameClientPlugin"]
   }
   ```

The plugin's `Phase.Update` systems also run while you edit. Entities they create come back as new ones after Stop, so tag them and find them by tag. Reset anything kept in resources on `App.WorldRestored`. The Wildwood sample does all of this (`HuntClientPlugin`).

## See also

- [Painting tools](painting-tools.md): the tile map, terrain and scatter brushes.
- `src/Yeti.EditorApp/README.md` in the repository: the hub, the project file, crash handling and the reload model in full detail.
- API: [EditorExtensions](xref:Yeti.Editor.EditorExtensions), [EditorConfig](xref:Yeti.Editor.EditorConfig), [EditorGui](xref:Yeti.Editor.EditorGui).
