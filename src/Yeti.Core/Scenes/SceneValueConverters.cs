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

    /// <summary>Whether a converter is registered for <paramref name="type"/>.</summary>
    public static bool IsRegistered(Type type) => Converters.ContainsKey(type);

    internal static ISceneValueConverter? Find(Type type) => Converters.GetValueOrDefault(type);
}
