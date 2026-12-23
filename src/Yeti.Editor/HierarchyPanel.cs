using System.Numerics;
using System.Text;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Transforms;
using FArchetype = Friflo.Engine.ECS.Archetype;

namespace Yeti.Editor;

/// <summary>
/// Cached display strings: an entity's label (its <see cref="Name"/> or "Entity #id"), and per archetype its component
/// summary, icon (<see cref="ObjectIcons"/>) and sorted component and tag lists. Rebuilt only when the name or archetype
/// changes.
/// </summary>
internal sealed class EntityLabels(ObjectIcons? icons = null)
{
    private readonly ObjectIcons _icons = icons ?? new ObjectIcons();
    private int _iconVersion;
    private readonly Dictionary<int, (Entity Entity, string? Name, string Label)> _labels = new();
    private readonly Dictionary<FArchetype, ArchetypeInfo> _archetypes = new();
    private readonly StringBuilder _builder = new();

    private static bool IsPlace(ComponentInfo component) => component.Type == typeof(Transform3D) || component.Type == typeof(Transform2D);

    /// <summary>What the panel shows for every entity of one archetype.</summary>
    internal sealed class ArchetypeInfo(string summary, ComponentInfo[] components, ComponentInfo[] tags, bool replicated, string icon)
    {
        public readonly string Icon = icon;
        public readonly string Summary = summary;
        public readonly ComponentInfo[] Components = components;
        public readonly ComponentInfo[] Tags = tags;

        /// <summary>Tagged <c>Yeti.Net.Replicated</c> (found by name: the editor doesn't reference Yeti.Net).</summary>
        public readonly bool Replicated = replicated;
    }

    public string Label(Entity entity)
    {
        var name = entity.TryGet<Name>(out var n) ? n.Value : null;
        if (_labels.TryGetValue(entity.Id, out var cached) && cached.Entity == entity && ReferenceEquals(cached.Name, name))
            return cached.Label;
        var label = string.IsNullOrEmpty(name) ? $"Entity #{entity.Id}" : name;
        _labels[entity.Id] = (entity, name, label);
        return label;
    }

    public ArchetypeInfo Of(Entity entity)
    {
        if (_iconVersion != _icons.Version)
        {
            _iconVersion = _icons.Version; // an extension added an icon since
            _archetypes.Clear();
        }
        var archetype = entity.Handle.Archetype;
        if (_archetypes.TryGetValue(archetype, out var info)) return info;

        var components = new List<ComponentInfo>();
        foreach (var type in archetype.ComponentTypes)
            if (ComponentInfo.For(type.Type) is { } c) components.Add(c);
        var tags = new List<ComponentInfo>();
        var replicated = false;
        foreach (var type in archetype.Tags)
        {
            if (type.Type.FullName == "Yeti.Net.Replicated") replicated = true;
            if (ComponentInfo.For(type.Type) is { } t) tags.Add(t);
        }
        // Editable components first, then read-only (derived) ones; each by name.
        // Where it is comes first: that is what an object is opened for most.
        components.Sort(static (a, b) => a.ReadOnly != b.ReadOnly ? a.ReadOnly.CompareTo(b.ReadOnly)
            : IsPlace(a) != IsPlace(b) ? IsPlace(b).CompareTo(IsPlace(a)) : string.CompareOrdinal(a.Name, b.Name));
        tags.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        _builder.Clear();
        foreach (var c in components)
        {
            // Keep the summary short: no derived state, names, or the editor's own marks (the row style shows those).
            if (c.Meta.Transient || c.Meta.Marker || c.Type == typeof(Name) || c.Type == typeof(Authored) || c.Type == typeof(SceneLink) || c.Type == typeof(SceneOverrides)) continue;
            if (_builder.Length > 0) _builder.Append(", ");
            _builder.Append(c.Name);
        }
        foreach (var t in tags)
        {
            if (_builder.Length > 0) _builder.Append(", ");
            _builder.Append('#').Append(t.Name);
        }
        var componentArray = components.ToArray();
        var tagArray = tags.ToArray();
        info = new ArchetypeInfo(_builder.ToString(), componentArray, tagArray, replicated, _icons.ForEntity(componentArray, tagArray));
        _archetypes[archetype] = info;
        return info;
    }
}

/// <summary>
/// The entity tree: select (Ctrl-click toggles, Shift-click selects the range from the active entity), create,
/// duplicate, delete, drag to reparent (keeping the world transform; hold Alt while dropping to keep the local one),
/// search. Duplicate, delete and reparent act on every root-most selected entity. Every change is one undoable step.
/// </summary>
/// <remarks>
/// <para>
/// <b>Authoring:</b> what the editor creates, duplicates or pastes is marked <see cref="Authored"/>. Entities
/// without it were created by code and aren't saved: they are greyed and marked with a code icon, with a tooltip saying so
/// (once the world has any authored entity, i.e. a scene was opened in the editor).
/// </para>
/// <para> <b>Linked scenes:</b> an instance root shows a link icon, with its source in the tooltip; its content is dimmed,
/// and what differs from the prefab has a bar at the left. The context menu (right-click) has Make Local and Open Source
/// Scene, and while playing "Keep entity state after Stop".
/// </para>
/// </remarks>
/// <remarks>
/// Built for big worlds: the tree is flattened into rows (roots in the scene's order, open nodes' children below them) that are
/// rebuilt only after a structural change (an entity created or deleted, or a reparent, seen through ECS events and
/// the entity count) or when a node opens or closes, and drawn with a list clipper, so only the visible rows cost
/// anything. The search results are cached the same way.
/// </remarks>
internal sealed class HierarchyPanel
{
    public const string Payload = "YETI_ENTITY";

    private readonly World _world;
    private readonly EditorState _state;
    private readonly UndoStack _undo;
    private readonly EntityLabels _labels;
    private readonly Scenes.Scenes? _scenes;
    private readonly AssetServer? _assets;
    private readonly Action<string> _openScene;
    private readonly Query<Authored> _authored;
    private bool _authoring; // the world has authored entities: runtime ones are marked
    private Entity _contextEntity;

    /// <summary>The entity being dragged from the hierarchy (for drop targets elsewhere: entity fields), else the null entity.</summary>
    public static Entity DraggedEntity { get; private set; }

    private readonly string _duplicateTip, _deleteTip; // built once from the key settings
    private const string RuntimeTip = "Created by code, not saved: it isn't part of the scene file.";

    private readonly List<Entity> _roots = [];
    private readonly List<(Entity Entity, int Depth)> _rows = [];
    private readonly List<Entity> _filtered = [];
    private readonly HashSet<Entity> _open = [];
    private int _version, _builtVersion = -1, _builtCount = -1;
    private bool _rowsDirty = true;
    private string _filteredFor = "";
    private int _filteredVersion = -1, _filteredFrame;

    private Entity _pathFor;
    private bool _scrollToSelection;
    private string _filter = "";

    /// <summary>The search box's text (test support).</summary>
    internal string SearchText { get => _filter; set => _filter = value; }
    private Entity _dragged;

    /// <summary>A change to the hierarchy, made after the tree is drawn.</summary>
    private enum Op { None, Reparent, MakeRoot }
    private Op _op;
    private Entity _opEntity, _opTarget;

    public HierarchyPanel(App app, EditorState state, UndoStack undo, EntityLabels labels, Action<string> openScene)
    {
        var world = app.World;
        _world = world;
        _state = state;
        _undo = undo;
        _labels = labels;
        _openScene = openScene;
        _duplicateTip = $"Duplicate the selection ({state.Config.Keys.Duplicate})";
        _deleteTip = $"Delete the selection ({state.Config.Keys.Delete})";
        _scenes = app.Resources.TryGet<Scenes.Scenes>(out var scenes) ? scenes : null;
        _assets = app.Resources.TryGet<AssetServer>(out var assets) ? assets : null;
        _authored = world.Query<Authored>();
        // A structural version for the cached rows. The editor lives as long as the app, so these stay subscribed.
        world.Store.OnEntityCreate += _ => _version++;
        world.Store.OnEntityDelete += _ => _version++;
        world.Store.OnChildEntitiesChanged += _ => _version++;
    }

    public void Draw()
    {
        if (Ui.BeginWindow(EditorUi.HierarchyWindow))
        {
            DrawHeader();
            if (ImGui.BeginChild("tree"))
            {
                _authoring = _authored.Count > 0;
                RefreshRoots();
                TrackSelection();
                // Rows touch each other, so the highlight and the drop targets have no gaps.
                ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0));
                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding,
                    new Vector2(UiScaling.Px(3f), MathF.Max(0f, MathF.Floor((UiScaling.Px(EditorTheme.Current.RowHeight) - ImGui.GetFontSize()) * 0.5f))));
                if (_filter.Length == 0) DrawTree();
                else DrawFiltered();
                ImGui.PopStyleVar(2);
                DrawRootDropZone();
                DrawContextMenu();
            }
            ImGui.EndChild();
        }
        ImGui.End();
        ApplyOp();
        if (_assetDrop is { } drop)
        {
            _assetDrop = null;
            if (Authoring.IsLinkedContent(drop.Parent))
            {
                if (_state.Ui is { } ui) ui.Context.Status = "A prefab's parts can't hold objects of the scene: drop it on the instance itself.";
            }
            else if (!drop.Parent.IsAlive || !ReadOnly(drop.Parent)) PlaceAsset?.Invoke(drop.Path, drop.Parent);
        }
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left)) DraggedEntity = default;
    }

    private bool ReadOnly(Entity entity) => _state.IsFixed(entity, _labels);

    /// <summary>The search box, then Create, Create Child, Duplicate and Delete.</summary>
    private void DrawHeader()
    {
        var selected = _state.Selected;
        var buttons = UiScaling.Px(EditorTheme.Current.IconButton) * 4 + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(MathF.Max(UiScaling.Px(40), ImGui.GetContentRegionAvail().X - buttons));
        ImGui.InputTextWithHint("##search", Icons.Search + "  Search", ref _filter, 64);
        Ui.Tooltip("Search names and components");
        ImGui.SameLine();
        if (Ui.IconButton(Icons.Add + "##create", "Create: a ready-made starting point, or an empty entity")) ImGui.OpenPopup("##create-menu");
        if (ImGui.BeginPopup("##create-menu"))
        {
            DrawCreateMenu();
            ImGui.EndPopup();
        }
        ImGui.SameLine(0, 0);
        ImGui.BeginDisabled(!selected.IsAlive || ReadOnly(selected));
        if (Ui.IconButton(Icons.AddChild + "##child", "Create a child of the selected entity")) _state.Selected = Created(CreateChild(selected));
        ImGui.SameLine(0, 0);
        if (Ui.IconButton(Icons.Copy + "##duplicate", _duplicateTip)) DuplicateSelected();
        ImGui.SameLine(0, 0);
        if (Ui.IconButton(Icons.Delete + "##delete", _deleteTip)) DeleteSelected();
        ImGui.EndDisabled();
    }

    /// <summary>Draws the starting points (<see cref="EditorExtensions.AddCreateItem(string, Func{EditorContext, Vector3, Entity}, string?)"/>).</summary>
    public Action? CreateItems { get; set; }

    private void DrawCreateMenu() => CreateItems?.Invoke();

    private readonly List<Entity> _scratch = [];

    /// <summary>Deletes the root-most selected entities with their subtrees, as one undo step. Also bound to the Delete key.</summary>
    public void DeleteSelected()
    {
        _state.RootMost(_scratch, _labels, move: true);
        if (_scratch.Count == 0) return;
        _undo.Execute(SubtreeCommand.Delete(_scratch)); // one snapshot: references between the roots survive undo
        _state.Selected = default;
    }

    /// <summary>
    /// Duplicates the root-most selected entities, as one undo step, and selects the copies. They are copied as one
    /// snapshot, so references between the duplicated subtrees point at the copies (as paste does); references to
    /// entities outside the selection stay. Also bound to Ctrl+D.
    /// </summary>
    public void DuplicateSelected()
    {
        _state.RootMost(_scratch, _labels, move: true);
        if (_scratch.Count == 0) return;
        var active = _state.Selected;
        var snapshot = WorldSnapshot.Capture(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_scratch));
        var roots = snapshot.RootIndices;
        var parents = new Entity[roots.Count];
        for (var k = 0; k < roots.Count; k++) parents[k] = snapshot.Entities[roots[k]].Parent;
        var created = snapshot.Restore(_world, parents);
        var copies = new List<Entity>(roots.Count);
        var activeCopy = default(Entity);
        for (var k = 0; k < roots.Count; k++)
        {
            var copy = created[roots[k]];
            Authoring.MarkNew(copy); // copies are authored, with fresh ids at the next save
            if (copy.TryGet<Name>(out var name) && !string.IsNullOrEmpty(name.Value))
                copy.Set(new Name(name.Value + " (copy)"));
            copies.Add(copy);
            if (snapshot.Entities[roots[k]] == active) activeCopy = copy;
        }
        _undo.Execute(SubtreeCommand.Created(copies));
        _state.SetSelection(copies, activeCopy);
    }

    /// <summary>A click on a row: plain selects only it, Ctrl toggles it, Shift selects the visible range from the active entity.</summary>
    private void Click(Entity entity, List<Entity>? rows)
    {
        var io = ImGui.GetIO();
        if (io.KeyCtrl) _state.ToggleSelection(entity);
        else if (io.KeyShift && rows != null && _state.Selected.IsAlive && RangeSelect(_state.Selected, entity, rows)) { }
        else if (io.KeyShift) _state.AddToSelection(entity);
        else _state.Selected = entity;
    }

    private bool RangeSelect(Entity from, Entity to, List<Entity> rows)
    {
        int a = rows.IndexOf(from), b = rows.IndexOf(to);
        if (a < 0 || b < 0) return false;
        for (var i = Math.Min(a, b); i <= Math.Max(a, b); i++) _state.AddToSelection(rows[i]);
        _state.AddToSelection(to);
        return true;
    }

    private readonly List<Entity> _rowEntities = [];

    private Entity Created(Entity root)
    {
        _undo.Execute(SubtreeCommand.Created(root));
        return root;
    }

    private Entity CreateChild(Entity parent)
    {
        // A child with a transform of the parent's kind, so the hierarchy places it.
        var child = parent.Has<Transform2D>() ? _world.CreateEntity(new Name("Child"), Transform2D.Identity, new Authored())
            : parent.Has<Transform3D>() ? _world.CreateEntity(new Name("Child"), Transform3D.Identity, new Authored())
            : _world.CreateEntity(new Name("Child"), new Authored());
        parent.AddChild(child);
        return child;
    }

    /// <summary>
    /// Scene objects by their id in the file, then what isn't in one yet by entity id. Entity ids alone won't do: Stop makes the
    /// entities anew, and the store hands out its free ids last first, which would turn the list around.
    /// </summary>
    internal static int ByPlace(Entity a, Entity b)
    {
        var (first, second) = (InFile(a), InFile(b));
        return first != second ? first.CompareTo(second) : a.Id.CompareTo(b.Id);

        static int InFile(Entity e) => e.TryGet<Authored>(out var authored) && authored.Id > 0 ? authored.Id : int.MaxValue;
    }

    private readonly Dictionary<Entity, int> _seen = [];
    private int _forgotten;

    /// <summary>Re-lists the roots (in the scene's order) after a structural change; otherwise does nothing.</summary>
    private void RefreshRoots()
    {
        var count = _world.Count;
        if (_version == _builtVersion && count == _builtCount) return;
        _builtVersion = _version;
        _builtCount = count;
        _roots.Clear();
        foreach (var handle in _world.Store.Entities)
            if (handle.Parent.IsNull) _roots.Add(new Entity(handle));
        _roots.Sort(ByPlace);
        // What isn't in the file yet goes in the order it was made, which entity ids don't tell once the store hands out used ones.
        foreach (var root in _roots) _seen.TryAdd(root, _seen.Count + _forgotten);
        _roots.Sort((a, b) => ByPlace(a, b) is var place && a.TryGet<Authored>(out var first) && b.TryGet<Authored>(out var second) && first.Id <= 0 && second.Id <= 0
            ? _seen[a].CompareTo(_seen[b]) : place);
        foreach (var gone in _seen.Keys.Where(static e => !e.IsAlive).ToList())
        {
            _seen.Remove(gone);
            _forgotten++; // the numbers only go up
        }
        _open.RemoveWhere(static e => !e.IsAlive);
        _rowsDirty = true;
    }

    /// <summary>When the selection changes, open its ancestors and scroll to it once.</summary>
    private void TrackSelection()
    {
        var selected = _state.Selected;
        if (selected == _pathFor) return;
        _pathFor = selected;
        if (!selected.IsAlive) return;
        for (var p = selected.Parent; p.IsAlive; p = p.Parent) _rowsDirty |= _open.Add(p);
        _scrollToSelection = true;
    }

    private void RebuildRows()
    {
        _rowsDirty = false;
        _rows.Clear();
        foreach (var root in _roots)
            if (root.IsAlive) AddRows(root, 0);
    }

    private void AddRows(Entity entity, int depth)
    {
        _rows.Add((entity, depth));
        if (entity.ChildCount == 0 || !_open.Contains(entity)) return;
        foreach (var child in entity.Children) AddRows(child, depth + 1);
    }

    private void DrawTree()
    {
        if (_rowsDirty) RebuildRows();
        var scrollRow = -1;
        if (_scrollToSelection)
        {
            _scrollToSelection = false;
            for (var i = 0; i < _rows.Count; i++)
                if (_rows[i].Entity == _state.Selected) { scrollRow = i; break; }
        }
        var indent = ImGui.GetStyle().IndentSpacing;
        var clipper = Ui.NewClipper();
        clipper.Begin(_rows.Count);
        if (scrollRow >= 0) clipper.IncludeItemByIndex(scrollRow);
        while (clipper.Step())
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                DrawRow(_rows[i].Entity, _rows[i].Depth * indent, i == scrollRow);
        clipper.End();
        clipper.Destroy();
    }

    private void DrawRow(Entity entity, float indent, bool scrollHere)
    {
        if (!entity.IsAlive)
        {
            ImGui.Dummy(new Vector2(1, ImGui.GetFrameHeight())); // deleted since the rows were built; they rebuild next frame
            return;
        }
        if (indent > 0) ImGui.Indent(indent);
        var childCount = entity.ChildCount;
        var flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.OpenOnDoubleClick | ImGuiTreeNodeFlags.SpanFullWidth
                    | ImGuiTreeNodeFlags.FramePadding | ImGuiTreeNodeFlags.NoTreePushOnOpen;
        if (childCount == 0) flags |= ImGuiTreeNodeFlags.Leaf;
        var selected = _state.IsSelected(entity);
        if (selected) flags |= ImGuiTreeNodeFlags.Selected;
        var wasOpen = childCount > 0 && _open.Contains(entity);
        ImGui.SetNextItemOpen(wasOpen);

        ImGui.PushID(entity.Id);
        var label = _labels.Label(entity);
        var textAt = ImGui.GetCursorScreenPos().X + ImGui.GetTreeNodeToLabelSpacing();
        var open = ImGui.TreeNodeEx("##row", flags);
        if (childCount > 0 && open != wasOpen)
        {
            if (open) _open.Add(entity);
            else _open.Remove(entity);
            _rowsDirty = true;
        }
        if (Ui.ClickedWithoutDrag()) Click(entity, RowEntities());
        RowTooltipAndMenu(entity);
        if (scrollHere) ImGui.SetScrollHereY();
        DragAndDrop(entity, label);
        DrawRowContent(entity, label, textAt, selected);
        ImGui.PopID();
        if (indent > 0) ImGui.Unindent(indent);
    }

    private void DrawFiltered()
    {
        // Re-filtered when the search or the world's structure changes, and twice a second for renames.
        var frame = ImGui.GetFrameCount();
        if (_filter != _filteredFor || _version != _filteredVersion || frame - _filteredFrame > 30)
        {
            _filteredFor = _filter;
            _filteredVersion = _version;
            _filteredFrame = frame;
            _filtered.Clear();
            foreach (var handle in _world.Store.Entities)
            {
                var entity = new Entity(handle);
                if (_labels.Label(entity).Contains(_filter, StringComparison.OrdinalIgnoreCase)
                    || _labels.Of(entity).Summary.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                    _filtered.Add(entity);
            }
        }
        var clipper = Ui.NewClipper();
        clipper.Begin(_filtered.Count);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                var entity = _filtered[i];
                if (!entity.IsAlive)
                {
                    ImGui.Dummy(new Vector2(1, ImGui.GetFrameHeight()));
                    continue;
                }
                var label = _labels.Label(entity);
                ImGui.PushID(entity.Id);
                var selected = _state.IsSelected(entity);
                ImGui.Selectable("##row", selected, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetFrameHeight()));
                if (Ui.ClickedWithoutDrag()) Click(entity, _filtered);
                RowTooltipAndMenu(entity);
                DragAndDrop(entity, label);
                DrawRowContent(entity, label, ImGui.GetItemRectMin().X + UiScaling.Px(6f), selected);
                ImGui.PopID();
            }
        }
        clipper.End();
        clipper.Destroy();
    }

    private unsafe void DragAndDrop(Entity entity, string label)
    {
        if (ImGui.BeginDragDropSource())
        {
            _dragged = entity;
            DraggedEntity = entity;
            ImGui.SetDragDropPayload(Payload, IntPtr.Zero, 0);
            ImGui.TextUnformatted(label);
            ImGui.EndDragDropSource();
        }
        if (ImGui.BeginDragDropTarget())
        {
            if (ImGui.AcceptDragDropPayload(Payload).NativePtr != null && _dragged.IsAlive)
            {
                _op = Op.Reparent;
                _opEntity = _dragged;
                _opTarget = entity;
            }
            DropAsset(entity);
            ImGui.EndDragDropTarget();
        }
    }

    /// <summary>Places prefabs, models and, in 2D, images: called with the file and the object to put it under, or none.</summary>
    public Action<string, Entity>? PlaceAsset { get; set; }

    private (string Path, Entity Parent)? _assetDrop;

    /// <summary>A file dropped from the Assets panel onto a row (it goes under that object) or the empty space.</summary>
    private unsafe void DropAsset(Entity parent)
    {
        if (!AssetBrowser.DraggingFolder && ImGui.AcceptDragDropPayload(AssetBrowser.Payload).NativePtr != null && AssetBrowser.DraggedPath is { } path) _assetDrop = (path, parent);
    }

    /// <summary>The empty space below the tree: dropping an entity there makes it a root.</summary>
    private unsafe void DrawRootDropZone()
    {
        var size = ImGui.GetContentRegionAvail();
        ImGui.InvisibleButton("##roots", new Vector2(Math.Max(size.X, 1), Math.Max(size.Y, 24)));
        if (ImGui.IsItemClicked() && !ImGui.GetIO().KeyCtrl && !ImGui.GetIO().KeyShift) _state.Selected = default;
        if (ImGui.BeginDragDropTarget())
        {
            if (ImGui.AcceptDragDropPayload(Payload).NativePtr != null && _dragged.IsAlive)
            {
                _op = Op.MakeRoot;
                _opEntity = _dragged;
            }
            DropAsset(default);
            ImGui.EndDragDropTarget();
        }
    }

    /// <summary>
    /// Structural changes, after the tree has been drawn. Dragging a selected row moves every root-most selected entity
    /// (one undo step); dragging an unselected row moves just it.
    /// </summary>
    private void ApplyOp()
    {
        var op = _op;
        _op = Op.None;
        if (op == Op.None || !_opEntity.IsAlive || ReadOnly(_opEntity)) return;
        if (op == Op.Reparent && Authoring.IsLinkedContent(_opTarget))
        {
            if (_state.Ui is { } ui) ui.Context.Status = "A prefab's parts can't hold objects of the scene: drop it on the instance itself.";
            return;
        }
        var keepWorld = !ImGui.GetIO().KeyAlt;
        _scratch.Clear();
        if (_state.IsSelected(_opEntity)) _state.RootMost(_scratch, _labels, move: true);
        else _scratch.Add(_opEntity);
        var commands = new List<EditorCommand>();
        foreach (var entity in _scratch)
        {
            if (op == Op.MakeRoot)
            {
                if (entity.Parent.IsAlive) commands.Add(new ReparentCommand(entity, default, keepWorld));
                continue;
            }
            if (!_opTarget.IsAlive || _opTarget == entity || entity.Parent == _opTarget) continue;
            var cycle = false;
            for (var p = _opTarget.Parent; p.IsAlive && !cycle; p = p.Parent) cycle = p == entity; // not under its own descendant
            if (!cycle) commands.Add(new ReparentCommand(entity, _opTarget, keepWorld));
        }
        if (commands.Count > 0) _undo.Execute(new CompositeCommand(commands));
    }

    /// <summary>Whether the entity was created by code, so the scene file won't have it.</summary>
    private bool IsRuntime(Entity entity) => _authoring && !entity.Has<Authored>() && !Authoring.IsLinkedContent(entity);

    /// <summary>
    /// The row's icon, name and state over the widget just drawn: runtime entities (not saved) and linked content are greyed;
    /// linked instance roots and runtime entities have an icon at the right end, and a selected row a bar at the left. Content
    /// that differs from its prefab isn't greyed and has a mark at the right end.
    /// </summary>
    private void DrawRowContent(Entity entity, string label, float x, bool selected)
    {
        var theme = EditorTheme.Current;
        var runtime = IsRuntime(entity);
        var right = ImGui.GetItemRectMax().X;
        if (Authoring.IsLinkRoot(entity)) right = Ui.IconAtRight(Icons.Link, selected ? theme.Text : theme.Muted);
        else if (runtime) right = Ui.IconAtRight(Icons.Runtime, selected ? theme.Text : theme.Muted);
        var content = Authoring.IsLinkedContent(entity);
        var differs = content && _state.Overrides?.IsMarked(entity) == true;
        if (differs) right = Ui.IconAtRight(Icons.Differs, selected ? theme.Text : theme.Accent);
        var dim = !selected && !differs && (runtime || content);
        Ui.IconText(_labels.Of(entity).Icon, label, x, right, selected ? theme.Text : theme.Muted, dim ? theme.Muted : theme.Text);
        if (selected) Ui.MarkLeft();
    }

    private string LinkTooltip(Entity root) =>
        $"Linked instance of {SourceOf(root) ?? "(no source)"}.\nIt follows the source file, except for what you change here.\nRight-click: Make Local, Open Source Scene.";

    private string? SourceOf(Entity root) => _assets != null ? Authoring.SourcePath(root, _assets) : null;

    /// <summary>The row's tooltip (its components; what a runtime or linked entity is) and right-click menu.</summary>
    private void RowTooltipAndMenu(Entity entity)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip) && !ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            var summary = _labels.Of(entity).Summary;
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(UiScaling.Px(360));
            Ui.Bold(_labels.Label(entity));
            Ui.Dim(summary.Length > 0 ? summary : "No components");
            if (Authoring.IsLinkRoot(entity)) ImGui.TextUnformatted(LinkTooltip(entity));
            else if (Authoring.IsLinkedContent(entity))
                ImGui.TextUnformatted($"Part of a linked instance of {SourceOf(Authoring.LinkRootOf(entity)) ?? "another scene"}."
                    + (_state.Overrides?.IsMarked(entity) == true ? "\nChanged in this instance." : "\nChanges you make here are kept on this instance."));
            else if (IsRuntime(entity)) ImGui.TextUnformatted(RuntimeTip);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            if (!_state.IsSelected(entity)) _state.Selected = entity;
            _contextEntity = entity;
            ImGui.OpenPopup("##entity-menu");
        }
    }

    /// <summary>The right-click menu of a row.</summary>
    private void DrawContextMenu()
    {
        if (!ImGui.BeginPopup("##entity-menu")) return;
        var e = _contextEntity;
        if (!e.IsAlive)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        var linkRoot = Authoring.LinkRootOf(e);
        if (linkRoot.IsAlive)
        {
            var source = SourceOf(linkRoot);
            if (ImGui.MenuItem("Open Source Scene", "", false, source != null && !_state.IsPlaying))
                _state.ConfirmUnsaved("open " + source, () => _openScene(source!));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(source ?? "");
            ImGui.BeginDisabled(linkRoot != e || _scenes == null || _state.IsReadOnly(e, _labels));
            if (ImGui.MenuItem("Make Local")) MakeLocal(e);
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(linkRoot == e ? "Unlink: the content becomes ordinary entities of this scene (and stops following the source)." : "Select the instance root to unlink it.");
            ImGui.Separator();
        }
        if (_state.IsPlaying)
        {
            var why = _state.WhyCantKeep(e);
            var kept = _state.IsKept(e, null);
            if (ImGui.MenuItem("Keep entity state after Stop", "", kept, why == null))
            {
                if (kept) foreach (var k in _state.Kept) { if (k.Entity == e && k.Component == null) { _state.Unkeep(k); break; } }
                else _state.KeepEntity(e);
            }
            if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(why);
            ImGui.Separator();
        }
        var readOnly = _state.IsFixed(e, _labels);
        if (ImGui.MenuItem("Duplicate", "", false, !readOnly)) DuplicateSelected();
        if (ImGui.MenuItem("Delete", "", false, !readOnly)) DeleteSelected();
        ImGui.Separator();
        var prefabWhy = _scenes == null ? "Needs the scenes plugin."
            : _state.IsPlaying ? "Stop first: the played world isn't the edited scene."
            : readOnly ? "Read-only here (linked content or replicated)."
            : null;
        if (ImGui.MenuItem("Save as Prefab...", "", false, prefabWhy == null)) _state.Ui?.RequestSceneFileDialog(SceneFileDialog.SavePrefab, e);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(prefabWhy ?? "Write this entity and its children as a .prefab.json, and put a linked instance in its place (one undo step).");
        ImGui.EndPopup();
    }

    /// <summary>Unlinks a linked instance (<see cref="Scenes.Scenes.MakeLocal"/>) as one undoable step.</summary>
    public void MakeLocal(Entity root)
    {
        if (_scenes == null || !Authoring.IsLinkRoot(root)) return;
        _undo.Execute(new MakeLocalCommand(_scenes, root));
    }

    /// <summary>The tree's visible rows as entities, for Shift range selection (built on demand).</summary>
    private List<Entity> RowEntities()
    {
        _rowEntities.Clear();
        foreach (var (entity, _) in _rows) _rowEntities.Add(entity);
        return _rowEntities;
    }
}
