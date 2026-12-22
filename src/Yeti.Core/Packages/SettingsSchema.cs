using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.Scenes;

/// <summary>
/// The values of a settings class that can be saved and shown in a form: its public fields and its public auto-properties
/// (through their backing fields), with the value types scenes can store. Settings objects inside it are
/// <see cref="Children"/>. What doesn't fit (delegates, assets, objects that can't be created) is left out.
/// </summary>
internal sealed class SettingsSchema
{
    private static readonly ConcurrentDictionary<Type, SettingsSchema> Cache = new();
    private static readonly MethodInfo ShallowCopy = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>A settings object inside another.</summary>
    public sealed record Child(string Name, FieldInfo Field, SettingsSchema Schema);

    public Type Type { get; }
    public StructMeta Meta { get; }
    public IReadOnlyList<Child> Children { get; }

    private SettingsSchema(Type type, int depth)
    {
        Type = type;
        var fields = new List<FieldMeta>();
        var children = new List<Child>();
        var chain = new Stack<Type>();
        for (var t = type; t != null && t != typeof(object); t = t.BaseType) chain.Push(t);
        foreach (var declaring in chain)
        {
            var declared = declaring.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Array.Sort(declared, static (a, b) => a.MetadataToken.CompareTo(b.MetadataToken)); // declaration order
            foreach (var field in declared)
            {
                var name = field.Name;
                if (PropertyOf(field) is { } property)
                {
                    if (property.GetMethod is not { IsPublic: true } || property.SetMethod is not { IsPublic: true }) continue;
                    name = property.Name;
                }
                else if (!field.IsPublic) continue;
                if (field.IsDefined(typeof(TransientAttribute), false)) continue;
                try
                {
                    var value = SceneSchema.GetValueMeta(field.FieldType, $"{type.FullName}.{name}");
                    if (!SceneSchema.HasReferences(value)) fields.Add(new FieldMeta(field, value, name));
                }
                catch (NotSupportedException)
                {
                    if (depth < 4 && IsSettingsObject(field.FieldType) && new SettingsSchema(field.FieldType, depth + 1) is { IsEmpty: false } schema)
                        children.Add(new Child(name, field, schema));
                }
            }
        }
        Meta = new StructMeta(type, [.. fields]);
        Children = children;
    }

    private bool IsEmpty => Meta.Fields.Length == 0 && Children.Count == 0;

    public static SettingsSchema For(Type type) => Cache.GetOrAdd(type, static t => new SettingsSchema(t, 0));

    /// <summary>The auto-property a compiler-made field stores, or null for an ordinary field.</summary>
    public static PropertyInfo? PropertyOf(FieldInfo field) =>
        field.Name.StartsWith('<') && field.Name.EndsWith(">k__BackingField", StringComparison.Ordinal)
            ? field.DeclaringType!.GetProperty(NameOf(field), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            : null;

    /// <summary>The field's name in code: the property's for a backing field.</summary>
    public static string NameOf(FieldInfo field) =>
        field.Name.StartsWith('<') && field.Name.IndexOf('>') is > 1 and var end ? field.Name[1..end] : field.Name;

    private static bool IsSettingsObject(Type type) =>
        type is { IsClass: true, IsAbstract: false } && !typeof(Delegate).IsAssignableFrom(type) && !typeof(System.Collections.IEnumerable).IsAssignableFrom(type)
        && type.GetConstructor(Type.EmptyTypes) != null;

    /// <summary>A copy that shares nothing that can change with <paramref name="settings"/>.</summary>
    public object Copy(object settings)
    {
        var copy = ShallowCopy.Invoke(settings, null)!;
        foreach (var field in Meta.Fields)
            if (field.Value.NeedsCopy) field.Field.SetValue(copy, SceneSchema.CopyValue(field.Value, field.Field.GetValue(copy)));
        foreach (var child in Children)
            if (child.Field.GetValue(copy) is { } inner) child.Field.SetValue(copy, child.Schema.Copy(inner));
        return copy;
    }

    /// <summary>Puts the values in <paramref name="json"/> into <paramref name="target"/>; the others stay. Names it doesn't have go to <paramref name="unknown"/>.</summary>
    /// <exception cref="InvalidDataException">The text isn't an object, or a value doesn't fit; the message names the setting.</exception>
    public void Read(string json, object target, Action<string> unknown)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            Read(doc.RootElement, target, unknown);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"The settings of {Type.Name} aren't valid JSON: {e.Message}", e);
        }
    }

    private void Read(JsonElement json, object target, Action<string> unknown)
    {
        if (json.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"The settings of {Type.Name} must be a JSON object.");
        foreach (var property in json.EnumerateObject())
        {
            if (Meta.ByName.TryGetValue(property.Name, out var field))
            {
                var reader = new SceneReader("package settings", NullLogger.Instance, static (_, _) => { });
                field.Field.SetValue(target, reader.ReadStandaloneValue(field.Value, property.Value, $"{Type.Name}.{field.Name}"));
                continue;
            }
            if (Children.FirstOrDefault(c => c.Name == property.Name) is not { } child)
            {
                unknown(property.Name);
                continue;
            }
            // A copy: the default may be one object every settings instance shares.
            var inner = child.Field.GetValue(target) is { } current ? child.Schema.Copy(current) : Activator.CreateInstance(child.Schema.Type)!;
            child.Schema.Read(property.Value, inner, unknown);
            child.Field.SetValue(target, inner);
        }
    }

    /// <summary>The values that differ from <paramref name="defaults"/>, as <see cref="Read(string, object, Action{string})"/> takes them; null when none do.</summary>
    public JsonObject? Write(object settings, object defaults)
    {
        var json = new JsonObject();
        foreach (var field in Meta.Fields)
        {
            var text = Text(field, settings);
            if (text != Text(field, defaults)) json[field.Name] = JsonNode.Parse(text);
        }
        foreach (var child in Children)
        {
            if (child.Field.GetValue(settings) is not { } value) continue;
            var inner = child.Schema.Write(value, child.Field.GetValue(defaults) ?? Activator.CreateInstance(child.Schema.Type)!);
            if (inner != null) json[child.Name] = inner;
        }
        return json.Count > 0 ? json : null;
    }

    private static string Text(FieldMeta field, object settings) =>
        new SceneWriter(null!, NullLogger.Instance).ValueToJson(field.Value, field.Field.GetValue(settings), field.Name); // no asset fields here, so no server
}
