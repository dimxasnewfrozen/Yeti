using Yeti.Assets;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// An animation graph open in the editor: the loaded asset (edited by swapping in a new <see cref="AnimationGraph"/> per
/// step, so the runtime recompiles it and live characters keep their states by name), its layout sidecar, the unsaved
/// state, and Save. Every change goes through <see cref="Edit"/>, one undo step in the editor's history.
/// </summary>
internal sealed class AnimationGraphDocument : IDisposable
{
    private readonly DataAssets _data;
    private readonly AssetServer _assets;
    private AnimationGraph? _savedGraph;
    private GraphLayout _savedLayout;
    private AnimationGraph? _lastSeen;

    /// <summary>Opens <paramref name="path"/> (relative to the asset root): loads it now, holding one reference until <see cref="Dispose"/>.</summary>
    public AnimationGraphDocument(DataAssets data, AssetServer assets, string path)
    {
        _data = data;
        _assets = assets;
        Path = path;
        Asset = data.LoadNow<AnimationGraph>(path);
        Layout = ReadLayout();
        _savedLayout = Layout;
        _savedGraph = _lastSeen = Graph;
    }

    /// <summary>The graph's asset path.</summary>
    public string Path { get; }

    /// <summary>The loaded asset.</summary>
    public DataAsset<AnimationGraph> Asset { get; }

    /// <summary>The graph as it is now (null if the file didn't load).</summary>
    public AnimationGraph? Graph => _data.TryGet(Asset, out var g) ? g : null;

    /// <summary>The node positions (the sidecar's contents).</summary>
    public GraphLayout Layout { get; private set; }

    /// <summary>Goes up on every change (edits, undo, redo, reloads): views rebuild their cached lists when it moves.</summary>
    public int Version { get; private set; }

    /// <summary>Whether the graph or its layout differ from the files.</summary>
    public bool IsDirty => !ReferenceEquals(Graph, _savedGraph) || !ReferenceEquals(Layout, _savedLayout);

    /// <summary>The layout sidecar's path (relative to the asset root).</summary>
    public string LayoutPath => GraphLayout.PathFor(Path);

    /// <summary>
    /// Follows a reload of the file from outside (hot reload, which replaces the asset's value): what's in the file now
    /// is the saved state, and edits made before it are gone with the old value. Call once per frame.
    /// </summary>
    public void Refresh()
    {
        var now = Graph;
        if (ReferenceEquals(now, _lastSeen)) return;
        _lastSeen = _savedGraph = now;
        Version++;
    }

    /// <summary>
    /// Applies one edit as one undo step: <paramref name="change"/> gets copies of the graph and layout to change. With
    /// a <paramref name="mergeKey"/>, consecutive edits with the same key (a drag) merge into one step. Does nothing
    /// if the graph isn't loaded.
    /// </summary>
    public void Edit(UndoStack history, Action<AnimationGraph, GraphLayout> change, object? mergeKey = null)
    {
        if (Graph is not { } before) return;
        var after = GraphEdit.Clone(before);
        var layout = Layout.Clone();
        change(after, layout);
        history.Execute(new AnimationGraphCommand(this, before, after, Layout, layout, mergeKey));
    }

    /// <summary>
    /// Starts a layout change made in place over several frames (a node drag): <see cref="Layout"/> becomes a copy the
    /// caller may change, so the history's snapshots stay intact. Returns the layout before, for <see cref="EndLayoutChange"/>.
    /// </summary>
    public GraphLayout BeginLayoutChange()
    {
        var before = Layout;
        Layout = Layout.Clone();
        return before;
    }

    /// <summary>Ends <see cref="BeginLayoutChange"/>: one undo step if <paramref name="changed"/>, else the layout goes back.</summary>
    public void EndLayoutChange(UndoStack history, GraphLayout before, bool changed)
    {
        if (!changed || Graph is not { } graph)
        {
            Layout = before;
            return;
        }
        history.Execute(new AnimationGraphCommand(this, graph, graph, before, Layout, null));
    }

    /// <summary>Places nodes that have no position yet (new or external states) without marking the graph unsaved.</summary>
    public void EnsureLayout(string layerKey, in AnimationLayer layer)
    {
        if (!Layout.IsMissing(layerKey, layer)) return; // the usual case: no copy per frame
        var copy = Layout.Clone();
        if (!copy.EnsurePositions(layerKey, layer)) return;
        var wasSaved = ReferenceEquals(Layout, _savedLayout);
        Layout = copy;
        if (wasSaved) _savedLayout = copy;
    }

    /// <summary>Sets the graph and layout (an edit, undo or redo).</summary>
    internal void Apply(AnimationGraph graph, GraphLayout layout)
    {
        if (_data.TryGet(Asset, out _)) _data.Set(Asset, graph); // released (editor closing): nothing to change
        _lastSeen = graph;
        Layout = layout;
        Version++;
        Changed?.Invoke();
    }

    /// <summary>Called after every edit, undo and redo.</summary>
    public Action? Changed { get; init; }

    /// <summary>Writes the graph (<see cref="DataAssets.Save{T}"/>) and its layout sidecar, without orphaned positions.</summary>
    public void Save()
    {
        _data.Save(Asset);
        var file = System.IO.Path.Combine(_assets.Root, LayoutPath);
        File.WriteAllText(file, (Graph is { } graph ? Layout.Pruned(graph) : Layout).ToJson());
        _savedGraph = Graph;
        _savedLayout = Layout;
    }

    /// <summary>Throws away unsaved edits: reloads the graph file and the sidecar.</summary>
    public void Revert()
    {
        _assets.Reload(Asset.Id);
        Layout = _savedLayout = ReadLayout();
        _savedGraph = _lastSeen = Graph;
        Version++;
    }

    private GraphLayout ReadLayout()
    {
        var file = System.IO.Path.Combine(_assets.Root, LayoutPath);
        try { return File.Exists(file) ? GraphLayout.FromJson(File.ReadAllText(file)) : new GraphLayout(); }
        catch (IOException) { return new GraphLayout(); }
    }

    /// <summary>Releases the asset reference.</summary>
    public void Dispose() => _data.Release(Asset);
}

/// <summary>
/// One edit of an animation graph and its layout, in the editor's undo history. It changes an asset, not the scene, so
/// it doesn't mark the scene unsaved, and it is recorded while playing (Stop keeps asset edits).
/// </summary>
internal sealed class AnimationGraphCommand(AnimationGraphDocument document, AnimationGraph before, AnimationGraph after,
    GraphLayout layoutBefore, GraphLayout layoutAfter, object? mergeKey) : EditorCommand
{
    private AnimationGraph _after = after;
    private GraphLayout _layoutAfter = layoutAfter;

    public override object? MergeKey => mergeKey;
    public override bool ChangesScene => false;
    public override bool RecordWhilePlaying => true;

    internal AnimationGraphDocument Document => document;

    public override void Do(UndoStack stack) => document.Apply(_after, _layoutAfter);

    public override void Undo(UndoStack stack) => document.Apply(before, layoutBefore);

    public override bool TryMerge(EditorCommand next, UndoStack stack)
    {
        if (next is not AnimationGraphCommand c || c.Document != document || !Equals(c.MergeKey, MergeKey)) return false;
        _after = c._after;
        _layoutAfter = c._layoutAfter;
        return true;
    }
}
