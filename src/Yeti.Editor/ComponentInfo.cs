using System.Reflection;
using System.Runtime.CompilerServices;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// What the editor knows about a component or tag type: its scene metadata and untyped accessors that go through the
/// <see cref="Entity"/> facade. Cached per type.
/// </summary>
internal sealed class ComponentInfo
{
    // Process-wide and read on every inspector frame; concurrent because several Apps (tests, a host and a server) can
    // ask at once. A race builds an info twice and keeps one.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, ComponentInfo?> Cache = new();

    private ComponentInfo(Type type, ComponentMeta meta)
    {
        Type = type;
        Meta = meta;
        Name = type.Name;
        IsTag = meta.IsTag;
        // Transient components are runtime-only or derived from others (WorldMatrix, RenderMatrix); edits would be
        // overwritten or meaningless, so they're shown read-only. Marker components carry no saved fields.
        ReadOnly = meta.Transient || meta.Marker;
        if (!IsTag && !ReadOnly)
        {
            try { Struct = meta.Struct; }
            catch (NotSupportedException e) { Unsupported = e.Message; ReadOnly = true; }
        }
        var ops = typeof(ComponentInfo).GetMethod(IsTag ? nameof(BindTag) : nameof(BindComponent), BindingFlags.NonPublic | BindingFlags.Static)!;
        ops.MakeGenericMethod(type).Invoke(null, [this]);
        if (IsTag) return;
        // Arrays, lists and converted values are copied deeply, so undo history and snapshots never share them with
        // live entities (also for transient components whose fields scenes can describe).
        try { _copyMeta = Struct ?? meta.Struct; }
        catch (NotSupportedException) { _copyMeta = null; }
        if (_copyMeta is { NeedsCopy: true } deep)
        {
            var shallow = Get!;
            Get = e => SceneSchema.CopyStruct(deep, shallow(e));
        }
    }

    private readonly StructMeta? _copyMeta;

    /// <summary>
    /// A copy of a component box that shares no arrays, lists or converted values with it (a plain box copy when the type
    /// has none).
    /// </summary>
    public object Copy(object box) => _copyMeta is { NeedsCopy: true } deep
        ? SceneSchema.CopyStruct(deep, box)
        : RuntimeHelpers.GetObjectValue(box)!;

    public Type Type { get; }
    public ComponentMeta Meta { get; }
    /// <summary>The short type name, for display.</summary>
    public string Name { get; }
    public bool IsTag { get; }
    /// <summary>Shown greyed out: transient, a marker, or has fields scenes can't store.</summary>
    public bool ReadOnly { get; }
    /// <summary>The editable fields (null for tags and read-only components).</summary>
    public StructMeta? Struct { get; }
    /// <summary>Why the fields can't be edited, if a field type is unsupported.</summary>
    public string? Unsupported { get; }

    /// <summary>Whether it can be added from the Add Component/Add Tag lists.</summary>
    public bool Addable => IsTag ? !Meta.Transient : !ReadOnly;

    public Func<Entity, bool> Has { get; private set; } = null!;
    public Action<Entity> AddDefault { get; private set; } = null!;
    public Action<Entity> Remove { get; private set; } = null!;
    /// <summary>Component: the value as a box (a deep copy: see <see cref="Copy"/>).</summary>
    public Func<Entity, object>? Get { get; private set; }
    /// <summary>Component: overwrites the value; transforms are teleported so interpolation doesn't smear.</summary>
    public Action<Entity, object>? Set { get; private set; }
    /// <summary>Component: adds it with a value.</summary>
    public Action<Entity, object>? Add { get; private set; }
    /// <summary>Component: copies the value into an existing box of the component's type, without allocating.</summary>
    public Action<Entity, object>? ReadInto { get; private set; }

    private object? _box;

    /// <summary>
    /// The entity's value in a box this info reuses every call (the inspector's per-frame read). Valid until the next
    /// call; copy it (<see cref="Get"/>) to keep it. Its arrays and lists are the entity's own: never change them in
    /// place (the field editor replaces a collection when it edits one).
    /// </summary>
    public object ReadShared(Entity entity)
    {
        _box ??= RuntimeHelpers.GetObjectValue(Get!(entity))!;
        ReadInto!(entity, _box);
        return _box;
    }

    /// <summary>The editor info for a component or tag type, or null if it isn't a Yeti component or tag.</summary>
    public static ComponentInfo? For(Type type)
    {
        if (Cache.TryGetValue(type, out var info)) return info;
        ComponentMeta? meta;
        try { meta = SceneSchema.ForType(type); }
        catch (InvalidOperationException) { meta = null; } // two types share a scene name: not editable
        info = meta == null ? null : new ComponentInfo(type, meta);
        return Cache.GetOrAdd(type, info);
    }

    private static void BindComponent<T>(ComponentInfo info) where T : struct, IComponent
    {
        info.Has = static e => e.Has<T>();
        info.AddDefault = static e => e.Add(new T());
        info.Remove = static e => e.Remove<T>();
        info.Get = static e => e.Get<T>();
        info.Add = static (e, box) => e.Add((T)box);
        info.ReadInto = static (e, box) => Unsafe.Unbox<T>(box) = e.Get<T>();
        info.Set = static (e, box) =>
        {
            if (typeof(T) == typeof(Transform2D)) e.Teleport((Transform2D)box);
            else if (typeof(T) == typeof(Transform3D)) e.Teleport((Transform3D)box);
            else e.Set((T)box);
        };
    }

    private static void BindTag<T>(ComponentInfo info) where T : struct, ITag
    {
        info.Has = static e => e.HasTag<T>();
        info.AddDefault = static e => e.AddTag<T>();
        info.Remove = static e => e.RemoveTag<T>();
    }
}
