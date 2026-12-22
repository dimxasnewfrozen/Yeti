# Ray tracing

On the native Vulkan backend, with a GPU that has ray queries (NVIDIA RTX, AMD RX 6000 and later, Intel Arc), Yeti can
keep the scene in acceleration structures and trace rays for **shadows**, **ambient occlusion**, **reflections** and
**global illumination** (bounce light). Each effect replaces its raster version where it runs and falls back to that
version everywhere else: on SDL3, on
raylib, and on GPUs without ray tracing. A game that turns ray tracing on still runs, and looks as it did, everywhere.

Ray tracing is **off by default**. It costs GPU memory and time, and the raster effects are good enough for most games.

## Turning it on

The `RayTracing` resource holds the scene's settings and one settings object per effect. Insert your own before
`ClientPlugin` to change the defaults, or change it at run time:

```csharp
// Keep the ray-tracing scene (acceleration structures) where the GPU can trace rays.
app.Resources.Insert(new RayTracing { Mode = RayTracingMode.Auto });

// Later: which effects trace, and whether this machine can trace at all.
var rt = app.Resources.Get<RayTracing>();
rt.Shadows.Mode = RayTracedEffectMode.On;          // every quality tier, not only High and Ultra
rt.Reflections.Mode = RayTracedEffectMode.Off;     // keep screen-space reflections
rt.GlobalIllumination.Mode = RayTracedEffectMode.On; // bounce light at every tier, not only Ultra
Console.WriteLine(rt.Supported ? "ray tracing available" : "raster fallbacks");
```

A level can ask for ray tracing in its [look](rendering-and-shadows.md#a-scenes-look) (`RayTracing` and a switch per effect). On means `Auto` there, so the quality tier still decides. To let players turn it off everywhere, save `GraphicsSettings.RayTracing = false`; `QualityTier.RayTracing` and `RenderQuality.RayTracing` do the same for a tier or from code.

With `Mode = Auto`, each effect decides by its own `Mode`:

| Effect mode | What it means |
|---|---|
| `Off` | Never: the raster version always runs. |
| `Auto` (default) | By the quality tier ([`RenderQuality`](xref:Yeti.Graphics.RenderQuality)): shadows and occlusion at High and Ultra, reflections and global illumination at Ultra. |
| `On` | Whenever the scene is on and the device can trace rays, at any tier. |

When an effect is on but the device can't trace rays, the game logs one line and keeps the raster version.

## What each effect replaces

| Effect | Replaces | Notes |
|---|---|---|
| `Shadows` | Shadow-map lookups in the built-in lit and terrain shaders | Soft shadows from the sun's disc (`SunAngularDiameter`, default 0.53°) and from point and spot lights as small spheres (`LightRadius`, default 0.05 m). One ray per pixel by default, shared across each 2×2 pixel quad (`SpatialFilter`), then averaged over frames by TAA. |
| `AmbientOcclusion` | GTAO and SSAO, for cameras with ambient occlusion | Short rays around each pixel (`Radius`, 0 = the camera's `AmbientOcclusion.Radius`), 2 per pixel at half resolution, with a 16-frame history and the same bilateral blur. Fades out by `MaxDistance` (default 60 m). |
| `Reflections` | Screen-space reflections | Surfaces rougher than `MaxRoughness` (default 0.6) keep the probes and the sky. Hits are lit by the sun (shadowed by a second ray, `Shadowed`) and the ambient. |
| `GlobalIllumination` | The diffuse ambient (image-based or hemispheric) of PBR surfaces in the built-in lit and terrain shaders | A grid of irradiance probes around the camera that trace rays every frame. See [Global illumination](#global-illumination). |

`Resolution` (`Auto`, `Half`, `Full`) sets where the occlusion and reflections trace: `Auto` is half resolution, full
at Ultra.

The shadow maps still render while ray-traced shadows are on, because some shaders keep using them: custom shaders,
grass, impostors and volumetric fog.

## Global illumination

Global illumination adds the light that bounces off lit surfaces: the warm glow under a sunlit wall, the dark inside a
hut, the green tint near grass-covered ground. It works like DDGI (dynamic diffuse global illumination):

- A box of **irradiance probes** surrounds the camera: `ProbeCountX` × `ProbeCountY` × `ProbeCountZ` probes,
  `ProbeSpacing` meters apart. It moves with the camera in whole steps of the spacing. Probes that fall off one side come
  back on the other and start again.
- Every frame each probe traces `RaysPerProbe` rays through the scene. A hit is lit by the sun (shadowed by a second ray),
  plus the probes' own light from the last frame, which gives more than one bounce over time (`MultiBounce`), plus the
  colour its material emits (`Emission`). A ray that hits nothing brings back the sky's light from that direction (the
  image-based sky, lightly blurred, or the hemispheric ambient), so in the open the probes give what the usual ambient
  gives: within about 3 % in the Forest at dawn. Alpha-tested surfaces such as leaf cards block a ray only where their
  texture is solid, as in the raster.
- A quarter of each probe's rays (16 of the default 64) are **fixed**: they go the same way every frame and only look
  about a cell far. They don't feed the probe's light. They tell whether the probe is stuck inside geometry or close to
  a surface (**relocation** moves it, up to `MaxProbeOffset` of the spacing), and whether any surface is near enough to
  need it (**classification** turns it off otherwise). An off probe traces only its fixed rays, skips the update and
  lights nothing, so open sky costs little.
- Each probe blends what its rays saw into its stored light, keeping `Hysteresis` of the old value. It also keeps how far
  its rays went, so a surface can tell which probes can see it.
- PBR surfaces in the built-in lit and terrain shaders take their diffuse ambient from the eight probes around them,
  weighted by distance, by which side of the surface they are on, and by whether they can see it. Near the edge of the
  box the probes fade out, and the usual ambient takes over.
- The reflected (specular) ambient still comes from the sky's image-based light, so it is darkened by how much of the
  sky the probes see there (`SpecularOcclusion`): rough reflections and grazing angles by as much as the diffuse light,
  a mirror seen head-on less. Reflection probes' captures, ray-traced and screen-space reflections already see the scene
  and aren't darkened. Without this, a surface under trees keeps the open sky's sheen over its darker diffuse light and
  looks grey.
- Screen-space or ray-traced ambient occlusion still multiplies the image. Its radius (0.6 m by default) is small next to
  the probes' spacing, so it adds the contact shadows the probes can't resolve rather than darkening the same thing twice.

| Setting | Default | What it does |
|---|---|---|
| `Mode` | `Auto` | `Auto`: at Ultra while the scene is on. `On`: at any tier. `Off`: never. |
| `ProbeSpacing` | 2 m | The distance between probes. Smaller is more detailed and covers less ground. |
| `ProbeCountX`, `ProbeCountY`, `ProbeCountZ` | 32, 8, 32 | Probes along each axis (2 to 64). The default covers 64 × 16 × 64 m. |
| `RaysPerProbe` | 64 | Rays each probe traces every frame (8 to 256). Fewer is cheaper and noisier. |
| `Hysteresis` | 0.97 | How much of the old light each frame keeps (0 to 0.999). Higher is smoother and slower to follow changes. |
| `Intensity` | 1 | Multiplies the probes' light on surfaces. |
| `MultiBounce` | 1 | How much of the probes' own light a hit passes on (0 to 1). 0 keeps a single bounce. |
| `NormalBias`, `ViewBias` | 0.1 m, 0.3 m | How far a surface's lookup moves off the surface (along its normal and towards the camera), against dark blotches. |
| `MaxDistance` | 100 m | How far the rays look. A ray that hits nothing by then sees the sky. |
| `Anchor` | null | Where the box is centred. Null follows the first 3D camera drawn each frame. |
| `ProbeRelocation` | true | Moves probes out of geometry and away from close surfaces. |
| `ProbeClassification` | true | Turns off probes inside geometry or with no surface within a cell. |
| `MaxProbeOffset` | 0.45 | How far relocation may move a probe, as a fraction of the spacing (0 to 0.5). |
| `ProbeClearance` | 0.25 | How close a surface may be before relocation pushes the probe away, as a fraction of the spacing (0 to 0.5). |
| `BackfaceThreshold` | 0.25 | The share of fixed rays that must hit back faces for a probe to count as inside geometry (0 to 1). |
| `UpdatePeriod` | 1 | Every how many frames each probe updates (1 to 8). At 2, half the probes update each frame (interleaved): the rays and the update cost about half, and the light follows changes twice as slowly. Probes that wrap around as the box moves update at once. |
| `Emission` | true | Whether a ray's hit adds its material's emitted colour (`EmissiveColor` times `EmissiveIntensity`, or a model's emissive factor; emission maps aren't read). |
| `SpecularOcclusion` | 1 | How much the probes darken the sky's share of the reflected ambient (0 to 1). 0 keeps the sky's reflections everywhere. |

**What doesn't change:** the Classic lighting model, grass, impostors and custom shaders, and specular light other than
the sky's reflected ambient. Point and spot lights don't light the probes (only the sun, the sky and emissive surfaces do), and grass,
particles and skinned models don't block their rays.

**Known limits:**

- **Leaks:** light can still leak through walls thinner than about a tenth of the spacing. Relocation and classification
  stop probes inside walls and rocks from darkening or tinting the surfaces next to them, but a probe that can't get out
  within `MaxProbeOffset` is only turned off. Raising `NormalBias` and `ViewBias` reduces leaks, at the cost of darkening
  contacts.
- **Small objects:** classification looks with 16 fixed rays, so a probe can miss a thin object (a pole, a fence) in its
  cell and stay off. Surfaces with no probe on around them keep the usual ambient.
- **The box is 16 m tall by default:** a camera high above the ground (an overview) has no surfaces in its box, so
  nothing changes. Raise `ProbeCountY` or the spacing, or set `Anchor` near the ground.
- **Emitters are sampled by chance:** a small, bright emissive surface is seen by few rays, so its glow on nearby surfaces
  settles over the hysteresis rather than at once.
- **The box edge:** surfaces outside the box keep the usual ambient. On a large map, the fade can show as a soft change
  in brightness at a distance.
- **Lag:** with the default hysteresis the light takes about half a second to follow a sudden change, such as a door
  opening or the sun jumping.
- **Under trees it is darker than the usual ambient, and that is mostly right.** The usual ambient lights every surface
  with the open sky; the probes see the canopy. In the Forest at dawn, shaded ground under the trees gets about 0.7 of
  the image-based ambient and the robot about 0.4, and a brute-force check (rays from each pixel, lit the same way)
  agrees within 5 % on the ground (the probes are brighter than it on the robot). If a scene was tuned with the usual
  ambient, raise `Intensity` or the ambient for the look you want. Leaves don't let light through, as in the raster.
- **Terrain is white to the rays:** a terrain's ray-tracing geometry has no colour yet, so light bouncing off the ground
  is brighter and less green than the ground looks (about +20 % on the Forest's robot against a grass colour).
- **Probes below the ground:** the box is centred on the camera, so with a third-person camera close to the ground its
  lower probes are under the terrain. They are turned off (the terrain's back faces count as inside), so they cost only
  their fixed rays. Set `Anchor` to keep more of the box above the ground.

## What is in the scene

When the scene is on, the renderer turns the frame's render queue into acceleration structures once per frame (not per
camera):

- Every mesh, model, LOD group (at `LodLevel`, default 0), scatter field and terrain gets a **bottom level**. Each is
  built the first time it appears, a few per frame within `BuildBudgetTriangles` (default 250,000) so loading doesn't
  hitch, then compacted to about half its memory.
- The **top level** of their instances is refitted when only transforms moved, and rebuilt when the set of instances
  changes or every `TopLevelRebuildInterval` refits (default 30).

**Not in the scene:** skinned (animated) models, dense foliage such as grass (foliage layers up to
`FoliageMaxDensity`, default 0.05 per m², are in it, so trees cast), particles, trails and decals. Skinning runs in the
vertex shader, so there is no skinned vertex buffer to build from. Those objects keep their raster shadows and don't
block traced rays.

`RayTracing.Stats` reports what the scene holds and cost each frame: bottom levels built and pending, memory, instances,
and the GPU time of builds, refits and rebuilds.

**The scene and the screen can differ slightly.** The scene holds one level of detail (`LodLevel`) at rest, while the
camera draws the level for the distance, swaying in the [wind](foliage-and-wind.md#wind). A drawn trunk can so stand a few
centimeters inside its own traced copy. Occlusion rays therefore pass through the back faces of one-sided surfaces: the
inside of a solid doesn't darken what is drawn there. Keep solid models one-sided (glTF `doubleSided: false`): a
two-sided surface occludes from both faces, so a two-sided solid that sways far enough can still darken itself. A
terrain is traced with the triangles its nearest level draws (at `TerrainSampleStep` 1).

## What it costs

Measured on an RTX 4060 Laptop GPU at 1600×900, in a forest scene of 162,000 triangles at dawn:

| | GPU time |
|---|---|
| Scene upkeep (top-level refit) | 0.02–0.05 ms per frame |
| Bottom-level builds | 1.2–1.6 ms, spread over the first frames |
| Shadows | no measurable change: one ray per pixel costs about what the shadow-map filter it replaces did |
| Ambient occlusion | 0.12 ms, and GTAO no longer runs |
| Reflections | 0.09 ms, and SSR (0.12 ms) no longer runs |
| All three | about +0.6 ms per frame |
| Global illumination (defaults: 8,192 probes, 64 rays each) | probe rays 0.18 ms, probe states 0.01 ms, probe update 0.24 ms, the lit pass +0.49 ms: +0.95 ms GPU, +0.8 ms per frame |
| Global illumination, `UpdatePeriod` 2 | probe rays about 0.12 ms, probe update about 0.13 ms |

Memory: about 66 MB per million triangles before compaction, roughly half after (4.4 MB for that scene).

## Known differences from the raster versions

- **Grass doesn't occlude rays.** Grass isn't in the scene, so ray-traced occlusion leaves meadows brighter than GTAO
  does, which darkens between blades on screen.
- **Faded and culled objects still block rays.** An object a camera fades out because it stands in the way, or one
  outside the view, still casts traced shadows and occlusion. That is usually right for shadows. For occlusion, it can
  leave a small dark patch under an object the camera has faded.
- **Alpha-tested leaves** cast sharper, grainier shadows than the filtered shadow maps did, most visibly on trees
  without TAA. Raise `Shadows.RaysPerPixel` or keep TAA on.

- **Wind and shadows.** Shadow rays still count back faces: a ray towards the light meets a one-sided wall or roof that
  faces the light from behind, and it must cast. Wood that sways inside its rest pose can shadow itself.

## Debug switches

| Variable | What it does |
|---|---|
| `YETI_DEBUG_RT_EFFECTS=shadows,ao,reflections,gi` | Turns the scene on and sets those effects to `On`, the rest to `Off` (or `all`, `none`): screenshots and A/B measurements of a game that leaves them off. |
| `YETI_DEBUG_RT_VIEW=1` | Draws each 3D camera as the rays see the scene, with instances in flat colours, to compare with the raster image. |
| `YETI_DEBUG_RT_STATS=1` | Logs `RayTracing.Stats`. |
| `YETI_DEBUG_GPU_PASSES=N` | Logs every render-graph pass's median GPU time over N frames, the ray-traced passes included. |

The Wildwood sample takes `--rt on|off|shadows,ao,reflections,gi`, and its panel toggles each effect live.

## See also

- [Choosing a backend](backends.md): what native Vulkan needs.
- [Rendering and shadows](rendering-and-shadows.md): the shadow maps, GTAO and SSR that ray tracing replaces.
- API: [RayTracing](xref:Yeti.Graphics.RayTracing), [RayTracedShadows](xref:Yeti.Graphics.RayTracedShadows),
  [RayTracedAmbientOcclusion](xref:Yeti.Graphics.RayTracedAmbientOcclusion),
  [RayTracedReflections](xref:Yeti.Graphics.RayTracedReflections),
  [RayTracedGlobalIllumination](xref:Yeti.Graphics.RayTracedGlobalIllumination), [RayTracingStats](xref:Yeti.Graphics.RayTracingStats).
