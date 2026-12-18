using System.Numerics;
using Yeti.Assets;
using Yeti.Editor.Scatter;
using Yeti.Scatter;

namespace Yeti.Editor.Tests;

/// <summary>
/// The M18 scatter brush behind the UI: paint and erase dabs on a .scatter asset, one undo step per stroke, redo, and
/// the asset round trip through the asset server.
/// </summary>
public sealed class ScatterBrushTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yeti-scatter-" + Guid.NewGuid().ToString("N"));
    private readonly AssetServer _assets;
    private readonly ScatterAsset _handle;

    public ScatterBrushTests()
    {
        Directory.CreateDirectory(_root);
        new ScatterData(8f).Save(Path.Combine(_root, "forest.scatter"));
        _assets = new AssetServer(new AssetConfig { Root = _root, HotReload = false });
        _handle = ScatterAsset.LoadNow(_assets, "forest.scatter");
    }

    public void Dispose()
    {
        _assets.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private ScatterData Data => _handle.TryGet(_assets, out var data) ? data : throw new InvalidOperationException("not loaded");

    private static bool Flat(Vector2 xz, out Vector3 point, out Vector3 normal)
    {
        point = new Vector3(xz.X, 0.5f, xz.Y);
        normal = Vector3.UnitY;
        return true;
    }

    private static ScatterBrush NewBrush()
    {
        var brush = new ScatterBrush { Settings = new ScatterBrushSettings { Radius = 5, Density = 0.4f, Spacing = 0.5f } };
        brush.Fit(2);
        brush.Enabled[1] = false; // paint prototype 0 only
        return brush;
    }

    [Fact]
    public void A_stroke_is_one_undo_step_and_redoes()
    {
        var undo = new UndoStack();
        var brush = NewBrush();
        var changed = 0;
        brush.BeginStroke(_handle.Id);
        var first = brush.Paint(Data, Vector3.Zero, Flat);
        var second = brush.Paint(Data, new Vector3(6, 0, 0), Flat);
        Assert.True(first > 10 && second > 0);
        var command = brush.EndStroke(undo, _assets, _ => changed++);
        Assert.NotNull(command);
        Assert.Equal(first + second, Data.Count);
        Assert.Equal(1, undo.Count);
        Assert.All(command!.Added, i => Assert.Equal(0, i.Prototype));
        Assert.All(command.Added, i => Assert.Equal(0.5f, i.Position.Y));

        Assert.True(undo.Undo());
        Assert.Equal(0, Data.Count);
        Assert.True(undo.Redo());
        Assert.Equal(first + second, Data.Count);
        Assert.Equal(2, changed);
        Assert.Null(brush.EndStroke(undo, _assets, null)); // no stroke open
    }

    [Fact]
    public void Erase_removes_in_the_radius_and_undo_puts_them_back()
    {
        var undo = new UndoStack();
        for (var x = -10; x <= 10; x++) Data.Add(new ScatterInstance(new Vector3(x, 0, 0), Quaternion.Identity, 1, x & 1));
        var brush = NewBrush();
        brush.Tool = ScatterTool.Erase;
        brush.BeginStroke(_handle.Id);
        Assert.Equal(5, brush.Erase(Data, Vector3.Zero)); // radius 5, prototype 0: -4, -2, 0, 2, 4
        var command = brush.EndStroke(undo, _assets, null)!;
        Assert.Equal(5, command.Removed.Count);
        Assert.All(command.Removed, i => Assert.Equal(0, i.Prototype)); // checked prototypes only
        Assert.Equal(16, Data.Count);
        undo.Undo();
        Assert.Equal(21, Data.Count);

        brush.EraseCheckedOnly = false;
        brush.BeginStroke(_handle.Id);
        Assert.Equal(11, brush.Erase(Data, Vector3.Zero)); // -5..5, any prototype
        brush.EndStroke(undo, _assets, null);
        Assert.Equal(10, Data.Count);
    }

    [Fact]
    public void Erasing_what_the_same_stroke_painted_leaves_nothing_to_undo()
    {
        var undo = new UndoStack();
        var brush = NewBrush();
        brush.BeginStroke(_handle.Id);
        Assert.True(brush.Paint(Data, Vector3.Zero, Flat) > 0);
        brush.Erase(Data, Vector3.Zero);
        Assert.Equal(0, Data.Count);
        Assert.Null(brush.EndStroke(undo, _assets, null));
        Assert.Equal(0, undo.Count);
    }

    [Fact]
    public void Painted_data_saves_and_loads_back()
    {
        var undo = new UndoStack();
        var brush = NewBrush();
        brush.BeginStroke(_handle.Id);
        brush.Paint(Data, new Vector3(3, 0, 3), Flat);
        brush.EndStroke(undo, _assets, null);
        var path = Path.Combine(_root, "copy.scatter");
        Data.Save(path);
        using var other = new AssetServer(new AssetConfig { Root = _root, HotReload = false });
        var copy = ScatterAsset.LoadNow(other, "copy.scatter");
        Assert.True(copy.TryGet(other, out var loaded));
        Assert.Equal(Data.Count, loaded.Count);
        Assert.Equal(8f, loaded.ChunkSize);
        // The same seed paints the same instances (strokes are replayable).
        var a = new ScatterData();
        var b = new ScatterData();
        var x = NewBrush();
        var y = NewBrush();
        x.Seed = y.Seed = 77;
        x.BeginStroke(1);
        y.BeginStroke(1);
        x.Paint(a, Vector3.Zero, Flat);
        y.Paint(b, Vector3.Zero, Flat);
        Assert.Equal(a.ToBytes(), b.ToBytes());
    }
}
