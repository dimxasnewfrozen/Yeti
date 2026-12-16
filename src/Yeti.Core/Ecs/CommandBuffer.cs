using System.Runtime.CompilerServices;
using FCommandBuffer = Friflo.Engine.ECS.CommandBuffer;

namespace Yeti;

/// <summary>
/// Records structural changes (create/delete entities, add/remove components and tags, reparent) and applies
/// them all at once on <see cref="Playback"/>. Use it to change entities while iterating a query, where direct
/// structural changes aren't allowed. Create one with <see cref="World.CreateCommandBuffer"/>.
/// </summary>
/// <remarks>
/// A buffer is reusable: after <see cref="Playback"/> it is empty and ready for the next frame, so keep one per
/// system instead of creating one per frame. Recording and playback don't allocate in steady state.
/// Commands address entities by id, so entities created by <see cref="CreateEntity"/> (which don't exist until
/// playback) can be used in later commands of the same buffer. Not thread-safe.
/// <code>
/// foreach (var chunk in query.Chunks)
///     for (var i = 0; i &lt; chunk.Length; i++)
///         if (chunk.Span1[i].Hp &lt;= 0) commands.DeleteEntity(chunk.Entities.Ids[i]);
/// commands.Playback();
/// </code>
/// </remarks>
public sealed class CommandBuffer
{
    private readonly FCommandBuffer _inner;
    private readonly List<int> _treeDeletes = new(); // reused; applied after the other commands

    internal CommandBuffer(FCommandBuffer inner)
    {
        _inner = inner;
        _inner.ReuseBuffer = true;
    }

    /// <summary>The number of recorded commands not yet played back.</summary>
    public int Count => _inner.EntityCommandsCount + _inner.ComponentCommandsCount + _inner.TagCommandsCount
                        + _inner.ChildCommandsCount + _treeDeletes.Count;

    /// <summary>Reserves an id and records creating an entity with it. The entity exists after <see cref="Playback"/>.</summary>
    /// <returns>The new entity's id, usable in later commands of this buffer and with <see cref="World.GetEntity"/> after playback.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CreateEntity() => _inner.CreateEntity();

    /// <summary>Records deleting the entity with <paramref name="entityId"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DeleteEntity(int entityId) => _inner.DeleteEntity(entityId);

    /// <summary>
    /// Records setting a component: it is added if the entity doesn't have one at playback, otherwise overwritten.
    /// (There is no separate <c>Set</c> command; this covers both.)
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add<T>(int entityId, in T component) where T : struct, IComponent => _inner.AddComponent(entityId, in component);

    /// <summary>Records removing a component.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Remove<T>(int entityId) where T : struct, IComponent => _inner.RemoveComponent<T>(entityId);

    /// <summary>
    /// Records deleting the entity with <paramref name="entityId"/> and all its descendants (see
    /// <see cref="Entity.DeleteTree"/>). The tree is taken as it is at playback; tree deletes are applied after the
    /// buffer's other commands, and an entity that is already gone by then is skipped.
    /// </summary>
    public void DeleteTree(int entityId) => _treeDeletes.Add(entityId);

    /// <summary>Records adding a tag.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddTag<T>(int entityId) where T : struct, ITag => _inner.AddTag<T>(entityId);

    /// <summary>Records removing a tag.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RemoveTag<T>(int entityId) where T : struct, ITag => _inner.RemoveTag<T>(entityId);

    /// <summary>Records making <paramref name="childId"/> the last child of <paramref name="parentId"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddChild(int parentId, int childId) => _inner.AddChild(parentId, childId);

    /// <summary>Records detaching <paramref name="childId"/> from <paramref name="parentId"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RemoveChild(int parentId, int childId) => _inner.RemoveChild(parentId, childId);

    /// <summary>
    /// Applies all recorded commands, then clears the buffer for reuse. Must not be called while iterating a
    /// query over affected entities.
    /// </summary>
    public void Playback()
    {
        _inner.Playback();
        if (_treeDeletes.Count == 0) return;
        var store = _inner.EntityStore;
        foreach (var id in _treeDeletes)
            EntityTree.Delete(store, id);
        _treeDeletes.Clear();
    }

    /// <summary>Discards all recorded commands without applying them.</summary>
    public void Clear()
    {
        _inner.Clear();
        _treeDeletes.Clear();
    }
}
