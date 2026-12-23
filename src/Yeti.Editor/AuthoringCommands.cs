using Yeti.Scenes;
using Yeti.Scripting;

namespace Yeti.Editor;

/// <summary>
/// Unlinks a linked scene instance (<see cref="Scenes.Scenes.MakeLocal"/>). Undo removes the now-local content, puts the
/// <see cref="SceneLink"/> back and spawns the content again from the source (its entities are new).
/// </summary>
internal sealed class MakeLocalCommand(Scenes.Scenes scenes, Entity root) : EditorCommand
{
    private SceneLink _link;
    private SceneOverride[]? _overrides;
    private List<Entity> _content = [];

    public override void Do(UndoStack stack)
    {
        var e = stack.Resolve(root);
        if (!e.IsAlive || !e.TryGet<SceneLink>(out _link)) return;
        _overrides = e.TryGet<SceneOverrides>(out var o) ? o.Items : null;
        _content = SceneLinks.ContentChildren(e);
        scenes.MakeLocal(e);
    }

    public override void Undo(UndoStack stack)
    {
        var e = stack.Resolve(root);
        if (!e.IsAlive || !_link.Scene.IsValid) return;
        var before = new List<Entity>();
        foreach (var child in _content)
        {
            var c = stack.Resolve(child);
            if (c.IsAlive) Collect(c, before);
        }
        foreach (var child in _content)
        {
            var c = stack.Resolve(child);
            if (c.IsAlive) c.DeleteTree();
        }
        _content = [];
        e.Add(_link);
        if (_overrides != null) e.Add(new SceneOverrides { Items = _overrides }); // applied as the content spawns
        scenes.RefreshLink(e, onlyIfEmpty: true);

        // The content was spawned again with new ids: later commands (redo of edits made after Make Local) find their
        // entities through the stack, in the same depth-first order as the source scene spawns them.
        var after = new List<Entity>();
        foreach (var child in e.Children)
            if (child.HasTag<SceneLinkContent>()) Collect(child, after);
        for (var i = 0; i < before.Count && i < after.Count; i++) stack.Remap(before[i], after[i]);
    }

    private static void Collect(Entity entity, List<Entity> into)
    {
        into.Add(entity);
        foreach (var child in entity.Children) Collect(child, into);
    }
}

/// <summary>
/// Sets one saved field of one script (by its index on the entity) to a value, live: the script object keeps running
/// (no recreation), and its data is flushed into <see cref="Scripts"/> so snapshots, saves and undo of deletes see it.
/// Edits of the same field merge while a widget is held.
/// </summary>
internal sealed class ScriptFieldCommand(ScriptRunner runner, Entity entity, int index, Type scriptType, SerializedField scriptField,
    object? before, object? after, AssetRefs? assets) : EditorCommand
{
    private object? _after = after;
    private bool _done;

    public override void AddTouched(UndoStack stack, HashSet<Entity> into) => into.Add(stack.Resolve(entity));

    public override object? MergeKey => assets == null ? (entity, index, scriptField) : null;

    public override void Do(UndoStack stack)
    {
        if (_done) assets?.Redo();
        _done = true;
        Apply(stack, _after);
    }

    public override void Undo(UndoStack stack)
    {
        Apply(stack, before);
        assets?.Undo();
    }

    public override void Discard() => assets?.Discard();

    private void Apply(UndoStack stack, object? value)
    {
        var e = stack.Resolve(entity);
        if (ScriptCommands.Find(runner, e, index, scriptType) is not { } script) return;
        scriptField.SetValue(script, SceneSchema.CopyValue(scriptField.Meta.Value, value));
        runner.Flush(e);
    }

    public override bool TryMerge(EditorCommand next, UndoStack stack)
    {
        if (next is not ScriptFieldCommand set || !Equals(set.MergeKey, MergeKey) || stack.Resolve(set.Entity) != stack.Resolve(entity)) return false;
        _after = set._after;
        return true;
    }

    private Entity Entity => entity;
}

/// <summary>Turns a script on or off (<see cref="Script.Enabled"/>), live, and flushes it into <see cref="Scripts"/>.</summary>
internal sealed class ScriptEnabledCommand(ScriptRunner runner, Entity entity, int index, Type scriptType, bool enabled) : EditorCommand
{
    public override void Do(UndoStack stack) => Apply(stack, enabled);
    public override void Undo(UndoStack stack) => Apply(stack, !enabled);
    public override void AddTouched(UndoStack stack, HashSet<Entity> into) => into.Add(stack.Resolve(entity));

    private void Apply(UndoStack stack, bool value)
    {
        var e = stack.Resolve(entity);
        if (ScriptCommands.Find(runner, e, index, scriptType) is not { } script) return;
        script.Enabled = value;
        runner.Flush(e);
    }
}

/// <summary>
/// A structural change to an entity's scripts (add, remove, reorder) recorded as its <see cref="Scripts"/> data before
/// and after: undo and redo put the data back and let the runner recreate the script objects from it (synced at once,
/// so the inspector stays aligned). The first "do" was done by the caller.
/// </summary>
internal sealed class ScriptsDataCommand(ScriptRunner runner, Entity entity, ScriptData[]? before, ScriptData[]? after) : EditorCommand
{
    private bool _first = true;

    public override void AddTouched(UndoStack stack, HashSet<Entity> into) => into.Add(stack.Resolve(entity));

    public override void Do(UndoStack stack)
    {
        if (_first) { _first = false; return; }
        Apply(stack, after);
    }

    public override void Undo(UndoStack stack) => Apply(stack, before);

    /// <summary>Null: the entity had no <see cref="Scripts"/> component.</summary>
    private void Apply(UndoStack stack, ScriptData[]? items)
    {
        var e = stack.Resolve(entity);
        if (!e.IsAlive) return;
        if (items == null)
        {
            if (e.Has<Scripts>()) e.Remove<Scripts>();
        }
        else
        {
            var copy = ScriptCommands.Copy(items); // a new array: the runner rebuilds the scripts from it
            if (e.Has<Scripts>()) e.Get<Scripts>().Items = copy;
            else e.Add(new Scripts { Items = copy });
        }
        runner.Sync();
    }
}

/// <summary>Helpers for the script commands and the script inspector.</summary>
internal static class ScriptCommands
{
    private static readonly StructMeta ScriptsMeta = SceneSchema.GetStruct(typeof(Scripts));

    /// <summary>The script at <paramref name="index"/> on <paramref name="entity"/> if it is still a <paramref name="type"/>.</summary>
    public static Script? Find(ScriptRunner runner, Entity entity, int index, Type type)
    {
        if (!entity.IsAlive) return null;
        var scripts = runner.GetScripts(entity);
        return (uint)index < (uint)scripts.Length && scripts[index] is { } s && s.GetType() == type ? s : null;
    }

    /// <summary>The entity's script data after a flush (a deep copy), or null without <see cref="Scripts"/>.</summary>
    public static ScriptData[]? Snapshot(ScriptRunner runner, Entity entity)
    {
        if (!entity.IsAlive || !entity.Has<Scripts>()) return null;
        runner.Flush(entity);
        return Copy(entity.Get<Scripts>().Items ?? []);
    }

    /// <summary>A deep copy of script data (field arrays and entity lists are copied, strings shared).</summary>
    public static ScriptData[] Copy(ScriptData[] items)
    {
        var box = (object)new Scripts { Items = items };
        return ((Scripts)SceneSchema.CopyStruct(ScriptsMeta, box)).Items ?? [];
    }
}
