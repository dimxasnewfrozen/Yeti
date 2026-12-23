# Post-processing

A `PostProcess` component on a camera turns on full-screen effects: anti-aliasing, reflections, ambient occlusion, depth of field, bloom, exposure, tone mapping, colour grading and your own screen shaders. The code goes in your **client** project; the component saves in scenes and edits in the Inspector.

Add a `PostProcess` component to a camera entity (2D or 3D). The camera then renders into an HDR buffer, and these run as full-screen passes, roughly in this order:

| Part | Cameras | Backends | What |
|---|---|---|---|
| `TemporalAntiAliasing` | 3D | Vulkan, SDL3 | Anti-aliasing from jittered frames blended over time ([below](#temporal-anti-aliasing-and-screen-space-reflections)). |
| `ScreenSpaceReflections` | 3D, PBR | Vulkan, SDL3 | Mirror reflections traced through the depth buffer. |
| `AmbientOcclusion` | 3D | all | GTAO (the default) or SSAO: darkens creases and contact points ([Sky and atmosphere](sky-and-atmosphere.md#ambient-occlusion)). |
| `DepthOfField` | 3D | all | Bokeh blur away from a focus distance. |
| `Bloom` | any | all | Glow around bright pixels (`Threshold`, `Intensity`, `Radius`, `SoftKnee`, `EnergyConserving`, `LensDirt`). |
| `AutoExposure` | any | all | Eye adaptation towards middle grey. |
| `ToneMapping` | any | all | `None`, `Reinhard`, `Aces`, `AcesFitted` or `AgX`, with an `Exposure`. |
| `ColorGrading` | any | all | Contrast, saturation, brightness, tint and vignette. |
| `Effects` | any | all | Your own screen shaders, in order, after the built-in ones. |

**One look for every camera.** Instead of repeating the component on each camera, give the scene one: **Window > Lighting > Post-processing > Add Post-processing**. Every 3D camera without a `PostProcess` of its own uses it, and so does the editor's view, so you see it while you work. A camera opts out with its own `PostProcess`, `Enabled` off. 2D cameras join in only with `SceneLook.PostProcess2DCameras`, because post-processing makes a camera's viewport opaque.

Each part has an `Enabled` flag (the tone mapper's is its `Mode`), and with nothing enabled it costs nothing. Every part starts disabled. Everything, effects included, is saved in scenes and edited in the Inspector.

**Linear light.** For 3D cameras with PBR lighting, the post stack works on linear HDR light: the scene is decoded at the start and encoded for the display after the tone curve. With Classic lighting and on 2D cameras the curve is applied to display values.

A typical modern setup for an outdoor 3D camera:

```csharp
a.World.CreateEntity(new Transform3D(new Vector3(0, 3, 8)), new Camera3D(), new Sky(), new PostProcess
{
    AmbientOcclusion = new AmbientOcclusion { Enabled = true },                          // GTAO
    AutoExposure = new AutoExposure { Enabled = true, Metering = MeteringMode.CentreWeighted },
    Bloom = new Bloom { Enabled = true, EnergyConserving = true, Threshold = 0f, Intensity = 0.04f },
    ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },
    TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true },                  // Vulkan and SDL3
});
```

## Ambient occlusion

`AmbientOcclusion` is GTAO by default (ground-truth ambient occlusion: a few horizon searches around each pixel, steadier and more accurate than SSAO); `Method = AmbientOcclusionMethod.Ssao` gives the older hemisphere kernel. Both run at half resolution with a depth-aware blur by default. [Sky and atmosphere](sky-and-atmosphere.md#ambient-occlusion) has the settings. The older `PostProcess.Ssao` field is deprecated: it still works for existing scenes, but runs only while `AmbientOcclusion` is off; port it to `AmbientOcclusion` with `Method = AmbientOcclusionMethod.Ssao`.

## Auto-exposure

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

On native Vulkan and SDL3, from the High tier up (`QualityTier.ExposureHistogram`), a compute pass builds a 256-bin histogram and applies the percentages, so a lamp or a black corner doesn't move the exposure. On raylib and at lower tiers, fragment passes average the log luminance of every pixel. The two agree on even scenes. The adapted value stays on the GPU, one per camera; the first metered frame snaps to the scene.

## Tone mapping and bloom

- **`ToneMapper.AgX`** rolls very bright, saturated light smoothly to white without hue shifts: the best match for HDR scenes with auto-exposure. **`AcesFitted`** is Stephen Hill's fit of the ACES reference transforms, with truer hues than the older one-curve `Aces`. The default stays `None`, and `Reinhard` and `Aces` are unchanged.
- **`Bloom.EnergyConserving`**: off (the default) adds the glow on top, scaled by `Intensity`, as before. On, the image blends towards its blurred copy by `Intensity` (a fraction, typically 0.02..0.1), so no light is created; pair it with `Threshold = 0` and auto-exposure.
- **`Bloom.LensDirt`** is an optional texture (smudges, black where clean) stretched over the viewport that lights up where the glow is bright, scaled by `LensDirtIntensity` (1).

## Depth of field

`DepthOfField` blurs what is away from the focus distance into round bokeh, gathered at half resolution. A thin lens of diameter `Aperture` (0.1 m; a real 50 mm f/2 lens is 0.025) focused at `FocusDistance` (10 m) blurs a point at distance z by `Aperture × |1/focus - 1/z|`; points within `FocusRange` (1 m) of the focus stay sharp, and the radius is capped at `MaxBlur` (0.012 of the viewport height; the cost grows with its square). `AutoFocus` focuses on whatever is at the centre of the view. It's an artistic choice, and only the Ultra quality tier allows it among the default tiers (`QualityTier.DepthOfField`).

## Temporal anti-aliasing and screen-space reflections

Both are per camera and need **native Vulkan or SDL3**. On raylib a camera that enables one logs one warning and keeps going without it.

**`TemporalAntiAliasing`** shifts the projection by a sub-pixel offset each frame (a Halton sequence) and blends the frame with the history of the frames before it, reprojected with the camera's motion and the motion vectors the surfaces write. Edges, thin grass and specular sparkle settle into a stable image, and a sharpening pass restores the detail the blend softens. It runs first in the post stack, in linear light. The camera's ambient occlusion darkens the frame as the resolve reads it, so the edges the occlusion draws are anti-aliased with the surfaces (auto-exposure meters the scene without it). The defaults are tuned (`JitterSamples` 8, `FeedbackMin`/`FeedbackMax` 0.82/0.95, `VarianceClip` 1, `MotionRejection` 16 px, `Sharpness` 0.75, `MipBias` -1); the quality tier allows it from Medium up.

**Keeping it crisp.** Four things stop the blend of frames from softening the image:

- The history is read with a **Catmull-Rom** filter (five bilinear taps), not one bilinear tap, which would blur it a little more every frame the camera moves. The clipping removes its overshoot.
- **`MipBias`** (-1 level by default, 0 turns it off) makes textures sample finer mip levels while TAA runs; the jitter averages their extra detail instead of letting it shimmer. It applies to mipmapped, tiling textures (materials with mips, terrain layers, imported models: the samplers anisotropic filtering reaches), from the frame after TAA turns on until the frame after it turns off, and with several TAA cameras the most negative wins. A camera rendering below its output size (temporal upscaling) adds log2(render / output) to it. Textures without mips can't take it: load tiling photo textures with `TextureFilter.Trilinear` ([Textures](textures-and-import.md#anisotropic-filtering)).
- A **shorter history** (`FeedbackMax` 0.95) keeps detail under motion; the variance clipping keeps still grass as calm as before.
- **`Sharpness`** is AMD's contrast-adaptive sharpening on the 3x3 neighbourhood: strongest on low-contrast detail, none on edges at full contrast, so it adds no halos. 0 turns it off, 1 is the most.

### Temporal upscaling

**`TemporalAntiAliasing.RenderScale`** renders a TAA camera's 3D scene at a fraction of its output's width and height and lets the resolve rebuild the output from the jittered frames: Yeti's own temporal upscaler (TAAU; no FSR or DLSS). 1 is native; 0, the default, follows `RenderQuality.RenderScale`, which a quality tier (`QualityTier.RenderScale`) or the player (`GraphicsSettings.RenderScale`) sets and which is 1 unless someone picks another. The presets are `QualityScale` 0.77, `BalancedScale` 0.67 and `PerformanceScale` 0.5; the smallest is 0.25. raylib has no TAA, so it renders at the output size.

```csharp
// The game's choice for one camera...
post.TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true, RenderScale = TemporalAntiAliasing.BalancedScale };
// ...or for every TAA camera that leaves it at 0: a tier's default, or the player's setting.
tiers.Tiers[0] = tiers.Tiers[0] with { RenderScale = TemporalAntiAliasing.PerformanceScale };
graphics.Value.RenderScale = 0.77f;   // Settings<GraphicsSettings>; then graphics.Save() (applied at the next frame)
```

Set the scale, don't animate it: every new size allocates the camera's buffers again and restarts its history, so it isn't meant for dynamic resolution that changes every frame.

Which size each pass runs at:

| Render size (the scene and what reads it) | Output size (TAA's output and after) |
|---|---|
| The camera's scene, depth, motion vectors and surface G-buffer; decals; contact-shadow depth; the shading-rate image; Hi-Z and meshlet occlusion; foliage blade widening (render pixels); `BeforePostProcess` hooks; ambient occlusion (GTAO, SSAO, ray traced) and its history; reflections (SSR, ray traced). Volumetric fog and the light clusters are resolution-free. | TAA's history, resolve and sharpening; auto-exposure; depth of field; bloom; the composite (tone mapping); user effects; `AfterPostProcess` hooks; all 2D, text and UI. LOD selection keeps using the output's pixels. |

`YETI_DEBUG_RENDER_SCALE=0.67` sets the quality's scale for any game without changing it (cameras with their own `RenderScale` keep theirs), to measure.

Measured in Wildwood on an RTX 4060 Laptop (native Vulkan, 1600x900). Sharpness is the frame's mean gradient, compared with native:

| Scale (render size) | Sharpness | GPU ms |
|---|---|---|
| 1 (1600x900) | 100 % | 11.33 |
| 0.77 (1232x693) | 91 % | 9.85 |
| 0.67 (1072x603) | 84 % | 9.15 |
| 0.5 (800x450) | 77 % | 7.97 |

A still image keeps most of its detail; fine, moving grass is softer, and foliage close to a moving camera smears a little.

**MSAA doesn't apply to post-processed cameras.** A camera with a `PostProcess` draws into a single-sampled HDR buffer, so the window's MSAA doesn't reach it. With TAA on, the camera's anti-aliasing is TAA alone; without it, none.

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

## Screen shaders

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

## `PostEffect` is a struct: mind the copies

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

## See also

- [Rendering and shadows](rendering-and-shadows.md), [Sky and atmosphere](sky-and-atmosphere.md) (ambient occlusion settings, volumetric fog).
- [Measuring rendering cost](rendering-performance.md) and the [quality tiers](settings-and-rebinding.md#quality-tiers) that cap these effects.
- API: [PostProcess](xref:Yeti.Graphics.PostProcess), [AmbientOcclusion](xref:Yeti.Graphics.AmbientOcclusion), [AutoExposure](xref:Yeti.Graphics.AutoExposure), [DepthOfField](xref:Yeti.Graphics.DepthOfField), [TemporalAntiAliasing](xref:Yeti.Graphics.TemporalAntiAliasing), [ScreenSpaceReflections](xref:Yeti.Graphics.ScreenSpaceReflections), [MotionVectors](xref:Yeti.Graphics.MotionVectors), [PostEffect](xref:Yeti.Graphics.PostEffect).
