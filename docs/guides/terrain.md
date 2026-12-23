# Terrain

Yeti's terrain is a **heightfield**: a grid of heights over a rectangle, painted with up to 8 texture layers. One piece of data serves everyone:

- the **client** draws it in chunks, with distance-based level of detail, lights, shadows and fog;
- **Yeti.Physics3D** collides with it, so characters walk on it and bodies rest on it;
- **Yeti.Navigation** bakes it into navmeshes;
- **gameplay and servers** ask it for heights, normals and raycasts, with no graphics.

The editor sculpts and paints it with brushes, and the scatter brush paints trees and rocks onto it ([Large scenes](large-scenes.md)). The Sandbox3D sample shows it all: run it with `--terrain` for hills around the sandbox, `--hero-terrain` to watch the hero walk up one, or `--terrain --forest` for a scattered forest on the hills.

## The pieces

| Type | Package | What it is |
|---|---|---|
| `TerrainData` | Core (`Yeti.Terrains`) | The heights, splat weights, layers and chunking. Plain data, no GPU. |
| `TerrainAsset` | Core | A handle to a loaded `TerrainData`: a binary `.terrain` file. Scenes save it as the file's path. |
| `Terrain` | Core | The component. The entity's position is the terrain's corner. |
| `TerrainQueries` | Core | A resource for world-space questions: height, normal and raycast. |
| `TerrainBrushes` | Core | Sculpt and paint operations: the editor's brushes, available to games too. |
| `TerrainRendering` | Client | Level-of-detail settings and the optional custom shader. |

Everything in Core works on a server. The `.terrain` loader and the `TerrainQueries` resource come with Core's assets plugin, so there's nothing to add.

## Making a terrain

**In the editor**, choose **Terrain > Create Terrain...**, or press **Create Terrain...** in the Terrain panel. Pick the size, the resolution (129 to 1025 samples a side), the chunk size and the height range. The editor writes `terrains/<name>.terrain` and places a `Terrain` entity centered on the origin.

**In code**, build a `TerrainData`, write it with `TerrainAsset.Create`, and put the handle on an entity:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Terrains;
using Yeti.Transforms;

app.OnStartup(a =>
{
    var assets = a.Resources.Get<AssetServer>();
    // 257 x 257 samples over 256 m: 1 m cells. Heights live in 0..100 m.
    var data = new TerrainData(257, 257, new Vector2(256), heightScale: 100f)
    {
        Layers = [new TerrainLayer("grass.png", tiling: 4f), new TerrainLayer("rock.png", 6f) { Triplanar = true }],
    };
    for (var z = 0; z < data.SamplesZ; z++)
        for (var x = 0; x < data.SamplesX; x++)
            data.SetHeight(x, z, 20f + 8f * MathF.Sin(x * 0.05f) * MathF.Cos(z * 0.04f));
    data.MarkHeightsChanged();

    var handle = TerrainAsset.Create(assets, "terrains/hills.terrain", data);
    // The entity's position is the terrain's corner, so this centers it on the origin.
    a.World.CreateEntity(new Transform3D(new Vector3(-128, 0, -128)), new Terrain(handle));
});
```

To load one that exists, use `TerrainAsset.LoadNow(assets, "terrains/hills.terrain")`, or `Load` to load it in the background. For a terrain your code shapes at startup without a file, load the virtual path `yeti:terrain/flat?samples=257&size=256&height=100&chunk=32` and change its heights. Scenes save that path, not the shape.

Loading checks a file before it allocates anything big: the header's sizes must be within the cap, and the rest of the file must be long enough to hold the heights and splat it declares, so a damaged or hostile file fails cheaply. The cap is 4097 samples a side by default (`TerrainFile.DefaultMaxLoadSamples`). A game that ships bigger terrains raises it with `AssetConfig.MaxTerrainSamples` (up to `TerrainData.MaxSamples`, 8193), or passes `maxSamples` to `TerrainFile.Read`.

### The data

- **Samples.** Sample `(x, z)` sits at `(x * CellSize.X, height, z * CellSize.Y)` in the terrain's local space. Each side must be a multiple of the chunk size, plus one: 129, 257, 513 and so on. `TerrainData.SamplesFor(cells)` rounds up for you.
- **Heights** are meters in `0..HeightScale`. The file stores them in 16 bits over that range by default, which gives steps of 1.5 mm at 100 m. For exact heights, set `Precision = TerrainPrecision.Float32`.
- **Chunks** are squares of `ChunkSize` cells: 4 to 128, a power of two, 32 by default. Rendering culls and picks a level of detail per chunk, and physics rebuilds per chunk.
- **Triangles.** Each cell is two triangles, split along its diagonal from `(x, z)` to `(x+1, z+1)`. Collision, navmeshes, `SampleHeight` and `Raycast` all use the same triangles, so a character stands exactly where `SampleHeight` says.
- **Rotation and scale** of the entity are ignored. Only its position moves the terrain.
- **The file** is a small header plus one Deflate block, with heights delta-coded per row. A 257 × 257 terrain with 4 layers is around 100 to 200 KB.

If you write `Heights` or `Splat` directly, call `MarkHeightsChanged(rect)` or `MarkSplatChanged(rect)` with what you touched. Renderers then re-upload, and physics rebuilds, only those chunks. After changing `Layers`, `HeightScale` or `BlendSharpness`, call `MarkLayersChanged()`.

## Asking questions

`TerrainQueries` answers in world space, for every terrain in the world, and allocates nothing:

```csharp
var terrains = app.Resources.Get<TerrainQueries>();
if (terrains.SampleHeight(position, out var ground))
    position.Y = ground;                                  // snap a spawn point to the ground
terrains.SampleNormal(position, out var up);              // align a prop to the slope
if (terrains.Raycast(origin, direction, 200f, out var hit))
    Console.WriteLine($"{hit.Entity} at {hit.Point}");
```

`TerrainData` has the same questions in local space: `SampleHeight(x, z)`, `SampleNormal(x, z)` and `Raycast(origin, direction, distance, out hit)`. Where terrains overlap, `TerrainQueries.SampleHeight` returns the highest one. Raycasts hit both faces of a triangle.

## Layers and painting

A terrain has up to 8 `TerrainLayer`s. Each one has:

| Field | Default | What |
|---|---|---|
| `Texture` | none | The color texture, relative to the asset root. Without one, the layer is just its tint. |
| `NormalMap` | none | A tangent-space normal map (OpenGL convention). Used only while the terrain has at most 4 layers. |
| `Tiling` | 4 | How many meters one repeat of the texture covers. |
| `Tint` | white | Multiplies the texture. |
| `Material` | none | A [material file](rendering-and-shadows.md#material-files), relative to the asset root, to take the texture and normal map from where the layer has none, and a colour that multiplies `Tint`. |
| `Triplanar` | off | Maps the texture from three axes, so it doesn't stretch on cliffs. It costs three texture reads for that layer. |
| `AntiTiling` | 1 | Breaks up the texture's visible repeat, 0 (off) to 1 ([below](#anti-tiling)). |

Each layer has a **splat weight** per texel, from 0 to 255. The splat map has its own resolution (`SplatWidth` × `SplatDepth`, by default the sample grid) and is stretched over the same rectangle. A new terrain is all layer 0.

**Height blend.** With `BlendSharpness` above 0 (the default is 0.2), each texture's brightness acts as a height where layers meet. Stones then poke through grass instead of fading into it. 0 blends linearly.

### Anti-tiling

A tiling texture seen over hundreds of metres shows its repeat as a grid, a honeycomb of the same few features on every distant slope. `AntiTiling` (on by default) breaks it up in two ways:

- The texture is read twice, each read shifted by a random offset of up to `AntiTiling` of a repeat. The offsets change smoothly across the ground (a noise over eight repeats), and the two reads are blended, the brighter one winning sooner so the crossfade doesn't look like a double image.
- From 16 repeats away (fully at 64), a third read of the texture at a rotated, about 6x larger scale is blended in, up to half, so far slopes don't show the repeat's own fine pattern.

It costs two more texture reads per layer (six on a triplanar one); normal maps aren't shifted. Set `AntiTiling = 0` on a layer whose texture must line up (paths, markings, a texture with a deliberate grid). raylib draws without it.

## Brushes in code

`TerrainBrushes` holds the editor's brushes, for games that change terrain at run time: craters, roads, terraforming. Each call marks what it changed:

`data` here is the terrain's loaded data: `handle.TryGet(assets, out var data)` (after `TerrainAsset.Create`, the asset holds its own copy).

```csharp
var brush = new TerrainBrush(radius: 3f, falloff: 0.5f);
// Dig a 1.5 m crater at a local point (meters from the terrain's corner, X and Z)...
TerrainBrushes.Sculpt(data, new Vector2(64, 80), brush, TerrainSculpt.Lower, amount: 1.5f);
// ...and scorch it with layer 1, only where the ground is flatter than 40 degrees (there are limits for the height too).
TerrainBrushes.Paint(data, new Vector2(64, 80), brush, layer: 1, amount: 0.8f, maxSlope: 40f);
```

The sculpt modes are `Raise` and `Lower` (`amount` in meters), and `Smooth`, `Flatten` and `SetHeight` (`amount` is a 0..1 fraction per call). Physics rebuilds the changed chunks on the next step, and the client re-uploads them on the next frame. On a networked game, run the same calls on the server and the clients, as you would any shared simulation.

## Rendering

The client draws terrains on its own, with nothing to set up. Each chunk is culled against the camera and against every shadow tile. Terrains cast and receive shadows, including cascades and spot and point light shadows, and they get fog. `Terrain.CastShadows`, `ReceiveShadows` and `RenderLayer` work like a `MeshRenderer`'s.

Each chunk is an ordinary item in the 3D renderer, so the rest of the outdoor features treat it like any mesh ([Sky and atmosphere](sky-and-atmosphere.md), [World streaming and scale](world-streaming.md)):

- **Decals** land on terrains: their `RenderLayer` (0 by default) is one of `Decals.ReceiverLayers` (all layers by default).
- **Ambient occlusion** reads the terrain's depth like any surface's.
- **Hemispheric ambient** (`Lighting.GroundAmbient`, or a `Sky`'s) reaches the built-in terrain shader through `yeti_lighting.glsl`.
- **`Camera3D.LayerCullDistances`** applies per chunk, by the chunk's bounding sphere. A limit on the terrain's layer leaves holes in the distance, so usually give terrains a layer without one, and let fog and `Camera3D.Far` end the view.

**Level of detail.** Chunks far from the camera draw fewer vertices: level `l` uses every `2^l`-th one. Where a chunk meets a coarser neighbour, its edge is stitched to the neighbour's vertices, so there are no cracks. The `TerrainRendering` resource tunes it:

| Setting | Default | What |
|---|---|---|
| `Enabled` | true | Draw terrains at all. |
| `LodDistance` | 1.5 | How far, in chunk sizes, chunks keep full detail. Each doubling of the distance drops a level. Values below 1 count as 1, which keeps neighbours within one level of each other. |
| `MaxLod` | 4 | The coarsest level, also capped by the chunk size. 0 turns LOD off. |
| `Shader` | built-in | A surface shader that replaces the terrain shader (see below). |
| `BaseColor` | light gray | The color of a terrain with no layers. |

```csharp
var rendering = app.Resources.Get<TerrainRendering>();
rendering.LodDistance = 3f;   // more detail further out
rendering.MaxLod = 3;
```

**How it's drawn.** All chunks share one vertex grid and one index buffer per chunk size, which holds every level and seam variant. Heights come from a float texture, read in the vertex shader. An edit re-uploads only the changed chunks' texels, and drawing allocates nothing per frame.

**A custom terrain shader.** Copy the built-in `terrain.vert` and `terrain.frag` from `src/Yeti.Client/Graphics/Shaders`, change them, and load them with `Shaders.LoadSurface("myterrain.frag")` into `TerrainRendering.Shader`. They include `yeti_vertex.glsl` and `yeti_lighting.glsl` like any surface shader ([Custom shaders](custom-shaders.md#surface-shaders)), and the engine sets the same uniforms. The texture units are: heights 0, splat planes 1–2, layer textures 3–10, and normal maps 7–10 when there are at most 4 layers.

## Scattering on a terrain

Trees, rocks and other repeated meshes go on a terrain as a scatter set ([Large scenes](large-scenes.md#scatter-sets)):

- **In the editor,** the scatter brush paints onto terrains: `EditorSurfaces` includes them (`IncludeTerrains`, on by default) next to meshes and models.
- **In code,** `ScatterPlacement.OnTerrain` gives `ScatterPlacement.Place` a probe that samples every terrain in the world, with the same triangles collision uses. `OnTerrain(data, corner)` samples one terrain's data without a world, for tools and offline generation.

```csharp
using System.Collections.Generic;
using System.Numerics;
using Yeti.Scatter;
using Yeti.Terrains;

var probe = ScatterPlacement.OnTerrain(app.Resources.Get<TerrainQueries>()); // misses where no terrain is
var data = new ScatterData(chunkSize: 32f);
var random = new ScatterRandom(seed: 7);
var placed = new List<ScatterInstance>();
var rules = new ScatterBrushSettings { Radius = 10f, Density = 0.03f, Spacing = 3f, SlopeMax = 30f, Offset = -0.2f };
for (var x = -120f; x <= 120f; x += 16f)
    for (var z = -120f; z <= 120f; z += 16f)
    {
        placed.Clear();
        ScatterPlacement.Place(new Vector3(x, 0, z), rules, [new ScatterChoice(0, 1f)], ref random, probe, data, placed);
        data.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(placed));
    }
```

- **Seating.** Instances sit exactly on the full-detail surface. Chunks drawn at a coarser level of detail skip vertices, so on bumpy ground a far tree can look a little sunk or lifted. A small negative `Offset` (sinking trunks a few centimetres) hides it near by; raising `TerrainRendering.LodDistance` keeps full detail further out. Sandbox3D's `--terrain --forest` uses both.
- **Collision and navigation** need nothing extra: `ScatterColliders` places each collider at its instance, on the ground, and a navmesh bake includes both the terrain and every scattered collider.

## Collision

With **Yeti.Physics3D** in the app, every `Terrain` whose `Collision` is set (the default) gets static colliders. Each chunk becomes a static triangle mesh built from the heights.

- **Ray hits, contacts and controller hits** report the terrain entity.
- **`Category`, `Mask` and `Friction`** on `Terrain` work like a `Collider3D`'s.
- **Edits rebuild only the chunks they touched,** on the next physics step. Bodies resting on a changed chunk are woken, so they fall or get lifted. `PhysicsWorld3D.TerrainChunkBuilds` counts the rebuilds, for profiling.
- **Moving the terrain entity,** or loading new data (a hot reload), rebuilds the whole terrain.
- **Character controllers** walk on terrain like any ground: up to their `SlopeLimit`, sliding down steeper slopes.
- Like mesh colliders, terrain triangles collide from above (they're one-sided), and never collide with other mesh colliders.

## Navigation

With **Yeti.Navigation**, `NavigationPlugin` adds a `TerrainNavGeometrySource` to `NavMesh3D.Sources`. Every bake then includes terrains whose `Navigation` is set (the default), with the same triangles physics uses. No physics is needed. Set `NavigationConfig.IncludeTerrain = false` to leave terrains out. Set the source's `SampleStep` to bake from every n-th sample, which is faster on large terrains.

## The editor

Select a terrain entity and open the **Terrain** panel.

- **Brush.** Pick a tool, then drag on the terrain in the 3D view. The brush outline follows the surface, with an inner ring where the full effect ends. Each stroke is one undo step, and what is scattered on the ground goes up and down with it.

  | Key | Tool |
  |---|---|
  | 1 | Raise |
  | 2 | Lower |
  | 3 | Smooth |
  | 4 | Flatten (towards the height where the stroke started) |
  | 5 | Set height (towards the panel's target height) |
  | 6 | Paint (the selected layer) |
  | Esc | Back to selecting |
  | [ and ] | Smaller and larger brush |

  Size, strength and falloff are in the panel, and under them where the brush is, with the height and the slope there. Painting goes on with the way the brush makes: at strength 1 one pass covers.
- **Limits, and Paint Everywhere.** The paint brush can be limited to a range of slopes and heights: rock only on slopes over 35 degrees, snow only above 60 meters. **Paint Everywhere** paints the selected layer on the whole terrain at once, wherever those limits allow, with soft edges.
- **Layers.** Add up to 8 layers, and set each one's texture, normal map, tiling, tint, triplanar mapping and **Surface** (a number of your choice for what it is made of, for footsteps). The folder button lists the project's images. Click a layer to paint with it. Height blend sets `BlendSharpness`.
- **Heightmap.** Choose a PNG and import it, or export one. Exports are 16-bit grayscale. Imports read 8- or 16-bit grayscale or color PNGs (the first channel), resampled to the terrain's size. Black is 0 and white is the height range. An import is one undo step.
- **Saving.** Terrain files are saved when you save the scene, or with **Save terrain** (the button shows `*` when there are unsaved edits).

All shortcuts, brush rates, colours and the defaults for new terrains are on `EditorConfig.Terrain` (`TerrainEditorConfig`).

## Limits

- Rotation and scale of the terrain entity are ignored.
- 8 layers at most. Normal maps work with at most 4 layers.
- Heights are a heightfield, so there are no caves or overhangs. Use meshes for those.
- Layer paths inside `.terrain` files aren't rewritten when you rename a texture in the editor.
- Physics rebuilds happen on the main thread, in the next step. A full-terrain change, such as an import, rebuilds every chunk at once.
- If two entities share one `TerrainData`, only one of them draws. Give each terrain its own data.
- A terrain is loaded whole; `WorldStreamer` doesn't split it into cells. For a very large world, place several terrain entities side by side. Entities may share one asset: each draws at its own corner with its own layer and shadow settings, and the GPU copy of the heights and splat is shared.

## See also

- [Rendering and shadows](rendering-and-shadows.md), [Physics](physics.md) and [Navigation](navigation.md).
- [Large scenes](large-scenes.md): LOD, impostors and the scatter sets that put forests on terrains.
- [Sky and atmosphere](sky-and-atmosphere.md) and [World streaming and scale](world-streaming.md): sky, fog, SSAO, decals, streaming and distance culling.
- API: [TerrainData](xref:Yeti.Terrains.TerrainData), [Terrain](xref:Yeti.Terrains.Terrain), [TerrainQueries](xref:Yeti.Terrains.TerrainQueries), [TerrainBrushes](xref:Yeti.Terrains.TerrainBrushes), [TerrainRendering](xref:Yeti.Graphics.TerrainRendering), [TerrainNavGeometrySource](xref:Yeti.Navigation.TerrainNavGeometrySource).
