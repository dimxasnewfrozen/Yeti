using System.Reflection;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Scripting;

namespace Yeti.Editor;

/// <summary>
/// The overrides of linked instances as the editor shows them: what a linked entity overrides, for the marks in the inspector and
/// the hierarchy. Read again only when an instance's list changes; asking allocates nothing otherwise.
/// </summary>
internal sealed class OverrideView
{
    private readonly Scenes.Scenes _scenes;
    private readonly Dictionary<Entity, (SceneOverride[] Items, HashSet<Entity> Marked)> _marked = [];
    private readonly Dictionary<string, FieldInfo[][]> _paths = new(StringComparer.Ordinal);
    private Entity _entity;
    private SceneOverride[]? _items;

    public OverrideView(Scenes.Scenes scenes)
    {
        _scenes = scenes;
        scenes.LinkRefreshed += _ => _marked.Clear();
    }

    /// <summary>The instance root that holds the overrides of the entity last given to <see cref="Look"/>; the null entity outside instances.</summary>
    public Entity Root { get; private set; }

    /// <summary>What names that entity in them; null for the root itself.</summary>
    public string? Target { get; private set; }

    /// <summary>The overrides of that entity.</summary>
    public IReadOnlyList<SceneOverride> Mine => _mine;

    private readonly List<SceneOverride> _mine = [];

    /// <summary>Turns to <paramref name="entity"/>. Every frame.</summary>
    public void Look(Entity entity)
    {
        var root = LinkOverrides.OwnerOf(entity);
        var items = ItemsOf(root);
        if (entity == _entity && ReferenceEquals(items, _items)) return;
        (_entity, _items, Root) = (entity, items, root);
        Target = root.IsAlive && root != entity ? LinkOverrides.PathOf(entity, root) : null;
        _mine.Clear();
        _paths.Clear();
        if (Target != null)
            foreach (var item in items)
                if (item.Target == Target) _mine.Add(item);
    }

    private static readonly SceneOverride[] None = [];

    public static SceneOverride[] ItemsOf(Entity root) => root.IsAlive && root.TryGet<SceneOverrides>(out var o) ? o.Items ?? None : None;

    /// <summary>What was done to a component of the entity as a whole; null when nothing, <see cref="SceneOverrideKind.Set"/> for changed fields.</summary>
    public SceneOverrideKind? KindOf(string component, string? script = null)
    {
        for (var i = 0; i < _mine.Count; i++)
            if (_mine[i].Component == component && _mine[i].Script == script) return _mine[i].Kind;
        return null;
    }

    /// <summary>The overridden fields of a component, as steps from the component down.</summary>
    public FieldInfo[][] FieldsOf(ComponentMeta meta)
    {
        if (_mine.Count == 0) return [];
        if (_paths.TryGetValue(meta.Name, out var paths)) return paths;
        var found = new List<FieldInfo[]>();
        foreach (var item in _mine)
            if (item.Component == meta.Name && item.Kind == SceneOverrideKind.Set && LinkOverrides.FindField(meta, item.Field) is { } fields)
                found.Add(Array.ConvertAll(fields, static f => f.Field));
        return _paths[meta.Name] = [.. found];
    }

    /// <summary>The overridden fields of a script.</summary>
    public FieldInfo[][] FieldsOf(string script, SerializedType type)
    {
        if (_mine.Count == 0) return [];
        if (_paths.TryGetValue(script, out var paths)) return paths;
        var found = new List<FieldInfo[]>();
        foreach (var item in _mine)
            if (item.Script == script && item.Kind == SceneOverrideKind.Set && type.Find(item.Field ?? "") is { } field)
                found.Add([field.Meta.Field]);
        return _paths[script] = [.. found];
    }

    /// <summary>Whether <paramref name="entity"/> differs from its prefab (hierarchy rows).</summary>
    public bool IsMarked(Entity entity)
    {
        var root = LinkOverrides.OwnerOf(entity);
        var items = ItemsOf(root);
        if (items.Length == 0) return false;
        if (!_marked.TryGetValue(root, out var known) || !ReferenceEquals(known.Items, items))
        {
            if (_marked.Count > 256) _marked.Clear(); // roots deleted since
            var index = LinkOverrides.Index(root);
            var marked = new HashSet<Entity> { root };
            foreach (var item in items)
                if (item.Target != null && index.TryGetValue(item.Target, out var e)) marked.Add(e);
            _marked[root] = known = (items, marked);
        }
        return known.Marked.Contains(entity);
    }

    /// <summary>Each override of an instance with its state, for its list; made again when the list changes.</summary>
    public IReadOnlyList<(SceneOverride Override, SceneOverrideState State, string Label)> ListOf(Entity root, EntityLabels labels)
    {
        var items = ItemsOf(root);
        if (root == _listRoot && ReferenceEquals(items, _listItems)) return _list;
        (_listRoot, _listItems) = (root, items);
        _list.Clear();
        var index = LinkOverrides.Index(root);
        foreach (var (item, state) in _scenes.CheckOverrides(root))
        {
            var entity = item.Target != null && index.TryGetValue(item.Target, out var e) ? labels.Label(e) : $"(entity {item.Target})";
            var what = item.Script?[(item.Script.LastIndexOf('.') + 1)..] ?? item.Component?[(item.Component.LastIndexOf('.') + 1)..];
            var change = item.Kind switch
            {
                SceneOverrideKind.Add => $"{what} added",
                SceneOverrideKind.Remove => $"{what} removed",
                _ => $"{what}: {FieldText(item)}",
            };
            _list.Add((item, state, $"{entity} — {change}"));
        }
        return _list;
    }

    /// <summary>A field as the inspector names it: "Material / Roughness".</summary>
    private static string FieldText(in SceneOverride item)
    {
        if (item.Script == null && item.Component != null && SceneSchema.Find(item.Component) is { IsTag: false } meta && LinkOverrides.FindField(meta, item.Field) is { } fields)
            return string.Join(" / ", Array.ConvertAll(fields, static f => FieldEditor.LabelOf(f.Field)));
        return FieldNames.Readable(item.Field ?? "");
    }

    private readonly List<(SceneOverride, SceneOverrideState, string)> _list = [];
    private Entity _listRoot;
    private SceneOverride[]? _listItems;

    /// <summary>Why an override does nothing, for its tooltip.</summary>
    public static string Describe(SceneOverrideState state) => state switch
    {
        SceneOverrideState.MissingEntity => "The prefab no longer has this entity. The override is kept in case it comes back; revert it to drop it.",
        SceneOverrideState.MissingComponent => "The entity no longer has this component or script in the prefab. The override is kept in case it comes back; revert it to drop it.",
        SceneOverrideState.MissingField => "The component no longer has this field, or it can't hold the value. Revert it to drop it.",
        SceneOverrideState.UnknownType => "No loaded type has this name. The override is kept as it is.",
        _ => "",
    };
}

/// <summary>Which override actions a field's menu asked for (<see cref="FieldEditor.TakeOverrideAction"/>).</summary>
internal enum OverrideAction
{
    Revert,
    Apply,
}

/// <summary>Sets overridden values back to the prefab's. Undo puts the overrides back and applies them.</summary>
internal sealed class RevertOverridesCommand(Scenes.Scenes scenes, ScriptRunner? runner, Entity root, Func<SceneOverride, bool> which) : EditorCommand
{
    private SceneOverride[] _before = [];

    public override void Do(UndoStack stack)
    {
        var e = stack.Resolve(root);
        if (!e.IsAlive || !e.Has<SceneLink>()) return;
        runner?.Flush();
        _before = OverrideView.ItemsOf(e);
        scenes.RevertOverrides(e, which);
        runner?.Sync();
    }

    public override void Undo(UndoStack stack)
    {
        var e = stack.Resolve(root);
        if (!e.IsAlive || !e.Has<SceneLink>() || _before.Length == 0) return;
        runner?.Flush();
        if (e.Has<SceneOverrides>()) e.Get<SceneOverrides>().Items = _before;
        else e.Add(new SceneOverrides { Items = _before });
        scenes.ReapplyOverrides(e);
        runner?.Sync();
    }
}

/// <summary>
/// Moves overrides into the prefab's file (<see cref="Scenes.Scenes.ApplyOverridesToSource"/>). Undo writes the file's old contents
/// and puts the overrides back, unless the file was changed by something else since.
/// </summary>
internal sealed class ApplyOverridesCommand : EditorCommand
{
    private readonly Scenes.Scenes _scenes;
    private readonly ScriptRunner? _runner;
    private readonly Entity _root;
    private readonly string _file;
    private readonly byte[] _oldFile, _newFile;
    private readonly SceneOverride[] _oldItems, _newItems;
    private readonly Action<string> _status;

    /// <exception cref="InvalidOperationException">The prefab isn't loaded from a file on disk.</exception>
    public ApplyOverridesCommand(Scenes.Scenes scenes, ScriptRunner? runner, Entity root, Func<SceneOverride, bool> which, Action<string> status)
    {
        (_scenes, _runner, _root, _status) = (scenes, runner, root, status);
        runner?.Flush();
        _oldItems = OverrideView.ItemsOf(root);
        _newFile = scenes.BuildSource(root, which, out _file, out _newItems);
        _oldFile = File.ReadAllBytes(_file);
    }

    /// <summary>How many overrides move.</summary>
    public int Count => _oldItems.Length - _newItems.Length;

    /// <summary>The prefab's file.</summary>
    public string FilePath => _file;

    public override void Do(UndoStack stack) => Replace(stack, _oldFile, _newFile, _newItems);

    public override void Undo(UndoStack stack) => Replace(stack, _newFile, _oldFile, _oldItems);

    private void Replace(UndoStack stack, byte[] expected, byte[] file, SceneOverride[] items)
    {
        var e = stack.Resolve(_root);
        if (!e.IsAlive || !e.Has<SceneLink>()) return;
        try
        {
            if (!File.ReadAllBytes(_file).AsSpan().SequenceEqual(expected))
            {
                _status($"{Path.GetFileName(_file)} was changed since, so it was left as it is.");
                return;
            }
            _scenes.ReplaceSource(e, _file, file, items);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status($"Can't write {Path.GetFileName(_file)}: {ex.Message}");
        }
        _runner?.Sync();
    }
}

/// <summary>The override parts of the inspector: the marks' actions, an entity's line in the header, and an instance's list.</summary>
internal sealed class OverridePanel(EditorState state, UndoStack undo, EntityLabels labels, Scenes.Scenes scenes, AssetServer assets, Action<string> status)
{
    public OverrideView View { get; } = state.Overrides!;

    /// <summary>Reverts the overrides of the instance of <paramref name="entity"/> that match, as one undo step.</summary>
    public void Revert(Entity entity, Func<SceneOverride, bool> which)
    {
        var root = LinkOverrides.OwnerOf(entity);
        if (!root.IsAlive || !Array.Exists(OverrideView.ItemsOf(root), i => which(i))) return;
        undo.Execute(new RevertOverridesCommand(scenes, state.Scripts, root, which));
        status("Reverted to the prefab");
    }

    /// <summary>Writes the matching overrides into the prefab, as one undo step.</summary>
    public void Apply(Entity entity, Func<SceneOverride, bool> which)
    {
        var root = LinkOverrides.OwnerOf(entity);
        if (!root.IsAlive || state.IsPlaying) return;
        ApplyOverridesCommand command;
        try
        {
            command = new ApplyOverridesCommand(scenes, state.Scripts, root, which, status);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            status(e.Message);
            return;
        }
        if (command.Count == 0)
        {
            status("Nothing to apply: it refers to objects outside the prefab, or its target is gone.");
            return;
        }
        undo.Execute(command);
        status($"Applied {command.Count} to {Path.GetFileName(command.FilePath)}");
    }

    /// <summary>For an entity of a linked instance: which prefab it is from, the way to the instance, and revert and apply for all of it.</summary>
    public void DrawContentHeader(Entity entity, Action<Action> after)
    {
        var root = View.Root;
        if (!root.IsAlive) return;
        ImGui.PushTextWrapPos(0);
        Ui.Dim($"From {Authoring.SourcePath(root, assets) ?? "a linked scene"}. Changes here are this instance's own.");
        ImGui.PopTextWrapPos();
        if (ImGui.SmallButton("Select Instance")) after(() => state.Selected = root);
        if (View.Mine.Count == 0) return;
        var target = View.Target;
        ImGui.SameLine();
        if (ImGui.SmallButton("Revert Object")) after(() => Revert(entity, o => o.Target == target));
        Ui.Tooltip("Everything this object overrides goes back to the prefab's values.");
        ImGui.SameLine();
        ImGui.BeginDisabled(state.IsPlaying);
        if (ImGui.SmallButton("Apply Object")) after(() => Apply(entity, o => o.Target == target));
        ImGui.EndDisabled();
        Ui.Tooltip("Writes everything this object overrides into the prefab's file, for all its instances.");
    }

    /// <summary>For an instance's root: every override, each with revert and apply.</summary>
    public void DrawList(Entity root, Action<Action> after)
    {
        var list = View.ListOf(root, labels);
        if (list.Count == 0) return;
        ImGui.PushID("overrides");
        var keep = true;
        var open = Ui.Section(Icons.Prefab, "Overrides", Counts(list.Count), closable: false, ref keep);
        if (open)
        {
            if (ImGui.SmallButton("Revert All")) after(() => Revert(root, static _ => true));
            ImGui.SameLine();
            ImGui.BeginDisabled(state.IsPlaying);
            if (ImGui.SmallButton("Apply All to Prefab")) after(() => Apply(root, static _ => true));
            ImGui.EndDisabled();
            Ui.Tooltip("Writes them into the prefab's file, for all its instances.");
            for (var i = 0; i < list.Count; i++)
            {
                var (item, itemState, label) = list[i];
                ImGui.PushID(i);
                if (Ui.IconButton(Icons.Revert + "##revert", "Revert")) after(() => Revert(root, o => o.SameKey(item)));
                ImGui.SameLine(0, 0);
                ImGui.BeginDisabled(state.IsPlaying || itemState != SceneOverrideState.Applied);
                if (Ui.IconButton(Icons.Save + "##apply", "Apply to prefab")) after(() => Apply(root, o => o.SameKey(item)));
                ImGui.EndDisabled();
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                if (itemState == SceneOverrideState.Applied) ImGui.TextUnformatted(label);
                else Ui.Colored(EditorTheme.Current.Warning, Icons.Warning + " " + label);
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
                    Ui.Help(label, itemState == SceneOverrideState.Applied ? item.Value ?? "" : OverrideView.Describe(itemState));
                if (ImGui.IsItemClicked() && item.Target != null && LinkOverrides.Index(root).TryGetValue(item.Target, out var entity)) after(() => state.Selected = entity);
                ImGui.PopID();
            }
        }
        ImGui.PopID();
    }

    private static readonly Dictionary<int, string> CountTexts = [];

    private static string Counts(int n) => CountTexts.TryGetValue(n, out var text) ? text : CountTexts[n] = n == 1 ? "1 difference" : $"{n} differences";
}
