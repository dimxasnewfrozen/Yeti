using System.Numerics;
using Yeti.Assets;
using Yeti.Editor.TerrainTools;
using Yeti.Terrains;

namespace Yeti.Editor.Tests;

/// <summary>M18: the terrain tools' strokes: one undo step each, restoring heights and paint exactly.</summary>
public class TerrainEditorTests
{
    [Fact]
    public void A_stroke_is_one_undo_step_that_restores_heights_and_paint()
    {
        var app = new App(new AppConfig { Assets = new AssetConfig { HotReload = false } });
        var assets = app.Resources.Get<AssetServer>();
        var id = assets.LoadNow<TerrainData>("yeti:terrain/flat?samples=65&size=64&chunk=16&height=50");
        Assert.True(assets.TryGet<TerrainData>(id, out var data));
        data.Layers = [new TerrainLayer(), new TerrainLayer()];
        var original = data.Heights.ToArray();
        var originalSplat = data.Splat.ToArray();
        var config = new TerrainEditorConfig();
        var undo = new UndoStack();

        // A stroke dragged across a chunk border: raise for a few frames, then a paint stroke.
        var stroke = new TerrainStroke(id, "Raise");
        for (var i = 0; i < 10; i++)
            TerrainEditor.Apply(data, stroke, TerrainTool.Raise, new Vector2(10 + i, 16), new TerrainBrush(4), 1f, 1f / 60, 0, 0, 0, 0, 90, config);
        Assert.True(data.GetHeight(14, 16) > 0.5f);
        undo.Execute(stroke.Finish(assets, data));
        var raised = data.Heights.ToArray();

        var paint = new TerrainStroke(id, "Paint");
        TerrainEditor.Apply(data, paint, TerrainTool.Paint, new Vector2(30, 30), new TerrainBrush(5), 1f, 0.5f, 0, 0, 1, 0, 90, config);
        Assert.True(data.GetWeight(30, 30, 1) > 0);
        undo.Execute(paint.Finish(assets, data));
        var painted = data.Splat.ToArray();
        Assert.Equal(2, undo.Count);

        Assert.True(undo.Undo());
        Assert.True(data.Splat.SequenceEqual(originalSplat));
        Assert.True(data.Heights.SequenceEqual(raised));
        Assert.True(undo.Undo());
        Assert.True(data.Heights.SequenceEqual(original));

        Assert.True(undo.Redo());
        Assert.True(data.Heights.SequenceEqual(raised));
        Assert.True(undo.Redo());
        Assert.True(data.Splat.SequenceEqual(painted));
    }

    [Fact]
    public void Flatten_and_smooth_converge_with_strength_and_time()
    {
        var data = new TerrainData(33, 33, new Vector2(32), 50, 16);
        for (var z = 0; z < 33; z++)
            for (var x = 0; x < 33; x++) data.SetHeight(x, z, x);
        var config = new TerrainEditorConfig();
        var stroke = new TerrainStroke(1, "Flatten");
        for (var i = 0; i < 120; i++)
            TerrainEditor.Apply(data, stroke, TerrainTool.Flatten, new Vector2(16, 16), new TerrainBrush(3, 0), 1f, 1f / 60, 16f, 0, 0, 0, 90, config);
        Assert.Equal(16f, data.GetHeight(14, 16), 1);
        Assert.Equal(16f, data.GetHeight(18, 16), 1);
        Assert.Equal(25f, data.GetHeight(25, 16)); // outside the brush
    }
}
