using System.Reflection;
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
/// too, and it needs no asset references: the assets are still loaded by whoever loaded them. Values are copied deeply
/// where scenes describe them (<see cref="ComponentInfo.Copy"/>): arrays, lists and converted values are copied on
/// capture and again on every restore, so the snapshot never shares them with live entities; strings are shared
/// (immutable). Not captured: resources, and state that lives outside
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
            item.Components.Add((info, info.Copy(info.Meta.Get!(entity.Handle))));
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
                var value = info.Copy(box); // this restore's own copy (collections included), patched below
                // By handle (id and revision), not liveness: Stop and undo-delete restore after the originals were
                // deleted, and a dead handle still names its incarnation.
                if (EntityFields.Has(info.Type))
                    EntityFields.Remap(value, target => target != default && IndexOf(target) is >= 0 and var index ? created[index] : target);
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
                if (!EntityFields.Has(type.Type) || ComponentInfo.For(type.Type) is not { IsTag: false } info) continue;
                foreach (var handle in archetype.Entities)
                {
                    var box = info.Copy(info.Meta.Get!(handle)); // patched as a copy: collections stay unshared
                    var n = EntityFields.Remap(box, e => map.TryGetValue(e, out var now) ? now : e);
                    if (n == 0) continue;
                    info.Meta.Set!(handle, box);
                    changed += n;
                }
            }
        }
        return changed;
    }
}

/// <summary>
/// Finds and rewrites every <see cref="Entity"/> inside a component value: its fields, nested structs, nullables, and the
/// elements of arrays and <see cref="List{T}"/> fields (at any depth). Which types can hold one is cached per type.
/// </summary>
internal static class EntityFields
{
    private const int MaxDepth = 16;
    // Process-wide caches, shared by every App's editor (several run at once in tests): guarded by Sync, which also
    // keeps InProgress (the recursion state of one Has walk) to one walk at a time.
    private static readonly object Sync = new();
    private static readonly Dictionary<Type, bool> HasCache = new();
    private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new();
    private static readonly Dictionary<Type, int> InProgress = new(); // types being examined -> their depth

    /// <summary>Whether a value of <paramref name="type"/> can contain an <see cref="Entity"/>.</summary>
    public static bool Has(Type type)
    {
        lock (Sync) return Has(type, 0, out _);
    }

    /// <summary>
    /// <paramref name="low"/> is the smallest depth of an in-progress type this answer assumed (a cycle back to it), or
    /// -1 if the depth limit cut it short. A <c>true</c> answer is always final; a <c>false</c> one is cached only when it
    /// assumed nothing above <paramref name="depth"/>, so a type in a mutually recursive group isn't cached as false
    /// before the group is fully explored.
    /// </summary>
    private static bool Has(Type type, int depth, out int low)
    {
        low = int.MaxValue;
        if (HasCache.TryGetValue(type, out var known)) return known;
        if (depth > MaxDepth) { low = -1; return false; }
        if (InProgress.TryGetValue(type, out var at)) { low = at; return false; } // a cycle: assume no entity on this path
        bool result;
        if (type == typeof(Entity)) result = true;
        else if (Nullable.GetUnderlyingType(type) is { } inner) result = Has(inner, depth + 1, out low);
        else if (type.IsArray) result = Has(type.GetElementType()!, depth + 1, out low);
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)) result = Has(type.GetGenericArguments()[0], depth + 1, out low);
        else if (type.IsValueType && !type.IsPrimitive && !type.IsEnum && !type.IsPointer && !type.IsByRefLike && type.Namespace != "System.Numerics")
        {
            InProgress[type] = depth;
            result = false;
            try
            {
                foreach (var field in Fields(type))
                {
                    if (Has(field.FieldType, depth + 1, out var fieldLow)) { result = true; break; }
                    low = Math.Min(low, fieldLow);
                }
            }
            finally
            {
                InProgress.Remove(type);
            }
        }
        else result = false;
        if (result || low >= depth) HasCache[type] = result; // final: an entity was found, or nothing outside this type was assumed
        return result;
    }

    private static FieldInfo[] Fields(Type type)
    {
        lock (Sync)
        {
            if (!FieldCache.TryGetValue(type, out var fields))
                FieldCache[type] = fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return fields;
        }
    }

    /// <summary>
    /// Replaces every entity <c>e</c> inside the boxed struct <paramref name="box"/> with <c>map(e)</c>, changing the
    /// box and its collections in place (pass a copy you own). Returns how many references changed.
    /// </summary>
    public static int Remap(object box, Func<Entity, Entity> map) => RemapStruct(box, box.GetType(), map, 0);

    private static int RemapStruct(object box, Type type, Func<Entity, Entity> map, int depth)
    {
        var changed = 0;
        foreach (var field in Fields(type))
        {
            if (!Has(field.FieldType)) continue;
            var value = field.GetValue(box);
            var n = RemapValue(ref value, field.FieldType, map, depth + 1);
            if (n == 0) continue;
            field.SetValue(box, value);
            changed += n;
        }
        return changed;
    }

    private static int RemapValue(ref object? value, Type type, Func<Entity, Entity> map, int depth)
    {
        if (value == null || depth > MaxDepth) return 0;
        if (value is Entity entity)
        {
            var now = map(entity);
            if (now == entity) return 0;
            value = now;
            return 1;
        }
        if (Nullable.GetUnderlyingType(type) is { } inner) return RemapValue(ref value, inner, map, depth + 1); // a boxed T
        if (value is System.Collections.IList list) // arrays and List<T>
        {
            var element = type.IsArray ? type.GetElementType()! : type.GetGenericArguments()[0];
            if (!Has(element)) return 0;
            var changed = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var item = list[i];
                var n = RemapValue(ref item, element, map, depth + 1);
                if (n == 0) continue;
                list[i] = item;
                changed += n;
            }
            return changed;
        }
        return type.IsValueType ? RemapStruct(value, type, map, depth + 1) : 0; // value is a boxed copy: set back by the caller
    }
}
