using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>The active entity's name, tags and components, edited live (a multi-selection shows its count).</summary>
internal sealed class InspectorPanel
{
    private readonly EditorState _state;
    private readonly UndoStack _undo;
    private readonly EntityLabels _labels;
    private readonly FieldEditor _fields;
    private readonly AssetServer _assets;
    private readonly Dictionary<Type, FieldInfo[]> _publicFields = new();
    private readonly EditorExtensions _extensions;
    private readonly EditorContext _context;
    private string _search = "";
    private ComponentInfo? _toAdd, _toRemove;

    public InspectorPanel(App app, EditorState state, UndoStack undo, EntityLabels labels, EditorExtensions extensions, EditorContext context)
    {
        _extensions = extensions;
        _context = context;
        _state = state;
        _undo = undo;
        _labels = labels;
        _assets = app.Resources.Get<AssetServer>();
        _fields = new FieldEditor(_assets, app.World, labels, extensions, context.Gui);
    }

    public void Draw()
    {
        if (ImGui.Begin(EditorUi.InspectorWindow))
        {
            var entity = _state.Selected;
            if (entity.IsAlive)
            {
                if (_state.Selection.Count > 1)
                    Ui.Dim($"{_state.Selection.Count} selected; editing the active one ({_labels.Label(entity)}).");
                // Networked (D-025 net guard): replicated entities belong to the replicator; look, don't touch.
                var readOnly = _state.IsReadOnly(entity, _labels);
                if (readOnly) Ui.Dim($"Replicated by the {_state.NetworkRole}: read-only.");
                ImGui.BeginDisabled(readOnly);
                DrawEntity(entity);
                ImGui.EndDisabled();
            }
            else Ui.Dim("Select an entity in the hierarchy.");
        }
        ImGui.End();

        // Structural changes after drawing.
        var entityNow = _state.Selected;
        if (entityNow.IsAlive && !_state.IsReadOnly(entityNow, _labels))
        {
            if (_toAdd is { } add && !add.Has(entityNow)) _undo.Execute(new AddComponentCommand(entityNow, add, null));
            if (_toRemove is { } remove && remove.Has(entityNow)) _undo.Execute(new RemoveComponentCommand(entityNow, remove));
        }
        _toAdd = _toRemove = null;
    }

    private void DrawEntity(Entity entity)
    {
        ImGui.TextUnformatted($"Entity #{entity.Id}");
        var parent = entity.Parent;
        if (parent.IsAlive)
        {
            ImGui.SameLine();
            Ui.Dim("child of " + _labels.Label(parent));
        }

        var name = entity.TryGet<Name>(out var n) ? n.Value ?? "" : "";
        ImGui.SetNextItemWidth(-UiScaling.Px(60));
        if (ImGui.InputText("Name", ref name, 128))
        {
            var nameInfo = ComponentInfo.For(typeof(Name))!;
            if (entity.TryGet<Name>(out var before))
                _undo.Execute(new SetComponentCommand(entity, nameInfo, before, new Name(name), (entity, nameInfo)));
            else _undo.Execute(new AddComponentCommand(entity, nameInfo, new Name(name), (entity, nameInfo))); // later keystrokes merge into it
        }

        var info = _labels.Of(entity);
        DrawTags(info.Tags);
        ImGui.Separator();

        if (_fields.Error is { } error) { ImGui.TextColored(new Vector4(1, 0.4f, 0.4f, 1), "!"); ImGui.SameLine(); ImGui.TextWrapped(error.Replace("%", "%%")); }

        foreach (var component in info.Components)
            if (component.Type != typeof(Name)) DrawComponent(entity, component);

        ImGui.Spacing();
        if (ImGui.Button("Add Component", new Vector2(-1, 0)))
        {
            _search = "";
            ImGui.OpenPopup("add-component");
        }
        DrawAddPopup("add-component", entity, TypeCatalog.Components);
    }

    private void DrawTags(ComponentInfo[] tags)
    {
        Ui.Dim("Tags");
        foreach (var tag in tags)
        {
            ImGui.SameLine();
            ImGui.PushID(tag.Name);
            if (tag.Addable)
            {
                if (ImGui.SmallButton(tag.Name + "  x")) _toRemove = tag;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove tag " + tag.Type.FullName);
            }
            else
            {
                ImGui.BeginDisabled();
                ImGui.SmallButton(tag.Name);
                ImGui.EndDisabled();
            }
            ImGui.PopID();
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("+"))
        {
            _search = "";
            ImGui.OpenPopup("add-tag");
        }
        DrawAddPopup("add-tag", _state.Selected, TypeCatalog.Tags);
    }

    private void DrawComponent(Entity entity, ComponentInfo component)
    {
        ImGui.PushID(component.Name);
        if (component.ReadOnly)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
            var open = ImGui.CollapsingHeader(component.Name);
            ImGui.PopStyleColor();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(component.Unsupported ?? (component.Meta.Transient ? "[Transient]: runtime or derived state, read-only" : "Engine-managed, read-only"));
            if (open)
            {
                ImGui.BeginDisabled();
                DrawReadOnly(component.Get!(entity));
                ImGui.EndDisabled();
            }
        }
        else
        {
            var keep = true;
            if (ImGui.CollapsingHeader(component.Name, ref keep, ImGuiTreeNodeFlags.DefaultOpen))
            {
                // A box reused every frame: reading the component doesn't allocate (field values still box).
                var box = component.ReadShared(entity);
                var changed = _extensions.Inspectors.TryGetValue(component.Type, out var custom)
                    ? custom.Draw(_context, entity, box) // a game's drawer (EditorExtensions.AddInspector)
                    : _fields.DrawStruct(component.Struct!, box, entity.Id);
                if (changed)
                {
                    var before = component.Get!(entity); // the entity still holds the old value
                    var after = RuntimeHelpers.GetObjectValue(box)!; // a copy of the edited box
                    var loads = custom != null ? _context.Gui.TakeAssetChanges() : _fields.TakeAssetChanges();
                    var refs = loads is { } changes ? new AssetRefs(_assets, changes) : null;
                    _undo.Execute(new SetComponentCommand(entity, component, before, after, (entity, component), refs));
                }
                if (component.Type == typeof(UI.UiRect)) AnchorPresets.Draw(entity, _undo);
            }
            if (!keep) _toRemove = component;
        }
        ImGui.PopID();
    }

    /// <summary>Every public field as text: for transient and unsupported components.</summary>
    private void DrawReadOnly(object box)
    {
        var type = box.GetType();
        if (!_publicFields.TryGetValue(type, out var fields))
            _publicFields[type] = fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance);
        if (fields.Length == 0) Ui.Dim("(no fields)");
        foreach (var field in fields)
            ImGui.TextWrapped($"{field.Name}: {field.GetValue(box)}".Replace("%", "%%"));
    }

    private void DrawAddPopup(string id, Entity entity, List<ComponentInfo> catalog)
    {
        if (!ImGui.BeginPopup(id)) return;
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(UiScaling.Px(280));
        ImGui.InputTextWithHint("##search", "Search", ref _search, 64);
        if (ImGui.BeginChild("list", new Vector2(UiScaling.Px(280), UiScaling.Px(300))))
        {
            foreach (var info in catalog)
            {
                if (!info.Addable || !entity.IsAlive || info.Has(entity)) continue;
                if (_search.Length > 0 && !info.Type.FullName!.Contains(_search, StringComparison.OrdinalIgnoreCase)) continue;
                if (ImGui.Selectable(info.Name))
                {
                    _toAdd = info;
                    ImGui.CloseCurrentPopup();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(info.Type.FullName);
            }
        }
        ImGui.EndChild();
        ImGui.EndPopup();
    }
}

/// <summary>Every component and tag type in the loaded assemblies that the editor can add. Rescanned when assemblies load.</summary>
internal static class TypeCatalog
{
    private static int _assemblyCount = -1;
    private static readonly List<ComponentInfo> ComponentList = [], TagList = [];

    public static List<ComponentInfo> Components { get { Refresh(); return ComponentList; } }
    public static List<ComponentInfo> Tags { get { Refresh(); return TagList; } }

    private static void Refresh()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        if (assemblies.Length == _assemblyCount) return;
        _assemblyCount = assemblies.Length;
        ComponentList.Clear();
        TagList.Clear();
        var core = typeof(IComponent).Assembly;
        foreach (var assembly in assemblies)
        {
            if (assembly != core && !assembly.GetReferencedAssemblies().Any(a => a.Name == core.GetName().Name)) continue;
            Type?[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            foreach (var type in types)
            {
                if (type is not { IsValueType: true, IsGenericTypeDefinition: false } || type.ContainsGenericParameters) continue;
                if (!typeof(IComponent).IsAssignableFrom(type) && !typeof(ITag).IsAssignableFrom(type)) continue;
                if (ComponentInfo.For(type) is not { Addable: true } info) continue;
                (info.IsTag ? TagList : ComponentList).Add(info);
            }
        }
        ComponentList.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        TagList.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
    }
}
