# Platformer sample

A small side-scroller showing Yeti's M2 features (a Tiled map, 2D physics, sprites and animation, and a following camera) and M4's assets and scenes: the coin is a prefab, asset paths are relative to the asset root, and art hot-reloads.

## Run

```sh
dotnet run --project samples/Platformer.Client                    # play
dotnet run --project samples/Platformer.Server -- --ticks 300     # headless: logs tick, coins and player position
(cd samples/Platformer.Client && dotnet run -- --smoke 3)        # writes platformer-smoke.png and exits
dotnet run --project samples/Platformer.Client -- --editor        # Debug: start in the editor, paused, player selected
```

Controls: A/D or arrows to run, Space/W/Up to jump (hold for a higher jump). On a gamepad, use the left stick and the bottom face button (Xbox A). In Debug builds, F1 toggles the stats overlay and F2 switches to the editor.

## Editor (Debug builds)

Press F2, or start with `--editor`, to open the in-game editor (`EditorPlugin`). The game pauses and shows the hierarchy and stats (left), the inspector and asset browser (right, with the player selected) and a toolbar.

- **View:** the scene is drawn through an editor camera. Middle- or right-drag pans, the wheel zooms, F frames the selection. Game input is off while editing.
- **Select and edit:** left-click an entity in the scene or the hierarchy. W/E/R switch the move/rotate/scale gizmo; hold Ctrl to snap. Edit any component in the inspector; drag a file from the Assets panel onto an asset field. Drag entities in the hierarchy to reparent them (hold Alt to keep the local transform instead of the world one).
- **Undo:** Ctrl+Z, and Ctrl+Y or Ctrl+Shift+Z to redo. Delete and Ctrl+D delete and duplicate the selection.
- **Play/Stop:** Play runs the game with its own cameras and input; Stop returns to the world as it was before Play. The toolbar's Open/Save box reads and writes `*.scene.json` files under the asset root (double-click a scene in Assets to open it). F2 returns to the game view.

Stop recreates every entity, so the camera finds the player by query rather than through `Level.Player`; the coin counter (a resource) isn't reset by Stop.

## Where things are

| Path | What |
|---|---|
| `../Platformer.Shared/` | Gameplay, which runs on both client and server: loading the map, colliders, player movement, coins, respawn |
| `Program.cs` | Client presentation: sprites, coin bobbing, camera, HUD |
| `../Platformer.Server/` | Headless server with the same gameplay |
| `assets/level.tmj`, `assets/tiles.tsj` | The map and its tileset. Platformer.Shared copies these to the output, so the server gets them too |
| `assets/coin.scene.json` | The coin prefab: a static trigger with the `Coin` tag, plus a visual child (`CircleShape`, `CoinBob`). One copy is spawned under each `coin` object with `Scenes.Spawn`. The server skips the client-only components |
| `assets/*.png` | Art made by `art-src/generate.py` (Python stdlib only). Re-run it after you edit the script |

## Editing the map in Tiled

Open `assets/level.tmj` in [Tiled](https://www.mapeditor.org/) 1.10 or later. Keep the layer and object names, because the code looks them up by name:

- **decor**: tiles drawn behind everything, with no collision.
- **solid**: every tile on this layer collides. Neighbouring tiles are merged into a few static boxes (`TileMap.BuildCollisionRects`).
- **foreground**: tiles drawn in front of the player, with no collision.
- **objects**:
  - one point named `spawn`, which is where the player starts and respawns after falling off the map;
  - points of class `coin`, as many as you like. The HUD counts them.

Save the map and `dotnet run` the game again; the build copies the updated map into the output. The tileset (`tiles.tsj`) has 8 tiles, in this order: grass, dirt, brick, plank, bush, flower, grass tuft, cloud.

## Assets, prefabs and hot reload

Asset paths in the code are relative (`"level.tmj"`, `"player.png"`, `"coin.scene.json"`). They resolve against `AssetServer.Root`, which is `<bin>/assets` by default; the build copies the files there.

In Debug builds, hot reload watches that folder. Run the game, then edit and save `bin/Debug/net10.0/assets/tiles.png` or `player.png`: the new pixels swap in under the same handle, and the console logs `Hot reloaded ...`. Edits to the files in this source folder reach the game only after a rebuild. A changed `coin.scene.json` reloads too, but only affects later spawns.
