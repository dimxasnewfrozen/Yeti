using System.Reflection;
using System.Runtime.CompilerServices;
using Yeti.Scenes;
using FComponentTypes = Friflo.Engine.ECS.ComponentTypes;
using FTags = Friflo.Engine.ECS.Tags;

namespace Yeti.Editor;

/// <summary>
/// An in-memory copy of entity trees, for Play/Stop and Duplicate: every Yeti component (including
/// <see cref="TransientAttribute"/> ones, so runtime state such as sprite animators survives), every tag and the
/// hierarchy. <see cref="Entity"/> fields that point inside the copy are remapped on restore.
/// </summary>
/// <remarks>
/// Unlike a scene file it keeps asset handles by id, so handles made in code (generated meshes, sprite sheets) restore
/// too, and it needs no asset references: the assets are still loaded by whoever loaded them. Values are copied
/// shallowly: a reference-type field (a string) is shared. Not captured: resources, and state that lives outside
/// components (physics velocities and contacts, audio, the asset server).
/// </remarks>
internal sealed class WorldSnapshot
{
    private readonly List<Item> _items = [];
    private readonly Dictionary<Entity, int> _index = new();
    private readonly List<Entity> _entities = [];
    private readonly List<int> _rootIndices = [];

    private sealed class Item
    {
        public int ParentIndex = -1;
        public FComponentTypes Types;
        public FTags Tags;
        public readonly List<(ComponentInfo Info, object Box)> Components = [];
    }

    /// <summary>The number of top-level entities.</summary>
    public int RootCount { get; private set; }

    /// <summary>The number of entities.</summary>
    public int Count => _items.Count;

    /// <summary>The captured entities (their handles at capture time), by snapshot index.</summary>
    public IReadOnlyList<Entity> Entities => _entities;

    /// <summary>The snapshot indices of the top-level entities, in capture order.</summary>
    public IReadOnlyList<int> RootIndices => _rootIndices;

    /// <summary>Copies <paramref name="roots"/> with their subtrees, parents before children.</summary>
    public static WorldSnapshot Capture(ReadOnlySpan<Entity> roots)
    {
        var snapshot = new WorldSnapshot();
        var stack = new Stack<(Entity Entity, int Parent)>();
        foreach (var root in roots)
        {
            if (!root.IsAlive || snapshot._index.ContainsKey(root)) continue;
            snapshot.RootCount++;
            snapshot._rootIndices.Add(snapshot._items.Count);
            stack.Push((root, -1));
            while (stack.Count > 0)
            {
                var (entity, parent) = stack.Pop();
                var index = snapshot.Add(entity, parent);
                var children = entity.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                    stack.Push((children[i], index));
            }
        }
        return snapshot;
    }

    private int Add(Entity entity, int parent)
    {
        var item = new Item { ParentIndex = parent, Tags = entity.Handle.Tags };
        foreach (var type in entity.Handle.Archetype.ComponentTypes)
        {
            if (ComponentInfo.For(type.Type) is not { IsTag: false } info) continue; // the ECS's own (hierarchy) components
            item.Types.Add(info.Meta.ComponentTypes);
            item.Components.Add((info, info.Meta.Get!(entity.Handle)));
        }
        _items.Add(item);
        _entities.Add(entity);
        _index[entity] = _items.Count - 1;
        return _items.Count - 1;
    }

    /// <summary>The snapshot index of <paramref name="entity"/>, or -1 if it isn't in the snapshot.</summary>
    public int IndexOf(Entity entity) => _index.GetValueOrDefault(entity, -1);

    /// <summary>
    /// Creates a copy of the snapshot's entities in <paramref name="world"/> and returns them by snapshot index.
    /// Top-level entities become children of <paramref name="parent"/> if it is alive.
    /// </summary>
    public Entity[] Restore(World world, Entity parent = default) => Restore(world, parent, null);

    /// <summary>
    /// Like <see cref="Restore(World, Entity)"/>, but each top-level entity goes under its own parent:
    /// <paramref name="rootParents"/>[k] for the k-th root (<see cref="RootIndices"/>), if alive.
    /// </summary>
    public Entity[] Restore(World world, IReadOnlyList<Entity> rootParents) => Restore(world, default, rootParents);

    private Entity[] Restore(World world, Entity parent, IReadOnlyList<Entity>? rootParents)
    {
        var created = new Entity[_items.Count];
        for (var i = 0; i < _items.Count; i++)
        {
            var archetype = world.Store.GetArchetype(in _items[i].Types, in _items[i].Tags);
            created[i] = new Entity(archetype.CreateEntity());
        }
        for (var i = 0; i < _items.Count; i++)
        {
            var handle = created[i].Handle;
            foreach (var (info, box) in _items[i].Components)
            {
                var value = box;
                var paths = EntityFields.Of(info.Type);
                if (paths.Length > 0)
                {
                    value = RuntimeHelpers.GetObjectValue(box)!; // a copy, patched for this restore
                    foreach (var path in paths)
                    {
                        var target = ReadPath(value, path);
                        // By handle (id and revision), not liveness: Stop and undo-delete restore after the
                        // originals were deleted, and a dead handle still names its incarnation.
                        var index = target != default ? IndexOf(target) : -1;
                        if (index >= 0) SceneSchema.SetPath(value, path, 0, created[index]);
                    }
                }
                info.Meta.Set!(handle, value);
            }
        }
        for (var i = 0; i < _items.Count; i++)
        {
            var p = _items[i].ParentIndex;
            if (p >= 0) created[p].AddChild(created[i]);
            else if (rootParents == null) { if (parent.IsAlive) parent.AddChild(created[i]); }
        }
        if (rootParents != null)
            for (var k = 0; k < _rootIndices.Count && k < rootParents.Count; k++)
                if (rootParents[k].IsAlive) rootParents[k].AddChild(created[_rootIndices[k]]);
        return created;
    }

    /// <summary>
    /// Points <see cref="Entity"/> fields anywhere in <paramref name="world"/> that name a key of <paramref name="map"/>
    /// at its value: after a restore recreated entities under new ids, references from outside the restored set (a
    /// <see cref="SceneSettings.DefaultCamera"/>, a follow target) follow them. Only archetypes with a component that
    /// has <see cref="Entity"/> fields are visited. Returns how many fields changed.
    /// </summary>
    public static int RemapReferences(World world, IReadOnlyDictionary<Entity, Entity> map)
    {
        if (map.Count == 0) return 0;
        var changed = 0;
        foreach (var archetype in world.Store.Archetypes)
        {
            if (archetype.Count == 0) continue;
            foreach (var type in archetype.ComponentTypes)
            {
                var paths = EntityFields.Of(type.Type);
                if (paths.Length == 0 || ComponentInfo.For(type.Type) is not { IsTag: false } info) continue;
                foreach (var handle in archetype.Entities)
                {
                    var box = info.Meta.Get!(handle);
                    var dirty = false;
                    foreach (var path in paths)
                    {
                        if (!map.TryGetValue(ReadPath(box, path), out var now)) continue;
                        SceneSchema.SetPath(box, path, 0, now);
                        dirty = true;
                        changed++;
                    }
                    if (dirty) info.Meta.Set!(handle, box);
                }
            }
        }
        return changed;
    }

    private static Entity ReadPath(object box, FieldInfo[] path)
    {
        object? value = box;
        foreach (var field in path)
            value = field.GetValue(value);
        return value is Entity e ? e : default;
    }
}

/// <summary>Paths to every <see cref="Entity"/> field inside a struct, through nested structs. Cached per type.</summary>
internal static class EntityFields
{
    private static readonly Dictionary<Type, FieldInfo[][]> Cache = new();

    public static FieldInfo[][] Of(Type type)
    {
        if (Cache.TryGetValue(type, out var paths)) return paths;
        var found = new List<FieldInfo[]>();
        Collect(type, [], found, 0);
        return Cache[type] = found.ToArray();
    }

    private static void Collect(Type type, List<FieldInfo> prefix, List<FieldInfo[]> found, int depth)
    {
        if (depth > 8) return;
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            var t = field.FieldType;
            if (t == typeof(Entity))
            {
                found.Add([.. prefix, field]);
            }
            else if (t.IsValueType && !t.IsPrimitive && !t.IsEnum && !t.IsPointer && !t.IsByRefLike
                     && Nullable.GetUnderlyingType(t) == null && t.Namespace != "System.Numerics")
            {
                prefix.Add(field);
                Collect(t, prefix, found, depth + 1);
                prefix.RemoveAt(prefix.Count - 1);
            }
        }
    }
}
