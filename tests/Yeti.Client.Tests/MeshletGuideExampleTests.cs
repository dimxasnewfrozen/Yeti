using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// The M23 A7 example from docs/guides/large-scenes.md (GPU-driven meshlets), compiled so the guide stays correct and
/// run headlessly (null backend: the classic path, no meshlet draws).
/// </summary>
public class MeshletGuideExampleTests
{
    [Fact]
    public void Large_scenes_guide_meshlet_example_runs()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        // large-scenes.md: settings inserted before ClientPlugin are the ones it uses.
        app.Resources.Insert(new MeshletRendering { MinTriangles = 512, ConeCulling = true });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 320, Height = 180, Backend = new NullBackend() }));

        var meshlets = app.Resources.Get<MeshletRendering>();
        Assert.Equal(512, meshlets.MinTriangles);
        meshlets.Mode = MeshletRenderingMode.Off;
        var stats = app.Resources.Get<RenderStats>();
        var line = $"{stats.MeshletDraws} meshlet draws, {stats.MeshletsSubmitted} meshlets submitted";
        Assert.Equal("0 meshlet draws, 0 meshlets submitted", line);
    }
}
