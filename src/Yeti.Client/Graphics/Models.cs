using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Raylib_cs;
using Yeti.Assets;
using RlModel = Raylib_cs.Model;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a 3D model (one or more meshes with their materials) managed by <see cref="Models"/>. Copy it freely;
/// <c>default</c> is invalid.
/// </summary>
/// <remarks>The handle wraps the model's <see cref="AssetServer"/> id, so hot reloads swap in under the same handle and scenes save it as its path.</remarks>
public readonly struct Model : IEquatable<Model>, IAssetHandle<Model>
{
    internal Model(int id) => Id = id;

    /// <summary>The handle's id: the model's <see cref="AssetServer"/> id, 1-based, 0 means invalid. Ids are never reused.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Models"/> (it may not be loaded).</summary>
    public bool IsValid => Id > 0;

    /// <summary>The <see cref="AssetServer"/> id; 0 for invalid handles.</summary>
    public int AssetId => Id;

    /// <summary>The asset type models are registered under.</summary>
    public static Type AssetType => typeof(ModelAsset);

    /// <summary>A handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>.</summary>
    public static Model FromAssetId(int id) => new(id > 0 ? id : 0);

    /// <inheritdoc />
    public bool Equals(Model other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Model other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same model.</summary>
    public static bool operator ==(Model left, Model right) => left.Equals(right);

    /// <summary>Whether two handles refer to different models.</summary>
    public static bool operator !=(Model left, Model right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"Model({Id})" : "Model(invalid)";
}

/// <summary>A loaded model with its bounds and root transform.</summary>
internal sealed class ModelAsset
{
    public RlModel Native;
    public BoundingSphere Bounds;
    /// <summary>The model's own root transform, in System.Numerics order.</summary>
    public Matrix4x4 Transform = Matrix4x4.Identity;
    /// <summary>
    /// For an OBJ read from a provider other than the disk: a temporary folder holding copies of the OBJ, its material
    /// libraries and textures, and the OBJ's path there. raylib's OBJ loader opens <c>.mtl</c> files itself (not through
    /// its file callbacks), so they must exist on disk. Deleted once the model is loaded.
    /// </summary>
    public string? StagedDirectory, StagedPath;

    /// <summary>The bone index/weight buffers GPU skinning added to the meshes (<see cref="GpuSkinning.EnsureBoneAttributes"/>).</summary>
    public readonly BoneBuffers Bones = new();
}

/// <summary>
/// Loads model files. raylib parses and uploads a model in one call, so the worker only reads the file to find the
/// textures and buffers it references (declared as dependencies for hot reload); the model itself loads on the main
/// thread, with raylib's file reads (the model and every side file) routed to the asset server's
/// <see cref="IFileProvider"/> through <see cref="RaylibFiles"/>, so models load from packed archives too.
/// </summary>
internal sealed class ModelLoader(Window window) : IAssetLoader<ModelAsset>
{
    public IReadOnlyList<string> Extensions { get; } = [".gltf", ".glb", ".obj", ".iqm", ".vox", ".m3d"];

    public ModelAsset LoadOnWorker(AssetLoadContext context)
    {
        if (!context.Exists(context.Path)) throw new FileNotFoundException($"Model file not found: {context.Path}", context.Path);
        try
        {
            foreach (var dependency in FindDependencies(context))
                context.Dependency(dependency);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or IOException or ArgumentException)
        {
            // Dependencies are only for hot reload; raylib reports a broken file when it loads it.
        }
        var asset = new ModelAsset();
        if (context.Files is not DiskFileProvider && Path.GetExtension(context.Path).Equals(".obj", StringComparison.OrdinalIgnoreCase))
            Stage(asset, context);
        return asset;
    }

    /// <summary>Copies an OBJ and the files it names (from <see cref="FindDependencies"/>) into a temporary folder, keeping their relative layout.</summary>
    private static void Stage(ModelAsset asset, AssetLoadContext context)
    {
        var files = new List<string> { context.Path };
        try
        {
            foreach (var dependency in FindDependencies(context))
            {
                var full = context.Resolve(dependency);
                if (context.Exists(full)) files.Add(full);
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
        {
            // Load the OBJ alone; raylib then draws it with default materials.
        }
        var root = Path.GetDirectoryName(context.Path)!;
        foreach (var file in files)
            while (Path.GetRelativePath(root, file).StartsWith("..", StringComparison.Ordinal) && Path.GetDirectoryName(root) is { } parent)
                root = parent;
        var staged = Path.Combine(Path.GetTempPath(), "yeti-obj-" + Guid.NewGuid().ToString("N"));
        asset.StagedDirectory = staged; // set first, so a failed copy below still cleans the folder up
        try
        {
            foreach (var file in files)
            {
                // A side file with no relative path from the root (another drive, say) would make Path.Combine return
                // its own rooted path and overwrite the original: skip it, and raylib loads the OBJ without it.
                var relative = Path.GetRelativePath(root, file);
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || relative.StartsWith("../", StringComparison.Ordinal)) continue;
                var target = Path.Combine(staged, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, context.ReadAllBytes(file));
            }
            asset.StagedPath = Path.Combine(staged, Path.GetRelativePath(root, context.Path));
        }
        catch
        {
            Unstage(asset);
            throw;
        }
    }

    private static void Unstage(ModelAsset asset)
    {
        if (asset.StagedDirectory == null) return;
        try
        {
            Directory.Delete(asset.StagedDirectory, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is harmless.
        }
        catch (UnauthorizedAccessException)
        {
        }
        asset.StagedDirectory = asset.StagedPath = null;
    }

    public unsafe bool FinishOnMainThread(ModelAsset asset, AssetLoadContext context)
    {
        if (!window.IsOpen)
            throw new InvalidOperationException("Models need the window: load them in app.OnStartup or in a system, not while building the app.");
        RlModel native;
        IReadOnlyList<string> missing = []; // only a routed load records missing files
        if (asset.StagedPath != null)
        {
            try
            {
                native = Raylib.LoadModel(asset.StagedPath); // a staged OBJ: raylib reads the copies on disk
            }
            finally
            {
                Unstage(asset);
            }
        }
        else
        {
            using (RaylibFiles.Route(context))
                native = Raylib.LoadModel(context.Path);
            missing = RaylibFiles.Missing;
        }
        if (native.MeshCount == 0 || native.Meshes == null)
        {
            if (native.MeshCount != 0 || native.MaterialCount != 0) Free(native);
            throw new InvalidDataException($"Could not load model '{context.Path}'." +
                (missing.Count > 0 ? $" Missing: {string.Join(", ", missing)}." : ""));
        }
        asset.Native = native;
        // raylib stores matrices transposed relative to System.Numerics' row-vector order.
        asset.Transform = Matrix4x4.Transpose(native.Transform);
        var box = Raylib.GetModelBoundingBox(native); // includes the model transform
        asset.Bounds = BoundingSphere.FromBox(box.Min, box.Max);
        return true;
    }

    public void Unload(ModelAsset asset)
    {
        Unstage(asset);
        asset.Bones.Release(Rlgl.UnloadVertexBuffer); // GPU skinning's buffers; raylib only frees the ones it made
        if (asset.Native.MeshCount != 0) Free(asset.Native);
        asset.Native = default;
    }

    /// <summary>
    /// raylib's <c>UnloadModel</c> frees meshes and material map arrays but not the textures the loader created, so free
    /// those first (each once, skipping the shared default texture).
    /// </summary>
    private static unsafe void Free(RlModel model)
    {
        var defaultTexture = Rlgl.GetTextureIdDefault();
        HashSet<uint>? freed = null;
        for (var m = 0; m < model.MaterialCount; m++)
        {
            var maps = model.Materials[m].Maps;
            if (maps == null) continue;
            for (var i = 0; i < Models.MaterialMapCount; i++)
            {
                var texture = maps[i].Texture;
                if (texture.Id == 0 || texture.Id == defaultTexture) continue;
                freed ??= [];
                if (freed.Add(texture.Id)) Raylib.UnloadTexture(texture);
            }
        }
        Raylib.UnloadModel(model);
    }

    /// <summary>
    /// The external files a model references: glTF images and buffers, OBJ material libraries and their texture maps.
    /// Reads through <paramref name="context"/>'s file provider; relative results resolve against the model's directory.
    /// </summary>
    internal static List<string> FindDependencies(AssetLoadContext context)
    {
        var found = new List<string>();
        var path = context.Path;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".gltf" or ".glb":
                if (GltfJson(context) is { } json) AddGltfUris(json, found);
                break;
            case ".obj":
                foreach (var line in Lines(context.ReadAllBytes()))
                {
                    var t = line.Trim();
                    if (!t.StartsWith("mtllib ", StringComparison.Ordinal)) continue;
                    var mtl = t[7..].Trim();
                    found.Add(mtl);
                    var mtlPath = context.Resolve(mtl);
                    if (!context.Exists(mtlPath)) continue;
                    var mtlDir = Path.GetDirectoryName(mtlPath) ?? context.Directory;
                    foreach (var mtlLine in Lines(context.ReadAllBytes(mtlPath)))
                    {
                        var m = mtlLine.Trim();
                        if (!m.StartsWith("map_", StringComparison.OrdinalIgnoreCase) && !m.StartsWith("bump ", StringComparison.OrdinalIgnoreCase)) continue;
                        var space = m.LastIndexOf(' ');
                        if (space > 0) found.Add(Path.GetFullPath(m[(space + 1)..], mtlDir));
                    }
                }
                break;
        }
        return found;
    }

    /// <summary>The JSON of a .gltf file, or the JSON chunk of a .glb; null for other files or a GLB without one.</summary>
    internal static byte[]? GltfJson(AssetLoadContext context)
    {
        switch (Path.GetExtension(context.Path).ToLowerInvariant())
        {
            case ".gltf":
                return context.ReadAllBytes();
            case ".glb":
                var glb = context.ReadAllBytes();
                // Header (magic, version, length), then the JSON chunk (length, type "JSON", data).
                if (glb.Length >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(16)) == 0x4E4F534A)
                {
                    var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12));
                    if (length > 0 && 20 + length <= glb.Length) return glb.AsSpan(20, length).ToArray();
                }
                return null;
            default:
                return null;
        }
    }

    private static string[] Lines(byte[] text) => Encoding.UTF8.GetString(text).Split('\n');

    private static void AddGltfUris(byte[] json, List<string> found)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var name in (ReadOnlySpan<string>)["images", "buffers"])
        {
            if (!doc.RootElement.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in array.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("uri", out var uri) && uri.GetString() is { Length: > 0 } s
                    && !s.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    found.Add(Uri.UnescapeDataString(s));
        }
    }
}

/// <summary>
/// Loads 3D models from files through the app's <see cref="AssetServer"/>. A resource added by
/// <see cref="Client.ClientPlugin"/>. Everything still loaded (including textures the model files brought in) is freed
/// at shutdown.
/// </summary>
/// <remarks>
/// <para>Each load adds a reference; <see cref="Release(Model)"/> drops one. With hot reload on, saving the model file, or a
/// texture, buffer or material file it references, reloads it under the same handle. A model that is still loading
/// draws nothing.</para>
/// <para>Models live on the GPU, so load them once the window exists: in <c>app.OnStartup</c> callbacks or in systems,
/// not while building the app. Call from the main thread. Draw them with <see cref="ModelRenderer"/>.</para>
/// </remarks>
public sealed partial class Models
{
    private readonly Window _window;
    private readonly AssetServer _assets;
    private readonly HashSet<int> _ids = [];

    internal Models(Window window, AssetServer assets)
    {
        _window = window;
        _assets = assets;
        assets.Register(new ModelLoader(window));
        assets.Register(new AnimationClipsLoader(window, assets.Log));
    }

    /// <summary>The number of models currently loaded.</summary>
    public int Count
    {
        get
        {
            var n = 0;
            foreach (var id in _ids)
                if (_assets.GetState(id) == LoadState.Loaded) n++;
            return n;
        }
    }

    /// <summary>
    /// Loads a model file (glTF/GLB, OBJ with its MTL, IQM, VOX, M3D) now, or returns the handle of the same file if
    /// it is already loaded. Adds a reference. Units are meters, y-up. Relative paths resolve against
    /// <see cref="AssetServer.Root"/>.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be loaded.</exception>
    /// <exception cref="NotSupportedException">The extension isn't a model format.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Model Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!_window.IsOpen)
            throw new InvalidOperationException("Models need the window: load them in app.OnStartup or in a system, not while building the app.");
        var id = _assets.LoadNow<ModelAsset>(path);
        _ids.Add(id);
        return new Model(id);
    }

    /// <summary>
    /// Starts loading a model and returns its handle at once. Adds a reference. The file's references are found on a
    /// worker, but raylib parses and uploads the model on the main thread when it finishes.
    /// </summary>
    public Model LoadAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var id = _assets.Load<ModelAsset>(path);
        _ids.Add(id);
        return new Model(id);
    }

    /// <summary>The model's load state.</summary>
    public LoadState GetState(Model model) => _assets.GetState(model.Id);

    /// <summary>Whether <paramref name="model"/> is valid and loaded.</summary>
    public bool IsLoaded(Model model) => _assets.TryGet<ModelAsset>(model.Id, out _);

    /// <summary>Drops a reference added by <see cref="Load"/> or <see cref="LoadAsync"/>; the model is unloaded when none are left.</summary>
    public void Release(Model model)
    {
        if (model.Id > 0) _assets.Release(model.Id);
    }

    /// <summary>
    /// Frees the model and its textures now, whatever its references. Its handles become unloaded and draw nothing.
    /// Unloading twice is harmless. Prefer <see cref="Release(Model)"/> when the model may be shared.
    /// </summary>
    public void Unload(Model model)
    {
        if (model.Id <= 0 || _assets.GetPath(model.Id) == null) return;
        while (_assets.GetRefCount(model.Id) > 0) _assets.Release(model.Id);
        _assets.Unpin(model.Id);
    }

    /// <summary>The loaded model behind <paramref name="id"/>, resolved per draw so hot reloads apply.</summary>
    internal bool TryGet(int id, out ModelAsset asset) => _assets.TryGet(id, out asset!);

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        _assets.UnloadAll<AnimationClipsAsset>();
        _assets.UnloadAll<ModelAsset>();
        _ids.Clear();
    }

    /// <summary>raylib's <c>MAX_MATERIAL_MAPS</c>.</summary>
    internal const int MaterialMapCount = 12;
}
