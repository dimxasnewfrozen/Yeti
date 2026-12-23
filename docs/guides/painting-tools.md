# Painting tools

The editor has three brushes for building levels by painting rather than placing things one at a time. Each one works on the selected entity. While a brush tool is active it owns the left mouse button, and **Esc** gives the mouse back to selection and gizmos. Each stroke is one undo step.

| | Tile maps | Terrain | Scatter brush |
|---|---|---|---|
| **Paints** | Tiles from a tileset into the layers of a `TileMap2D` | Heights (sculpt) and texture layer weights (paint) of a `Terrain` | Instances of meshes (trees, rocks, grass) into a `ScatterRenderer`'s set |
| **View** | 2D | 3D | 3D |
| **Opens from** | The **Tile Map** panel (bottom dock) or **Tiles > Create Tile Map...** | The **Terrain** panel (right dock) or **Terrain > Create Terrain...** | **Window > Scatter** (right dock) |
| **Undo** | One step per stroke, rectangle or fill | One step per stroke, and per heightmap import | One step per stroke, even while the game runs |
| **Saved** | In the scene, with the scene. The tileset is its own `.tileset.data.json`. | In its own `.terrain` file, when you save the scene or click **Save terrain** | In its own `.scatter` file, when you save the scene or click **Save set** |
| **Keys on** | `EditorConfig.Tiles` | `EditorConfig.Terrain` | `EditorConfig.Scatter` |

The same key can mean different things in different tools: B and E paint and erase both tiles and scatter instances. The selection decides which tool listens.

## Tile maps

For 2D levels: platforms, top-down rooms, anything on a grid. Select an entity with a `TileMap2D` (or make one with **Create Tile Map**), pick tiles in the palette, and paint in the 2D view. Layers can be hidden, locked and marked as collision layers, which Yeti.Physics2D turns into merged static boxes. Tiled maps can be imported.

| Key | Tool |
|---|---|
| B | Paint (drag over the palette for a multi-tile stamp) |
| E | Erase |
| U | Rectangle fill |
| G | Flood fill |
| I | Pick (eyedropper) |
| Esc | Select |

The full reference: [Tile maps](tile-maps.md).

## Terrain sculpt and paint

For 3D outdoor ground: hills, valleys, paths and cliffs. Select a terrain entity (or make one with **Create Terrain...**) and open the **Terrain** panel. Pick a tool and drag on the terrain. The paint tool can be limited to a range of slopes and heights, for example rock only on steep ground, and **Paint Everywhere** paints all of the terrain within those limits.

| Key | Tool |
|---|---|
| 1 / 2 | Raise / lower |
| 3 | Smooth |
| 4 / 5 | Flatten / set height |
| 6 | Paint the selected layer |
| [ and ] | Smaller and larger brush |
| Esc | Select |

The full reference: [Terrain: the editor](terrain.md#the-editor).

## The scatter brush

For thousands of repeated meshes: forests, rocks, grass. Select an entity with a `ScatterRenderer` and open **Window > Scatter** (or create one there). Add models, tick the ones to paint, and drag over any mesh, model or terrain surface. The brush follows the slope, spacing and density rules in the panel, and **Fill the Terrain** covers all of it with them.

| Key | Tool |
|---|---|
| B | Paint the ticked prototypes |
| E | Erase |
| [ and ] | Smaller and larger brush |
| Esc | Select |

The full reference: [Large scenes: the scatter brush](large-scenes.md#the-scatter-brush).

## See also

- [The editor](editor.md): every other shortcut, Play/Stop and saving.
- [Your first 2D game](first-2d-game.md): a tile-map level from scratch.
- [Terrain](terrain.md) and [Large scenes](large-scenes.md): the data behind the terrain and scatter brushes, and how to change it from code.
