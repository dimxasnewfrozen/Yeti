# Getting started

This guide takes you from nothing to a running 2D project in the Yeti editor. It takes about ten minutes.

These guides and the API reference are online at **https://dimxasnewfrozen.github.io/Yeti/**.

You'll:
1. install the .NET SDK,
2. start YetiEditor,
3. make a new 2D project,
4. look around the editor,
5. run the game,
6. and see how to do the same from the command line.

## 1. Install the .NET SDK

Yeti targets .NET 10. Install the **.NET 10 SDK or newer** from [dot.net](https://dotnet.microsoft.com/download). Then check it from a terminal:

```sh
dotnet --version     # 10.0.100 or higher
```

Yeti runs on **Windows and Linux**, and YetiEditor runs on both. There is no macOS editor; publishing offers an
`osx-arm64` cross-publish of a game, but it is untested and unsigned ([Publishing](../PUBLISHING.md)).

## 2. Start YetiEditor

YetiEditor isn't a separate download yet. You run it from a copy of the Yeti repository:

```sh
git clone https://github.com/dimxasnewfrozen/Yeti.git
cd Yeti
dotnet run --project src/Yeti.EditorApp
```

The first build takes a minute. After that, the editor opens on the **project hub**: New project, Open project and Recent.

> [!TIP]
> After one build you can start the editor straight from `src/Yeti.EditorApp/bin/Debug/net10.0/YetiEditor` (`YetiEditor.exe` on Windows).

## 3. Make a 2D project

In the hub's **New project** section:

1. **Name:** `MyGame`. It must be a valid C# identifier: letters, digits and underscores, not starting with a digit.
2. **Location:** a full path to a folder. The project goes in `Location/MyGame`, and that folder must be empty or missing.
3. **Template:** **2D**. It gives you a camera, a ground and a ball that jumps when you press Space.
4. **Engine:** keep **Local engine source**. The project then uses the Yeti source you're running the editor from. (The **NuGet packages** option needs published Yeti packages, which don't exist yet.)
5. Click **Create**.

The hub runs `dotnet new`, builds the project and opens it. Build output streams into the hub; if something fails, the errors stay on screen.

Here's what you get:

| Path | What |
|---|---|
| `MyGame.Shared/` | Your gameplay: components, systems, scripts and the `MyGamePlugin`. It has no graphics code, so a server can run it too. |
| `MyGame.Client/` | The game window. |
| `MyGame.Server/` | The same gameplay without a window. |
| `assets/main.scene.json` | The first scene. |
| `yeti.project.json` | Tells the editor which project, plugin and scene to open. |

> [!NOTE]
> Opening a project **builds and runs its code**. The first time you open a project you didn't create, the hub asks you to confirm. Only open projects you trust.

## 4. A tour of the editor

The editor opens `main.scene.json` in **edit mode**: the game is paused and you look at the world through an editor camera.

### The view

- **Pan:** middle- or right-drag.
- **Zoom:** mouse wheel.
- **Frame the selection:** F.
- **Select:** left-click an entity, or drag a box around several.
- **Gizmos:** W (move), E (rotate), R (scale). Hold Ctrl while dragging to snap to the grid.
- The **2D/3D** toolbar button switches the editor camera.

### Hierarchy (left)

Every entity in the world, as a tree, with an icon for what it is. The **+** button creates something: a ready-made [starting point](gameplay.md) such as a player, or an empty entity. The boxed **+** adds one under the selection. Drag an entity onto another to reparent it; hold Alt to keep its local transform instead of its world position. Right-click an entity for Duplicate, Delete and more.

Entities shown greyed out were made by code, not by you. They're "runtime" entities, and Save leaves them out ([Scenes and prefabs](scenes-and-prefabs.md) explains why).

### Inspector (right)

Shows the selected entity's components. Every field is editable, and every edit can be undone with Ctrl+Z.

- **Add Component** is a searchable list of every component and tag, including your own.
- **Add Script** attaches a C# script. The template's `Bob` script is a good first try: add it to the ball and press Play. **Create script...** at the top of the list writes a new one for you ([Scripts](scripts-and-data-assets.md#creating-one)).

Try it now: select the **Ball**, find `Jumper`, and change `Speed` from 600 to 900.

### Assets (bottom)

The files in your project's `assets/` folder. The editor works on these source files directly, so Save writes into your project, not into `bin/`.

- Double-click a folder to open it; the path above the tiles goes back.
- Click a file to preview it: textures, models, sounds and scenes all have previews.
- **Import...** copies models, images, sounds and other files from your computer into the folder shown. You can also drop them on the window.
- Drag a texture onto a texture field in the Inspector.
- Drag a scene, a prefab or a 3D model into the view, or onto the Hierarchy, to place it.
- Right-click a file to **Rename** it. Every scene, prefab and data asset that refers to it is updated too.
- The **+** button (**Create Data Asset**) makes a typed data file, such as the template's `GameSettings`.

The **Output** panel sits in a tab next to Assets. It shows the log and build output; double-click an error to open the file.

### Tile Map (bottom)

Paints tile maps. With no tile map selected, it offers **Create Tile Map** from a tileset image and **Import Tiled Map**. [Your first 2D game](first-2d-game.md) uses it.

### The toolbar

- **Play / Stop / Pause / Step** run the game inside the editor. Stop puts the world back the way it was before Play.
- To their left: the gizmo tools, World/Local axes, the pivot, and snapping. **Undo** and **Redo** are in the **Edit** menu.
- At the right, the open scene: click its name to open another; the disk (Ctrl+S) saves it.
- **Rebuild & Reload**, **Build & Run** and **Run Server + Clients** are YetiEditor's own buttons, covered below. Hover a button to see its name.

## 5. Run the game

Press **Play** in the toolbar, then Space: the ball jumps. Press **Stop** and the ball is back where it started.

Play runs inside the editor. To run the real game in its own window, use **Build & Run** (the gamepad in the toolbar, or in the **Game** menu). It builds `MyGame.Client` and starts it.

### Change some code

Open `MyGame.Shared/MyGamePlugin.cs` in your code editor and find `JumpSystem`. Make each jump also push the ball to the right:

```csharp
physics.SetVelocity(entities[i], new Vector2(velocity.X + 200, -jumpers[i].Speed));
```

Save the file. Back in YetiEditor the **Reload** button lights up. Press it (or **Ctrl+R**):

1. The editor builds `MyGame.Shared`. If the build fails, the errors show in Output and nothing restarts.
2. If it succeeds, the editor saves the world, restarts itself with the new code (about 4 seconds) and puts the world back.

Press Play and Space again: the ball now hops sideways. Your unsaved scene edits survive the reload, and so do the selection and most of your undo history. [The editor](editor.md#rebuild--reload-ctrlr) explains what's kept and what isn't.

## 6. The command line alternative

You don't need the editor to make or run a Yeti game. The same templates work with `dotnet new`. Install them once from your Yeti checkout:

```sh
dotnet new install templates/content
```

Then make a game. Until the Yeti packages are published, point the project at your checkout's `src` folder with `--YetiSource`:

```sh
dotnet new yeti-2d -n MyGame --YetiSource /path/to/Yeti/src     # also yeti-3d and yeti-net
cd MyGame
dotnet run --project MyGame.Client                  # the game
dotnet run --project MyGame.Client -- --editor      # start in the in-game editor (Debug builds)
dotnet run --project MyGame.Server -- --ticks 300   # headless, exits after 300 fixed ticks
```

In Debug builds the client includes the **in-game editor**: press **F2** to switch between playing and editing, and **F1** for the stats overlay. It has the same panels as YetiEditor, minus the project features (Reload, Run, Server + Clients).

To open a command-line project in YetiEditor, use **Open project** in the hub and pick its folder or its `yeti.project.json`.

## Next steps

- [Build Forest, step by step](build-forest/index.md): a 3D game made in the editor, click by click, starting with an empty project.
- [Your first 2D game](first-2d-game.md): build a tiny platformer.
- [Your first 3D scene](first-3d-scene.md): lights, shadows, models and 3D physics.
- [ECS basics](ecs-basics.md): how entities, components and systems fit together.
- [Testing your game](testing.md): headless gameplay tests with `Yeti.Testing`.
- [Coming from Unity, Godot or Unreal](coming-from-unity-godot-unreal.md): if you know another engine.
- `templates/README.md` and `src/Yeti.EditorApp/README.md` in the repository have every template parameter and editor detail.
