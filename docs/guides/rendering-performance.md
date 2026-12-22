# Measuring rendering cost

How to find out what a rendering feature costs on your machine, and variable-rate shading, which trades detail for time. Start with [Find out why a scene is slow](how-to/slow-scene.md) if you don't know yet where the time goes: it uses the stats overlay and the profiler, which need no code.

## Measuring what a feature costs

On native Vulkan and raylib the profiler times the shadow, scene and post-processing passes on the GPU (`GPU.Shadows`, `GPU.Scene`, `GPU.PostProcess`). The native backend also times every pass of its render graph: set `YETI_DEBUG_FRAME_GRAPH=N` to log frame N's passes with their GPU times and their sum. Each timed pass takes two timestamps, and `WindowConfig.GpuTimestampsPerFrame` (default 512) caps a frame's; past it, later passes go untimed and the log says so once ([Choosing a backend](backends.md#settings)).

To read those pass times in a game (a debug panel, a profiler overlay), add `GpuPassTimingsPlugin` after `ClientPlugin`. Its `GpuPassTimings` resource keeps the last 31 completed frames (`WindowFrames`) and answers by pass name. A name ending in `*` matches every pass starting with the text before it, and passes that run more than once in a frame (one per camera) are summed:

```csharp
app.AddPlugin(new GpuPassTimingsPlugin());   // after ClientPlugin

var timings = app.Resources.Get<GpuPassTimings>();
if (timings.Supported)                                    // native Vulkan
{
    var fog = timings.Median(["fog *"]);                  // rolling median, ms; NaN when the passes didn't run
    var frame = timings.FrameMilliseconds;                // every timed pass: the "GPU frame"
}
```

The engine's pass names: `camera` (a camera's scene pass: the lit draws, grass, the particles' draw), `shadow atlas`, `light clusters`, `fog inject`/`fog scatter`/`fog integrate`, `ambient occlusion` (with `ambient occlusion blur` and `ambient occlusion history`), `ssr hi-z N`, `ssr trace`, `temporal anti-aliasing`, `bloom`, `depth of field`, `exposure histogram`/`exposure adapt`, `post composite`, `post effect`, `particles ...`, `foliage ...`, `meshlet ...`, `ray tracing: ...` and `variable rate shading: rate image`. `YETI_DEBUG_GPU_PASSES=N` logs every name a scene uses with its median over N frames. A cost that sits inside another pass (ray-traced shadows and GI's lookups inside `camera`, say) can't be timed by name; measure it with the probe below.

SDL's GPU API has **no timestamp queries**, so on SDL3 the profiler shows "GPU n/a", a pass can't be timed by itself, and `GpuPassTimings.Supported` is false. What you can measure there is the whole frame: `FrameTimeProbe` switches one feature off and on over alternating windows of frames and reports the median difference, the **frame time delta**. It's the feature's cost to the frame, CPU and GPU together, not a GPU time, and it works on every backend.

**GPU-time mode** (native Vulkan): give the probe the passes the feature owns (`Passes`), and `FrameTimeProbes` sums their GPU time in each completed frame instead of reading the frame clock. The result is labelled **"GPU time"** (`Result.Mode` is `FrameTimeProbeMode.GpuTime`) and is free of the CPU's noise and of every other pass. For a feature that replaces a fallback, name the fallback's passes too, so the result is the feature's cost against it; for one whose cost sits inside the camera pass, name `camera`. Without pass timings the same probe quietly measures the frame time delta, and `FrameTimeProbeSettings.PreferGpuTime = false` asks for that everywhere.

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

**Cost.** The rate image took 0.09 ms at 1600×900 on an RTX 4060 Laptop, and in a misty test scene the scene pass got
0.7 ms faster (12.2 to 11.5 ms). The gain grows with what the fragment shaders cost and how much of the picture is flat
or fogged; on a cheap scene the rate image can cost more than it saves, so measure it.

**Seeing it.** `YETI_DEBUG_VRS_VIEW=1` tints each tile of each camera by its rate: clear 1×1, blue 2×1 or 1×2, green
2×2, yellow 4×2 or 2×4, red 4×4. `YETI_DEBUG_VRS=1` (or `0`) turns it on (or off) at startup, for A/B measurements of a
game that leaves it alone. Wildwood has `--vrs on`, a panel switch and `--measure vrs`.

**Limits.** Native Vulkan only; SDL3, raylib and GPUs without the extension shade every pixel (with one log line when
it was asked for). Only 3D cameras drawn off-screen (with a `PostProcess` or a render target) get a rate image; a camera
drawn straight on the window shades every pixel. The first frame after a camera starts or resizes
has no history, so only the screen edges and your source apply. Alpha-tested surfaces cut out per coarse fragment, so
grass edges in a 2×2 tile are 2×2 (the contrast test keeps most grass at full rate). On NVIDIA's 560 drivers a rate image
works only on passes with a depth attachment, which every camera pass has.

## See also

- [The editor's profiler](editor.md#the-profiler), [Quality tiers](settings-and-rebinding.md#quality-tiers) and [Large scenes](large-scenes.md).
- API: [GpuPassTimings](xref:Yeti.Graphics.GpuPassTimings), [FrameTimeProbe](xref:Yeti.Graphics.FrameTimeProbe), [VariableRateShading](xref:Yeti.Graphics.VariableRateShading), [RenderStats](xref:Yeti.Graphics.RenderStats).
