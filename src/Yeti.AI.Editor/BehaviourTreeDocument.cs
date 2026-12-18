using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yeti.Assets;

namespace Yeti.AI.Editor;

/// <summary>
/// Where the Behaviour Tree panel draws each node: editor-only data in a sidecar next to the tree,
/// <c>&lt;name&gt;.bt.layout.json</c> for <c>&lt;name&gt;.bt.data.json</c>, so the runtime asset stays clean.
/// Positions are canvas units (pixels at 100%) of each node's top-left corner, by node id.
/// </summary>
internal sealed class BehaviourTreeLayout
{
    /// <summary>The sidecar's suffix, replacing <see cref="BehaviourTree.Suffix"/>.</summary>
    public const string Suffix = ".bt.layout.json";

    /// <summary>A node's size on the canvas.</summary>
    public static readonly Vector2 NodeSize = new(170, 46);

    /// <summary>The gap auto-layout leaves between nodes.</summary>
    public static readonly Vector2 Gap = new(24, 50);

    private readonly Dictionary<string, Vector2> _nodes = new(StringComparer.Ordinal);

    /// <summary>The sidecar path for a tree path.</summary>
    public static string PathFor(string treePath)
    {
        if (treePath.EndsWith(BehaviourTree.Suffix, StringComparison.OrdinalIgnoreCase)) return treePath[..^BehaviourTree.Suffix.Length] + Suffix;
        var dot = treePath.LastIndexOf('.');
        var slash = Math.Max(treePath.LastIndexOf('/'), treePath.LastIndexOf('\\'));
        return (dot > slash ? treePath[..dot] : treePath) + Suffix;
    }

    /// <summary>The number of placed nodes.</summary>
    public int Count => _nodes.Count;

    /// <summary>A node's position, if placed.</summary>
    public bool TryGet(string id, out Vector2 position) => _nodes.TryGetValue(id, out position);

    /// <summary>A node's position (zero when not placed).</summary>
    public Vector2 Get(string id) => _nodes.TryGetValue(id, out var p) ? p : Vector2.Zero;

    /// <summary>Places a node.</summary>
    public void Set(string id, Vector2 position) => _nodes[id] = position;

    /// <summary>Forgets a node.</summary>
    public void Remove(string id) => _nodes.Remove(id);

    /// <summary>Moves a position to a node's new id.</summary>
    public void Rename(string id, string newId)
    {
        if (id != newId && _nodes.Remove(id, out var p)) _nodes[newId] = p;
    }

    /// <summary>A deep copy.</summary>
    public BehaviourTreeLayout Clone()
    {
        var copy = new BehaviourTreeLayout();
        foreach (var (k, v) in _nodes) copy._nodes[k] = v;
        return copy;
    }

    /// <summary>A copy without positions of nodes <paramref name="tree"/> no longer has (what Save writes).</summary>
    public BehaviourTreeLayout Pruned(BehaviourTree tree)
    {
        var copy = new BehaviourTreeLayout();
        foreach (var (k, v) in _nodes)
            if (tree.FindNode(k) >= 0) copy._nodes[k] = v;
        return copy;
    }

    /// <summary>Whether some node of <paramref name="tree"/> has no position (allocation-free).</summary>
    public bool IsMissing(BehaviourTree tree)
    {
        foreach (var n in tree.Nodes ?? [])
            if (n.Id != null && !_nodes.ContainsKey(n.Id)) return true;
        return false;
    }

    /// <summary>
    /// Places every node: the root's tree top-down (each subtree centred over its children, children left to right in
    /// priority order), loose nodes in a row below it.
    /// </summary>
    public void AutoLayout(BehaviourTree tree)
    {
        _nodes.Clear();
        PlaceMissing(tree);
    }

    /// <summary>Places nodes without a position: under their parent if it is placed, else by <see cref="AutoLayout"/>'s rule. True if any was placed.</summary>
    public bool PlaceMissing(BehaviourTree tree)
    {
        var placed = false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        if (tree.Root != null && tree.FindNode(tree.Root) >= 0)
        {
            if (_nodes.ContainsKey(tree.Root)) MarkPlaced(tree, tree.Root, visited, ref placed);
            else
            {
                var x = 0f;
                Place(tree, tree.Root, 0, ref x, visited, ref placed);
            }
        }
        var bottom = 0f;
        foreach (var p in _nodes.Values) bottom = Math.Max(bottom, p.Y + NodeSize.Y);
        var row = new Vector2(0, bottom + Gap.Y * 2);
        var looseX = 0f;
        foreach (var n in tree.Nodes ?? [])
        {
            if (n.Id == null || visited.Contains(n.Id) || BehaviourTreeEdit.ParentOf(tree, n.Id) != null) continue;
            if (_nodes.ContainsKey(n.Id))
            {
                MarkPlaced(tree, n.Id, visited, ref placed);
                continue;
            }
            Place(tree, n.Id, 0, ref looseX, visited, ref placed);
            Shift(tree, n.Id, row);
        }
        // Whatever is left (nodes in a cycle): a row of their own.
        foreach (var n in tree.Nodes ?? [])
        {
            if (n.Id == null || _nodes.ContainsKey(n.Id)) continue;
            _nodes[n.Id] = new Vector2(looseX, row.Y + NodeSize.Y + Gap.Y);
            looseX += NodeSize.X + Gap.X;
            placed = true;
        }
        return placed;
    }

    // Children of a placed node that lack positions go below it.
    private void MarkPlaced(BehaviourTree tree, string id, HashSet<string> visited, ref bool placed)
    {
        if (!visited.Add(id)) return;
        var at = Get(id);
        var i = tree.FindNode(id);
        if (i < 0 || tree.Nodes![i].Children is not { } children) return;
        for (var c = 0; c < children.Length; c++)
        {
            var child = children[c];
            if (tree.FindNode(child) < 0) continue;
            if (!_nodes.ContainsKey(child))
            {
                var x = at.X + (c - (children.Length - 1) * 0.5f) * (NodeSize.X + Gap.X);
                Place(tree, child, 0, ref x, visited, ref placed);
                Shift(tree, child, new Vector2(0, at.Y + NodeSize.Y + Gap.Y));
            }
            else MarkPlaced(tree, child, visited, ref placed);
        }
    }

    // Lays out a subtree with its leftmost column at x; returns its centre in x. Rows are depth × spacing.
    private float Place(BehaviourTree tree, string id, int depth, ref float x, HashSet<string> visited, ref bool placed)
    {
        if (!visited.Add(id)) return x;
        var i = tree.FindNode(id);
        var children = i >= 0 ? tree.Nodes![i].Children : null;
        float centre;
        var y = depth * (NodeSize.Y + Gap.Y);
        if (children is not { Length: > 0 })
        {
            centre = x + NodeSize.X / 2;
            x += NodeSize.X + Gap.X;
        }
        else
        {
            float first = float.NaN, last = 0;
            foreach (var c in children)
            {
                if (tree.FindNode(c) < 0 || visited.Contains(c)) continue;
                var cx = Place(tree, c, depth + 1, ref x, visited, ref placed);
                if (float.IsNaN(first)) first = cx;
                last = cx;
            }
            if (float.IsNaN(first))
            {
                centre = x + NodeSize.X / 2;
                x += NodeSize.X + Gap.X;
            }
            else centre = (first + last) / 2;
        }
        _nodes[id] = new Vector2(centre - NodeSize.X / 2, y);
        placed = true;
        return centre;
    }

    // Moves a freshly placed subtree by offset.
    private void Shift(BehaviourTree tree, string id, Vector2 offset)
    {
        var stack = new Stack<string>();
        stack.Push(id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (stack.Count > 0)
        {
            var at = stack.Pop();
            if (!seen.Add(at) || !_nodes.TryGetValue(at, out var p)) continue;
            _nodes[at] = p + offset;
            var i = tree.FindNode(at);
            if (i >= 0 && tree.Nodes![i].Children is { } children)
                foreach (var c in children) stack.Push(c);
        }
    }

    /// <summary>The sidecar's JSON: <c>{ "version": 1, "nodes": { "root": [x, y], ... } }</c>, keys sorted.</summary>
    public string ToJson()
    {
        var nodes = new JsonObject();
        foreach (var id in _nodes.Keys.Order(StringComparer.Ordinal))
            nodes[id] = new JsonArray(MathF.Round(_nodes[id].X, 1), MathF.Round(_nodes[id].Y, 1));
        return new JsonObject { ["version"] = 1, ["nodes"] = nodes }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>Reads a sidecar; malformed entries are skipped, and an unreadable file gives an empty layout.</summary>
    public static BehaviourTreeLayout FromJson(string? json)
    {
        var layout = new BehaviourTreeLayout();
        if (string.IsNullOrWhiteSpace(json)) return layout;
        try
        {
            if (JsonNode.Parse(json)?["nodes"] is not JsonObject nodes) return layout;
            foreach (var (id, value) in nodes)
                if (value is JsonArray { Count: 2 } xy && xy[0] is JsonValue x && xy[1] is JsonValue y
                    && x.TryGetValue<float>(out var fx) && y.TryGetValue<float>(out var fy) && float.IsFinite(fx) && float.IsFinite(fy))
                    layout._nodes[id] = new Vector2(fx, fy);
        }
        catch (JsonException) { }
        return layout;
    }
}

/// <summary>
/// Records one undoable edit: apply now, revert on undo (<see cref="Yeti.Editor.EditorContext.RecordAssetEdit"/> in the
/// editor; a plain list in tests).
/// </summary>
internal delegate void EditRecorder(Action apply, Action revert, object? mergeKey);

/// <summary>
/// A behaviour tree open in the editor: the loaded asset (edited by swapping in a new <see cref="BehaviourTree"/> per
/// step, so running agents restart with it like a hot reload), its layout sidecar, the unsaved state, and Save. Every
/// change goes through <see cref="Edit"/>, one undo step.
/// </summary>
internal sealed class BehaviourTreeDocument : IDisposable
{
    private readonly DataAssets _data;
    private readonly AssetServer _assets;
    private BehaviourTree? _savedTree, _lastSeen;
    private BehaviourTreeLayout _savedLayout;

    /// <summary>Opens <paramref name="path"/> (relative to the asset root), holding one reference until <see cref="Dispose"/>.</summary>
    public BehaviourTreeDocument(DataAssets data, AssetServer assets, string path)
    {
        _data = data;
        _assets = assets;
        Path = path;
        Asset = data.LoadNow<BehaviourTree>(path);
        Layout = ReadLayout();
        _savedLayout = Layout;
        _savedTree = _lastSeen = Tree;
    }

    /// <summary>Creates a new tree file at <paramref name="path"/> (a selector root with a wait) and opens it.</summary>
    public static BehaviourTreeDocument Create(DataAssets data, AssetServer assets, string path)
    {
        data.Release(data.Create(path, BehaviourTreeEdit.NewTree()));
        return new BehaviourTreeDocument(data, assets, path);
    }

    /// <summary>The tree's asset path.</summary>
    public string Path { get; }

    /// <summary>The loaded asset.</summary>
    public DataAsset<BehaviourTree> Asset { get; }

    /// <summary>The tree as it is now (null if the file didn't load).</summary>
    public BehaviourTree? Tree => _data.TryGet(Asset, out var t) ? t : null;

    /// <summary>The node positions.</summary>
    public BehaviourTreeLayout Layout { get; private set; }

    /// <summary>Goes up on every change (edits, undo, redo, reloads).</summary>
    public int Version { get; private set; }

    /// <summary>Whether the tree or its layout differ from the files.</summary>
    public bool IsDirty => !ReferenceEquals(Tree, _savedTree) || !ReferenceEquals(Layout, _savedLayout);

    /// <summary>The sidecar's path.</summary>
    public string LayoutPath => BehaviourTreeLayout.PathFor(Path);

    /// <summary>Follows a reload of the file from outside: what's in the file is now the saved state. Call once per frame.</summary>
    public void Refresh()
    {
        var now = Tree;
        if (ReferenceEquals(now, _lastSeen)) return;
        _lastSeen = _savedTree = now;
        Version++;
    }

    /// <summary>Applies one edit as one undo step: <paramref name="change"/> gets copies of the tree and layout to change.</summary>
    public void Edit(EditRecorder record, Action<BehaviourTree, BehaviourTreeLayout> change, object? mergeKey = null)
    {
        if (Tree is not { } before) return;
        var after = BehaviourTreeEdit.Clone(before);
        var layoutBefore = Layout;
        var layoutAfter = Layout.Clone();
        change(after, layoutAfter);
        record(() => Apply(after, layoutAfter), () => Apply(before, layoutBefore), mergeKey);
    }

    /// <summary>Starts a layout change over several frames (a drag): <see cref="Layout"/> becomes a copy to change in place. Returns the one before.</summary>
    public BehaviourTreeLayout BeginLayoutChange()
    {
        var before = Layout;
        Layout = Layout.Clone();
        return before;
    }

    /// <summary>Ends <see cref="BeginLayoutChange"/>: one undo step if <paramref name="changed"/>, else the layout goes back.</summary>
    public void EndLayoutChange(EditRecorder record, BehaviourTreeLayout before, bool changed)
    {
        if (!changed || Tree is not { } tree)
        {
            Layout = before;
            return;
        }
        var after = Layout;
        record(() => Apply(tree, after), () => Apply(tree, before), null);
    }

    /// <summary>Places nodes without a position, without marking the layout unsaved.</summary>
    public void EnsureLayout()
    {
        if (Tree is not { } tree || !Layout.IsMissing(tree)) return;
        var copy = Layout.Clone();
        if (copy.Count == 0) copy.AutoLayout(tree);
        else copy.PlaceMissing(tree);
        var wasSaved = ReferenceEquals(Layout, _savedLayout);
        Layout = copy;
        if (wasSaved) _savedLayout = copy;
    }

    /// <summary>Sets the tree and layout (an edit, undo or redo).</summary>
    internal void Apply(BehaviourTree tree, BehaviourTreeLayout layout)
    {
        if (_data.TryGet(Asset, out _)) _data.Set(Asset, tree);
        _lastSeen = tree;
        Layout = layout;
        Version++;
    }

    /// <summary>Writes the tree (<see cref="DataAssets.Save{T}(DataAsset{T})"/>) and its sidecar without orphaned positions.</summary>
    public void Save()
    {
        _data.Save(Asset);
        var file = System.IO.Path.Combine(_assets.Root, LayoutPath);
        File.WriteAllText(file, (Tree is { } tree ? Layout.Pruned(tree) : Layout).ToJson());
        _savedTree = Tree;
        _savedLayout = Layout;
    }

    /// <summary>Throws away unsaved edits: reloads the file and the sidecar.</summary>
    public void Revert()
    {
        _assets.Reload(Asset.Id);
        Layout = _savedLayout = ReadLayout();
        _savedTree = _lastSeen = Tree;
        Version++;
    }

    private BehaviourTreeLayout ReadLayout()
    {
        var file = System.IO.Path.Combine(_assets.Root, LayoutPath);
        try { return File.Exists(file) ? BehaviourTreeLayout.FromJson(File.ReadAllText(file)) : new BehaviourTreeLayout(); }
        catch (IOException) { return new BehaviourTreeLayout(); }
    }

    /// <summary>Releases the asset reference.</summary>
    public void Dispose() => _data.Release(Asset);
}
