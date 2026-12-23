using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Scripting;

namespace Yeti.Editor;

/// <summary>
/// The selection's name, tags, components and scripts, edited live; or, when a file is selected in the asset browser,
/// that asset (<see cref="AssetInspector"/>).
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
/// <b>Several objects</b> (<see cref="SelectionEdit"/>): what all of them have shows, with the active one's values and a
/// dash where they differ. An edit gives only the field it changed to all of them, as one undo step; dragging a transform's
/// numbers moves each by the same amount. Adding, removing, pasting and resetting work on all of them.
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

    /// <summary>Writes every file edited here that isn't saved.</summary>
    internal void SaveAssets() => _assetInspector.SaveAll();
    private readonly SelectionEdit _edit;
    private readonly ValueClipboard _values;
    private readonly Dictionary<Type, object> _scratch = [];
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
        _componentPicker = new TypePicker("add-component", "components", prefs, recent) { Note = NeedsNote };
        _tagPicker = new TypePicker("add-tag", "tags", prefs, recent) { Note = NeedsNote };
        _scriptPicker = new TypePicker("add-script", "scripts", prefs, recent) { Top = ScriptActions };
        _assetInspector = new AssetInspector(app, state, _fields);
        _authored = app.World.Query<Authored>();
        _edit = new SelectionEdit(state, labels, undo);
        _values = new ValueClipboard(_assets);
        if (state.Overrides != null) _overrides = new OverridePanel(state, undo, labels, app.Resources.Get<Scenes.Scenes>(), _assets, s => context.Status = s);
        _models = app.Resources.TryGet<Graphics.Models>(out var models) ? models : null;
    }

    private readonly OverridePanel? _overrides;
    private readonly Graphics.Models? _models;

    /// <summary>Reverts and applies prefab overrides (test support).</summary>
    internal OverridePanel? Overrides => _overrides;

    /// <summary>What the panel edits (test support).</summary>
    internal SelectionEdit Edit => _edit;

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
        _edit.Update();
        if (Ui.BeginWindow(EditorUi.InspectorWindow))
        {
            DrawKeptList();
            var entity = _edit.Lead;
            _overrides?.View.Look(entity);
            if (_state.SelectedAsset == null) _assetInspector.Release(); // nothing loaded for previews while not shown
            if (_state.SelectedAsset is { } asset) _assetInspector.Draw(asset);
            else if (_edit.IsMulti)
            {
                DrawSelectionHeader();
                DrawEntity(entity);
            }
            else if (entity.IsAlive)
            {
                if (_edit.Skipped > 0) Ui.Dim($"{_state.Selection.Count} selected; the others are read-only.");
                // Networked and linked content: look, don't touch.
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
        var lead = _edit.Lead;
        if (lead.IsAlive && !_state.IsReadOnly(lead, _labels) && _state.SelectedAsset == null)
        {
            var targets = _edit.Targets;
            if (_toAdd is { } add && SelectionCommands.Add(add, targets) is { } adding) _undo.Execute(adding);
            if (_toRemove is { } remove && SelectionCommands.Remove(remove, targets) is { } removing) _undo.Execute(removing);
            _show = _toAdd is { IsTag: false } ? _toAdd.Type : _scriptToAdd ?? _show;
            if (_scriptToAdd is { } type) AddScript(targets, type);
            if (_scriptToRemove >= 0) RemoveScript(_scriptToRemove);
            if (_scriptMove.Index >= 0) MoveScript(lead, _scriptMove.Index, _scriptMove.To);
            _after?.Invoke();
        }
        _after = null;
        _toAdd = _toRemove = null;
        _scriptToAdd = null;
        _scriptToRemove = -1;
        _scriptMove = (-1, -1);
    }

    private Action? _after; // a menu's edit, run once the panel is drawn

    /// <summary>Several objects: how many, and what an edit does.</summary>
    private void DrawSelectionHeader()
    {
        ImGui.AlignTextToFramePadding();
        Ui.Colored(EditorTheme.Current.Accent, _labels.Of(_edit.Lead).Icon);
        ImGui.SameLine();
        Ui.Bold($"{_edit.Targets.Count} objects");
        ImGui.PushTextWrapPos(0);
        Ui.Dim($"Edits change all of them. {Ui.MixedText} means they differ. Showing what they share, with the values of {_labels.Label(_edit.Lead)}."
               + (_edit.Skipped > 0 ? $" {_edit.Skipped} read-only left out." : ""));
        ImGui.PopTextWrapPos();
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
            if (root != entity || Authoring.IsLinkedContent(entity)) return (Icons.Link + " prefab part", "Part of a linked instance: what you change here, this instance keeps.");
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
            if (Authoring.IsLinkedContent(entity))
            {
                if (!readOnly) _overrides?.DrawContentHeader(entity, a => _after = a);
            }
            else if (linkRoot == entity && !readOnly)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Make Local")) _makeLocal(entity);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Unlink: the content becomes ordinary entities of this scene and stops following the source.");
                _overrides?.DrawList(entity, a => _after = a);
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

    /// <summary>The right-click menu of a component header: copy, paste, reset, keep after Stop (playing), remove.</summary>
    private void ComponentMenu(Entity entity, ComponentInfo component)
    {
        if (!ImGui.BeginPopupContextItem("##component-menu")) return;
        var editable = !component.ReadOnly && !_state.IsReadOnly(entity, _labels);
        if (ImGui.MenuItem("Copy Values", "", false, component.Struct != null)) _values.Copy(component, entity);
        PasteItem(component, editable);
        if (ImGui.MenuItem("Reset to Default", "", false, editable && FieldEditor.NewOf(component.Type) != null))
            _after = () => _undo.Execute(SelectionCommands.Put(component, _edit.Targets, FieldEditor.NewOf(component.Type)!, _assets));
        OverrideItems(component.Meta.Name, null, editable);
        ImGui.Separator();
        if (_state.IsPlaying)
        {
            var why = _state.WhyCantKeep(entity);
            var kept = _state.IsKept(entity, component);
            if (ImGui.MenuItem("Keep component values after Stop", "", kept, why == null))
            {
                foreach (var target in _edit.Targets)
                {
                    if (!kept)
                    {
                        if (!_state.IsKept(target, component)) _state.KeepComponent(target, component.Type);
                        continue;
                    }
                    foreach (var k in _state.Kept)
                        if (k.Entity == target && k.Component == component) { _state.Unkeep(k); break; }
                }
            }
            if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(why);
        }
        if (ImGui.MenuItem("Remove Component", "", false, editable)) _toRemove = component;
        ImGui.EndPopup();
    }

    /// <summary>The menu entries of a component or script that differs from the prefab: revert it, or write it into the prefab.</summary>
    private void OverrideItems(string component, string? script, bool editable)
    {
        if (_overrides?.View.KindOf(component, script) == null) return;
        ImGui.Separator();
        if (ImGui.MenuItem("Revert to Prefab", "", false, editable)) _after = () => OnOverrides(OverrideAction.Revert, component, script, null);
        if (ImGui.MenuItem("Apply to Prefab", "", false, editable && !_state.IsPlaying)) _after = () => OnOverrides(OverrideAction.Apply, component, script, null);
    }

    /// <summary>
    /// Reverts a component, script or field to the prefab on every edited object, or applies the lead's to its prefab (objects
    /// can differ, and a prefab holds one value).
    /// </summary>
    internal void OnOverrides(OverrideAction action, string component, string? script, string? field)
    {
        if (_overrides == null) return;
        foreach (var entity in _edit.Targets.ToArray())
        {
            var root = LinkOverrides.OwnerOf(entity);
            if (!root.IsAlive || LinkOverrides.PathOf(entity, root) is not { } target) continue;
            bool Which(SceneOverride o) => o.Target == target && o.Component == component && o.Script == script
                                           && (field == null || o.Field == field || o.Field?.StartsWith(field + ".", StringComparison.Ordinal) == true);
            if (action == OverrideAction.Revert)
            {
                _overrides.Revert(entity, Which);
                continue;
            }
            _overrides.Apply(entity, Which);
            return;
        }
    }

    /// <summary>What a section's header says about its prefab: a component the instance added, or one with changed fields.</summary>
    private string? OverrideNote(string component, string? script = null) => _overrides?.View.KindOf(component, script) switch
    {
        SceneOverrideKind.Add => "added here",
        SceneOverrideKind.Set => "changed here",
        _ => null,
    };

    /// <summary>The components, tags and scripts of the prefab that this instance took away, each with a way back.</summary>
    private void DrawRemoved()
    {
        if (_overrides == null || _edit.IsMulti) return;
        foreach (var item in _overrides.View.Mine)
        {
            if (item.Kind != SceneOverrideKind.Remove) continue;
            var name = item.Script ?? item.Component ?? "";
            ImGui.PushID(name);
            if (Ui.IconButton(Icons.Revert + "##restore", "Put it back, as it is in the prefab")) _after = () => OnOverrides(OverrideAction.Revert, item.Component!, item.Script, null);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            Ui.Dim($"{name[(name.LastIndexOf('.') + 1)..]}, removed here");
            ImGui.PopID();
        }
    }

    /// <summary>
    /// The paste entry of a component's menu: the copied values onto this component, or the copied component as a new one
    /// (onto the objects that have it already: its values).
    /// </summary>
    private void PasteItem(ComponentInfo? onto, bool editable)
    {
        if (_values.Component is not { } copied)
        {
            ImGui.MenuItem("Paste Values", "", false, false);
            return;
        }
        if (ImGui.MenuItem(copied == onto ? "Paste Values" : $"Paste {copied.Name}", "", false, editable && copied.Addable)) _after = PasteComponent;
    }

    /// <summary>Copies the values of a component (what its menu's Copy Values does).</summary>
    internal void CopyComponent(Entity from, Type type) => _values.Copy(ComponentInfo.For(type)!, from);

    /// <summary>Pastes the copied component onto everything edited, as one undo step.</summary>
    internal void PasteComponent()
    {
        if (_values.Component is not { } copied) return;
        _undo.Execute(SelectionCommands.Put(copied, _edit.Targets, _values.GetValue(), _assets));
        _context.Status = _edit.IsMulti ? $"Pasted {copied.Name} onto {_edit.Targets.Count} objects" : $"Pasted {copied.Name}";
    }

    // ---------------------------------------------------------------- entity

    private void DrawEntity(Entity entity)
    {
        if (!_edit.IsMulti)
        {
            Ui.Dim($"Entity #{entity.Id}");
            var parent = entity.Parent;
            if (parent.IsAlive)
            {
                ImGui.SameLine();
                Ui.Dim("child of " + _labels.Label(parent));
            }
        }
        if (_state.IsPlaying && !_edit.IsMulti)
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
        DrawTags(_edit.IsMulti ? _edit.Tags : info.Tags);
        ImGui.Spacing();

        // The components scroll by themselves, so that the Add buttons under them never leave the panel.
        var footer = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.Y * 3f;
        ImGui.SetNextWindowSizeConstraints(Vector2.Zero, new Vector2(float.MaxValue, MathF.Max(UiScaling.Px(80), ImGui.GetContentRegionAvail().Y - footer)));
        ImGui.BeginChild("##components", Vector2.Zero, ImGuiChildFlags.AutoResizeY);

        if (_fields.Error is { } error) Ui.Error(error, wrap: 0f);

        var components = _edit.IsMulti ? _edit.Components : info.Components;
        for (var i = 0; i < components.Count; i++)
            if (Shown(components[i].Type)) DrawComponent(entity, components[i]);
        DrawScripts(entity);
        DrawRemoved();
        ImGui.EndChild();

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
        if (ImGui.BeginPopupContextItem("##add-menu"))
        {
            PasteItem(null, editable: true);
            ImGui.EndPopup();
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(_state.Scripts == null);
        if (ImGui.Button(Icons.Add + " Add Script", new Vector2(-1, 0))) _scriptPicker.Open();
        ImGui.EndDisabled();
        if (_state.Scripts == null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Scripts are off: the app has no ScriptsPlugin (DefaultPlugins.Scripts).");
        ImGui.PopStyleColor(2);
        if (_componentPicker.Draw(TypeCatalog.ComponentItems, t => ComponentInfo.For(t) is not { } c || AllHave(c),
                "Components and tags, by namespace") is { } picked)
            _toAdd = ComponentInfo.For(picked);
        if (_scriptPicker.Draw(ScriptItems(), null, "Script classes, by namespace") is { } script) _scriptToAdd = script;
    }

    /// <summary>Components drawn by the generic list; the editor's own bookkeeping and scripts are shown elsewhere.</summary>
    private static bool Shown(Type type) =>
        type != typeof(Name) && type != typeof(Authored) && type != typeof(Scripts) && type != typeof(SceneLink) && type != typeof(SceneOverrides) && type != typeof(SceneLinkPart);

    /// <summary>Whether every edited object has the component, so there is nothing to add.</summary>
    private bool AllHave(ComponentInfo info)
    {
        foreach (var e in _edit.Targets)
            if (!info.Has(e)) return false;
        return true;
    }

    private void DrawTags(IReadOnlyList<ComponentInfo> tags)
    {
        Ui.Dim("Tags");
        for (var i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            if (tag.Type == typeof(SceneLinkContent)) continue; // the header says so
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
        if (_tagPicker.Draw(TypeCatalog.TagItems, t => ComponentInfo.For(t) is not { } c || AllHave(c), "Tags, by namespace") is { } picked)
            _toAdd = ComponentInfo.For(picked);
    }

    private Type? _show; // the component or script just added: scrolled to when it is drawn

    /// <summary>Brings the section about to be drawn into view when it was just added.</summary>
    private void ShowAdded(Type type)
    {
        if (_show != type) return;
        _show = null;
        ImGui.SetScrollHereY(0f);
    }

    private void DrawComponent(Entity entity, ComponentInfo component)
    {
        ShowAdded(component.Type);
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
            var open = Ui.Section(_extensions.EntityIcons.ForComponent(component.Type), component.Name, kept ? Kept : NeedsNote(component.Type) ?? OverrideNote(component.Meta.Name), closable: true, ref keep);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip)) Ui.Help(component.Name, XmlDocs.Summary(component.Type) ?? "");
            ComponentMenu(entity, component);
            if (open && _extensions.NeededPackage?.Invoke(component.Type) is { } need) DrawNeededPackage(component, need);
            if (open)
            {
                _context.Gui.TakeAssetChanges(); // only loads made while drawing this component belong to its edit
                var mixed = _edit.MixedOf(component); // before the read below, which shares its box
                // A box reused every frame: reading the component doesn't allocate (field values still box).
                var box = component.ReadShared(entity);
                _context.Gui.LeftLabels = true; // a game's drawer lines up with the built-in fields
                _fields.Overridden = _overrides?.View.FieldsOf(component.Meta) ?? [];
                var changed = _extensions.Inspectors.TryGetValue(component.Type, out var custom)
                    ? custom.Draw(_context, entity, box) // a game's drawer (EditorExtensions.AddInspector)
                    : _fields.DrawStruct(component.Struct!, box, entity.Id, mixed);
                _context.Gui.LeftLabels = false;
                _fields.Overridden = [];
                if (_fields.TakeOverrideAction() is { } asked) _after = () => OnOverrides(asked.Action, component.Meta.Name, null, asked.Field);
                if (changed)
                {
                    var spread = custom != null ? null : _fields.TakeSpread();
                    var loads = Merge(custom != null ? null : _fields.TakeAssetChanges(), _context.Gui.TakeAssetChanges());
                    var refs = loads is { } changes ? new AssetRefs(_assets, changes) : null;
                    if (!_scratch.TryGetValue(component.Type, out var before))
                        _scratch[component.Type] = before = RuntimeHelpers.GetObjectValue(box)!;
                    component.ReadInto!(entity, before); // the entity still holds the old value
                    _undo.Execute(SelectionCommands.Edit(component, _edit.Targets, before, box, IsMovingNumbers(component), spread, _assets, refs, _edit.Key));
                }
                if (component.Type == typeof(UI.UiRect) && !_edit.IsMulti) AnchorPresets.Draw(entity, _undo);
                if (component.Type == typeof(Graphics.ModelRenderer) && !_edit.IsMulti && _models?.MaterialCount(entity.Get<Graphics.ModelRenderer>().Model) is > 0 and var parts)
                    Ui.Dim(parts == 1 ? "The model has 1 material: index 0." : $"The model has {parts} materials: index 0 to {parts - 1}.");
                ImGui.Spacing();
            }
            if (!keep) _toRemove = component;
        }
        ImGui.PopID();
    }

    /// <summary>"needs 3D physics" for a component whose package the project doesn't have, else null.</summary>
    private string? NeedsNote(Type type) => _extensions.NeededPackage?.Invoke(type)?.Note;

    /// <summary>Says that a component does nothing without its package, with a button that adds the package.</summary>
    private static void DrawNeededPackage(ComponentInfo component, PackageNeed need)
    {
        Ui.Warning($"{component.Name} does nothing yet: it is part of {need.Name}, which this project doesn't have.", wrap: 0f);
        if (ImGui.Button($"{Icons.Add} Add {need.Name}")) need.Add();
        Ui.Tooltip("Adds the package to the project, then rebuilds and reloads. Your scene is kept.");
        ImGui.Spacing();
    }

    /// <summary>
    /// Whether the edit is a transform's number being dragged: each object then moves by the same amount. Typed values and
    /// menu edits make them equal.
    /// </summary>
    private static bool IsMovingNumbers(ComponentInfo component) =>
        component.Type.Namespace == typeof(Transforms.Transform3D).Namespace && ImGui.IsAnyItemActive()
        && ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.GetIO().WantTextInput;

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
            ImGui.TextWrapped($"{FieldNames.Readable(field.Name)}: {field.GetValue(box)}".Replace("%", "%%"));
    }

    // ---------------------------------------------------------------- scripts

    /// <summary>Above the script list, in YetiEditor: a new script, or one from a file. True when one was chosen.</summary>
    private bool ScriptActions()
    {
        if (_extensions.ScriptFiles is not { } files) return false;
        var width = (UiScaling.Px(320) - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        var create = ImGui.Button(Icons.Add + " Create script...", new Vector2(width, 0));
        Ui.Tooltip("Write a new C# script and attach it here");
        ImGui.SameLine();
        var import = ImGui.Button(Icons.Import + " Import...", new Vector2(width, 0));
        Ui.Tooltip("Copy a C# script file into the game and attach it here");
        if (create) files.Create([.. _edit.Targets]);
        else if (import) files.ChooseImport([.. _edit.Targets]);
        return create || import;
    }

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
            var match = _edit.IsMulti ? _edit.MatchScript(runner, i) : null;
            if (_edit.IsMulti && match == null) { } // not on all of them
            else if (script == null) DrawMissingScript(i, items[i]);
            else DrawScript(runner, entity, i, items.Length, script, match);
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

    private void DrawScript(ScriptRunner runner, Entity entity, int index, int count, Script script, SelectionEdit.ScriptMatch? match)
    {
        var indices = match?.Indices ?? [index];
        var multi = match != null;
        var movable = !multi && !Authoring.IsLinkedContent(entity); // the order of a prefab's scripts is the prefab's
        var type = script.GetType();
        ShowAdded(type);
        var serialized = SerializedType.For(type);
        var keep = true;
        var kept = _state.IsPlaying && _state.IsKept(entity, ComponentInfo.For(typeof(Scripts)));
        var scriptKey = _overrides?.View.Mine.Count > 0 && entity.Get<Scripts>().Items is { } all && index < all.Length ? LinkOverrides.ScriptKey(all, index) : null;
        var note = scriptKey == null ? null : OverrideNote("yeti.scripts", scriptKey);
        var open = Ui.Section(Icons.Script, type.Name, kept ? "script, kept after Stop" : note != null ? "script, " + note : "script", closable: true, ref keep);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip)) Ui.Help(type.FullName, XmlDocs.Summary(type) ?? "");
        if (ImGui.BeginPopupContextItem("##script-menu"))
        {
            if (_extensions.ScriptFiles is { } source)
            {
                if (ImGui.MenuItem("Open", "", false, source.CanOpen(type))) source.Open(type);
                ImGui.Separator();
            }
            if (ImGui.MenuItem("Copy Values")) _values.Copy(script);
            if (ImGui.MenuItem("Paste Values", "", false, _values.Script == type)) _after = () => PutScript(runner, indices, type, _values.GetFields());
            if (ImGui.MenuItem("Reset to Default", "", false, FieldEditor.NewOf(type) != null))
                _after = () => PutScript(runner, indices, type, SelectionCommands.ValuesOf(FieldEditor.NewOf(type)!));
            if (scriptKey != null) OverrideItems("yeti.scripts", scriptKey, editable: true);
            ImGui.Separator();
            if (ImGui.MenuItem("Move Up", "", false, index > 0 && movable)) _scriptMove = (index, index - 1);
            if (ImGui.MenuItem("Move Down", "", false, index < count - 1 && movable)) _scriptMove = (index, index + 1);
            if (ImGui.MenuItem("Remove Script")) _scriptToRemove = index;
            if (_state.IsPlaying && ComponentInfo.For(typeof(Scripts)) is { } scriptsInfo)
            {
                var why = _state.WhyCantKeep(entity);
                if (ImGui.MenuItem("Keep script values after Stop", "", kept, why == null) && !kept)
                    foreach (var target in _edit.Targets) _state.KeepComponent(target, typeof(Scripts));
                if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(why);
            }
            ImGui.EndPopup();
        }
        if (!keep) _scriptToRemove = index;
        if (!open) return;

        var enabled = script.Enabled;
        if (Ui.Checkbox("Enabled", ref enabled))
        {
            var commands = new List<EditorCommand>(indices.Length);
            for (var i = 0; i < indices.Length; i++)
                if (ScriptCommands.Find(runner, _edit.Targets[i], indices[i], type) is { } other && other.Enabled != enabled)
                    commands.Add(new ScriptEnabledCommand(runner, _edit.Targets[i], indices[i], type, enabled));
            if (commands.Count > 0) _undo.Execute(SelectionCommands.One(commands));
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(index == 0 || !movable);
        if (Ui.IconButton(Icons.Up + "##up", "Move up")) _scriptMove = (index, index - 1);
        ImGui.EndDisabled();
        ImGui.SameLine(0, 0);
        ImGui.BeginDisabled(index == count - 1 || !movable);
        if (Ui.IconButton(Icons.Down + "##down", "Move down")) _scriptMove = (index, index + 1);
        ImGui.EndDisabled();
        if (_extensions.ScriptFiles is { } sources && sources.CanOpen(type))
        {
            ImGui.SameLine(0, 0);
            if (Ui.IconButton(Icons.Open + "##open", "Open the script in your code editor")) sources.Open(type);
        }
        if (script.IsStarted)
        {
            ImGui.SameLine();
            Ui.Dim("running");
        }

        if (serialized.Fields.Count == 0) Ui.Dim("(no saved fields)");
        _fields.Overridden = scriptKey == null ? [] : _overrides!.View.FieldsOf(scriptKey, serialized);
        var edited = _fields.DrawFields(serialized.Meta, script, entity.Id, out var field, out var before, out var after, match?.Mixed);
        _fields.Overridden = [];
        if (_fields.TakeOverrideAction() is { } asked) _after = () => OnOverrides(asked.Action, "yeti.scripts", scriptKey, asked.Field);
        if (edited && serialized.Find(field!.Name) is { } f)
        {
            var refs = _fields.TakeAssetChanges() is { } changes ? new AssetRefs(_assets, changes) : null;
            _undo.Execute(SelectionCommands.EditScript(runner, _edit.Targets, indices, type, f, before, after, _fields.TakeSpread(), _assets, refs, _edit.Key));
        }
        if (serialized.SkippedFields.Count > 0)
        {
            ImGui.PushTextWrapPos(0);
            Ui.Dim("Not saved (unsupported type): " + string.Join(", ", serialized.SkippedFields));
            ImGui.PopTextWrapPos();
        }
    }

    /// <summary>Gives the script those values on everything edited (paste and reset), as one undo step.</summary>
    private void PutScript(ScriptRunner runner, int[] indices, Type type, IReadOnlyDictionary<string, object?> values)
    {
        if (SelectionCommands.PutScript(runner, _edit.Targets, indices, type, values, _assets) is { } command) _undo.Execute(command);
    }

    /// <summary>Adds a new <paramref name="type"/> script (default field values) as one undoable step.</summary>
    internal bool AddScript(Entity entity, Type type) => entity.IsAlive && AddScript([entity], type);

    private bool AddScript(IReadOnlyList<Entity> targets, Type type)
    {
        if (_state.Scripts is not { } runner) return false;
        var commands = new List<EditorCommand>(targets.Count);
        foreach (var entity in targets)
        {
            Script script;
            try { script = (Script)Activator.CreateInstance(type)!; }
            catch (Exception e)
            {
                _context.Status = $"Can't create {type.Name}: {(e is TargetInvocationException { InnerException: { } inner } ? inner.Message : e.Message)}";
                break;
            }
            var before = ScriptCommands.Snapshot(runner, entity);
            runner.Add(entity, script);
            commands.Add(new ScriptsDataCommand(runner, entity, before, ScriptCommands.Snapshot(runner, entity)));
        }
        if (commands.Count == 0) return false;
        _undo.Execute(SelectionCommands.One(commands));
        _context.Status = $"Added {type.Name}";
        return true;
    }

    /// <summary>Removes the lead's script at <paramref name="index"/> and the same script from the other edited objects.</summary>
    private void RemoveScript(int index)
    {
        if (_state.Scripts is not { } runner) return;
        var indices = _edit.IsMulti ? _edit.MatchScript(runner, index)?.Indices : [index];
        if (indices == null) return;
        var commands = new List<EditorCommand>(indices.Length);
        for (var i = 0; i < indices.Length; i++)
            if (RemoveScript(runner, _edit.Targets[i], indices[i]) is { } command) commands.Add(command);
        if (commands.Count > 0) _undo.Execute(SelectionCommands.One(commands));
    }

    private static ScriptsDataCommand? RemoveScript(ScriptRunner runner, Entity entity, int index)
    {
        var before = ScriptCommands.Snapshot(runner, entity);
        if (before == null || (uint)index >= (uint)before.Length) return null;
        var scripts = runner.GetScripts(entity);
        if (index < scripts.Length && scripts[index] is { } script) runner.Remove(script);
        else
        {
            // A missing type has no object: drop its data.
            var items = before.Where((_, i) => i != index).ToArray();
            entity.Get<Scripts>().Items = ScriptCommands.Copy(items);
            runner.Sync();
        }
        return new ScriptsDataCommand(runner, entity, before, ScriptCommands.Snapshot(runner, entity));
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
                if (type == typeof(Authored) || type == typeof(Scripts) || type == typeof(SceneLink) || type == typeof(SceneOverrides)) continue; // the editor adds these itself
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
