using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Scenes;

namespace Yeti.Assets;

/// <summary>
/// Marks a game type as a data asset type (Unreal's DataAsset, Unity's ScriptableObject): a plain class or struct
/// whose instances live in their own <c>.data.json</c> files, are shared by handle (<see cref="DataAsset{T}"/>) and
/// edited in the editor. Name it with <see cref="SceneNameAttribute"/> to keep files working across renames.
/// </summary>
/// <remarks>
/// <code>
/// [DataAsset, SceneName("game.enemy-stats")]
/// public sealed class EnemyStats { public int Health = 10; public float Speed = 2; public Texture Icon; }
///
/// public struct Enemy : IComponent { public DataAsset&lt;EnemyStats&gt; Stats; }   // saved in scenes as the file path
/// var stats = app.Resources.Get&lt;DataAssets&gt;().Get(enemy.Stats);
/// </code>
/// Fields follow the scene rules (see <see cref="SerializedType"/>), except that <see cref="Entity"/> fields aren't
/// allowed: a data asset isn't part of a world. Loading works without the attribute; editors list only marked types
/// (<see cref="GameTypes.FindDataAssets"/>).
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class DataAssetAttribute : Attribute
{
}

/// <summary>
/// A handle to a loaded data asset of type <typeparamref name="T"/> (see <see cref="DataAssetAttribute"/>). Store it in
/// components; scenes save it as the file's path. <c>default</c> is invalid.
/// </summary>
/// <typeparam name="T">The data type.</typeparam>
public readonly record struct DataAsset<T> : IAssetHandle<DataAsset<T>>
{
    internal DataAsset(int id) => Id = id;

    /// <summary>The asset's <see cref="AssetServer"/> id: 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from a load (the asset may not be loaded yet).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <inheritdoc />
    public static Type AssetType => typeof(DataAssetValue<T>);

    /// <inheritdoc />
    public static DataAsset<T> FromAssetId(int id) => new(id);
}

/// <summary>
/// What the <see cref="AssetServer"/> holds for one data asset file. Games use <see cref="DataAssets"/> and
/// <see cref="DataAsset{T}"/>; this is public so a game can register its own loader for a data type
/// (<c>assets.Register&lt;DataAssetValue&lt;T&gt;&gt;(loader, replace: true)</c>, say for another file format) and so
/// tools can work without knowing <c>T</c>.
/// </summary>
public abstract class DataAssetValue
{
    private protected DataAssetValue() { }

    /// <summary>The type of the data, the <c>T</c> of <see cref="DataAssetValue{T}"/>.</summary>
    public abstract Type DataType { get; }

    /// <summary>The data, boxed for a struct (a copy: write it back with <see cref="SetData"/>).</summary>
    public abstract object? GetData();

    /// <summary>Replaces the data.</summary>
    /// <exception cref="InvalidCastException"><paramref name="value"/> isn't a <see cref="DataType"/>.</exception>
    public abstract void SetData(object? value);

    /// <summary>The asset references its fields hold (loaded with it, released when it unloads).</summary>
    internal AssetRef[] Assets = [];

    /// <summary>The parsed data between the worker and main-thread stages of a load.</summary>
    internal object? Pending;
}

/// <summary>The loaded data of one data asset file (see <see cref="DataAssetValue"/>).</summary>
/// <typeparam name="T">The data type.</typeparam>
public sealed class DataAssetValue<T> : DataAssetValue
{
    /// <summary>The data. For a class, the instance; for a struct, the value, which <see cref="DataAssets.GetRef{T}"/> exposes by reference.</summary>
    public T Value = default!;

    /// <summary>Wraps <paramref name="value"/>.</summary>
    public DataAssetValue(T value) => Value = value;

    /// <inheritdoc />
    public override Type DataType => typeof(T);

    /// <inheritdoc />
    public override object? GetData() => Value;

    /// <inheritdoc />
    public override void SetData(object? value) => Value = (T)value!;
}

/// <summary>
/// Loads, reads, creates and saves typed data assets (see <see cref="DataAssetAttribute"/>). A resource added by
/// <see cref="AssetsPlugin"/>; headless.
/// </summary>
/// <remarks>
/// <para>
/// <b>Files.</b> One data asset per file, named <c>&lt;name&gt;.data.json</c> by convention (any <c>.json</c> works):
/// <code>
/// {
///   "type": "game.enemy-stats",
///   "version": 1,
///   "data": {
///     "Health": 10,
///     "Speed": 2.5,
///     "Icon": "textures/skull.png"
///   }
/// }
/// </code>
/// <c>type</c> is <see cref="GameTypes.NameOf"/> of the data type and must match the handle's type. Fields are written
/// one per line in declaration order, each value on one line, so files diff cleanly; missing fields keep the type's
/// defaults and unknown ones are skipped with a warning.
/// </para>
/// <para>
/// <b>Loading</b> goes through the <see cref="AssetServer"/> (cached, reference counted, hot-reloaded), with one loader
/// per data type, registered on first use by a loader provider (see <see cref="AssetServer.AddLoaderProvider"/>). Asset
/// handles inside the data load with it. A hot reload swaps in a new object under the same id: read the data through
/// the handle (<see cref="Get{T}"/>) rather than keeping the object.
/// </para>
/// <para>
/// <b>Editing</b> (an editor): <see cref="Create"/> writes a new file and loads it; <see cref="GetData"/> /
/// <see cref="SetData"/> and <see cref="SerializedType.For"/> edit it by field name; <see cref="Save(int)"/> writes it
/// back with the same serializer.
/// </para>
/// </remarks>
public sealed class DataAssets
{
    /// <summary>The file format version written in <c>"version"</c>; files up to it load.</summary>
    public const int FormatVersion = 1;

    private readonly AssetServer _assets;
    private readonly ILogger _log;

    /// <summary>Creates the resource on <paramref name="assets"/>.</summary>
    /// <param name="assets">The asset server data assets load through.</param>
    /// <param name="log">Where warnings go; <c>null</c> discards them.</param>
    public DataAssets(AssetServer assets, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        _assets = assets;
        _log = log ?? NullLogger.Instance;
    }

    // ---------------------------------------------------------------- typed

    /// <summary>Starts loading the data asset at <paramref name="path"/> in the background. Adds a reference.</summary>
    public DataAsset<T> Load<T>(string path) => new(_assets.Load<DataAssetValue<T>>(path));

    /// <summary>Loads the data asset at <paramref name="path"/> now (with the assets it names). Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a valid data asset of <typeparamref name="T"/>; the message says where.</exception>
    public DataAsset<T> LoadNow<T>(string path) => new(_assets.LoadNow<DataAssetValue<T>>(path));

    /// <summary>Drops a reference added by a load.</summary>
    public void Release<T>(DataAsset<T> asset) => _assets.Release(asset.Id);

    /// <summary>The current data behind <paramref name="asset"/>, if loaded.</summary>
    public bool TryGet<T>(DataAsset<T> asset, [MaybeNullWhen(false)] out T data)
    {
        if (_assets.TryGet<DataAssetValue<T>>(asset.Id, out var value))
        {
            data = value.Value;
            return true;
        }
        data = default;
        return false;
    }

    /// <summary>The current data behind <paramref name="asset"/>.</summary>
    /// <exception cref="ArgumentException">The handle is invalid or the asset isn't loaded.</exception>
    public T Get<T>(DataAsset<T> asset) => Value(asset).Value;

    /// <summary>The data behind <paramref name="asset"/> by reference, to change a struct in place (then <see cref="Save{T}(DataAsset{T})"/>).</summary>
    /// <exception cref="ArgumentException">The handle is invalid or the asset isn't loaded.</exception>
    public ref T GetRef<T>(DataAsset<T> asset) => ref Value(asset).Value;

    /// <summary>Replaces the data in memory (save it with <see cref="Save{T}(DataAsset{T})"/>).</summary>
    public void Set<T>(DataAsset<T> asset, T data) => Value(asset).Value = data;

    /// <summary>Writes the current data back to the asset's file.</summary>
    public void Save<T>(DataAsset<T> asset) => Save(asset.Id);

    private DataAssetValue<T> Value<T>(DataAsset<T> asset) =>
        _assets.TryGet<DataAssetValue<T>>(asset.Id, out var value)
            ? value
            : throw new ArgumentException($"Data asset {asset.Id} ({typeof(T).Name}) is not loaded.", nameof(asset));

    // ---------------------------------------------------------------- untyped (editors)

    /// <summary>The <see cref="AssetServer"/> asset type that holds data of <paramref name="dataType"/>: <c>DataAssetValue&lt;dataType&gt;</c>.</summary>
    public static Type AssetTypeOf(Type dataType) => typeof(DataAssetValue<>).MakeGenericType(dataType);

    /// <summary>Loads the data asset at <paramref name="path"/> as <paramref name="dataType"/> now and returns its asset id. Adds a reference.</summary>
    /// <inheritdoc cref="LoadNow{T}" path="/exception"/>
    public int LoadNow(Type dataType, string path) => _assets.LoadNow(AssetTypeOf(dataType), path);

    /// <summary>
    /// Loads the data asset at <paramref name="path"/> now, reading its type from the file's <c>"type"</c> through
    /// <see cref="GameTypes.Resolve"/> (for an asset browser that doesn't know it). Adds a reference.
    /// </summary>
    /// <exception cref="InvalidDataException">The file isn't a data asset, or its type isn't loaded.</exception>
    public int LoadNow(string path)
    {
        var name = ReadTypeName(_assets.Files.ReadAllBytes(Path.GetFullPath(path, _assets.Root)), path);
        var type = GameTypes.Resolve(name) ?? throw new InvalidDataException($"{path}: data type '{name}' isn't a loaded type.");
        return LoadNow(type, path);
    }

    /// <summary>The loaded data asset behind <paramref name="id"/>, whatever its type.</summary>
    public bool TryGetValue(int id, [NotNullWhen(true)] out DataAssetValue? value)
    {
        value = _assets.TryGetAsset(id, out var asset) ? asset as DataAssetValue : null;
        return value != null;
    }

    /// <summary>The data behind <paramref name="id"/> (boxed for a struct: a copy; write it back with <see cref="SetData"/>).</summary>
    /// <exception cref="ArgumentException">The id isn't a loaded data asset.</exception>
    public object? GetData(int id) => Untyped(id).GetData();

    /// <summary>Replaces the data behind <paramref name="id"/> in memory.</summary>
    /// <exception cref="ArgumentException">The id isn't a loaded data asset.</exception>
    public void SetData(int id, object? data) => Untyped(id).SetData(data);

    /// <summary>Writes the current data of <paramref name="id"/> back to its file (to the disk), in the canonical layout.</summary>
    /// <exception cref="ArgumentException">The id isn't a loaded data asset, or it has no file.</exception>
    public void Save(int id)
    {
        var value = Untyped(id);
        var key = _assets.GetPath(id)!;
        if (AssetServer.IsVirtualPath(key)) throw new ArgumentException($"Data asset {key} has no file to save to.", nameof(id));
        Write(key, value.DataType, value.GetData());
    }

    /// <summary>
    /// Creates a data asset file at <paramref name="path"/> holding <paramref name="data"/> (or a new
    /// <paramref name="dataType"/> with its defaults), then loads it and returns its asset id (one reference).
    /// Overwrites an existing file.
    /// </summary>
    /// <exception cref="NotSupportedException">A field of the type isn't supported.</exception>
    public int Create(Type dataType, string path, object? data = null)
    {
        ArgumentNullException.ThrowIfNull(dataType);
        Write(path, dataType, data ?? Activator.CreateInstance(dataType));
        var assetType = AssetTypeOf(dataType);
        if (_assets.TryGetId(assetType, path, out var existing) && _assets.GetState(existing) == LoadState.Loaded)
        {
            _assets.AddRef(existing);
            _assets.TryGetAsset(existing, out var asset);
            ((DataAssetValue)asset!).SetData(data ?? Activator.CreateInstance(dataType));
            return existing;
        }
        return _assets.LoadNow(assetType, path);
    }

    /// <summary>Typed <see cref="Create"/>.</summary>
    public DataAsset<T> Create<T>(string path, T data) => new(Create(typeof(T), path, data));

    /// <summary>
    /// Writes <paramref name="data"/> as a data asset file at <paramref name="path"/> (relative to
    /// <see cref="AssetServer.Root"/>), creating the directory. Doesn't load it.
    /// </summary>
    public void Write(string path, Type dataType, object? data)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path, _assets.Root);
        var bytes = Serialize(_assets, _log, dataType, data, full);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }

    /// <summary>Writes <paramref name="data"/> in the data asset format to <paramref name="stream"/> (left open).</summary>
    public void Write(Stream stream, Type dataType, object? data)
    {
        ArgumentNullException.ThrowIfNull(stream);
        stream.Write(Serialize(_assets, _log, dataType, data, "stream"));
    }

    private DataAssetValue Untyped(int id) =>
        TryGetValue(id, out var value) ? value : throw new ArgumentException($"Asset {id} is not a loaded data asset.", nameof(id));

    // ---------------------------------------------------------------- format

    internal static byte[] Serialize(AssetServer assets, ILogger log, Type dataType, object? data, string displayPath)
    {
        ArgumentNullException.ThrowIfNull(dataType);
        if (data == null || !dataType.IsInstanceOfType(data))
            throw new ArgumentException($"The data must be a {dataType.FullName}.", nameof(data));
        var meta = SceneSchema.GetStruct(dataType);
        if (SceneSchema.FindField(meta, v => v.Kind == ValueKind.Entity) is { } entityField)
            throw new NotSupportedException($"Data asset field {entityField} is an Entity; data assets can't refer to entities.");
        using var stream = new MemoryStream();
        using (var main = new Utf8JsonWriter(stream, JsonLayout.Indented))
        {
            main.WriteStartObject();
            main.WriteString("type", GameTypes.NameOf(dataType));
            main.WriteNumber("version", FormatVersion);
            main.WritePropertyName("data");
            new SceneWriter(assets, log).WriteFieldsPerLine(main, meta, data, $"{displayPath} data");
            main.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    internal static string ReadTypeName(byte[] utf8, string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8, DocOptions);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                return t.GetString()!;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path} is not a valid data asset file: {e.Message}", e);
        }
        throw new InvalidDataException($"{path} is not a data asset file: expected an object with a \"type\" string.");
    }

    internal static readonly JsonDocumentOptions DocOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Parses a data asset file of <paramref name="dataType"/>; asset paths are collected to resolve on the main thread.</summary>
    internal static (object Data, AssetRef[] Assets) Parse(byte[] utf8, string path, Type dataType, ILogger log)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8, DocOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"{path} is not a data asset file: expected an object with a \"type\" string.");
            var name = typeElement.GetString()!;
            if (name != GameTypes.NameOf(dataType) && name != dataType.FullName)
                throw new InvalidDataException($"{path} holds a '{name}', not a {GameTypes.NameOf(dataType)}.");
            if (root.TryGetProperty("version", out var v) && (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version < 1 || version > FormatVersion))
                throw new NotSupportedException($"{path}: data asset format version {v} isn't supported; this engine reads up to {FormatVersion}.");
            var meta = SceneSchema.GetStruct(dataType);
            var data = Activator.CreateInstance(dataType)
                       ?? throw new InvalidDataException($"{dataType.FullName} has no parameterless constructor.");
            var warned = new HashSet<string>();
            var reader = new SceneReader(path, log, (field, _) =>
            {
                if (warned.Add(field)) log.LogWarning("Data asset {Path}: unknown field {Field} is skipped", path, field);
            });
            if (root.TryGetProperty("data", out var fields) && fields.ValueKind != JsonValueKind.Null)
                reader.ReadFields(meta, fields, data, "data");
            return (data, reader.CollectedAssets);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path} is not a valid data asset file: {e.Message}", e);
        }
    }

    /// <summary>The built-in loader provider: one <see cref="DataAssetLoader{T}"/> per <see cref="DataAssetValue{T}"/> type.</summary>
    internal static bool ProvideLoader(AssetServer server, Type assetType)
    {
        if (!assetType.IsGenericType || assetType.GetGenericTypeDefinition() != typeof(DataAssetValue<>)) return false;
        typeof(DataAssets).GetMethod(nameof(RegisterLoader), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(assetType.GetGenericArguments()[0]).Invoke(null, [server]);
        return true;
    }

    private static void RegisterLoader<T>(AssetServer server) => server.Register(new DataAssetLoader<T>(server, server.Log));
}

/// <summary>Loads <c>.data.json</c> files as <see cref="DataAssetValue{T}"/>.</summary>
internal sealed class DataAssetLoader<T>(AssetServer server, ILogger log) : IAssetLoader<DataAssetValue<T>>
{
    private static readonly string[] JsonExtensions = [".json"];

    public IReadOnlyList<string> Extensions => JsonExtensions;

    public DataAssetValue<T>? LoadOnWorker(AssetLoadContext context)
    {
        var (data, assets) = DataAssets.Parse(context.ReadAllBytes(), context.Path, typeof(T), log);
        return new DataAssetValue<T>(default!) { Assets = assets, Pending = data };
    }

    public bool FinishOnMainThread(DataAssetValue<T> asset, AssetLoadContext context)
    {
        // Handles are written into the boxed data first, then it is unboxed (a struct's copy must carry them).
        AssetRef.ResolveAll(asset.Assets, server, context.IsSynchronous, log, context.Path, typeof(DataAssetValue<T>));
        asset.Value = (T)asset.Pending!;
        asset.Pending = null;
        return true;
    }

    public void Unload(DataAssetValue<T> asset) => AssetRef.ReleaseAll(asset.Assets, server);
}
