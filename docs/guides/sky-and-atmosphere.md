# Sky and atmosphere

This guide covers what surrounds a 3D scene and settles it into place: the sky behind it, fog and ambient light that match the sky, a time of day that moves the sun, screen-space ambient occlusion, and decals projected onto surfaces. Everything here is client-side (`Yeti.Client`, namespace `Yeti.Graphics`), except `TimeOfDay` and its profile, which are headless (`Yeti.Core`, namespace `Yeti.Atmosphere`) so servers and gameplay code can use them.

The Sandbox3D sample shows each feature behind a flag: `--sky` (a procedural sky and a day cycle; hold T to speed time up), `--ssao` and `--decals` (shots leave scorch marks).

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

## Ambient occlusion (SSAO)

Screen-space ambient occlusion darkens creases, corners and the ground where objects touch it. Turn it on in a camera's `PostProcess`:

```csharp
using Yeti.Graphics;

static class Occlusion
{
    public static PostProcess WithSsao() => new()
    {
        Ssao = new Ssao { Enabled = true, Radius = 0.8f, Intensity = 1.2f },
        ToneMapping = new ToneMapping { Mode = ToneMapper.Aces },
    };
}
```

| Setting | Default | What |
|---|---|---|
| `Enabled` | false | Runs for 3D cameras; 2D cameras ignore it. |
| `Radius` | 0.5 | How far occluders count, in meters. |
| `Intensity` | 1 | How dark full occlusion gets (0..1; above 1 exaggerates). |
| `Samples` | 16 | Kernel samples per pixel, 4..64. |
| `Bias` | 0.025 | A depth offset, in meters, against self-occlusion on flat surfaces. |
| `HalfResolution` | true | Computes at half width and height, a quarter of the pixels. |
| `Blur` | true | A depth-aware (bilateral) blur that removes the noise pattern without bleeding across silhouettes. |
| `BlurSharpness` | 40 | How strongly a depth difference stops the blur: higher keeps silhouettes crisper, lower smooths more. |

**How it works.** After the scene is drawn, a full-screen pass rebuilds each pixel's position from the depth buffer and its normal from the depth's slope, then tests a hemisphere of samples (turned by a 4×4 noise tile) against the depth. A horizontal and a vertical blur follow. The result multiplies the image before bloom and tone mapping.

**One limit to know.** Yeti's renderer is forward, with no depth pre-pass, so the occlusion darkens the finished image, direct sunlight included, rather than only the ambient light. Keep `Intensity` moderate on sunlit scenes.

**Cost.** Measured in Sandbox3D on the development machine as the difference in average frame time (Release, `--bench`): at 1600×900 the default (half resolution, 16 samples) cost under 0.3 ms, within the run-to-run noise, and full resolution about 0.1–0.5 ms; a Debug build at 1920×1080 showed about 0.5 ms at half resolution and 1 ms at full. There are no GPU timers, so these are rough. The cost scales with pixels × samples.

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

- [Rendering and shadows](rendering-and-shadows.md): lights, shadows, post-processing and the texture units.
- [World streaming and scale](world-streaming.md): fog and culling for large worlds.
- [Terrain](terrain.md) and [Large scenes](large-scenes.md): the ground and the forests these effects settle into place. Sandbox3D's `--terrain --forest --sky --ssao --decals` shows them together.
- [Scripts and data assets](scripts-and-data-assets.md): data asset files.
- API: [Sky](xref:Yeti.Graphics.Sky), [TimeOfDay](xref:Yeti.Atmosphere.TimeOfDay), [DayCycleProfile](xref:Yeti.Atmosphere.DayCycleProfile), [Ssao](xref:Yeti.Graphics.Ssao), [Decals](xref:Yeti.Graphics.Decals), [Decal](xref:Yeti.Graphics.Decal).
