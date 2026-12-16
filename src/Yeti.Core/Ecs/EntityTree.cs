using Friflo.Engine.ECS;
using FEntity = Friflo.Engine.ECS.Entity;

namespace Yeti;

/// <summary>Recursive delete for <see cref="Entity.DeleteTree"/> and <see cref="CommandBuffer.DeleteTree"/>.</summary>
internal static class EntityTree
{
    // Reused per thread, so deleting trees allocates nothing once it has grown to the largest tree seen.
    [ThreadStatic] private static int[]? _ids;

    /// <summary>
    /// Deletes <paramref name="root"/> and all its descendants. Every descendant is deleted before its ancestors,
    /// deepest and last children first, so no entity is ever detached and left behind as a new root.
    /// </summary>
    public static void Delete(FEntity root)
    {
        var store = root.Store;
        var ids = _ids ??= new int[64];
        // Breadth-first listing: every parent comes before its children. Walking it backwards deletes each
        // entity after all of its descendants, and each child list from its end (cheap to remove from).
        ids[0] = root.Id;
        var count = 1;
        for (var i = 0; i < count; i++)
        {
            var children = store.GetEntityById(ids[i]).ChildIds;
            if (count + children.Length > ids.Length)
                Array.Resize(ref ids, Math.Max(ids.Length * 2, count + children.Length));
            children.CopyTo(ids.AsSpan(count));
            count += children.Length;
        }
        _ids = ids;
        for (var i = count - 1; i >= 0; i--)
            store.GetEntityById(ids[i]).DeleteEntity();
    }

    /// <summary>Deletes the tree rooted at <paramref name="id"/> if that entity is still alive.</summary>
    public static void Delete(EntityStore store, int id)
    {
        if (id > 0 && id < store.Capacity && store.TryGetEntityById(id, out var entity) && !entity.IsNull)
            Delete(entity);
    }
}
