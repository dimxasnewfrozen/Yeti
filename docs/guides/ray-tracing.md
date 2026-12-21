# Ray tracing

On the native Vulkan backend, with a GPU that has ray queries (NVIDIA RTX, AMD RX 6000 and later, Intel Arc), Yeti can
keep the scene in acceleration structures and trace rays for **shadows**, **ambient occlusion** and **reflections**.
Each effect replaces its raster version where it runs and falls back to that version everywhere else: on SDL3, on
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
Console.WriteLine(rt.Supported ? "ray tracing available" : "raster fallbacks");
```

With `Mode = Auto`, each effect decides by its own `Mode`:

| Effect mode | What it means |
|---|---|
| `Off` | Never: the raster version always runs. |
| `Auto` (default) | By the quality tier ([`RenderQuality`](xref:Yeti.Graphics.RenderQuality)): shadows and occlusion at High and Ultra, reflections at Ultra. |
| `On` | Whenever the scene is on and the device can trace rays, at any tier. |

When an effect is on but the device can't trace rays, the game logs one line and keeps the raster version.

## What each effect replaces

| Effect | Replaces | Notes |
|---|---|---|
| `Shadows` | Shadow-map lookups in the built-in lit and terrain shaders | Soft shadows from the sun's disc (`SunAngularDiameter`, default 0.53°) and from point and spot lights as small spheres (`LightRadius`, default 0.05 m). One ray per pixel by default, shared across each 2×2 pixel quad (`SpatialFilter`), then averaged over frames by TAA. |
| `AmbientOcclusion` | GTAO and SSAO, for cameras with ambient occlusion | Short rays around each pixel (`Radius`, 0 = the camera's `AmbientOcclusion.Radius`), 2 per pixel at half resolution, with a 16-frame history and the same bilateral blur. Fades out by `MaxDistance` (default 60 m). |
| `Reflections` | Screen-space reflections | Surfaces rougher than `MaxRoughness` (default 0.6) keep the probes and the sky. Hits are lit by the sun (shadowed by a second ray, `Shadowed`) and the ambient. |

`Resolution` (`Auto`, `Half`, `Full`) sets where the occlusion and reflections trace: `Auto` is half resolution, full
at Ultra.

The shadow maps still render while ray-traced shadows are on, because some shaders keep using them: custom shaders,
grass, impostors and volumetric fog.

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

## What it costs

Measured on an RTX 4060 Laptop GPU at 1600×900, the Showcase at dawn (M23b):

| | GPU time |
|---|---|
| Scene upkeep (top-level refit) | 0.02–0.05 ms per frame |
| Bottom-level builds | 1.2–1.6 ms, spread over the first frames |
| Shadows | no measurable change: one ray per pixel costs about what the shadow-map filter it replaces did |
| Ambient occlusion | 0.12 ms, and GTAO no longer runs |
| Reflections | 0.09 ms, and SSR (0.12 ms) no longer runs |
| All three | about +0.6 ms per frame |

Memory: about 66 MB per million triangles before compaction, roughly half after (the Showcase's 162,000 triangles take
4.4 MB).

## Known differences from the raster versions

- **Grass doesn't occlude rays.** Grass isn't in the scene, so ray-traced occlusion leaves meadows brighter than GTAO
  does, which darkens between blades on screen.
- **Faded and culled objects still block rays.** An object a camera fades out because it stands in the way, or one
  outside the view, still casts traced shadows and occlusion. That is usually right for shadows. For occlusion, it can
  leave a small dark patch under an object the camera has faded.
- **Alpha-tested leaves** cast sharper, grainier shadows than the filtered shadow maps did, most visibly on trees
  without TAA. Raise `Shadows.RaysPerPixel` or keep TAA on.

## Debug switches

| Variable | What it does |
|---|---|
| `YETI_DEBUG_RT_EFFECTS=shadows,ao,reflections` | Turns the scene on and sets those effects to `On`, the rest to `Off` (or `all`, `none`): screenshots and A/B measurements of a game that leaves them off. |
| `YETI_DEBUG_RT_VIEW=1` | Draws each 3D camera as the rays see the scene, with instances in flat colours, to compare with the raster image. |
| `YETI_DEBUG_RT_STATS=1` | Logs `RayTracing.Stats`. |
| `YETI_DEBUG_GPU_PASSES=N` | Logs every render-graph pass's median GPU time over N frames, the ray-traced passes included. |

The Showcase sample takes `--rt on|off|shadows,ao,reflections`, and its panel toggles each effect live.

## See also

- [Choosing a backend](backends.md): the native Vulkan backend and its full tier.
- [Rendering and shadows](rendering-and-shadows.md): the shadow maps, GTAO and SSR that ray tracing replaces.
- API: [RayTracing](xref:Yeti.Graphics.RayTracing), [RayTracedShadows](xref:Yeti.Graphics.RayTracedShadows),
  [RayTracedAmbientOcclusion](xref:Yeti.Graphics.RayTracedAmbientOcclusion),
  [RayTracedReflections](xref:Yeti.Graphics.RayTracedReflections), [RayTracingStats](xref:Yeti.Graphics.RayTracingStats).
