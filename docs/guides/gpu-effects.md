# GPU particles and foliage

M22 moved the heaviest effects onto the GPU: particles simulated in compute shaders, and grass and trees placed, culled and drawn without the CPU touching each instance. This guide covers both, and has the table of **what runs where**: which of the M22 features each backend runs, and what happens on the others.

Everything here is client-side (`Yeti.Client`, namespace `Yeti.Graphics`). The compute features need the **SDL3 backend** ([Choosing a backend](backends.md)); on raylib (OpenGL 3.3) the same components work, on the CPU.

## What runs where

M22 was built on two client backends. raylib draws with OpenGL 3.3, which has no compute shaders, storage buffers or indirect draws, so the features that need them run only on SDL3 (Vulkan on Windows and Linux; Metal on macOS, [experimental](backends.md#macos-experimental)). Everything else runs on both, and looks the same within the cross-backend tolerance. The native Vulkan backend (M23; the default on Windows and Linux since M23b, [Choosing a backend](backends.md#the-native-vulkan-backend)) runs every feature as the SDL3 on Vulkan column does, with the same output; since M23b its GPU foliage, GPU particles, volumetric fog, light clusters, decals and impostors run as its own bindless programs, without SDL_gpu's workarounds (read-only images rewritten as sampled, per-slot instance ranges, the fog volume and the light clusters read through fixed storage slots, textures through numbered units).

| Feature | raylib (OpenGL 3.3) | SDL3 on Vulkan | SDL3 on Metal (experimental) | Needs (`GpuCaps`) |
|---|---|---|---|---|
| [PBR materials](rendering-and-shadows.md#materials-and-the-lighting-model), normal, metallic-roughness, occlusion and emission maps | yes | yes | yes | |
| [Image-based lighting](rendering-and-shadows.md#image-based-lighting) and [reflection probes](rendering-and-shadows.md#reflection-probes) | yes | yes | yes | |
| [Ambient occlusion](sky-and-atmosphere.md#ambient-occlusion) (GTAO, SSAO) | yes | yes | yes | |
| [Auto-exposure](rendering-and-shadows.md#auto-exposure) | fragment average | compute histogram (High and Ultra), else the average | as Vulkan | `Compute`, `StorageBuffers` for the histogram |
| [AgX and fitted ACES tone mapping, bloom with lens dirt](rendering-and-shadows.md#tone-mapping-and-bloom) | yes | yes | yes | |
| [Depth of field](rendering-and-shadows.md#depth-of-field) | yes | yes | yes | |
| [Clustered lighting](rendering-and-shadows.md#clustered-lighting) | no: the per-camera light limits | yes | yes | `Compute`, `StorageBuffers` |
| [Temporal anti-aliasing](rendering-and-shadows.md#temporal-anti-aliasing-and-screen-space-reflections) | no: a warning, no AA on post-processed cameras | yes | yes | `Compute`, `StorageBuffers` |
| [Temporal upscaling](rendering-and-shadows.md#temporal-upscaling) (M24) | no: renders at the output size | yes | yes | as TAA |
| [Screen-space reflections](rendering-and-shadows.md#temporal-anti-aliasing-and-screen-space-reflections) | no: a warning; probes and sky reflect | yes | yes | `Compute`, `StorageBuffers` |
| [Volumetric fog](sky-and-atmosphere.md#volumetric-fog) and `FogVolume` | no: distance fog | yes | most GPUs; distance fog on GPUs without 3D storage writes | `Compute`, `StorageBuffers`, `Textures3D`, `StorageTextures3D` |
| [GPU particles](#gpu-particles) | no: the CPU simulation | yes | yes | `Compute`, `StorageBuffers`, `IndirectDraws` |
| [GPU foliage](#gpu-foliage) and Hi-Z culling | no: CPU placement and culling | yes | yes | `Compute`, `StorageBuffers`, `IndirectDraws` |
| [Frame-time probe](rendering-and-shadows.md#measuring-what-a-feature-costs) | yes (and real GPU pass timings in the profiler) | yes (the profiler shows "GPU n/a") | yes | |

**The caps.** `GpuCaps` is what the GPU device reports: `Compute` (compute shaders and passes), `StorageBuffers`, `IndirectDraws`, `Textures3D` and `StorageTextures3D` (compute writes to 3D RGBA16F textures that shaders then read, which volumetric fog needs). SDL3 reports all five on Vulkan, and all but possibly `StorageTextures3D` on Metal (SDL asks the GPU); OpenGL 3.3 reports none. The device layer is internal, so your game doesn't read the caps; each feature checks them for you.

**How a feature falls back.** Every SDL3-only feature is a setting with a mode, and the modes behave the same way:

- **`Auto`** (or the default) uses the GPU path where the caps and the quality tier allow, and **quietly** keeps the older path elsewhere. Use it for anything you ship.
- **`On`** / **`Gpu`** asks for the GPU path regardless of the tier; where the device can't, it logs **one warning** and keeps the older path. Use it while developing, so you notice.
- **`Off`** / **`Cpu`** never uses it.

Nothing throws, so one build of your game runs on both backends.

**What actually ran.** To show it in a stats overlay or check it in a test: `RenderStats.ClusteredViews` and `RenderStats.FogViews` (cameras lit by clusters, or drawn with volumetric fog, last frame), `Particles.GpuStats.Active` and `FoliageSettings.LastFrame.GpuAvailable`, and `GraphicsSettingsState.LaunchedBackend` for the backend itself.

## GPU particles

Any 3D billboard emitter can run its simulation in compute on the GPU: emission, motion, curves and colours are computed there, the particles are sorted for alpha blending there, and they're drawn with indirect draws, so the CPU cost doesn't grow with the particle count. The design target is a million particles at about a millisecond on a mid-range GPU. Opt in per emitter with `ParticleEmitter.Simulation`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

static class Weather
{
    public static Entity Rain(World world, Texture streak) => world.CreateEntity(new Transform3D(new Vector3(0, 20, 0)), new ParticleEmitter
    {
        Simulation = ParticleSimulation.Auto,     // GPU on SDL3, CPU elsewhere
        Rate = 6000f,
        MaxParticles = 16_000,
        Shape = ParticleShape.Box,
        BoxSize = new Vector3(44f, 1f, 44f),
        Direction = -Vector3.UnitY,
        ConeAngle = 0f,
        Lifetime = new ParticleRange(1.6f),
        Speed = new ParticleRange(13f, 16f),
        Texture = streak,
        Tint = new Color(200, 210, 225, 120),
        Collision = ParticleCollision.Kill,       // drops die on the ground, the roofs, the player
        Lighting = ParticleLighting.Fog,
    });

    public static ParticleEmitter Embers() => new()
    {
        Simulation = ParticleSimulation.Auto,
        Rate = 30f,
        Shape = ParticleShape.Cone,
        Gravity = new Vector3(0, 0.3f, 0),
        Turbulence = 3f,                          // curl-noise swirl, units per second²
        TurbulenceFrequency = 0.8f,
        Blend = ParticleBlend.Additive,
    };
}
```

`ParticleSimulation`:

| Value | What |
|---|---|
| `Cpu` (default) | The CPU simulation, as before M22, on every backend and for every emitter kind. Existing scenes don't change. |
| `Auto` | The GPU when it can: the device has compute (SDL3), the emitter is a 3D billboard emitter (no `Mesh`), the GPU budget isn't 0, and one of the 256 emitter slots is free. Otherwise the CPU, quietly. |
| `Gpu` | Like `Auto`, but falling back logs one warning (on raylib, for a 2D or mesh emitter, or with no slot free). |

**What carries over.** A GPU emitter keeps every setting: rate and bursts, shapes, ranges, gravity and drag, curves and gradients, sprite sheets, blend modes, local or world space, and lighting and fog. These are new and **GPU only** (the CPU simulation ignores them):

| Field | Default | What |
|---|---|---|
| `Turbulence` | 0 | Curl-noise turbulence, an acceleration added to `Gravity`: gusts, swirling smoke, fireflies. |
| `TurbulenceFrequency` | 0.5 | Noise cells per unit: higher swirls are smaller. |
| `TurbulenceScroll` | 0.3 | How fast the field drifts upward through the noise, cells per second. |
| `Collision` | `None` | `Bounce` or `Kill` at the scene's depth buffer. World-space emitters only. |
| `Bounciness` | 0.5 | The share of speed into a surface a bounce keeps (0 stops, 1 is elastic). |
| `CollisionThickness` | 0.5 | How far behind a surface, along the view, a particle still counts as touching it; further behind, it is hidden behind it instead. |

**Depth collision.** Particles collide with last frame's depth buffer, from the last camera that drew GPU particles with a depth texture: what that camera sees is solid, what it doesn't see isn't. A window camera without post-processing renders through a buffer with a depth texture while an emitter collides (`GpuParticleSettings.WindowCamerasUsePostBuffer`, on by default), at the cost of one full-screen copy.

**Lighting and fog.** `Lit` GPU particles are lit in the vertex shader by the directional lights (the first 4) and up to `GpuParticleSettings.MaxLightsPerEmitter` (8) point and spot lights near the emitter, or, with [clustered lighting](rendering-and-shadows.md#clustered-lighting), every light of their cluster. They fade into [volumetric fog](sky-and-atmosphere.md#volumetric-fog) like surfaces.

**Shared settings** live on `Particles.Gpu`, a `GpuParticleSettings`:

| Setting | Default | What |
|---|---|---|
| `Capacity` | 1,000,000 | Particles all GPU emitters hold together (48 bytes each: about 80 MB at the default), allocated when the first GPU emitter runs; up to 2,500,000. When the pool is full, new particles are dropped. Changing it drops the live particles. |
| `MaxEmitters` | 256 | Emitters simulating on the GPU at once; later ones run on the CPU. |
| `SortAlpha` | true | Alpha-blended emitters draw back to front, through a bitonic sort in compute per camera (a few milliseconds per million). Additive emitters never need it. |
| `WindowCamerasUsePostBuffer` | true | See depth collision above. |

The quality tier caps the capacity (`QualityTier.GpuParticleCapacity`: 0 on Low and Medium, which runs GPU emitters on the CPU; 1,000,000 on High; 2,000,000 on Ultra). With the cap, GPU emitters are bounded by the capacity instead of `Particles.MaxParticlesPerEmitter`.

**Counts are estimates.** Nothing is read back from the GPU during a frame, so `Particles.Count` for a GPU emitter, and `Particles.GpuStats` (`Active`, `Capacity`, `Emitters`, `EstimatedAlive`, `Spawned`, `ComputePasses`), are the CPU's upper bound: every particle spawned within its emitter's longest lifetime, including ones a collision already killed.

## GPU foliage

A `FoliageLayer` scatters grass, flowers, bushes or trees on a terrain in a ring around each 3D camera, by the scatter brush's rules (density, height and slope limits, yaw, scale, lean, alignment), with a seeded jitter, so a scene places the same plants in the same spots on every machine. Instances aren't entities and aren't saved: they're rebuilt from the rules as the camera moves. Unlike a painted [scatter set](large-scenes.md#scatter-sets), a layer stores no instances, so it covers a world of any size.

Put the layer on the entity with the `Terrain`, or on a child of it (one layer per entity):

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Transforms;

static class Meadow
{
    public static void Add(App app, Entity terrain, Mesh blades, Entity player, Vector3 hut)
    {
        var grass = ScatterPrototype.ForMesh(blades, new Material(new Color(98, 138, 56)) { TwoSided = true, Roughness = 0.9f }, "grass");
        grass.DrawDistance = 55f;
        grass.FadeDistance = 12f;
        grass.CastShadows = false;

        var rules = new ScatterBrushSettings { Density = 36f, SlopeMax = 32f, ScaleMin = 0.7f, ScaleMax = 1.3f, AlignToNormal = 0.5f };
        var layer = app.World.CreateEntity(new Transform3D(), new FoliageLayer(rules, new FoliagePrototype(grass))
        {
            Seed = 11,
            TileSize = 6f,
            TerrainLayer = 0,                         // only where the terrain's layer 0 (grass) is painted
            Placement = FoliagePlacement.Auto,        // GPU on SDL3, CPU elsewhere
        });
        terrain.AddChild(layer);

        player.Add(new FoliageInteractor { Radius = 0.8f });                   // grass bends away from the player
        app.World.CreateEntity(new Transform3D(hut), new FoliageExclusion(4f)); // and stays out of the hut
    }
}
```

**Layers.** The fields of `FoliageLayer`:

| Field | Default | What |
|---|---|---|
| `Prototypes` | | Up to 8 `FoliagePrototype`s, picked by `Weight`. Each wraps a `ScatterPrototype` (mesh or model levels, LOD and impostor, material, draw and fade distance, shadow flags) with `Weight` (1), `Stiffness` (1 for grass, 8..20 for trees: wind and interaction are divided by it), `BendHeight` (0: the mesh's top), and since M24 `BladeWidth` and `RootOcclusion` (both 0: off; see [Foliage shading](rendering-and-shadows.md#foliage-translucency-cut-out-edges-and-thin-blades)) and `Wind` (off; see [Wind](rendering-and-shadows.md#wind)). |
| `Rules` | | A `ScatterBrushSettings`: `Density` is instances per square meter (grass 10..60, trees 0.01..0.1). Its `Radius` and `Spacing` don't apply: a stratified grid spaces instances evenly. |
| `Seed` | 1 | Another seed places the same density elsewhere. A tree made of two layers (trunk and crown) with the same seed and rules puts each crown on its trunk. |
| `Placement` | `Cpu` | `Cpu`, `Auto` or `Gpu` (below). |
| `Distance` | 0 | The ring radius; 0 uses the largest prototype draw distance, or `FoliageSettings.DefaultDistance` (80 m). |
| `TileSize` | 8 | Placement tiles, in meters. |
| `TerrainLayer` | -1 | A terrain texture layer (0..7) whose splat weight multiplies the density, or -1 for none. |
| `DensityMap` | null | A `FoliageDensityMap` that multiplies the density. |
| `CastShadows` | false | Off for grass; trees turn it on (each prototype's `CastShadows` must be on too). |
| `Layer`, `ExclusionGroup` | 0, 0 | The draw layer tested against `Camera3D.LayerMask`, and which bit of a `FoliageExclusion.Mask` applies. |

**Where it runs.** `FoliagePlacement`:

| Value | What |
|---|---|
| `Cpu` (default) | Tiles are placed once when they come into range and kept; each camera culls and picks levels per instance, and they're drawn instanced. Every backend. `FoliageSettings.CpuTilesPerFrame` (64) keeps a fast camera from stalling a frame. |
| `Auto` | On the GPU where the device has compute and indirect draws (SDL3) and the quality tier gives a GPU budget: each frame a compute pass places every candidate of the ring, culls it against the frustum and last frame's depth, picks its level and writes the instance lists the draws read indirectly. Otherwise the CPU, quietly. |
| `Gpu` | Like `Auto`, but falling back to the CPU logs one warning. |

Both paths place exactly the same plants, so switching between them (or between backends) changes the cost, not the meadow. The GPU path pays nothing per instance on the CPU, so it carries far denser grass.

**Hi-Z occlusion culling.** GPU layers also skip plants hidden behind hills and houses: a depth pyramid of the camera's last frame is built in compute and each instance tests against it. Instances smaller than `FoliageSettings.HiZMinRadius` (1 m) skip the test (testing grass costs more than drawing what it would hide), and the test is conservative at the screen edges. It needs the camera's depth as a texture: a camera with post-processing, a render target, or a window camera rendered through the post buffer (`WindowCamerasUsePostBuffer`, on by default). `HiZCulling` (on) turns it off.

**Wind and interaction** run in the vertex shader, on both paths. `FoliageSettings` has `WindDirection` ((1, 0.35) on XZ), `WindStrength` (0.12 m at a stiffness-1 plant's top), `WindFrequency` (0.6 Hz), `WindWaveLength` (9 m), gusts (`GustStrength` 0.18, `GustFrequency` 0.12 Hz, `GustWaveLength` 40 m) and `MaxBend` (0.9 m). A `FoliageInteractor` (a player, an animal, a vehicle) pushes plants within its `Radius` (1 m) away by up to `Strength` (0.6 m), and they spring back over `InteractionRecovery` (1.5 s) after it passes. At most 32 interactors count per frame, the live ones first, then the freshest trails. Since M24 a prototype's `Wind` (a `WindResponse`) adds branch bend and leaf flutter in the world `Wind` on top, on the native Vulkan backend: see [Wind](rendering-and-shadows.md#wind).

**Clearings and density.** A `FoliageExclusion` keeps a circle of `Radius` (2 m) on XZ clear, for the layers whose `ExclusionGroup` bit is in its `Mask` (all by default); it may move, and at most 64 count per layer. A `FoliageDensityMap` stretches a grid of 0..1 values over a world rectangle:

```csharp
var paths = new FoliageDensityMap(256, 256, min: new Vector2(-256, -256), size: new Vector2(512, 512));
paths.Fill((x, z) => Math.Abs(x - 128) < 3 ? 0f : 1f);    // texels: a bare track down the middle
layer.Get<FoliageLayer>().DensityMap = paths;               // the layer entity from above
```

Changes reach the placement in the next frame (the CPU path re-places its tiles, the GPU path uploads the map once).

**Budgets and tiers.** `FoliageSettings.MaxGpuInstances` (524,288, about 38 MB; up to 1,800,000) is the room in every GPU layer's instance lists together, per camera; when the layers' estimates add up to more, each gets its share and the rest is dropped. `Density` (0..4) and `DistanceScale` (0.1..4) multiply every layer. The quality tier caps and scales them: `GpuFoliageInstances` (0 on Low and Medium, which places every layer on the CPU; 524,288 on High; 1,048,576 on Ultra), `FoliageDensity` (0.4, 0.7, 1, 1.25) and `FoliageDistance` (0.6, 0.8, 1, 1.25). `FoliageSettings.LastFrame` reports what ran: the layers on each path, the GPU candidates and capacity (nothing is read back, so not what survived culling), the CPU instances and tiles, and the compute passes.

**What stays on the CPU.** Painted `.scatter` sets (`ScatterRenderer`, [Large scenes](large-scenes.md#scatter-sets)) keep their CPU culling and LOD on every backend; they are the tool for hand-placed objects with colliders. `FoliageLayer` is procedural only: to place by hand, paint a scatter set. With GPU placement, LOD hysteresis and `ScatterPrototype.FadeAsOccluder` don't apply (instances aren't kept from frame to frame); use the LOD group's `FadeBand` to hide level changes.

## Quality tiers

The default tiers turn the GPU features on from **High** up, which is also the default tier: Low and Medium run GPU emitters and foliage layers on the CPU, with fewer and nearer plants. The full table of every M22 tier flag is in [Settings and rebinding](settings-and-rebinding.md#quality-tiers). A game can ignore the tiers and set each feature itself.

## The Showcase sample

`samples/Showcase` ("Valley") puts every M22 feature in one scene: a procedural valley at night that turns to dawn, with lantern-lit huts, a campfire (GPU flames, embers and smoke), a stream, dense GPU grass and trees, about 700 clustered point lights (lanterns, embers, fireflies), rain, valley mist and god rays, and a row of material spheres under a reflection probe. Every feature has a toggle in its panel, and the panel's Measure row runs the [frame-time probe](rendering-and-shadows.md#measuring-what-a-feature-costs) on it. It runs on SDL3 by default:

```sh
dotnet run --project samples/Showcase                          # SDL3 (Vulkan; Metal on macOS)
dotnet run --project samples/Showcase -- --backend raylib      # OpenGL 3.3: the SDL3-only toggles log a warning
dotnet run --project samples/Showcase -- --tour                # the 70-second guided camera path, 22:00 to 7:30
dotnet run --project samples/Showcase -- --golden dawn         # saves showcase-dawn.png at frame 120 and exits
dotnet run --project samples/Showcase -- --measure clustered   # logs the frame time delta of one feature and exits
```

- **`--tour`** (or the panel's Play button) flies a fixed path for a demo video: over the stream, down to the village and the campfire, through the fireflies, a walk through the meadow, the spheres at first light, and up over the valley at dawn. It runs on the game clock, so `--tour --smoke-frames N` captures the same frame every time.
- **`--golden night|dawn|rain`** sets the hour, the view, the rain and the fireflies, hides the panel, and saves `showcase-<name>.png` at frame 120 with a fixed frame time: the sample's golden shots.
- **`--measure <feature>`** runs the probe on one feature, logs the result and exits. Features: `taa`, `ssr`, `ao`, `bloom`, `dof`, `exposure`, `ibl`, `probe`, `clustered`, `gpu-foliage`, `hiz`, `rain`, `pbr`, `fog`.

Other flags: `--hour H`, `--view huts|valley|meadow|spheres`, `--classic`, `--dof`, `--cpu-foliage`, `--no-hiz`, `--taa on|off`, `--ssr on|off`, `--fog on|off`, `--rain`, `--fireflies N`, `--no-clustered`, `--heatmap`, `--bench S`, `--smoke N`. Its [README](https://github.com/dimxasnewfrozen/Yeti/blob/main/samples/Showcase/README.md) lists them all with the controls (right mouse to look, WASD to move, Tab to walk). Its assets are CC0, from Poly Haven and ambientCG.

## What's not there yet

- No GPU simulation for 2D or mesh particles, and no readback of the GPU's live particle count.
- GPU particles collide with the screen's depth only: what no camera sees isn't solid, and there are no collision planes or signed distance fields.
- Foliage layers need a Yeti terrain to stand on, and their instances can't be picked, removed one by one or given colliders (use a scatter set for that).
- Particles and foliage aren't in the ray-tracing scene: they keep their raster shadows and don't block traced rays ([Ray tracing](ray-tracing.md)).

## See also

- [Rendering and shadows](rendering-and-shadows.md): PBR, clustered lighting, the post stack, TAA and SSR, and the frame-time probe.
- [Sky and atmosphere](sky-and-atmosphere.md): volumetric fog and ambient occlusion.
- [Large scenes](large-scenes.md): LOD, impostors and painted scatter sets. [Terrain](terrain.md): the ground foliage stands on.
- [Choosing a backend](backends.md): switching to SDL3.
- API: [ParticleEmitter](xref:Yeti.Graphics.ParticleEmitter), [GpuParticleSettings](xref:Yeti.Graphics.GpuParticleSettings), [GpuParticleStats](xref:Yeti.Graphics.GpuParticleStats), [FoliageLayer](xref:Yeti.Graphics.FoliageLayer), [FoliagePrototype](xref:Yeti.Graphics.FoliagePrototype), [FoliageSettings](xref:Yeti.Graphics.FoliageSettings), [FoliageInteractor](xref:Yeti.Graphics.FoliageInteractor), [FoliageExclusion](xref:Yeti.Graphics.FoliageExclusion), [FoliageDensityMap](xref:Yeti.Graphics.FoliageDensityMap), [RenderQuality](xref:Yeti.Graphics.RenderQuality).
