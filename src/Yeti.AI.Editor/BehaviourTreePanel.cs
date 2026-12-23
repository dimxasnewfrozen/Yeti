using System.Numerics;
using Yeti.Assets;
using Yeti.Editor;

namespace Yeti.AI.Editor;

/// <summary>
/// Window &gt; Behaviour Tree: edits a <see cref="BehaviourTree"/> asset, the one selected in Assets or run by the
/// selected entity's <see cref="BehaviourTreeRunner"/>. A node canvas (add, delete, move, connect, reorder), an
/// inspector for the selected node (with action and condition dropdowns from the registry and the loaded game types,
/// and typed parameter fields), the tree's blackboard keys and its validation errors. In Play, the selected agent's
/// nodes are coloured by state and its blackboard values are listed. Edits are undoable and saved with
/// <see cref="DataAssets.Save{T}(DataAsset{T})"/> plus a layout sidecar. Built on the public editor extension API only.
/// </summary>
internal sealed class BehaviourTreePanel : IEditorPanel
{
    public const string WindowTitle = "Behaviour Tree";

    private static readonly Color CanvasBack = new(30, 32, 38, 255);
    private static readonly Color GridLine = new(44, 47, 55, 255);
    private static readonly Color Composite = new(58, 70, 98, 255);
    private static readonly Color Decorator = new(78, 62, 96, 255);
    private static readonly Color ConditionFill = new(52, 84, 88, 255);
    private static readonly Color Leaf = new(60, 66, 74, 255);
    private static readonly Color ActionFill = new(56, 86, 60, 255);
    private static readonly Color Border = new(110, 118, 135, 255);
    private static readonly Color SelectedColor = new(255, 196, 64, 255);
    private static readonly Color Running = new(240, 150, 40, 255);
    private static readonly Color Succeeded = new(90, 200, 100, 255);
    private static readonly Color Failed = new(220, 80, 70, 255);
    private static readonly Color AbortedColor = new(170, 110, 220, 255);
    private static readonly Color Edge = new(170, 176, 190, 255);
    private static readonly Color Text = new(235, 235, 240, 255);
    private static readonly Color Dim = new(150, 150, 160, 255);
    private static readonly Color Warn = new(255, 120, 100, 255);
    private static readonly string[] KindNames = Enum.GetNames<BtNodeKind>();
    private static readonly string[] TypeNames = Enum.GetNames<BlackboardType>();

    private readonly App _app;
    private readonly DataAssets? _data;
    private readonly AssetServer? _assets;
    private readonly AIAgents? _agents;
    private readonly BehaviourRegistry _registry;
    private EditorContext _ctx = null!;
    private EditorGui _gui = null!;

    private BehaviourTreeDocument? _doc;
    private string _openPath = "";
    private string? _error;
    private string? _lastAsset;
    private Entity _lastSelected;
    private Entity _agent;
    private string? _selected;
    private string _rename = "";
    private string? _renameFor;

    // canvas
    private Vector2 _pan = new(40, 30);
    private float _zoom = 1f;
    private bool _frame = true;
    private string? _dragNode;
    private BehaviourTreeLayout? _dragBefore;
    private bool _dragMoved;
    private string? _linkFrom;
    private string? _contextNode;
    private Vector2 _contextAt;

    // caches by document version
    private int _cacheVersion = -1;
    private BehaviourTreeDocument? _cacheDoc;
    private IReadOnlyList<string> _errors = [];
    private string[] _keyItems = ["(none)"];
    private string[]? _actionNames, _conditionNames;

    public BehaviourTreePanel(App app)
    {
        _app = app;
        app.Resources.TryGet(out _data);
        app.Resources.TryGet(out _assets);
        app.Resources.TryGet(out _agents);
        _registry = _agents?.Registry ?? (app.Resources.TryGet<BehaviourRegistry>(out var r) ? r : new BehaviourRegistry());
    }

    public string Title => WindowTitle;

    private float S => _gui.UiScale;
    private float Z => _zoom * S;

    private void Record(Action apply, Action revert, object? mergeKey)
    {
        _ctx.RecordAssetEdit(apply, revert, mergeKey);
        _ctx.MarkUnsaved();
    }

    /// <summary>Writes the open tree with the scene, when it was edited.</summary>
    internal void SaveWithScene(EditorContext context)
    {
        if (_doc is { IsDirty: true } doc) Try(doc.Save);
    }

    private void Edit(Action<BehaviourTree, BehaviourTreeLayout> change, object? mergeKey = null) => _doc?.Edit(Record, change, mergeKey);

    public void Draw(EditorContext context)
    {
        _ctx = context;
        _gui = context.Gui;
        if (_data == null || _assets == null)
        {
            _gui.LabelDim("Needs AssetsPlugin (DataAssets).");
            return;
        }
        FollowSelection(context);
        _doc?.Refresh();
        DrawHeader();
        if (_doc?.Tree is not { } tree) return;
        RebuildCaches(tree);
        var live = LiveTree();

        _gui.BeginChild("##bt-left", new Vector2(230, 0), border: true);
        DrawKeys(tree);
        DrawBlackboard(live);
        DrawErrors();
        _gui.EndChild();
        _gui.SameLine();
        _gui.BeginCanvas("##bt-canvas", new Vector2(-300, 0), CanvasBack);
        DrawCanvas(tree, live);
        _gui.EndCanvas();
        _gui.SameLine();
        _gui.BeginChild("##bt-right", Vector2.Zero, border: true);
        DrawInspector(tree);
        _gui.EndChild();
    }

    // ---------------------------------------------------------------- source

    private void FollowSelection(EditorContext context)
    {
        var asset = context.SelectedAsset;
        if (asset != _lastAsset)
        {
            _lastAsset = asset;
            if (asset != null && asset.EndsWith(BehaviourTree.Suffix, StringComparison.OrdinalIgnoreCase)) Open(asset);
        }
        var selected = context.State.Selected;
        if (selected != _lastSelected)
        {
            _lastSelected = selected;
            if (selected.IsAlive && selected.TryGet<BehaviourTreeRunner>(out var runner) && runner.Tree.IsValid && _assets!.GetPath(runner.Tree.Id) is { } path)
            {
                Open(path);
                _agent = selected;
            }
        }
        if (_agent != default && !_agent.IsAlive) _agent = default;
        if (_doc != null && _agent == default) _agent = FindAgent(_doc);
    }

    /// <summary>The first entity running the open tree, or the null entity.</summary>
    private Entity FindAgent(BehaviourTreeDocument doc)
    {
        foreach (var chunk in _app.World.Query<BehaviourTreeRunner>().Chunks)
        {
            var runners = chunk.Span1;
            for (var i = 0; i < runners.Length; i++)
                if (runners[i].Tree.Id == doc.Asset.Id) return chunk.Entities[i];
        }
        return default;
    }

    private BehaviourTreeInstance? LiveTree() =>
        _agents != null && _agent.IsAlive && _agents.GetTree(_agent) is { } t && _doc != null && ReferenceEquals(t.Tree, _doc.Tree) ? t : null;

    internal void Open(string path)
    {
        if (_doc != null && string.Equals(_doc.Path, path, StringComparison.OrdinalIgnoreCase)) return;
        Try(() =>
        {
            var doc = new BehaviourTreeDocument(_data!, _assets!, path);
            _doc?.Dispose();
            _doc = doc;
            _openPath = path;
            _selected = null;
            _linkFrom = null;
            _frame = true;
            _agent = default;
        });
    }

    private void Try(Action action)
    {
        try
        {
            action();
            _error = null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            _error = e.Message;
        }
    }

    private void DrawHeader()
    {
        _gui.SetNextWidth(260);
        _gui.TextField("##bt-path", ref _openPath);
        _gui.SameLine();
        if (_gui.Button("Open")) { var p = _openPath; _doc = null; Open(p); }
        _gui.SameLine();
        if (_gui.Button("New"))
        {
            var path = _openPath.EndsWith(BehaviourTree.Suffix, StringComparison.OrdinalIgnoreCase) ? _openPath : "ai/new" + BehaviourTree.Suffix;
            Try(() =>
            {
                _doc?.Dispose();
                _doc = BehaviourTreeDocument.Create(_data!, _assets!, path);
                _openPath = path;
                _selected = null;
                _frame = true;
            });
        }
        if (_doc != null)
        {
            _gui.SameLine();
            _gui.BeginDisabled(!_doc.IsDirty);
            if (_gui.Button("Save")) Try(_doc.Save);
            _gui.SameLine();
            if (_gui.Button("Revert")) Try(_doc.Revert);
            _gui.EndDisabled();
            _gui.SameLine();
            if (_gui.Button("Auto layout")) Edit((_, layout) => layout.AutoLayout(_doc.Tree!));
            _gui.SameLine();
            if (_gui.Button("Frame")) _frame = true;
            _gui.SameLine();
            _gui.LabelDim(_doc.IsDirty ? _doc.Path + " *" : _doc.Path);
            if (_agent.IsAlive)
            {
                _gui.SameLine();
                _gui.LabelColored(Running, (LiveTree() != null ? "Live: " : "Agent: ") + _ctx.Label(_agent));
            }
        }
        else _gui.LabelDim("Select a .bt.data.json asset or an entity with a BehaviourTreeRunner, or type a path.");
        if (_error != null) _gui.LabelColored(Warn, _error);
    }

    private void RebuildCaches(BehaviourTree tree)
    {
        if (_cacheDoc == _doc && _cacheVersion == _doc!.Version) return;
        _cacheDoc = _doc;
        _cacheVersion = _doc!.Version;
        _errors = tree.Validate(_registry);
        var keys = tree.Keys ?? [];
        _keyItems = new string[keys.Length + 1];
        _keyItems[0] = "(none)";
        for (var i = 0; i < keys.Length; i++) _keyItems[i + 1] = keys[i].Name ?? "";
        _doc.EnsureLayout();
    }

    /// <summary>Registered names plus every loaded game type of the kind, sorted, without duplicates.</summary>
    internal static string[] BehaviourNames(BehaviourRegistry registry, BehaviourKind kind)
    {
        var names = new SortedSet<string>(registry.Names(kind), StringComparer.Ordinal);
        foreach (var type in BehaviourRegistry.FindTypes(kind))
        {
            var registered = false;
            foreach (var n in registry.Names(kind))
                if (registry.Resolve(kind, n) == type) { registered = true; break; }
            if (!registered) names.Add(GameTypes.NameOf(type));
        }
        return names.ToArray();
    }

    // ---------------------------------------------------------------- left: keys, blackboard, errors

    private void DrawKeys(BehaviourTree tree)
    {
        if (!_gui.CollapsingHeader("Blackboard keys")) return;
        var keys = tree.Keys ?? [];
        for (var i = 0; i < keys.Length; i++)
        {
            var def = keys[i];
            var name = def.Name ?? "";
            _gui.PushId(i);
            var buffer = _renameFor == "key:" + name ? _rename : name;
            _gui.SetNextWidth(110);
            if (_gui.TextField("##name", ref buffer)) { _renameFor = "key:" + name; _rename = buffer; }
            if (_gui.IsItemDeactivatedAfterEdit && _renameFor == "key:" + name)
            {
                var newName = _rename;
                _renameFor = null;
                if (newName != name) Edit((t, _) => BehaviourTreeEdit.RenameKey(t, name, newName, _registry));
            }
            _gui.SameLine();
            var type = (int)def.Type;
            _gui.SetNextWidth(70);
            if (_gui.Combo("##type", ref type, TypeNames)) Edit((t, _) => BehaviourTreeEdit.SetKey(t, name, def with { Type = (BlackboardType)type, Default = null }));
            _gui.SameLine();
            if (_gui.SmallButton("x")) Edit((t, _) => BehaviourTreeEdit.RemoveKey(t, name));
            var shared = def.Shared;
            if (_gui.Checkbox("Shared", ref shared)) Edit((t, _) => BehaviourTreeEdit.SetKey(t, name, def with { Shared = shared }));
            if (def.Type != BlackboardType.Entity)
            {
                _gui.SameLine();
                var value = def.Default ?? "";
                _gui.SetNextWidth(100);
                if (_gui.TextField("Default", ref value)) Edit((t, _) => BehaviourTreeEdit.SetKey(t, name, def with { Default = value.Length == 0 ? null : value }), ("key-default", name));
            }
            _gui.PopId();
        }
        if (_gui.Button("Add key")) Edit((t, _) => BehaviourTreeEdit.AddKey(t, "key", BlackboardType.Bool));
    }

    private void DrawBlackboard(BehaviourTreeInstance? live)
    {
        if (!_gui.CollapsingHeader("Blackboard values")) return;
        if (_agents == null || !_agent.IsAlive || !_agents.TryGetBlackboard(_agent, out var bb))
        {
            _gui.LabelDim("Select an agent in Play.");
            return;
        }
        for (var i = 0; i < bb.Count; i++)
            _gui.Label(bb.NameOf(i) + " = " + bb.FormatValue(i));
        if (live != null) _gui.LabelDim("Status: " + live.Status + ", tick " + live.TickCount);
    }

    private void DrawErrors()
    {
        if (_errors.Count == 0)
        {
            _gui.LabelColored(Succeeded, "Valid");
            return;
        }
        if (!_gui.CollapsingHeader("Errors (" + _errors.Count + ")")) return;
        foreach (var e in _errors) _gui.LabelWrapped(e);
    }

    // ---------------------------------------------------------------- canvas

    private Vector2 Local(Vector2 graph) => (graph + _pan) * Z;

    private void DrawCanvas(BehaviourTree tree, BehaviourTreeInstance? live)
    {
        var doc = _doc!;
        var layout = doc.Layout;
        var size = _gui.CanvasSize;
        if (_frame) Frame(tree, layout, size);
        var s = Z;
        var hovered = _gui.CanvasHovered;
        var mouse = _gui.CanvasMouse;

        var step = 40f * s;
        var off = new Vector2(Mod(_pan.X * s, step), Mod(_pan.Y * s, step));
        for (var x = off.X; x < size.X; x += step) _gui.CanvasLine(new Vector2(x, 0), new Vector2(x, size.Y), GridLine);
        for (var y = off.Y; y < size.Y; y += step) _gui.CanvasLine(new Vector2(0, y), new Vector2(size.X, y), GridLine);

        var nodes = tree.Nodes ?? [];
        var nodeSize = BehaviourTreeLayout.NodeSize * s;
        // Edges: parent's bottom to each child's top, numbered in priority order.
        foreach (var n in nodes)
        {
            if (n.Id == null || n.Children == null) continue;
            var a = Local(layout.Get(n.Id)) + new Vector2(nodeSize.X / 2, nodeSize.Y);
            for (var c = 0; c < n.Children.Length; c++)
            {
                if (!layout.TryGet(n.Children[c], out var cp)) continue;
                var b = Local(cp) + new Vector2(nodeSize.X / 2, 0);
                var active = live != null && live.GetState(n.Children[c]) == BtNodeState.Running;
                var mid = (a.Y + b.Y) / 2;
                var color = active ? Running : Edge;
                _gui.CanvasLine(a, new Vector2(a.X, mid), color, active ? 2.5f : 1.5f);
                _gui.CanvasLine(new Vector2(a.X, mid), new Vector2(b.X, mid), color, active ? 2.5f : 1.5f);
                _gui.CanvasLine(new Vector2(b.X, mid), b, color, active ? 2.5f : 1.5f);
                if (n.Children.Length > 1) _gui.CanvasText(new Vector2(b.X + 3, mid + 2), Dim, (c + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        if (_linkFrom != null)
        {
            var a = Local(layout.Get(_linkFrom)) + new Vector2(nodeSize.X / 2, nodeSize.Y);
            _gui.CanvasLine(a, mouse, SelectedColor, 2f);
            if (_gui.IsMouseClicked(EditorMouseButton.Right)) _linkFrom = null;
        }

        var nodeHovered = false;
        for (var i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Id is not { } id) continue;
            _gui.PushId(i);
            DrawNode(tree, nodes[i], id, layout, live, ref nodeHovered);
            _gui.PopId();
        }

        if (_dragNode != null && !_gui.IsMouseDown(EditorMouseButton.Left))
        {
            doc.EndLayoutChange(Record, _dragBefore!, _dragMoved);
            _dragNode = null;
            _dragBefore = null;
        }

        if (hovered && !nodeHovered)
        {
            if (_gui.IsMouseClicked(EditorMouseButton.Left))
            {
                _linkFrom = null;
                _selected = null;
            }
            if (_gui.IsMouseDown(EditorMouseButton.Middle)) _pan += _gui.MouseDelta / s;
            if (_gui.MouseWheel != 0)
            {
                var under = mouse / s - _pan;
                _zoom = Math.Clamp(_zoom * MathF.Pow(1.15f, _gui.MouseWheel), 0.3f, 2.5f);
                _pan = mouse / Z - under;
            }
            if (_gui.IsMouseClicked(EditorMouseButton.Right) && _linkFrom == null)
            {
                _contextNode = null;
                _contextAt = mouse / s - _pan - BehaviourTreeLayout.NodeSize / 2;
                _gui.OpenPopup("bt-menu");
            }
        }
        DrawMenu(tree);
        _gui.CanvasText(new Vector2(6, size.Y - 20 * S), Dim,
            _linkFrom != null ? "Click the new child; right-click to cancel." : "Right-click: add, connect, delete. Drag: move. Middle-drag: pan. Wheel: zoom.");
    }

    private void DrawNode(BehaviourTree tree, in BtNode node, string id, BehaviourTreeLayout layout, BehaviourTreeInstance? live, ref bool hovered)
    {
        var s = Z;
        var min = Local(layout.Get(id));
        var max = min + BehaviourTreeLayout.NodeSize * s;
        var state = live?.GetState(id) ?? BtNodeState.Inactive;
        var fresh = live != null && live.IndexOf(id) is var li && li >= 0 && live.LastTicked(li) == live.TickCount;
        var fill = node.Kind switch
        {
            _ when BtNode.IsComposite(node.Kind) => Composite,
            _ when BtNode.IsDecorator(node.Kind) => Decorator,
            _ when BtNode.IsCondition(node.Kind) => ConditionFill,
            BtNodeKind.Action => ActionFill,
            _ => Leaf,
        };
        _gui.CanvasRectFilled(min, max, fill, 6f * s);
        var stateColor = state switch
        {
            BtNodeState.Running => Running,
            BtNodeState.Success => Succeeded,
            BtNodeState.Failure => Failed,
            BtNodeState.Aborted => AbortedColor,
            _ => default,
        };
        if (stateColor.A > 0) _gui.CanvasRectFilled(min, new Vector2(min.X + 6 * s, max.Y), fresh ? stateColor : stateColor with { A = 110 }, 3f * s);
        var isSelected = _selected == id;
        var isRoot = tree.Root == id;
        _gui.CanvasRect(min, max, isSelected ? SelectedColor : state == BtNodeState.Running ? Running : Border, isSelected || state == BtNodeState.Running ? 2.5f : 1f, 6f * s);
        if (isRoot) _gui.CanvasCircleFilled(new Vector2(max.X - 8 * s, min.Y + 8 * s), 3.5f * s, SelectedColor);
        _gui.CanvasText(min + new Vector2(10, 4) * s, Text, NodeTitle(node));
        _gui.CanvasText(min + new Vector2(10, 22) * s, Dim, Subtitle(node));
        if (node.Abort != BtAbort.None) _gui.CanvasText(new Vector2(max.X - 30 * s, max.Y - 18 * s), Warn, node.Abort == BtAbort.Both ? "abort" : node.Abort == BtAbort.Self ? "self" : "lower");

        _gui.CanvasHandle("##node", min, max);
        if (_gui.IsItemHovered) hovered = true;
        if (_gui.IsItemClicked(EditorMouseButton.Left))
        {
            if (_linkFrom != null)
            {
                var parent = _linkFrom;
                if (BehaviourTreeEdit.CanConnect(tree, parent, id, out var reason)) Edit((t, _) => BehaviourTreeEdit.Connect(t, parent, id));
                else _ctx.SetStatus(reason);
                _linkFrom = null;
            }
            _selected = id;
        }
        if (_gui.IsItemActive && _linkFrom == null && _gui.IsMouseDown(EditorMouseButton.Left) && _gui.MouseDelta != Vector2.Zero)
        {
            if (_dragNode == null)
            {
                _dragNode = id;
                _dragBefore = _doc!.BeginLayoutChange();
                _dragMoved = false;
            }
            if (_dragNode == id)
            {
                var l = _doc!.Layout;
                l.Set(id, l.Get(id) + _gui.MouseDelta / Z);
                _dragMoved = true;
            }
        }
        if (_gui.IsItemClicked(EditorMouseButton.Right))
        {
            _contextNode = id;
            _selected = id;
            _gui.OpenPopup("bt-menu");
        }
    }

    internal static string NodeTitle(in BtNode node) => node.Kind switch
    {
        BtNodeKind.Action or BtNodeKind.Condition => node.Name ?? "(unset)",
        _ => node.Kind.ToString(),
    };

    internal static string Subtitle(in BtNode node)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return node.Kind switch
        {
            BtNodeKind.BlackboardCondition => $"{node.Key} {node.Op} {node.Value}".TrimEnd(),
            BtNodeKind.SetBlackboard => $"{node.Key} = {(string.IsNullOrEmpty(node.Value) ? "(unset)" : node.Value)}",
            BtNodeKind.Wait => node.RandomDeviation > 0 ? string.Format(inv, "{0:0.##} ± {1:0.##} s", node.Seconds, node.RandomDeviation) : string.Format(inv, "{0:0.##} s", node.Seconds),
            BtNodeKind.Cooldown or BtNodeKind.TimeLimit => string.Format(inv, "{0:0.##} s", node.Seconds),
            BtNodeKind.Repeat => node.Count > 0 ? "× " + node.Count.ToString(inv) : "forever",
            BtNodeKind.Parallel => node.Policy.ToString(),
            BtNodeKind.Log => node.Value ?? "",
            _ => node.Id ?? "",
        };
    }

    private void DrawMenu(BehaviourTree tree)
    {
        if (!_gui.BeginPopup("bt-menu")) return;
        if (_contextNode is { } node && tree.FindNode(node) >= 0)
        {
            var max = BtNode.MaxChildren(tree.Nodes![tree.FindNode(node)].Kind);
            var count = tree.Nodes[tree.FindNode(node)].Children?.Length ?? 0;
            if (_gui.BeginMenu("Add child", count < max))
            {
                foreach (var kind in Enum.GetValues<BtNodeKind>())
                    if (_gui.MenuItem(kind.ToString()))
                    {
                        string? created = null;
                        Edit((t, l) =>
                        {
                            created = BehaviourTreeEdit.AddNode(t, kind, node);
                            var at = l.Get(node);
                            l.Set(created, at + new Vector2(count * (BehaviourTreeLayout.NodeSize.X + BehaviourTreeLayout.Gap.X), BehaviourTreeLayout.NodeSize.Y + BehaviourTreeLayout.Gap.Y));
                        });
                        _selected = created;
                    }
                _gui.EndMenu();
            }
            if (_gui.MenuItem("Connect child...", count < max)) _linkFrom = node;
            var parent = BehaviourTreeEdit.ParentOf(tree, node);
            if (_gui.MenuItem("Set as root", tree.Root != node)) Edit((t, _) => BehaviourTreeEdit.SetRoot(t, node));
            if (_gui.MenuItem("Disconnect from parent", parent != null)) Edit((t, _) => BehaviourTreeEdit.Disconnect(t, node));
            if (parent != null)
            {
                var siblings = tree.Nodes[tree.FindNode(parent)].Children!;
                var at = Array.IndexOf(siblings, node);
                if (_gui.MenuItem("Move earlier", at > 0)) Edit((t, _) => BehaviourTreeEdit.MoveChild(t, parent, at, at - 1));
                if (_gui.MenuItem("Move later", at < siblings.Length - 1)) Edit((t, _) => BehaviourTreeEdit.MoveChild(t, parent, at, at + 1));
            }
            _gui.Separator();
            if (_gui.MenuItem("Delete"))
            {
                Edit((t, l) =>
                {
                    BehaviourTreeEdit.DeleteNode(t, node);
                    l.Remove(node);
                });
                if (_selected == node) _selected = null;
            }
        }
        else if (_gui.BeginMenu("Add node"))
        {
            foreach (var kind in Enum.GetValues<BtNodeKind>())
                if (_gui.MenuItem(kind.ToString()))
                {
                    string? created = null;
                    var at = _contextAt;
                    Edit((t, l) =>
                    {
                        created = BehaviourTreeEdit.AddNode(t, kind);
                        l.Set(created, at);
                    });
                    _selected = created;
                }
            _gui.EndMenu();
        }
        _gui.EndPopup();
    }

    private void Frame(BehaviourTree tree, BehaviourTreeLayout layout, Vector2 size)
    {
        _frame = false;
        var lo = new Vector2(float.MaxValue);
        var hi = new Vector2(float.MinValue);
        foreach (var n in tree.Nodes ?? [])
        {
            if (n.Id == null || !layout.TryGet(n.Id, out var p)) continue;
            lo = Vector2.Min(lo, p);
            hi = Vector2.Max(hi, p + BehaviourTreeLayout.NodeSize);
        }
        if (lo.X > hi.X) { _pan = new Vector2(40, 30); _zoom = 1f; return; }
        var margin = new Vector2(30);
        var extent = hi - lo + margin * 2;
        _zoom = Math.Clamp(MathF.Min(size.X / (extent.X * S), (size.Y - 24 * S) / (extent.Y * S)), 0.3f, 1f);
        _pan = margin - lo + (size / Z - extent) * 0.5f * new Vector2(1, 0);
    }

    private static float Mod(float a, float b) => a - b * MathF.Floor(a / b);

    // ---------------------------------------------------------------- inspector

    private void DrawInspector(BehaviourTree tree)
    {
        var index = tree.FindNode(_selected);
        if (index < 0)
        {
            _gui.LabelDim("Select a node. Right-click the canvas to add one.");
            return;
        }
        var node = tree.Nodes![index];
        var id = node.Id!;
        _gui.PushId(id);

        var buffer = _renameFor == "node:" + id ? _rename : id;
        if (_gui.TextField("Id", ref buffer)) { _renameFor = "node:" + id; _rename = buffer; }
        if (_gui.IsItemDeactivatedAfterEdit && _renameFor == "node:" + id)
        {
            var newId = _rename;
            _renameFor = null;
            if (newId != id && tree.FindNode(newId) < 0 && newId.Trim().Length > 0)
            {
                Edit((t, l) =>
                {
                    BehaviourTreeEdit.Rename(t, id, newId);
                    l.Rename(id, newId.Trim());
                });
                _selected = newId.Trim();
            }
        }
        var kind = (int)node.Kind;
        if (_gui.Combo("Kind", ref kind, KindNames)) Edit((t, _) => BehaviourTreeEdit.SetKind(t, id, (BtNodeKind)kind));
        if (tree.Root == id) _gui.LabelColored(SelectedColor, "Root");

        switch (node.Kind)
        {
            case BtNodeKind.Parallel:
                var policy = node.Policy;
                if (_gui.EnumField("Policy", ref policy)) Set(id, n => n.Policy = policy);
                break;
            case BtNodeKind.RandomSelector:
                DrawWeights(id, node);
                break;
            case BtNodeKind.Repeat:
                var count = node.Count;
                if (_gui.IntField("Count (0: forever)", ref count, 0.2f, 0, 100000)) Set(id, n => n.Count = count, "count");
                break;
            case BtNodeKind.Cooldown:
            case BtNodeKind.TimeLimit:
            case BtNodeKind.Wait:
                var seconds = node.Seconds;
                if (_gui.FloatField("Seconds", ref seconds, 0.05f, 0f, 100000f)) Set(id, n => n.Seconds = seconds, "seconds");
                if (node.Kind == BtNodeKind.Wait)
                {
                    var dev = node.RandomDeviation;
                    if (_gui.FloatField("Random ±", ref dev, 0.05f, 0f, 100000f)) Set(id, n => n.RandomDeviation = dev, "deviation");
                }
                break;
            case BtNodeKind.BlackboardCondition:
            case BtNodeKind.SetBlackboard:
                DrawKeyField("Key", node.Key, key => Set(id, n => n.Key = key));
                if (node.Kind == BtNodeKind.BlackboardCondition)
                {
                    var op = node.Op;
                    if (_gui.EnumField("Op", ref op)) Set(id, n => n.Op = op);
                }
                var value = node.Value ?? "";
                if (_gui.TextField("Value", ref value)) Set(id, n => n.Value = value.Length == 0 ? null : value, "value");
                break;
            case BtNodeKind.Log:
                var message = node.Value ?? "";
                if (_gui.TextField("Message", ref message)) Set(id, n => n.Value = message, "message");
                break;
        }
        if (node.Kind is BtNodeKind.Action or BtNodeKind.Condition) DrawBehaviour(id, node);
        if (BtNode.IsCondition(node.Kind))
        {
            var abort = node.Abort;
            if (_gui.EnumField("Abort", ref abort)) Set(id, n => n.Abort = abort);
        }
        var comment = node.Comment ?? "";
        if (_gui.TextField("Comment", ref comment)) Set(id, n => n.Comment = comment.Length == 0 ? null : comment, "comment");
        _gui.PopId();
    }

    private void Set(string id, Action<Box> change, string? field = null)
    {
        Edit((t, _) =>
        {
            var i = t.FindNode(id);
            if (i < 0) return;
            var box = new Box { Node = t.Nodes![i] };
            change(box);
            t.Nodes[i] = box.Node;
        }, field == null ? null : (id, field));
    }

    /// <summary>A node being changed by an inspector field.</summary>
    private sealed class Box
    {
        public BtNode Node;
        public BtParallelPolicy Policy { set => Node.Policy = value; }
        public int Count { set => Node.Count = value; }
        public float Seconds { set => Node.Seconds = value; }
        public float RandomDeviation { set => Node.RandomDeviation = value; }
        public string? Key { set => Node.Key = value; }
        public BtCompare Op { set => Node.Op = value; }
        public string? Value { set => Node.Value = value; }
        public BtAbort Abort { set => Node.Abort = value; }
        public string? Comment { set => Node.Comment = value; }
        public string? Name { set => Node.Name = value; }
        public float[]? Weights { set => Node.Weights = value; }
    }

    private void DrawWeights(string id, in BtNode node)
    {
        var children = node.Children ?? [];
        for (var c = 0; c < children.Length; c++)
        {
            var w = node.Weights != null && c < node.Weights.Length ? node.Weights[c] : 1f;
            var at = c;
            if (_gui.FloatField("Weight " + children[c], ref w, 0.05f, 0f, 1000f))
            {
                var count = children.Length;
                Set(id, n =>
                {
                    var weights = new float[count];
                    for (var i = 0; i < count; i++) weights[i] = n.Node.Weights != null && i < n.Node.Weights.Length ? n.Node.Weights[i] : 1f;
                    weights[at] = w;
                    n.Weights = weights;
                }, "weight" + at);
            }
        }
    }

    private void DrawKeyField(string label, string? current, Action<string?> set)
    {
        var index = Math.Max(0, Array.IndexOf(_keyItems, current ?? "\0"));
        if (_gui.Combo(label, ref index, _keyItems)) set(index == 0 ? null : _keyItems[index]);
    }

    private void DrawBehaviour(string id, in BtNode node)
    {
        var kind = node.Kind == BtNodeKind.Action ? BehaviourKind.Action : BehaviourKind.Condition;
        var names = kind == BehaviourKind.Action
            ? _actionNames ??= BehaviourNames(_registry, BehaviourKind.Action)
            : _conditionNames ??= BehaviourNames(_registry, BehaviourKind.Condition);
        var index = Array.IndexOf(names, node.Name);
        var items = index >= 0 || node.Name == null ? names : [.. names, node.Name];
        if (index < 0 && node.Name != null) index = items.Length - 1;
        if (_gui.Combo(kind == BehaviourKind.Action ? "Action" : "Condition", ref index, items)) { var name = items[index]; Set(id, n => n.Name = name); }
        if (_gui.SmallButton("Refresh list")) _actionNames = _conditionNames = null;
        var type = _registry.Resolve(kind, node.Name);
        if (type == null)
        {
            _gui.LabelColored(Warn, "Unknown " + kind.ToString().ToLowerInvariant());
            return;
        }
        _gui.Separator();
        foreach (var p in BehaviourRegistry.ParametersOf(type))
            DrawParameter(id, node, p);
    }

    private void DrawParameter(string id, in BtNode node, BehaviourParameter p)
    {
        var text = BehaviourTreeEdit.GetParam(node, p.Name);
        var shown = text ?? p.Default;
        var name = p.Name;
        void Commit(string? value) => Edit((t, _) => BehaviourTreeEdit.SetParam(t, id, name, value), (id, "param", name));
        BehaviourRegistry.TryParse(p.Type, shown, out var parsed);
        if (p.IsKey)
        {
            DrawKeyField(p.Name, shown.Length == 0 ? null : shown, key => Commit(key ?? ""));
        }
        else if (p.Type == typeof(bool))
        {
            var b = parsed is true;
            if (_gui.Checkbox(p.Name, ref b)) Commit(b ? "true" : "false");
        }
        else if (p.Type == typeof(int))
        {
            var n = parsed is int i ? i : 0;
            if (_gui.IntField(p.Name, ref n)) Commit(BehaviourRegistry.Format(n));
        }
        else if (p.Type == typeof(float) || p.Type == typeof(double))
        {
            var f = parsed switch { float x => x, double d => (float)d, _ => 0f };
            if (_gui.FloatField(p.Name, ref f, 0.05f)) Commit(BehaviourRegistry.Format(f));
        }
        else if (p.Type == typeof(Vector3))
        {
            var v = parsed is Vector3 x ? x : default;
            if (_gui.VectorField(p.Name, ref v)) Commit(BehaviourRegistry.Format(v));
        }
        else if (p.Type == typeof(Vector2))
        {
            var v = parsed is Vector2 x ? x : default;
            if (_gui.VectorField(p.Name, ref v)) Commit(BehaviourRegistry.Format(v));
        }
        else if (p.Type.IsEnum)
        {
            var values = Enum.GetNames(p.Type);
            var i = Math.Max(0, Array.FindIndex(values, v => string.Equals(v, shown, StringComparison.OrdinalIgnoreCase)));
            if (_gui.Combo(p.Name, ref i, values)) Commit(values[i]);
        }
        else
        {
            var s = shown;
            if (_gui.TextField(p.Name, ref s)) Commit(s);
        }
        if (text != null)
        {
            _gui.SameLine();
            if (_gui.SmallButton("reset##" + p.Name)) Commit(null);
        }
    }
}
