using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>The client example from docs/guides/terrain.md, compiled so the guide stays correct (it needs no window).</summary>
public class TerrainGuideExampleTests
{
    [Fact]
    public void The_rendering_settings_example_compiles_and_has_the_documented_defaults()
    {
        var rendering = new TerrainRendering();
        Assert.Equal((true, 1.5f, 4), (rendering.Enabled, rendering.LodDistance, rendering.MaxLod));
        Apply(rendering);
        Assert.Equal((3f, 3), (rendering.LodDistance, rendering.MaxLod));
    }

    private static void Apply(TerrainRendering rendering)
    {
        // From the guide (the resource comes from app.Resources.Get<TerrainRendering>()):
        rendering.LodDistance = 3f;   // more detail further out
        rendering.MaxLod = 3;
    }
}
