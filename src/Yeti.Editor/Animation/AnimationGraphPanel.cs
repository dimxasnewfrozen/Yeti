using System.Numerics;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// Window &gt; Animation Graph: edits an <see cref="AnimationGraph"/> asset, the one selected in Assets or played by the
/// selected entity's <see cref="AnimationGraphPlayer"/>. A node canvas per layer (states, transitions as arrows, the Any
/// State node and the entry marker), a layer list with weight, blend mode and a bone-tree mask picker, blend tree
/// editors with a live weight preview, and the character's <see cref="AnimationParameters"/>. While the character's
/// graph runs, the current state is highlighted with its transition's progress, and states can be played and scrubbed.
/// Edits are undoable (the editor's history) and saved with <see cref="DataAssets.Save{T}"/> plus a layout sidecar
/// (<see cref="GraphLayout"/>). Built on <see cref="EditorGui"/> only, like a game's panel.
/// </summary>
internal sealed class AnimationGraphPanel : IEditorPanel
{
    public const string WindowTitle = "Animation Graph";

    private static readonly Vector2 NodeSize = new(150, 38);
    private static Color CanvasBack => EditorTheme.Current.Graph.Back;
    private static Color GridLine => EditorTheme.Current.Graph.Grid;
    private static Color NodeFill => EditorTheme.Current.Graph.Node;
    private static Color NodeTree => EditorTheme.Current.Graph.TreeNode;
    private static Color NodeBorder => EditorTheme.Current.Graph.Border;
    private static Color Selected => EditorTheme.Current.Graph.Selected;
    private static Color Active => EditorTheme.Current.Graph.Active;
    private static Color Next => EditorTheme.Current.Graph.Next;
    private static Color AnyFill => EditorTheme.Current.Graph.AnyState;
    private static Color EntryFill => EditorTheme.Current.Graph.Entry;
    private static Color Edge => EditorTheme.Current.Graph.Edge;
    private static Color Text => EditorTheme.Current.Graph.Text;
    private static Color Dim => EditorTheme.Current.Graph.Dim;
    private static Color Warn => EditorTheme.Current.Graph.Warning;
    private static readonly string[] MotionKinds = ["Clip", "Blend tree"];

    private readonly Dictionary<string, AnimationGraphDocument> _docs = new(StringComparer.OrdinalIgnoreCase);
    private readonly AnimationParametersUi _parametersUi = new();
    private readonly List<string> _scratch = [];
    private EditorContext _ctx = null!;
    private EditorGui _gui = null!;
    private readonly DataAssets? _data;
    private readonly AssetServer? _assets;
    private readonly Animators? _animators;
    private readonly Models? _models;

    private AnimationGraphDocument? _doc;
    private Entity _entity; // the character: clips, bones, parameters and live state
    private Entity _lastSelected;
    private string? _lastAsset;
    private string _openPath = "";
    private bool _openMenu;
    private string? _error;
    private int _layer;

    /// <summary>What is selected on the canvas.</summary>
    private enum Sel { None, State, Transition, Any, Entry, Tree }
    private Sel _sel;
    private string? _selState;
    private int _selTransition = -1;
    private string? _selTree;

    // canvas interaction
    private Vector2 _pan;
    private float _zoom = 1f;
    private bool _frame = true; // fit the layer's nodes into the canvas on the next draw
    private string? _dragNode;
    private GraphLayout? _dragBefore;
    private bool _dragMoved;
    private string? _linkFrom;
    private string? _contextNode;
    private int _contextEdge = -1;
    private Vector2 _contextAt;

    // caches, rebuilt when the document, the character or its clips change
    private int _cacheVersion = -1;
    private AnimationGraphDocument? _cacheDoc;
    private Entity _cacheEntity;
    private int _cacheClips = -1, _cacheParams = -1;
    private string[] _clipItems = ["(none)"];
    private string[] _paramItems = [];
    private string[] _stateItems = [];
    private string[] _fromItems = [];
    private string[] _treeItems = [];
    private string[] _motionItems = ["(none)"];
    private BoneTree? _bones;
    private Entity _bonesEntity;
    private int _bonesCount;

    // text fields committed on Enter or focus loss
    private string? _editKey;
    private string _editBuf = "";

    // blend tree preview
    private Vector2 _preview;
    private float[] _weights = new float[8];
    private float[] _thresholds = new float[8];
    private Vector2[] _points = new Vector2[8];
    private int _dragPoint = -1;

    private readonly App _app;

    public AnimationGraphPanel(App app)
    {
        _app = app;
        var res = app.Resources;
        _data = res.TryGet<DataAssets>(out var d) ? d : null;
        _assets = res.TryGet<AssetServer>(out var a) ? a : null;
        _animators = res.TryGet<Animators>(out var an) ? an : null;
        _models = res.TryGet<Models>(out var m) ? m : null;
    }

    public string Title => WindowTitle;

    /// <summary>The open document (for the editor checks), or null.</summary>
    internal AnimationGraphDocument? Document => _doc;

    /// <summary>Test support (editor checks): selects a state, a transition by index, a blend tree, or the Any State node.</summary>
    internal void SelectForCheck(string? state = null, int transition = -1, string? tree = null, bool any = false)
    {
        if (state != null) SelectState(state);
        else if (transition >= 0) SelectTransition(transition);
        else if (tree != null) SelectTree(tree);
        else if (any) { ClearSelection(); _sel = Sel.Any; }
        else ClearSelection();
    }

    /// <summary>The character's skeleton as the mask picker shows it, or null without a posed character.</summary>
    internal BoneTree? CharacterBones => Bones();

    /// <summary>Uses <paramref name="entity"/> as the character (clips, bones, parameters, live state).</summary>
    internal void SetCharacter(Entity entity) => _entity = entity;

    /// <summary>Opens a graph asset (relative to the asset root); null when it couldn't be opened (see the panel's error line).</summary>
    internal AnimationGraphDocument? Open(string path)
    {
        if (_data == null || _assets == null) return null;
        path = Relative(path);
        if (_doc != null && string.Equals(_doc.Path, path, StringComparison.OrdinalIgnoreCase)) return _doc;
        try
        {
            if (!_docs.TryGetValue(path, out var doc))
            {
                doc = new AnimationGraphDocument(_data, _assets, path) { Changed = () => Changed?.Invoke() };
                if (doc.Graph == null)
                {
                    doc.Dispose();
                    _error = $"{path} isn't an animation graph.";
                    return null;
                }
                _docs[path] = doc; // kept open: the undo history may still refer to it
            }
            _doc = doc;
            _openPath = path;
            _error = null;
            _layer = 0;
            ClearSelection();
            _frame = true;
            _entity = FindCharacter(doc);
            return doc;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _error = $"Couldn't open {path}: {e.Message}";
            return null;
        }
    }

    /// <summary>Called when a graph was edited: the editor shows that there is something to save.</summary>
    internal Action? Changed { get; set; }

    /// <summary>Writes every open graph that has unsaved changes, with the scene.</summary>
    internal void SaveAll(EditorContext context)
    {
        foreach (var doc in _docs.Values)
        {
            if (!doc.IsDirty) continue;
            try { doc.Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { context.SetStatus(_error = $"Saving {doc.Path} failed: {e.Message}"); }
        }
    }

    /// <summary>An asset path relative to the asset root with forward slashes (asset keys may be absolute).</summary>
    private string Relative(string path)
    {
        path = path.Trim();
        if (_assets != null && Path.IsPathRooted(path))
        {
            var rel = Path.GetRelativePath(_assets.Root, path);
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel)) path = rel;
        }
        return path.Replace('\\', '/');
    }

    public void Draw(EditorContext context)
    {
        _ctx = context;
        _gui = context.Gui;
        if (_data == null || _assets == null)
        {
            _gui.LabelDim("Needs AssetsPlugin (DataAssets).");
            return;
        }
        FollowSelection(context.State);
        _doc?.Refresh();
        if (_entity != default && !_entity.IsAlive) _entity = _doc != null ? FindCharacter(_doc) : default;

        DrawHeader();
        if (_doc?.Graph is not { } graph) return;
        if (graph.Layers is not { Length: > 0 })
        {
            _gui.LabelDim("The graph has no layers.");
            if (_gui.Button("Add a base layer")) _doc.Edit(History, (g, _) => GraphEdit.AddLayer(g, "Base"));
            return;
        }
        _layer = Math.Clamp(_layer, 0, graph.Layers.Length - 1);
        RebuildCaches(graph);

        _gui.BeginChild("##left", new Vector2(270, 0), border: true);
        DrawLayers(graph);
        DrawTreeList(graph);
        DrawParameters();
        _gui.EndChild();
        _gui.SameLine();
        _gui.BeginCanvas("##canvas", new Vector2(-310, 0), CanvasBack);
        DrawCanvas(graph);
        _gui.EndCanvas();
        _gui.SameLine();
        _gui.BeginChild("##right", Vector2.Zero, border: true);
        DrawInspector(graph);
        _gui.EndChild();
    }

    // ---------------------------------------------------------------- source

    private void FollowSelection(EditorState state)
    {
        var asset = state.SelectedAsset;
        if (asset != _lastAsset)
        {
            _lastAsset = asset;
            if (asset != null && asset.EndsWith(AnimationGraph.Suffix, StringComparison.OrdinalIgnoreCase)) Open(asset);
        }
        var selected = state.Selected;
        if (selected == _lastSelected) return;
        _lastSelected = selected;
        if (!selected.IsAlive) return;
        if (selected.TryGet<AnimationGraphPlayer>(out var player) && player.Graph.IsValid && _assets!.GetPath(player.Graph.Id) is { } path)
        {
            Open(path);
            _entity = selected;
        }
        else if (selected.Has<Animator>()) _entity = selected; // a character to preview clips and bones with
    }

    /// <summary>The first entity playing <paramref name="doc"/>'s graph, or the null entity.</summary>
    private Entity FindCharacter(AnimationGraphDocument doc)
    {
        foreach (var chunk in _app.World.Query<AnimationGraphPlayer>().Chunks)
        {
            var players = chunk.Span1;
            for (var i = 0; i < players.Length; i++)
                if (players[i].Graph.Id == doc.Asset.Id) return chunk.Entities[i];
        }
        return _entity.IsAlive && _entity.Has<Animator>() ? _entity : default;
    }

    private void DrawHeader()
    {
        if (_doc != null)
        {
            _gui.Label(_doc.Path);
            _gui.SameLine();
            if (_gui.SmallButton(_doc.IsDirty ? "Save*" : "Save")) Try(() => { _doc.Save(); _ctx.SetStatus("Saved " + _doc.Path); });
            _gui.Tooltip("Writes the graph and its layout sidecar (" + _doc.LayoutPath + ").");
            _gui.SameLine();
            _gui.BeginDisabled(!_doc.IsDirty);
            if (_gui.SmallButton("Revert")) Try(_doc.Revert);
            _gui.EndDisabled();
            _gui.SameLine();
            if (_entity.IsAlive)
            {
                _gui.LabelDim("character: " + _ctx.Label(_entity));
                if (_entity.Has<Animator>() && !_entity.Has<AnimationGraphPlayer>())
                {
                    _gui.SameLine();
                    if (_gui.SmallButton("Play this graph on it")) PlayOnCharacter();
                }
            }
            else _gui.LabelDim("no character selected: select one with an Animator for clips, bones and live state");
        }
        // For a character without a graph yet: a name after its model.
        if (_openPath.Length == 0 && _entity.IsAlive && _entity.TryGet<Animator>(out var animator) && !_entity.Has<AnimationGraphPlayer>()
            && _assets?.GetPath(animator.Animations.Id) is { } model)
            _openPath = Path.GetFileNameWithoutExtension(model) + AnimationGraph.Suffix;
        _gui.SetNextWidth(260);
        _gui.TextField("##open", ref _openPath, 260);
        _gui.SameLine();
        if (_gui.SmallButton("Open")) Open(_openPath);
        _gui.SameLine();
        if (_gui.SmallButton("New")) CreateGraph(_openPath);
        _gui.Tooltip("Creates a graph with one layer at the path (" + AnimationGraph.Suffix + ") and opens it. The selected character plays it, if it has no graph yet.");
        if (_error != null) _gui.LabelColored(Warn, _error);
        if (_doc == null) _gui.LabelDim("Select a " + AnimationGraph.Suffix + " in Assets, or an entity with an AnimationGraphPlayer.");
    }

    /// <summary>Gives the open graph to the selected character, when it has none.</summary>
    private void PlayOnCharacter()
    {
        if (_doc != null && _entity.IsAlive && _entity.Has<Animator>() && !_entity.Has<AnimationGraphPlayer>())
            _ctx.SetComponent(_entity, new AnimationGraphPlayer(_data!.LoadNow<AnimationGraph>(_doc.Path)));
    }

    private void CreateGraph(string path)
    {
        path = path.Replace('\\', '/').Trim();
        if (path.Length == 0) { _error = "Type a path first, e.g. characters/hero" + AnimationGraph.Suffix; return; }
        if (!path.EndsWith(AnimationGraph.Suffix, StringComparison.OrdinalIgnoreCase)) path += AnimationGraph.Suffix;
        if (File.Exists(Path.Combine(_assets!.Root, path))) { _error = path + " already exists: Open it instead."; return; }
        Try(() =>
        {
            var graph = new AnimationGraph { Layers = [new AnimationLayer { Name = "Base", States = [], Transitions = [] }] };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_assets.Root, path)) ?? _assets.Root);
            var id = _data!.Create(typeof(AnimationGraph), path, graph);
            Open(path);
            _assets.Release(id);
            PlayOnCharacter();
        });
    }

    private void Try(Action action)
    {
        try
        {
            action();
            _error = null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { _error = e.Message; }
    }

    // ---------------------------------------------------------------- caches

    private void RebuildCaches(AnimationGraph graph)
    {
        var clips = default(ModelAnimations);
        var hasClips = _entity.IsAlive && _entity.TryGet<Animator>(out var animator) && (clips = animator.Animations).IsValid;
        var clipCount = hasClips && _models != null ? _models.ClipCount(clips) : 0;
        var paramCount = _entity.IsAlive && _entity.TryGet<AnimationParameters>(out var ps) ? ps.Count : -1;
        if (_doc!.Version == _cacheVersion && _doc == _cacheDoc && _entity == _cacheEntity && clipCount == _cacheClips && paramCount == _cacheParams) return;
        _cacheVersion = _doc.Version;
        _cacheDoc = _doc;
        _cacheEntity = _entity;
        _cacheClips = clipCount;
        _cacheParams = paramCount;

        var clipList = new List<string> { "(none)" };
        for (var i = 0; i < clipCount; i++) clipList.Add(_models!.ClipName(clips, i) ?? "");
        _clipItems = clipList.ToArray();

        var parameters = paramCount >= 0 ? _entity.Get<AnimationParameters>() : default;
        GraphEdit.CollectParameterNames(graph, parameters, _scratch);
        _paramItems = _scratch.ToArray();

        _treeItems = graph.BlendTrees is { } trees ? Array.ConvertAll(trees, t => t.Name ?? "") : [];
        var motions = new List<string>(clipList);
        foreach (var t in _treeItems) motions.Add("[tree] " + t);
        _motionItems = motions.ToArray();
        RebuildStateItems(graph);
    }

    private void RebuildStateItems(AnimationGraph graph)
    {
        var states = graph.Layers![_layer].States ?? [];
        _stateItems = Array.ConvertAll(states, s => s.Name ?? "");
        _fromItems = new string[_stateItems.Length + 1];
        _fromItems[0] = "Any State";
        Array.Copy(_stateItems, 0, _fromItems, 1, _stateItems.Length);
    }

    // ---------------------------------------------------------------- left: layers, trees, parameters

    private void DrawLayers(AnimationGraph graph)
    {
        if (!_gui.CollapsingHeader("Layers")) return;
        var layers = graph.Layers!;
        for (var i = 0; i < layers.Length; i++)
        {
            _gui.PushId(i);
            if (_gui.Selectable(string.IsNullOrEmpty(layers[i].Name) ? "Layer " + i : layers[i].Name!, i == _layer) && i != _layer)
            {
                _layer = i;
                ClearSelection();
                RebuildStateItems(graph);
                _frame = true;
            }
            _gui.PopId();
        }
        if (_gui.SmallButton("+ Layer"))
            _doc!.Edit(History, (g, _) => _layer = GraphEdit.AddLayer(g, "Layer"));
        _gui.SameLine();
        _gui.BeginDisabled(_layer == 0);
        if (_gui.SmallButton("Up")) { var l = _layer; _doc!.Edit(History, (g, lay) => GraphEdit.MoveLayer(g, l, l - 1, lay)); _layer--; }
        _gui.EndDisabled();
        _gui.SameLine();
        _gui.BeginDisabled(_layer >= layers.Length - 1);
        if (_gui.SmallButton("Down")) { var l = _layer; _doc!.Edit(History, (g, lay) => GraphEdit.MoveLayer(g, l, l + 1, lay)); _layer++; }
        _gui.EndDisabled();
        _gui.SameLine();
        _gui.BeginDisabled(layers.Length <= 1);
        if (_gui.SmallButton("Remove")) { var l = _layer; _doc!.Edit(History, (g, lay) => GraphEdit.RemoveLayer(g, l, lay)); _layer = Math.Max(0, l - 1); ClearSelection(); }
        _gui.EndDisabled();

        ref readonly var layer = ref layers[_layer];
        var index = _layer;
        var key = GraphEdit.LayerKey(graph, index);
        _gui.Separator();
        if (TextCommit("Name##layer", "layer-name", layer.Name ?? "", out var name))
        {
            if (GraphEdit.FindLayer(graph, name) >= 0 && name != layer.Name) _error = $"A layer is already called '{name}'.";
            else _doc!.Edit(History, (g, l) =>
            {
                GraphEdit.RenameLayer(g, index, name);
                l.RenameLayer(key, GraphEdit.LayerKey(g, index));
            });
        }
        if (index == 0)
        {
            _gui.LabelDim("The base layer: always full weight, no mask.");
        }
        else
        {
            var weight = layer.Weight;
            if (_gui.SliderField("Weight", ref weight, 0f, 1f)) _doc!.Edit(History, (g, _) => g.Layers![index].Weight = weight, ("weight", index));
            var wp = layer.WeightParameter;
            if (ParamField("Weight param", "layer-wp", ref wp)) _doc!.Edit(History, (g, _) => g.Layers![index].WeightParameter = wp);
            var blend = layer.Blend;
            if (_gui.EnumField("Blend", ref blend)) _doc!.Edit(History, (g, _) => g.Layers![index].Blend = blend);
            var masked = (layer.MaskBones?.Length ?? 0) + (layer.MaskRoots?.Length ?? 0);
            if (_gui.Button(masked == 0 ? "Mask: all bones..." : $"Mask: {masked} name(s)...")) _gui.OpenPopup("mask");
            DrawMaskPopup(layer, index);
        }
        if (_animators != null && _entity.IsAlive && _animators.TryGetLayerState(_entity, index, out var live))
            _gui.ProgressBar(live.Weight, "live weight");
    }

    private void DrawMaskPopup(in AnimationLayer layer, int index)
    {
        if (!_gui.BeginPopup("mask")) return;
        var tree = Bones();
        _gui.Label("Layer mask");
        _gui.LabelDim("B: the bone alone. R: the bone and everything below it. Nothing ticked: every bone.");
        if (_gui.SmallButton("Clear"))
            _doc!.Edit(History, (g, _) => { g.Layers![index].MaskBones = null; g.Layers[index].MaskRoots = null; });
        if (tree == null)
        {
            _gui.LabelDim("Select a posed character to pick from its bones. Comma-separated names:");
            if (TextCommit("Bones##mb", "mask-bones", Join(layer.MaskBones), out var mb))
                _doc!.Edit(History, (g, _) => g.Layers![index].MaskBones = Split(mb));
            if (TextCommit("Roots##mr", "mask-roots", Join(layer.MaskRoots), out var mr))
                _doc!.Edit(History, (g, _) => g.Layers![index].MaskRoots = Split(mr));
            _gui.EndPopup();
            return;
        }
        _gui.BeginChild("##bones", new Vector2(340, 380));
        var bonesList = layer.MaskBones;
        var rootsList = layer.MaskRoots;
        foreach (var bone in tree.Order)
        {
            _gui.PushId(bone);
            var depth = tree.Depth[bone];
            for (var k = 0; k < depth; k++) _gui.Indent();
            var flags = tree.Flags(bone, bonesList, rootsList);
            var b = (flags & BoneMaskFlags.Bone) != 0;
            var r = (flags & BoneMaskFlags.Root) != 0;
            var name = tree.Names[bone];
            if (_gui.Checkbox("##b", ref b)) _doc!.Edit(History, (g, _) => g.Layers![index].MaskBones = BoneTree.Toggle(g.Layers[index].MaskBones, name, b));
            _gui.Tooltip("B: this bone");
            _gui.SameLine();
            if (_gui.Checkbox("##r", ref r)) _doc!.Edit(History, (g, _) => g.Layers![index].MaskRoots = BoneTree.Toggle(g.Layers[index].MaskRoots, name, r));
            _gui.Tooltip("R: this bone and everything below it");
            _gui.SameLine();
            if (tree.Includes(bone, bonesList, rootsList)) _gui.Label(name);
            else _gui.LabelDim(name);
            for (var k = 0; k < depth; k++) _gui.Unindent();
            _gui.PopId();
        }
        foreach (var unknown in tree.Unknown(bonesList).Concat(tree.Unknown(rootsList)))
            _gui.LabelColored(Warn, $"'{unknown}' isn't a bone of this model");
        _gui.EndChild();
        _gui.EndPopup();
    }

    private static string Join(string[]? names) => names == null ? "" : string.Join(", ", names);

    private static string[]? Split(string text)
    {
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? null : parts;
    }

    /// <summary>The character's skeleton, rebuilt when the character or its bone count changes; null without one.</summary>
    private BoneTree? Bones()
    {
        if (_animators == null || !_entity.IsAlive) return null;
        var count = _animators.BoneCount(_entity);
        if (count == 0) return null;
        if (_bones != null && _bonesEntity == _entity && _bonesCount == count) return _bones;
        var names = new string[count];
        var parents = new int[count];
        for (var i = 0; i < count; i++)
        {
            names[i] = _animators.BoneName(_entity, i) ?? "";
            parents[i] = _animators.BoneParent(_entity, i);
        }
        _bonesEntity = _entity;
        _bonesCount = count;
        return _bones = BoneTree.Build(names, parents);
    }

    private void DrawTreeList(AnimationGraph graph)
    {
        if (!_gui.CollapsingHeader("Blend trees")) return;
        var trees = graph.BlendTrees ?? [];
        for (var i = 0; i < trees.Length; i++)
        {
            _gui.PushId(i);
            if (_gui.Selectable((trees[i].Name ?? "(unnamed)") + "  (" + KindLabel(trees[i].Kind) + ")", _sel == Sel.Tree && _selTree == trees[i].Name))
                SelectTree(trees[i].Name);
            _gui.PopId();
        }
        if (_gui.SmallButton("+ Tree"))
        {
            string? created = null;
            _doc!.Edit(History, (g, _) => created = GraphEdit.AddTree(g, "Blend"));
            SelectTree(created);
        }
    }

    private static string KindLabel(AnimationBlendTreeKind kind) => kind switch
    {
        AnimationBlendTreeKind.Simple1D => "1D",
        AnimationBlendTreeKind.Directional2D => "2D directional",
        _ => "2D cartesian",
    };

    private void DrawParameters()
    {
        if (!_gui.CollapsingHeader("Parameters")) return;
        if (!_entity.IsAlive)
        {
            _gui.LabelDim("Select a character to edit its AnimationParameters.");
            return;
        }
        if (!_entity.TryGet<AnimationParameters>(out var p))
        {
            if (_gui.SmallButton("Add AnimationParameters")) _ctx.SetComponent(_entity, new AnimationParameters());
            return;
        }
        if (_parametersUi.Draw(_gui, ref p)) _ctx.SetComponent(_entity, p);
    }

    // ---------------------------------------------------------------- canvas

    private float S => _gui.UiScale;

    private UndoStack History => _ctx.State.Undo;

    /// <summary>Canvas pixels per graph unit: the UI scale times the canvas zoom.</summary>
    private float Z => S * _zoom;

    private Vector2 Local(Vector2 graphPos) => (graphPos + _pan) * Z;

    private Vector2 NodePos(GraphLayout layout, string layerKey, string node) =>
        layout.TryGet(layerKey, node, out var p) ? p : Vector2.Zero;

    private Vector2 Center(GraphLayout layout, string layerKey, string node) => Local(NodePos(layout, layerKey, node) + NodeSize / 2);

    private void DrawCanvas(AnimationGraph graph)
    {
        var doc = _doc!;
        ref readonly var layer = ref graph.Layers![_layer];
        var layerKey = GraphEdit.LayerKey(graph, _layer);
        doc.EnsureLayout(layerKey, layer);
        var layout = doc.Layout;
        var s = Z;
        var size = _gui.CanvasSize;
        if (_frame) Frame(layout, layerKey, layer, size);
        var hovered = _gui.CanvasHovered;

        // grid
        var step = 40f * s;
        var off = new Vector2(Mod(_pan.X * s, step), Mod(_pan.Y * s, step));
        for (var x = off.X; x < size.X; x += step) _gui.CanvasLine(new Vector2(x, 0), new Vector2(x, size.Y), GridLine);
        for (var y = off.Y; y < size.Y; y += step) _gui.CanvasLine(new Vector2(0, y), new Vector2(size.X, y), GridLine);

        AnimationLayerState live = default;
        var isLive = _animators != null && _entity.IsAlive && _animators.TryGetLayerState(_entity, _layer, out live);

        // entry arrow
        var entry = GraphEdit.EffectiveEntry(layer);
        if (entry != null) Arrow(Center(layout, layerKey, GraphLayout.EntryNode), Center(layout, layerKey, entry), EntryFill, 2f);

        // transitions
        var transitions = layer.Transitions ?? [];
        var mouse = _gui.CanvasMouse;
        var hoverEdge = -1;
        var bestDist = 7f * s;
        for (var i = 0; i < transitions.Length; i++)
        {
            ref readonly var t = ref transitions[i];
            if (t.To == null || GraphEdit.FindState(layer, t.To) < 0) continue;
            var from = GraphEdit.IsAny(t.From) ? GraphLayout.AnyNode : t.From!;
            if (!GraphEdit.IsAny(t.From) && GraphEdit.FindState(layer, from) < 0) continue;
            var (a, b) = EdgeEnds(layout, layerKey, transitions, i);
            var selected = _sel == Sel.Transition && _selTransition == i;
            var running = isLive && live.InTransition && live.NextState == t.To && (GraphEdit.IsAny(t.From) || live.State == t.From);
            Arrow(a, b, selected ? Selected : running ? Next : Edge, selected ? 2.5f : 1.5f);
            if (running) _gui.CanvasLine(a, a + (b - a) * live.TransitionProgress, Active, 4f);
            var dist = DistanceToSegment(mouse, a, b);
            if (dist < bestDist) { bestDist = dist; hoverEdge = i; }
        }

        // link being made
        var linking = _linkFrom != null;
        if (_linkFrom != null)
        {
            Arrow(Center(layout, layerKey, _linkFrom), mouse, Selected, 2f);
            if (_gui.IsMouseClicked(EditorMouseButton.Right)) _linkFrom = null;
        }

        // nodes
        var nodeHovered = false;
        DrawNode(layout, layerKey, GraphLayout.EntryNode, "Entry", EntryFill, false, ref nodeHovered, isLive, live);
        DrawNode(layout, layerKey, GraphLayout.AnyNode, "Any State", AnyFill, false, ref nodeHovered, isLive, live);
        var states = layer.States ?? [];
        for (var i = 0; i < states.Length; i++)
        {
            if (states[i].Name is not { } name) continue;
            _gui.PushId(i);
            DrawNode(layout, layerKey, name, name, states[i].Tree != null ? NodeTree : NodeFill, entry == name, ref nodeHovered, isLive, live);
            _gui.PopId();
        }

        // drag end
        if (_dragNode != null && !_gui.IsMouseDown(EditorMouseButton.Left))
        {
            doc.EndLayoutChange(History, _dragBefore!, _dragMoved);
            _dragNode = null;
            _dragBefore = null;
        }

        // empty space: select edges, pan, context menu
        if (hovered && !nodeHovered)
        {
            if (_gui.IsMouseClicked(EditorMouseButton.Left))
            {
                if (_linkFrom != null) _linkFrom = null;
                else if (hoverEdge >= 0) SelectTransition(hoverEdge);
                else ClearSelection();
            }
            if (_gui.IsMouseDown(EditorMouseButton.Middle)) _pan += _gui.MouseDelta / s;
            if (_gui.MouseWheel != 0)
            {
                // Zoom about the cursor: the graph point under it stays put.
                var under = mouse / s - _pan;
                _zoom = Math.Clamp(_zoom * MathF.Pow(1.15f, _gui.MouseWheel), 0.3f, 2.5f);
                _pan = mouse / Z - under;
            }
            if (_gui.IsMouseClicked(EditorMouseButton.Right) && !linking)
            {
                _contextNode = null;
                _contextEdge = hoverEdge;
                _contextAt = mouse / s - _pan - NodeSize / 2;
                _gui.OpenPopup("canvas-menu");
            }
        }
        DrawCanvasMenu(layerKey, isLive);

        _gui.CanvasText(new Vector2(6, size.Y - 20 * s), Dim,
            _linkFrom != null ? "Click a state to connect; right-click to cancel." : "Right-click: add states and transitions. Middle-drag: pan.");
    }

    /// <summary>Pans and zooms (at most 100%) so every node of the layer fits the canvas.</summary>
    private void Frame(GraphLayout layout, string layerKey, in AnimationLayer layer, Vector2 size)
    {
        _frame = false;
        var lo = new Vector2(float.MaxValue);
        var hi = new Vector2(float.MinValue);
        void Add(string key)
        {
            if (!layout.TryGet(layerKey, key, out var p)) return;
            lo = Vector2.Min(lo, p);
            hi = Vector2.Max(hi, p + NodeSize);
        }
        Add(GraphLayout.EntryNode);
        Add(GraphLayout.AnyNode);
        if (layer.States != null) foreach (var st in layer.States) if (st.Name != null) Add(st.Name);
        if (lo.X > hi.X) { _pan = Vector2.Zero; _zoom = 1f; return; }
        var margin = new Vector2(30);
        var extent = hi - lo + margin * 2;
        var fit = MathF.Min(size.X / (extent.X * S), (size.Y - 24 * S) / (extent.Y * S));
        _zoom = Math.Clamp(fit, 0.3f, 1f);
        _pan = margin - lo + (size / Z - extent) * 0.5f * new Vector2(1, 0);
    }

    private void DrawNode(GraphLayout layout, string layerKey, string key, string label, Color fill, bool isEntry, ref bool hovered,
        bool isLive, in AnimationLayerState live)
    {
        var s = Z;
        var min = Local(NodePos(layout, layerKey, key));
        var max = min + NodeSize * s;
        var isState = key != GraphLayout.AnyNode && key != GraphLayout.EntryNode;
        var small = !isState;
        if (small) max = min + new Vector2(NodeSize.X * 0.7f, NodeSize.Y * 0.8f) * s;
        var current = isLive && isState && live.State == key;
        var next = isLive && isState && live.NextState == key;
        _gui.CanvasRectFilled(min, max, current ? Active : fill, 6f * s);
        var selected = (_sel == Sel.State && _selState == key) || (_sel == Sel.Any && key == GraphLayout.AnyNode) || (_sel == Sel.Entry && key == GraphLayout.EntryNode);
        _gui.CanvasRect(min, max, selected ? Selected : next ? Next : NodeBorder, selected || next ? 2.5f : 1f, 6f * s);
        if (isEntry) _gui.CanvasCircleFilled(min + new Vector2(8, 8) * s, 3.5f * s, EntryFill);
        var textSize = _gui.TextSize(label);
        _gui.CanvasText((min + max) / 2 - textSize / 2, Text, label);
        if (current || next)
        {
            var t = current ? live.NormalizedTime : live.NextNormalizedTime;
            var frac = t - MathF.Floor(t);
            if (t >= 1f && frac == 0f) frac = 1f;
            _gui.CanvasRectFilled(new Vector2(min.X + 4 * s, max.Y - 5 * s), new Vector2(min.X + 4 * s + (max.X - min.X - 8 * s) * frac, max.Y - 2 * s), Next);
        }

        _gui.CanvasHandle(isState ? "##node" : key == GraphLayout.AnyNode ? "##any" : "##entry", min, max);
        if (_gui.IsItemHovered) hovered = true;
        if (_gui.IsItemClicked(EditorMouseButton.Left))
        {
            if (_linkFrom != null)
            {
                if (isState)
                {
                    var from = _linkFrom;
                    var layer = _layer;
                    var created = -1;
                    _doc!.Edit(History, (g, _) => created = GraphEdit.AddTransition(g, layer, from, key));
                    SelectTransition(created);
                }
                _linkFrom = null;
            }
            else if (isState) SelectState(key);
            else { ClearSelection(); _sel = key == GraphLayout.AnyNode ? Sel.Any : Sel.Entry; }
        }
        if (_gui.IsItemActive && _linkFrom == null && _gui.IsMouseDown(EditorMouseButton.Left) && _gui.MouseDelta != Vector2.Zero)
        {
            if (_dragNode == null)
            {
                _dragNode = key;
                _dragBefore = _doc!.BeginLayoutChange();
                _dragMoved = false;
            }
            if (_dragNode == key)
            {
                var l = _doc!.Layout;
                l.Set(layerKey, key, NodePos(l, layerKey, key) + _gui.MouseDelta / Z);
                _dragMoved = true;
            }
        }
        if (_gui.IsItemClicked(EditorMouseButton.Right))
        {
            _contextNode = key;
            _contextEdge = -1;
            _openMenu = true; // opened where it is drawn: a state is drawn in an id scope of its own
        }
        if (isState && isLive && _gui.IsItemHovered && _gui.IsMouseDoubleClicked()) _animators!.PlayState(_entity, key, _layer, 0.1f);
    }

    private void DrawCanvasMenu(string layerKey, bool isLive)
    {
        if (_openMenu) _gui.OpenPopup("canvas-menu");
        _openMenu = false;
        if (!_gui.BeginPopup("canvas-menu")) return;
        var layer = _layer;
        if (_contextNode is { } node)
        {
            var isState = node != GraphLayout.AnyNode && node != GraphLayout.EntryNode;
            if (node != GraphLayout.EntryNode && _gui.MenuItem("Add Transition")) _linkFrom = node;
            if (isState)
            {
                if (_gui.MenuItem("Set as Entry")) _doc!.Edit(History, (g, _) => GraphEdit.SetEntry(g, layer, node));
                if (_gui.MenuItem("Play", isLive)) _animators!.PlayState(_entity, node, layer, 0.1f);
                if (_gui.MenuItem("Delete State"))
                {
                    _doc!.Edit(History, (g, l) => { GraphEdit.RemoveState(g, layer, node); l.Remove(layerKey, node); });
                    ClearSelection();
                }
            }
        }
        else
        {
            if (_contextEdge >= 0 && _gui.MenuItem("Delete Transition"))
            {
                var t = _contextEdge;
                _doc!.Edit(History, (g, _) => GraphEdit.RemoveTransition(g, layer, t));
                ClearSelection();
            }
            var at = _contextAt;
            if (_gui.MenuItem("Add State"))
            {
                string? name = null;
                _doc!.Edit(History, (g, l) =>
                {
                    name = GraphEdit.AddState(g, layer, "State");
                    l.Set(layerKey, name, at);
                });
                SelectState(name);
            }
            if (_gui.BeginMenu("Add State Playing", _clipItems.Length > 1))
            {
                for (var i = 1; i < _clipItems.Length; i++)
                {
                    if (!_gui.MenuItem(_clipItems[i])) continue;
                    var clip = _clipItems[i];
                    string? name = null;
                    _doc!.Edit(History, (g, l) =>
                    {
                        name = GraphEdit.AddState(g, layer, clip, clip);
                        l.Set(layerKey, name, at);
                    });
                    SelectState(name);
                }
                _gui.EndMenu();
            }
            if (_gui.MenuItem("Add Blend Tree State"))
            {
                string? name = null, tree = null;
                _doc!.Edit(History, (g, l) =>
                {
                    tree = GraphEdit.AddTree(g, "Blend");
                    name = GraphEdit.AddState(g, layer, tree, tree: tree);
                    l.Set(layerKey, name, at);
                });
                SelectState(name);
            }
            if (_gui.MenuItem("Frame All")) _frame = true;
        }
        _gui.EndPopup();
    }

    /// <summary>
    /// A transition's arrow ends: from its source node's centre to its target's, shifted sideways when the opposite
    /// transition exists so the two arrows don't overlap.
    /// </summary>
    private (Vector2 A, Vector2 B) EdgeEnds(GraphLayout layout, string layerKey, AnimationTransition[] transitions, int index)
    {
        var t = transitions[index];
        var fromKey = GraphEdit.IsAny(t.From) ? GraphLayout.AnyNode : t.From!;
        var a = Center(layout, layerKey, fromKey);
        var b = Center(layout, layerKey, t.To!);
        var reverse = false;
        foreach (var o in transitions)
            if (o.To == fromKey && o.From == t.To) { reverse = true; break; }
        if (!reverse) return (a, b);
        var d = b - a;
        if (d.LengthSquared() < 1e-4f) return (a, b);
        var side = Vector2.Normalize(new Vector2(-d.Y, d.X)) * 6f * S;
        return (a + side, b + side);
    }

    private void Arrow(Vector2 a, Vector2 b, Color color, float thickness)
    {
        _gui.CanvasLine(a, b, color, thickness);
        var d = b - a;
        var len = d.Length();
        if (len < 1f) return;
        d /= len;
        var mid = a + d * (len * 0.5f);
        var n = new Vector2(-d.Y, d.X);
        var s = 7f * S;
        _gui.CanvasTriangleFilled(mid + d * s, mid - d * s + n * s * 0.7f, mid - d * s - n * s * 0.7f, color);
    }

    internal static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        var t = ab.LengthSquared() < 1e-6f ? 0f : Math.Clamp(Vector2.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }

    private static float Mod(float x, float m) => ((x % m) + m) % m;

    // ---------------------------------------------------------------- selection

    private void ClearSelection()
    {
        _sel = Sel.None;
        _selState = null;
        _selTransition = -1;
        _selTree = null;
        _linkFrom = null;
        _editKey = null;
    }

    private void SelectState(string? name)
    {
        ClearSelection();
        if (name == null) return;
        _sel = Sel.State;
        _selState = name;
    }

    private void SelectTransition(int index)
    {
        ClearSelection();
        if (index < 0) return;
        _sel = Sel.Transition;
        _selTransition = index;
    }

    private void SelectTree(string? name)
    {
        ClearSelection();
        if (name == null) return;
        _sel = Sel.Tree;
        _selTree = name;
    }

    // ---------------------------------------------------------------- right: inspector

    private void DrawInspector(AnimationGraph graph)
    {
        ref readonly var layer = ref graph.Layers![_layer];
        switch (_sel)
        {
            case Sel.State when GraphEdit.FindState(layer, _selState) is var s and >= 0:
                DrawState(graph, layer, s);
                break;
            case Sel.Transition when layer.Transitions is { } ts && (uint)_selTransition < (uint)ts.Length:
                DrawTransition(layer, _selTransition);
                break;
            case Sel.Any:
                _gui.Label("Any State");
                _gui.LabelDim("Its transitions are tried from every state, before the current state's own.");
                DrawTransitionList(layer, GraphEdit.AnyState);
                break;
            case Sel.Entry:
                _gui.Label("Entry");
                _gui.LabelDim("The layer starts in: " + (GraphEdit.EffectiveEntry(layer) ?? "(no states)") + ". Right-click a state: Set as Entry.");
                break;
            case Sel.Tree when GraphEdit.FindTree(graph, _selTree) is var t and >= 0:
                DrawTree(graph, t);
                break;
            default:
                _gui.Label(string.IsNullOrEmpty(layer.Name) ? "Layer " + _layer : layer.Name!);
                _gui.LabelDim($"{layer.States?.Length ?? 0} states, {layer.Transitions?.Length ?? 0} transitions.");
                _gui.LabelWrapped("Right-click the canvas to add a state, a state to connect it. Click a node or an arrow to edit it here. "
                    + "Drag nodes to arrange them; Ctrl+Z undoes.");
                break;
        }
    }

    private void DrawState(AnimationGraph graph, in AnimationLayer layer, int index)
    {
        var layerIndex = _layer;
        var layerKey = GraphEdit.LayerKey(graph, layerIndex);
        var state = layer.States![index];
        var name = state.Name ?? "";
        _gui.Label("State");
        if (TextCommit("Name", "state-name", name, out var newName))
        {
            if (GraphEdit.FindState(layer, newName) >= 0 || newName == GraphEdit.AnyState || newName.Length == 0) _error = $"Can't rename to '{newName}'.";
            else
            {
                _doc!.Edit(History, (g, l) => { GraphEdit.RenameState(g, layerIndex, name, newName); l.Rename(layerKey, name, newName); });
                _selState = newName;
                return;
            }
        }
        if (GraphEdit.EffectiveEntry(layer) == name) _gui.LabelDim("The layer's entry state.");
        else if (_gui.SmallButton("Set as Entry")) _doc!.Edit(History, (g, _) => GraphEdit.SetEntry(g, layerIndex, name));

        var motion = state.Tree != null ? 1 : 0;
        if (_gui.Combo("Plays", ref motion, MotionKinds))
            _doc!.Edit(History, (g, _) =>
            {
                ref var st = ref g.Layers![layerIndex].States![index];
                if (motion == 1) st.Tree = g.BlendTrees is { Length: > 0 } trees ? trees[0].Name : GraphEdit.AddTree(g, "Blend");
                else st.Tree = null;
            });
        if (state.Tree == null)
        {
            var clip = state.Clip;
            if (ClipField("Clip", "state-clip", ref clip)) _doc!.Edit(History, (g, _) => g.Layers![layerIndex].States![index].Clip = clip);
        }
        else
        {
            var ti = Array.IndexOf(_treeItems, state.Tree);
            if (_gui.Combo("Tree", ref ti, _treeItems)) { var tn = _treeItems[ti]; _doc!.Edit(History, (g, _) => g.Layers![layerIndex].States![index].Tree = tn); }
            if (ti < 0) _gui.LabelColored(Warn, $"No blend tree '{state.Tree}'.");
            else if (_gui.SmallButton("Edit tree")) SelectTree(state.Tree);
        }
        var speed = state.Speed;
        if (_gui.FloatField("Speed", ref speed, 0.01f)) _doc!.Edit(History, (g, _) => g.Layers![layerIndex].States![index].Speed = speed, ("speed", layerIndex, index));
        var sp = state.SpeedParameter;
        if (ParamField("Speed param", "state-sp", ref sp)) _doc!.Edit(History, (g, _) => g.Layers![layerIndex].States![index].SpeedParameter = sp);
        var loop = state.Loop;
        if (_gui.Checkbox("Loop", ref loop)) _doc!.Edit(History, (g, _) => g.Layers![layerIndex].States![index].Loop = loop);
        _gui.SameLine();
        var mirror = state.Mirror;
        if (_gui.Checkbox("Mirror", ref mirror)) _doc!.Edit(History, (g, _) => g.Layers![layerIndex].States![index].Mirror = mirror);

        if (_animators != null && _entity.IsAlive && _animators.TryGetLayerState(_entity, layerIndex, out var live))
        {
            _gui.Separator();
            _gui.Label("Live");
            var playing = live.State == name ? live.NormalizedTime : live.NextState == name ? live.NextNormalizedTime : -1f;
            if (playing >= 0) _gui.ProgressBar(playing - MathF.Floor(playing), live.State == name ? "playing" : "entering");
            else _gui.LabelDim("Not playing.");
            if (_gui.SmallButton("Play")) _animators.PlayState(_entity, name, layerIndex, 0.1f);
            var scrub = playing >= 0 ? playing - MathF.Floor(playing) : 0f;
            if (_gui.SliderField("Scrub", ref scrub, 0f, 1f)) _animators.PlayState(_entity, name, layerIndex, 0f, scrub);
            _gui.Tooltip("Jumps to this point of the state (pause first to hold the pose).");
        }

        _gui.Separator();
        DrawTransitionList(layer, name);
        _gui.Separator();
        if (_gui.Button("Delete State"))
        {
            _doc!.Edit(History, (g, l) => { GraphEdit.RemoveState(g, layerIndex, name); l.Remove(layerKey, name); });
            ClearSelection();
        }
    }

    private void DrawTransitionList(in AnimationLayer layer, string from)
    {
        _gui.Label("Transitions out");
        var transitions = layer.Transitions ?? [];
        for (var i = 0; i < transitions.Length; i++)
        {
            var t = transitions[i];
            if (from == GraphEdit.AnyState ? !GraphEdit.IsAny(t.From) : t.From != from) continue;
            _gui.PushId(i);
            if (_gui.Selectable("-> " + (t.To ?? "?") + ConditionSummary(t))) SelectTransition(i);
            _gui.PopId();
        }
        var target = -1;
        if (_stateItems.Length > 0 && _gui.Combo("Add to##addto", ref target, _stateItems))
        {
            var layerIndex = _layer;
            var to = _stateItems[target];
            var created = -1;
            _doc!.Edit(History, (g, _) => created = GraphEdit.AddTransition(g, layerIndex, from, to));
            SelectTransition(created);
        }
    }

    private static string ConditionSummary(in AnimationTransition t)
    {
        var n = t.Conditions?.Length ?? 0;
        return n == 0 ? t.ExitTime.HasValue ? "  (exit time)" : "" : n == 1 ? "  (" + t.Conditions![0].Parameter + ")" : $"  ({n} conditions)";
    }

    private void DrawTransition(in AnimationLayer layer, int index)
    {
        var layerIndex = _layer;
        var t = layer.Transitions![index];
        _gui.Label("Transition");
        var fromIndex = GraphEdit.IsAny(t.From) ? 0 : Array.IndexOf(_stateItems, t.From) + 1;
        if (_gui.Combo("From", ref fromIndex, _fromItems))
        {
            var from = fromIndex == 0 ? GraphEdit.AnyState : _fromItems[fromIndex];
            _doc!.Edit(History, (g, _) => g.Layers![layerIndex].Transitions![index].From = from);
        }
        var toIndex = Array.IndexOf(_stateItems, t.To);
        if (_gui.Combo("To", ref toIndex, _stateItems)) { var to = _stateItems[toIndex]; _doc!.Edit(History, (g, _) => g.Layers![layerIndex].Transitions![index].To = to); }

        if (_animators != null && _entity.IsAlive && _animators.TryGetLayerState(_entity, layerIndex, out var live)
            && live.InTransition && live.NextState == t.To && (GraphEdit.IsAny(t.From) || live.State == t.From))
            _gui.ProgressBar(live.TransitionProgress, "running");

        _gui.Separator();
        _gui.Label("Conditions (all must hold)");
        var conditions = t.Conditions ?? [];
        for (var c = 0; c < conditions.Length; c++)
        {
            _gui.PushId(c);
            var cond = conditions[c];
            var ci = c;
            var param = cond.Parameter;
            _gui.SetNextWidth(100);
            if (ParamField("##p", "cond-p" + c, ref param))
            {
                cond.Parameter = param;
                var changed = cond;
                _doc!.Edit(History, (g, _) => GraphEdit.SetCondition(g, layerIndex, index, ci, changed));
            }
            _gui.SameLine();
            _gui.SetNextWidth(80);
            var op = cond.Op;
            if (_gui.EnumField("##op", ref op))
            {
                cond.Op = op;
                var changed = cond;
                _doc!.Edit(History, (g, _) => GraphEdit.SetCondition(g, layerIndex, index, ci, changed));
            }
            if (GraphEdit.UsesValue(cond.Op))
            {
                _gui.SameLine();
                _gui.SetNextWidth(60);
                var value = cond.Value;
                if (_gui.FloatField("##v", ref value, 0.05f))
                {
                    cond.Value = value;
                    var changed = cond;
                    _doc!.Edit(History, (g, _) => GraphEdit.SetCondition(g, layerIndex, index, ci, changed), ("cond", layerIndex, index, ci));
                }
            }
            _gui.SameLine();
            if (_gui.SmallButton("x")) _doc!.Edit(History, (g, _) => GraphEdit.RemoveCondition(g, layerIndex, index, ci));
            if (cond.Parameter is { Length: > 0 } pn && _entity.IsAlive && _entity.TryGet<AnimationParameters>(out var ps) && !ps.Contains(pn))
                _gui.LabelColored(Warn, $"'{pn}' isn't set on the character: only False holds.");
            _gui.PopId();
        }
        if (_gui.SmallButton("+ Condition"))
        {
            var first = _paramItems.Length > 0 ? _paramItems[0] : "param";
            var type = _entity.IsAlive && _entity.TryGet<AnimationParameters>(out var ps) && ps.TryGet(first, out var p) ? p.Type : AnimationParameterType.Bool;
            var cond = GraphEdit.DefaultCondition(first, type);
            _doc!.Edit(History, (g, _) => GraphEdit.AddCondition(g, layerIndex, index, cond));
        }

        _gui.Separator();
        var hasExit = t.ExitTime.HasValue;
        if (_gui.Checkbox("Exit time", ref hasExit))
            _doc!.Edit(History, (g, _) => g.Layers![layerIndex].Transitions![index].ExitTime = hasExit ? 1f : null);
        if (t.ExitTime is { } exit)
        {
            _gui.SameLine();
            _gui.SetNextWidth(80);
            if (_gui.FloatField("##exit", ref exit, 0.01f, 0f, 100f))
                _doc!.Edit(History, (g, _) => g.Layers![layerIndex].Transitions![index].ExitTime = exit, ("exit", layerIndex, index));
        }
        var duration = t.Duration;
        if (_gui.FloatField("Duration (s)", ref duration, 0.01f, 0f, 60f))
            _doc!.Edit(History, (g, _) => g.Layers![layerIndex].Transitions![index].Duration = duration, ("dur", layerIndex, index));
        var offset = t.Offset;
        if (_gui.FloatField("Offset", ref offset, 0.01f, 0f, 1f))
            _doc!.Edit(History, (g, _) => g.Layers![layerIndex].Transitions![index].Offset = offset, ("off", layerIndex, index));
        var interruption = t.Interruption;
        if (_gui.EnumField("Interruption", ref interruption))
            _doc!.Edit(History, (g, _) => g.Layers![layerIndex].Transitions![index].Interruption = interruption);
        if (GraphEdit.IsAny(t.From))
        {
            var self = t.CanTransitionToSelf;
            if (_gui.Checkbox("Can transition to self", ref self))
                _doc!.Edit(History, (g, _) => g.Layers![layerIndex].Transitions![index].CanTransitionToSelf = self);
        }
        _gui.Separator();
        _gui.LabelDim("Order (tried first to last):");
        _gui.SameLine();
        if (_gui.SmallButton("Earlier")) { var to = -1; _doc!.Edit(History, (g, _) => to = GraphEdit.MoveTransition(g, layerIndex, index, -1)); _selTransition = to; }
        _gui.SameLine();
        if (_gui.SmallButton("Later")) { var to = -1; _doc!.Edit(History, (g, _) => to = GraphEdit.MoveTransition(g, layerIndex, index, 1)); _selTransition = to; }
        if (_gui.Button("Delete Transition"))
        {
            _doc!.Edit(History, (g, _) => GraphEdit.RemoveTransition(g, layerIndex, index));
            ClearSelection();
        }
    }

    // ---------------------------------------------------------------- blend trees

    private void DrawTree(AnimationGraph graph, int index)
    {
        var tree = graph.BlendTrees![index];
        var name = tree.Name ?? "";
        _gui.Label("Blend tree");
        if (TextCommit("Name", "tree-name", name, out var newName))
        {
            if (GraphEdit.FindTree(graph, newName) >= 0 || newName.Length == 0) _error = $"Can't rename to '{newName}'.";
            else
            {
                _doc!.Edit(History, (g, _) => GraphEdit.RenameTree(g, name, newName));
                _selTree = newName;
                return;
            }
        }
        var kind = tree.Kind;
        if (_gui.EnumField("Kind", ref kind)) _doc!.Edit(History, (g, _) => g.BlendTrees![index].Kind = kind);
        var px = tree.ParameterX;
        if (ParamField("Parameter X", "tree-px", ref px)) _doc!.Edit(History, (g, _) => g.BlendTrees![index].ParameterX = px);
        var is2D = tree.Kind != AnimationBlendTreeKind.Simple1D;
        if (is2D)
        {
            var py = tree.ParameterY;
            if (ParamField("Parameter Y", "tree-py", ref py)) _doc!.Edit(History, (g, _) => g.BlendTrees![index].ParameterY = py);
        }

        // preview point: the character's parameters when it has them, else the panel's own
        var liveX = LiveParameter(tree.ParameterX, out var x);
        var liveY = LiveParameter(tree.ParameterY, out var y);
        if (liveX) _preview.X = x;
        if (liveY) _preview.Y = y;
        var children = tree.Children ?? [];
        var weights = Weights(tree, children);

        _gui.Separator();
        if (is2D) DrawPlot2D(tree, children, weights, index, liveX && liveY);
        else DrawPlot1D(children, weights, liveX);

        _gui.Separator();
        _gui.Label("Children");
        for (var c = 0; c < children.Length; c++)
        {
            _gui.PushId(c);
            var child = children[c];
            var ci = c;
            var mi = child.Tree != null ? Array.IndexOf(_motionItems, "[tree] " + child.Tree) : Math.Max(0, Array.IndexOf(_clipItems, child.Clip));
            _gui.SetNextWidth(130);
            if (_gui.Combo("##m", ref mi, _motionItems))
            {
                var pick = _motionItems[mi];
                _doc!.Edit(History, (g, _) =>
                {
                    ref var ch = ref g.BlendTrees![index].Children![ci];
                    if (pick.StartsWith("[tree] ", StringComparison.Ordinal)) { ch.Tree = pick[7..]; ch.Clip = null; }
                    else { ch.Clip = mi == 0 ? null : pick; ch.Tree = null; }
                });
            }
            if (child.Tree == null && child.Clip != null && Array.IndexOf(_clipItems, child.Clip) < 0)
                _gui.Tooltip($"'{child.Clip}' isn't one of the character's clips.");
            _gui.SameLine();
            _gui.SetNextWidth(is2D ? 100 : 60);
            if (is2D)
            {
                var pos = child.Position;
                if (_gui.VectorField("##pos", ref pos, 0.05f))
                    _doc!.Edit(History, (g, _) => g.BlendTrees![index].Children![ci].Position = pos, ("pos", index, ci));
            }
            else
            {
                var threshold = child.Threshold;
                if (_gui.FloatField("##th", ref threshold, 0.05f))
                    _doc!.Edit(History, (g, _) => g.BlendTrees![index].Children![ci].Threshold = threshold, ("th", index, ci));
            }
            _gui.SameLine();
            _gui.ProgressBar(c < weights.Length ? weights[c] : 0f, null, 40);
            _gui.SameLine();
            if (_gui.SmallButton("x")) _doc!.Edit(History, (g, _) => GraphEdit.RemoveChild(g, index, ci));
            _gui.PopId();
        }
        if (_gui.SmallButton("+ Child"))
        {
            var clip = _clipItems.Length > 1 ? _clipItems[1] : null;
            _doc!.Edit(History, (g, _) => GraphEdit.AddChild(g, index, clip));
        }
        _gui.Separator();
        if (_gui.Button("Delete Tree"))
        {
            _doc!.Edit(History, (g, _) => GraphEdit.RemoveTree(g, name));
            ClearSelection();
        }
    }

    private bool LiveParameter(string? name, out float value)
    {
        value = 0f;
        if (name == null || !_entity.IsAlive || !_entity.TryGet<AnimationParameters>(out var p) || !p.Contains(name)) return false;
        value = p.GetFloat(name);
        return true;
    }

    /// <summary>The children's weights at the preview point, as the runtime computes them.</summary>
    private ReadOnlySpan<float> Weights(in AnimationBlendTree tree, AnimationBlendChild[] children)
    {
        var n = children.Length;
        if (_weights.Length < n)
        {
            _weights = new float[n * 2];
            _thresholds = new float[n * 2];
            _points = new Vector2[n * 2];
        }
        for (var i = 0; i < n; i++)
        {
            _thresholds[i] = children[i].Threshold;
            _points[i] = children[i].Position;
        }
        var weights = _weights.AsSpan(0, n);
        switch (tree.Kind)
        {
            case AnimationBlendTreeKind.Simple1D: BlendTreeMath.Weights1D(_thresholds.AsSpan(0, n), _preview.X, weights); break;
            case AnimationBlendTreeKind.Directional2D: BlendTreeMath.WeightsDirectional(_points.AsSpan(0, n), _preview, weights); break;
            default: BlendTreeMath.WeightsCartesian(_points.AsSpan(0, n), _preview, weights); break;
        }
        return weights;
    }

    private void DrawPlot1D(AnimationBlendChild[] children, ReadOnlySpan<float> weights, bool live)
    {
        var lo = 0f;
        var hi = 1f;
        for (var i = 0; i < children.Length; i++)
        {
            lo = MathF.Min(lo, children[i].Threshold);
            hi = MathF.Max(hi, children[i].Threshold);
        }
        var pad = (hi - lo) * 0.1f + 0.01f;
        lo -= pad;
        hi += pad;
        _gui.BeginCanvas("##plot1d", new Vector2(0, 80), CanvasBack);
        var size = _gui.CanvasSize;
        var s = S;
        float X(float v) => (v - lo) / (hi - lo) * size.X;
        var baseY = size.Y - 16 * s;
        _gui.CanvasLine(new Vector2(0, baseY), new Vector2(size.X, baseY), Edge);
        for (var i = 0; i < children.Length; i++)
        {
            var x = X(children[i].Threshold);
            var h = (baseY - 6 * s) * (i < weights.Length ? weights[i] : 0f);
            _gui.CanvasRectFilled(new Vector2(x - 4 * s, baseY - h), new Vector2(x + 4 * s, baseY), Active);
            _gui.CanvasLine(new Vector2(x, baseY), new Vector2(x, baseY + 5 * s), Edge);
            _gui.CanvasText(new Vector2(x + 3 * s, baseY + 1 * s), Dim, Short(children[i]));
        }
        var px = X(_preview.X);
        _gui.CanvasLine(new Vector2(px, 0), new Vector2(px, baseY), Selected, 2f);
        if (!live && _gui.CanvasHovered && _gui.IsMouseDown(EditorMouseButton.Left))
            _preview.X = lo + _gui.CanvasMouse.X / size.X * (hi - lo);
        _gui.EndCanvas();
        _gui.LabelDim(live ? "Preview follows the character's parameter." : "Drag in the plot to preview.");
    }

    private void DrawPlot2D(in AnimationBlendTree tree, AnimationBlendChild[] children, ReadOnlySpan<float> weights, int treeIndex, bool live)
    {
        var extent = 1f;
        for (var i = 0; i < children.Length; i++)
            extent = MathF.Max(extent, MathF.Max(MathF.Abs(children[i].Position.X), MathF.Abs(children[i].Position.Y)));
        extent = MathF.Max(extent, MathF.Max(MathF.Abs(_preview.X), MathF.Abs(_preview.Y))) * 1.2f;
        _gui.BeginCanvas("##plot2d", new Vector2(0, 230), CanvasBack);
        var size = _gui.CanvasSize;
        var s = S;
        var half = MathF.Min(size.X, size.Y) / 2 - 10 * s;
        var center = size / 2;
        Vector2 ToCanvas(Vector2 p) => center + new Vector2(p.X, -p.Y) / extent * half;
        Vector2 FromCanvas(Vector2 c) { var d = (c - center) / half * extent; return new Vector2(d.X, -d.Y); }
        _gui.CanvasLine(new Vector2(center.X - half, center.Y), new Vector2(center.X + half, center.Y), GridLine);
        _gui.CanvasLine(new Vector2(center.X, center.Y - half), new Vector2(center.X, center.Y + half), GridLine);
        _gui.CanvasRect(center - new Vector2(half), center + new Vector2(half), GridLine);
        var hoveredPoint = -1;
        for (var i = 0; i < children.Length; i++)
        {
            var c = ToCanvas(children[i].Position);
            var w = i < weights.Length ? weights[i] : 0f;
            _gui.CanvasCircleFilled(c, (3f + 10f * w) * s, w > 0 ? Active : NodeBorder);
            _gui.CanvasCircle(c, 4f * s, Text);
            _gui.CanvasText(c + new Vector2(6, -6) * s, Dim, Short(children[i]));
            if (Vector2.Distance(_gui.CanvasMouse, c) < 7f * s) hoveredPoint = i;
        }
        var pv = ToCanvas(_preview);
        _gui.CanvasCircle(pv, 6f * s, Selected, 2f);
        _gui.CanvasLine(pv - new Vector2(9, 0) * s, pv + new Vector2(9, 0) * s, Selected);
        _gui.CanvasLine(pv - new Vector2(0, 9) * s, pv + new Vector2(0, 9) * s, Selected);
        if (_gui.CanvasHovered && _gui.IsMouseClicked(EditorMouseButton.Left)) _dragPoint = hoveredPoint;
        if (_gui.IsMouseDown(EditorMouseButton.Left) && _gui.CanvasHovered)
        {
            var at = FromCanvas(_gui.CanvasMouse);
            if (_dragPoint >= 0 && _dragPoint < children.Length)
            {
                var ci = _dragPoint;
                var snapped = new Vector2(MathF.Round(at.X * 20) / 20, MathF.Round(at.Y * 20) / 20);
                if (snapped != children[ci].Position)
                    _doc!.Edit(History, (g, _) => g.BlendTrees![treeIndex].Children![ci].Position = snapped, ("pos", treeIndex, ci));
            }
            else if (!live) _preview = at;
        }
        else _dragPoint = -1;
        _gui.EndCanvas();
        _gui.LabelDim(live ? "Preview follows the character's parameters. Drag a point to move a child."
            : "Drag the cross to preview, a point to move a child.");
        _ = tree;
    }

    private static string Short(in AnimationBlendChild c) => c.Tree != null ? "[" + c.Tree + "]" : c.Clip ?? "(none)";

    // ---------------------------------------------------------------- fields

    /// <summary>A text box that commits on Enter or focus loss (renames), not per keystroke.</summary>
    private bool TextCommit(string label, string key, string current, out string result)
    {
        result = current;
        var editing = _editKey == key;
        var buffer = editing ? _editBuf : current;
        _gui.TextField(label, ref buffer, 128);
        if (_gui.IsItemActive)
        {
            _editKey = key;
            _editBuf = buffer;
        }
        if (_gui.IsItemDeactivatedAfterEdit)
        {
            _editKey = null;
            result = buffer.Trim();
            return result != current;
        }
        if (editing && !_gui.IsItemActive) _editKey = null;
        return false;
    }

    /// <summary>A parameter name: typed (committed on Enter), or picked from the graph's and the character's names.</summary>
    private bool ParamField(string label, string key, ref string? name)
    {
        _gui.PushId(key);
        var changed = false;
        _gui.SetNextWidth(110);
        if (TextCommit("##name", key, name ?? "", out var typed))
        {
            name = typed.Length == 0 ? null : typed;
            changed = true;
        }
        _gui.SameLine();
        var pick = -1;
        _gui.SetNextWidth(22);
        if (_paramItems.Length > 0 && _gui.Combo("##pick", ref pick, _paramItems))
        {
            name = _paramItems[pick];
            changed = true;
        }
        _gui.SameLine();
        _gui.Label(label.StartsWith("##", StringComparison.Ordinal) ? "" : label);
        _gui.PopId();
        return changed;
    }

    /// <summary>A clip name: a drop-down of the character's clips, or a text box without a character.</summary>
    private bool ClipField(string label, string key, ref string? clip)
    {
        if (_clipItems.Length <= 1)
        {
            if (!TextCommit(label, key, clip ?? "", out var typed)) return false;
            clip = typed.Length == 0 ? null : typed;
            return true;
        }
        var index = clip == null ? 0 : Array.IndexOf(_clipItems, clip);
        if (index < 0 && clip != null) _gui.LabelColored(Warn, $"'{clip}' isn't one of the character's clips.");
        if (!_gui.Combo(label, ref index, _clipItems)) return false;
        clip = index == 0 ? null : _clipItems[index];
        return true;
    }
}
