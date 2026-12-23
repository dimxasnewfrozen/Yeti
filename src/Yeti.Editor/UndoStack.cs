using System.Numerics;
using Yeti.Assets;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// The editor's undo/redo history. Every edit runs as an <see cref="EditorCommand"/> through <see cref="Execute"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Merging:</b> a command with a merge key replaces the newest command's "after" state when that command has the same
/// key and is still open, so a drag or a continuous edit of one field is one undo step. <see cref="CloseMerge"/> (called
/// when no widget or gizmo is active) ends it.
/// </para>
/// <para>
/// <b>Entity identity:</b> undoing a delete recreates entities under new ids. The stack remembers old handle → new handle,
/// and commands look their entities up through <see cref="Resolve"/>, so older commands keep working.
/// </para>
/// </remarks>
internal sealed class UndoStack
{
    /// <summary>How many edits are kept (<see cref="EditorConfig.UndoLimit"/>); older ones are dropped.</summary>
    public int Limit { get; set; } = 256;
    private readonly List<EditorCommand> _done = [];
    private readonly List<EditorCommand> _undone = [];
    private readonly Dictionary<Entity, Entity> _remap = new();
    private bool _open;

    /// <summary>
    /// False while the game plays: commands still run, but aren't recorded (Stop throws those edits away anyway).
    /// </summary>
    public bool Recording { get; set; } = true;

    /// <summary>
    /// Runs after every undo and redo, which may have recreated entities, and after every recorded edit: at once for a
    /// one-off edit (placement, paste, delete, duplicate), and when the merge closes for a merged one (the end of a
    /// gizmo drag), not on every frame of it. The editor calls <see cref="App.NotifyWorldRestored"/> from it, so physics
    /// bodies match the world before the next query, also in paused edit mode.
    /// </summary>
    public Action? Restored { get; set; }

    /// <summary>
    /// The entities whose values the edit, undo or redo that <see cref="Restored"/> is being raised for changed. The editor
    /// records them as overrides when they belong to a prefab instance.
    /// </summary>
    public HashSet<Entity> Touched { get; } = [];

    private void Notify(EditorCommand command)
    {
        Touched.Clear();
        command.AddTouched(this, Touched);
        Restored?.Invoke();
        Touched.Clear();
    }

    /// <summary>
    /// Counts changes to the world through the history: every executed command (merged ones too), undo and redo. The
    /// editor compares it with the value at the last save or open to show the scene as dirty. Never reset, also not by
    /// <see cref="Clear"/>.
    /// </summary>
    public long ChangeCount { get; private set; }

    public bool CanUndo => _done.Count > 0;
    public bool CanRedo => _undone.Count > 0;
    public int Count => _done.Count;

    /// <summary>The handle that now stands for <paramref name="entity"/> (itself unless it was recreated by undo/redo).</summary>
    public Entity Resolve(Entity entity)
    {
        for (var i = 0; i < 64 && _remap.TryGetValue(entity, out var next); i++) entity = next;
        return entity;
    }

    /// <summary>Records that <paramref name="old"/> now lives on as <paramref name="now"/>.</summary>
    public void Remap(Entity old, Entity now)
    {
        if (old != now && old != default) _remap[old] = now;
    }

    /// <summary>Runs <paramref name="command"/> and records it (merging into the open command with the same key).</summary>
    public void Execute(EditorCommand command)
    {
        command.Do(this);
        if (command.ChangesScene) ChangeCount++;
        if (_group != null)
        {
            _group.Add(command);
            return;
        }
        Record(command);
    }

    private List<EditorCommand>? _group;

    /// <summary>Runs <paramref name="edits"/>, whose commands become one undo step.</summary>
    public void AsOne(Action edits)
    {
        if (_group != null)
        {
            edits(); // part of the outer step
            return;
        }
        CloseMerge();
        var group = _group = [];
        try { edits(); }
        finally
        {
            _group = null;
            if (group.Count > 0) Record(group.Count == 1 ? group[0] : new CompositeCommand(group));
            CloseMerge();
        }
    }

    private void Record(EditorCommand command)
    {
        if (!Recording && !command.RecordWhilePlaying)
        {
            command.Discard();
            return;
        }
        DiscardAll(_undone);
        if (_open && command.MergeKey != null && _done.Count > 0 && _done[^1].TryMerge(command, this))
        {
            command.Discard();
            return;
        }
        if (_open && _done.Count > 0) Notify(_done[^1]); // the open merged edit ends here
        _done.Add(command);
        if (_done.Count > Limit)
        {
            _done[0].Discard();
            _done.RemoveAt(0);
        }
        _open = command.MergeKey != null;
        if (!_open) Notify(command); // a merged edit notifies when its merge closes
    }

    private static void DiscardAll(List<EditorCommand> commands)
    {
        foreach (var command in commands) command.Discard();
        commands.Clear();
    }

    /// <summary>Ends the current merge: the next edit starts a new undo step.</summary>
    public void CloseMerge()
    {
        if (!_open) return;
        _open = false;
        if (_done.Count > 0) Notify(_done[^1]);
    }

    public bool Undo()
    {
        if (_done.Count == 0) return false;
        var command = _done[^1];
        _done.RemoveAt(_done.Count - 1);
        command.Undo(this);
        if (command.ChangesScene) ChangeCount++;
        _undone.Add(command);
        _open = false;
        Notify(command);
        return true;
    }

    public bool Redo()
    {
        if (_undone.Count == 0) return false;
        var command = _undone[^1];
        _undone.RemoveAt(_undone.Count - 1);
        command.Do(this);
        if (command.ChangesScene) ChangeCount++;
        _done.Add(command);
        _open = false;
        Notify(command);
        return true;
    }

    public void Clear()
    {
        DiscardAll(_done);
        DiscardAll(_undone);
        _remap.Clear();
        _open = false;
    }

    /// <summary>
    /// Drops the world edits and keeps the asset edits (<see cref="EditorCommand.RecordWhilePlaying"/>), in order: Play
    /// and Stop replace the world, so its edits can't be undone across them, but an animation graph edited while playing
    /// is still the same file afterwards.
    /// </summary>
    public void ClearWorldCommands()
    {
        KeepAssetCommands(_done);
        KeepAssetCommands(_undone);
        _remap.Clear();
        _open = false;
    }

    private static void KeepAssetCommands(List<EditorCommand> commands)
    {
        var kept = 0;
        for (var i = 0; i < commands.Count; i++)
        {
            if (commands[i].RecordWhilePlaying) commands[kept++] = commands[i];
            else commands[i].Discard();
        }
        commands.RemoveRange(kept, commands.Count - kept);
    }

    /// <summary>The undoable commands, oldest first (for <see cref="UndoHistoryFile"/>).</summary>
    internal IReadOnlyList<EditorCommand> Done => _done;

    /// <summary>The redoable commands; the last one is redone next.</summary>
    internal IReadOnlyList<EditorCommand> Undone => _undone;

    /// <summary>
    /// Replaces the history with commands rebuilt after a reload (<see cref="UndoHistoryFile"/>), without running them:
    /// the world already is in the state they describe. Doesn't count as a change.
    /// </summary>
    internal void Load(IEnumerable<EditorCommand> done, IEnumerable<EditorCommand> undone)
    {
        Clear();
        _done.AddRange(done);
        _undone.AddRange(undone);
        while (_done.Count > Limit) _done.RemoveAt(0);
    }
}

/// <summary>One undoable edit. <see cref="Do"/> also runs for redo.</summary>
internal abstract class EditorCommand
{
    /// <summary>Commands with equal keys merge while the edit is open (null: never).</summary>
    public virtual object? MergeKey => null;

    /// <summary>
    /// Whether it changes the open scene (counted by <see cref="UndoStack.ChangeCount"/>, so the scene shows unsaved).
    /// False for edits of other files, such as an animation graph asset, which track their own unsaved state.
    /// </summary>
    public virtual bool ChangesScene => true;

    /// <summary>
    /// Whether it is recorded while the game plays (<see cref="UndoStack.Recording"/> off). Asset edits are: Stop
    /// doesn't throw them away, unlike world edits.
    /// </summary>
    public virtual bool RecordWhilePlaying => false;

    public abstract void Do(UndoStack stack);
    public abstract void Undo(UndoStack stack);

    /// <summary>Adds the entities whose components, tags or scripts it changes (as they are now) to <paramref name="into"/>.</summary>
    public virtual void AddTouched(UndoStack stack, HashSet<Entity> into) { }

    /// <summary>Absorbs a later command with the same key (keeping this command's "before"); false if it can't.</summary>
    public virtual bool TryMerge(EditorCommand next, UndoStack stack) => false;

    /// <summary>The command left the history for good (cleared, trimmed, overwritten by a new edit, or never recorded).</summary>
    public virtual void Discard() { }
}

/// <summary>
/// Asset references an inspector edit changed. The command holds a reference to each old asset, so undo never restores
/// a handle nothing references; each "do" holds the new one (the first was taken by the load), and each undo drops it.
/// The old references are released when the command leaves the history. A "done" edit's new reference is kept, like a
/// scene's: the entity now uses that asset.
/// </summary>
internal sealed class AssetRefs
{
    private readonly AssetServer _assets;
    private readonly (int Old, int New)[] _changes;

    public AssetRefs(AssetServer assets, (int Old, int New)[] changes)
    {
        _assets = assets;
        _changes = changes;
        foreach (var (old, _) in changes) AddRef(old);
    }

    public void Redo() { foreach (var (_, now) in _changes) AddRef(now); }
    public void Undo() { foreach (var (_, now) in _changes) Release(now); }
    public void Discard() { foreach (var (old, _) in _changes) Release(old); }

    private void AddRef(int id) { if (id > 0 && _assets.GetPath(id) != null) _assets.AddRef(id); }
    private void Release(int id) { if (id > 0 && _assets.GetPath(id) != null) _assets.Release(id); }
}

/// <summary>
/// Sets a component's value (inspector fields, rename, gizmo drags). Transforms are teleported. An edit that changed
/// asset handles carries their <see cref="AssetRefs"/> and never merges.
/// </summary>
internal sealed class SetComponentCommand(Entity entity, ComponentInfo info, object before, object after, object? mergeKey, AssetRefs? assets = null) : EditorCommand
{
    private readonly Entity _entity = entity;
    private readonly ComponentInfo _info = info;
    private object _after = after;
    private bool _done;

    public override object? MergeKey => assets == null ? mergeKey : null;

    public override void AddTouched(UndoStack stack, HashSet<Entity> into) => into.Add(stack.Resolve(_entity));

    internal Entity Entity => _entity;
    internal ComponentInfo Info => _info;
    internal object After => _after;
    internal object Before => before;
    internal bool HasAssets => assets != null;

    public override void Do(UndoStack stack)
    {
        if (_done) assets?.Redo(); // the first "do" uses the reference the load took
        _done = true;
        Apply(stack, _after);
    }

    public override void Undo(UndoStack stack)
    {
        Apply(stack, before);
        assets?.Undo();
    }

    public override void Discard() => assets?.Discard();

    private void Apply(UndoStack stack, object value)
    {
        var e = stack.Resolve(_entity);
        if (e.IsAlive && _info.Has(e)) _info.Set!(e, _info.Copy(value)); // the entity never shares the command's collections
    }

    public override bool TryMerge(EditorCommand next, UndoStack stack)
    {
        if (next is not SetComponentCommand set || !Equals(set.MergeKey, MergeKey) || set._info != _info
            || stack.Resolve(set._entity) != stack.Resolve(_entity)) return false;
        _after = set._after;
        return true;
    }
}

/// <summary>
/// Adds a component (with a value) or a tag. With a merge key, later <see cref="SetComponentCommand"/>s of the same
/// component and key fold into it (naming an unnamed entity is one step).
/// </summary>
internal sealed class AddComponentCommand(Entity entity, ComponentInfo info, object? value, object? mergeKey = null) : EditorCommand
{
    public override object? MergeKey => mergeKey;

    public override void AddTouched(UndoStack stack, HashSet<Entity> into) => into.Add(stack.Resolve(entity));

    internal Entity Entity => entity;
    internal ComponentInfo Info => info;
    internal object? Value => value;

    public override bool TryMerge(EditorCommand next, UndoStack stack)
    {
        if (next is not SetComponentCommand set || !Equals(set.MergeKey, MergeKey) || set.Info != info
            || stack.Resolve(set.Entity) != stack.Resolve(entity)) return false;
        value = set.After;
        return true;
    }

    public override void Do(UndoStack stack)
    {
        var e = stack.Resolve(entity);
        if (!e.IsAlive) return;
        if (info.IsTag || value == null) info.AddDefault(e);
        else info.Add!(e, info.Copy(value));
    }

    public override void Undo(UndoStack stack)
    {
        var e = stack.Resolve(entity);
        if (e.IsAlive) info.Remove(e);
    }
}

/// <summary>Removes a component or tag, remembering its value.</summary>
internal sealed class RemoveComponentCommand(Entity entity, ComponentInfo info) : EditorCommand
{
    private object? _value;

    public override void AddTouched(UndoStack stack, HashSet<Entity> into) => into.Add(stack.Resolve(entity));

    internal Entity Entity => entity;
    internal ComponentInfo Info => info;

    /// <summary>The removed value (null for a tag, or before the first Do).</summary>
    internal object? Value { get => _value; init => _value = value; }

    public override void Do(UndoStack stack)
    {
        var e = stack.Resolve(entity);
        if (!e.IsAlive || !info.Has(e)) return;
        _value = info.IsTag ? null : info.Get!(e);
        info.Remove(e);
    }

    public override void Undo(UndoStack stack)
    {
        var e = stack.Resolve(entity);
        if (!e.IsAlive) return;
        if (info.IsTag || _value == null) info.AddDefault(e);
        else info.Add!(e, info.Copy(_value));
    }
}

/// <summary>
/// Creates or deletes entity subtrees: every root of one operation (a multi-delete, a paste, a duplicate) together, so
/// references between the roots' subtrees survive undo and redo. Delete snapshots all the subtrees at once; restoring
/// puts each root back under its old parent, remaps the old handles, and also points references from outside the
/// restored set (<see cref="Scenes.SceneSettings.DefaultCamera"/>, a follow target) at the new entities. Create (and
/// Duplicate, paste, placement) is the reverse: it is done by the caller, so <see cref="Created(IReadOnlyList{Entity})"/>
/// starts undo-able at once.
/// </summary>
internal sealed class SubtreeCommand : EditorCommand
{
    private readonly bool _isDelete;
    private readonly World _world;
    private readonly Entity[] _roots;
    private Entity[] _parents = [];
    private WorldSnapshot? _snapshot;
    private bool _firstDo;

    private SubtreeCommand(IReadOnlyList<Entity> roots, bool isDelete)
    {
        _roots = [.. roots];
        _world = _roots.Length > 0 ? _roots[0].World : null!;
        _isDelete = isDelete;
    }

    /// <summary>A command that deletes <paramref name="roots"/> with their subtrees, as one snapshot.</summary>
    public static SubtreeCommand Delete(IReadOnlyList<Entity> roots) => new(roots, true);

    /// <summary>A command that deletes <paramref name="root"/> with its subtree.</summary>
    public static SubtreeCommand Delete(Entity root) => new([root], true);

    /// <summary>A command for subtrees the caller just created; executing it does nothing the first time.</summary>
    public static SubtreeCommand Created(IReadOnlyList<Entity> roots) => new(roots, false) { _firstDo = true };

    /// <summary>A command for a subtree the caller just created; executing it does nothing the first time.</summary>
    public static SubtreeCommand Created(Entity root) => Created([root]);

    public override void Do(UndoStack stack)
    {
        if (_firstDo) { _firstDo = false; return; }
        if (_isDelete) Remove(stack);
        else Restore(stack);
    }

    public override void Undo(UndoStack stack)
    {
        if (_isDelete) Restore(stack);
        else Remove(stack);
    }

    private void Remove(UndoStack stack)
    {
        if (_roots.Length == 0) return;
        var roots = new Entity[_roots.Length];
        for (var i = 0; i < roots.Length; i++) roots[i] = stack.Resolve(_roots[i]);
        _snapshot = WorldSnapshot.Capture(roots);
        var captured = _snapshot.RootIndices;
        _parents = new Entity[captured.Count];
        for (var k = 0; k < captured.Count; k++) _parents[k] = _snapshot.Entities[captured[k]].Parent;
        for (var k = 0; k < captured.Count; k++)
        {
            var root = _snapshot.Entities[captured[k]];
            if (root.IsAlive) root.DeleteTree();
        }
    }

    private void Restore(UndoStack stack)
    {
        if (_snapshot == null) return;
        var parents = new Entity[_parents.Length];
        for (var k = 0; k < parents.Length; k++) parents[k] = stack.Resolve(_parents[k]);
        var created = _snapshot.Restore(_world, parents);
        var originals = _snapshot.Entities;
        var map = new Dictionary<Entity, Entity>(created.Length);
        for (var i = 0; i < created.Length; i++)
        {
            stack.Remap(originals[i], created[i]);
            map[originals[i]] = created[i];
        }
        WorldSnapshot.RemapReferences(_world, map); // references from outside the restored set
        _snapshot = null;
    }
}

/// <summary>Moves an entity under another parent (or to the roots), keeping its world transform unless told not to.</summary>
internal sealed class ReparentCommand : EditorCommand
{
    private readonly Entity _entity;
    private readonly Entity _oldParent, _newParent;
    private readonly ComponentInfo? _transform;
    private readonly object? _oldLocal, _newLocal;

    internal Entity Entity => _entity;
    internal Entity OldParent => _oldParent;
    internal Entity NewParent => _newParent;
    internal ComponentInfo? Transform => _transform;
    internal object? OldLocal => _oldLocal;
    internal object? NewLocal => _newLocal;

    /// <summary>A reparent rebuilt from saved data (<see cref="UndoHistoryFile"/>).</summary>
    internal ReparentCommand(Entity entity, Entity oldParent, Entity newParent, ComponentInfo? transform, object? oldLocal, object? newLocal)
    {
        _entity = entity;
        _oldParent = oldParent;
        _newParent = newParent;
        _transform = transform;
        _oldLocal = oldLocal;
        _newLocal = newLocal;
    }

    public ReparentCommand(Entity entity, Entity newParent, bool keepWorld)
    {
        _entity = entity;
        _oldParent = entity.Parent;
        _newParent = newParent;
        if (!keepWorld) return;
        if (entity.TryGet<Transform2D>(out var t2) && entity.TryGet<WorldMatrix>(out var w2))
        {
            _transform = ComponentInfo.For(typeof(Transform2D));
            _oldLocal = t2;
            _newLocal = TransformMath.Local2D(w2.Value, ParentWorld(newParent), t2);
        }
        else if (entity.TryGet<Transform3D>(out var t3) && entity.TryGet<WorldMatrix>(out var w3))
        {
            _transform = ComponentInfo.For(typeof(Transform3D));
            _oldLocal = t3;
            _newLocal = TransformMath.Local3D(w3.Value, ParentWorld(newParent), t3);
        }
    }

    private static Matrix4x4 ParentWorld(Entity parent) =>
        parent.IsAlive && parent.TryGet<WorldMatrix>(out var m) ? m.Value : Matrix4x4.Identity;

    public override void Do(UndoStack stack) => Apply(stack, _newParent, _newLocal);
    public override void Undo(UndoStack stack) => Apply(stack, _oldParent, _oldLocal);

    private void Apply(UndoStack stack, Entity parentRef, object? local)
    {
        var entity = stack.Resolve(_entity);
        if (!entity.IsAlive) return;
        var parent = stack.Resolve(parentRef);
        if (parent.IsAlive) parent.AddChild(entity);
        else if (entity.Parent.IsAlive) entity.Parent.RemoveChild(entity);
        if (_transform != null && local != null && _transform.Has(entity)) _transform.Set!(entity, local);
    }
}

/// <summary>Transform helpers for gizmos and reparenting.</summary>
internal static class TransformMath
{
    /// <summary>The local transform that puts an entity at <paramref name="world"/> under a parent at <paramref name="parentWorld"/>.</summary>
    public static Transform2D Local2D(in Matrix4x4 world, in Matrix4x4 parentWorld, Transform2D current)
    {
        if (!Matrix4x4.Invert(parentWorld, out var inverse)) return current;
        var m = world * inverse;
        current.Position = new Vector2(m.M41, m.M42);
        current.Rotation = MathF.Atan2(m.M12, m.M11);
        var sx = new Vector2(m.M11, m.M12).Length();
        var sy = new Vector2(m.M21, m.M22).Length();
        current.Scale = new Vector2(sx * MathF.Sign(current.Scale.X == 0 ? 1 : current.Scale.X), sy * MathF.Sign(current.Scale.Y == 0 ? 1 : current.Scale.Y));
        return current;
    }

    public static Transform3D Local3D(in Matrix4x4 world, in Matrix4x4 parentWorld, Transform3D current)
    {
        if (!Matrix4x4.Invert(parentWorld, out var inverse)) return current;
        if (!Matrix4x4.Decompose(world * inverse, out var scale, out var rotation, out var position)) return current;
        current.Position = position;
        current.Rotation = rotation;
        current.Scale = scale;
        return current;
    }
}

/// <summary>
/// Several commands as one undo step (multi-entity delete, duplicate, reparent, paste, placement, an edit of a
/// selection). With a merge key, a later one with the same key folds into it child by child, if every child can.
/// </summary>
internal sealed class CompositeCommand(List<EditorCommand> commands, object? mergeKey = null) : EditorCommand
{
    public override object? MergeKey => mergeKey != null && commands.TrueForAll(static c => c.MergeKey != null) ? mergeKey : null;

    public override bool TryMerge(EditorCommand next, UndoStack stack)
    {
        if (next is not CompositeCommand other || !Equals(other.MergeKey, MergeKey) || other.Count != commands.Count) return false;
        for (var i = 0; i < commands.Count; i++) // the key names the objects and the field, so the children match up
            if (!commands[i].TryMerge(other.Commands[i], stack)) return false;
        return true;
    }

    /// <summary>A step made of asset edits only (sculpted ground and the trees on it) is one itself.</summary>
    public override bool RecordWhilePlaying => commands.TrueForAll(static c => c.RecordWhilePlaying);

    public override void AddTouched(UndoStack stack, HashSet<Entity> into)
    {
        foreach (var command in commands) command.AddTouched(stack, into);
    }

    public int Count => commands.Count;

    internal IReadOnlyList<EditorCommand> Commands => commands;

    public override void Do(UndoStack stack)
    {
        foreach (var command in commands) command.Do(stack);
    }

    public override void Undo(UndoStack stack)
    {
        for (var i = commands.Count - 1; i >= 0; i--) commands[i].Undo(stack);
    }

    public override void Discard()
    {
        foreach (var command in commands) command.Discard();
    }
}

/// <summary>
/// Sets one component on several entities (gizmo drags on a selection, align, distribute). With a merge key, a later
/// command with the same key replaces the "after" values, so a drag is one undo step. Transforms are teleported.
/// </summary>
internal sealed class MultiSetCommand(ComponentInfo info, List<(Entity Entity, object Before, object After)> items, object? mergeKey) : EditorCommand
{
    private readonly List<(Entity Entity, object Before, object After)> _items = items;

    public override object? MergeKey => mergeKey;

    public override void AddTouched(UndoStack stack, HashSet<Entity> into)
    {
        foreach (var item in _items) into.Add(stack.Resolve(item.Entity));
    }

    internal ComponentInfo Info => info;
    internal IReadOnlyList<(Entity Entity, object Before, object After)> Items => _items;

    public override void Do(UndoStack stack)
    {
        foreach (var item in _items) Apply(stack, item.Entity, item.After);
    }

    public override void Undo(UndoStack stack)
    {
        foreach (var item in _items) Apply(stack, item.Entity, item.Before);
    }

    private void Apply(UndoStack stack, Entity entity, object value)
    {
        var e = stack.Resolve(entity);
        if (e.IsAlive && info.Has(e)) info.Set!(e, value);
    }

    public override bool TryMerge(EditorCommand next, UndoStack stack)
    {
        if (next is not MultiSetCommand set || !Equals(set.MergeKey, MergeKey) || set._items.Count != _items.Count) return false;
        for (var i = 0; i < _items.Count; i++)
            _items[i] = (_items[i].Entity, _items[i].Before, set._items[i].After);
        return true;
    }
}

/// <summary>
/// Moves an entity to <c>index</c> among its parent's children, on Do (<c>onDo</c>) or on Undo, so an edit that
/// replaces an entity (Save as Prefab) keeps the sibling order both ways. The other direction does nothing.
/// </summary>
internal sealed class SiblingIndexCommand(Entity entity, int index, bool onDo) : EditorCommand
{
    public override void Do(UndoStack stack)
    {
        if (onDo) Move(stack.Resolve(entity), index);
    }

    public override void Undo(UndoStack stack)
    {
        if (!onDo) Move(stack.Resolve(entity), index);
    }

    /// <summary><paramref name="child"/>'s index among its parent's children, or -1 for a root.</summary>
    public static int IndexOf(Entity child)
    {
        var parent = child.Parent;
        if (!parent.IsAlive) return -1;
        var children = parent.Children;
        for (var i = 0; i < children.Count; i++)
            if (children[i] == child) return i;
        return -1;
    }

    /// <summary>Moves <paramref name="child"/> to <paramref name="at"/> (clamped) among its parent's children.</summary>
    public static void Move(Entity child, int at)
    {
        var parent = child.Parent;
        if (!child.IsAlive || !parent.IsAlive || IndexOf(child) == at) return;
        parent.Handle.InsertChild(Math.Clamp(at, 0, parent.ChildCount - 1), child.Handle);
    }
}

/// <summary>
/// Points references at other entities: every entity field anywhere in the world holding a key of the map (as resolved
/// through the history at the time) is set to its value on Do, and back on Undo. Used where an edit replaces entities
/// with new ones (Save as Prefab), so a follow target or <see cref="Scenes.SceneSettings.DefaultCamera"/> follows.
/// </summary>
internal sealed class RetargetCommand(World world, IReadOnlyDictionary<Entity, Entity> map) : EditorCommand
{
    private readonly KeyValuePair<Entity, Entity>[] _pairs = [.. map];

    public override void Do(UndoStack stack) => Apply(stack, forward: true);

    public override void Undo(UndoStack stack) => Apply(stack, forward: false);

    private void Apply(UndoStack stack, bool forward)
    {
        var resolved = new Dictionary<Entity, Entity>(_pairs.Length);
        foreach (var (from, to) in _pairs)
        {
            var a = stack.Resolve(from);
            var b = stack.Resolve(to);
            if (forward) resolved[a] = b;
            else resolved[b] = a;
        }
        WorldSnapshot.RemapReferences(world, resolved);
    }
}
