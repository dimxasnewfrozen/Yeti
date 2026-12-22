# Platformer sample

A small complete side-scroller. It started as the showcase for M2 (a Tiled map, 2D physics, sprites and animation, a following camera) and M4 (assets, prefabs, hot reload), and now shows M7's game essentials: a main menu, two levels switched with scene fades, music and sound effects on audio buses, a spatial sound, a pause menu, settings, save/continue, and tweens, timers and coroutines for polish. Since M12 its levels are **editor-authored** (D-043): each level is a scene holding a `TileMap2D` and linked prefab instances, edited in the Yeti editor, with no level-building code.

## Run

```sh
dotnet run --project samples/Platformer.Client                    # play
dotnet run --project samples/Platformer.Server -- --ticks 300     # headless level 1: logs tick, coins and player position
(cd samples/Platformer.Client && dotnet run -- --smoke 3)        # writes platformer-smoke.png (the main menu) and exits
dotnet run --project samples/Platformer.Client -- --editor        # Debug: start in the editor
(cd samples/Platformer.Client && dotnet run -- --editor --open level1.scene.json)  # Debug: edit level 1
```

Hidden checks, run from `samples/Platformer.Client` (they keep saves and settings in a temp folder, not yours):

| Flag | Does |
|---|---|
| `--smoke-menu` | screenshot of the main menu (`platformer-menu.png`) |
| `--smoke-pause` | starts a game, pauses, and screenshots the pause menu and the settings over the level (`platformer-pause.png`, `platformer-settings.png`) |
| `--smoke-flow` | plays new game → coin → goal → level 2 → Save & Quit → Continue → win, logging a check per step (`smoke: ok ...`) and a screenshot mid-fade (`platformer-fade.png`); exit code 1 if a check fails |

## Controls

| | Keyboard | Gamepad |
|---|---|---|
| Run | A/D or Left/Right | left stick |
| Jump (hold for higher) | Space, W or Up | A (bottom face button) |
| Pause | Escape | Start |
| Menus: move / press / back | arrows or WASD, Enter, Escape (or the mouse) | d-pad or stick, A, B |

Sliders move with left/right while focused. In Debug builds, F1 toggles the stats overlay and F2 the editor.

**`ui.submit` and Space:** Space is jump, so the game defines `ui.submit` itself (Enter, keypad Enter, gamepad A) in `Program.cs` *before* adding `ClientPlugin`; `UiPlugin` then keeps that binding instead of adding its default, which includes Space. Gamepad A is both jump and submit, which is safe: menus only have focusable widgets while they are open, and while the game is paused, button presses don't reach the fixed-step `jump` (`Time.Paused`).

## The flow

1. **Main menu** (`menu.scene.json` is the backdrop; the menu itself is UI): Play, Continue (disabled without a save), Settings, Quit.
2. **New game:** type a name in the text field (click it, or move up to it and press Enter; Enter again starts), or just press Start to play as "Player".
3. **Level 1, level 2:** each starts with a "Level N" intro (a coroutine fading text in and out with tweens). Coins pop up as you collect them and the HUD counter bounces (an `Ease.BackOut` tween). A torch in each level plays a looping spatial sound: walk past it and it pans and fades. Touch the red flag to finish: a level-complete jingle, then after a `Timers.After` delay the next level loads with `SceneTransition.Fade`.
4. **You win:** after level 2, the menu comes back with "You win, <name>! You collected N coins."
5. **Pause** (Escape / Start in a level): Resume, Settings, Save & Quit to Menu. The game stops (`Time.Paused`), and so does the Sfx bus (the torch); music and menu sounds go on.

Music crossfades between the menu track and the level track. Gameplay sounds play on the Sfx bus, menu sounds on the UI bus, music on the Music bus.

## Saves and settings

Both live in the per-user data folder, `%APPDATA%\Platformer` on Windows and `~/.config/Platformer` on Linux (`AppConfig.DataDirectory`, D-028):

- `saves/autosave.json`: the `SaveGames` slot `autosave` with the level scene, the player's name and the coins collected *before* that level. It is written when a level starts and on Save & Quit; Continue restarts that level from its beginning. Winning deletes it.
- `settings.json`: `GameSettings` through `Settings<T>`: master, music and effects volume, fullscreen and VSync. Plain JSON, so you can edit it by hand. Sliders and toggles apply at once (to the `AudioPlayer` buses and the `Window`) and are written when you leave the settings panel.

## How it is put together

- **Levels are scenes made in the editor.** `level1.scene.json` holds:
  - the level's root: a `TileMap2D` (layers `decor` and `solid`; `solid` is a **collision layer**, so Yeti.Physics2D builds its merged static boxes) and the `LevelDef` (number, next level, sky color), editable in the inspector;
  - a child `TileMap2D` with the `foreground` layer on draw layer 2, so it draws over the player (layer 1);
  - **linked instances** (`SceneLink`) of the prefabs, at the positions of the old Tiled objects: the player, the coins, the goal, the plank and the torch. A linked instance is saved as a reference: change a prefab and every placed copy follows.
- **Prefabs** (`*.prefab.json`) hold both the gameplay parts and the client's visuals: the player's `Sprite`, the coin's bobbing circle, the goal's flag, the plank's board, the torch's flame and its looping spatial `AudioSource`. A server doesn't have the client's types, so it skips those components when it loads the scenes (it logs each skipped type name once).
- **Scripts** (`LevelScripts.cs`, in the shared project) carry the per-entity behaviour inside the prefabs. Physics raises trigger events on an entity's scripts right after each step (`IScriptHandler<TriggerEnter2D>`):
  - `CoinPickup` counts the coin and removes its instance;
  - `GoalTrigger` completes the level once;
  - `PlankHinge` pins the plank's world hinge (a `Joint2D` with no body B) under the board, wherever the instance was placed.
- **Systems** stay where they fit better: player movement (`PlayerMovementSystem`, fixed step, deterministic for prediction) and the fall respawn. `LevelStartSystem` only reads a level when `SceneManager` switches it in: it fills `Level` (bounds from the tile map, the player and its spawn point) and `Score` (the coin count) and raises `LevelStarted`. The player is the content of its linked instance, so code that needs its world position or teleports it uses Core's `WorldTransforms` helpers (`WorldPosition2D`, `TeleportToWorld`).
- **Switching:** every root of a level scene carries `SceneMember`, so the next Single load deletes the whole level. The camera and the UI canvases are tagged `Persistent` and survive every switch; the score, player name and current level live in resources and in `GameFlow`.
- **Server:** `Platformer.Server` adds only `PlatformerPlugin` and loads `level1.scene.json` at startup. It has no UI, audio or menus, and runs the same scripts and physics.
- **Gameplay events:** the shared code raises `GameEvents` (jumped, landed, coin, goal, level started) from the fixed step; the client hangs sounds, effects and the game flow on them.

## Editor (Debug builds)

Press F2, or start with `--editor`, to open the in-game editor (`EditorPlugin`). The game pauses and shows the hierarchy (left), the assets and stats (bottom), the inspector (right; the player is selected once a level starts) and a toolbar.

**Editing a level.** Start with `dotnet run -- --editor --open level1.scene.json` from this folder (or click the scene's name in the toolbar and type the path). The hierarchy lists the level's map and its linked instances (a chain icon). Move a coin with the gizmo, drag `coin.prefab.json` from the Assets panel into the view to place another, paint tiles with the Tiles panel, edit the `LevelDef` in the inspector, then Save: only the changed lines of the scene file change. Opening a prefab (`coin.prefab.json`) edits it, and every instance follows when it is saved. The editor works on the copies in `bin/Debug/net10.0/assets`; copy the files you changed back into this folder's `assets/` to keep them.

- **View:** the scene is drawn through an editor camera. Middle- or right-drag pans, the wheel zooms, F frames the selection. Game input is off while editing.
- **Select and edit:** left-click an entity in the scene or the hierarchy. W/E/R switch the move/rotate/scale gizmo; hold Ctrl to snap. Edit any component in the inspector; drag a file from the Assets panel onto an asset field. Drag entities in the hierarchy to reparent them (hold Alt to keep the local transform instead of the world one).
- **Undo:** Ctrl+Z, and Ctrl+Y or Ctrl+Shift+Z to redo. Delete and Ctrl+D delete and duplicate the selection.
- **Play/Stop:** Play runs the game with its own cameras and input; Stop returns to the world as it was before Play. The scene's name in the toolbar opens and saves `*.scene.json` files under the asset root (double-click a scene in Assets to open it). F2 returns to the game view.

Stop recreates every entity, so the camera finds the player by query rather than through `Level.Player`; the coin counter (a resource) isn't reset by Stop. The editor is a debugging aid here: the game flow (menus, the level's `GameEvents`) isn't designed around Play/Stop.

## Where things are

| Path | What |
|---|---|
| `../Platformer.Shared/` | Gameplay, which runs on both client and server: starting a level when its scene loads, player movement and respawn (systems), the coin, goal and plank scripts, `GameEvents` |
| `Program.cs` | Client setup: input bindings, plugins, settings, the persistent camera |
| `GameFlow.cs`, `Ui.cs` | Menus, HUD, pause, levels, saves; UI built from entities |
| `GameAudio.cs`, `GameSettings.cs` | Sounds, music and buses; the settings and how they are applied |
| `Presentation.cs` | The player's animation, coin bobbing and pops, torch flicker, the camera |
| `Smoke.cs` | The hidden `--smoke-*` checks |
| `TiledLevelImport.cs` | The hidden `--import-tiled` flag: regenerates the level scenes from the Tiled maps |
| `../Platformer.Server/` | Headless server with the same gameplay, on level 1 |
| `assets/level1.scene.json`, `assets/level2.scene.json` | The level scenes: tile maps, `LevelDef`, linked prefab instances |
| `assets/player.prefab.json`, `coin`, `goal`, `plank`, `torch` | The prefabs. Platformer.Shared copies them, the level scenes and the tileset to the output, so the server gets them too |
| `assets/tiles.tileset.data.json` | The `TileSet` data asset (image, tile size; every tile solid on a collision layer) |
| `assets/level1.tmj`, `assets/level2.tmj`, `assets/tiles.tsj` | The original Tiled maps: the import source for `--import-tiled`, not used at run time |
| `assets/menu.scene.json` | The menu backdrop (client only) |
| `assets/*.png`, `assets/*.wav` | Art, sound effects and the two music loops (mono 22 kHz; music 8-bit, about 400 KB each), all made by `art-src/generate.py` (Python stdlib only). Re-run it after you edit the script |

## Tiled maps: the import source

The levels started as Tiled maps, and the `.tmj` files are kept as the import source. Editing a level in the editor is the normal workflow now; Tiled is the alternative for reworking a map wholesale. After editing `assets/level1.tmj` or `level2.tmj` in [Tiled](https://www.mapeditor.org/) 1.10 or later, run this from this folder:

```sh
dotnet run -- --import-tiled
```

It regenerates `assets/level1.scene.json` and `level2.scene.json` (through `TiledImport`, the same converter as the editor's Tiles panel "Import Tiled Map") and exits. **It overwrites the scenes**, so editor changes to them are lost; it reuses `tiles.tileset.data.json` as it is. What it expects in the map:

- **decor**: tiles drawn behind everything, with no collision.
- **solid**: the collision layer; every tile on it collides, merged into a few static boxes.
- **foreground**: tiles drawn in front of the player, with no collision (moved into its own child map on draw layer 2).
- **objects**, each becoming a linked prefab instance at its position:
  - one point named `spawn`: the player (`player.prefab.json`), which also respawns there after falling off the map;
  - points of class `coin`, `torch` or `plank`: `coin.prefab.json`, `torch.prefab.json`, `plank.prefab.json`;
  - one point named `goal`: `goal.prefab.json`.

The level number, next level and sky color are set in `TiledLevelImport.cs`. The tileset (`tiles.tsj`) has 8 tiles, in this order: grass, dirt, brick, plank, bush, flower, grass tuft, cloud.

## Assets, prefabs and hot reload

Asset paths are relative (`"level1.scene.json"` in the code, `"player.png"` and `"coin.prefab.json"` in the scene files). They resolve against `AssetServer.Root`, which is `<bin>/assets` by default; the build copies the files there.

In Debug builds, hot reload watches that folder. Run the game, then edit and save `bin/Debug/net10.0/assets/tiles.png` or `player.png`: the new pixels swap in under the same handle, and the console logs `Hot reloaded ...`. Edits to the files in this source folder reach the game only after a rebuild. A changed prefab reloads too: its linked instances in the running level are replaced with the new version (runtime state inside them, such as the player's position, starts over).
