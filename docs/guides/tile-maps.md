# Tile maps

A **tile map** is a 2D level made of square cells, each showing one tile from a tileset image. Yeti's tile maps are native: they live in your scenes, the editor paints them, and one piece of data serves everyone:

- the **client** draws them, culled to the camera, with flips and tile animations;
- **Yeti.Physics2D** turns the solid tiles of collision layers into a few merged static boxes;
- **Yeti.Navigation** can build its 2D grid from those collision layers ([Navigation](navigation.md#the-2d-grid));
- **gameplay and servers** read and change cells with no graphics.

[Your first 2D game](first-2d-game.md) paints a level step by step. This page is the reference. The Platformer sample (`samples/Platformer.*`) uses everything here, with levels first imported from Tiled.

## The pieces

| Type | Package | What it is |
|---|---|---|
| `TileMap2D` | Core (`Yeti.Tilemaps`) | The component: a tileset handle, an optional cell size, and the layers. Saved in the scene. |
| `TileMapLayer` | Core | One layer: name, its cells (a `TileGrid`), and how it draws and collides. |
| `TileGrid` | Core | A rectangle of cells that grows as you paint. Coordinates can be negative. |
| `TileCell` | Core | One cell: a tile index plus horizontal, vertical and diagonal flips. `default` is empty. |
| `TileSet` | Core | A data asset (`.tileset.data.json`): the image, the tile size, and per-tile class, solidity and animation. |
| `TileCollision` | Core | Merges solid tiles into rectangles, for the physics bridge or your own collision. |
| `TileCollider2D` | Physics2D | Optional collision settings for a map: friction, bounce, trigger, category and mask. |
| `TiledImport` | Tiled (`Yeti.Tiled`) | Converts a Tiled `.tmx`/`.tmj` map into a `TileMap2D` and tileset data assets. |

Everything in Core works on a server. Servers load the tileset data for collision; only the client loads its image.

### The map

`TileMap2D` draws every layer from one `TileSet`. The entity's position is the corner of cell (0, 0), and +Y points down, so cell (x, y) covers `x..x+1` × `y..y+1` cell sizes from there, plus the layer's `Offset`. The cell size is `CellSize`, or the tileset's tile size when `CellSize` is zero (the default). A tile bigger than its cell is drawn bottom-aligned to it, as in Tiled.

A map holds tiles only. Spawn points, pickups, enemies and triggers are ordinary entities and prefab instances in the same scene. Make them children of the map if they should move with it.

The map entity needs a `Transform2D`: the renderer and the physics bridge only see maps that have one.

### The tileset

A `TileSet` is a typed data asset ([Scripts and data assets](scripts-and-data-assets.md#data-assets)), so many maps can share one file:

```json
{
  "type": "yeti.tileset",
  "version": 1,
  "data": {
    "Image": "tiles.png",
    "TileWidth": 16,
    "TileHeight": 16,
    "Margin": 0,
    "Spacing": 0,
    "Columns": 8,
    "TileCount": 8,
    "TileOffset": [0, 0],
    "SolidByDefault": true,
    "Tiles": []
  }
}
```

| Field | Default | What |
|---|---|---|
| `Image` | none | The tileset image, relative to the asset root. Only the client loads it. |
| `TileWidth`, `TileHeight` | 16 | One tile's size in the image, in pixels. |
| `Margin` | 0 | Pixels around the tiles at the image border. |
| `Spacing` | 0 | Pixels between neighbouring tiles. |
| `Columns` | 0 | Tile columns; 0 means as many as fit the image's width. |
| `TileCount` | 0 | Number of tiles; 0 means as many as fit the image. |
| `TileOffset` | (0, 0) | A drawing offset for every tile, in pixels. |
| `SolidByDefault` | true | Whether tiles collide on collision layers unless marked otherwise (see [Per-tile properties](#per-tile-properties)). |
| `Tiles` | empty | Per-tile entries, only for tiles that differ from the defaults. |

Tiles are numbered from 0, row by row through the image: tile `i` is at column `i % columns`, row `i / columns`, as in Tiled.

## Making a tile map

**In the editor**, choose **Tiles > Create Tile Map...**, or deselect everything and use the **Create Tile Map** section of the **Tile Map** panel (docked at the bottom; it's also in the **Window** menu).

1. Pick the **Image** from the images under the asset root (PNG, JPG, BMP, TGA, GIF or QOI). **Refresh** rescans the folder.
2. Set **Tile width** and **Tile height** (`EditorConfig.Tiles.DefaultTileSize`, 16 by default).
3. Click **Create Tile Map**.

The editor writes `<image name>.tileset.data.json` next to the image, or reuses that file if it exists (keeping its settings). It then creates an entity named `<image name> map` at the centre of the 2D view, with a `Transform2D` and a `TileMap2D` with one layer, "Layer 1". The new map is selected, with the **Paint** tool and tile 0 as the brush. Creating it is one undo step.

**In code**, see [Painting from code](#painting-from-code).

## The Tile Map panel

Select an entity with a `TileMap2D` and the panel shows, from the top:

- **The tools** (Select, Paint, Erase, Rect, Fill, Pick), with their keys as tooltips; **Show collision**, which draws the merged solid boxes in the view; and the brush size, such as `Brush 2x1`.
- **Layers**, on the left.
- **The palette**: the tileset image, on the right.

In a narrow dock, the palette comes first and the layers fold under a **Layers** header. With nothing editable selected, the panel shows **Create Tile Map** and **Import Tiled Map** instead. Entities inside a linked prefab instance are read-only, so the tools ignore them.

### The palette

- **Click a tile** to make it the brush. The tooltip shows its index, and its class if it has one.
- **Drag over several tiles** to make a multi-tile stamp: the rectangle you dragged, painted as a block.
- **Zoom** with the slider next to the image name, from 1x to 6x. It starts at `PaletteZoom` (2).

The brush is outlined in the palette while it's a plain block of palette tiles. Choosing a tile switches to Paint if the Select, Erase or Pick tool was active; Rect and Fill stay active and use the new brush.

### In the view

While a tile map is selected in a 2D view, the editor draws a grid over the active layer's bounds, plus `GridMargin` (4) cells around them, and outlines the bounds. Grid lines appear only once a cell is at least `GridMinCellPixels` (6) screen pixels wide, so a zoomed-out map stays readable.

With any tool other than Select, the tool owns the left mouse button: clicks paint instead of selecting, and the move, rotate and scale gizmo keys are ignored. Press **Esc** to go back to selection and gizmos.

**The footprint** follows the cursor: the brush's cells outlined in amber (`Hover`), with Paint also showing the brush's tiles, translucent, under it. Erase outlines in red (`EraseHover`). On a hidden or locked layer, the outline is red and nothing is painted.

## The tools

| Key | Tool | What it does |
|---|---|---|
| **B** | Paint | Click or drag to stamp the brush. Drags fill the gaps between mouse positions, so a fast stroke leaves no holes. Empty cells in the brush leave the map's cells as they are. |
| **E** | Erase | Click or drag to empty cells. The eraser covers the brush's footprint: a 3×2 stamp erases 3×2 cells. |
| **U** | Rect | Drag a rectangle; on release it's filled with the brush. A multi-tile brush repeats as a pattern from the rectangle's top-left corner. |
| **G** | Fill | Click to flood-fill the connected area (four neighbours) of cells equal to the clicked one, same tile and same flips. A multi-tile brush repeats as a pattern from the clicked cell. |
| **I** | Pick | The eyedropper. Click a cell, or drag over several, to take them as the brush (flips included), then the tool switches to Paint. Picking only empty cells changes nothing. |
| **Esc** | Select | Back to normal selection and gizmos. |

**One undo per stroke.** Everything from mouse down to mouse up is one undo step (Ctrl+Z), and so is each rectangle and each fill. A stroke that changes nothing records nothing. The status bar says what the stroke did ("Painted tiles", "Erased tiles", "Filled rectangle", "Filled area").

**Flips.** The editor has no flip or rotate tool. Flipped and rotated cells come from Tiled imports or from code, and the Pick tool copies them, so you can repaint a flipped tile once the map has one.

**Growing.** Painting outside a layer's bounds grows the layer, with some slack so a long drag doesn't copy the grid on every cell. Fill is the exception: it only works inside the layer's bounds (see [Limits](#limits)).

## Layers

The list shows the layers top first, so the top row draws over the rows below it. Click a name to make it the active layer, the one the tools paint on. Each row has three checkboxes, labelled above the list:

| Checkbox | Field | What |
|---|---|---|
| show | `Hidden` (inverted) | A hidden layer isn't drawn, and the tools don't paint on it. It still collides. |
| lock | `Locked` | Editor only: the tools don't change the layer. |
| solid | `Collision` | A collision layer: its solid tiles become static boxes when Yeti.Physics2D is in the app. Off by default. |

Under the list:

- **Add** inserts a new empty layer above the active one, named `Layer <count + 1>`, and makes it active.
- **Remove** deletes the active layer.
- **Up** and **Down** arrows move the active layer one place in the draw order.
- **The name field** renames the active layer. Press Enter to apply.
- **The bounds line** shows the layer's size and origin in cells, such as `40x12 cells at -4,0`, or `empty`.
- **Trim bounds** shrinks the layer to its non-empty cells, dropping the empty slack that painting leaves.

Each of these is one undo step. A few layer settings aren't in the panel; edit them in the **Inspector**, under the `TileMap2D` component's `Layers`:

| Field | Default | What |
|---|---|---|
| `Opacity` | 1 | 0 to 1. A layer at 0 isn't drawn. |
| `Offset` | (0, 0) | Pixels from the map's origin, +Y down. Moves both drawing and collision. |
| `ZIndex` | 0 | Added to the entity's `DrawOrder.Order` for this layer, so a foreground layer can draw over sprites. Layers with the same value draw in list order. |

`ZIndex` moves a layer within its draw layer. To draw tiles over the player when the player is on a higher `DrawOrder.Layer`, put them in a second map entity with its own `DrawOrder`, as the Platformer sample does with its `foreground` map.

## Per-tile properties

Select the `.tileset.data.json` file in the **Assets** panel to edit the tileset in the Inspector, then click **Save**. Each entry in `Tiles` describes one tile (`Id`) that differs from the defaults:

| Field | Default | What |
|---|---|---|
| `Class` | empty | Free text for your game: "water", "spikes", "ladder". Read it with `tileSet.GetClass(tile)`. |
| `Solidity` | `Default` | `Solid` or `Passable` on collision layers; `Default` follows `SolidByDefault`. |
| `Animation` | empty | Frames, each a `Tile` and a `DurationMs`. The client loops them on the game's scaled time. |

With `SolidByDefault` on (the default), every painted tile on a collision layer collides except the ones marked `Passable`, such as decoration or ladders. Turn it off to make only the tiles marked `Solid` collide.

**Changes and collision.** Drawing reads the tileset every frame. Tile collision rebuilds when the tileset's `Revision` changes or the file reloads. Code that changes `Tiles` in place calls `tileSet.MarkChanged()`. The editor's Inspector does that after each edit, so a solidity change reaches collision at once, before you save. (`TileSet` implements `IChangeTracked`; your own data asset classes can too, to hear about Inspector edits.)

## Collision

With **Yeti.Physics2D** in the app, every tile map with at least one collision layer gets collision automatically:

- **One static body per map**, at the entity's world position and rotation, with one box per merged rectangle of solid cells. A cell is solid when it isn't empty and the tileset says its tile is solid.
- **Merged boxes.** Solid cells are merged greedily: a run along a row, extended down while the rows below match. A flat floor is one box, not forty.
- **Chunked rebuilds.** Each layer is split into chunks of 16 × 16 cells, and boxes are merged inside a chunk, not across chunks. When cells change, only the chunks whose solid cells changed are rebuilt, at the next physics step. Bodies resting elsewhere keep their contacts and get no exit or enter events. Changing the cell size, a layer's `Offset` or the collider settings rebuilds the whole map (or layer).
- **Events and queries** (contacts, triggers, raycasts, overlaps) report the map entity.
- **Runtime state.** The body isn't an entity, so it's never saved. It's rebuilt after an editor undo, a stroke, or Stop.

`PhysicsWorld2D.TileBodyCount` counts the maps that currently have a body. The panel's **Show collision** draws the boxes in the view. It merges over the whole layer rather than per chunk, so it can show fewer, larger boxes than physics builds, covering the same cells.

**Settings.** A map collides with default settings without anything else. Add `TileCollider2D` to the map entity to change them:

| Field | Default | What |
|---|---|---|
| `Friction` | 0.6 | Coulomb friction. |
| `Restitution` | 0 | Bounciness, 0 to 1. |
| `IsTrigger` | false | The tiles report overlaps instead of colliding. |
| `Category` | 1 | The collision categories the tiles belong to (bit flags). |
| `Mask` | all | The categories the tiles collide with (bit flags). |

```csharp
level.Add(new TileCollider2D { Friction = 0.2f, Category = 2 });   // slippery ground in category 2
```

**Your own collision.** `Physics2DConfig.TileCollision` (default `true`) turns the whole mechanism off. You can then build your own shapes from the same merged rectangles, in the map's local pixels with layer offsets included:

```csharp
app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { TileCollision = false }));

var rects = new List<Rect>();
bool[]? scratch = null;   // reuse it between rebuilds to avoid allocating
TileCollision.BuildRects(map, tileSet, cellSize, rects, ref scratch);
```

Tile collision is whole-cell boxes only: no slopes, one-way platforms or per-tile shapes. Give such tiles `Passable` (or a class) and handle them with your own colliders or code.

## Importing from Tiled

`TiledImport` converts a Tiled map into a native `TileMap2D` once. After that, the scene is the source and you edit it in Yeti; importing again creates a new entity rather than updating the old one. (Yeti.Tiled can also load and draw Tiled maps directly, without converting, through `TileMaps.Spawn`.)

**In the editor**, choose **Tiles > Import Tiled Map...**, or use the **Import Tiled Map** section of the Tile Map panel:

1. Pick the **Map**: a `.tmx` or `.tmj` file under the asset root.
2. Optionally list **Collision layers**: comma-separated layer names that become collision layers. A Tiled layer with a bool custom property `collision` set to true always does.
3. Click **Import**.

The map is created at the origin and selected. The status bar shows the warnings, if any. The import is one undo step, but undo doesn't delete the tileset files it wrote.

**What's converted:**

- Each tile layer becomes a `TileMapLayer` with its name, visibility, opacity and offset, and the cells with their flips. The cell size is the map's tile size.
- Each atlas tileset becomes a `.tileset.data.json` next to its image, named after the tileset, with its image, tile size, margin, spacing, columns, count and offset. A tile's class and animation come along, and a bool tile property `solid` sets its solidity (true `Solid`, false `Passable`). A tileset file that already exists is reused as it is.
- **One tileset per map.** A `TileMap2D` draws from one tileset, so a map that uses several becomes a parent entity with one child map per tileset, in tileset order. Each child keeps only the layers with tiles from its tileset.

**Warnings,** in `Warnings` and the editor's status bar:

- Object layers aren't imported. Place spawn points, enemies and pickups as entities or prefabs.
- Image-collection tilesets (one image per tile) aren't supported; their tiles are skipped.

Custom properties other than `collision` and `solid`, and group and parallax settings beyond what Tiled flattens into layers, are dropped without a warning.

**In code**, with `TiledPlugin` added for the `TileMaps` resource. This converts a level and saves it as a scene, as the Platformer sample's `--import-tiled` does:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Tiled;

app.AddPlugin(new TiledPlugin());
app.OnStartup(a =>
{
    var assets = a.Resources.Get<AssetServer>();
    var maps = a.Resources.Get<TileMaps>();
    var handle = maps.Load("level1.tmj");
    var result = TiledImport.Import(a.World, maps.Get(handle), a.Resources.Get<DataAssets>(), assets,
        Vector2.Zero, new TiledImportOptions { CollisionLayers = ["solid"] });
    foreach (var warning in result.Warnings) Console.WriteLine(warning);
    maps.Release(handle);   // the converted map doesn't need the Tiled one

    a.Resources.Get<Scenes>().Save(a.World, Path.Combine(assets.Root, "level1.scene.json"), [result.Root]);
});
```

`TiledImportOptions` has more: `CollisionProperty` and `SolidProperty` rename the two properties, `IsCollisionLayer` decides per layer in code, `TileSetPath` chooses where each tileset file goes, and `OverwriteTileSets` rewrites existing ones. `result.TileSets` holds the tileset handles, by Tiled tileset index.

## How it's saved

A tile map is saved inside the scene, as the `yeti.tilemap-2d` component. The tileset is saved as its path. Each layer's cells are one run-length encoded string per row, so a 200 × 100 layer is 100 short strings, and painting one cell changes one line of the diff:

```json
"yeti.tilemap-2d": {
  "TileSet": "tiles.tileset.data.json", "CellSize": [16, 16],
  "Layers": [{ "Name": "solid", "Hidden": false, "Locked": false, "Collision": true, "Opacity": 1,
    "Offset": [0, 0], "ZIndex": 0,
    "Tiles": { "origin": [-2, 0], "size": [60, 3], "rows": ["", ".*59 2", "0*18 .*3 1h*4"] } }]
}
```

- `origin` is the map cell of the grid's top-left cell, left out when it's (0, 0). `size` is the width and height in cells.
- In a row, each space-separated token is `.` for an empty cell or a tile index, followed by any of `h`, `v` and `d` for the flips, then `*n` to repeat it n times. Trailing empty cells are left out, so an empty row is `""`.

The tileset is a separate file. Creating a map or importing one writes it, and the Inspector's **Save** writes your changes to it; saving the scene doesn't. Spawning a scene, undo and Play/Stop each work on their own deep copy of the cells.

## Painting from code

Change cells through `TileGrid` (or `TileMap2D.SetCell`), never by writing the cells some other way: each change bumps the grid's `Version`, which is how the renderer and the physics bridge notice it.

```csharp
using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Tilemaps;
using Yeti.Transforms;

app.OnStartup(a =>
{
    var data = a.Resources.Get<DataAssets>();
    // Writes the tileset file (overwriting it) and loads it. data.LoadNow<TileSet>(path) loads one that exists.
    var tiles = data.Create("tiles.tileset.data.json", new TileSet { Image = "tiles.png", TileWidth = 16, TileHeight = 16 });

    var map = new TileMap2D(tiles, "ground", "decor");     // one empty layer per name, bottom first
    map.Layers[0].Collision = true;
    var ground = map.Layers[0].Tiles;
    ground.Fill(new TileCoord(0, 10), new TileCoord(39, 11), new TileCell(1));  // a 40 x 2 floor of tile 1
    ground.Set(12, 9, new TileCell(2, flipH: true));      // one tile, mirrored
    map.SetCell(1, 5, 9, new TileCell(5));                // a bush on the decor layer
    a.World.CreateEntity(new Transform2D(Vector2.Zero), new Name("level"), map);
});
```

At run time, find the cell under a world point and change it. `LocalToCell` works in the map's local pixels, without layer offsets:

```csharp
ref var map = ref level.Get<TileMap2D>();
var tileSet = app.Resources.Get<DataAssets>().Get(map.TileSet);
map.TryGetCellSize(tileSet, out var cellSize);
var at = TileMap2D.LocalToCell(point - level.Get<Transform2D>().Position, cellSize);
var cell = map.GetCell(0, at.X, at.Y);
if (!cell.IsEmpty && tileSet.GetClass(cell.Tile) == "crate")
    map.SetCell(0, at.X, at.Y, TileCell.Empty);   // physics rebuilds that chunk on the next step
```

The `TileGrid` API:

| Member | What |
|---|---|
| `Get(x, y)`, `Get(coord)` | The cell; empty outside the bounds. |
| `Set(x, y, cell)`, `Set(coord, cell)` | Sets one cell, growing the bounds for a non-empty cell. Returns whether anything changed. |
| `Fill(min, max, cell)` | Fills a rectangle (inclusive), growing once. Returns the number of cells changed. Fill with `TileCell.Empty` to clear an area. |
| `Origin`, `Width`, `Height`, `Contains(x, y)` | The bounds, in map cells. |
| `Cells` | All cells, row by row: cell (x, y) is at `(y - Origin.Y) * Width + (x - Origin.X)`. |
| `EnsureContains`, `Resize`, `Trim`, `Clear` | Grow, change or shrink the bounds; empty every cell. |
| `TryGetUsedBounds` | The bounds of the non-empty cells. |
| `Clone`, `CopyFrom`, `ContentEquals` | Copies and comparison. |
| `MarkChanged()` | Records a change made some other way. |

`TileMap2D` adds `GetCell(layer, x, y)`, `SetCell(layer, x, y, cell)`, `FindLayer(name)`, `TryGetCellSize`, and the static `LocalToCell` and `CellToLocal`. `TileCell(tile, flipH, flipV, flipD)` makes a cell: a diagonal flip swaps x and y, and with the other two it gives the 90° rotations. `Tile` is -1 for an empty cell. Replacing a layer's grid or the `Layers` array also counts as a change.

On a networked game, change cells in shared simulation code on the server and the clients, as you would any other simulation.

## Limits

- **Fill works inside the layer's bounds.** Clicking outside them does nothing except say so in the status bar. Paint or rectangle-fill there first.
- **One tileset per map.** Use one map entity per tileset; Tiled imports do this for you.
- **The entity's rotation and scale** are handled differently by each part. The renderer applies position, rotation and scale. Collision applies position and rotation, but ignores scale. The editor's grid and painting apply position and scale, but ignore rotation. Keep maps unrotated and at scale 1, and change the tile or cell size instead.
- **`TileGrid.MaxCells`** caps one layer at 64 Mi cells (256 MiB) by default, against runaway painting and corrupt files. A paint that would grow a layer past it is refused ("Paint refused: ..." in the status bar), and so is a scene whose grid is larger. It's a process-wide setting: set it once at startup, before loading.
- **No flip or rotate tools** in the editor; see [The tools](#the-tools).
- **Collision is whole-cell boxes.** No slopes, one-way platforms or partial tiles.
- **Hidden layers still collide.** Turn off `Collision` too to remove a layer's collision.
- **Objects** aren't part of a tile map. Use entities and prefabs.
- **Tileset edits in the Inspector** reach collision only when the tileset reloads (see [Per-tile properties](#per-tile-properties)).
- **The tools work in a 2D view**, in edit mode, or during Play while paused.
- **Tile shortcuts** can be letters, digits, F1 to F12, Escape, Space, Tab, Delete or Backspace. Other keys don't trigger them.

## Keys and settings

All of these are on `EditorConfig.Tiles` (`TileEditorConfig`), so a game can change them, for example `new EditorPlugin(new EditorConfig { Tiles = new TileEditorConfig { Paint = new EditorShortcut(Key.P) } })`. `EditorShortcut.None` turns a key off. The keys work while a tile map is selected in a 2D view and no text field has focus. E replaces the rotate gizmo key while a tile map is selected.

| Setting | Default | What |
|---|---|---|
| `Paint` | B | The paint brush. |
| `Erase` | E | The eraser. |
| `RectFill` | U | Rectangle fill. |
| `Fill` | G | Flood fill. |
| `Pick` | I | The eyedropper. |
| `Select` | Escape | Back to selection and gizmos. |
| `DefaultTileSize` | 16 | The tile width and height that Create Tile Map starts with, in pixels. |
| `PaletteZoom` | 2 | The palette's starting zoom, before UI scaling. |
| `GridMinCellPixels` | 6 | Grid lines are drawn only while a cell is at least this many screen pixels wide. |
| `GridMargin` | 4 | How many cells around the layer's bounds the grid extends. |
| `GridLine` | translucent white | The grid lines, also in the palette. |
| `Bounds` | translucent white | The outline of the active layer's bounds. |
| `Hover` | amber | The brush footprint, and the hovered tile in the palette. |
| `EraseHover` | red | The eraser footprint, and the footprint on a hidden or locked layer. |
| `Collision` | translucent red | The boxes drawn by Show collision. |
| `PaletteSelection` | amber | The brush's outline in the palette. |

Outside the editor:

| Setting | Default | What |
|---|---|---|
| `Physics2DConfig.TileCollision` | true | Build tile collision automatically. |
| `TileCollider2D` | see [Collision](#collision) | Per-map collision settings. |
| `TileGrid.MaxCells` | 64 Mi | The most cells one layer may hold. |
| `TileSet.SolidByDefault` | true | Whether unmarked tiles are solid on collision layers. |

## See also

- [Painting tools](painting-tools.md): tile maps, terrain and the scatter brush side by side.
- [Your first 2D game](first-2d-game.md): a platformer level painted with these tools.
- [Physics](physics.md) and [Navigation](navigation.md#the-2d-grid): bodies, triggers and queries, and the 2D grid built from collision layers.
- [Scripts and data assets](scripts-and-data-assets.md#data-assets): how the tileset is stored and edited.
- [Scenes and prefabs](scenes-and-prefabs.md): the scene format the map is saved in.
- [The editor](editor.md): every other shortcut.
- API: [TileMap2D](xref:Yeti.Tilemaps.TileMap2D), [TileMapLayer](xref:Yeti.Tilemaps.TileMapLayer), [TileGrid](xref:Yeti.Tilemaps.TileGrid), [TileCell](xref:Yeti.Tilemaps.TileCell), [TileSet](xref:Yeti.Tilemaps.TileSet), [TileCollision](xref:Yeti.Tilemaps.TileCollision), [TileCollider2D](xref:Yeti.Physics2D.TileCollider2D), [TiledImport](xref:Yeti.Tiled.TiledImport), [TileEditorConfig](xref:Yeti.Editor.TileEditorConfig).
