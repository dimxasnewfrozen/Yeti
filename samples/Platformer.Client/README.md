# Platformer sample

A small complete side-scroller. It started as the showcase for M2 (a Tiled map, 2D physics, sprites and animation, a following camera) and M4 (assets, prefabs, hot reload), and now shows M7's game essentials: a main menu, two levels switched with scene fades, music and sound effects on audio buses, a spatial sound, a pause menu, settings, save/continue, and tweens, timers and coroutines for polish.

## Run

```sh
dotnet run --project samples/Platformer.Client                    # play
dotnet run --project samples/Platformer.Server -- --ticks 300     # headless level 1: logs tick, coins and player position
(cd samples/Platformer.Client && dotnet run -- --smoke 3)        # writes platformer-smoke.png (the main menu) and exits
dotnet run --project samples/Platformer.Client -- --editor        # Debug: start in the editor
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

- **Scenes:** a level is a tiny scene, `level1.scene.json`, holding one `LevelDef` (its map asset, number, next level, sky color). When `SceneManager` switches it in, the shared `LevelBuilderSystem` builds the map, colliders, coins, goal and player. Everything it builds is a root, so the next Single load deletes it again. The camera and the UI canvases are tagged `Persistent` and survive every switch; the score, player name and current level live in resources and in `GameFlow`, so the player and HUD are rebuilt or refilled per level.
- **Server:** `Platformer.Server` adds only `PlatformerPlugin` and loads `level1.scene.json` at startup. It has no UI, audio or menus; client-only components in scene files are skipped.
- **Gameplay events:** the shared code raises `GameEvents` (jumped, landed, coin, goal, level started) from the fixed step; the client hangs sounds, effects and the game flow on them.

## Editor (Debug builds)

Press F2, or start with `--editor`, to open the in-game editor (`EditorPlugin`). The game pauses and shows the hierarchy and stats (left), the inspector and asset browser (right; the player is selected once a level starts) and a toolbar.

- **View:** the scene is drawn through an editor camera. Middle- or right-drag pans, the wheel zooms, F frames the selection. Game input is off while editing.
- **Select and edit:** left-click an entity in the scene or the hierarchy. W/E/R switch the move/rotate/scale gizmo; hold Ctrl to snap. Edit any component in the inspector; drag a file from the Assets panel onto an asset field. Drag entities in the hierarchy to reparent them (hold Alt to keep the local transform instead of the world one).
- **Undo:** Ctrl+Z, and Ctrl+Y or Ctrl+Shift+Z to redo. Delete and Ctrl+D delete and duplicate the selection.
- **Play/Stop:** Play runs the game with its own cameras and input; Stop returns to the world as it was before Play. The toolbar's Open/Save box reads and writes `*.scene.json` files under the asset root (double-click a scene in Assets to open it). F2 returns to the game view.

Stop recreates every entity, so the camera finds the player by query rather than through `Level.Player`; the coin counter (a resource) isn't reset by Stop. The editor is a debugging aid here: the game flow (menus, the level's `GameEvents`) isn't designed around Play/Stop.

## Where things are

| Path | What |
|---|---|
| `../Platformer.Shared/` | Gameplay, which runs on both client and server: building a level when its scene loads, player movement, coins, the goal, respawn, `GameEvents` |
| `Program.cs` | Client setup: input bindings, plugins, settings, the persistent camera |
| `GameFlow.cs`, `Ui.cs` | Menus, HUD, pause, levels, saves; UI built from entities |
| `GameAudio.cs`, `GameSettings.cs` | Sounds, music and buses; the settings and how they are applied |
| `Presentation.cs` | Sprites, coin bobbing and pops, the goal flag, torches, the camera |
| `Smoke.cs` | The hidden `--smoke-*` checks |
| `../Platformer.Server/` | Headless server with the same gameplay, on level 1 |
| `assets/level1.tmj`, `assets/level2.tmj`, `assets/tiles.tsj` | The maps and their tileset |
| `assets/level1.scene.json`, `assets/level2.scene.json` | The level scenes (one `LevelDef` each). Platformer.Shared copies these and the maps to the output, so the server gets them too |
| `assets/menu.scene.json` | The menu backdrop (client only) |
| `assets/coin.scene.json` | The coin prefab: a static trigger with the `Coin` tag, plus a visual child (`CircleShape`, `CoinBob`). One copy is spawned under each `coin` object with `Scenes.Spawn`. The server skips the client-only components |
| `assets/*.png`, `assets/*.wav` | Art, sound effects and the two music loops (mono 22 kHz; music 8-bit, about 400 KB each), all made by `art-src/generate.py` (Python stdlib only). Re-run it after you edit the script |

## Editing the map in Tiled

Open `assets/level1.tmj` or `level2.tmj` in [Tiled](https://www.mapeditor.org/) 1.10 or later. Keep the layer and object names, because the code looks them up by name:

- **decor**: tiles drawn behind everything, with no collision.
- **solid**: every tile on this layer collides. Neighbouring tiles are merged into a few static boxes (`TileMap.BuildCollisionRects`).
- **foreground**: tiles drawn in front of the player, with no collision.
- **objects**:
  - one point named `spawn`, which is where the player starts and respawns after falling off the map;
  - points of class `coin`, as many as you like;
  - one point named `goal`, the exit (a flag on the client);
  - points of class `torch`, each a flame with a looping spatial sound (client only).

Save the map and `dotnet run` the game again; the build copies the updated map into the output. The tileset (`tiles.tsj`) has 8 tiles, in this order: grass, dirt, brick, plank, bush, flower, grass tuft, cloud.

## Assets, prefabs and hot reload

Asset paths in the code are relative (`"level1.scene.json"`, `"player.png"`, `"coin.scene.json"`). They resolve against `AssetServer.Root`, which is `<bin>/assets` by default; the build copies the files there.

In Debug builds, hot reload watches that folder. Run the game, then edit and save `bin/Debug/net10.0/assets/tiles.png` or `player.png`: the new pixels swap in under the same handle, and the console logs `Hot reloaded ...`. Edits to the files in this source folder reach the game only after a rebuild. A changed `coin.scene.json` reloads too, but only affects later spawns.
