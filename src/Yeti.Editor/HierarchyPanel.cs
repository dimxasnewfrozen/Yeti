using System.Numerics;
using System.Text;
using ImGuiNET;
using Yeti.Transforms;
using FArchetype = Friflo.Engine.ECS.Archetype;

namespace Yeti.Editor;

/// <summary>ImGui helpers.</summary>
internal static class Ui
{
    /// <summary>Greyed-out text, not parsed as a format string.</summary>
    public static void Dim(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }
}

/// <summary>
/// Cached display strings: an entity's label (its <see cref="Name"/> or "Entity #id"), and per archetype its component
/// summary and sorted component and tag lists. Rebuilt only when the name or archetype changes.
/// </summary>
internal sealed class EntityLabels
{
    private readonly Dictionary<int, (Entity Entity, string? Name, string Label)> _labels = new();
    private readonly Dictionary<FArchetype, ArchetypeInfo> _archetypes = new();
    private readonly StringBuilder _builder = new();

    internal sealed class ArchetypeInfo(string summary, ComponentInfo[] components, ComponentInfo[] tags)
    {
        public readonly string Summary = summary;
        public readonly ComponentInfo[] Components = components;
        public readonly ComponentInfo[] Tags = tags;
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
        var archetype = entity.Handle.Archetype;
        if (_archetypes.TryGetValue(archetype, out var info)) return info;

        var components = new List<ComponentInfo>();
        foreach (var type in archetype.ComponentTypes)
            if (ComponentInfo.For(type.Type) is { } c) components.Add(c);
        var tags = new List<ComponentInfo>();
        foreach (var type in archetype.Tags)
            if (ComponentInfo.For(type.Type) is { } t) tags.Add(t);
        // Editable components first, then read-only (derived) ones; each by name.
        components.Sort(static (a, b) => a.ReadOnly != b.ReadOnly ? a.ReadOnly.CompareTo(b.ReadOnly) : string.CompareOrdinal(a.Name, b.Name));
        tags.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        _builder.Clear();
        foreach (var c in components)
        {
            if (c.Meta.Transient || c.Meta.Marker || c.Type == typeof(Name)) continue; // keep the summary short
            if (_builder.Length > 0) _builder.Append(", ");
            _builder.Append(c.Name);
        }
        foreach (var t in tags)
        {
            if (_builder.Length > 0) _builder.Append(", ");
            _builder.Append('#').Append(t.Name);
        }
        info = new ArchetypeInfo(_builder.ToString(), components.ToArray(), tags.ToArray());
        _archetypes[archetype] = info;
        return info;
    }
}

/// <summary>
/// The entity tree: select, create, duplicate, delete, drag to reparent (keeping the world transform; hold Alt while
/// dropping to keep the local one), search. Every change is an undoable command.
/// </summary>
internal sealed class HierarchyPanel(World world, EditorState state, UndoStack undo, EntityLabels labels)
{
    private const string Payload = "YETI_ENTITY";

    private readonly List<int> _roots = [];
    private readonly HashSet<Entity> _openPath = [];
    private Entity _pathFor;
    private bool _scrollToSelection;
    private string _filter = "";
    private Entity _dragged;

    private enum Op { None, Reparent, MakeRoot }
    private Op _op;
    private Entity _opEntity, _opTarget;

    public void Draw()
    {
        if (ImGui.Begin(EditorUi.HierarchyWindow))
        {
            DrawButtons();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##search", "Search names and components", ref _filter, 64);
            ImGui.Separator();
            if (ImGui.BeginChild("tree"))
            {
                TrackSelection();
                if (_filter.Length == 0) DrawTree();
                else DrawFiltered();
                DrawRootDropZone();
            }
            ImGui.EndChild();
        }
        ImGui.End();
        ApplyOp();
    }

    private void DrawButtons()
    {
        var selected = state.Selected;
        if (ImGui.Button("Create")) state.Selected = Created(world.CreateEntity(new Name("Entity")));
        ImGui.SameLine();
        ImGui.BeginDisabled(!selected.IsAlive);
        if (ImGui.Button("Child")) state.Selected = Created(CreateChild(selected));
        ImGui.SameLine();
        if (ImGui.Button("Duplicate")) state.Selected = Created(Duplicate(selected));
        ImGui.SameLine();
        if (ImGui.Button("Delete")) DeleteSelected();
        ImGui.EndDisabled();
    }

    /// <summary>Deletes the selection with its subtree (undoable). Also bound to the Delete key.</summary>
    public void DeleteSelected()
    {
        if (!state.Selected.IsAlive) return;
        undo.Execute(SubtreeCommand.Delete(state.Selected));
        state.Selected = default;
    }

    /// <summary>Duplicates the selection (undoable). Also bound to Ctrl+D.</summary>
    public void DuplicateSelected()
    {
        if (state.Selected.IsAlive) state.Selected = Created(Duplicate(state.Selected));
    }

    private Entity Created(Entity root)
    {
        undo.Execute(SubtreeCommand.Created(root));
        return root;
    }

    private Entity CreateChild(Entity parent)
    {
        // A child with a transform of the parent's kind, so the hierarchy places it.
        var child = parent.Has<Transform2D>() ? world.CreateEntity(new Name("Child"), Transform2D.Identity)
            : parent.Has<Transform3D>() ? world.CreateEntity(new Name("Child"), Transform3D.Identity)
            : world.CreateEntity(new Name("Child"));
        parent.AddChild(child);
        return child;
    }

    private Entity Duplicate(Entity entity)
    {
        var snapshot = WorldSnapshot.Capture([entity]);
        var copy = snapshot.Restore(world, entity.Parent)[0];
        if (copy.TryGet<Name>(out var name) && !string.IsNullOrEmpty(name.Value))
            copy.Set(new Name(name.Value + " (copy)"));
        return copy;
    }

    /// <summary>When the selection changes, open its ancestors and scroll to it once.</summary>
    private void TrackSelection()
    {
        var selected = state.Selected;
        if (selected == _pathFor) return;
        _pathFor = selected;
        _openPath.Clear();
        if (!selected.IsAlive) return;
        for (var p = selected.Parent; p.IsAlive; p = p.Parent) _openPath.Add(p);
        _scrollToSelection = true;
    }

    private void DrawTree()
    {
        // Roots in id order. Refilled each frame into the same list (no allocation once it has grown).
        _roots.Clear();
        foreach (var handle in world.Store.Entities)
            if (handle.Parent.IsNull) _roots.Add(handle.Id);
        _roots.Sort();
        foreach (var id in _roots)
            if (world.TryGetEntity(id, out var root)) DrawNode(root);
    }

    private void DrawNode(Entity entity)
    {
        var childCount = entity.ChildCount;
        var flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.OpenOnDoubleClick | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (childCount == 0) flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;
        if (entity == state.Selected) flags |= ImGuiTreeNodeFlags.Selected;
        if (_openPath.Contains(entity)) ImGui.SetNextItemOpen(true);

        ImGui.PushID(entity.Id);
        var label = labels.Label(entity);
        var open = ImGui.TreeNodeEx(label, flags);
        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen()) state.Selected = entity;
        if (entity == state.Selected && _scrollToSelection)
        {
            ImGui.SetScrollHereY();
            _scrollToSelection = false;
        }
        DragAndDrop(entity, label);
        ImGui.SameLine();
        Ui.Dim(labels.Of(entity).Summary);
        if (open && childCount > 0)
        {
            foreach (var child in entity.Children) DrawNode(child);
            ImGui.TreePop();
        }
        ImGui.PopID();
    }

    private void DrawFiltered()
    {
        foreach (var handle in world.Store.Entities)
        {
            var entity = new Entity(handle);
            var label = labels.Label(entity);
            var summary = labels.Of(entity).Summary;
            if (!label.Contains(_filter, StringComparison.OrdinalIgnoreCase) && !summary.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                continue;
            ImGui.PushID(entity.Id);
            if (ImGui.Selectable(label, entity == state.Selected)) state.Selected = entity;
            DragAndDrop(entity, label);
            ImGui.SameLine();
            Ui.Dim(summary);
            ImGui.PopID();
        }
    }

    private unsafe void DragAndDrop(Entity entity, string label)
    {
        if (ImGui.BeginDragDropSource())
        {
            _dragged = entity;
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
            ImGui.EndDragDropTarget();
        }
    }

    /// <summary>The empty space below the tree: dropping an entity there makes it a root.</summary>
    private unsafe void DrawRootDropZone()
    {
        var size = ImGui.GetContentRegionAvail();
        ImGui.InvisibleButton("##roots", new Vector2(Math.Max(size.X, 1), Math.Max(size.Y, 24)));
        if (ImGui.IsItemClicked()) state.Selected = default;
        if (ImGui.BeginDragDropTarget())
        {
            if (ImGui.AcceptDragDropPayload(Payload).NativePtr != null && _dragged.IsAlive)
            {
                _op = Op.MakeRoot;
                _opEntity = _dragged;
            }
            ImGui.EndDragDropTarget();
        }
    }

    /// <summary>Structural changes, after the tree has been drawn.</summary>
    private void ApplyOp()
    {
        var op = _op;
        _op = Op.None;
        if (op == Op.None || !_opEntity.IsAlive) return;
        var keepWorld = !ImGui.GetIO().KeyAlt;
        if (op == Op.MakeRoot)
        {
            if (_opEntity.Parent.IsAlive) undo.Execute(new ReparentCommand(_opEntity, default, keepWorld));
            return;
        }
        if (!_opTarget.IsAlive || _opTarget == _opEntity || _opEntity.Parent == _opTarget) return;
        for (var p = _opTarget.Parent; p.IsAlive; p = p.Parent)
            if (p == _opEntity) return; // can't move an entity under its own descendant
        undo.Execute(new ReparentCommand(_opEntity, _opTarget, keepWorld));
    }
}
