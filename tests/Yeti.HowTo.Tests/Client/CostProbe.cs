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
