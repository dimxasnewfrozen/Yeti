# Rendering and shadows

This guide covers Yeti's 3D renderer: lights, physically based materials, light from the sky, reflection probes, shadows, instancing and render targets. [Your first 3D scene](first-3d-scene.md) is the gentler introduction; read it first if you haven't.

The rest of the renderer has pages of its own:

| Page | What |
|---|---|
| [Post-processing](post-processing.md) | Anti-aliasing and upscaling, reflections, ambient occlusion, exposure, tone mapping, bloom, depth of field, screen shaders |
| [Foliage and wind](foliage-and-wind.md) | Translucent leaves, smooth cut-out edges, wind for trees and plants |
| [Particles and trails](particles-and-trails.md) | Lit, fogged and mesh particles, trails |
| [Custom shaders](custom-shaders.md) | Surface shaders, the engine's includes, texture units |
| [Measuring rendering cost](rendering-performance.md) | GPU pass times, the A/B probe, variable-rate shading |
| [Ray tracing](ray-tracing.md) | Ray-traced shadows, occlusion, reflections and global light |

Everything here lives in `Yeti.Client`, so the code goes in your **client** project (a server never draws). The components still go in scene files: a server skips the ones it doesn't know.

**Backends.** Native Vulkan (the default on Windows and Linux) runs everything in these guides, SDL3 most of it, and raylib (OpenGL 3.3) the basics. A feature a backend can't run falls back to a simpler version. [What runs where](gpu-effects.md#what-runs-where) has the full table.

**Samples.** Sandbox3D's README lists keys for the basics: F3 a field of 5,000 instanced blocks, F4 instancing on and off, F7 shadows, F10 cascade tints. Wildwood shows most of the rest in a forest, each with a switch in its developer panel (F1).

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

With **clustered lighting** (below; native Vulkan and SDL3), the point and spot limits no longer apply: every surface takes the lights of its own part of the view, up to about a thousand in the scene.

## A scene's look

The settings above belong to the whole app. A level can carry its own: open **Window > Lighting** in the editor, click **Create Scene Look**, and set what this level needs. What you don't set keeps the engine's or your game's value, which the panel shows greyed out. The look is saved with the scene, applied when the scene becomes active, and taken back when it unloads.

It is three components on one entity:

| Component | Holds |
|---|---|
| `SceneSettings` (Core) | Ambient light, distance fog, how far and how dark the sun's shadows are, plus gravity, clear colour and the default camera |
| `SceneLook` (client) | Ground ambient, lighting model, light from the sky, the rest of the shadow settings, contact shadows, volumetric fog, cut-out anti-aliasing, wind, ray tracing and variable-rate shading |
| `PostProcess` (client) | [Post-processing](post-processing.md) for every camera that has none of its own |

A headless server reads `SceneSettings` and skips the other two.

### Which setting wins

From weakest to strongest:

1. **The engine's defaults,** and what your game sets on the resources (`Lighting`, `Wind`, `RayTracing`...).
2. **The active scene.** Each value is written to the resource when the scene becomes active, and again only when that value changes. Fields that aren't set are never touched.
3. **Your code, afterwards.** Set the resource while the scene runs and your value stays, until the scene's own value changes or the scene unloads. Unloading gives back what was there before the scene, so set it again for the next level if you still want it.
4. **`TimeOfDay` and a `Sky` with `AmbientFromSky`,** for the ambient light: they write it every frame.
5. **The quality tier and the player's settings.** They are limits, applied while drawing. A scene can ask for ray tracing, volumetric fog or variable-rate shading, and the tier, the GPU and the player decide whether it runs. That's why these are plain on and off switches in a scene: on means `Auto`.

A camera's own `PostProcess` always wins over the scene's, also when its `Enabled` is off.

```csharp
// The same look from code: an entity in the level.
app.World.CreateEntity(new Name("Look"),
    new SceneSettings { ShadowDistance = 90 },
    new SceneLook { ShadowCascades = 4, ContactShadows = new ContactShadows(), WindStrength = 1.5f },
    new PostProcess { ToneMapping = new ToneMapping { Mode = ToneMapper.AgX } });

// A storm rolls in: change the resource, and the scene's own value waits.
app.Resources.Get<Wind>().Strength = 3f;
```

## Materials and the lighting model

The built-in 3D shaders are **physically based** (PBR): metallic-roughness materials, GGX specular and an energy-conserving diffuse, lit in linear light. That is `Lighting.Model = LightingModel.Pbr`, the default. `LightingModel.Classic` is a simpler look (Lambert plus a little Blinn-Phong, in display values) that ignores the PBR inputs. You can switch at any time:

```csharp
app.Resources.Get<Lighting>().Model = LightingModel.Classic;
```

A surface facing a light is as bright under either model. `Material` has these PBR inputs:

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

### Material files

Save a material as a file and any number of objects can share it. Change the file, and all of them change at once: in the editor, and in a running game with hot reload.

**In the editor:**

1. On an object that looks right, press **Save as File...** under **Material** in the Inspector. Or right-click in Assets and choose **Create Material**.
2. Drag the `.material.json` from Assets onto objects in the view, or onto a **Material file** field. On a model, the part you drop it on gets it.
3. Click the file in Assets to edit it. The Inspector shows it on a ball, a box or a sheet, and the scene follows as you change values. **Save** writes the file.

Under a material file, each value has a checkbox. Tick one to give this object its own value; the rest still follows the file. **Make Unique** copies all of them into the object. **Find Uses**, on the file, lists what uses it. **Duplicate**, in the file's right-click menu, starts a variation.

**In code:**

```csharp
var materials = app.Resources.Get<Materials>();
var bark = materials.Load("materials/bark.material.json");
trunk.Add(new MeshRenderer(mesh, new Material(bark)));
stump.Add(new MeshRenderer(mesh, new Material(bark) { Albedo = Color.Gray, Overrides = MaterialFields.Albedo })); // its own colour
```

`Materials.Set` changes a loaded material for everything that uses it, `Save` writes it, `Create` makes a new file, and `Resolve` tells what an object draws with. Objects that share a material draw together ([instancing](#instancing)) like those with equal materials of their own.

| Where | How |
|---|---|
| `MeshRenderer`, scatter and foliage prototypes, mesh particles, `MeshInstances` | `Material.Shared` |
| `ModelRenderer` | `Materials`: a `MaterialSlot` for each of the file's materials to replace, by index. `Tint` still multiplies them. |
| Terrain layers | `TerrainLayer.Material`, a path: its texture, normal map and colour |

A material file is a [data asset](scripts-and-data-assets.md#data-assets) with every field of `Material`, including the surface shader and its uniforms, translucency and wind. Files don't build on each other: a material file can't name another as its base.

### Materials of models

glTF materials bring all of it: the metallic and roughness factors, the normal, occlusion and emissive maps (with `KHR_materials_emissive_strength`), on every backend.

- **glTF colours are linear.** glTF stores `baseColorFactor` and vertex colours as linear light, and Yeti converts them to display colours once, when the model loads. They then match other tools under both PBR and `Classic`.
- **A glTF material without `pbrMetallicRoughness`** gets glTF's own defaults, metallic 1 and roughness 1: a rough metal, as the specification says (and, as raylib does, its texture maps aren't read). If a model comes out dark and metallic, its exporter left the block out; fix the file or override the material.
- OBJ and the other formats carry no PBR data, so their materials are matte dielectrics (metallic 0, roughness 0.8).
- **Tangents** are read from the file when it has them. A mesh with a normal map and no tangents gets them generated at import (UV-derived, weighted as MikkTSpace does). A mesh without tangents drawn with a normal map you set yourself gets a per-pixel tangent frame from the UV derivatives.
- **Two-channel normal maps work**: the lit, terrain and decal shaders rebuild Z from X and Y, so BC5 normal maps (as [the import pipeline](textures-and-import.md) writes them) look right.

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

The bake runs on the GPU in two small fragment passes spread over two frames, on every backend, and never waits for the GPU, so a running time of day is cheap.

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

The uniform light arrays above hold a few lights per camera. A night scene with lanterns, embers and fireflies needs hundreds. **Clustered lighting** (native Vulkan and SDL3) cuts each camera's view into a grid of clusters (16 × 9 screen tiles × 24 logarithmic depth slices), a compute pass lists the point and spot lights that reach each cluster, and every lit surface loops over its own cluster's list. A scene can then have about a thousand small lights at once.

It's **on by default where it can run**: `Lighting.Clustered.Mode` is `Auto`, which uses clusters on native Vulkan and SDL3 from the High quality tier up and quietly keeps the uniform path elsewhere. `On` uses them whatever the tier (on raylib it logs one warning and keeps the uniform path); `Off` never does.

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
| `Mode` | `Auto` | `Off`, `Auto` (High and Ultra tiers) or `On` (every tier). |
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

A scene can set all of these for itself while it's loaded ([A scene's look](#a-scenes-look)): `Distance` and `Strength` in its `SceneSettings`, the rest in its `SceneLook`.

### Cascades and the debug view

One map is the right choice at the default 40 m: every extra cascade draws the shadow casters again. Use 3 or 4 cascades when shadows must reach far (open landscapes, a high camera), and lower `Resolution` to keep the memory the same.

To see where the splits fall, set `DebugCascades`, or tick **Tint cascades** in **Window > Lighting**. Each cascade's area is tinted a different colour. If the nearest cascade (red) covers too little, lower `CascadeSplitLambda`; if close shadows are blurry, raise it.

### Contact shadows

Cascades are fitted to the whole view, so they can't resolve the small contacts close to the ground: a blade of grass meeting the soil, a character's boot, a stone half sunk into the terrain. **Contact shadows** fill them in on the native Vulkan backend: every lit pixel facing the sun marches a short ray towards the shadow-casting `DirectionalLight` through the camera's depth, and darkens where something stands in the way. The result is the darker of that and the cascaded (or ray-traced) shadow, for that one light; spot, point and other directional lights are unchanged.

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

**How it works.** The rays read last frame's depth of the same camera, so a fast-moving object casts its contact shadow where it was a frame ago. With temporal anti-aliasing the result averages into a soft edge. A translucent leaf lit from behind keeps its glow.

**Where it runs.** Native Vulkan, on 3D cameras that draw into a sampled, single-sampled depth target: a camera with a `PostProcess` stack or a render target, not the multisampled window directly. The built-in lit and terrain shaders, GPU foliage and surface shaders that light through `yeti_lighting.glsl` (`yetiDirectionalShadow`) all get them. SDL3 and raylib draw without them. The first frame of a camera, and the frame after it changes size, has none.

**Cost** in Wildwood at noon (1600×900, RTX 4060 Laptop, defaults): the camera pass went from 5.7 to 7.1 ms, and to 6.7 ms with `Steps = 8`. Pixels in full shadow, facing away from the sun or beyond `Distance` skip the rays.

To turn them on for one level only, set `ContactShadows` in its [look](#a-scenes-look).

### Budgets and limits

Shadows cost GPU time and a few fixed resources. The numbers, so you can plan:

- **Depth passes.** Each cascade, each shadowed spot light and each point-light face is one pass over the casters it can see. A shadowed point light is six passes. `RenderStats.ShadowPasses` counts them, and the F1 overlay shows them as "shadow tiles".
- **Atlases.** The directional cascades share one atlas (texture unit 14). All spot and point shadows share a second atlas (unit 15) of `LocalResolution` tiles: `MaxShadowedSpotLights + 6 × MaxShadowedPointLights` of them. An atlas that would pass 8192 pixels a side shrinks its tiles, and the renderer clamps to what the GPU supports.
- **Uniform slots.** OpenGL 3.3 guarantees 256 `vec4` uniform slots per shader. The light arrays may take 160 (`Lighting.LightUniformBudget`): 2 per directional light, 3 per point, 5 per spot, 5 more per shadowed spot and 1 more per shadowed point light. The cascades take a fixed 25 on top. The defaults take 63. Raising a limit past the budget throws, so lower another one first.
- **Texture units.** OpenGL 3.3 guarantees 16, and they are the contract on every backend (see [the table](custom-shaders.md#texture-units)): 0 is the material's texture, 1..4 the `MaterialUniforms` textures, **9..12** the lighting inputs, **13** the GPU skinning bone texture, **14** the directional shadow atlas, **15** the spot/point shadow atlas. Units **5..8** are free for your own renderables.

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

## What's not there yet

- No lightmaps, and no global illumination without ray tracing: indirect light comes from the sky, reflection probes and the ambient. Probes are baked on demand, not updated live.
- Occlusion culling only for GPU foliage (Hi-Z, [GPU particles and foliage](gpu-effects.md#gpu-foliage)); everything else uses frustum culling and per-layer draw distances ([World streaming and scale](world-streaming.md#distance-culling-per-layer)).
- Terrains have their own level of detail ([Terrain](terrain.md)). Mesh LOD, impostors, alpha cutout and scatter sets are in [Large scenes](large-scenes.md).
- No shader graph: surface shaders are GLSL.
- Only one directional light casts shadows. Shadows are filtered with PCF; there are no soft area shadows without ray tracing.
- CPU billboard particles and trails don't cast or receive shadows, and lit ones can't bloom. Mesh particles are lit and can cast shadows.
- Clustered lighting, TAA, SSR, volumetric fog, GPU particles and GPU foliage need the native Vulkan or SDL3 backend; on raylib they fall back to simpler versions. There is no reactive mask for TAA, so fast transparent effects can ghost a little.
- Ray-traced shadows, ambient occlusion and reflections are opt-in, on the native Vulkan backend only ([Ray tracing](ray-tracing.md)). Ray-traced global illumination is opt-in too; variable-rate shading is opt-in on native Vulkan ([Variable-rate shading](rendering-performance.md#variable-rate-shading)). No Direct3D backend. See [Choosing a backend](backends.md#the-native-vulkan-backend).

## See also

- [Your first 3D scene](first-3d-scene.md), [Animation](animation.md) and [Cameras](cameras.md).
- [Sky and atmosphere](sky-and-atmosphere.md): the sky that lights PBR surfaces, ambient occlusion and volumetric fog.
- [GPU particles and foliage](gpu-effects.md): the compute-driven effects and the table of what runs on which backend.
- [Settings and rebinding](settings-and-rebinding.md#quality-tiers): the quality tiers that cap these features.
- [Extending Yeti](extending-yeti.md#custom-rendering): your own renderables and render passes.
- API: [Lighting](xref:Yeti.Graphics.Lighting), [Material](xref:Yeti.Graphics.Material), [ImageBasedLighting](xref:Yeti.Graphics.ImageBasedLighting), [ReflectionProbe](xref:Yeti.Graphics.ReflectionProbe), [ReflectionProbes](xref:Yeti.Graphics.ReflectionProbes), [ClusteredLighting](xref:Yeti.Graphics.ClusteredLighting), [ShadowSettings](xref:Yeti.Graphics.ShadowSettings), [Instancing](xref:Yeti.Graphics.Instancing), [MeshInstances](xref:Yeti.Graphics.MeshInstances), [RenderTargets](xref:Yeti.Graphics.RenderTargets).
