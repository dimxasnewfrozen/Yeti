# Foliage and wind

This guide covers the material settings that make leaves and grass look right, and the wind that moves them. For placing thousands of plants, see [Large scenes](large-scenes.md) (trees and rocks as scatter sets) and [GPU foliage](gpu-effects.md#gpu-foliage) (grass and undergrowth). [Build a small forest](how-to/small-forest.md) puts it all together.

## Translucency, cut-out edges and thin blades

A `Material` can let the sun through, for thin leaves, grass blades, paper and cloth, and cut-out and thin foliage is anti-aliased. Everything is off by default except the cut-out anti-aliasing.

| Field | Default | What |
|---|---|---|
| `Translucency` | 0 | How much directional light (the sun) passes through, 0..4: 0 an opaque surface, 1 lets through as much as the lit side reflects. The surface glows softly through its back face and most when you look towards the sun through it. Its shadow is taken on its lit side, so a leaf doesn't shadow its own back. Point and spot lights don't pass through. |
| `TranslucencyColor` | white | Tints the light that passes through, on top of the albedo: a warm yellow-green makes sunlit leaves glow. |
| `Thickness` | 0 | 0..1: 0 paper-thin, 1 lets nothing through. The forward glow fades twice as fast as the soft back light. |
| `TwoSided` | off | Draws both faces and lights each with the normal facing the viewer (two-sided lighting): use it with translucency on single-sheet geometry. |

A translucent material is also shaded as foliage: its `OcclusionMap` darkens its reflections by view angle and roughness (specular occlusion), not only its ambient light, so leaves in a dense crown lose the open sky's sheen.

```csharp
var leaves = new Material(new Color(70, 110, 45), leafTexture)
{
    AlphaCutoff = 0.5f,
    TwoSided = true,
    Translucency = 0.6f,                            // the sun shines through
    TranslucencyColor = new Color(255, 236, 150),   // warm
    Thickness = 0.2f,
};
```

Foliage layers ([GPU foliage](gpu-effects.md#gpu-foliage)) take two more fields on their `FoliagePrototype`:

| Field | Default | What |
|---|---|---|
| `BladeWidth` | 0 (off) | The width (m) of the prototype's thinnest blades. Where a blade would be thinner on screen than `FoliageSettings.MinBladePixels` (1), the instance widens across, at most 8 times, and keeps that fraction of its pixels, dithered, so distant grass keeps its coverage instead of falling between pixels. Only on cameras with temporal anti-aliasing, whose history averages the dither. |
| `RootOcclusion` | 0 | 0..1: how much the plants around an instance shade its base. Its ambient light and reflections darken from `1 - RootOcclusion` at the root to none at its bend height, the reflections by view angle (specular occlusion). |

```csharp
var prototype = new FoliagePrototype(grass) { BladeWidth = 0.05f, RootOcclusion = 0.5f };
```

**Cut-out edges.** `Lighting.AntiAliasCutouts` (on) smooths the edges of `AlphaCutoff` surfaces. A camera drawing straight into the multisampled window (`WindowConfig.MsaaSamples`, no post-processing) uses alpha-to-coverage: the alpha, sharpened to about a pixel around the cutoff, becomes the samples' coverage. A camera with temporal anti-aliasing dithers the edge instead, and averages it: the dither (and that of widened blades and level crossfades) moves every frame. Other cameras keep the plain alpha test. Turn it off for the old hard edges.

**Where it runs.** All of it runs on the native Vulkan backend. SDL3 gets the translucency only (no blade widening, root occlusion or cut-out anti-aliasing); raylib ignores all of it. `Classic` lighting ignores the translucency.

**Cost.** No extra passes: the work is in the camera pass, and in our measurements it stayed within the noise of the frame time.

## Wind

Trees and plants can move in a world wind, hierarchically: the trunk sways from its base, the branches bend and the leaves flutter, and gusts travel across the world. The wind is the `Wind` resource (added by `ClientPlugin`); each surface opts in with a `WindResponse`, so ordinary meshes and existing scenes don't move.

| `Wind` | Default | What |
|---|---|---|
| `Direction` | (1, 0.35) | The direction on XZ (normalized; zero: no wind). The same default as `FoliageSettings.WindDirection`. |
| `Strength` | 1 | Multiplies every response: 1 moves a surface by its response's meters, 0 stills everything. |
| `GustStrength` | 0.6 | How much a gust adds to `Strength` at its peak. |
| `GustScale`, `GustSpeed` | 40 m, 8 m/s | The size of a gust's patch and how fast gusts travel downwind (a noise that scrolls along `Direction`). |
| `TrunkFrequency`, `BranchFrequency`, `FlutterFrequency` | 0.25, 0.9, 4 Hz | How often each level moves. |
| `DefaultHeight` | 8 m | The trunk height of a response without one, when the renderer doesn't know the mesh's bounds. |

A level can set its own wind in **Window > Lighting** ([A scene's look](rendering-and-shadows.md#a-scenes-look)): `WindDirection` turns trees and foliage layers together, `WindStrength` and the gust fields set this resource, and `FoliageBend` sets `FoliageSettings.WindStrength`.

| `WindResponse` | Default | What |
|---|---|---|
| `Trunk` | 0 | How far the top of the trunk moves (m at strength 1): it leans downwind, sways around the lean and sinks a little to keep its length. Trees about 0.1 to 0.4. |
| `Branch` | 0 | How far a branch tip bends, downwind and up (m). Trees about 0.05 to 0.2. |
| `Flutter` | 0 | How far a leaf flutters, fast, up and down (m). About 0.01 to 0.05. |
| `Height` | 0 | The object-space trunk height: the sway grows from nothing at the object's origin to full there. 0 uses the top of the mesh's (or model's) bounds, else `Wind.DefaultHeight`. |
| `VertexColors` | off | Take the weights from the vertex colours (below) instead of the height. |

Put it on `Material.Wind` (`MeshRenderer`, scatter and LOD meshes), `ModelRenderer.Wind`, or `FoliagePrototype.Wind`. A foliage prototype uses only `Branch` and `Flutter`: its trunk is the bend from the root that `Stiffness` and `FoliageSettings` already give it, and its grass keeps its interaction with `FoliageInteractor`s. Its `Height` defaults to `BendHeight`.

```csharp
// A CC0 tree without painted colours: the height gives the weights.
world.CreateEntity(new Transform3D(at), new ModelRenderer(oak) { Wind = new WindResponse(trunk: 0.25f, branch: 0.1f, flutter: 0.03f) });

// A wind-painted tree: R flutter mask, G branch phase, B branch stiffness, A trunk weight.
var bark = new Material(Color.White, barkTexture) { Wind = new WindResponse(0.25f, 0.12f, 0.03f) { VertexColors = true } };

// Crowns in a foliage layer: branches and leaves on top of the layer's sway.
var crown = new FoliagePrototype(crownPrototype) { Stiffness = 12f, Wind = new WindResponse(0f, branch: 0.12f, flutter: 0.04f) };

app.Resources.Get<Wind>().Strength = 1.6f; // a storm
```

**The vertex-colour convention** (`VertexColors = true`), the common one for wind-painted trees:

| Channel | Meaning |
|---|---|
| R | Leaf flutter mask: 1 flutters, 0 doesn't. |
| G | Branch phase, 0..1: give each branch its own value so they don't move in step. |
| B | Branch stiffness: 1 doesn't bend, 0 bends fully. |
| A | Trunk weight: 0 at the base, 1 where the trunk sway is full. |

Without it, the weights come from the vertex's object-space height `h` over `Height`: the trunk sway with `h²`, the branch bend and the flutter with `h`, and the branch phase from the vertex's position. A mesh without vertex colours reads white (everything moves fully), so leave `VertexColors` off for unpainted meshes.

**Motion, shadows and ray tracing.** The previous frame's wind goes into the motion vectors, so temporal anti-aliasing and the occlusion history don't smear moving leaves. Shadow maps draw the same displacement, so shadows stay attached. The ray-tracing scene (its acceleration structures) keeps the rest pose: ray-traced shadows, reflections and GI see the plants unmoved. Windy surfaces skip the meshlet path (its culling bounds don't know the wind) and draw through the classic one. Each object takes its phase and its gust from where it stands, and the time is `Time.Elapsed`, so fixed-step captures repeat exactly.

**Where it runs.** The native Vulkan backend. SDL3 and raylib draw these surfaces at rest; SDL3's foliage keeps its sway from `FoliageSettings`. Animated (skinned) models ignore `ModelRenderer.Wind`.

**Cost.** No extra passes. Only surfaces with a response run the wind, in their vertex stage: twice in the lit pass (this frame and the last, for the motion vectors) and once in the shadow pass.

## See also

- [Rendering and shadows](rendering-and-shadows.md#materials-and-the-lighting-model): the rest of `Material`, and [material files](rendering-and-shadows.md#material-files) to share one between plants.
- [Large scenes](large-scenes.md), [GPU particles and foliage](gpu-effects.md) and [Terrain](terrain.md).
- The Wildwood sample's `ForestDressing` and `Plants.cs` use everything on this page.
- API: [Material](xref:Yeti.Graphics.Material), [Wind](xref:Yeti.Graphics.Wind), [WindResponse](xref:Yeti.Graphics.WindResponse), [FoliagePrototype](xref:Yeti.Graphics.FoliagePrototype).
