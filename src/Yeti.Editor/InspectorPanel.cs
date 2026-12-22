using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Scripting;

namespace Yeti.Editor;

/// <summary>
/// The active entity's name, tags, components and scripts, edited live (a multi-selection shows its count); or, when
/// a file is selected in the asset browser, that asset (<see cref="AssetInspector"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Add Component / Add Script</b> open a searchable list of every component and tag type (<see cref="TypeCatalog"/>)
/// or <see cref="Script"/> class (<see cref="GameTypes.FindScripts"/>), grouped by namespace, recent picks on top.
/// </para>
/// <para>
/// <b>Scripts</b> show as their own sections: enable toggle, fields (through <see cref="SerializedType"/>; entity fields
/// take drops from the hierarchy, asset fields from the asset browser), remove and reorder; unsaved field types are
/// listed as a hint. Field edits change the live script (it keeps running while playing) and are undoable.
/// </para>
/// <para>
/// <b>Play mode:</b> a component's right-click menu offers "Keep component values after Stop"; the entity's offers
/// "Keep entity state after Stop". The kept items are listed at the top until Stop applies them.
/// </para>
/// </remarks>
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
    private readonly Action<string> _openScene;
    private readonly Action<Entity> _makeLocal;
    private readonly TypePicker _componentPicker, _tagPicker, _scriptPicker;
    private readonly AssetInspector _assetInspector;
    private readonly Query<Authored> _authored;
    private ComponentInfo? _toAdd, _toRemove;
    private Type? _scriptToAdd;
    private (int Index, int To) _scriptMove = (-1, -1);
    private int _scriptToRemove = -1;
    private List<TypePicker.Item>? _scriptItems;
    private int _scriptAssemblies = -1;
    private bool _openAddComponent;
    private const string Kept = Icons.Keep + " kept after Stop";

    public InspectorPanel(App app, EditorState state, UndoStack undo, EntityLabels labels, EditorExtensions extensions, EditorContext context,
        EditorPreferences prefs, Action<string> openScene, Action<Entity> makeLocal)
    {
        _extensions = extensions;
        _context = context;
        _state = state;
        _undo = undo;
        _labels = labels;
        _openScene = openScene;
        _makeLocal = makeLocal;
        _assets = app.Resources.Get<AssetServer>();
        _fields = new FieldEditor(_assets, app.World, labels, extensions, context.Gui);
        var recent = state.Config.RecentTypeCount;
        _componentPicker = new TypePicker("add-component", "components", prefs, recent);
        _tagPicker = new TypePicker("add-tag", "tags", prefs, recent);
        _scriptPicker = new TypePicker("add-script", "scripts", prefs, recent);
        _assetInspector = new AssetInspector(app, state, _fields);
        _authored = app.World.Query<Authored>();
    }

    /// <summary>The asset side of the inspector (data assets, previews).</summary>
    internal AssetInspector Assets => _assetInspector;

    /// <summary>Opens the Add Component list on the next draw (test support: screenshots).</summary>
    internal void OpenAddComponent() => _openAddComponent = true;

    /// <summary>Closes the Add Component list (test support).</summary>
    internal void CloseAddComponent() => _componentPicker.Close();

    /// <summary>Adds a component or tag with its default value as one undoable step (what picking it in Add Component does).</summary>
    internal bool AddComponent(Entity entity, Type type)
    {
        if (!entity.IsAlive || ComponentInfo.For(type) is not { Addable: true } info || info.Has(entity) || _state.IsReadOnly(entity, _labels)) return false;
        _undo.Execute(new AddComponentCommand(entity, info, null));
        return true;
    }

    public void Draw()
    {
        if (Ui.BeginWindow(EditorUi.InspectorWindow))
        {
            DrawKeptList();
            var entity = _state.Selected;
            if (_state.SelectedAsset == null) _assetInspector.Release(); // nothing loaded for previews while not shown
            if (_state.SelectedAsset is { } asset) _assetInspector.Draw(asset);
            else if (entity.IsAlive)
            {
                if (_state.Selection.Count > 1)
                    Ui.Dim($"{_state.Selection.Count} selected; editing the active one ({_labels.Label(entity)}).");
                // Networked (D-025 net guard) and linked content: look, don't touch.
                var readOnly = _state.IsReadOnly(entity, _labels);
                DrawNameRow(entity, readOnly);
                DrawAuthoringHeader(entity, readOnly);
                ImGui.BeginDisabled(readOnly);
                DrawEntity(entity);
                ImGui.EndDisabled();
            }
            else Ui.Dim("Select an entity in the hierarchy, or a file in Assets.");
        }
        ImGui.End();

        // Structural changes after drawing.
        var entityNow = _state.Selected;
        if (entityNow.IsAlive && !_state.IsReadOnly(entityNow, _labels) && _state.SelectedAsset == null)
        {
            if (_toAdd is { } add && !add.Has(entityNow)) _undo.Execute(new AddComponentCommand(entityNow, add, null));
            if (_toRemove is { } remove && remove.Has(entityNow)) _undo.Execute(new RemoveComponentCommand(entityNow, remove));
            if (_scriptToAdd is { } type) AddScript(entityNow, type);
            if (_scriptToRemove >= 0) RemoveScript(entityNow, _scriptToRemove);
            if (_scriptMove.Index >= 0) MoveScript(entityNow, _scriptMove.Index, _scriptMove.To);
        }
        _toAdd = _toRemove = null;
        _scriptToAdd = null;
        _scriptToRemove = -1;
        _scriptMove = (-1, -1);
    }

    // ---------------------------------------------------------------- authoring and play-mode keep

    /// <summary>The entity's icon, its name (a text box without a frame) and, at the right, what it is to the scene file.</summary>
    private void DrawNameRow(Entity entity, bool readOnly)
    {
        var theme = EditorTheme.Current;
        var (state, tip) = StateOf(entity);
        ImGui.AlignTextToFramePadding();
        Ui.Colored(theme.Accent, _labels.Of(entity).Icon);
        ImGui.SameLine();
        var room = ImGui.GetContentRegionAvail().X;
        var stateWidth = state.Length > 0 ? ImGui.CalcTextSize(state).X + ImGui.GetStyle().ItemSpacing.X : 0f;
        ImGui.SetNextItemWidth(MathF.Max(UiScaling.Px(60), room - stateWidth));
        ImGui.BeginDisabled(readOnly);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, theme.Panel with { W = 0f });
        ImGui.PushFont(UiScaling.Bold);
        var name = entity.TryGet<Name>(out var n) ? n.Value ?? "" : "";
        if (ImGui.InputTextWithHint("##name", _labels.Label(entity), ref name, 128))
        {
            var nameInfo = ComponentInfo.For(typeof(Name))!;
            if (entity.TryGet<Name>(out var before))
                _undo.Execute(new SetComponentCommand(entity, nameInfo, before, new Name(name), (entity, nameInfo)));
            else _undo.Execute(new AddComponentCommand(entity, nameInfo, new Name(name), (entity, nameInfo))); // later keystrokes merge into it
        }
        ImGui.PopFont();
        ImGui.PopStyleColor();
        ImGui.EndDisabled();
        Ui.Tooltip("Name");
        if (state.Length == 0) return;
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        Ui.Dim(state);
        Ui.Tooltip(tip);
    }

    /// <summary>What an entity is to the scene file: a linked prefab or scene, part of one, or made by code; empty for an ordinary one.</summary>
    private (string State, string Tooltip) StateOf(Entity entity)
    {
        var root = Authoring.LinkRootOf(entity);
        if (root.IsAlive)
        {
            if (root != entity) return (Icons.Lock + " linked content", "Part of a linked instance: read-only here.");
            // The asset's own path: SourcePath makes a new string every call.
            return root.TryGet<SceneLink>(out var link) && _assets.GetPath(link.Scene.Id)?.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase) == true
                ? (Icons.Link + " prefab", "A linked prefab instance: it follows its source file.")
                : (Icons.Link + " linked scene", "A linked scene instance: it follows its source file.");
        }
        return _authored.Count > 0 && !entity.Has<Authored>() ? (Icons.Runtime + " runtime", "Created by code, not saved.") : ("", "");
    }

    /// <summary>Runtime entities, linked instance roots and linked content: what they are and what can be done.</summary>
    private void DrawAuthoringHeader(Entity entity, bool readOnly)
    {
        if (_state.ReadOnlyReason(entity, _labels) is { } why)
        {
            ImGui.PushTextWrapPos(0);
            Ui.Dim(why);
            ImGui.PopTextWrapPos();
        }
        var linkRoot = Authoring.LinkRootOf(entity);
        if (linkRoot.IsAlive)
        {
            var source = Authoring.SourcePath(linkRoot, _assets);
            if (linkRoot == entity) Ui.Dim(source ?? "(no source)");
            ImGui.BeginDisabled(source == null || _state.IsPlaying);
            if (ImGui.SmallButton("Open Source Scene")) _state.ConfirmUnsaved("open " + source, () => _openScene(source!));
            ImGui.EndDisabled();
            if (linkRoot == entity && !readOnly)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Make Local")) _makeLocal(entity);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Unlink: the content becomes ordinary entities of this scene and stops following the source.");
            }
        }
        else if (_authored.Count > 0 && !entity.Has<Authored>())
        {
            Ui.Dim("Created by code, not saved: it isn't part of the scene file.");
        }
    }

    /// <summary>While playing: the items Stop will keep, each removable.</summary>
    private void DrawKeptList()
    {
        if (!_state.IsPlaying || _state.Kept.Count == 0) return;
        Ui.Colored(EditorTheme.Current.Warning, Icons.Keep + " Kept after Stop");
        EditorState.KeptItem? remove = null;
        for (var i = 0; i < _state.Kept.Count; i++)
        {
            var k = _state.Kept[i];
            ImGui.PushID(i);
            if (Ui.IconButton(Icons.Remove + "##unkeep", "Don't keep this")) remove = k;
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(k.Label);
            ImGui.PopID();
        }
        if (remove != null) _state.Unkeep(remove);
        ImGui.Separator();
    }

    /// <summary>The right-click menu of a component header: keep after Stop (playing), remove.</summary>
    private void ComponentMenu(Entity entity, ComponentInfo component)
    {
        if (!ImGui.BeginPopupContextItem("##component-menu")) return;
        if (_state.IsPlaying)
        {
            var why = _state.WhyCantKeep(entity);
            var kept = _state.IsKept(entity, component);
            if (ImGui.MenuItem("Keep component values after Stop", "", kept, why == null))
            {
                if (!kept) _state.KeepComponent(entity, component.Type);
                else
                    foreach (var k in _state.Kept)
                        if (k.Entity == entity && k.Component == component) { _state.Unkeep(k); break; }
            }
            if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(why);
        }
        if (ImGui.MenuItem("Remove Component", "", false, !component.ReadOnly && !_state.IsReadOnly(entity, _labels))) _toRemove = component;
        ImGui.EndPopup();
    }

    // ---------------------------------------------------------------- entity

    private void DrawEntity(Entity entity)
    {
        Ui.Dim($"Entity #{entity.Id}");
        var parent = entity.Parent;
        if (parent.IsAlive)
        {
            ImGui.SameLine();
            Ui.Dim("child of " + _labels.Label(parent));
        }
        if (_state.IsPlaying)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(Icons.More + "##keep")) ImGui.OpenPopup("##entity-keep");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Play mode: keep this entity's state after Stop");
            if (ImGui.BeginPopup("##entity-keep"))
            {
                var why = _state.WhyCantKeep(entity);
                var kept = _state.IsKept(entity, null);
                if (ImGui.MenuItem("Keep entity state after Stop", "", kept, why == null) && !kept) _state.KeepEntity(entity);
                if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(why);
                ImGui.EndPopup();
            }
        }

        var info = _labels.Of(entity);
        DrawTags(entity, info.Tags);
        ImGui.Spacing();

        if (_fields.Error is { } error) Ui.Error(error, wrap: 0f);

        foreach (var component in info.Components)
            if (Shown(component.Type)) DrawComponent(entity, component);
        DrawScripts(entity);

        ImGui.Separator();
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Button, EditorTheme.Current.Field);
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Current.Link);
        var half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        if (ImGui.Button(Icons.Add + " Add Component", new Vector2(half, 0)) || _openAddComponent)
        {
            _openAddComponent = false;
            _componentPicker.Open();
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(_state.Scripts == null);
        if (ImGui.Button(Icons.Add + " Add Script", new Vector2(-1, 0))) _scriptPicker.Open();
        ImGui.EndDisabled();
        if (_state.Scripts == null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Scripts are off: the app has no ScriptsPlugin (DefaultPlugins.Scripts).");
        ImGui.PopStyleColor(2);
        if (_componentPicker.Draw(TypeCatalog.ComponentItems, t => ComponentInfo.For(t) is not { } c || c.Has(entity),
                "Components and tags, by namespace") is { } picked)
            _toAdd = ComponentInfo.For(picked);
        if (_scriptPicker.Draw(ScriptItems(), null, "Script classes, by namespace") is { } script) _scriptToAdd = script;
    }

    /// <summary>Components drawn by the generic list; the editor's own bookkeeping and scripts are shown elsewhere.</summary>
    private static bool Shown(Type type) =>
        type != typeof(Name) && type != typeof(Authored) && type != typeof(Scripts) && type != typeof(SceneLink);

    private void DrawTags(Entity entity, ComponentInfo[] tags)
    {
        Ui.Dim("Tags");
        foreach (var tag in tags)
        {
            ImGui.SameLine();
            ImGui.PushID(tag.Name);
            if (tag.Addable)
            {
                if (ImGui.SmallButton(tag.Name + " " + Icons.Remove)) _toRemove = tag;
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
        if (ImGui.SmallButton(Icons.Add + "##tag")) _tagPicker.Open();
        if (_tagPicker.Draw(TypeCatalog.TagItems, t => ComponentInfo.For(t) is not { } c || c.Has(entity), "Tags, by namespace") is { } picked)
            _toAdd = ComponentInfo.For(picked);
    }

    private void DrawComponent(Entity entity, ComponentInfo component)
    {
        ImGui.PushID(component.Name);
        if (component.ReadOnly)
        {
            var keep = true;
            var open = Ui.Section(_extensions.EntityIcons.ForComponent(component.Type), component.Name, "read-only", closable: false, ref keep, defaultOpen: false, dim: true);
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
            var kept = _state.IsPlaying && _state.IsKept(entity, component);
            var open = Ui.Section(_extensions.EntityIcons.ForComponent(component.Type), component.Name, kept ? Kept : null, closable: true, ref keep);
            ComponentMenu(entity, component);
            if (open)
            {
                _context.Gui.TakeAssetChanges(); // only loads made while drawing this component belong to its edit
                // A box reused every frame: reading the component doesn't allocate (field values still box).
                var box = component.ReadShared(entity);
                _context.Gui.LeftLabels = true; // a game's drawer lines up with the built-in fields
                var changed = _extensions.Inspectors.TryGetValue(component.Type, out var custom)
                    ? custom.Draw(_context, entity, box) // a game's drawer (EditorExtensions.AddInspector)
                    : _fields.DrawStruct(component.Struct!, box, entity.Id);
                _context.Gui.LeftLabels = false;
                if (changed)
                {
                    var before = component.Get!(entity); // the entity still holds the old value
                    var after = RuntimeHelpers.GetObjectValue(box)!; // a copy of the edited box
                    var loads = Merge(custom != null ? null : _fields.TakeAssetChanges(), _context.Gui.TakeAssetChanges());
                    var refs = loads is { } changes ? new AssetRefs(_assets, changes) : null;
                    _undo.Execute(new SetComponentCommand(entity, component, before, after, (entity, component), refs));
                }
                if (component.Type == typeof(UI.UiRect)) AnchorPresets.Draw(entity, _undo);
                ImGui.Spacing();
            }
            if (!keep) _toRemove = component;
        }
        ImGui.PopID();
    }

    /// <summary>Asset loads from the field editor and from field drawers that used <see cref="EditorGui.AssetField{T}"/>.</summary>
    private static (int Old, int New)[]? Merge((int Old, int New)[]? a, (int Old, int New)[]? b) =>
        a == null ? b : b == null ? a : [.. a, .. b];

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

    // ---------------------------------------------------------------- scripts

    private IReadOnlyList<TypePicker.Item> ScriptItems()
    {
        var count = AppDomain.CurrentDomain.GetAssemblies().Length;
        if (_scriptItems != null && count == _scriptAssemblies) return _scriptItems;
        _scriptAssemblies = count;
        _scriptItems = [];
        foreach (var type in GameTypes.FindScripts())
        {
            if (type.GetConstructor(Type.EmptyTypes) == null) continue;
            _scriptItems.Add(new TypePicker.Item(type, type.Name, TypePicker.GroupOf(type), type.FullName));
        }
        return _scriptItems;
    }

    /// <summary>Each script on the entity as a collapsible section.</summary>
    private void DrawScripts(Entity entity)
    {
        if (_state.Scripts is not { } runner || !entity.Has<Scripts>()) return;
        var items = entity.Get<Scripts>().Items ?? [];
        var scripts = runner.GetScripts(entity);
        if (scripts.Length != items.Length)
        {
            runner.Sync(); // added or replaced since the last frame's sync: create the objects now
            scripts = runner.GetScripts(entity);
        }
        for (var i = 0; i < items.Length; i++)
        {
            ImGui.PushID(i);
            ImGui.PushID("script");
            var script = i < scripts.Length ? scripts[i] : null;
            if (script == null) DrawMissingScript(i, items[i]);
            else DrawScript(runner, entity, i, items.Length, script);
            ImGui.PopID();
            ImGui.PopID();
        }
    }

    private void DrawMissingScript(int index, ScriptData data)
    {
        var keep = true;
        var open = Ui.Section(Icons.Warning, data.Type ?? "(no type)", "missing script", closable: true, ref keep);
        if (open)
        {
            ImGui.PushTextWrapPos(0);
            Ui.Dim("No loaded class has this name (renamed or removed?). Its saved fields are kept as they are until you remove it.");
            ImGui.PopTextWrapPos();
        }
        if (!keep) _scriptToRemove = index;
    }

    private void DrawScript(ScriptRunner runner, Entity entity, int index, int count, Script script)
    {
        var type = script.GetType();
        var serialized = SerializedType.For(type);
        var keep = true;
        var kept = _state.IsPlaying && _state.IsKept(entity, ComponentInfo.For(typeof(Scripts)));
        var open = Ui.Section(Icons.Script, type.Name, kept ? "script, kept after Stop" : "script", closable: true, ref keep);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(type.FullName);
        if (ImGui.BeginPopupContextItem("##script-menu"))
        {
            if (ImGui.MenuItem("Move Up", "", false, index > 0)) _scriptMove = (index, index - 1);
            if (ImGui.MenuItem("Move Down", "", false, index < count - 1)) _scriptMove = (index, index + 1);
            if (ImGui.MenuItem("Remove Script")) _scriptToRemove = index;
            if (_state.IsPlaying && ComponentInfo.For(typeof(Scripts)) is { } scriptsInfo)
            {
                var why = _state.WhyCantKeep(entity);
                if (ImGui.MenuItem("Keep script values after Stop", "", kept, why == null) && !kept) _state.KeepComponent(entity, typeof(Scripts));
                if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(why);
            }
            ImGui.EndPopup();
        }
        if (!keep) _scriptToRemove = index;
        if (!open) return;

        var enabled = script.Enabled;
        if (Ui.Checkbox("Enabled", ref enabled)) _undo.Execute(new ScriptEnabledCommand(runner, entity, index, type, enabled));
        ImGui.SameLine();
        ImGui.BeginDisabled(index == 0);
        if (Ui.IconButton(Icons.Up + "##up", "Move up")) _scriptMove = (index, index - 1);
        ImGui.EndDisabled();
        ImGui.SameLine(0, 0);
        ImGui.BeginDisabled(index == count - 1);
        if (Ui.IconButton(Icons.Down + "##down", "Move down")) _scriptMove = (index, index + 1);
        ImGui.EndDisabled();
        if (script.IsStarted)
        {
            ImGui.SameLine();
            Ui.Dim("running");
        }

        if (serialized.Fields.Count == 0) Ui.Dim("(no saved fields)");
        else if (_fields.DrawFields(serialized.Meta, script, entity.Id, out var field, out var before, out var after)
                 && serialized.Find(field!.Name) is { } f)
        {
            var refs = _fields.TakeAssetChanges() is { } changes ? new AssetRefs(_assets, changes) : null;
            _undo.Execute(new ScriptFieldCommand(runner, entity, index, type, f, before, after, refs));
        }
        if (serialized.SkippedFields.Count > 0)
        {
            ImGui.PushTextWrapPos(0);
            Ui.Dim("Not saved (unsupported type): " + string.Join(", ", serialized.SkippedFields));
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>Adds a new <paramref name="type"/> script (default field values) as one undoable step.</summary>
    internal bool AddScript(Entity entity, Type type)
    {
        if (_state.Scripts is not { } runner || !entity.IsAlive) return false;
        Script script;
        try { script = (Script)Activator.CreateInstance(type)!; }
        catch (Exception e)
        {
            _context.Status = $"Can't create {type.Name}: {(e is TargetInvocationException { InnerException: { } inner } ? inner.Message : e.Message)}";
            return false;
        }
        var before = ScriptCommands.Snapshot(runner, entity);
        runner.Add(entity, script);
        var after = ScriptCommands.Snapshot(runner, entity);
        _undo.Execute(new ScriptsDataCommand(runner, entity, before, after));
        _context.Status = $"Added {type.Name}";
        return true;
    }

    private void RemoveScript(Entity entity, int index)
    {
        if (_state.Scripts is not { } runner) return;
        var before = ScriptCommands.Snapshot(runner, entity);
        if (before == null || (uint)index >= (uint)before.Length) return;
        var scripts = runner.GetScripts(entity);
        if (index < scripts.Length && scripts[index] is { } script) runner.Remove(script);
        else
        {
            // A missing type has no object: drop its data.
            var items = before.Where((_, i) => i != index).ToArray();
            entity.Get<Scripts>().Items = ScriptCommands.Copy(items);
            runner.Sync();
        }
        _undo.Execute(new ScriptsDataCommand(runner, entity, before, ScriptCommands.Snapshot(runner, entity)));
    }

    private void MoveScript(Entity entity, int from, int to)
    {
        if (_state.Scripts is not { } runner) return;
        var before = ScriptCommands.Snapshot(runner, entity);
        if (before == null || (uint)from >= (uint)before.Length || (uint)to >= (uint)before.Length) return;
        var after = ScriptCommands.Copy(before);
        (after[from], after[to]) = (after[to], after[from]);
        entity.Get<Scripts>().Items = ScriptCommands.Copy(after);
        runner.Sync(); // recreated in the new order from the data
        _undo.Execute(new ScriptsDataCommand(runner, entity, before, after));
    }
}

/// <summary>
/// Every component and tag type in the loaded assemblies that the editor can add (the scene schema's types, engine and
/// game). Rescanned when assemblies load.
/// </summary>
internal static class TypeCatalog
{
    private static int _assemblyCount = -1;
    private static readonly List<ComponentInfo> ComponentList = [], TagList = [];
    private static readonly List<TypePicker.Item> ComponentItemList = [], TagItemList = [];

    public static List<ComponentInfo> Components { get { Refresh(); return ComponentList; } }
    public static List<ComponentInfo> Tags { get { Refresh(); return TagList; } }

    /// <summary>Components and tags for the Add Component list (tags marked '#').</summary>
    public static IReadOnlyList<TypePicker.Item> ComponentItems { get { Refresh(); return ComponentItemList; } }

    /// <summary>Tags for the Add Tag list.</summary>
    public static IReadOnlyList<TypePicker.Item> TagItems { get { Refresh(); return TagItemList; } }

    private static void Refresh()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        if (assemblies.Length == _assemblyCount) return;
        _assemblyCount = assemblies.Length;
        ComponentList.Clear();
        TagList.Clear();
        ComponentItemList.Clear();
        TagItemList.Clear();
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
                if (type == typeof(Authored) || type == typeof(Scripts) || type == typeof(SceneLink)) continue; // the editor adds these itself
                if (ComponentInfo.For(type) is not { Addable: true } info) continue;
                (info.IsTag ? TagList : ComponentList).Add(info);
            }
        }
        ComponentList.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        TagList.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        foreach (var c in ComponentList) ComponentItemList.Add(new TypePicker.Item(c.Type, c.Name, TypePicker.GroupOf(c.Type), Tooltip(c)));
        foreach (var t in TagList)
        {
            var item = new TypePicker.Item(t.Type, "#" + t.Name, TypePicker.GroupOf(t.Type), Tooltip(t));
            ComponentItemList.Add(item);
            TagItemList.Add(item with { Label = t.Name });
        }
    }

    private static string Tooltip(ComponentInfo info) =>
        $"{info.Type.FullName}{(info.IsTag ? " (tag)" : "")}\nscene name: {info.Meta.Name}\nassembly: {info.Type.Assembly.GetName().Name}";
}
