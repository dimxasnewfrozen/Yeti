using System.Collections.Concurrent;
using System.Text.Json;

namespace Yeti.Scenes;

/// <summary>
/// Writes and reads one field type in scene JSON, for types the reflection serializer can't express (a class, a
/// dictionary, a type with private state, a compact custom format). Register it with
/// <see cref="SceneValueConverters.Register"/>; derive from <see cref="SceneValueConverter{T}"/> for a typed version.
/// </summary>
/// <remarks>
/// A converted value is opaque to scenes: <see cref="Entity"/> and asset handle values inside it are not remapped or
/// loaded, and replication (Yeti.Net's field codec) rejects components with converted fields; replicate those with
/// a custom codec. The editor's inspector doesn't edit them.
/// </remarks>
public interface ISceneValueConverter
{
    /// <summary>The exact field type this converter handles.</summary>
    Type Type { get; }

    /// <summary>Writes <paramref name="value"/> as one JSON value (an object, array, string, number, ... or null).</summary>
    void Write(Utf8JsonWriter writer, object? value);

    /// <summary>Reads a value written by <see cref="Write"/>. Throw <see cref="FormatException"/> or
    /// <see cref="JsonException"/> for bad data; the message is reported with the file and field.</summary>
    object? Read(JsonElement json);

    /// <summary>
    /// Copies a value for one spawned instance, so instances of a prefab don't share mutable state. The default
    /// returns <paramref name="value"/> itself, which suits value types and immutable classes.
    /// </summary>
    object? Copy(object? value) => value;
}

/// <summary>A typed <see cref="ISceneValueConverter"/>.</summary>
/// <typeparam name="T">The field type it handles.</typeparam>
public abstract class SceneValueConverter<T> : ISceneValueConverter
{
    /// <inheritdoc />
    public Type Type => typeof(T);

    /// <summary>Writes <paramref name="value"/> as one JSON value.</summary>
    public abstract void Write(Utf8JsonWriter writer, T value);

    /// <summary>Reads a value written by <see cref="Write(Utf8JsonWriter, T)"/>.</summary>
    public abstract T Read(JsonElement json);

    /// <summary>Copies a value for one spawned instance. The default returns it unchanged; override it for mutable classes.</summary>
    public virtual T Copy(T value) => value;

    void ISceneValueConverter.Write(Utf8JsonWriter writer, object? value) => Write(writer, (T)value!);
    object? ISceneValueConverter.Read(JsonElement json) => Read(json);
    object? ISceneValueConverter.Copy(object? value) => Copy((T)value!);
}

/// <summary>
/// Names the <see cref="ISceneValueConverter"/> for the type it is placed on, so the type saves in scenes without
/// a <see cref="SceneValueConverters.Register"/> call (and so without any ordering constraint against the first
/// scene load). A converter registered with <see cref="SceneValueConverters.Register"/> for the same type wins.
/// </summary>
/// <remarks>
/// Use it for handle-like types that must save as something stable across runs, such as a name or an asset path,
/// instead of a runtime id:
/// <code>
/// [SceneValueConverter(typeof(ClipRefConverter))]
/// public readonly record struct ClipRef(int Id) { ... }
/// sealed class ClipRefConverter : SceneValueConverter&lt;ClipRef&gt; { /* write the name, read it back */ }
/// </code>
/// The converter type needs a public parameterless constructor and its <see cref="ISceneValueConverter.Type"/> must
/// be the attributed type. One instance is created per process.
/// </remarks>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class | AttributeTargets.Enum, Inherited = false)]
public sealed class SceneValueConverterAttribute(Type converterType) : Attribute
{
    /// <summary>The converter type: implements <see cref="ISceneValueConverter"/> and has a public parameterless constructor.</summary>
    public Type ConverterType { get; } = converterType;
}

/// <summary>
/// The process-wide registry of <see cref="ISceneValueConverter"/>s used by scene saving and loading (and by the
/// editor's clipboard and anything else that uses the scene field rules). A registered converter takes precedence
/// over the built-in handling of its type.
/// </summary>
/// <remarks>
/// Register converters at startup, before any scene, prefab or replicated component that uses the type is first
/// saved, loaded or registered: scene metadata is built once per type and cached for the process.
/// </remarks>
public static class SceneValueConverters
{
    private static readonly ConcurrentDictionary<Type, ISceneValueConverter> Converters = new()
    {
        // Built-in: tile map layers save as run-length rows (Yeti.Tilemaps, D-046).
        [typeof(Tilemaps.TileGrid)] = new Tilemaps.TileGridConverter(),
    };

    /// <summary>Registers <paramref name="converter"/> for <see cref="ISceneValueConverter.Type"/>.</summary>
    /// <exception cref="InvalidOperationException">A converter for the type is already registered, or scene metadata
    /// for the type was already built (register earlier).</exception>
    public static void Register(ISceneValueConverter converter)
    {
        ArgumentNullException.ThrowIfNull(converter);
        var type = converter.Type ?? throw new ArgumentException("The converter has no Type.", nameof(converter));
        // Under the schema's build lock, so a scene parsed on a worker meanwhile either sees the converter or was
        // built first and makes this throw.
        lock (SceneSchema.BuildLock)
        {
            if (SceneSchema.IsValueBuilt(type))
                throw new InvalidOperationException(
                    $"Scene metadata for {type.FullName} was already built; register its converter before any scene or component using it is saved or loaded.");
            if (!Converters.TryAdd(type, converter))
                throw new InvalidOperationException($"A scene value converter for {type.FullName} is already registered.");
        }
    }

    /// <summary>Whether a converter is registered for <paramref name="type"/> (not counting <see cref="SceneValueConverterAttribute"/>).</summary>
    public static bool IsRegistered(Type type) => Converters.ContainsKey(type);

    /// <summary>The registered converter for <paramref name="type"/>, else the one its <see cref="SceneValueConverterAttribute"/> names, else null.</summary>
    /// <exception cref="InvalidOperationException">The attribute names an unusable converter type.</exception>
    internal static ISceneValueConverter? Find(Type type) =>
        Converters.GetValueOrDefault(type) ?? FromAttribute.GetOrAdd(type, CreateFromAttribute);

    private static readonly ConcurrentDictionary<Type, ISceneValueConverter?> FromAttribute = new();

    private static ISceneValueConverter? CreateFromAttribute(Type type)
    {
        if (type.GetCustomAttributes(typeof(SceneValueConverterAttribute), false) is not [SceneValueConverterAttribute attribute])
            return null;
        var converterType = attribute.ConverterType;
        if (converterType == null || !typeof(ISceneValueConverter).IsAssignableFrom(converterType)
            || converterType.IsAbstract || converterType.GetConstructor(Type.EmptyTypes) == null)
            throw new InvalidOperationException(
                $"[SceneValueConverter] on {type.FullName} names {converterType?.FullName ?? "null"}, which is not a concrete ISceneValueConverter with a public parameterless constructor.");
        var converter = (ISceneValueConverter)Activator.CreateInstance(converterType)!;
        if (converter.Type != type)
            throw new InvalidOperationException(
                $"[SceneValueConverter] on {type.FullName} names {converterType.FullName}, which converts {converter.Type?.FullName ?? "null"} instead.");
        return converter;
    }
}
