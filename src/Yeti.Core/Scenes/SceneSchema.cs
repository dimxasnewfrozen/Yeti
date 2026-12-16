using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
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
}

/// <summary>Metadata for one value type: its kind and, for structs and nullables, what's inside.</summary>
internal sealed class ValueMeta(ValueKind kind, Type type)
{
    public readonly ValueKind Kind = kind;
    public readonly Type Type = type;
    public StructMeta? Struct;  // Struct
    public ValueMeta? Inner;    // Nullable
    public HandleOps? Handle;   // AssetHandle
}

/// <summary>One serialized field.</summary>
internal sealed class FieldMeta(FieldInfo field, ValueMeta value)
{
    public readonly FieldInfo Field = field;
    public readonly string Name = field.Name;
    public readonly ValueMeta Value = value;
}

/// <summary>The serialized fields of a struct, in declaration order.</summary>
internal sealed class StructMeta(Type type, FieldMeta[] fields)
{
    public readonly Type Type = type;
    public readonly FieldMeta[] Fields = fields;
    public readonly Dictionary<string, FieldMeta> ByName = fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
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
        var meta = ByType.GetOrAdd(type, Create);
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
            if (type == null || ByType.ContainsKey(type)) continue;
            var meta = ByType.GetOrAdd(type, Create);
            if (meta != null)
                ByName.TryAdd(meta.Name, meta); // first wins; ForType reports a clash when such a type is saved
        }
    }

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
        helper.MakeGenericMethod(type).Invoke(null, [meta]);
        return meta;
    }

    private static void InitComponent<T>(ComponentMeta meta) where T : struct, IComponent
    {
        meta.ComponentTypes = FComponentTypes.Get<T>();
        meta.Get = static e => e.GetComponent<T>();
        meta.Set = static (e, value) => e.GetComponent<T>() = (T)value;
    }

    private static void InitTag<T>(ComponentMeta meta) where T : struct, ITag => meta.Tags = FTags.Get<T>();

    /// <summary>The serialized fields of <paramref name="type"/>: public instance fields without <see cref="TransientAttribute"/>.</summary>
    /// <exception cref="NotSupportedException">A field has a type scenes can't store; the message names it.</exception>
    public static StructMeta GetStruct(Type type) => Structs.GetOrAdd(type, static t =>
    {
        var fields = t.GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Where(f => !f.IsDefined(typeof(TransientAttribute), false))
            .OrderBy(f => f.MetadataToken) // declaration order, stable across runs
            .Select(f => new FieldMeta(f, GetValue(f.FieldType, $"{t.FullName}.{f.Name}")))
            .ToArray();
        return new StructMeta(t, fields);
    });

    private static ValueMeta GetValue(Type type, string where)
    {
        if (Values.TryGetValue(type, out var cached)) return cached;
        var meta = BuildValue(type, where);
        return Values.GetOrAdd(type, meta);
    }

    private static ValueMeta BuildValue(Type type, string where)
    {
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
            if (inner.Kind is ValueKind.Entity or ValueKind.AssetHandle || inner.Struct is { } s && HasReferences(s))
                throw Unsupported(where, type, "entity and asset references can't be nullable");
            return new(ValueKind.Nullable, type) { Inner = inner };
        }

        if (IsAssetHandle(type))
        {
            var ops = (HandleOps)typeof(SceneSchema).GetMethod(nameof(MakeHandleOps), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(type).Invoke(null, null)!;
            return new(ValueKind.AssetHandle, type) { Handle = ops };
        }

        if (type.IsValueType && !type.IsPrimitive && !type.IsPointer && !type.IsByRefLike && !type.IsGenericTypeDefinition)
            return new(ValueKind.Struct, type) { Struct = GetStruct(type) };

        throw Unsupported(where, type, "scenes store primitives, enums, strings, vectors, quaternions, Color, Entity, asset handles, nullables and plain structs of these");
    }

    private static bool HasReferences(StructMeta s)
    {
        foreach (var f in s.Fields)
            if (f.Value.Kind is ValueKind.Entity or ValueKind.AssetHandle || f.Value.Struct is { } inner && HasReferences(inner))
                return true;
        return false;
    }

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

    /// <summary>Sets the field at <paramref name="path"/>[<paramref name="index"/>..] inside a boxed struct, copying nested structs back out.</summary>
    public static void SetPath(object box, FieldInfo[] path, int index, object? value)
    {
        var field = path[index];
        if (index == path.Length - 1)
        {
            field.SetValue(box, value);
            return;
        }
        var nested = field.GetValue(box)!; // a boxed copy of the nested struct
        SetPath(nested, path, index + 1, value);
        field.SetValue(box, nested);
    }
}
