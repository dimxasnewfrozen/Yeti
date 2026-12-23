using System.Collections;
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Yeti.Assets;
using FComponentTypes = Friflo.Engine.ECS.ComponentTypes;
using FEntity = Friflo.Engine.ECS.Entity;
using FTags = Friflo.Engine.ECS.Tags;

namespace Yeti.Scenes;

/// <summary>How a value is written to and read from scene JSON.</summary>
internal enum ValueKind
{
    Bool, Byte, SByte, Int16, UInt16, Int32, UInt32, Int64, UInt64, Single, Double, Decimal, Char, String, Enum,
    Vector2, Vector3, Vector4, Quaternion, Color, Entity, AssetHandle, Struct, Nullable,
    /// <summary>A <c>T[]</c> (one dimension) of a supported element type; <see cref="ValueMeta.Element"/>.</summary>
    Array,
    /// <summary>A <c>List&lt;T&gt;</c> of a supported element type; <see cref="ValueMeta.Element"/>.</summary>
    List,
    /// <summary>A type with a registered <see cref="ISceneValueConverter"/>; <see cref="ValueMeta.Converter"/>.</summary>
    Custom,
    /// <summary>A <see cref="string"/> field marked <see cref="RawJsonAttribute"/>: JSON text written as JSON.</summary>
    RawJson,
}

/// <summary>Metadata for one value type: its kind and, for structs, nullables and collections, what's inside.</summary>
internal sealed class ValueMeta(ValueKind kind, Type type)
{
    public readonly ValueKind Kind = kind;
    public readonly Type Type = type;
    public StructMeta? Struct;  // Struct
    public ValueMeta? Inner;    // Nullable
    public ValueMeta? Element;  // Array, List
    public HandleOps? Handle;   // AssetHandle
    public ISceneValueConverter? Converter; // Custom

    /// <summary>Whether a copy of the value can share mutable state with the original (collections, converted values).</summary>
    public bool NeedsCopy => Kind is ValueKind.Array or ValueKind.List or ValueKind.Custom
                             || Struct is { NeedsCopy: true } || Inner is { NeedsCopy: true };
}

/// <summary>One step of a path into a component value: a field, or an element of an array or list.</summary>
internal readonly record struct PathStep(FieldInfo? Field, int Index)
{
    public static implicit operator PathStep(FieldInfo field) => new(field, -1);

    public object? Get(object container) => Field != null ? Field.GetValue(container) : ((IList)container)[Index];

    public void Set(object container, object? value)
    {
        if (Field != null) Field.SetValue(container, value);
        else ((IList)container)[Index] = value;
    }
}

/// <summary>One serialized field. <paramref name="name"/> is its name in files when that isn't the field's (a property's backing field).</summary>
internal sealed class FieldMeta(FieldInfo field, ValueMeta value, string? name = null)
{
    public readonly FieldInfo Field = field;
    public readonly string Name = name ?? field.Name;
    public readonly ValueMeta Value = value;
    /// <summary>Left out of files while it holds its default (<see cref="OmitDefaultAttribute"/>).</summary>
    public readonly bool OmitDefault = field.IsDefined(typeof(OmitDefaultAttribute), false);
    /// <summary>A string holding an asset path (<see cref="AssetPathAttribute"/>), rewritten by asset renames.</summary>
    public readonly bool IsAssetPath = field.FieldType == typeof(string) && field.IsDefined(typeof(AssetPathAttribute), false);
}

/// <summary>The serialized fields of a struct, in declaration order.</summary>
internal sealed class StructMeta(Type type, FieldMeta[] fields)
{
    public readonly Type Type = type;
    public readonly FieldMeta[] Fields = fields;
    public readonly Dictionary<string, FieldMeta> ByName = fields.ToDictionary(f => f.Name, StringComparer.Ordinal);

    /// <summary>Whether a copy must be deep (some field holds a collection or a converted value).</summary>
    public readonly bool NeedsCopy = fields.Any(f => f.Value.NeedsCopy);
}

/// <summary>Reads and builds <see cref="IAssetHandle{TSelf}"/> values without knowing their type statically.</summary>
internal sealed class HandleOps(Type assetType, Func<object, int> getId, Func<int, object> fromId)
{
    public readonly Type AssetType = assetType;
    public readonly Func<object, int> GetId = getId;
    public readonly Func<int, object> FromId = fromId;
}

/// <summary>A component or tag type as scenes see it, with compiled generic accessors.</summary>
internal sealed class ComponentMeta
{
    private StructMeta? _struct;

    public required Type Type { get; init; }
    public required string Name { get; init; }
    public required bool IsTag { get; init; }
    public required bool Transient { get; init; }
    public required bool Marker { get; init; }

    /// <summary>Component: the ECS type set holding just this component.</summary>
    public FComponentTypes ComponentTypes;
    /// <summary>Tag: the ECS tag set holding just this tag.</summary>
    public FTags Tags;
    /// <summary>Component: reads the value of an entity as a box.</summary>
    public Func<FEntity, object>? Get;
    /// <summary>Component: overwrites the value of an entity from a box.</summary>
    public Action<FEntity, object>? Set;
    /// <summary>Whether an entity has the component or tag.</summary>
    public Func<Entity, bool> Has = null!;
    /// <summary>Adds the component with a value, or the tag (the value is ignored).</summary>
    public Action<Entity, object?> Add = null!;
    /// <summary>Removes the component or tag.</summary>
    public Action<Entity> Remove = null!;

    /// <summary>The serialized fields. Built on first use; throws for unsupported field types.</summary>
    public StructMeta Struct => _struct ??= SceneSchema.GetStruct(Type);
}

/// <summary>
/// The process-wide registry of component and tag types by scene name, and cached reflection metadata. Thread-safe:
/// scene files are parsed on asset workers.
/// </summary>
internal static class SceneSchema
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, ComponentMeta> ByName = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, ComponentMeta?> ByType = new();
    private static readonly ConcurrentDictionary<Type, StructMeta> Structs = new();
    private static readonly ConcurrentDictionary<Type, ValueMeta> Values = new();
    private static readonly HashSet<Assembly> Scanned = [];
    private static int _scannedAssemblyCount = -1;
    [ThreadStatic] private static HashSet<Type>? _building; // structs being built on this thread, to catch recursion

    /// <summary>The component or tag saved as <paramref name="name"/>, or null if no loaded assembly has one.</summary>
    public static ComponentMeta? Find(string name)
    {
        lock (Lock)
        {
            if (ByName.TryGetValue(name, out var meta)) return meta;
            // Not found: scan assemblies loaded since the last scan, then try again.
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (assemblies.Length == _scannedAssemblyCount) return null;
            _scannedAssemblyCount = assemblies.Length;
            foreach (var assembly in assemblies)
                if (Scanned.Add(assembly))
                    ScanAssembly(assembly);
            return ByName.GetValueOrDefault(name);
        }
    }

    /// <summary>Scene metadata of a type, or null if it isn't a Yeti component or tag (e.g. the ECS's own types).</summary>
    public static ComponentMeta? ForType(Type type)
    {
        // Cached here without the lock, named below under it. A scan running in between (on another thread, holding the
        // lock) sees the cached meta and names it itself, so Find never misses a type that ForType is registering.
        var meta = MetaOf(type);
        if (meta == null) return null;
        lock (Lock)
        {
            if (!ByName.TryGetValue(meta.Name, out var named))
                ByName[meta.Name] = meta;
            else if (named.Type != type)
                throw new InvalidOperationException(
                    $"{type.FullName} and {named.Type.FullName} are both saved in scenes as '{meta.Name}'; give one a different [SceneName].");
        }
        return meta;
    }

    private static void ScanAssembly(Assembly assembly)
    {
        if (assembly != typeof(SceneSchema).Assembly
            && !assembly.GetReferencedAssemblies().Any(a => a.Name == "Yeti.Core"))
            return;
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types; }
        foreach (var type in types)
        {
            if (type == null) continue;
            // Name every type, including ones already cached: ForType caches before it takes the lock to name.
            var meta = MetaOf(type);
            if (meta != null)
                ByName.TryAdd(meta.Name, meta); // first wins; ForType reports a clash when such a type is saved
        }
    }

    /// <summary>The cached scene metadata of <paramref name="type"/>, built on first use; doesn't register its name (see <see cref="ForType"/>).</summary>
    internal static ComponentMeta? MetaOf(Type type) => ByType.GetOrAdd(type, Create);

    private static ComponentMeta? Create(Type type)
    {
        if (!type.IsValueType || type.IsGenericTypeDefinition) return null;
        var isComponent = typeof(IComponent).IsAssignableFrom(type);
        var isTag = !isComponent && typeof(ITag).IsAssignableFrom(type);
        if (!isComponent && !isTag) return null;

        var meta = new ComponentMeta
        {
            Type = type,
            Name = type.GetCustomAttribute<SceneNameAttribute>()?.Name ?? type.FullName ?? type.Name,
            IsTag = isTag,
            Transient = type.IsDefined(typeof(TransientAttribute), false),
            Marker = type.IsDefined(typeof(SceneMarkerAttribute), false),
        };
        var helper = typeof(SceneSchema).GetMethod(isTag ? nameof(InitTag) : nameof(InitComponent), BindingFlags.NonPublic | BindingFlags.Static)!;
        try
        {
            helper.MakeGenericMethod(type).Invoke(null, [meta]);
        }
        catch (Exception e) when (e is TargetInvocationException or TypeInitializationException or InvalidOperationException or ArgumentException)
        {
            // The ECS builds its component schema once, from the assemblies loaded when the first world is created; a type
            // from an assembly loaded later can't be stored in any world. Skip it (with a reason for the warning) rather
            // than failing every scene load that scans assemblies.
            Unregistered[meta.Name] =
                $"{type.FullName} is in assembly {type.Assembly.GetName().Name}, which was loaded after the first World was created, " +
                "so the ECS doesn't know its components; load that assembly before creating the first World (or App)";
            return null;
        }
        return meta;
    }

    private static readonly ConcurrentDictionary<string, string> Unregistered = new(StringComparer.Ordinal);

    /// <summary>
    /// Why a component or tag named <paramref name="name"/> exists as a type but can't be used (its assembly loaded after
    /// the ECS schema was built), or null.
    /// </summary>
    internal static string? WhyUnusable(string name) => Unregistered.GetValueOrDefault(name);

    private static void InitComponent<T>(ComponentMeta meta) where T : struct, IComponent
    {
        meta.ComponentTypes = FComponentTypes.Get<T>();
        meta.Get = static e => e.GetComponent<T>();
        meta.Set = static (e, value) => e.GetComponent<T>() = (T)value;
        meta.Has = static e => e.Has<T>();
        meta.Add = static (e, value) => e.Add((T)value!);
        meta.Remove = static e => e.Remove<T>();
    }

    private static void InitTag<T>(ComponentMeta meta) where T : struct, ITag
    {
        meta.Tags = FTags.Get<T>();
        meta.Has = static e => e.HasTag<T>();
        meta.Add = static (e, _) => e.AddTag<T>();
        meta.Remove = static e => e.RemoveTag<T>();
    }

    /// <summary>The serialized fields of <paramref name="type"/>: public instance fields without <see cref="TransientAttribute"/>.</summary>
    /// <exception cref="NotSupportedException">A field has a type scenes can't store; the message names it.</exception>
    public static StructMeta GetStruct(Type type)
    {
        if (Structs.TryGetValue(type, out var cached)) return cached;
        lock (BuildLock)
        {
            if (Structs.TryGetValue(type, out cached)) return cached;
            _building ??= [];
            if (!_building.Add(type))
                throw new NotSupportedException(
                    $"Scene type {type.FullName} contains itself (through an array or list); recursive types can't be saved. Mark the field [Transient] or use a converter.");
            try
            {
                var fields = SerializedFields(type)
                    .Select(f => new FieldMeta(f, FieldValue(f, $"{type.FullName}.{f.Name}")))
                    .ToArray();
                return Structs.GetOrAdd(type, new StructMeta(type, fields));
            }
            finally
            {
                _building.Remove(type);
            }
        }
    }

    /// <summary>
    /// The fields scenes save for <paramref name="type"/>, base classes first, each type's in declaration order: public
    /// instance fields and non-public ones marked <see cref="SerializeFieldAttribute"/>, without
    /// <see cref="TransientAttribute"/> or <see cref="NonSerializedAttribute"/> ones.
    /// </summary>
    internal static IEnumerable<FieldInfo> SerializedFields(Type type)
    {
        var chain = new List<Type>();
        for (var t = type; t != null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType) chain.Add(t);
        chain.Reverse();
        foreach (var t in chain)
        {
            var declared = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Array.Sort(declared, static (a, b) => a.MetadataToken.CompareTo(b.MetadataToken)); // declaration order, stable across runs
            foreach (var f in declared)
            {
                if (f.IsDefined(typeof(TransientAttribute), false) || f.IsDefined(typeof(NonSerializedAttribute), false)) continue;
                if (!f.IsPublic && !f.IsDefined(typeof(SerializeFieldAttribute), false)) continue;
                yield return f;
            }
        }
    }

    private static readonly ValueMeta RawJsonMeta = new(ValueKind.RawJson, typeof(string));

    private static ValueMeta FieldValue(FieldInfo f, string where) =>
        f.FieldType == typeof(string) && f.IsDefined(typeof(RawJsonAttribute), false) ? RawJsonMeta : GetValue(f.FieldType, where);

    private static readonly ConcurrentDictionary<Type, (StructMeta Meta, string[] Skipped)> Lenient = new();

    /// <summary>
    /// Like <see cref="GetStruct"/>, for classes whose unsupported fields are runtime state rather than mistakes
    /// (scripts): those fields are left out and named in <c>Skipped</c> instead of throwing. Fields holding entity or
    /// asset references below the top level (inside structs, arrays other than <see cref="Entity"/> ones, nullables) are
    /// left out too.
    /// </summary>
    internal static (StructMeta Meta, string[] Skipped) GetLenient(Type type) => Lenient.GetOrAdd(type, static t =>
    {
        var fields = new List<FieldMeta>();
        var skipped = new List<string>();
        foreach (var f in SerializedFields(t))
        {
            try
            {
                var value = FieldValue(f, $"{t.FullName}.{f.Name}");
                var topLevelRef = value.Kind is ValueKind.Entity or ValueKind.AssetHandle
                                  || value.Kind is ValueKind.Array or ValueKind.List && value.Element!.Kind == ValueKind.Entity;
                if (!topLevelRef && HasReferences(value)) { skipped.Add(f.Name); continue; }
                fields.Add(new FieldMeta(f, value));
            }
            catch (NotSupportedException)
            {
                skipped.Add(f.Name);
            }
        }
        return (new StructMeta(t, fields.ToArray()), skipped.ToArray());
    });

    /// <summary>Scene value metadata for a field type (built and cached on first use).</summary>
    /// <exception cref="NotSupportedException">Scenes can't store the type.</exception>
    internal static ValueMeta GetValueMeta(Type type, string where) => GetValue(type, where);

    /// <summary>
    /// Drops every cached entry for types defined in <paramref name="assembly"/> (component and tag registrations,
    /// struct, value and script metadata), so a collectible assembly can unload and its replacement registers afresh.
    /// </summary>
    internal static void Forget(Assembly assembly)
    {
        LinkOverrides.ForgetSources();
        lock (Lock)
        {
            lock (BuildLock)
            {
                foreach (var key in ByType.Keys.Where(t => t.Assembly == assembly).ToList()) ByType.TryRemove(key, out _);
                foreach (var pair in ByName.Where(p => Mentions(p.Value.Type, assembly)).ToList()) ByName.Remove(pair.Key);
                foreach (var key in Structs.Keys.Where(t => Mentions(t, assembly)).ToList()) Structs.TryRemove(key, out _);
                foreach (var key in Values.Keys.Where(t => Mentions(t, assembly)).ToList()) Values.TryRemove(key, out _);
                foreach (var key in Lenient.Keys.Where(t => Mentions(t, assembly)).ToList()) Lenient.TryRemove(key, out _);
                Scanned.Remove(assembly);
                _scannedAssemblyCount = -1;
            }
        }

        static bool Mentions(Type type, Assembly assembly)
        {
            if (type.Assembly == assembly) return true;
            if (type.HasElementType && Mentions(type.GetElementType()!, assembly)) return true;
            return type.IsGenericType && type.GetGenericArguments().Any(a => Mentions(a, assembly));
        }
    }

    /// <summary>
    /// Held while struct and value metadata is built (reentrant: building recurses into field types), and by
    /// <see cref="SceneValueConverters.Register"/> around its "already built?" check and add, so a converter registered
    /// while a worker parses a scene is either used by that build or refused, never silently ignored.
    /// </summary>
    internal static readonly object BuildLock = new();

    /// <summary>Whether metadata for <paramref name="type"/> as a field value was already built (and cached). Call under <see cref="BuildLock"/>.</summary>
    internal static bool IsValueBuilt(Type type) => Values.ContainsKey(type) || Structs.ContainsKey(type);

    /// <summary>
    /// The first field, at any depth (inside structs, nullables and collection elements), whose value matches
    /// <paramref name="match"/>, as "Type.Field"; null if none does. For packages that support only part of the rules.
    /// </summary>
    public static string? FindField(StructMeta meta, Func<ValueMeta, bool> match)
    {
        foreach (var f in meta.Fields)
            if (Find(f.Value, match)) return $"{meta.Type.FullName}.{f.Name}";
        return null;

        static bool Find(ValueMeta v, Func<ValueMeta, bool> match) =>
            match(v)
            || v.Inner is { } inner && Find(inner, match)
            || v.Element is { } element && Find(element, match)
            || v.Struct is { } s && FindField(s, match) != null;
    }

    private static ValueMeta GetValue(Type type, string where)
    {
        if (Values.TryGetValue(type, out var cached)) return cached;
        lock (BuildLock) // a converter registered meanwhile is either seen here or refused by Register
        {
            if (Values.TryGetValue(type, out cached)) return cached;
            var meta = BuildValue(type, where);
            return Values.GetOrAdd(type, meta);
        }
    }

    private static ValueMeta BuildValue(Type type, string where)
    {
        if (SceneValueConverters.Find(type) is { } converter) return new ValueMeta(ValueKind.Custom, type) { Converter = converter };
        if (type.IsEnum) return new ValueMeta(ValueKind.Enum, type);
        switch (Type.GetTypeCode(type))
        {
            case TypeCode.Boolean: return new(ValueKind.Bool, type);
            case TypeCode.Byte: return new(ValueKind.Byte, type);
            case TypeCode.SByte: return new(ValueKind.SByte, type);
            case TypeCode.Int16: return new(ValueKind.Int16, type);
            case TypeCode.UInt16: return new(ValueKind.UInt16, type);
            case TypeCode.Int32: return new(ValueKind.Int32, type);
            case TypeCode.UInt32: return new(ValueKind.UInt32, type);
            case TypeCode.Int64: return new(ValueKind.Int64, type);
            case TypeCode.UInt64: return new(ValueKind.UInt64, type);
            case TypeCode.Single: return new(ValueKind.Single, type);
            case TypeCode.Double: return new(ValueKind.Double, type);
            case TypeCode.Decimal: return new(ValueKind.Decimal, type);
            case TypeCode.Char: return new(ValueKind.Char, type);
            case TypeCode.String: return new(ValueKind.String, type);
        }
        if (type == typeof(Vector2)) return new(ValueKind.Vector2, type);
        if (type == typeof(Vector3)) return new(ValueKind.Vector3, type);
        if (type == typeof(Vector4)) return new(ValueKind.Vector4, type);
        if (type == typeof(Quaternion)) return new(ValueKind.Quaternion, type);
        if (type == typeof(Color)) return new(ValueKind.Color, type);
        if (type == typeof(Entity)) return new(ValueKind.Entity, type);

        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            var inner = GetValue(underlying, where);
            if (HasReferences(inner))
                throw Unsupported(where, type, "entity and asset references can't be nullable");
            return new(ValueKind.Nullable, type) { Inner = inner };
        }

        if (type.IsSZArray)
            return new(ValueKind.Array, type) { Element = GetValue(type.GetElementType()!, where + "[]") };
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            return new(ValueKind.List, type) { Element = GetValue(type.GetGenericArguments()[0], where + "[]") };

        if (IsAssetHandle(type))
        {
            var ops = (HandleOps)typeof(SceneSchema).GetMethod(nameof(MakeHandleOps), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(type).Invoke(null, null)!;
            return new(ValueKind.AssetHandle, type) { Handle = ops };
        }

        if (type.IsValueType && !type.IsPrimitive && !type.IsPointer && !type.IsByRefLike && !type.IsGenericTypeDefinition)
            return new(ValueKind.Struct, type) { Struct = GetStruct(type) };

        throw Unsupported(where, type, "scenes store primitives, enums, strings, vectors, quaternions, Color, Entity, asset handles, nullables, arrays and List<T> of these and plain structs of these, plus types with a registered SceneValueConverters converter");
    }

    internal static bool HasReferences(ValueMeta v) =>
        v.Kind is ValueKind.Entity or ValueKind.AssetHandle
        || v.Struct is { } s && s.Fields.Any(f => HasReferences(f.Value))
        || v.Element is { } e && HasReferences(e)
        || v.Inner is { } i && HasReferences(i);

    private static bool IsAssetHandle(Type type)
    {
        foreach (var i in type.GetInterfaces())
            if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IAssetHandle<>) && i.GetGenericArguments()[0] == type)
                return true;
        return false;
    }

    private static HandleOps MakeHandleOps<T>() where T : struct, IAssetHandle<T> =>
        new(T.AssetType, static box => ((T)box).AssetId, static id => T.FromAssetId(id));

    private static NotSupportedException Unsupported(string where, Type type, string why) =>
        new($"Scene field {where} has unsupported type {type.FullName}: {why}. Mark it [Transient] to skip it.");

    /// <summary>
    /// Sets the value at <paramref name="path"/>[<paramref name="index"/>..] inside a boxed struct, through fields and
    /// array or list elements, copying nested structs back out.
    /// </summary>
    public static void SetPath(object box, PathStep[] path, int index, object? value)
    {
        var step = path[index];
        if (index == path.Length - 1)
        {
            step.Set(box, value);
            return;
        }
        var nested = step.Get(box)!; // a boxed copy of a nested struct, or the collection itself
        SetPath(nested, path, index + 1, value);
        step.Set(box, nested);
    }

    /// <summary>
    /// A copy of a boxed <paramref name="meta"/> struct that shares no mutable state with it: collections are copied
    /// element by element and converted values through <see cref="ISceneValueConverter.Copy"/>. A shallow box copy
    /// when nothing needs more.
    /// </summary>
    public static object CopyStruct(StructMeta meta, object box)
    {
        var copy = RuntimeHelpers.GetObjectValue(box)!;
        if (!meta.NeedsCopy) return copy;
        foreach (var f in meta.Fields)
            if (f.Value.NeedsCopy)
                f.Field.SetValue(copy, CopyValue(f.Value, f.Field.GetValue(copy)));
        return copy;
    }

    /// <summary>A copy of one value that shares no mutable state with it (see <see cref="CopyStruct"/>).</summary>
    public static object? CopyValue(ValueMeta meta, object? value)
    {
        if (value == null || !meta.NeedsCopy) return value;
        switch (meta.Kind)
        {
            case ValueKind.Custom:
                return meta.Converter!.Copy(value);
            case ValueKind.Struct:
                return CopyStruct(meta.Struct!, value);
            case ValueKind.Nullable:
                return CopyValue(meta.Inner!, value); // a boxed nullable is a boxed T
            case ValueKind.Array:
            {
                var source = (Array)value;
                var array = (Array)source.Clone();
                if (meta.Element!.NeedsCopy)
                    for (var i = 0; i < array.Length; i++)
                        array.SetValue(CopyValue(meta.Element, array.GetValue(i)), i);
                return array;
            }
            case ValueKind.List:
            {
                var source = (IList)value;
                var list = (IList)Activator.CreateInstance(meta.Type, source.Count)!;
                foreach (var item in source)
                    list.Add(CopyValue(meta.Element!, item));
                return list;
            }
            default:
                return value;
        }
    }
}
