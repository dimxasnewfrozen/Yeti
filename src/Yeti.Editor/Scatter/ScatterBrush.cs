using System.Numerics;
using Yeti.Assets;
using Yeti.Scatter;

namespace Yeti.Editor.Scatter;

/// <summary>The scatter tools.</summary>
internal enum ScatterTool { Select, Paint, Erase }

/// <summary>
/// The scatter brush's state and stroke logic, without any UI: dabs paint (with <see cref="ScatterPlacement"/>) or erase
/// instances of a <see cref="ScatterData"/> in its own (local) space, and a stroke ends as one undoable
/// <see cref="ScatterStrokeCommand"/>.
/// </summary>
internal sealed class ScatterBrush
{
    public ScatterTool Tool = ScatterTool.Select;
    public ScatterBrushSettings Settings = new();

    /// <summary>Per prototype: whether the brush places it, and its weight.</summary>
    public bool[] Enabled = [];
    public float[] Weights = [];

    /// <summary>Whether the eraser removes only the checked prototypes (else every prototype).</summary>
    public bool EraseCheckedOnly = true;

    /// <summary>The seed of the next stroke's random sequence (bumped per stroke, so strokes differ but replay the same).</summary>
    public ulong Seed = 1;

    private ScatterRandom _random;
    private readonly List<ScatterInstance> _placed = [];
    private readonly List<ScatterInstance> _added = [], _removed = [];
    private ScatterChoice[] _choices = [];
    private int _stroking; // the asset id of the stroke, 0 for none

    public bool Stroking => _stroking != 0;

    /// <summary>Sizes the per-prototype lists to <paramref name="count"/> (new prototypes start checked, weight 1).</summary>
    public void Fit(int count)
    {
        if (Enabled.Length == count) return;
        var old = Enabled.Length;
        Array.Resize(ref Enabled, count);
        Array.Resize(ref Weights, count);
        for (var i = old; i < count; i++)
        {
            Enabled[i] = true;
            Weights[i] = 1f;
        }
    }

    /// <summary>The checked prototypes with positive weights.</summary>
    public ReadOnlySpan<ScatterChoice> Choices()
    {
        var n = 0;
        for (var i = 0; i < Enabled.Length; i++)
            if (Enabled[i] && Weights[i] > 0) n++;
        if (_choices.Length != n) _choices = new ScatterChoice[n];
        n = 0;
        for (var i = 0; i < Enabled.Length; i++)
            if (Enabled[i] && Weights[i] > 0) _choices[n++] = new ScatterChoice(i, Weights[i]);
        return _choices;
    }

    public void BeginStroke(int assetId)
    {
        _stroking = assetId;
        _added.Clear();
        _removed.Clear();
        _random = new ScatterRandom(Seed++);
    }

    /// <summary>One paint dab at <paramref name="center"/> (local space). Returns how many instances it added.</summary>
    public int Paint(ScatterData data, Vector3 center, ScatterSurfaceProbe probe)
    {
        var choices = Choices();
        if (choices.IsEmpty) return 0;
        _placed.Clear();
        var n = ScatterPlacement.Place(center, Settings, choices, ref _random, probe, data, _placed);
        foreach (var item in _placed)
        {
            data.Add(item);
            _added.Add(item);
        }
        return n;
    }

    /// <summary>One erase dab at <paramref name="center"/> (local space). Returns how many instances it removed.</summary>
    public int Erase(ScatterData data, Vector3 center)
    {
        var before = _removed.Count;
        var enabled = Enabled;
        var n = data.RemoveInRadius(center, Settings.Radius,
            EraseCheckedOnly ? p => (uint)p < (uint)enabled.Length && enabled[p] : null, _removed);
        // An instance this stroke placed and now erased is simply forgotten, so undo doesn't re-add it.
        for (var i = _removed.Count - 1; i >= before; i--)
        {
            var at = _added.LastIndexOf(_removed[i]);
            if (at < 0) continue;
            _added.RemoveAt(at);
            _removed.RemoveAt(i);
        }
        return n;
    }

    /// <summary>
    /// Ends the stroke: records what it changed as one undo step (already applied) on <paramref name="undo"/>. Returns the
    /// command, or null if the stroke changed nothing.
    /// </summary>
    public ScatterStrokeCommand? EndStroke(UndoStack undo, AssetServer assets, Action<int>? changed)
    {
        var id = _stroking;
        _stroking = 0;
        if (id == 0 || (_added.Count == 0 && _removed.Count == 0)) return null;
        var command = new ScatterStrokeCommand(assets, id, [.. _added], [.. _removed], changed);
        undo.Execute(command);
        _added.Clear();
        _removed.Clear();
        return command;
    }
}

/// <summary>
/// One brush stroke on a <c>.scatter</c> asset: the instances it added and removed. Created already applied; undo removes
/// the added ones and puts back the removed ones. Resolves the asset by id each time, so it survives hot reloads. It edits
/// the asset, not the scene, and is kept while the game plays.
/// </summary>
internal sealed class ScatterStrokeCommand(AssetServer assets, int assetId, ScatterInstance[] added, ScatterInstance[] removed, Action<int>? changed)
    : EditorCommand
{
    private bool _applied = true;

    public int AssetId => assetId;
    public IReadOnlyList<ScatterInstance> Added => added;
    public IReadOnlyList<ScatterInstance> Removed => removed;

    public override bool ChangesScene => false;
    public override bool RecordWhilePlaying => true;

    public override void Do(UndoStack stack)
    {
        if (_applied)
        {
            _applied = false; // the stroke already did it
            return;
        }
        if (!assets.TryGet<ScatterData>(assetId, out var data) || data == null) return;
        foreach (var item in removed) data.Remove(item);
        data.AddRange(added);
        changed?.Invoke(assetId);
    }

    public override void Undo(UndoStack stack)
    {
        if (!assets.TryGet<ScatterData>(assetId, out var data) || data == null) return;
        foreach (var item in added) data.Remove(item);
        data.AddRange(removed);
        changed?.Invoke(assetId);
    }
}
