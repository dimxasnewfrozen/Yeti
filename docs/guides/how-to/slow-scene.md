# Find out why a scene is slow

**You'll have:** the name of what costs the most time, a number for it, and the setting that changes it.

Guessing wastes time. Measure first, change one thing, and measure again.

## 1. Read the overlay

Run a Debug build of the game and press **F1**. It shows the frame time, draw calls, instanced draws and shadow tiles. 16.7 ms is 60 frames a second.

Before you trust a number:

- **V-sync hides everything.** With it on, the frame time never drops below the monitor's. Set `VSync = false` in `WindowConfig` while you measure.
- **Judge the Release build.** `dotnet run -c Release --project MyGame.Client`. Debug code can be several times slower.
- **Close other GPU programs.** A laptop GPU also slows down when it's hot, or on battery.

## 2. Find the costly part

In the editor (F2 in the game, or YetiEditor) open **Window > Profiler**, tick **Profile**, **GPU timings** and **Sort by average**, then press Play. Compare the two groups:

| You see | The limit is | Look at |
|---|---|---|
| A system near the top of the table | Your code or a big simulation | [step 3](#3-if-its-the-cpu) |
| "Render passes (CPU)" high | Too many draws | [step 4](#4-if-its-the-gpu), instancing and distances |
| "Render passes (GPU)" close to the frame time | The picture | [step 4](#4-if-its-the-gpu) |
| Single spikes in the graph | Loading, or garbage | Loads during play; `new`, LINQ and strings in systems |

On SDL3 there are no GPU times. If the CPU rows add up to much less than the frame, it's the GPU.

## 3. If it's the CPU

- Give your own work a name in the table with a profiler scope ([example](../editor.md#the-profiler)).
- Press **Capture** and open the file in `ui.perfetto.dev` to see one frame laid out in time.
- Thousands of scripts? Write a [system](../ecs-basics.md#scripts-or-systems) instead.
- Thousands of static bodies? Use [scatter colliders](../large-scenes.md#collision-and-navigation), which exist only near the player.

## 4. If it's the GPU

Try these in order. The first ones cost the least quality.

| Change | Helps when |
|---|---|
| `RenderScale` 0.77 or 0.67 on `TemporalAntiAliasing` ([upscaling](../post-processing.md#temporal-upscaling)) | Almost always: fewer pixels to shade |
| Fewer `Cascades`, a shorter `Distance` in [shadow settings](../rendering-and-shadows.md#shadow-settings) | "shadow tiles" is high |
| `CastShadows` off on small lights. A point light's shadow is six passes | Several shadowed lights |
| [Level of detail](../large-scenes.md#level-of-detail), `DrawDistance` and `ShadowDistance` | Many objects, far away |
| Lower foliage `Density` and distance | Grass fills the screen |
| Volumetric fog, ambient occlusion or contact shadows off | Their pass is near the top |
| `MeshletRendering`, [variable-rate shading](../rendering-performance.md#variable-rate-shading) | Last, and only if the numbers improve |

Players have different machines, so put your choices in [quality tiers](../settings-and-rebinding.md#quality-tiers).

## 5. Prove it

The profiler can't always say what one feature costs. A probe can: it turns the feature off and on several times and compares. Create `MyGame.Client/CostProbe.cs`:

```csharp
using Yeti;
using Yeti.Graphics;
using Yeti.Input;

namespace MyGame;

/// <summary>F8 measures what the main camera's ambient occlusion costs, by turning it off and on. Add it in Program.cs.</summary>
public sealed class CostProbePlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddPlugin(new FrameTimeProbePlugin());
        app.AddSystem(Phase.Update, new CostProbeSystem(app.Resources.Get<InputActions>().Button("measure").Bind(Key.F8)));
    }
}

public sealed class CostProbeSystem(InputAction measure) : QuerySystem<PostProcess>
{
    private FrameTimeProbe? _probe;

    protected override void OnUpdate()
    {
        if (_probe is { Stage: FrameTimeProbeStage.Done })
        {
            Console.WriteLine(_probe.Result); // "ambient occlusion: GPU time +0.31 ms (...)"
            _probe = null;
        }
        if (!measure.WasPressed || _probe != null || Query.Count == 0) return;
        Entity camera = default;
        foreach (var chunk in Query.Chunks) camera = chunk.Entities[0];
        _probe = new FrameTimeProbe("ambient occlusion",
            isOn: () => camera.Get<PostProcess>().AmbientOcclusion.Enabled,
            setOn: on => camera.Get<PostProcess>().AmbientOcclusion.Enabled = on)
        {
            Passes = ["ambient occlusion*"], // its GPU passes, on native Vulkan; elsewhere it compares frame times
        };
        Resources.Get<FrameTimeProbes>().Start(_probe);
    }
}
```

In `Program.cs`:

```csharp
.AddPlugin<CostProbePlugin>()
```

Stand still, press F8 and wait about ten seconds. The camera needs a `PostProcess` with ambient occlusion on. For another feature, change the name, the two lambdas and the pass names ([the list](../rendering-performance.md#measuring-what-a-feature-costs)).

## Common mistakes

- **Changing three things at once.** You won't know which one helped.
- **Trusting a tiny difference.** The result has a spread: a change smaller than twice the spread is noise.
- **Measuring an empty corner.** Measure the heaviest view of the level.

Reference: [Measuring rendering cost](../rendering-performance.md) and [the profiler](../editor.md#the-profiler).
