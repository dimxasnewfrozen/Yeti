using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yeti.Dialogue.Editor;

/// <summary>
/// Where the Dialogue panel draws each node: editor-only data in a sidecar next to the asset,
/// <c>&lt;name&gt;.dialogue.layout.json</c> for <c>&lt;name&gt;.dialogue.data.json</c>, so the runtime asset stays clean.
/// Positions are canvas units (pixels at 100%), keyed by node id.
/// </summary>
internal sealed class DialogueLayout
{
    /// <summary>The sidecar's suffix, replacing <see cref="DialogueAsset.Suffix"/>.</summary>
    public const string Suffix = ".dialogue.layout.json";

    /// <summary>The gaps auto-layout leaves between columns and between nodes in a column.</summary>
    public static readonly Vector2 Gap = new(70, 30);

    /// <summary>A node's width on the canvas, in canvas units.</summary>
    public const float NodeWidth = 220;

    /// <summary>The parts of a node's height: its header, its body line, and each output row.</summary>
    public const float HeaderHeight = 24, BodyHeight = 22, PortHeight = 18;

    /// <summary>The height of a node with <paramref name="ports"/> outputs.</summary>
    public static float Height(int ports) => HeaderHeight + BodyHeight + ports * PortHeight + 6;

    /// <summary>The spacing of new nodes placed in a grid (columns, rows).</summary>
    public static readonly Vector2 Spacing = new(NodeWidth + 70, Height(3) + 30);

    private readonly Dictionary<string, Vector2> _nodes = new(StringComparer.Ordinal);

    /// <summary>The sidecar path for an asset path.</summary>
    public static string PathFor(string assetPath)
    {
        if (assetPath.EndsWith(DialogueAsset.Suffix, StringComparison.OrdinalIgnoreCase))
            return assetPath[..^DialogueAsset.Suffix.Length] + Suffix;
        var dot = assetPath.LastIndexOf('.');
        var slash = Math.Max(assetPath.LastIndexOf('/'), assetPath.LastIndexOf('\\'));
        return (dot > slash ? assetPath[..dot] : assetPath) + Suffix;
    }

    public int Count => _nodes.Count;

    public bool TryGet(string node, out Vector2 position) => _nodes.TryGetValue(node, out position);

    public Vector2 Get(string node) => _nodes.TryGetValue(node, out var p) ? p : Vector2.Zero;

    public void Set(string node, Vector2 position) => _nodes[node] = position;

    public void Remove(string node) => _nodes.Remove(node);

    public void Rename(string oldId, string newId)
    {
        if (oldId == newId || !_nodes.Remove(oldId, out var p)) return;
        _nodes[newId] = p;
    }

    public DialogueLayout Clone()
    {
        var copy = new DialogueLayout();
        foreach (var (k, v) in _nodes) copy._nodes[k] = v;
        return copy;
    }

    /// <summary>A copy without positions for nodes the asset no longer has.</summary>
    public DialogueLayout Pruned(DialogueAsset asset)
    {
        var copy = new DialogueLayout();
        foreach (var n in asset.Nodes ?? [])
            if (n.Id != null && _nodes.TryGetValue(n.Id, out var p)) copy._nodes[n.Id] = p;
        return copy;
    }

    /// <summary>Whether a node of <paramref name="asset"/> has no position (allocation-free).</summary>
    public bool IsMissing(DialogueAsset asset)
    {
        foreach (var n in asset.Nodes ?? [])
            if (n.Id != null && !_nodes.ContainsKey(n.Id)) return true;
        return false;
    }

    /// <summary>
    /// Places every node without a position: on a first layout, in columns by distance from the start (a left-to-right
    /// flow); later ones below the placed nodes. Returns true if it placed any.
    /// </summary>
    public bool EnsurePositions(DialogueAsset asset)
    {
        var nodes = asset.Nodes ?? [];
        if (!IsMissing(asset)) return false;
        var first = _nodes.Count == 0;
        var depth = first ? Depths(asset) : null;
        var columnBottom = new Dictionary<int, float>();
        var bottom = 0f;
        foreach (var p in _nodes.Values) bottom = MathF.Max(bottom, p.Y + Spacing.Y);
        var next = 0;
        for (var i = 0; i < nodes.Length; i++)
        {
            var id = nodes[i].Id;
            if (id == null || _nodes.ContainsKey(id)) continue;
            if (depth != null)
            {
                // Columns by distance from the start; each node below the previous one in its column, by its height.
                var column = depth[i] >= 0 ? depth[i] : (depth.Max() + 1);
                columnBottom.TryGetValue(column, out var y);
                _nodes[id] = new Vector2(20 + column * (NodeWidth + Gap.X), 20 + y);
                columnBottom[column] = y + Height(DialogueEdit.Ports(nodes[i]).Count) + Gap.Y;
            }
            else
            {
                _nodes[id] = new Vector2(20 + next % 4 * Spacing.X, bottom + 20 + next / 4 * Spacing.Y);
                next++;
            }
        }
        return true;
    }

    /// <summary>Each node's distance in steps from the start (-1: unreachable).</summary>
    private static int[] Depths(DialogueAsset asset)
    {
        var nodes = asset.Nodes ?? [];
        var depth = Enumerable.Repeat(-1, nodes.Length).ToArray();
        var start = asset.Start != null ? asset.IndexOf(asset.Start) : nodes.Length > 0 ? 0 : -1;
        var queue = new Queue<int>();
        if (start >= 0)
        {
            depth[start] = 0;
            queue.Enqueue(start);
        }
        for (var i = 0; i < nodes.Length; i++)
            if (nodes[i].Entry && depth[i] < 0)
            {
                depth[i] = 0;
                queue.Enqueue(i);
            }
        while (queue.Count > 0)
        {
            var i = queue.Dequeue();
            foreach (var port in DialogueEdit.Ports(nodes[i]))
            {
                var j = asset.IndexOf(port.Target);
                if (j < 0 || depth[j] >= 0) continue;
                depth[j] = depth[i] + 1;
                queue.Enqueue(j);
            }
        }
        return depth;
    }

    /// <summary>The sidecar's JSON: <c>{ "version": 1, "nodes": { "hello": [x, y], ... } }</c>, keys sorted.</summary>
    public string ToJson()
    {
        var nodes = new JsonObject();
        foreach (var key in _nodes.Keys.Order(StringComparer.Ordinal))
            nodes[key] = new JsonArray(MathF.Round(_nodes[key].X, 1), MathF.Round(_nodes[key].Y, 1));
        return new JsonObject { ["version"] = 1, ["nodes"] = nodes }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>Reads a sidecar; malformed entries are skipped, an unreadable file gives an empty layout.</summary>
    public static DialogueLayout FromJson(string? json)
    {
        var layout = new DialogueLayout();
        if (string.IsNullOrWhiteSpace(json)) return layout;
        try
        {
            if (JsonNode.Parse(json)?["nodes"] is not JsonObject nodes) return layout;
            foreach (var (key, value) in nodes)
                if (value is JsonArray { Count: 2 } xy && xy[0] is JsonValue x && xy[1] is JsonValue y
                    && x.TryGetValue<float>(out var fx) && y.TryGetValue<float>(out var fy) && float.IsFinite(fx) && float.IsFinite(fy))
                    layout._nodes[key] = new Vector2(fx, fy);
        }
        catch (JsonException) { }
        return layout;
    }
}
