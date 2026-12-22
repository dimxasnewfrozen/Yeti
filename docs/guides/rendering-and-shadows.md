# Rendering and shadows

This guide covers Yeti's 3D renderer: lights, physically based materials, image-based lighting and reflection probes, clustered lighting for scenes with hundreds of lights, the four kinds of shadow, cascades, the limits you can tune, instancing, custom surface shaders, render targets, the post-processing stack (ambient occlusion, auto-exposure, filmic tone mapping, bloom, depth of field, temporal anti-aliasing and screen-space reflections) and lit particles. [Your first 3D scene](first-3d-scene.md) is the gentler introduction; read it first if you haven't.

Everything here lives in `Yeti.Client`, so the code goes in your **client** project (a server never draws). The components still go in scene files: a server skips the ones it doesn't know.

The Sandbox3D sample (`samples/Sandbox3D.*`) uses the classic features on this page. Its README lists the keys: F3 shows a field of 5,000 instanced blocks, F4 turns instancing off, F7 turns shadows off, F10 tints the shadow cascades, and G spawns a crowd of animated robots. The Wildwood sample (`samples/Wildwood`) shows most of the advanced ones in a forest, each with a switch in its developer panel (F1; [GPU particles and foliage](gpu-effects.md#the-wildwood-sample)).

**Two backends, two feature sets.** PBR, image-based lighting, probes, ambient occlusion, auto-exposure, the tone mappers, bloom and depth of field run on both backends. Clustered lighting, temporal anti-aliasing, screen-space reflections, volumetric fog, GPU particles and GPU foliage need compute shaders and storage buffers, so they run on the **SDL3 backend** only; on raylib (OpenGL 3.3) they fall back quietly to the older path. [What runs where](gpu-effects.md#what-runs-where) has the full table.

## Lights

A light is an entity with a `Transform3D` and one of these components:

| Component | Fields | Shines |
|---|---|---|
| `DirectionalLight` | `Color`, `Intensity`, `CastShadows` | Everywhere, down the entity's local -Z. Position doesn't matter. |
| `PointLight` | `Color`, `Intensity`, `Range`, `CastShadows` | In every direction, fading to zero at `Range` meters. |
| `SpotLight` | `Color`, `Intensity`, `Range`, `InnerAngle`, `OuterAngle`, `CastShadows` | A cone down local -Z. Full brightness inside `InnerAngle`, nothing past `OuterAngle` (half-angles in degrees, up to 89). |

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

app.OnStartup(a =>
{
    // A sun, tilted down, that casts shadows.
    a.World.CreateEntity(
        new Transform3D(Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.6f, -0.9f, 0)),
        new DirectionalLight(Color.White, 1f, castShadows: true));

    // A warm lamp with shadows in every direction, and a spot light aimed down.
    a.World.CreateEntity(new Transform3D(new Vector3(-3, 3, 2)),
        new PointLight(new Color(255, 170, 90), 1.2f, range: 12f, castShadows: true));
    a.World.CreateEntity(
        new Transform3D(new Vector3(4, 5, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2)),
        new SpotLight(Color.White, 2f, range: 15f, innerAngle: 15f, outerAngle: 25f, castShadows: true));
});
```

**How many lights count.** Each camera uses up to 4 directional, 8 point and 4 spot lights by default. When there are more, it picks the visible ones, preferring bright and near lights. The limits are settings on the `Lighting` resource:

| Setting | Default | Range |
|---|---|---|
| `MaxDirectionalLights` | 4 | 1..16 |
| `MaxPointLights` | 8 | 0..64 |
| `MaxSpotLights` | 4 | 0..64 |
| `MaxShadowedSpotLights` | 2 | 0..16 |
| `MaxShadowedPointLights` | 1 | 0..8 |

The limits are compiled into the shaders, so set them **while building the app**, before it starts. Setting one later throws. **Window > Lighting** in the editor shows them, how much of the uniform budget they use, the ambient light and the default light.

Ambient light and fog are on `Lighting` too (`Ambient`, `Fog`), and a scene can override them through its `SceneSettings` ([Scenes and prefabs](scenes-and-prefabs.md#scene-settings)). `Lighting.GroundAmbient` makes the ambient light hemispheric: `Ambient` from above, `GroundAmbient` from below. A `Sky` can set both, and a time of day drives them ([Sky and atmosphere](sky-and-atmosphere.md)). With no light entities at all, `Lighting.UseDefaultLight` lights the scene from `DefaultLightDirection`, so meshes are never black by accident.

With **clustered lighting** (below, SDL3), the point and spot limits no longer apply: every surface takes the lights of its own part of the view, up to about a thousand in the scene.

## Materials and the lighting model

Since M22 the built-in 3D shaders are **physically based** (PBR): metallic-roughness materials, GGX specular and an energy-conserving diffuse, lit in linear light. That is `Lighting.Model = LightingModel.Pbr`, the default. `LightingModel.Classic` keeps the pre-M22 look (Lambert plus a little Blinn-Phong, in display values) and ignores the PBR inputs; set it when you want the old look back, and you can switch at any time:

```csharp
app.Resources.Get<Lighting>().Model = LightingModel.Classic;
```

A surface facing a light keeps the brightness Classic gave it, so existing scenes don't get darker or brighter. `Material` gained the PBR inputs:

| Field | Default | What |
|---|---|---|
| `Metallic` | 0 | 0 a dielectric (plastic, wood, stone), 1 a metal, whose `Albedo` tints its reflections. Multiplies the map's blue channel. |
| `Roughness` | 0.8 (`Material.DefaultRoughness`) | 0 a mirror, 1 fully matte. 0.8 is the closest to the Classic look; lower it for satin or gloss. Multiplies the map's green channel. |
| `MetallicRoughnessMap` | none | glTF's packing: roughness in green, metalness in blue. |
| `NormalMap`, `NormalScale` | none, 1 | A tangent-space normal map, OpenGL convention (+Y up, as glTF). |
| `OcclusionMap`, `OcclusionStrength` | none, 1 | Red channel; darkens the indirect (ambient and image-based) light only. |
| `EmissiveMap`, `EmissiveColor`, `EmissiveIntensity` | none, black, 1 | Light the surface adds on top of its lighting. Above 1 it blooms. Unlike the older `Emissive`, which blends towards the albedo, this adds. |

```csharp
var brass = new Material(new Color(225, 190, 120)) { Metallic = 1f, Roughness = 0.35f };
var tiles = new Material(Color.White, tileAlbedo)
{
    NormalMap = tileNormals,
    MetallicRoughnessMap = tileMetalRough,
    OcclusionMap = tileOcclusion,
};
var lantern = new Material(new Color(40, 30, 20)) { EmissiveColor = new Color(255, 180, 90), EmissiveIntensity = 4f };
```

Use the constructors (`new Material(...)`): they set the roughness, normal scale, occlusion strength and emissive intensity defaults. `default(Material)` has roughness 0, a mirror.

**Models.** glTF materials bring all of it: the metallic and roughness factors, the normal, occlusion and emissive maps (with `KHR_materials_emissive_strength`), on both backends.

- **glTF colours are linear.** glTF stores `baseColorFactor` and vertex colours as linear light, and Yeti converts them to display colours once, when the model loads. They then match other tools under both PBR and `Classic`. Before M22, Yeti drew these linear values as display colours, so glTF models looked darker and more saturated than intended; under `Classic` they now look lighter.
- **A glTF material without `pbrMetallicRoughness`** gets glTF's own defaults, metallic 1 and roughness 1: a rough metal, as the specification says (and, as raylib does, its texture maps aren't read). If a model comes out dark and metallic, its exporter left the block out; fix the file or override the material.
- OBJ and the other formats carry no PBR data, so their materials are matte dielectrics (metallic 0, roughness 0.8).
- **Tangents** are read from the file when it has them. A mesh with a normal map and no tangents gets them generated at import (UV-derived, weighted as MikkTSpace does). A mesh without tangents drawn with a normal map you set yourself gets a per-pixel tangent frame from the UV derivatives.
- **Two-channel normal maps work**: the lit, terrain and decal shaders rebuild Z from X and Y, so BC5 normal maps (as [the import pipeline](textures-and-import.md) writes them) look right.

### Foliage: translucency, cut-out edges and thin blades

Since M24 a `Material` can let the sun through, for thin leaves, grass blades, paper and cloth, and cut-out and thin foliage is anti-aliased. Every default leaves existing materials as they were.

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

**Where it runs.** All of it runs on the native Vulkan backend. SDL3 gets the translucency only (no blade widening, root occlusion or cut-out anti-aliasing); OpenGL (frozen since M23b) ignores all of it. `Classic` lighting ignores the translucency.

**Cost and effect** (Showcase dawn view, 1280×720, RTX 4060 Laptop, M24 A1). The grass uses `Translucency` 0.6, `Thickness` 0.2, `BladeWidth` 0.05 m and `RootOcclusion` 0.5. There are no new passes: the work is in the camera pass, whose GPU time (13.7 and 13.6 ms before, 14.6 and 12.2 ms after, `YETI_DEBUG_GPU_PASSES=300`, v-sync off) moved within its run-to-run noise. On a still camera (frames 200 and 201, rows 400 and below, pixels changing by more than 20 luma), the flicker went from 0.091 % to 0.097 %. That is wind and fireflies on near grass, which the brighter, back-lit blades make a little more visible, not shimmer. The widening acts on the distant meadow, which this view keeps under the fog, and it doesn't show in that count (with the fireflies off, rows 250..400: 0.015 % before, 0.016 % after; panned at 0.2 rad/s with motion compensation, 0.054 % both).

### Wind

Since M24, trees and plants can move in a world wind, hierarchically: the trunk sways from its base, the branches bend and the leaves flutter, and gusts travel across the world. The wind is the `Wind` resource (added by `ClientPlugin`); each surface opts in with a `WindResponse`, so ordinary meshes and existing scenes don't move.

| `Wind` | Default | What |
|---|---|---|
| `Direction` | (1, 0.35) | The direction on XZ (normalized; zero: no wind). The same default as `FoliageSettings.WindDirection`. |
| `Strength` | 1 | Multiplies every response: 1 moves a surface by its response's meters, 0 stills everything. |
| `GustStrength` | 0.6 | How much a gust adds to `Strength` at its peak. |
| `GustScale`, `GustSpeed` | 40 m, 8 m/s | The size of a gust's patch and how fast gusts travel downwind (a noise that scrolls along `Direction`). |
| `TrunkFrequency`, `BranchFrequency`, `FlutterFrequency` | 0.25, 0.9, 4 Hz | How often each level moves. |
| `DefaultHeight` | 8 m | The trunk height of a response without one, when the renderer doesn't know the mesh's bounds. |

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

**Where it runs.** The native Vulkan backend (renderer v2). SDL3 and OpenGL draw these surfaces at rest; SDL3's foliage keeps its sway from `FoliageSettings`. Animated (skinned) models ignore `ModelRenderer.Wind`.

**Cost** (Showcase dawn view, 1280×720, RTX 4060 Laptop, M24 A3; its tree crowns use `Branch` 0.12 and `Flutter` 0.04). There are no new passes: every draw record grows by 64 bytes, and only surfaces with a response run the wind in their vertex stage (two evaluations in the lit pass, this frame's and last frame's for the motion vectors, one in the shadow pass). One reading with `YETI_DEBUG_GPU_PASSES=300`: camera pass 9.00 ms (p10 8.89, p90 9.17), shadow atlas 0.12 ms, all passes 10.05 ms.

### Image-based lighting

With PBR, surfaces take their indirect light from the **sky** rather than the flat or hemispheric ambient: the sky of the first 3D camera that has a `Sky` is captured into an environment map and prefiltered (diffuse irradiance, and a reflection map per roughness level). Shiny surfaces reflect the sky, and rough ones pick up its colours by direction (darker below, the horizon's tint at the sides). Without a sky, or with it off, the hemispheric ambient stays.

It's on by default, and lives in `Lighting.Ibl`, a struct; change a copy and assign it back:

```csharp
var lighting = app.Resources.Get<Lighting>();
var ibl = lighting.Ibl;
ibl.SpecularIntensity = 0.8f;   // dim the sky's reflections a little
ibl.MatchAmbient = false;       // light at the sky's own brightness
lighting.Ibl = ibl;
```

| Field | Default | What |
|---|---|---|
| `Enabled` | true | The sky lights PBR surfaces. `default(ImageBasedLighting)` turns it off. |
| `Specular` | true | The sky's and the probes' reflections. Off, reflections come from the hemispheric ambient (the Low tier turns them off). |
| `Intensity`, `SpecularIntensity` | 1, 1 | Multiply the diffuse light and the reflections. |
| `MatchAmbient` | true | Scales the sky's diffuse light so that its light from straight above equals `Lighting.Ambient`: your ambient colour and level stay (and a time of day keeps its night), and you gain the sky's directions. Off, a bright sky lights at its own brightness, which is two or three times the default ambient. |
| `MinFramesBetweenBakes` | 2 | The bake reruns only when the sky changes (colours, sun, images, exposure, fog), at most every this many frames. |

The bake runs on the GPU in two small fragment passes spread over two frames, on both backends, and never waits for the GPU, so a running time of day is cheap.

### Reflection probes

The sky's reflection doesn't know about the room a surface is in. A `ReflectionProbe` does: it captures the scene around it into its own environment map, and PBR surfaces inside its box take their reflections and indirect light from it, parallax-corrected to the box, fading over `BlendDistance` at its faces into the sky's light.

```csharp
app.OnStartup(a =>
{
    var hall = a.World.CreateEntity(new Transform3D(new Vector3(0, 2.5f, 0)),
        new ReflectionProbe { Size = new Vector3(12, 5, 20), BlendDistance = 1.5f });
    a.Resources.Get<ReflectionProbes>().BakeAll();   // after the scene is built
});
```

- **Baking** is on demand: `ReflectionProbes.Bake(entity)` or `BakeAll()`. It runs on the GPU over the next frames, one probe every two frames (six views, then the filtering). A probe captures what's static, so bake again after the scene around it changes; moving a probe moves its box, not its capture.
- **Fields:** `Size` (10 × 5 × 10 m, world axes, centred on the entity), `BlendDistance` (1 m), `Intensity` (1), `CaptureOffset` (the capture point inside the box), `Enabled`. `default(ReflectionProbe)` is disabled; use the constructor.
- **Limits:** each camera uses its 4 nearest baked probes (`ReflectionProbes.MaxPerView`), the smallest box first where they overlap. At most `MaxProbes` (8, up to 32) are baked at once; each holds a 256 × 128 RGBA16F row of the lighting atlas. `CaptureResolution` (128), `CaptureNear`, `CaptureFar` and `LayerMask` shape the capture.
- Probes light PBR surfaces only, and only while IBL and the quality tier allow them (`QualityTier.ReflectionProbes`; off at Low).

## Clustered lighting

The uniform light arrays above hold a few lights per camera. A night scene with lanterns, embers and fireflies needs hundreds. **Clustered lighting** (SDL3) cuts each camera's view into a grid of clusters (16 × 9 screen tiles × 24 logarithmic depth slices), a compute pass lists the point and spot lights that reach each cluster, and every lit surface loops over its own cluster's list. A scene can then have about a thousand small lights at once.

It's **on by default where it can run**: `Lighting.Clustered.Mode` is `Auto`, which uses clusters on the SDL3 backend from the High quality tier up and quietly keeps the uniform path elsewhere. `On` uses them whatever the tier (on OpenGL it logs one warning and keeps the uniform path); `Off` never does.

```csharp
var lighting = app.Resources.Get<Lighting>();
lighting.Clustered = new ClusteredLighting
{
    Mode = ClusteredLightingMode.On,
    MaxLightsPerCluster = 64,
    DebugHeatmap = true,       // tint surfaces by their cluster's light count
};
```

| Field | Default | What |
|---|---|---|
| `Mode` | `Auto` | `Off`, `Auto` (SDL3, High and Ultra) or `On` (SDL3, every tier). |
| `TilesX`, `TilesY`, `Slices` | 16, 9, 24 | The grid; each side 1..64, at most 32,768 clusters. |
| `MaxLights` | 1,024 | Point and spot lights sent to the GPU per frame, the strongest first (up to 65,536). |
| `MaxLightsPerCluster` | 128 | The most one cluster lists, keeping the strongest (up to 1,024): a pixel loops over at most this many. |
| `DebugHeatmap`, `HeatmapMaxLights` | false, 32 | Tints each clustered surface from blue (no lights) through green and yellow to red at `HeatmapMaxLights`, white beyond. |

**What stays the same.** Directional lights, the ambient and every shadow work as before: the shadow-casting spot and point lights are still the best `MaxShadowedSpotLights` and `MaxShadowedPointLights` of the camera, and keep their shadows in the clusters. Everything lit through `yeti_lighting.glsl` uses the clusters (the built-in lit shader, terrain, GPU foliage, impostors, decals, your surface shaders that include it) and lit GPU particles do too. Reflection probe bakes and CPU particles keep the uniform path.

**Cost.** One compute pass per 3D camera, and per pixel a loop over its cluster's lights. Memory: 64 bytes per light and 4 bytes per light slot of every cluster (64 KB and 1.7 MB at the defaults). `RenderStats.ClusteredViews` and `ClusteredLights` say what ran last frame; `ClusteredViews` is 0 on the uniform path.

## Shadows

Every light type can cast shadows. Tick `CastShadows` on the light, and that's it. There are four kinds:

| Kind | Made by | How it works |
|---|---|---|
| **Directional, one map** | a `DirectionalLight`, `Shadows.Cascades = 1` (the default) | One shadow map fitted to the camera's view, out to `Shadows.Distance`. Good up to about 40 m. |
| **Directional, cascaded** | the same light, `Shadows.Cascades` 2..4 | Several maps, each covering a slice of the view: sharp near the camera, coarser far away. For long shadow distances. |
| **Spot** | a `SpotLight` | One perspective map covering the cone, out to its `Range`. |
| **Point** | a `PointLight` | Six maps, one per cube face, out to its `Range`. The most expensive shadow there is. |

Only **one** directional light casts: the first one found with `CastShadows` set. Of the spot and point lights lighting a camera, the best `MaxShadowedSpotLights` (2) and `MaxShadowedPointLights` (1) with `CastShadows` cast; the others still light, without shadows.

**What casts and receives.** `MeshRenderer` and `ModelRenderer` have `CastShadows` and `ReceiveShadows`, both on by default. Transparent objects (albedo alpha below 255) don't cast. Particles neither cast nor receive.

**Which cameras.** `Camera3D.Shadows` is `Auto` by default: window cameras draw shadows, and cameras that draw into a render target (a minimap, a mirror) skip them, because every shadowed camera renders its own shadow maps. Set it to `On` to give a render-target camera shadows, or `Off` to turn them off for any camera.

### Shadow settings

`Lighting.Shadows` is a `ShadowSettings` struct. Change a copy and assign it back:

```csharp
var lighting = app.Resources.Get<Lighting>();
var shadows = lighting.Shadows;
shadows.Distance = 80f;        // meters from the camera
shadows.Cascades = 4;          // 4 cascades...
shadows.Resolution = 1024;     // ...of 1024 px each: the memory of one 2048 map
lighting.Shadows = shadows;
```

| Field | Default | What |
|---|---|---|
| `Enabled` | true | Master switch. |
| `Distance` | 40 | How far shadows reach, in meters. Shorter is sharper. They fade out over the last 10%. |
| `Resolution` | 2048 | Size of each directional cascade's map, 256..8192. |
| `Strength` | 1 | 0 is invisible, 1 removes all of the light. |
| `DepthBias`, `NormalBias` | 1, 1.5 | Offsets, in texels, against "shadow acne". Too high and shadows detach from their casters. |
| `Softness` | 1 | Filter radius: 0 hard, 1 a 3×3 kernel, 2 a 5×5 kernel. |
| `Cascades` | 1 | Directional cascades, 1..4. |
| `CascadeSplitLambda` | 0.75 | How the cascade splits are spread: 0 evenly, 1 logarithmically (more detail up close). |
| `CascadeBlend` | 0.1 | The fraction of each cascade that blends into the next, so the change in sharpness doesn't show as a line. |
| `DebugCascades` | false | Tints the cascades red, green, blue and yellow. |
| `LocalResolution` | 512 | Size of each spot-light map and each point-light cube face, 128..4096. |
| `LocalNear` | 0.1 | The near plane of spot and point shadow cameras, in meters. |

A scene's `SceneSettings` can override `Distance` and `Strength` while it's loaded.

### Cascades and the debug view

One map is the right choice at the default 40 m: every extra cascade draws the shadow casters again. Use 3 or 4 cascades when shadows must reach far (open landscapes, a high camera), and lower `Resolution` to keep the memory the same.

To see where the splits fall, set `DebugCascades`, or tick **Tint cascades** in **Window > Lighting**. Each cascade's area is tinted a different colour. If the nearest cascade (red) covers too little, lower `CascadeSplitLambda`; if close shadows are blurry, raise it.

### Contact shadows

Cascades are fitted to the whole view, so they can't resolve the small contacts close to the ground: a blade of grass meeting the soil, a character's boot, a stone half sunk into the terrain. Since M24, **contact shadows** fill them in on the native Vulkan backend: every lit pixel facing the sun marches a short ray towards the shadow-casting `DirectionalLight` through the camera's depth, and darkens where something stands in the way. The result is the darker of that and the cascaded (or ray-traced) shadow, for that one light; spot, point and other directional lights are unchanged.

They are off by default (`Lighting.ContactShadows` starts with `Enabled = false`): they cost every lit pixel some time, and they are the game's look to choose. `new ContactShadows()` turns them on with the defaults below; the struct is a plain value, so set it whole or with `with`:

```csharp
var lighting = app.Resources.Get<Lighting>();
lighting.ContactShadows = new ContactShadows();                                     // on, the defaults
lighting.ContactShadows = lighting.ContactShadows with { Length = 0.5f, Steps = 16 }; // taller occluders, smoother
```

| Field | Default | What |
|---|---|---|
| `Enabled` | true (`new()`); false on `Lighting` | Master switch. |
| `Length` | 0.3 | How far each ray reaches towards the sun, in meters, 0.01..2. Longer finds taller occluders but detaches from small ones. |
| `Thickness` | 0.15 | How thick an occluder in the depth buffer is assumed to be, in meters, 0.005..2. A ray further behind a surface than this passes behind it. Small for grass, larger for rocks. |
| `Steps` | 12 | Depth reads per ray, 1..32. |
| `Intensity` | 1 | 0 none, 1 removes all of the sun's light at a contact. |
| `Distance` | 40 | How far from the camera they reach, in meters; they fade out over the last 20%. |

The quality tier may turn them off (`RenderQuality.ContactShadows`, `QualityTier.ContactShadows`: off at Low, on from Medium up). For an A/B check, `YETI_CONTACT_SHADOWS=1` turns them on with the defaults where the game left them off, and `0` turns them off.

**How it works.** The rays read **last frame's** depth of the same camera, reprojected with last frame's view: after each 3D camera draws, one compute pass ("contact shadow depth") copies its depth as linear depth into a 32-bit float texture of the camera's size. Still and slowly moving surfaces line up exactly; a surface moving fast casts its contact shadow where it was a frame ago. Each pixel starts its ray at a jittered offset (interleaved gradient noise). With temporal anti-aliasing the offset changes every frame and the history averages it into a soft edge; without it the pattern stays still, so it doesn't crawl. Moving foliage needs no special care: the wind's displacement is in last frame's depth like everything else. A thin surface lit from behind (`Material.Translucency`) keeps its glow: only the light reflected off a lit side is shadowed, never the transmitted light.

**Where it runs.** Native Vulkan (renderer v2), on 3D cameras that draw into a sampled, single-sampled depth target: a camera with a `PostProcess` stack or a render target, not the multisampled window directly. The built-in lit and terrain shaders, GPU foliage and surface shaders that light through `yeti_lighting.glsl` (`yetiDirectionalShadow`) all get them. SDL3 and OpenGL draw without them. The first frame of a camera, and the frame after it changes size, has none.

**Cost** (Wildwood at noon, the hunter view, 1600×900, RTX 4060 Laptop, defaults; one `YETI_DEBUG_GPU_PASSES=300` reading each): the camera pass 5.7 ms off, 7.1 ms on (+1.4 ms; a screen full of sunlit ferns and grass, which the forward pass shades several times over), 6.7 ms with `Steps = 8` (+1.0 ms); the depth copy 0.04 ms. Pixels in full shadow, facing away from the sun or beyond `Distance` skip the rays. Memory: 4 bytes per pixel per camera (5.8 MB at 1600×900).

### Budgets and limits

Shadows cost GPU time and a few fixed resources. The numbers, so you can plan:

- **Depth passes.** Each cascade, each shadowed spot light and each point-light face is one pass over the casters it can see. A shadowed point light is six passes. `RenderStats.ShadowPasses` counts them, and the F1 overlay shows them as "shadow tiles".
- **Atlases.** The directional cascades share one atlas (texture unit 14). All spot and point shadows share a second atlas (unit 15) of `LocalResolution` tiles: `MaxShadowedSpotLights + 6 × MaxShadowedPointLights` of them. An atlas that would pass 8192 pixels a side shrinks its tiles, and the renderer clamps to what the GPU supports.
- **Uniform slots.** OpenGL 3.3 guarantees 256 `vec4` uniform slots per shader. The light arrays may take 160 (`Lighting.LightUniformBudget`): 2 per directional light, 3 per point, 5 per spot, 5 more per shadowed spot and 1 more per shadowed point light. The cascades take a fixed 25 on top. The defaults take 63. Raising a limit past the budget throws, so lower another one first.
- **Texture units.** OpenGL 3.3 guarantees 16, and they are the contract on every backend (see [the table below](#texture-units)): 0 is the material's texture, 1..4 the `MaterialUniforms` textures, **9..12** the M22 lighting inputs, **13** the GPU skinning bone texture, **14** the directional shadow atlas, **15** the spot/point shadow atlas. Units **5..8** are free for your own renderables.

## Instancing

When many `MeshRenderer`s share a mesh and an equal material, Yeti draws them with **one instanced draw call** per batch, in the lit pass and every shadow pass. You don't do anything to get it.

**What batches:** opaque renderers with the same mesh, shader, texture, emissive, unlit, shadow receiving and `MaterialUniforms`. Their `Albedo` may differ: it becomes a per-instance tint. Each renderer is still frustum culled on its own. **Transparent renderers are never batched**, because they must draw back to front.

The `Instancing` resource has the settings:

| Setting | Default | What |
|---|---|---|
| `Enabled` | true | Off draws every renderer with its own call. |
| `MinBatchSize` | 2 | The fewest renderers that make an instanced draw. |
| `MaxInstancesPerDraw` | 16,384 | Bigger batches are split. |

**Explicit instancing.** For thousands of things that don't need to be entities (grass, debris, rocks), keep them in a `MeshInstances` set. It's one renderable with one bounding sphere, drawn instanced in the lit and shadow passes:

```csharp
app.OnStartup(a =>
{
    var rocks = new MeshInstances(a.Resources.Get<Meshes>().Sphere(0.3f), new Material(new Color(120, 110, 100)), capacity: 2000);
    var random = new Random(42);
    for (var i = 0; i < 2000; i++)
    {
        var position = new Vector3(random.NextSingle() * 40 - 20, 0.1f, random.NextSingle() * 40 - 20);
        rocks.Add(Matrix4x4.CreateTranslation(position));
    }
    a.Resources.Get<RenderPipeline>().Add(rocks);
});
```

`Add`, `Set`, `RemoveAt` and `Clear` change the set; `Worlds` and `Tints` are spans you can write directly (call `MarkChanged()` after moving instances through `Worlds`). The whole set is culled as one sphere, so split a huge field into a few sets by area. From your own `Renderable3D`, `pass.MeshInstanced(mesh, material, worlds, tints)` does the same in one call.

**Measuring.** The `RenderStats` resource counts the last frame's work: `MeshDraws`, `InstancedDraws`, `Instances`, `ShadowPasses` and `DrawCalls`. The F1 stats overlay shows the same numbers. In Sandbox3D, the 5,000-block field takes 2.9 ms a frame with instancing and 33 ms without.

## Custom surface shaders

A **surface shader** replaces the lighting for one material (`Material.Shader`), one model (`ModelRenderer.Shader`), or everything (`Lighting.Shader`). Load it with `Shaders.LoadSurface`:

```csharp
var material = new Material(new Color(90, 170, 255));
material.Shader = a.Resources.Get<Shaders>().LoadSurface("wavy.frag");  // uses wavy.vert too, if it exists
material.Uniforms.Set("height", 0.2f);                                  // your own uniforms: up to 4
```

It's a GLSL fragment shader (shader interface v2, or the deprecated GLSL 330; see below), with an optional vertex shader of the same name ending in `.vert`. The engine fills in the camera, lights, shadows and fog. Rather than declaring all of those, **include the engine's helpers** right after the `#version` line:

- **`yeti_lighting.glsl`** (for the `.frag`) declares every light, shadow and fog uniform, and gives you `yetiLight(albedo, position, normal)` (ambient plus every light, with shadows), `yetiLightPbr(albedo, metallic, roughness, occlusion, position, normal)` (the same with PBR inputs; `yetiLight` is it for a dielectric of roughness 0.8), `yetiFog(color, position)` and `yetiFacingNormal(normal)`. Both lighting functions follow `Lighting.Model`, image-based lighting, the probes, the light clusters and the volumetric fog, so a surface shader written before M22 gets all of it.
- **`yeti_vertex.glsl`** (for the `.vert`) declares the matrices and the instancing attributes, and gives you `yetiDeform`, `yetiModelMatrix()`, `yetiNormalMatrix()`, `yetiInstanceColor()` and `yetiClipPosition(position, world)`.
- **`yeti_platform.glsl`** (any shader; `yeti_lighting.glsl` already includes it) holds the coordinate conventions of the GPU backend: `yetiFragCoord()` (the fragment's window position with the origin at the lower left, like GL's `gl_FragCoord`), `yetiFrontFacing()` (`gl_FrontFacing`, corrected for off-screen passes, where Y is flipped), `yetiNdcToUv(ndc)`, `yetiDepth(d)` (a value read from `shadowMap` or another depth texture as standard depth, near 0 and far 1; a perspective camera's far plane is at infinity on native Vulkan, see [Choosing a backend](backends.md#shaders-on-native-vulkan)) and the `flipFacing` uniform. Use the helpers rather than raw `gl_FragCoord`, `gl_FrontFacing` or depth values: the native Vulkan backend draws the window flipped, like an off-screen target, and stores depth reversed (reverse-Z), and the helpers hide both. On raylib and SDL3 they are exactly the raw values. SDL3 has a few rules of its own (each stage reads at most 4 KB of uniforms, sampler arrays take constant indices): see [Choosing a backend](backends.md#shaders-on-sdl3).

**GLSL 330 is deprecated since M23b** (removed no earlier than M24). Shaders written that way keep working on every
backend and log a warning once. New shaders should use **shader interface v2**: `#version 460`, parameters declared with
`YETI_UNIFORM(type, name)` and `YETI_TEXTURE(name)`, and an own vertex shader's clip position through
`yetiClip(...)` (or `yetiClipPosition`). The includes, the uniform names, the texture units below and the C# side stay
the same. [Migrating your shaders](shader-migration.md) shows the changes with before and after examples.

**On the native Vulkan backend** (M23; the default on Windows and Linux since M23b) every shader of yours gets a
native form when it loads and draws through the same bindless GLSL 460 interface as the engine's own shaders, with the
same pixels as before. That backend stores depth reversed and draws the window top row first, so `yetiDepth` and
`yetiFragCoord()` matter there: a shader that reads raw `gl_FragCoord` or raw depth values gets them flipped or
reversed on native Vulkan only ([Choosing a backend](backends.md#shaders-on-native-vulkan)).

### Texture units

A sampler reads the unit the engine binds for its name, the same on every backend, native Vulkan included (the engine sets each sampler's unit once, when the shader links):

| Unit | Sampler | What |
|---:|---|---|
| 0 | `texture0` | the material's texture (`Material.Texture`; white when none) |
| 1..4 | your own `sampler2D`s | `MaterialUniforms` textures, in the order your shader declares them. The built-in lit shader reads its PBR maps on 1..5 instead (1 metalness, 2 normal, 3 roughness, 4 occlusion, 5 emission) |
| 5..8 | | free for a custom program's own textures (the sky borrows 5..10 while it draws, before the scene; decals bind 0..2 for their own draws) |
| 9 | `yetiMotionData` | M22, SDL3: last frame's matrices for motion vectors, bound while a camera uses TAA or SSR (`yeti_vertex.glsl`) |
| 10 | `yetiPrevBones` | M22, SDL3: last frame's bones, for skinned motion vectors (`yeti_vertex.glsl`) |
| 11 | `yetiSsr` | M22, SDL3: last frame's screen-space reflections (the built-in `lit.frag`) |
| 12 | `yetiIbl` | M22: the image-based lighting atlas, the sky's and the probes' light (`yeti_lighting.glsl`) |
| 13 | `yetiBones` | the GPU skinning bone texture (`yeti_vertex.glsl`) |
| 14 | `shadowMap` | the directional shadow atlas (`yeti_lighting.glsl`) |
| 15 | `localShadowMap` | the spot and point shadow atlas (`yeti_lighting.glsl`) |

Units 9..12 were free before M22. A renderable or shader that used them should move its textures to 5..8; units 9..11 are only bound while a camera uses temporal anti-aliasing or reflections, but the lit shaders read them then.

**Storage slots (SDL3).** On the SDL3 backend `yeti_lighting.glsl` also reads storage buffers **12..15** (12 the volumetric fog's view header, 13..15 the light clusters) and storage texture **12** (the fog volume). The engine binds placeholders when the features are off, so those slots are always taken. Your GLSL 330 shaders can't declare storage buffers, so this only matters if an engine extension of yours adds some: keep them below 12.

Vertex inputs have fixed locations too: `vertexPosition` 0, `vertexTexCoord` 1, `vertexNormal` 2, `vertexColor` 3, `vertexTangent` 4, `vertexTexCoord2` 5, `vertexBoneIndices` 6, `vertexBoneWeights` 7, `instanceTransform` 10..13, `instanceColor` 14, `instanceBoneOffset` 15.

A complete pair, `wavy.frag` and `wavy.vert`, that ripples a surface and still gets the engine's lighting, shadows, fog, instancing and skinning:

```glsl
#version 330
// wavy.vert
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

uniform float time;
uniform float height;   // a material uniform

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    yetiDeform(position, normal);              // first, in object space: the skinning hook
    vec4 world = yetiModelMatrix() * vec4(position, 1.0);
    world.y += height * sin(time * 3.0 + world.x);
    fragPosition = world.xyz;
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor * yetiInstanceColor();
    fragNormal = normalize(yetiNormalMatrix() * normal);
    gl_Position = matProjection * (matView * world);
}
```

```glsl
#version 330
// wavy.frag
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

uniform sampler2D texture0;
uniform vec4 colDiffuse;

out vec4 finalColor;

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 color = yetiLight(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal));
    finalColor = vec4(yetiFog(color, fragPosition), albedo.a);
}
```

The rules that make a `.vert` work everywhere:

- **Shadows.** The engine compiles your `.vert` a second time with `#define SHADOW_PASS 1` and a depth-only fragment shader, so moving vertices cast matching shadows. Code that only makes sense for colour can go inside `#ifndef SHADOW_PASS`.
- **Instancing.** Take the model matrix from `yetiModelMatrix()` and the tint from `yetiInstanceColor()`, and build `gl_Position` from the world position (as above, or with `yetiClipPosition`). A `.vert` that does its own `mvp * position` still draws correctly, but one renderer at a time.
- **GPU skinning.** Call `yetiDeform(position, normal)` on the object-space position and normal, before the model matrix. Then animated models using your shader skin on the GPU. A `.vert` that doesn't call it makes them fall back to the CPU ([Animation](animation.md#gpu-and-cpu-skinning)).

The engine also compiles every surface shader with `#define YETI_SURFACE 1` and the light limits (`MAX_DIRECTIONAL`, `MAX_POINT`, `MAX_SPOT`, `MAX_SHADOW_SPOT`, `MAX_SHADOW_POINT`, `MAX_CASCADES`). The [Lighting](xref:Yeti.Graphics.Lighting) API page lists every uniform and attribute by name. The built-in `lit.frag`, `lit.vert` and the two includes, in `src/Yeti.Client/Graphics/Shaders`, are the reference to copy from. Sandbox3D's `toon.frag`, `grass.vert` and `bob.vert` are worked examples.

Shaders hot-reload: save the file while the game runs and it recompiles. A shader that fails to compile fails to load, and the GLSL error is in the log. Surfaces whose shader isn't loaded draw with the default one.

## 3D debug drawing and layers

The `Draw` resource has 3D debug commands: `Line3D`, `Box`, `BoxWire`, `Sphere`, `SphereWire`, `Grid` and `Ray`. Each takes an optional `layer` (0..31, default 0), tested against each camera's `Camera3D.LayerMask` like a renderable's `DrawOrder.Layer`. So a gizmo drawn on layer 5 shows in the main view and not in a minimap camera whose mask leaves out bit 5. A layer outside 0..31 throws. Renderables' layers also carry per-camera draw distances, `Camera3D.LayerCullDistances` ([World streaming and scale](world-streaming.md#distance-culling-per-layer)).

```csharp
draw.Line3D(Vector3.Zero, new Vector3(0, 5, 0), Color.Red, layer: 5);
```

## Render targets

A **render target** is an image a camera draws into instead of the window: a minimap, a mirror, a security monitor. Show it anywhere a texture goes: a `Sprite`, a `Material.Texture`, a `UiImage`, or `Draw.Texture`.

There are two ways to get one:

- **As an asset**, which scenes can save. A `.rendertarget.data.json` file holds the size and filter:

  ```json
  {
    "type": "yeti.render-target",
    "version": 1,
    "data": { "Width": 220, "Height": 220, "Filter": "Bilinear" }
  }
  ```

  In the editor, drop the file on a camera's `Target` field and on a screen's material texture, and save: both save as the file's path, and loading the scene creates the target. In code, `RenderTargets.Load("minimap.rendertarget.data.json")`. Editing the file hot-reloads the target at its new size. In the editor, **Create Data Asset...** makes one: pick `RenderTargetSettings` and name the file so it ends in `.rendertarget.data.json`.

- **In code**, with `RenderTargets.Create(width, height)`. These have no file, so they save as none.

```csharp
app.OnStartup(a =>
{
    var minimap = a.Resources.Get<RenderTargets>().Load("minimap.rendertarget.data.json");
    a.World.CreateEntity(
        new Transform3D(new Vector3(0, 40, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2)),
        new Camera3D { Target = minimap, Projection = ProjectionMode.Orthographic, OrthoSize = 30 });
});
```

Cameras with a target render before window cameras. Remember that they skip shadows unless `Camera3D.Shadows` is `On`. Render targets need the window, so load or create them in `app.OnStartup` or in a system, not while building the app.

## Post-processing

Add a `PostProcess` component to a camera entity (2D or 3D). The camera then renders into an HDR buffer, and these run as full-screen passes, roughly in this order:

| Part | Cameras | Backends | What |
|---|---|---|---|
| `TemporalAntiAliasing` | 3D | SDL3 | Anti-aliasing from jittered frames blended over time ([below](#temporal-anti-aliasing-and-screen-space-reflections)). |
| `ScreenSpaceReflections` | 3D, PBR | SDL3 | Mirror reflections traced through the depth buffer. |
| `AmbientOcclusion` | 3D | both | GTAO (the default) or SSAO: darkens creases and contact points ([Sky and atmosphere](sky-and-atmosphere.md#ambient-occlusion)). |
| `DepthOfField` | 3D | both | Bokeh blur away from a focus distance. |
| `Bloom` | any | both | Glow around bright pixels (`Threshold`, `Intensity`, `Radius`, `SoftKnee`; since M22 `EnergyConserving` and `LensDirt`). |
| `AutoExposure` | any | both | Eye adaptation towards middle grey. |
| `ToneMapping` | any | both | `None`, `Reinhard`, `Aces`, and since M22 `AcesFitted` and `AgX`, with an `Exposure`. |
| `ColorGrading` | any | both | Contrast, saturation, brightness, tint and vignette. |
| `Effects` | any | both | Your own screen shaders, in order, after the built-in ones. |

Each part has an `Enabled` flag (the tone mapper's is its `Mode`), and with nothing enabled it costs nothing. The M22 parts all start disabled, so an existing `PostProcess` runs the same effects as before. Everything, effects included, is saved in scenes and edited in the Inspector.

**Linear light.** For 3D cameras with PBR lighting, the post stack works on linear HDR light: the scene is decoded at the start and encoded for the display after the tone curve. Classic lighting and 2D cameras keep the pre-M22 path, the curve applied to display values.

A typical modern setup for an outdoor 3D camera:

```csharp
a.World.CreateEntity(new Transform3D(new Vector3(0, 3, 8)), new Camera3D(), new Sky(), new PostProcess
{
    AmbientOcclusion = new AmbientOcclusion { Enabled = true },                          // GTAO
    AutoExposure = new AutoExposure { Enabled = true, Metering = MeteringMode.CentreWeighted },
    Bloom = new Bloom { Enabled = true, EnergyConserving = true, Threshold = 0f, Intensity = 0.04f },
    ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },
    TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true },                  // SDL3
});
```

### Ambient occlusion

`AmbientOcclusion` is GTAO by default (ground-truth ambient occlusion: a few horizon searches around each pixel, steadier and more accurate than SSAO); `Method = AmbientOcclusionMethod.Ssao` gives the older hemisphere kernel. Both run at half resolution with a depth-aware blur by default. [Sky and atmosphere](sky-and-atmosphere.md#ambient-occlusion) has the settings. The older `PostProcess.Ssao` field is deprecated: it still works for existing scenes, but runs only while `AmbientOcclusion` is off; port it to `AmbientOcclusion` with `Method = AmbientOcclusionMethod.Ssao`.

### Auto-exposure

`AutoExposure` meters the scene's brightness each frame and moves the exposure towards one that brings it to middle grey, over time, like an eye. Readings are in EV100; the exposure is `0.18 / L × 2^Compensation`, and `ToneMapping.Exposure` still multiplies it as a manual trim.

| Field | Default | What |
|---|---|---|
| `Enabled` | false | |
| `MinEv`, `MaxEv` | -2, 6 | The readings the exposure follows: a night darker than `MinEv` stays dark. |
| `SpeedUp`, `SpeedDown` | 3, 1 | Adaptation rates per second, towards brighter and towards darker (eyes adapt to the dark slowly). |
| `Compensation` | 0 | EV added after metering: +1 doubles the exposure. |
| `Metering` | `Average` | Or `CentreWeighted`, so a bright sky at the top doesn't swing it. |
| `MeterMinEv`, `MeterMaxEv` | -10, 14 | The meter's range. |
| `LowPercent`, `HighPercent` | 0.4, 0.95 | The histogram meter leaves out the darkest 40 % and the brightest 5 % of pixels. |

On SDL3 from the High tier up (`QualityTier.ExposureHistogram`), a compute pass builds a 256-bin histogram and applies the percentages, so a lamp or a black corner doesn't move the exposure. On OpenGL and lower tiers, fragment passes average the log luminance of every pixel. The two agree on even scenes. The adapted value stays on the GPU, one per camera; the first metered frame snaps to the scene.

### Tone mapping and bloom

- **`ToneMapper.AgX`** rolls very bright, saturated light smoothly to white without hue shifts: the best match for HDR scenes with auto-exposure. **`AcesFitted`** is Stephen Hill's fit of the ACES reference transforms, with truer hues than the older one-curve `Aces`. The default stays `None`, and `Reinhard` and `Aces` are unchanged.
- **`Bloom.EnergyConserving`**: off (the default) adds the glow on top, scaled by `Intensity`, as before. On, the image blends towards its blurred copy by `Intensity` (a fraction, typically 0.02..0.1), so no light is created; pair it with `Threshold = 0` and auto-exposure.
- **`Bloom.LensDirt`** is an optional texture (smudges, black where clean) stretched over the viewport that lights up where the glow is bright, scaled by `LensDirtIntensity` (1).

### Depth of field

`DepthOfField` blurs what is away from the focus distance into round bokeh, gathered at half resolution. A thin lens of diameter `Aperture` (0.1 m; a real 50 mm f/2 lens is 0.025) focused at `FocusDistance` (10 m) blurs a point at distance z by `Aperture × |1/focus - 1/z|`; points within `FocusRange` (1 m) of the focus stay sharp, and the radius is capped at `MaxBlur` (0.012 of the viewport height; the cost grows with its square). `AutoFocus` focuses on whatever is at the centre of the view. It's an artistic choice, and only the Ultra quality tier allows it among the default tiers (`QualityTier.DepthOfField`).

### Temporal anti-aliasing and screen-space reflections

Both are **SDL3 only** and per camera. On OpenGL a camera that enables one logs one warning and keeps going without it.

**`TemporalAntiAliasing`** shifts the projection by a sub-pixel offset each frame (a Halton sequence) and blends the frame with the history of the frames before it, reprojected with the camera's motion and the motion vectors the surfaces write. Edges, thin grass and specular sparkle settle into a stable image, and a sharpening pass restores the detail the blend softens. It runs first in the post stack, in linear light. The camera's ambient occlusion darkens the frame as the resolve reads it, so the edges the occlusion draws are anti-aliased with the surfaces (auto-exposure meters the scene without it). The defaults are tuned (`JitterSamples` 8, `FeedbackMin`/`FeedbackMax` 0.82/0.95, `VarianceClip` 1, `MotionRejection` 16 px, `Sharpness` 0.75, `MipBias` -1); the quality tier allows it from Medium up.

**Keeping it crisp (M24).** Four things stop the blend of frames from softening the image:

- The history is read with a **Catmull-Rom** filter (five bilinear taps), not one bilinear tap, which would blur it a little more every frame the camera moves. The clipping removes its overshoot.
- **`MipBias`** (-1 level by default, 0 turns it off) makes textures sample finer mip levels while TAA runs; the jitter averages their extra detail instead of letting it shimmer. It applies to mipmapped, tiling textures (materials with mips, terrain layers, imported models: the samplers anisotropic filtering reaches), from the frame after TAA turns on until the frame after it turns off, and with several TAA cameras the most negative wins. A camera rendering below its output size (temporal upscaling) adds log2(render / output) to it. Textures without mips can't take it: load tiling photo textures with `TextureFilter.Trilinear` ([Textures](textures-and-import.md#anisotropic-filtering)).
- A **shorter history** (`FeedbackMax` 0.95) keeps detail under motion; the variance clipping keeps still grass as calm as before.
- **`Sharpness`** is AMD's contrast-adaptive sharpening on the 3x3 neighbourhood: strongest on low-contrast detail, none on edges at full contrast, so it adds no halos. 0 turns it off, 1 is the most.

Measured in the Showcase at dawn (1280x720, mean gradient magnitude of the frame, with the sample's lighter bloom): still 2.29 → 2.89, panning at 0.5 rad/s 2.28 → 3.15 (without TAA: 3.09), while the still-camera flicker (pixels in the lower half changing by more than 20 luma between frames) went from 0.097 % to 0.118 %. The TAA passes cost about 0.06 ms more (0.23 ms at 1600x900 on an RTX 4060 Laptop).

#### Temporal upscaling

**`TemporalAntiAliasing.RenderScale`** (M24, D-078) renders a TAA camera's 3D scene at a fraction of its output's width and height and lets the resolve rebuild the output from the jittered frames: Yeti's own temporal upscaler (TAAU; no FSR or DLSS). 1 is native; 0, the default, follows `RenderQuality.RenderScale`, which a quality tier (`QualityTier.RenderScale`) or the player (`GraphicsSettings.RenderScale`) sets and which is 1 unless someone picks another. The presets are `QualityScale` 0.77, `BalancedScale` 0.67 and `PerformanceScale` 0.5; the smallest is 0.25. Native Vulkan and SDL3 only: the GL backend has no TAA, so it renders at the output size (no plain bilinear upscale either).

```csharp
// The game's choice for one camera...
post.TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true, RenderScale = TemporalAntiAliasing.BalancedScale };
// ...or for every TAA camera that leaves it at 0: a tier's default, or the player's setting.
tiers.Tiers[0] = tiers.Tiers[0] with { RenderScale = TemporalAntiAliasing.PerformanceScale };
graphics.Value.RenderScale = 0.77f;   // Settings<GraphicsSettings>; then graphics.Save() (applied at the next frame)
```

Set the scale, don't animate it: every new size allocates the camera's buffers again and restarts its history, so it isn't meant for dynamic resolution that changes every frame.

How it rebuilds a pixel: the frame's colour at the output pixel's centre is a Catmull-Rom filter of the render pixels at its unjittered place (its overshoot clamped to the 3x3 render neighbourhood); its weight in the blend is the square of a Blackman-Harris-like confidence in how close the nearest render sample landed, so the frames whose samples fall on the pixel build its detail. The history is kept at the output size, read with Catmull-Rom and clipped to the min/max box of the render neighbourhood, widened with the ratio (a box as tight as plain TAA's would pull it back to a blur). The jitter sequence grows with the square of the ratio (`JitterSamples` 8 becomes 14 at 0.77, 18 at 0.67, 32 at 0.5), and the mip bias adds log2 of the scale (rounded to 1/8 level: -1.625 at 0.67), so textures sample the output size's mips. The sharpening then runs at the output size.

Which size each pass runs at:

| Render size (the scene and what reads it) | Output size (TAA's output and after) |
|---|---|
| The camera's scene, depth, motion vectors and surface G-buffer; decals; contact-shadow depth; the shading-rate image; Hi-Z and meshlet occlusion; foliage blade widening (render pixels); `BeforePostProcess` hooks; ambient occlusion (GTAO, SSAO, ray traced) and its history; reflections (SSR, ray traced). Volumetric fog and the light clusters are resolution-free. | TAA's history, resolve and sharpening; auto-exposure; depth of field; bloom; the composite (tone mapping); user effects; `AfterPostProcess` hooks; all 2D, text and UI. LOD selection keeps using the output's pixels. |

`YETI_DEBUG_RENDER_SCALE=0.67` sets the quality's scale for any game without changing it (cameras with their own `RenderScale` keep theirs), to measure.

Measured on an RTX 4060 Laptop (native Vulkan, 1600x900): sharpness is the frame's mean gradient magnitude (higher is crisper; panned at 0.5 rad/s with `--pan 0.5`), GPU time the frame's total over 200 frames (`YETI_DEBUG_GPU_PASSES`).

| Scale (render size) | Showcase dawn, still | panned | GPU ms still / panned | Wildwood hunter view | GPU ms | TAA pass |
|---|---|---|---|---|---|---|
| 1 (1600x900) | 3.81 | 4.58 | 10.68 / 9.89 | 8.31 | 11.33 | 0.25 ms |
| 0.77 (1232x693) | 3.35 (88 %) | 3.36 | 8.61 / 7.87 | 7.54 (91 %) | 9.85 | 0.35 ms |
| 0.67 (1072x603) | 3.13 (82 %) | 3.13 | 7.25 / 7.19 | 7.01 (84 %) | 9.15 | 0.35 ms |
| 0.5 (800x450) | 2.92 (77 %) | 2.78 | 6.07 / 5.84 | 6.36 (77 %) | 7.97 | 0.35 ms |

At 0.67 the frame costs a third less on the GPU (the camera pass 9.3 → 6.0 ms in the Showcase) and a still image keeps most of its detail: edges, the hunter's cloth and the textures read close to native side by side; fine, moving grass is softer. The upscaling resolve costs about 0.1 ms more than plain TAA. Limits: fine foliage close to a moving camera smears a little, because its thin blades uncover new background faster than the sparser samples refresh it.

**MSAA doesn't apply to post-processed cameras.** A camera with a `PostProcess` draws into a single-sampled HDR buffer, so the window's MSAA never reached it, before or after M22. With TAA on, the camera's anti-aliasing is TAA alone; without it, none.

**Motion and teleports.** The camera's motion comes from the depth buffer. Meshes, models and skinned models drawn one by one also write their own motion (last frame's transform and bones); instanced batches, GPU particles, decals, terrain and the sky move with the camera only, and GPU foliage adds last frame's wind. A jump isn't motion, so tell the `MotionVectors` resource about one, or the surface smears for a frame:

```csharp
var motion = a.Resources.Get<MotionVectors>();
player.Teleport(new Transform3D(spawnPoint));
motion.Teleported(player);          // its next frame draws without motion of its own
motion.ResetHistory(camera);        // a camera cut the camera's own motion doesn't show
```

Any move longer than `MotionVectors.TeleportDistance` (4 m) in one frame counts as a jump anyway, and a camera that moves further than `TemporalAntiAliasing.CutDistance` (10 m) or turns more than `CutAngle` (45°) in one frame starts its history again by itself. Transparent surfaces write no motion of their own, so some ghosting behind fast ones is accepted.

**`ScreenSpaceReflections`** traces each reflective pixel's mirror ray through a depth pyramid (Hi-Z) of the frame and takes the colour where it hits. Where the ray finds nothing on screen, leaves near an edge, or the surface is rough, the reflection fades to the reflection probes and the sky's light. The reflections reach the lit shader one frame late (so they follow motion and reflect each other over frames), and with TAA on they smooth into a glossy blur on rougher surfaces. Only the built-in lit shader writes the surface data it needs (meshes, models, GPU foliage); terrain, custom surface shaders, particles and the sky get none. Settings: `Resolution` (`Auto`: half, full on Ultra), `MaxDistance` 60 m, `MaxSteps` 64, `Thickness` 0.5 m, `MaxRoughness` 0.6, `EdgeFade` 0.1, `Intensity` 1, `Scatter` 0.35, `MaxBrightness` 4. The tier allows it from High up.

While a camera uses TAA or SSR, it renders two extra small targets (motion, and normal plus roughness). Cameras without them pay nothing.

A **screen shader** is a GLSL fragment shader that reads the image so far (`texture0`) and writes `finalColor` ([shader interface v2](shader-migration.md#a-screen-shader), or the deprecated GLSL 330). It may declare `resolution` (a `vec2`) and `time` (a `float`), and `#include "yeti_platform.glsl"` for `yetiFragCoord()` (the pixel position, lower-left origin on the window, on every backend; raw `gl_FragCoord` counts from the top there on the native Vulkan backend). Load it with `Shaders.Load` (not `LoadSurface`), wrap it in a `PostEffect` and give it up to 4 uniforms:

```csharp
app.OnStartup(a =>
{
    var shaders = a.Resources.Get<Shaders>();
    var scanlines = new PostEffect(shaders.Load("scanlines.frag"));   // the constructor enables it
    scanlines.Set("strength", 0.35f);

    a.World.CreateEntity(new Transform3D(new Vector3(0, 3, 8)), new Camera3D(), new PostProcess
    {
        Bloom = new Bloom { Enabled = true },
        ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },   // ToneMapper.Aces still works
        Effects = [scanlines],
    });
});
```

### `PostEffect` is a struct: mind the copies

`PostEffect` is plain data, which is what lets scenes save it. But it means copies are separate values, while the `Effects` *array* is shared:

```csharp
ref var post = ref camera.Get<PostProcess>();

post.Effects![0].Set("strength", 0.5f);   // right: changes the element in the array
ref var effect = ref post.Effects[0];     // right: a reference to the element
effect.Enabled = false;

var copy = post.Effects[0];               // a copy: changing it changes nothing on screen
foreach (var e in post.Effects) { }       // each e is a copy too

var snapshot = camera.Get<PostProcess>(); // a copy of the component, but its Effects is the SAME array:
snapshot.Effects = (PostEffect[])snapshot.Effects!.Clone();  // clone it before changing the copy
```

`default(PostEffect)`, and the elements of a new array, are **disabled**. The constructor enables the effect, and so does the editor when you add one in the Inspector.

## Lit and fogged particles

3D particles are unlit by default: fire, sparks and magic keep their own colours. Smoke, dust and snow look better lit. Set `ParticleEmitter.Lighting`:

```csharp
new ParticleEmitter
{
    Tint = new Color(150, 120, 90),
    Lighting = ParticleLighting.Lit | ParticleLighting.Fog,
}
```

- `Lit`: each particle is lit once at its centre by the ambient light, the directional lights and the strongest point and spot lights reaching the emitter (`Particles.MaxLightsPerEmitter`, 4 by default).
- `Fog`: particles fade into the fog with distance, like surfaces.

The lighting is computed on the CPU and baked into the particle colour. So lit particles have no shadows, are clamped to full brightness, and don't trigger bloom. 2D particles ignore the setting.

On the SDL3 backend an emitter can also be **simulated on the GPU** (`ParticleEmitter.Simulation`), for hundreds of thousands of particles with turbulence and depth-buffer collisions; lit GPU particles take the lights of their light cluster. See [GPU particles and foliage](gpu-effects.md#gpu-particles).

## Mesh particles

Set `ParticleEmitter.Mesh` and each particle becomes a copy of that mesh: rock debris, leaves, shell casings.

```csharp
var debris = new ParticleEmitter
{
    Rate = 0,
    Loop = false,
    Bursts = ParticleBursts.One(new ParticleBurst(0f, 24)),
    Shape = ParticleShape.Sphere,
    Radius = 0.3f,
    Speed = new ParticleRange(3f, 7f),
    Gravity = new Vector3(0, -9.8f, 0),
    Size = new ParticleRange(0.08f, 0.2f),
    AngularVelocity = new ParticleRange(-360f, 360f),
    Mesh = rock,
    MeshMaterial = stone,
    MeshCastShadows = true,
};
```

- **Scale and spin.** Each particle is the mesh scaled by its size and spun by `Rotation` and `AngularVelocity` around its own random axis.
- **Colour.** It's tinted by `MeshMaterial.Albedo` × `Tint` × `ColorOverLifetime`.
- **Lighting.** It's lit by the lit shader like any surface, and receives shadows. It casts them if you set `MeshCastShadows` (off by default, because many small casters cost shadow-map time).
- **Drawing.** Each emitter is one instanced draw call ([Instancing](#instancing)). An opaque material draws in the opaque pass; an albedo alpha below 255 puts the particles in the transparent pass, faded by `AlphaOverLifetime`.
- **Ignored settings.** The billboard settings (`Texture`, `Look`, `Blend`, `Lighting`, sprite sheets) don't apply.

## Trails

A `Trail` draws a ribbon behind a moving point: a sword swing, a projectile streak, a magic wisp. It samples the point as it moves, keeps each sample for `Lifetime` seconds (0.4 by default), and adds a new one once the point has moved `MinVertexDistance` (0.05 m). The newest end is always drawn at the current position, so the ribbon never lags behind.

```csharp
world.CreateEntity(new Transform3D(), new Trail
{
    Width = 0.15f,
    Lifetime = 0.3f,
    WidthOverLength = ParticleCurve.Linear(1f, 0f),
    Texture = default,
    TextureMode = TrailTextureMode.Tile,
    TileLength = 0.5f,
});
```

- **What it follows.** By default, its own entity. Set `Source` to follow another entity, and `Bone` to follow a bone of that entity's `Animator`. Bones are sampled after animation and IK, where they're drawn. `Offset` is the point in that space.
- **Sword trails.** `Alignment = TrailAlignment.Local` spans the ribbon from the point to `Offset + Edge`, so it sweeps a blade's surface. `Trail.Blade` sets that up:

```csharp
world.CreateEntity(Trail.Blade(hero, "Hand.R", hilt: new Vector3(0, 0.1f, 0), blade: new Vector3(0, 0.9f, 0)) with
{
    ColorOverLength = ColorGradient.Linear(new Color(200, 230, 255, 220), new Color(80, 140, 255, 0)),
});
```

  The offsets are in the bone's own space, which carries the model's import scale.
- **Looks.** `Width` × `WidthOverLength` and `Tint` × `ColorOverLength` run from the head (0) to the tail (1), by each point's age, so the tail thins and fades as it dies. The texture's u runs along the trail (`Stretch` once, or `Tile` every `TileLength` meters) and v across it.
- **Blending and lighting.** `Blend` is `Additive` by default (glows; on a bright background prefer `Alpha`). `Lighting` takes the particles' `Lit` and `Fog` flags, with the same CPU shading and no shadows.
- **Control.** `Emitting = false` lets the trail die out (a sword between swings). `Trails.Clear(entity)` empties it at once (a teleport).
- **Memory.** Point buffers are pooled per entity and reused when a trail goes away. Sampling and drawing allocate nothing once a buffer has reached `MaxPoints` (64).

## Camera occluder fade

Objects with a `CameraOccluder` dither out when they come between a camera rig and its target, or are cut away while the target is inside an `OccluderVolume`. [Cameras](cameras.md#occluders-fade-and-cutaway) covers the setup. The renderer side:

- The built-in lit shader has a `uniform float occluderFade` (the fraction of pixels dropped, 0 for none) and discards with a dither (interleaved gradient noise, sampled apart from the LOD crossfade's so the two don't line up). There's no transparency pass and no sorting, and depth stays correct.
- Instanced mesh renderers: a faded renderer carries its fade in its batch key, so it draws in its own batch with the uniform set. The others keep batching.
- LOD renderers: the fade folds into the per-instance crossfade code, so they keep their single instanced draw.
- Model renderers (not skinned) set the uniform per mesh. Fades show only in the cameras whose focus caused them (see [Cameras](cameras.md#occluders-fade-and-cutaway)). Scatter instances fade with `ScatterPrototype.FadeAsOccluder`, through the crossfade code. Skinned models, terrains and custom surface shaders that don't declare `occluderFade` draw unfaded.
- Shadow passes ignore the fade (unless `CastShadowsWhenHidden` is off and the object is fully hidden).

## Variable-rate shading

On the native Vulkan backend, with a GPU that has `VK_KHR_fragment_shading_rate` (NVIDIA RTX 20 and later, AMD RX 6000
and later, Intel Arc), Yeti can shade parts of each 3D camera's picture at a coarser rate: one fragment shader call per
2×2 (or 4×4) pixels where the detail wouldn't show. Depth, edges of triangles and everything after the scene (the post
stack, 2D, text and UI) stay per pixel. It is **off by default**: it trades detail for time, which is the game's call.

```csharp
// Shade coarsely where the picture is flat, moving fast or deep in fog, at every quality tier.
app.Resources.Insert(new VariableRateShading
{
    Mode = VariableRateShadingMode.On, // Auto: only at the Low and Medium tiers
    Aggressiveness = 0.5f,             // 0..1: how readily tiles go coarse
    MaxRate = ShadingRateLevel.Rate2x2, // 4×4 shows blocks on edges
    ScreenEdges = true,                 // a vignette from EdgeStart outwards (off by default)
});

// Later: whether this machine can, and what ran.
var vrs = app.Resources.Get<VariableRateShading>();
Console.WriteLine(vrs.Supported ? $"VRS with {vrs.TileSize}-pixel tiles" : "every pixel shaded");
```

Before each camera's scene pass a compute pass builds a **rate image**, one texel per tile (16×16 pixels on an
RTX 4060; the GPU decides), from what the camera's targets hold of the last frame. Each source has a switch:

| Setting | Default | What goes coarse |
|---|---|---|
| `Contrast` | on | Tiles whose brightness barely changes from pixel to pixel along an axis (sky, smooth walls, soft distance), measured against the tile's brightness. A tile with one sharp edge stays at full rate. Each axis on its own, so stripes can go 2×1. |
| `Motion` | on | Tiles moving fast on screen (from the motion vectors, on cameras with TAA or SSR). Motion also relaxes the contrast test. |
| `Fog` | on | Tiles behind thick volumetric fog (on cameras with it), unless they have a sharp edge. |
| `ScreenEdges`, `EdgeStart` | off, 0.7 | The screen's edges, from 70 % of the way to the corners. |
| `Source` | none | Your own bias per tile (below). |
| `SkyRate`, `ParticleRate` | 2×2 | The sky and particles shade at most this finely, whatever the image says. |

The coarsest source wins, per axis, up to `MaxRate`. Debug shapes, billboards and text drawn through `Draw` in 3D always
shade every pixel. `Aggressiveness` scales the contrast threshold (0.2 % to 2 % of a tile's brightness), the motion that
counts as fast (24 down to 6 pixels a frame) and the fog threshold (15 % to 45 % transmittance).

**Your own rates.** A `ShadingRateSource` gets each camera's tiles every frame, before the image is built, and can push
any of them coarser or finer (a step is 1×1 → 2×2 → 4×4):

```csharp
sealed class ScopeVignette : ShadingRateSource
{
    public bool Aiming;

    public override void Write(ShadingRateTiles tiles)
    {
        if (!Aiming) return;
        tiles.Fill(1); // everything outside the scope one step coarser...
        var r = tiles.ViewportHeight / 3;
        tiles.SetPixels(tiles.ViewportX + tiles.ViewportWidth / 2 - r, tiles.ViewportY + tiles.ViewportHeight / 2 - r, 2 * r, 2 * r, -2); // ...the scope at full rate
    }
}

vrs.Source = new ScopeVignette();
```

**Depth, TAA, SSR and occlusion.** Only the fragment shader runs coarse: depth is tested and written per pixel, so
GTAO, SSAO, the fog, SSR's depth tests and TAA's rejection see full-rate depth. Motion vectors and the reflections' surface
are fragment outputs and repeat over a coarse fragment; the tiles that go coarse are the flat, fast or fogged ones, where
that doesn't show, and TAA smooths the rest.

**Costs** (RTX 4060 Laptop, the Showcase at dawn in the mist, 1600×900, GPU pass times): the rate image costs 0.09 ms;
the scene pass drops 12.18 → 11.46 ms (−0.73 ms), the GPU total 13.36 → 12.72 ms and the frame 13.63 → 13.15 ms. Panning
(`--pan 0.5`): scene pass 8.78 → 8.51 ms, GPU total 9.94 → 9.76 ms. The gain grows with what the fragment shaders cost
and how much of the picture is flat or fogged; on a cheap scene the rate image can cost more than it saves.

**Seeing it.** `YETI_DEBUG_VRS_VIEW=1` tints each tile of each camera by its rate: clear 1×1, blue 2×1 or 1×2, green
2×2, yellow 4×2 or 2×4, red 4×4. `YETI_DEBUG_VRS=1` (or `0`) turns it on (or off) at startup, for A/B measurements of a
game that leaves it alone. Wildwood has `--vrs on`, a panel switch and `--measure vrs`.

**Limits.** Native Vulkan only; SDL3, raylib and GPUs without the extension shade every pixel (with one log line when
it was asked for). Only 3D cameras drawn off-screen (with a `PostProcess` or a render target) get a rate image; a camera
drawn straight on the window shades every pixel. The first frame after a camera starts or resizes
has no history, so only the screen edges and your source apply. Alpha-tested surfaces cut out per coarse fragment, so
grass edges in a 2×2 tile are 2×2 (the contrast test keeps most grass at full rate). On NVIDIA's 560 drivers a rate image
works only on passes with a depth attachment, which every camera pass has.

## Measuring what a feature costs

On OpenGL and on the native Vulkan backend the profiler times the shadow, scene and post-processing passes on the GPU (`GPU.Shadows`, `GPU.Scene`, `GPU.PostProcess`). The native backend also times every pass of its render graph: set `YETI_DEBUG_FRAME_GRAPH=N` to log frame N's passes with their GPU times and their sum. Each timed pass takes two timestamps, and `WindowConfig.GpuTimestampsPerFrame` (default 512) caps a frame's; past it, later passes go untimed and the log says so once ([Choosing a backend](backends.md#settings)).

To read those pass times in a game (a debug panel, a profiler overlay), add `GpuPassTimingsPlugin` after `ClientPlugin`. Its `GpuPassTimings` resource keeps the last 31 completed frames (`WindowFrames`) and answers by pass name. A name ending in `*` matches every pass starting with the text before it, and passes that run more than once in a frame (one per camera) are summed:

```csharp
app.AddPlugin(new GpuPassTimingsPlugin());   // after ClientPlugin

var timings = app.Resources.Get<GpuPassTimings>();
if (timings.Supported)                                    // the native full tier
{
    var fog = timings.Median(["fog *"]);                  // rolling median, ms; NaN when the passes didn't run
    var frame = timings.FrameMilliseconds;                // every timed pass: the "GPU frame"
}
```

The engine's pass names: `camera` (a camera's scene pass: the lit draws, grass, the particles' draw), `shadow atlas`, `light clusters`, `fog inject`/`fog scatter`/`fog integrate`, `ambient occlusion` (with `ambient occlusion blur` and `ambient occlusion history`), `ssr hi-z N`, `ssr trace`, `temporal anti-aliasing`, `bloom`, `depth of field`, `exposure histogram`/`exposure adapt`, `post composite`, `post effect`, `particles ...`, `foliage ...`, `meshlet ...`, `ray tracing: ...` and `variable rate shading: rate image`. `YETI_DEBUG_GPU_PASSES=N` logs every name a scene uses with its median over N frames. A cost that sits inside another pass (ray-traced shadows and GI's lookups inside `camera`, say) can't be timed by name; measure it with the probe below.

SDL's GPU API has **no timestamp queries**, so on SDL3 the profiler shows "GPU n/a", a pass can't be timed by itself, and `GpuPassTimings.Supported` is false. What you can measure there is the whole frame: `FrameTimeProbe` switches one feature off and on over alternating windows of frames and reports the median difference, the **frame time delta**. It's the feature's cost to the frame, CPU and GPU together, not a GPU time, and it works on every backend.

**GPU-time mode** (native Vulkan's full tier): give the probe the passes the feature owns (`Passes`), and `FrameTimeProbes` sums their GPU time in each completed frame instead of reading the frame clock. The result is labelled **"GPU time"** (`Result.Mode` is `FrameTimeProbeMode.GpuTime`) and is free of the CPU's noise and of every other pass. For a feature that replaces a fallback, name the fallback's passes too, so the result is the feature's cost against it; for one whose cost sits inside the camera pass, name `camera`. Without pass timings the same probe quietly measures the frame time delta, and `FrameTimeProbeSettings.PreferGpuTime = false` asks for that everywhere.

```csharp
app.AddPlugin(new FrameTimeProbePlugin());   // after ClientPlugin: it steps the probe each frame

// Later, with the camera held still (from a debug key, say):
var probe = new FrameTimeProbe("ssr",
    isOn: () => camera.Get<PostProcess>().ScreenSpaceReflections.Enabled,
    setOn: on => camera.Get<PostProcess>().ScreenSpaceReflections.Enabled = on)
{
    Passes = ["ssr *"],   // its graph passes: GPU time where they're timed
};
app.Resources.Get<FrameTimeProbes>().Start(probe);

// When probe.Stage is FrameTimeProbeStage.Done:
// probe.Result → "ssr: GPU time +0.12 ms (+/-0.00; on 0.12 ms, off 0.00 ms; 6 pairs x 60 frames)" (native Vulkan)
//             or "ssr: frame time delta +0.84 ms (+/-0.05; on 6.10 ms, off 5.26 ms; 6 pairs x 60 frames)" (SDL3)
```

A run settles for 120 frames with the feature unchanged, then measures 6 pairs of 60-frame windows (off then on, then on then off, so a slow drift cancels out), dropping 8 frames after each switch. `FrameTimeProbeSettings` changes those numbers. While it runs, `FrameTimeProbes` turns v-sync and the frame cap off and restores them afterwards (`DisableVSync`), and at the end, or on `Cancel()`, the feature goes back to how it was. `Result.SpreadMilliseconds` says how far one pair typically strays: a delta smaller than about twice the spread is noise. The probe reads no clock itself (the plugin passes it `Time.RealDelta`, or in GPU-time mode the pass times `GpuPassTimings` recorded), so it also runs in tests with made-up times. In GPU-time mode it steps once per completed frame; the frames dropped after each switch also cover the frames still in flight.

The Wildwood sample's developer panel (F1) shows each feature's GPU time beside its switch (both numbers where a feature replaces a fallback) and the GPU frame at the top, from `GpuPassTimings`. Its Measure row runs the probe, and `--measure <feature>` logs one result and exits. Pass times follow the GPU's clocks: with v-sync on, a laptop GPU with headroom may clock down and every pass reads slower than in a probe run, which turns v-sync off.

## What's not there yet

- No lightmaps or global illumination: indirect light comes from the sky, reflection probes and the ambient. Probes are baked on demand, not updated live.
- Occlusion culling only for GPU foliage (Hi-Z, [GPU particles and foliage](gpu-effects.md#gpu-foliage)); everything else uses frustum culling and per-layer draw distances ([World streaming and scale](world-streaming.md#distance-culling-per-layer)).
- Terrains have their own level of detail ([Terrain](terrain.md)). Mesh LOD, impostors, alpha cutout and scatter sets are in [Large scenes](large-scenes.md).
- No shader graph: surface shaders are GLSL.
- Only one directional light casts shadows. Shadows are filtered with PCF; there are no contact or soft area shadows.
- CPU billboard particles and trails don't cast or receive shadows, and lit ones can't bloom. Mesh particles are lit and can cast shadows.
- Clustered lighting, TAA, SSR, volumetric fog, GPU particles and GPU foliage need the SDL3 or native Vulkan backend; on raylib (OpenGL 3.3) they keep the older behaviour. There is no reactive mask for TAA, so fast transparent effects can ghost a little.
- Ray-traced shadows, ambient occlusion and reflections are opt-in, on the native Vulkan backend only ([Ray tracing](ray-tracing.md)). Ray-traced global illumination is opt-in too; variable-rate shading is opt-in on native Vulkan ([Variable-rate shading](#variable-rate-shading)). No Direct3D backend. See [Choosing a backend](backends.md#the-native-vulkan-backend).

## See also

- [Your first 3D scene](first-3d-scene.md), [Animation](animation.md) and [Cameras](cameras.md).
- [Sky and atmosphere](sky-and-atmosphere.md): the sky that lights PBR surfaces, ambient occlusion and volumetric fog.
- [GPU particles and foliage](gpu-effects.md): the compute-driven effects and the table of what runs on which backend.
- [Settings and rebinding](settings-and-rebinding.md#quality-tiers): the quality tiers that cap these features.
- [Extending Yeti](extending-yeti.md#custom-rendering): your own renderables and render passes.
- API: [Lighting](xref:Yeti.Graphics.Lighting), [Material](xref:Yeti.Graphics.Material), [ImageBasedLighting](xref:Yeti.Graphics.ImageBasedLighting), [ReflectionProbe](xref:Yeti.Graphics.ReflectionProbe), [ReflectionProbes](xref:Yeti.Graphics.ReflectionProbes), [ClusteredLighting](xref:Yeti.Graphics.ClusteredLighting), [ShadowSettings](xref:Yeti.Graphics.ShadowSettings), [Instancing](xref:Yeti.Graphics.Instancing), [MeshInstances](xref:Yeti.Graphics.MeshInstances), [RenderStats](xref:Yeti.Graphics.RenderStats), [Shaders](xref:Yeti.Graphics.Shaders), [RenderTargets](xref:Yeti.Graphics.RenderTargets), [PostProcess](xref:Yeti.Graphics.PostProcess), [AmbientOcclusion](xref:Yeti.Graphics.AmbientOcclusion), [AutoExposure](xref:Yeti.Graphics.AutoExposure), [DepthOfField](xref:Yeti.Graphics.DepthOfField), [TemporalAntiAliasing](xref:Yeti.Graphics.TemporalAntiAliasing), [ScreenSpaceReflections](xref:Yeti.Graphics.ScreenSpaceReflections), [MotionVectors](xref:Yeti.Graphics.MotionVectors), [FrameTimeProbe](xref:Yeti.Graphics.FrameTimeProbe), [PostEffect](xref:Yeti.Graphics.PostEffect).
