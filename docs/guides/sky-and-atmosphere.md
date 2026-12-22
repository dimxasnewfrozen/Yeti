# Sky and atmosphere

This guide covers what surrounds a 3D scene and settles it into place: the sky behind it, fog and ambient light that match the sky, a time of day that moves the sun, volumetric fog with light shafts, ambient occlusion, and decals projected onto surfaces. With PBR lighting (the default since M22), the sky also lights the scene: see [image-based lighting](rendering-and-shadows.md#image-based-lighting). Everything here is client-side (`Yeti.Client`, namespace `Yeti.Graphics`), except `TimeOfDay` and its profile, which are headless (`Yeti.Core`, namespace `Yeti.Atmosphere`) so servers and gameplay code can use them.

The Sandbox3D sample shows each feature behind a flag: `--sky` (a procedural sky and a day cycle; hold T to speed time up), `--ssao` and `--decals` (shots leave scorch marks). The Showcase sample (`samples/Showcase`, SDL3) adds volumetric valley mist, god rays at sunrise and lantern halos (its panel's Fog row, `--fog off` to compare).

## The sky

Add a `Sky` component to a camera entity. The camera then draws the sky as its background, right after it clears and before anything else, so the sky replaces the clear colour.

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

static class SkySetup
{
    public static void Add(App app) => app.OnStartup(a =>
    {
        a.World.CreateEntity(new Transform3D(new Vector3(0, 2, 8)), new Camera3D(), new Sky());
        a.World.CreateEntity(
            new Transform3D(Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.6f, -0.5f, 0)),
            new DirectionalLight(new Color(255, 240, 220), 1f, castShadows: true));
    });
}
```

A sky has three modes (`Sky.Mode`):

| Mode | What it draws | Fields |
|---|---|---|
| `Procedural` (default) | A gradient from `Zenith` (straight up) through `Horizon` to `Ground` (below the horizon), with a sun disk and a scattering glow around the sun. | `HorizonCurve`, `SunDisk`, `SunSize` (degrees), `SunGlow` |
| `Panorama` | One equirectangular (2:1) image: PNG, JPG or HDR (`.hdr`). The top row is straight up and the centre column looks down -Z. | `Panorama` (a `Texture`) |
| `Cubemap` | Six square images, one per axis, in the OpenGL cube-map convention. | `Faces.PositiveX` ... `Faces.NegativeZ` (each a `Texture`) |

All modes take `Rotation` (degrees around +Y, for the image modes), `Exposure` and `Tint`. With post-processing on, the sky is HDR: an exposure above 1, or the bright sun disk, can bloom. A panorama or cubemap still loading shows the procedural sky meanwhile.

**The sun.** With `SunFromLight` (the default), the procedural sun sits where the shadow-casting `DirectionalLight` comes from (or the first directional light), in its colour, so the disk, its glow and the shadows agree. Turn it off to place the sun with `SunDirection` and `SunColor` instead.

Images are assets, so scenes save a sky with its textures by path. The editor edits a `Sky` like any component.

### Fog and ambient light from the sky

Two flags let the sky set `Lighting`:

- **`FogFromSky`** (on by default): the fog colour (`Lighting.Fog`) follows the sky's `Horizon`, so distant ground melts into the sky instead of into grey. Fog itself stays off until you set `Lighting.Fog`. For a panorama or cubemap, set `Horizon` to the image's horizon colour.
- **`FogBelowHorizon`** (on by default): with fog on, the sky below the horizon is the fog colour rather than `Ground` (or the image's lower half). Below the horizon the sky stands for ground infinitely far away, which fog covers completely, so a finite terrain seen from above, or the gaps between distant mountains, meets it without a darker band. Turn it off to keep a visible ground colour under the horizon.
- **`AmbientFromSky`** (off by default): hemispheric ambient light from the sky's colours at `AmbientIntensity`: light from above takes a blend of zenith and horizon, light from below takes `Ground`.

**Hemispheric ambient** is a `Lighting` setting of its own: `Lighting.GroundAmbient`. When it's set, surfaces facing up get `Lighting.Ambient`, surfaces facing down get `GroundAmbient`, and the ones between a blend. Left null (the default), ambient light is flat, as before. Surface shaders that include `yeti_lighting.glsl` get it automatically, and so do the built-in terrain and impostor shaders; the uniform is `ambientGround`.

Lighting is global, so if several cameras have a sky with these flags, the first one found wins. Set them on one camera's sky.

## Time of day

A `TimeOfDay` component holds one value, `Hours` (0..24). The client turns it into the sun light's direction, colour and intensity, the ambient light, the fog colour and the procedural sky's colours, using the curves in a `DayCycleProfile`.

```csharp
using Yeti;
using Yeti.Assets;
using Yeti.Atmosphere;

static class DayNight
{
    public static void Add(App app)
    {
        app.OnStartup(a =>
        {
            var data = a.Resources.Get<DataAssets>();
            var profile = data.LoadNow<DayCycleProfile>("daycycle.data.json");
            a.World.CreateEntity(new TimeOfDay(9f) { Profile = profile });
        });
        app.AddSystem(Phase.Update, new ClockSystem());
    }
}

/// <summary>The game's clock: one game hour per real minute. Pause it, skip it or fix it as you like.</summary>
sealed class ClockSystem : QuerySystem<TimeOfDay>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            foreach (ref var clock in chunk.Span1)
                clock.Hours = (clock.Hours + Delta / 60f) % 24f;
    }
}
```

**The cycle is yours.** The engine never advances `Hours`. How fast a day goes, whether it pauses in menus or cutscenes, whether a server owns the clock and replicates it: all of that is game code. The engine only shows what the value means. `TimeOfDay` is plain headless data, so a server can hold it and replicate it, and gameplay can read it (more monsters at night).

What it drives, each frame, late in `Update` (after your systems set the hour):

| Target | From the profile |
|---|---|
| The sun: `TimeOfDay.Sun`, or the first `DirectionalLight` | rotation from the sun's path, `SunColor`, `SunIntensity` |
| `Lighting.Ambient` and `Lighting.GroundAmbient` | `AmbientSky`, `AmbientGround`, `AmbientIntensity` |
| `Lighting.Fog`'s colour (when fog is on) | `SkyHorizon`, with `FogFromHorizon` |
| Every procedural `Sky` with `FollowTimeOfDay` | `SkyZenith`, `SkyHorizon`, `SkyGround` |

### The profile

A `DayCycleProfile` is a data asset (`.data.json`). An invalid `Profile` handle uses `DayCycleProfile.CreateDefault()`, a temperate day, which is also a good file to start from.

**The sun's path.** It rises at `SunriseHour` on the horizon towards `SunriseAzimuth` (degrees around +Y from +X towards -Z), peaks at `NoonElevation` degrees halfway to `SunsetHour`, sets opposite where it rose, and goes under the ground at night the same way. Day and night can be different lengths. It isn't an astronomical model: there's no latitude, season or moon. Sunlight fades out as the sun reaches the horizon, whatever the intensity curve says, so it never lights the scene from below.

**The curves.** Colours are `DayCycleGradient`s and numbers are `DayCycleCurve`s: keys at hours of the day, linearly interpolated, wrapping around midnight (the last key blends into the first).

```json
{
  "type": "yeti.day-cycle",
  "version": 1,
  "data": {
    "SunriseHour": 6,
    "SunsetHour": 18.5,
    "SunriseAzimuth": -30,
    "NoonElevation": 55,
    "SunColor": {"Keys": [{"Hour": 6, "Color": "#FF783CFF"}, {"Hour": 12, "Color": "#FFF6E6FF"}, {"Hour": 18.5, "Color": "#FF6E3CFF"}]},
    "SunIntensity": {"Keys": [{"Hour": 5.5, "Value": 0}, {"Hour": 12, "Value": 1.05}, {"Hour": 18.8, "Value": 0}]},
    "SkyZenith": {"Keys": [{"Hour": 0, "Color": "#080C1CFF"}, {"Hour": 12, "Color": "#4682DCFF"}]},
    "SkyHorizon": {"Keys": [{"Hour": 0, "Color": "#101628FF"}, {"Hour": 12, "Color": "#B9D2EBFF"}]},
    "SkyGround": {"Keys": [{"Hour": 0, "Color": "#0A0A0EFF"}, {"Hour": 12, "Color": "#605C54FF"}]},
    "AmbientSky": {"Keys": [{"Hour": 0, "Color": "#28325AFF"}, {"Hour": 12, "Color": "#BED2F0FF"}]},
    "AmbientGround": {"Keys": [{"Hour": 0, "Color": "#14141EFF"}, {"Hour": 12, "Color": "#6E645AFF"}]},
    "AmbientIntensity": {"Keys": [{"Hour": 0, "Value": 0.18}, {"Hour": 12, "Value": 0.45}]},
    "FogFromHorizon": true
  }
}
```

The maths is public, so shared code can use it without a client: `DayCycle.Evaluate(profile, hours)` returns a `DaylightState` (sun direction and elevation, every colour), `DayCycle.TowardsSun` gives the direction to the sun, and `DayCycle.LookRotation` aims a light.

> [!NOTE]
> With `Lighting.UseDefaultLight` on (the default), a scene with no light at all gets a default one. At night the sun's intensity reaches 0 and it stops counting as a light, so in a scene with no other light the default light comes on. Turn `UseDefaultLight` off in games with a day cycle.

## Volumetric fog

Distance fog (`Lighting.Fog`) tints surfaces by how far away they are. **Volumetric fog** fills the air itself: height fog that pools in valleys, wisps that drift with the wind, light shafts where the sun falls through trees and gaps (god rays), and glowing halos round lanterns. It runs on the **SDL3 backend** only, and it's **off by default**, because fog is your game's look to choose.

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

static class Mist
{
    public static void Add(App app) => app.OnStartup(a =>
    {
        a.Resources.Get<Lighting>().VolumetricFog = new VolumetricFog
        {
            Mode = VolumetricFogMode.Auto,   // SDL3, High and Ultra tiers
            Density = 0.03f,                 // per meter at and below BaseHeight
            HeightFalloff = 0.15f,           // thins above it
            BaseHeight = 0f,
            Anisotropy = 0.7f,               // strong forward scattering: bright towards the sun
        };

        // A thicker, faintly glowing patch over a swamp: a 30 x 4 x 30 m box.
        a.World.CreateEntity(
            new Transform3D(new Vector3(40, 1, -20), Quaternion.Identity, new Vector3(30, 4, 30)),
            new FogVolume { Density = 0.25f, Albedo = new Color(200, 220, 190), Emission = new Color(40, 60, 30) });
    });
}
```

**When it runs.** `VolumetricFog.Mode`:

| Mode | What |
|---|---|
| `Off` (default) | Never: surfaces keep the distance fog of `Lighting.Fog`, if any. |
| `Auto` | Where the device can (SDL3 on Vulkan, and on Metal GPUs with 3D storage writes) and the quality tier allows it (High and Ultra). Elsewhere, quietly the distance fog. |
| `On` | Wherever the device can, whatever the tier. On OpenGL 3.3, or a Metal GPU without 3D storage writes, it logs one warning and uses the distance fog. |

While it runs it replaces the distance fog for every lit surface, the sky and GPU particles; elsewhere `Lighting.Fog` stays the fallback, so set both if your game also ships on raylib or lower tiers. CPU particles, trails and the 2D world keep the distance fog. Probe and impostor bakes see no fog.

**How it works.** The camera's view, out to `Distance` (120 m), is cut into a grid of froxels: `TilesX` × `TilesY` screen tiles (160 × 90) by `Slices` (64) logarithmic depth slices from `FirstSliceDepth` (1 m). Three compute passes fill each froxel with fog, light it and integrate it front to back:

- **Density** (extinction per meter) at height y is `Density × exp(-HeightFalloff × max(y - BaseHeight, 0))`, times animated noise (`NoiseScale` 0.08 cells per meter, `NoiseStrength` 0.6, drifting with `Wind`, (0.6, 0, 0.25) m/s), plus every `FogVolume`. 0.02 removes about half the light over 35 m.
- **Light**: the directional lights through their cascaded shadows (the god rays; `Shadows` turns the shadowing off), the sky's ambient (its image-based light, or `Lighting.Ambient`), and, with [clustered lighting](rendering-and-shadows.md#clustered-lighting) active, the point and spot lights of each froxel's light cluster (the lantern halos). `DirectIntensity`, `LocalLightIntensity` and `AmbientIntensity` (1 each) scale them. A froxel scatters `Albedo` (white) of what it removes, with a Henyey-Greenstein phase of `Anisotropy` (0.6): positive scatters forward, so the fog glows when you look towards the sun.
- **Temporal**: on a camera with [temporal anti-aliasing](rendering-and-shadows.md#temporal-anti-aliasing-and-screen-space-reflections), each frame samples a jittered point in every froxel and blends it with last frame's volume (`TemporalBlend`, 0.9), which smooths noise, shadow edges and banding. Without TAA every frame stands alone.

**`FogVolume`** is a local patch on an entity with a `Transform3D`: the unit box (`Shape = FogVolumeShape.Box`, the default) or sphere (`Sphere`, diameter 1), scaled and turned by the transform. It adds `Density` (0.1) inside, softening towards its surface over `EdgeFalloff` (0.3 of its half-size), scatters with its own `Albedo`, and can glow by itself (`Emission` × `EmissionIntensity`). At most `VolumetricFog.MaxVolumes` (64) are used per frame, the nearest to the first camera; every froxel tests every volume, so keep them few. `default(FogVolume)` is disabled; use the constructor.

**Resolution and tiers.** `Resolution = Auto` (the default) builds the full grid on Ultra and half the tiles across and up on High (`QualityTier.VolumetricFogFullResolution`); `Half` and `Full` choose for themselves. The grid can go up to 256 per side and 4,194,304 froxels.

**Cost.** Three compute passes per 3D camera over every froxel (921,600 at the default full grid, 230,400 at half), and eight texel reads in every lit pixel. Memory: five RGBA16F volumes of the grid (7.4 MB each at the full default, a quarter at half), and 112 bytes per fog volume. Only the shadow-casting directional light's cascades shadow the fog; spot and point light shadows don't reach it. `RenderStats.FogViews` counts the cameras that drew it last frame (0 means the distance fog was used).

**macOS.** Some older Mac GPUs can't write 3D storage textures from compute. There `Auto` quietly falls back to the distance fog and `On` logs one warning, as on OpenGL.

## Ambient occlusion

Ambient occlusion darkens creases, corners and the ground where objects touch it. Turn it on in a camera's `PostProcess` with `AmbientOcclusion`, which is GTAO by default and runs on both backends:

```csharp
using Yeti.Graphics;

static class Occlusion
{
    public static PostProcess WithOcclusion() => new()
    {
        AmbientOcclusion = new AmbientOcclusion { Enabled = true, Radius = 0.8f, Intensity = 1.2f },
        ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },
    };
}
```

| Setting | Default | What |
|---|---|---|
| `Enabled` | false | Runs for 3D cameras; 2D cameras ignore it. |
| `Method` | `Gtao` | `Gtao` (ground-truth ambient occlusion) or `Ssao` (the older hemisphere kernel). |
| `Radius` | 0.6 | How far occluders count, in meters. |
| `Intensity` | 1 | How dark full occlusion gets (0..1; above 1 exaggerates). |
| `HalfResolution` | true | Computes at half width and height, a quarter of the pixels. |
| `Blur` | true | A depth-aware (bilateral) blur that removes the noise pattern without bleeding across silhouettes. |
| `BlurSharpness` | 40 | How strongly a depth difference stops the blur: higher keeps silhouettes crisper, lower smooths more. |
| `Slices`, `Steps` | 2, 4 | GTAO: search directions per pixel (1..4, each searching both ways) and depth samples per direction and side (1..16). |
| `FalloffStart` | 0.4 | GTAO: where an occluder's weight starts to fade, as a fraction of `Radius`. |
| `MaxScreenRadius` | 0.1 | GTAO: the largest search radius, as a fraction of the viewport height, so close-ups stay cheap. |
| `Samples`, `Bias` | 16, 0.025 | SSAO: kernel samples per pixel (4..64), and a depth offset in meters against self-occlusion on flat surfaces. |
| `TemporalFrames` | 8 | The most frames the occlusion averages on a camera with motion vectors (see below). 1 turns the history off; above 64 counts as 64; 0 or less uses 8. |

**How it works.** After the scene is drawn, a full-screen pass rebuilds each pixel's position from the depth buffer and its normal from the depth's slope. **GTAO** searches the depth in a few directions around the pixel for the horizon and integrates the open sky between the horizons analytically: fewer samples than SSAO, steadier, and closer to the true occlusion. **SSAO** tests a hemisphere of samples (turned by a 4×4 noise tile) against the depth. Either way a horizontal and a vertical blur follow, and the result multiplies the image before bloom and tone mapping. On a camera with temporal anti-aliasing it multiplies the frame before the resolve, so the edges it draws are anti-aliased too.

**Stable over time.** Both methods use a fixed per-pixel noise and only this frame's depth, so on thin moving geometry (grass blades in the wind, a slow pan, the sub-pixel jitter of temporal anti-aliasing) the occlusion would change from frame to frame and flicker. On a camera that draws motion vectors, that is one with `TemporalAntiAliasing` or `ScreenSpaceReflections` on (SDL3 and native Vulkan), one more pass blends each frame's blurred occlusion with the camera's history, averaging up to `TemporalFrames` frames. The history is reprojected along the motion vectors. It is kept only where its stored depth matches the surface (a disocclusion starts again), and it restarts after a camera cut, a resize or a frame without occlusion. On edges that the jitter moves across, it is clamped to this frame's neighbourhood so that stale occlusion can't trail behind moving objects. In the Showcase's meadow, this took the pixels that change visibly between two still frames from about 3 % to under 0.1 %, at about 0.03 ms (1600×900, RTX 4060 Laptop). Longer histories are steadier and slower to follow a moving occluder; set `TemporalFrames = 1` to opt out. Without motion vectors (GL, or TAA and SSR off) the occlusion keeps no history, as before. [Ray-traced occlusion](ray-tracing.md) keeps its own.

**The older `Ssao` field (deprecated).** `PostProcess.Ssao` (an `Ssao` struct, the same SSAO) is marked `[Obsolete]`. It still works, so existing scenes don't change, but it runs only while `AmbientOcclusion` is off and will be removed in a later release. Port it to `AmbientOcclusion` with `Method = AmbientOcclusionMethod.Ssao`, and set the radius explicitly, because the old default was 0.5 m and the new one is 0.6 m:

```csharp
using Yeti.Graphics;

static class OlderSsao
{
    // Was: post.Ssao = new Ssao { Enabled = true };
    public static AmbientOcclusion Ported() => new()
    {
        Enabled = true,
        Method = AmbientOcclusionMethod.Ssao,
        Radius = 0.5f, // the old Ssao default; the other defaults (intensity, samples, bias, blur) are the same
    };
}
```

**Quality tiers.** `QualityTier.Gtao` and `QualityTier.Ssao` cap each method: the default Low tier turns both off, and Medium allows GTAO but not SSAO.

**One limit to know.** Yeti's renderer is forward, with no depth pre-pass, so the occlusion darkens the finished image, direct sunlight included, rather than only the ambient light. Keep `Intensity` moderate on sunlit scenes. It fades out under fog and where the depth buffer can no longer resolve `Radius`.

**Cost.** The cost scales with pixels × samples. Measured in Sandbox3D on the development machine as the difference in average frame time (Release, `--bench`): at 1600×900 the default SSAO (half resolution, 16 samples) cost under 0.3 ms, within the run-to-run noise, and full resolution about 0.1–0.5 ms. To measure GTAO in your own scene, use the [frame-time probe](rendering-and-shadows.md#measuring-what-a-feature-costs); the Showcase's Measure row has it as `ao`.

Debug lines drawn with `Draw` (such as `Draw.Grid`) write depth too, so they pick up a little occlusion where they lie on a surface.

## Decals

A decal projects a texture down a box onto whatever lies inside it: scorch marks, footprints, blood, graffiti, road markings. Decals are lit like the surface they land on, shadows included.

There are two ways to make one.

**A `Decal` component** on an entity, for decals you place in a level. The box is a unit cube scaled by the entity's transform: X and Z are the image's width and height, and the projection runs down the entity's local -Y, as deep as its Y scale. Scenes save it, and the editor edits it.

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

static class Markings
{
    public static Entity Place(World world, Texture arrow) => world.CreateEntity(
        new Transform3D(new Vector3(4, 0, 2), Quaternion.Identity, new Vector3(2f, 1f, 2f)),   // 2 x 2 m, 1 m deep
        new Decal(arrow) { Tint = new Color(255, 220, 120) });
}
```

**The `Decals` pool**, for many short-lived ones. `Spawn` takes a position on a surface and its normal (usually a raycast hit), and returns a handle. Nothing is allocated: when the pool is full, the oldest decal is recycled.

```csharp
using System;
using System.Numerics;
using Yeti.Graphics;

static class Impacts
{
    public static DecalHandle Scorch(Decals decals, Texture scorch, Vector3 point, Vector3 normal, Random random) =>
        decals.Spawn(new DecalSpawn(point, normal, scorch)
        {
            Size = new Vector2(1.2f),
            Depth = 0.6f,
            Rotation = random.NextSingle() * MathF.Tau,
            Lifetime = 20f,   // seconds of game time; 0 keeps it until it's removed or recycled
            FadeOut = 4f,
        });
}
```

`DecalSpawn` also has `NormalMap`, `Tint`, `Opacity`, `Layer` (which cameras show it, against `Camera3D.LayerMask`) and the angle fade. `Remove(handle)`, `IsAlive(handle)`, `Clear()` and `Count` manage the pool. `Capacity` (256 by default) sets its size; changing it clears the pool.

**Angle fade.** A decal projected onto a surface that is steep to it smears. `AngleFadeStart` and `AngleFadeEnd` (60° and 80° by default, measured from facing the decal head-on) fade it out over that range, and it never shows on back faces.

**Who receives decals.** `Decals.ReceiverLayers` is a mask of render layers (`DrawOrder.Layer`, `Terrain.RenderLayer`, `ScatterRenderer.Layer`): only renderables on those layers get decals. All layers do by default, [terrains](terrain.md) included. Put characters on a layer of their own and leave it out, and scorch marks stay on the ground, not on the hero.

**How it draws.** There is no G-buffer to write into, so decals are forward, depth-reconstruction decals:

1. The opaque renderables on receiver layers draw first.
2. The depth buffer is copied, and each visible decal's box is drawn. Every pixel inside it is turned back into a world position from the copied depth, projected into the box to find its image coordinates, and lit with the scene's lights. The surface normal comes from the depth's slope, bent by the decal's normal map if it has one.
3. The opaque renderables that don't receive decals draw over them, then the transparent ones.

**Cost.** One draw call per visible decal, plus one depth copy per camera that shows any. Sandbox3D's seven decals, seen by the main camera and the minimap, added about 0.2–0.4 ms a frame (Release, 1600×900). The depth has to be a texture, so while any decal exists, a window camera without post-processing renders through the post-processing buffer instead (one extra full-screen copy, every effect off, so it looks the same). `Decals.WindowCamerasUsePostBuffer` (on by default) turns that off: such cameras then draw straight to the window and show no decals.

## See also

- [Rendering and shadows](rendering-and-shadows.md): lights, PBR and image-based lighting, shadows, post-processing and the texture units.
- [GPU particles and foliage](gpu-effects.md#what-runs-where): which backend runs volumetric fog and the other M22 features.
- [World streaming and scale](world-streaming.md): fog and culling for large worlds.
- [Terrain](terrain.md) and [Large scenes](large-scenes.md): the ground and the forests these effects settle into place. Sandbox3D's `--terrain --forest --sky --ssao --decals` shows them together.
- [Scripts and data assets](scripts-and-data-assets.md): data asset files.
- API: [Sky](xref:Yeti.Graphics.Sky), [TimeOfDay](xref:Yeti.Atmosphere.TimeOfDay), [DayCycleProfile](xref:Yeti.Atmosphere.DayCycleProfile), [VolumetricFog](xref:Yeti.Graphics.VolumetricFog), [FogVolume](xref:Yeti.Graphics.FogVolume), [AmbientOcclusion](xref:Yeti.Graphics.AmbientOcclusion), [Ssao](xref:Yeti.Graphics.Ssao), [Decals](xref:Yeti.Graphics.Decals), [Decal](xref:Yeti.Graphics.Decal).
