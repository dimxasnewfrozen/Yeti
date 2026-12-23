# Large scenes: LOD, impostors, cutout and scatter

This guide covers drawing *a lot* of things: level of detail (LOD) for meshes and models, billboard impostors for the
farthest level, alpha-cutout materials for leaves and fences, and scatter sets that hold thousands of trees, rocks or
props without one entity per instance, painted with the editor's scatter brush. Read [Rendering and
shadows](rendering-and-shadows.md) first: everything here builds on its instancing and shadows.

Everything that draws lives in `Yeti.Client`. The scatter *data* is headless (`Yeti.Scatter` in `Yeti.Core`), so servers
load the same files for collision and navigation.

The Sandbox3D sample shows it all: `dotnet run -- --forest` scatters about 4,600 trees and rocks over rolling hills,
with three tree LODs, impostors, cutout leaves, a ring of `LodGroup` entities and a few model statues with impostors. L
turns LOD off and on, I impostors.

## Level of detail

A `LodGroup` gives an object up to four meshes or models of decreasing detail. Each camera picks one per object, every
frame, by how big the object looks (or how far it is). Put it next to a `MeshRenderer` (which supplies the material and
the shadow flags) or a `ModelRenderer` (tint, shader, flags):

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

app.OnStartup(a =>
{
    var meshes = a.Resources.Get<Meshes>();
    // Full detail while the sphere covers at least 30% of the view's height, then 10%, then 2%; smaller isn't drawn.
    var lod = LodGroup.FromMeshes((meshes.Sphere(1f, 32, 32), 0.3f), (meshes.Sphere(1f, 12, 12), 0.1f), (meshes.Sphere(1f, 6, 6), 0.02f));
    lod.FadeBand = 0.1f; // dither-crossfade over the 10% above each threshold
    a.World.CreateEntity(new Transform3D(new Vector3(0, 1, -20)), new MeshRenderer(default, new Material(Color.Gold)), lod);
});
```

`Level0` may be left empty: the renderer's own mesh or model is then the full-detail level.

| Field | Default | What |
|---|---|---|
| `Level0`..`Level3` | empty | A `Mesh` or a `Model`, and the `Threshold` down to which the level is used. An empty level ends the list. |
| `Metric` | `ScreenSize` | `ScreenSize`: the bounding sphere's radius over the half-height of the view at its distance (1 fills the view). `Distance`: meters to the camera; thresholds are then maximum distances. |
| `Impostor` | false | After the last mesh level, a billboard impostor (below). |
| `ImpostorThreshold` | 0 | The impostor is used down to this; past it nothing is drawn. 0 never culls. |
| `ImpostorShadows` | `Billboard` | `Billboard` casts a cheap cut-out shadow; `None` casts none. |
| `Hysteresis` | 0.1 | A level is kept until the metric is 10% past its threshold, so objects at a boundary don't flicker. |
| `FadeBand` | 0 | Crossfade two levels with a screen-door dither over this fraction above each threshold. With a band, hysteresis isn't needed and is ignored. |
| `Shadows` | `SameLevel` | Which level shadow passes draw: `SameLevel`, `OneCoarser` or `Coarsest` (cheaper shadow passes). |

Screen size is the better metric: it follows the field of view and the window, so zooming in brings detail back. For the
default 60° camera, an object of radius `r` has screen size `0.3` at about `5.8 × r` meters, `0.1` at `17 × r` and
`0.02` at `87 × r`.

**Batching.** LOD objects are always drawn instanced, batched by the level each camera chose, in the lit pass
and in every shadow pass. Each camera chooses separately: a minimap camera far above the world draws the coarse levels
while the main camera draws the fine ones, and each keeps its own hysteresis.

**Models.** A model level draws every mesh of the model with its own material, instanced. A glTF file whose nodes (or
meshes) are named `..._LOD0`, `..._LOD1`, ... holds its levels in one file: pass the same model for each level and each
draws only its own nodes (nodes without a suffix draw at every level). A plain `ModelRenderer` draws such a file at LOD 0.

```csharp
app.OnStartup(a =>
{
    var tree = a.Resources.Get<Models>().Load("tree.glb"); // nodes Tree_LOD0, Tree_LOD1, Tree_LOD2
    var lod = LodGroup.FromModels((tree, 0.25f), (tree, 0.08f), (tree, 0.03f));
    lod.Impostor = true; // then a billboard, never culled
    a.World.CreateEntity(new Transform3D(new Vector3(8, 0, -30)), new ModelRenderer(tree), lod);
});
```

The `Lods` resource has the global settings:

| Setting | Default | What |
|---|---|---|
| `Enabled` | true | Off draws everything at full detail and never culls: for comparing costs. |
| `ImpostorsEnabled` | true | Off keeps the last mesh level out to the impostor's threshold. |
| `Bias` | 1 | Multiplies every screen size (divides distances): a quality setting. 2 keeps detail twice as far. |
| `ForceLevel` | -1 | Forces every object to a level (the impostor counts as the level after the last mesh): for checking levels. |

Limits: LOD doesn't apply to animated models (entities with an `Animator`). Only the built-in shaders crossfade; an
object with a custom surface shader switches at once. LOD objects are opaque (cutout is fine; transparent albedo isn't
sorted).

## Impostors

An impostor is the farthest level of a `LodGroup`: one camera-facing quad per object, showing a picture of it. The
first time a group needs one, its full-detail level is rendered off-screen from `Impostors.Views` directions around its
up axis into two atlases, colour with coverage and normals. Baked atlases are cached per source (model, or mesh and
material) for the session, so every object sharing a model shares one atlas.

The quad turns about world up to face the camera, blends the two views nearest the camera's direction, is alpha-tested,
lit by the same lights and shadows as meshes using the baked normals, and fogged. It casts a cut-out billboard shadow
facing the light.

```csharp
app.OnStartup(a =>
{
    var impostors = a.Resources.Get<Impostors>();
    impostors.Views = 12;       // views around the up axis, 3..32 (default 8)
    impostors.Resolution = 512; // pixels per view, 32..2048 (default 256)
    impostors.AlphaCutoff = 0.4f;
});
```

Settings apply to impostors baked afterwards; `Impostors.Clear()` frees every atlas, and each is baked again when next
needed. An atlas is baked again by itself when its model, mesh or texture reloads, and freed when that asset is
unloaded; a bake that failed is tried again after a reload. At most `Impostors.MaxBakesPerFrame` atlases (2) are baked
a frame, so a scene with many impostor sources doesn't stall its first frame: until a group's atlas is ready, it draws
its last mesh level out to the impostor's threshold. An 8-view atlas of 256-pixel views is 3×3 tiles of 768×768, two of them, about 6
MB with mipmaps.

**Why N views and not octahedral impostors:** seen from the side or a little above, as trees, rocks and props on the
ground nearly always are, views around the up axis are sharp, cheap to bake and need no per-pixel depth. Octahedral
impostors pay off for objects seen from steep angles. From straight above, an N-view impostor shows its side view.

## Alpha cutout

Leaves, grass, fences and chain-link are textures with holes. Set `Material.AlphaCutoff` and the pixels whose alpha is
below it aren't drawn, in the lit pass and in every shadow pass (cascades, spot and point lights), so the shadows have
the same holes. A cutout surface is opaque: it writes depth, batches and casts shadows even when its albedo alpha is
below 255. `TwoSided` draws both faces (no culling, in shadow passes too) and lights the back face with the flipped
normal, for single-sheet leaves:

```csharp
app.OnStartup(a =>
{
    var leaves = a.Resources.Get<Textures>().Load("leaves.png");
    var material = new Material(Color.White, leaves) { AlphaCutoff = 0.5f, TwoSided = true };
    a.World.CreateEntity(new Transform3D(new Vector3(0, 2, -5)), new MeshRenderer(a.Resources.Get<Meshes>().Plane(2, 2), material));
});
```

Models: `ModelRenderer.AlphaCutoff` and `TwoSided` force it for every mesh. Left at 0 and false, the glTF file decides:
materials with `"alphaMode": "MASK"` cut out at their `alphaCutoff` (0.5 if unset), and `"doubleSided"` is honoured on
those cutout materials.

A custom surface shader receives the threshold as `uniform float alphaCutoff` and does its own `discard`; its shadow
variant (its own `.vert`) casts without the cutout. On native Vulkan the edges are
anti-aliased ([Foliage and wind](foliage-and-wind.md#translucency-cut-out-edges-and-thin-blades)); on SDL3 and raylib they are hard, and mipmapped
textures with a cutoff near 0.5 keep them stable.

## Scatter sets

A `ScatterData` holds many copies of a few prototypes: per instance a position, rotation, uniform scale and prototype
index (24 bytes in the file), sorted into square chunks (32 m by default). It is not one entity per instance. It loads
from a `.scatter` file through `ScatterAsset`, and a `ScatterRenderer` draws it with the entity's transform:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Transforms;

app.OnStartup(a =>
{
    var meshes = a.Resources.Get<Meshes>();
    var rock = ScatterPrototype.ForMesh(meshes.Sphere(0.6f, 12, 12), new Material(new Color(120, 116, 110)), "Rock");
    rock.Lod.Level0.Threshold = 0.05f;                                       // full detail down to 5% of the view...
    rock.Lod.Level1 = new LodLevel(meshes.Sphere(0.6f, 6, 6), 0.01f);        // ...then coarse, culled below 1%
    rock.Lod.FadeBand = 0.2f;
    rock.DrawDistance = 150f;                                                // and never past 150 m,
    rock.FadeDistance = 20f;                                                 // dithering out over the last 20 m

    var data = ScatterAsset.LoadNow(a.Resources.Get<AssetServer>(), "level1.scatter");
    a.World.CreateEntity(new Transform3D(), new ScatterRenderer(data, rock));
});
```

Each chunk is culled as a whole, then its instances one by one against the camera (or shadow tile) and their prototype's
`DrawDistance` and the camera's per-layer distance ([`Camera3D.LayerCullDistances`](world-streaming.md#distance-culling-per-layer), on the
renderer's `Layer`); each visible instance picks its prototype's LOD level per camera (the crossfade band, or the hysteresis, whose state is
kept per camera, field and chunk), and the
levels are drawn instanced. `ScatterPrototype` has the geometry and levels (`Lod`, a `LodGroup` whose `Level0` is
required), the `Material` (its albedo also tints model levels and impostors), `DrawDistance` (0 for none), `FadeDistance` (a band before the draw distance over which instances dither out with the LOD
crossfade's dither instead of popping; 0, the default, cuts off at once; shadows stay until the draw distance or `ShadowDistance`),
`CastShadows`, `ShadowDistance`, `ReceiveShadows`, and `FadeAsOccluder` with `OccluderOpacity` (instances fade when they hide a camera
rig's target, see [Cameras](cameras.md#occluders-fade-and-cutaway)).

### Model prototypes and shadow cost

A model prototype (rocks, stumps, logs from glTF files) takes the same LOD path as a mesh one: give its `Lod` more
levels (the same model again for a file with `_LOD0`, `_LOD1`... nodes) and an impostor. `ScatterPrototype.ForModel`
with distances sets that up in one call:

```csharp
var models = a.Resources.Get<Models>();
// The model to 40 m, then a billboard impostor baked from it to 160 m; shadows only within 60 m.
var rock = ScatterPrototype.ForModel(models.Load("rocks/boulder.glb"), detailDistance: 40f, drawDistance: 160f, shadowDistance: 60f, name: "Boulder");
rock.Lod.Shadows = LodShadows.Coarsest; // with more levels: the lightest one casts
```

Dense scatter's shadows are often most of a forest's cost, since each instance draws again in every cascade it
touches. Three settings cut that, all off by default:

- **`ShadowDistance`** (meters): beyond it instances still draw but cast nothing. The far cascades are coarse, so far
  rocks and trunks add little there. 0 casts as far as instances are drawn. It applies to `ScatterRenderer`s and
  foliage layers alike, on the CPU and GPU paths, and the quality tier scales it with the draw distance.
- **`Lod.Shadows`**: `OneCoarser` or `Coarsest` casts from a lighter mesh level than the camera sees.
- **`Lod.ImpostorShadows`**: an impostor casts a billboard shadow by default, or `None`.

### Placing instances in code

`ScatterPlacement.Place` is the brush's rule set, without the editor: give it a dab center, the rules, the prototypes
with weights, a seeded `ScatterRandom` (the same on every platform) and a probe that finds your surface. On a Yeti
terrain, use `ScatterPlacement.OnTerrain(terrainQueries)` as the probe ([Terrain](terrain.md#scattering-on-a-terrain));
for any other ground, write your own:

```csharp
var data = new ScatterData(chunkSize: 32f);
var random = new ScatterRandom(seed: 7);
var placed = new List<ScatterInstance>();
var rules = new ScatterBrushSettings { Radius = 10f, Density = 0.03f, Spacing = 3f, SlopeMax = 30f, ScaleMin = 0.8f, ScaleMax = 1.3f };
ScatterSurfaceProbe ground = (Vector2 xz, out Vector3 point, out Vector3 normal) =>
{
    point = new Vector3(xz.X, MathF.Sin(xz.X * 0.05f) * 3f, xz.Y); // your ground's height
    normal = Vector3.UnitY;
    return true;
};
for (var x = -200f; x <= 200f; x += 16f)
    for (var z = -200f; z <= 200f; z += 16f)
    {
        placed.Clear();
        ScatterPlacement.Place(new Vector3(x, 0, z), rules, [new ScatterChoice(0, 3f), new ScatterChoice(1, 1f)], ref random, ground, data, placed);
        data.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(placed));
    }
data.Save("assets/forest.scatter");
```

| `ScatterBrushSettings` | Default | What |
|---|---|---|
| `Radius` | 4 | The dab radius, meters. |
| `Density` | 0.05 | Target instances per m² of the chosen prototypes. A dab adds only what is missing, so painting over an area again doesn't pile up. |
| `Spacing` | 1 | The smallest distance between two instances (any prototype), meters. |
| `RandomYaw` | 360 | Random turn about up, degrees. |
| `ScaleMin`, `ScaleMax` | 0.8, 1.2 | Random uniform scale. |
| `AlignToNormal` | 0 | 0 upright (trees), 1 follows the surface (rocks). |
| `SlopeMin`, `SlopeMax` | 0, 35 | Accepted surface slope, degrees from horizontal. |
| `HeightMin`, `HeightMax` | -∞, +∞ | Accepted surface height (world Y). |
| `Offset` | 0 | Moves each instance along its up axis, times its scale (negative sinks it in). |

`ScatterData` also edits directly: `Add`, `Remove` (an exact instance), `RemoveInRadius`, `Near` (an allocation-free
enumerator), `CountInRadius`, `AnyWithin`, `Clear`, and `Save`/`ToBytes`/`Read` for the file. The file is a versioned
little-endian binary format (`"YSCT"`, chunk size, then per chunk its coordinates and instances); every count is checked
against the file before anything is allocated.

### The scatter brush

In the editor, select an entity with a `ScatterRenderer` and open **Window > Scatter** (or create one there: it makes a
new `.scatter` file and an entity drawing it). **Add Model...** adds a model of the project as a prototype; one whose parts are
named `_LOD0`, `_LOD1` and so on gets those levels and an impostor beyond the last. The rest of a prototype is in the Inspector. Then:

| Key | Default | What |
|---|---|---|
| Paint | B | Click and drag to scatter the checked prototypes. |
| Erase | E | Drag to remove instances (only the checked prototypes, unless you untick that). |
| Select | Escape | Back to selection and gizmos. |
| Smaller, Larger | `[`, `]` | Scale the brush radius by 1.25. |

The panel shows the prototypes (tick to paint, with weights) and the brush rules above. **Keep off layer** leaves the ground free
where a terrain layer is painted, such as a path. **Fill the Terrain** scatters over every terrain at once with these rules.
**Save set** writes the file; saving the scene does too.
Each stroke is one undo step (Ctrl+Z), recorded even while the game runs, since it edits the asset, not the scene. Every
key, colour and the stroke spacing are on `EditorConfig.Scatter`.

The brush paints onto any surface `EditorSurfaces` hits: every mesh and model renderer and every
[terrain](terrain.md) by default (`IncludeMeshes`, `IncludeTerrains`), and any raycast a game or package adds, such as a
procedural surface:

```csharp
#if DEBUG
app.OnStartup(a => a.Resources.Get<Yeti.Editor.EditorSurfaces>().Add(
    (Vector3 origin, Vector3 direction, float max, out float distance, out Vector3 normal) =>
    {
        // A flat plane at y = 0 as a stand-in for your own surface's raycast.
        distance = direction.Y < -1e-6f ? -origin.Y / direction.Y : -1f;
        normal = Vector3.UnitY;
        return distance >= 0 && distance <= max;
    }));
#endif
```

## Collision and navigation

Scattered trees usually need to block the player, but thousands of static bodies cost memory and broadphase time.
`ScatterColliders` (in `Yeti.Physics3D`) gives the instances near what matters static colliders and removes them again:
the chunks within `Radius` (default 40 m) of any entity tagged `ScatterFocus` get one static body per instance, in the
fixed step before physics.

In the editor, **Make Solid** in the Scatter panel makes them from the models: a post for something tall that is thin at its foot,
such as a tree's trunk, a ball for something round, else a box. It also tags the player. In code:

```csharp
using Yeti.Physics3D;

// Next to the ScatterRenderer (or alone, on a server): one collider per prototype, in instance space.
forest.Add(new ScatterColliders(data, Collider3D.Capsule(0.3f, 6f, new Vector3(0, 3, 0)), Collider3D.Sphere(0.6f)));
player.AddTag<ScatterFocus>();
```

The instance's scale multiplies each collider. The generated bodies carry `ScatterCollider`, which says which scatter
entity and instance they stand for, so a raycast that hits a tree can find it (to chop it down: remove the instance
from the data, and the chunk's colliders rebuild). They are runtime state: don't save a scene while they exist. A
radius of 0 gives every instance a collider (small sets, servers). For your own scheme (triggers, gameplay), enumerate
`ScatterData.Near(focus, radius)` each tick instead.

**Navigation.** `NavigationPhysics3DPlugin` also adds a `ScatterNavGeometrySource`, which bakes every instance's
collider into the navmesh whether or not its chunk is streamed in (and the physics source skips the streamed bodies, so
nothing is added twice).

## Costs

Measured in Sandbox3D on an RTX 4060 Laptop (Release, 1920×1080, `--forest --smoke 6 --bench`, the camera 160 m out over
the forest, 4 cascades plus spot and point shadows; frame times averaged over seconds 2 to 6):

| Setup | Frame |
|---|---|
| LOD and impostors (the default) | 9.0 ms |
| LOD, impostors off (the last mesh level, ~18 triangles, all the way) | 8.3 ms |
| LOD off (every tree at full detail, ~2,700 triangles) | 12.2 ms |

At this scale the LOD saves a quarter of the frame. The far trees' last mesh level is so cheap that impostors cost a
little more than it does here (their fragment shading is heavier); they pay off when the far level would otherwise be a
real mesh. Culling is per instance on the CPU: a chunk of a few hundred instances takes microseconds, and LOD selection
and scatter culling allocate nothing.

## GPU-driven meshlets (native Vulkan)

Meshlets split big meshes into small pieces that the GPU culls one by one. They are **off by default**, because on most scenes
they are no faster than the classic path: they pay off with dense meshes that are mostly hidden. Measure your scene with
[`FrameTimeProbe`](rendering-performance.md#measuring-what-a-feature-costs) before you keep them on.

On the native Vulkan backend static meshes are cut into **meshlets** of up to 64 vertices and 124 triangles. The GPU skips
the ones outside the view, facing away, or hidden behind nearer geometry (tested against the camera's own depth, without
popping), and draws the rest with the same shaders as before, so the picture doesn't change. GPUs with mesh shaders
(NVIDIA Turing and newer, AMD RDNA2 and newer, Intel Arc) use them; others cull in a compute pass. On SDL3 and raylib
every mesh draws through the classic path.

```csharp
// Settings are read when meshes upload: insert your own before ClientPlugin to turn meshlets on.
app.Resources.Insert(new MeshletRendering { Mode = MeshletRenderingMode.Auto, MinTriangles = 512, ConeCulling = true });

// Later: off and on again at run time (meshes keep their meshlet buffers), and the counters.
var meshlets = app.Resources.Get<MeshletRendering>();
meshlets.Mode = MeshletRenderingMode.Off;
var stats = app.Resources.Get<RenderStats>();
Console.WriteLine($"{stats.MeshletDraws} meshlet draws, {stats.MeshletsSubmitted} meshlets submitted");
```

| Setting | Default | What it does |
|---|---|---|
| `Mode` | `Off` | `Auto`: meshlets on native Vulkan; `Off`: always the classic path |
| `MinTriangles` | 256 | smaller meshes keep the classic path (read at upload) |
| `BuildWhileOff` | `false` | prepare the meshlets at upload even while `Mode` is `Off`, so you can switch them on later |
| `FrustumCulling`, `ConeCulling`, `OcclusionCulling` | `true` | the three tests |
| `CpuStatistics` | `false` | also counts frustum- and cone-culled meshlets on the CPU into `RenderStats` (costs CPU time) |

What draws as meshlets: static meshes (no skinning, not rewritten at run time) with at least `MinTriangles` triangles,
drawn by the built-in lit and shadow shaders, opaque (an albedo alpha of 255 and opaque vertex colours, because the
meshlets of one draw rasterize in any order), single or instanced. Everything else keeps the classic path. Set
`YETI_DEBUG_NO_MESHLETS=1` to switch the path off for a run (A/B comparisons).

Where the meshlets come from: `yeti-import` adds them to `.glb` models at publish, as the `YETI_meshlets` glTF
extension (meshoptimizer v1.3 builds them, with tight bounds and cones; `--no-meshlets` leaves models as they are; see
[Textures and import](textures-and-import.md#models-meshlets)). A model without them (an
unimported file in a Debug run, a generated mesh) gets simpler meshlets built when it loads, in index order: the same
triangles, so the same pixels, but looser bounds that cull less.

## What's not there yet

- No octahedral impostors, no impostor depth (they are flat cards), and no saving baked atlases to disk.
- Scatter sets cull and pick LOD levels on the CPU per camera and shadow tile, on every backend. For dense procedural grass and trees placed, culled (with Hi-Z occlusion) and drawn on the GPU, use a `FoliageLayer` ([GPU particles and foliage](gpu-effects.md#gpu-foliage)); it reuses `ScatterPrototype` and the brush rules.
- LOD doesn't apply to animated models; scatter instances can't be animated or tinted individually.

## See also

- [Rendering and shadows](rendering-and-shadows.md): instancing, shadows, surface shaders.
- [Terrain](terrain.md): the ground scatter sets usually stand on.
- [GPU particles and foliage](gpu-effects.md): procedural foliage layers, on the CPU or the GPU.
- [World streaming and scale](world-streaming.md) and [Sky and atmosphere](sky-and-atmosphere.md): per-layer cull distances, streaming, fog and sky for big outdoor scenes.
- [Navigation](navigation.md) and [Physics](physics.md).
- API: [MeshletRendering](xref:Yeti.Graphics.MeshletRendering), [LodGroup](xref:Yeti.Graphics.LodGroup), [Lods](xref:Yeti.Graphics.Lods), [Impostors](xref:Yeti.Graphics.Impostors), [ScatterRenderer](xref:Yeti.Graphics.ScatterRenderer), [ScatterData](xref:Yeti.Scatter.ScatterData), [ScatterPlacement](xref:Yeti.Scatter.ScatterPlacement), [ScatterColliders](xref:Yeti.Physics3D.ScatterColliders).
