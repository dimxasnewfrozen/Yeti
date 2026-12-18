using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// Where the animation graph editor draws each node: editor-only data kept in a sidecar next to the graph,
/// <c>&lt;name&gt;.animgraph.layout.json</c> for <c>&lt;name&gt;.animgraph.data.json</c>, so the runtime asset stays
/// clean and the layout still travels with the graph in source control. Positions are canvas units (pixels at 100%),
/// per layer (keyed by <see cref="GraphEdit.LayerKey"/>) and node: a state's name, <see cref="AnyNode"/> or <see cref="EntryNode"/>.
/// </summary>
internal sealed class GraphLayout
{
    /// <summary>The sidecar's suffix, replacing <see cref="AnimationGraph.Suffix"/>.</summary>
    public const string Suffix = ".animgraph.layout.json";

    /// <summary>The node key of the "Any State" node.</summary>
    public const string AnyNode = GraphEdit.AnyState;

    /// <summary>The node key of the entry marker.</summary>
    public const string EntryNode = "@entry";

    /// <summary>The node spacing auto-layout uses.</summary>
    public static readonly Vector2 Spacing = new(200, 90);

    // Where a new layer's states go: an ellipse right of the entry and Any State nodes.
    private static readonly Vector2 Ring = new(430, 170);
    private static readonly Vector2 RingRadius = new(220, 130);

    private readonly Dictionary<string, Dictionary<string, Vector2>> _layers = new(StringComparer.Ordinal);

    /// <summary>The sidecar path for a graph asset path: the graph suffix (or the extension) replaced by <see cref="Suffix"/>.</summary>
    public static string PathFor(string graphPath)
    {
        if (graphPath.EndsWith(AnimationGraph.Suffix, StringComparison.OrdinalIgnoreCase))
            return graphPath[..^AnimationGraph.Suffix.Length] + Suffix;
        var dot = graphPath.LastIndexOf('.');
        var slash = Math.Max(graphPath.LastIndexOf('/'), graphPath.LastIndexOf('\\'));
        return (dot > slash ? graphPath[..dot] : graphPath) + Suffix;
    }

    /// <summary>The number of layers with positions.</summary>
    public int LayerCount => _layers.Count;

    /// <summary>A node's position, if it has one.</summary>
    public bool TryGet(string layer, string node, out Vector2 position)
    {
        position = default;
        return _layers.TryGetValue(layer, out var nodes) && nodes.TryGetValue(node, out position);
    }

    /// <summary>Sets a node's position.</summary>
    public void Set(string layer, string node, Vector2 position)
    {
        if (!_layers.TryGetValue(layer, out var nodes)) _layers[layer] = nodes = new Dictionary<string, Vector2>(StringComparer.Ordinal);
        nodes[node] = position;
    }

    /// <summary>Forgets a node (a deleted state).</summary>
    public void Remove(string layer, string node)
    {
        if (_layers.TryGetValue(layer, out var nodes)) nodes.Remove(node);
    }

    /// <summary>Moves a node's position to its new name (a renamed state).</summary>
    public void Rename(string layer, string oldNode, string newNode)
    {
        if (!_layers.TryGetValue(layer, out var nodes) || !nodes.Remove(oldNode, out var p)) return;
        nodes[newNode] = p;
    }

    /// <summary>Moves a layer's positions to its new key (a renamed layer).</summary>
    public void RenameLayer(string oldKey, string newKey)
    {
        if (oldKey == newKey || !_layers.Remove(oldKey, out var nodes)) return;
        _layers[newKey] = nodes;
    }

    /// <summary>
    /// Re-keys the layers after the graph's layer list changed (a layer moved or removed): the layer now at index i
    /// takes the positions stored under <paramref name="oldKeys"/>[<paramref name="from"/>[i]] (its key before), saved
    /// under its key now. Unnamed layers are keyed by index (<c>#i</c>), so without this a move would swap their layouts
    /// and a removal would leave one behind. Layers not carried over are dropped.
    /// </summary>
    /// <param name="oldKeys">Every layer's key before the change, by old index.</param>
    /// <param name="from">For each layer after the change, its old index (-1: new).</param>
    /// <param name="newKeys">Every layer's key after the change, by new index.</param>
    public void RemapLayers(IReadOnlyList<string> oldKeys, IReadOnlyList<int> from, IReadOnlyList<string> newKeys)
    {
        var old = new Dictionary<string, Dictionary<string, Vector2>>(_layers, StringComparer.Ordinal);
        foreach (var key in oldKeys) _layers.Remove(key); // the layers' entries are rebuilt below; others (orphans) stay
        for (var i = 0; i < newKeys.Count && i < from.Count; i++)
            if ((uint)from[i] < (uint)oldKeys.Count && old.TryGetValue(oldKeys[from[i]], out var nodes))
                _layers[newKeys[i]] = nodes;
    }

    /// <summary>
    /// A copy without orphans: layers no layer of <paramref name="graph"/> is keyed by, and nodes for states that no
    /// longer exist (the entry and Any State nodes stay). What <see cref="AnimationGraphDocument.Save"/> writes.
    /// </summary>
    public GraphLayout Pruned(AnimationGraph graph)
    {
        var copy = new GraphLayout();
        var layers = graph.Layers ?? [];
        for (var i = 0; i < layers.Length; i++)
        {
            var key = GraphEdit.LayerKey(graph, i);
            if (!_layers.TryGetValue(key, out var nodes)) continue;
            var kept = new Dictionary<string, Vector2>(StringComparer.Ordinal);
            foreach (var (node, p) in nodes)
                if (node is EntryNode or AnyNode || GraphEdit.FindState(layers[i], node) >= 0) kept[node] = p;
            copy._layers[key] = kept;
        }
        return copy;
    }

    /// <summary>A deep copy (the undo history keeps one per step).</summary>
    public GraphLayout Clone()
    {
        var copy = new GraphLayout();
        foreach (var (layer, nodes) in _layers) copy._layers[layer] = new Dictionary<string, Vector2>(nodes, StringComparer.Ordinal);
        return copy;
    }

    /// <summary>
    /// Gives every node of <paramref name="layer"/> without a position one: the entry marker and the Any State node on
    /// the left, states in a grid to their right, below any already placed. Returns true if it placed any.
    /// </summary>
    public bool EnsurePositions(string layerKey, in AnimationLayer layer)
    {
        var placed = false;
        if (!TryGet(layerKey, EntryNode, out _)) { Set(layerKey, EntryNode, new Vector2(20, 20)); placed = true; }
        if (!TryGet(layerKey, AnyNode, out _)) { Set(layerKey, AnyNode, new Vector2(20, 20 + Spacing.Y * 2)); placed = true; }
        if (layer.States == null) return placed;
        var anyPlaced = false;
        foreach (var s in layer.States)
            if (s.Name != null && TryGet(layerKey, s.Name, out _)) anyPlaced = true;
        var n = layer.States.Length;
        var next = 0;
        for (var i = 0; i < n; i++)
        {
            var name = layer.States[i].Name;
            if (name == null || TryGet(layerKey, name, out _)) continue;
            Vector2 at;
            if (!anyPlaced)
            {
                // A layer seen for the first time: states on an ellipse, so no transition hides behind another.
                var angle = MathF.PI + i * MathF.Tau / Math.Max(n, 1);
                at = Ring + new Vector2(MathF.Cos(angle) * RingRadius.X, MathF.Sin(angle) * RingRadius.Y * (n > 2 ? 1 : 0.5f));
            }
            else
            {
                // New states next to the placed ones: the first free cell of a grid.
                do
                {
                    at = new Vector2(20 + Spacing.X * (1 + next % 3), 20 + Spacing.Y * (next / 3));
                    next++;
                } while (Occupied(layerKey, at));
            }
            Set(layerKey, name, at);
            placed = true;
        }
        return placed;
    }

    /// <summary>Whether any node of <paramref name="layer"/> lacks a position (allocation-free).</summary>
    public bool IsMissing(string layerKey, in AnimationLayer layer)
    {
        if (!_layers.TryGetValue(layerKey, out var nodes) || !nodes.ContainsKey(EntryNode) || !nodes.ContainsKey(AnyNode)) return true;
        if (layer.States != null)
            foreach (var s in layer.States)
                if (s.Name != null && !nodes.ContainsKey(s.Name)) return true;
        return false;
    }

    private bool Occupied(string layer, Vector2 at)
    {
        if (!_layers.TryGetValue(layer, out var nodes)) return false;
        foreach (var p in nodes.Values)
            if (Vector2.DistanceSquared(p, at) < 100f) return true;
        return false;
    }

    /// <summary>The sidecar's JSON: <c>{ "version": 1, "layers": { "Base": { "Idle": [x, y], ... } } }</c>, keys sorted.</summary>
    public string ToJson()
    {
        var layers = new JsonObject();
        foreach (var layer in _layers.Keys.Order(StringComparer.Ordinal))
        {
            var nodes = new JsonObject();
            foreach (var (node, p) in _layers[layer].OrderBy(kv => kv.Key, StringComparer.Ordinal))
                nodes[node] = new JsonArray(MathF.Round(p.X, 1), MathF.Round(p.Y, 1));
            layers[layer] = nodes;
        }
        var root = new JsonObject { ["version"] = 1, ["layers"] = layers };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>Reads a sidecar; malformed entries are skipped, and an unreadable file gives an empty layout.</summary>
    public static GraphLayout FromJson(string? json)
    {
        var layout = new GraphLayout();
        if (string.IsNullOrWhiteSpace(json)) return layout;
        try
        {
            if (JsonNode.Parse(json)?["layers"] is not JsonObject layers) return layout;
            foreach (var (layer, nodesNode) in layers)
            {
                if (nodesNode is not JsonObject nodes) continue;
                foreach (var (node, value) in nodes)
                    if (value is JsonArray { Count: 2 } xy && xy[0] is JsonValue x && xy[1] is JsonValue y
                        && x.TryGetValue<float>(out var fx) && y.TryGetValue<float>(out var fy) && float.IsFinite(fx) && float.IsFinite(fy))
                        layout.Set(layer, node, new Vector2(fx, fy));
            }
        }
        catch (JsonException) { }
        return layout;
    }
}
