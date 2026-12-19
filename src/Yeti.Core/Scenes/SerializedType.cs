using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;

namespace Yeti.Scenes;

/// <summary>
/// The fields Yeti saves for a type, by the scene rules, for editors and tools: a component, a
/// <see cref="Scripting.Script"/> class or a data asset type. Get it with <see cref="For"/>; read and write values by
/// name on any instance.
/// </summary>
/// <remarks>
/// <para>
/// <b>Which fields:</b> public instance fields plus non-public ones marked <see cref="SerializeFieldAttribute"/>, base
/// classes first, each in declaration order; never <see cref="TransientAttribute"/> or <see cref="NonSerializedAttribute"/>
/// ones. Field types follow the scene rules (primitives, enums, strings, vectors, <see cref="Color"/>, nullables, arrays
/// and lists, plain structs, converter types, asset handles, <see cref="Entity"/>).
/// </para>
/// <para>
/// <b>Scripts</b> are lenient: fields of other types (runtime state such as a <c>List&lt;Enemy&gt;</c>) are left out and
/// listed in <see cref="SkippedFields"/> instead of failing, and so are entity or asset references nested inside structs
/// or collections (top-level <see cref="Entity"/>, <c>Entity[]</c>, <c>List&lt;Entity&gt;</c> and asset handle fields
/// are supported). Components and data assets are strict: an unsupported field throws, naming it.
/// </para>
/// </remarks>
public sealed class SerializedType
{
    private static readonly ConcurrentDictionary<Type, SerializedType> Cache = new();
    private readonly Dictionary<string, SerializedField> _byName;

    private SerializedType(Type type, StructMeta meta, string[] skipped)
    {
        Type = type;
        Name = GameTypes.NameOf(type);
        Meta = meta;
        Fields = meta.Fields.Select(f => new SerializedField(f)).ToArray();
        _byName = Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        SkippedFields = skipped;
    }

    /// <summary>The metadata of <paramref name="type"/> (cached).</summary>
    /// <exception cref="NotSupportedException">A component or data asset field has a type scenes can't store; the message names it.</exception>
    public static SerializedType For(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return Cache.GetOrAdd(type, static t =>
        {
            if (typeof(Scripting.Script).IsAssignableFrom(t))
            {
                var (meta, skipped) = SceneSchema.GetLenient(t);
                return new SerializedType(t, meta, skipped);
            }
            return new SerializedType(t, SceneSchema.GetStruct(t), []);
        });
    }

    internal static void Forget(Assembly assembly)
    {
        foreach (var key in Cache.Keys.Where(t => t.Assembly == assembly).ToList()) Cache.TryRemove(key, out _);
    }

    internal StructMeta Meta { get; }

    /// <summary>The component or data type this metadata describes.</summary>
    public Type Type { get; }

    /// <summary>The name files store for it (<see cref="GameTypes.NameOf"/>).</summary>
    public string Name { get; }

    /// <summary>The saved fields, in file order.</summary>
    public IReadOnlyList<SerializedField> Fields { get; }

    /// <summary>Script fields that aren't saved because their type isn't supported (empty for other types).</summary>
    public IReadOnlyList<string> SkippedFields { get; }

    /// <summary>The field called <paramref name="name"/>, or null.</summary>
    public SerializedField? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>Reads field <paramref name="name"/> of <paramref name="instance"/> (a script, a data asset object, a boxed component).</summary>
    /// <exception cref="KeyNotFoundException">There is no such saved field.</exception>
    public object? GetValue(object instance, string name) => Field(name).GetValue(instance);

    /// <summary>Writes field <paramref name="name"/> of <paramref name="instance"/>. For a struct, pass the box and copy it back.</summary>
    /// <exception cref="KeyNotFoundException">There is no such saved field.</exception>
    public void SetValue(object instance, string name, object? value) => Field(name).SetValue(instance, value);

    private SerializedField Field(string name) =>
        _byName.TryGetValue(name, out var f) ? f : throw new KeyNotFoundException($"{Type.FullName} has no saved field '{name}'.");

    /// <inheritdoc />
    public override string ToString() => $"{Name} ({Fields.Count} fields)";
}

/// <summary>One saved field of a <see cref="SerializedType"/>.</summary>
public sealed class SerializedField
{
    internal SerializedField(FieldMeta meta)
    {
        Meta = meta;
        Name = meta.Name;
        FieldType = meta.Field.FieldType;
        IsEntity = meta.Value.Kind == ValueKind.Entity;
        IsEntityList = meta.Value.Kind is ValueKind.Array or ValueKind.List && meta.Value.Element!.Kind == ValueKind.Entity;
        AssetType = meta.Value.Kind == ValueKind.AssetHandle ? meta.Value.Handle!.AssetType : null;
        IsAssetPath = meta.IsAssetPath;
    }

    internal FieldMeta Meta { get; }

    /// <summary>The field name, as stored in files.</summary>
    public string Name { get; }

    /// <summary>The declared field type.</summary>
    public Type FieldType { get; }

    /// <summary>An <see cref="Entity"/> field.</summary>
    public bool IsEntity { get; }

    /// <summary>An <c>Entity[]</c> or <c>List&lt;Entity&gt;</c> field.</summary>
    public bool IsEntityList { get; }

    /// <summary>For an asset handle field, the asset type its loader handles (<see cref="IAssetHandle{TSelf}.AssetType"/>); otherwise null.</summary>
    public Type? AssetType { get; }

    /// <summary>A <see cref="string"/> field holding an asset path (<see cref="AssetPathAttribute"/>).</summary>
    public bool IsAssetPath { get; }

    /// <summary>The value of the field on <paramref name="instance"/>.</summary>
    public object? GetValue(object instance) => Meta.Field.GetValue(instance);

    /// <summary>Sets the field on <paramref name="instance"/> (for a struct, the box).</summary>
    public void SetValue(object instance, object? value) => Meta.Field.SetValue(instance, value);

    /// <summary>
    /// The value as one line of scene JSON (what a file would hold), e.g. for copy and paste in an inspector. Entity
    /// values are written as null and asset handles as their path through <paramref name="assets"/>.
    /// </summary>
    public string ToJson(object? value, AssetServer assets) =>
        new SceneWriter(assets, NullLogger.Instance).ValueToJson(Meta.Value, value, Name);

    /// <summary>
    /// Parses one JSON value for this field by the scene rules. Entity and asset handle fields aren't supported here
    /// (they need a scene or an asset server); set those directly.
    /// </summary>
    /// <exception cref="InvalidDataException">The JSON doesn't fit the field.</exception>
    /// <exception cref="NotSupportedException">The field holds entity or asset references.</exception>
    public object? FromJson(string json)
    {
        if (SceneSchema.HasReferences(Meta.Value))
            throw new NotSupportedException($"Field {Name} holds entity or asset references; set it directly.");
        using var doc = JsonDocument.Parse(json);
        return new SceneReader(Name, NullLogger.Instance, static (_, _) => { }).ReadStandaloneValue(Meta.Value, doc.RootElement, Name);
    }

    /// <inheritdoc />
    public override string ToString() => $"{Name}: {FieldType.Name}";
}
