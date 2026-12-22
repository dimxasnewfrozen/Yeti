using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Scripting;

namespace Yeti.Editor;

/// <summary>
/// The objects the inspector edits together: the selection without its read-only members, the components, tags and scripts
/// they all have, and which of their values differ. With one object it does nothing, so single selection costs what it did.
/// </summary>
internal sealed class SelectionEdit(EditorState state, EntityLabels labels, UndoStack undo)
{
    private const double RefreshSeconds = 0.25; // values also change by themselves: play mode, a game's edit-mode systems
    private const int LiveLimit = 500;          // above this many objects, values are compared again only when it is due

    private readonly List<Entity> _selection = [], _targets = [];
    private readonly List<ComponentInfo> _components = [], _tags = [];
    private readonly Dictionary<ComponentInfo, MixedNode> _mixed = [];
    private readonly Dictionary<int, ScriptMatch?> _scripts = [];
    private long _changes = -1;
    private long _refreshed;

    /// <summary>The object whose values are shown: the active one, or the first that can be edited.</summary>
    public Entity Lead { get; private set; }

    /// <summary>Every edited object, <see cref="Lead"/> first.</summary>
    public IReadOnlyList<Entity> Targets => _targets;

    /// <summary>Whether several objects are edited together.</summary>
    public bool IsMulti => _targets.Count > 1;

    /// <summary>How many selected objects are left out because they are read-only.</summary>
    public int Skipped { get; private set; }

    /// <summary>The components all of them have, in the lead's order.</summary>
    public IReadOnlyList<ComponentInfo> Components => _components;

    /// <summary>The tags all of them have.</summary>
    public IReadOnlyList<ComponentInfo> Tags => _tags;

    /// <summary>Changes when the objects do: part of the merge keys, so an edit never folds into one of another selection.</summary>
    public object Key { get; private set; } = new();

    /// <summary>Follows the selection. Call once per frame before drawing.</summary>
    public void Update()
    {
        var active = state.Selected;
        if (state.Selection.Count <= 1)
        {
            if (_selection.Count > 0) (Key, Skipped) = (new object(), 0);
            _selection.Clear();
            _targets.Clear();
            Lead = active;
            if (active.IsAlive) _targets.Add(active);
            return;
        }
        var now = Environment.TickCount64;
        var due = now - _refreshed >= RefreshSeconds * 1000;
        var same = SameSelection(active);
        if (same && !due && (_changes == undo.ChangeCount || _targets.Count > LiveLimit)) return;
        if (!same)
        {
            Key = new object();
            _selection.Clear();
            _selection.Add(active);
            foreach (var e in state.Selection) _selection.Add(e);
        }
        _refreshed = now;
        _changes = undo.ChangeCount;
        _targets.Clear();
        _mixed.Clear();
        _scripts.Clear();
        Skipped = 0;
        if (active.IsAlive && !state.IsReadOnly(active, labels)) _targets.Add(active);
        foreach (var e in state.Selection)
        {
            if (!e.IsAlive || e == active) continue;
            if (state.IsReadOnly(e, labels)) Skipped++;
            else _targets.Add(e);
        }
        if (active.IsAlive && state.IsReadOnly(active, labels)) Skipped++;
        Lead = _targets.Count > 0 ? _targets[0] : active;
        FindShared();
    }

    private bool SameSelection(Entity active)
    {
        var selection = state.Selection;
        if (_selection.Count != selection.Count + 1 || _selection[0] != active) return false;
        for (var i = 0; i < selection.Count; i++)
            if (_selection[i + 1] != selection[i]) return false;
        return true;
    }

    private void FindShared()
    {
        _components.Clear();
        _tags.Clear();
        if (!Lead.IsAlive) return;
        var info = labels.Of(Lead);
        foreach (var component in info.Components)
            if (AllHave(component)) _components.Add(component);
        foreach (var tag in info.Tags)
            if (AllHave(tag)) _tags.Add(tag);
    }

    private bool AllHave(ComponentInfo info)
    {
        for (var i = 1; i < _targets.Count; i++)
            if (!info.Has(_targets[i])) return false;
        return true;
    }

    /// <summary>Which values of a shared component differ; null for a single object. Worked out when first asked for after a change.</summary>
    public MixedNode? MixedOf(ComponentInfo info)
    {
        if (!IsMulti || info.Struct is not { } meta) return null;
        if (_mixed.TryGetValue(info, out var node)) return node;
        _mixed[info] = node = new MixedNode();
        var lead = System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(info.ReadShared(Lead))!;
        for (var i = 1; i < _targets.Count; i++)
            if (info.Has(_targets[i])) MultiEdit.Compare(meta, lead, info.ReadShared(_targets[i]), node);
        return node;
    }

    /// <summary>A script all the objects have: where it is on each, and which of its values differ.</summary>
    internal sealed record ScriptMatch(int[] Indices, MixedNode Mixed);

    /// <summary>
    /// Where the lead's script at <paramref name="index"/> is on every object (the same class, the same one of several), or
    /// null when one of them doesn't have it.
    /// </summary>
    public ScriptMatch? MatchScript(ScriptRunner runner, int index)
    {
        if (_scripts.TryGetValue(index, out var match)) return match;
        return _scripts[index] = Find(runner, index);
    }

    private ScriptMatch? Find(ScriptRunner runner, int index)
    {
        var scripts = runner.GetScripts(Lead);
        if ((uint)index >= (uint)scripts.Length || scripts[index] is not { } lead) return null;
        var type = lead.GetType();
        var ordinal = 0;
        for (var i = 0; i < index; i++)
            if (scripts[i]?.GetType() == type) ordinal++;
        var indices = new int[_targets.Count];
        indices[0] = index;
        var meta = SerializedType.For(type).Meta;
        var node = new MixedNode();
        for (var t = 1; t < _targets.Count; t++)
        {
            var others = _targets[t].Has<Scripts>() ? runner.GetScripts(_targets[t]) : [];
            var (at, left) = (-1, ordinal);
            for (var i = 0; i < others.Length && at < 0; i++)
                if (others[i]?.GetType() == type && left-- == 0) at = i;
            if (at < 0) return null;
            indices[t] = at;
            MultiEdit.Compare(meta, lead, others[at]!, node);
        }
        return new ScriptMatch(indices, node);
    }
}

/// <summary>The inspector's undoable edits of one or several objects at once, each one step.</summary>
internal static class SelectionCommands
{
    /// <summary>
    /// The edit of a component on <paramref name="targets"/>[0] from <paramref name="before"/> to <paramref name="after"/>,
    /// carried to the others: only the fields it changed (and <paramref name="spread"/>'s).
    /// <paramref name="leadAssets"/> are the loads the edit took.
    /// </summary>
    public static EditorCommand Edit(ComponentInfo info, IReadOnlyList<Entity> targets, object before, object after, bool relative,
        FieldSpread? spread, AssetServer assets, AssetRefs? leadAssets, object key)
    {
        var lead = new SetComponentCommand(targets[0], info, info.Copy(before), info.Copy(after), (targets[0], info), leadAssets);
        if (targets.Count == 1) return lead;
        var commands = new List<EditorCommand>(targets.Count) { lead };
        for (var i = 1; i < targets.Count; i++)
        {
            var e = targets[i];
            var old = info.Get!(e);
            var now = info.Copy(old);
            MultiEdit.Transfer(info.Struct!, before, after, now, relative);
            if (spread != null) MultiEdit.Copy(spread, after, now);
            commands.Add(new SetComponentCommand(e, info, old, now, (e, info), MultiEdit.References(assets, info.Struct!, old, now)));
        }
        return new CompositeCommand(commands, (key, info));
    }

    /// <summary>Gives every target <paramref name="value"/> as its component, adding it where it is missing.</summary>
    public static EditorCommand Put(ComponentInfo info, IReadOnlyList<Entity> targets, object value, AssetServer assets)
    {
        var commands = new List<EditorCommand>(targets.Count);
        foreach (var e in targets)
        {
            if (info.Has(e))
            {
                var old = info.Get!(e);
                commands.Add(new SetComponentCommand(e, info, old, info.Copy(value), null, MultiEdit.References(assets, info.Struct!, old, value)));
            }
            else commands.Add(new AddComponentCommand(e, info, info.Copy(value)));
        }
        return One(commands);
    }

    /// <summary>Adds a component or tag with its default value to the targets without it; null if all have it.</summary>
    public static EditorCommand? Add(ComponentInfo info, IReadOnlyList<Entity> targets)
    {
        var commands = new List<EditorCommand>();
        foreach (var e in targets)
            if (!info.Has(e)) commands.Add(new AddComponentCommand(e, info, null));
        return commands.Count > 0 ? One(commands) : null;
    }

    /// <summary>Removes a component or tag from the targets with it; null if none has it.</summary>
    public static EditorCommand? Remove(ComponentInfo info, IReadOnlyList<Entity> targets)
    {
        var commands = new List<EditorCommand>();
        foreach (var e in targets)
            if (info.Has(e)) commands.Add(new RemoveComponentCommand(e, info));
        return commands.Count > 0 ? One(commands) : null;
    }

    /// <summary>
    /// The edit of one field of a script (<paramref name="indices"/>[i]: which one it is on target i), carried to the others
    /// as in <see cref="Edit"/>.
    /// </summary>
    public static EditorCommand EditScript(ScriptRunner runner, IReadOnlyList<Entity> targets, IReadOnlyList<int> indices, Type type, SerializedField field,
        object? before, object? after, FieldSpread? spread, AssetServer assets, AssetRefs? leadAssets, object key)
    {
        var lead = new ScriptFieldCommand(runner, targets[0], indices[0], type, field, before, after, leadAssets);
        if (targets.Count == 1) return lead;
        var commands = new List<EditorCommand>(targets.Count) { lead };
        var changed = !MultiEdit.Same(field.Meta.Value, before, after);
        var inner = spread is { Path.Length: > 1 } ? spread with { Path = spread.Path[1..] } : null; // from the field's own value on
        for (var i = 1; i < targets.Count; i++)
        {
            if (ScriptCommands.Find(runner, targets[i], indices[i], type) is not { } script) continue;
            var old = SceneSchema.CopyValue(field.Meta.Value, field.GetValue(script));
            var now = changed ? MultiEdit.Transfer(field.Meta.Value, before, after, old, relative: false) : old;
            if (spread != null)
            {
                if (inner != null && now != null && after != null)
                {
                    now = System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(now)!;
                    MultiEdit.Copy(inner, after, now);
                }
                else now = MultiEdit.CopyParts(after, now, spread.Parts);
            }
            commands.Add(new ScriptFieldCommand(runner, targets[i], indices[i], type, field, old, now, MultiEdit.References(assets, field.Meta.Value, old, now)));
        }
        return new CompositeCommand(commands, (key, type, indices[0], field));
    }

    /// <summary>Gives the script every value in <paramref name="values"/> (by field name) on all targets; null when nothing changes.</summary>
    public static EditorCommand? PutScript(ScriptRunner runner, IReadOnlyList<Entity> targets, IReadOnlyList<int> indices, Type type,
        IReadOnlyDictionary<string, object?> values, AssetServer assets)
    {
        var commands = new List<EditorCommand>();
        for (var i = 0; i < targets.Count; i++)
        {
            if (ScriptCommands.Find(runner, targets[i], indices[i], type) is not { } script) continue;
            foreach (var field in SerializedType.For(type).Fields)
            {
                if (!values.TryGetValue(field.Name, out var value)) continue;
                var old = SceneSchema.CopyValue(field.Meta.Value, field.GetValue(script));
                if (MultiEdit.Same(field.Meta.Value, old, value)) continue;
                commands.Add(new ScriptFieldCommand(runner, targets[i], indices[i], type, field, old, value, MultiEdit.References(assets, field.Meta.Value, old, value)));
            }
        }
        return commands.Count > 0 ? new CompositeCommand(commands) : null;
    }

    /// <summary>A script's saved values by field name, sharing nothing with it.</summary>
    public static Dictionary<string, object?> ValuesOf(object script)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in SerializedType.For(script.GetType()).Fields) values[field.Name] = SceneSchema.CopyValue(field.Meta.Value, field.GetValue(script));
        return values;
    }

    public static EditorCommand One(List<EditorCommand> commands) => commands.Count == 1 ? commands[0] : new CompositeCommand(commands);
}

/// <summary>
/// The component or script values copied in the inspector, to paste elsewhere. It keeps the assets they name loaded, and
/// forgets references to entities that are gone by the time of the paste.
/// </summary>
internal sealed class ValueClipboard(AssetServer assets)
{
    private readonly List<int> _held = [];
    private object? _value;
    private Dictionary<string, object?>? _fields;

    /// <summary>The copied component's type, or null.</summary>
    public ComponentInfo? Component { get; private set; }

    /// <summary>The copied script's class, or null.</summary>
    public Type? Script { get; private set; }

    public void Copy(ComponentInfo info, Entity from)
    {
        Clear();
        Component = info;
        _value = info.Get!(from);
        foreach (var field in info.Struct!.Fields) MultiEdit.CollectAssets(field.Value, field.Field.GetValue(_value), _held);
        Hold();
    }

    public void Copy(object script)
    {
        Clear();
        Script = script.GetType();
        _fields = SelectionCommands.ValuesOf(script);
        foreach (var field in SerializedType.For(Script).Fields) MultiEdit.CollectAssets(field.Meta.Value, _fields[field.Name], _held);
        Hold();
    }

    /// <summary>The copied component value, to paste (a new copy).</summary>
    public object GetValue()
    {
        var copy = Component!.Copy(_value!);
        foreach (var field in Component.Struct!.Fields)
            if (SceneSchema.HasReferences(field.Value)) field.Field.SetValue(copy, Living(field.Value, field.Field.GetValue(copy)));
        return copy;
    }

    /// <summary>The copied script's values by field, to paste.</summary>
    public Dictionary<string, object?> GetFields()
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in SerializedType.For(Script!).Fields)
            copy[field.Name] = Living(field.Meta.Value, SceneSchema.CopyValue(field.Meta.Value, _fields![field.Name]));
        return copy;
    }

    /// <summary><paramref name="value"/> with references to deleted entities cleared.</summary>
    private static object? Living(ValueMeta meta, object? value)
    {
        if (value == null || !SceneSchema.HasReferences(meta)) return value;
        switch (meta.Kind)
        {
            case ValueKind.Entity:
                return ((Entity)value).IsAlive ? value : default(Entity);
            case ValueKind.Struct:
                foreach (var field in meta.Struct!.Fields) field.Field.SetValue(value, Living(field.Value, field.Field.GetValue(value)));
                return value;
            case ValueKind.Array or ValueKind.List:
                var items = (System.Collections.IList)value;
                for (var i = 0; i < items.Count; i++) items[i] = Living(meta.Element!, items[i]);
                return value;
            default:
                return value;
        }
    }

    private void Hold()
    {
        _held.RemoveAll(id => assets.GetPath(id) == null);
        foreach (var id in _held) assets.AddRef(id);
    }

    private void Clear()
    {
        foreach (var id in _held)
            if (assets.GetPath(id) != null) assets.Release(id);
        _held.Clear();
        (Component, Script, _value, _fields) = (null, null, null, null);
    }
}
