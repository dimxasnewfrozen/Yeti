using System.Numerics;
using Raylib_cs;
using RlModel = Raylib_cs.Model;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a loaded 3D model (one or more meshes with their materials), owned by <see cref="Models"/>.
/// Copy it freely; <c>default</c> is invalid.
/// </summary>
public readonly struct Model : IEquatable<Model>
{
    internal Model(int id) => Id = id;

    /// <summary>The handle's id: 1-based, 0 means invalid. Ids are never reused.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Models"/> (it may since have been unloaded).</summary>
    public bool IsValid => Id > 0;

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

/// <summary>
/// Loads and owns 3D models from files. A resource added by <see cref="Client.ClientPlugin"/>. Everything still loaded
/// (including textures the model files brought in) is freed at shutdown.
/// </summary>
/// <remarks>
/// Models live on the GPU, so load them once the window exists: in <c>app.OnStartup</c> callbacks or in systems, not
/// while building the app. Call from the main thread. Draw them with <see cref="ModelRenderer"/>.
/// </remarks>
public sealed class Models
{
    private readonly Window _window;
    private readonly List<RlModel> _native = [default]; // index 0 = invalid
    private readonly List<BoundingSphere> _bounds = [default];
    private readonly List<Matrix4x4> _transforms = [default];
    private readonly List<string?> _paths = [null];
    private readonly Dictionary<string, Model> _byPath = new(StringComparer.Ordinal);

    internal Models(Window window) => _window = window;

    /// <summary>The number of models currently loaded.</summary>
    public int Count => _byPath.Count;

    /// <summary>
    /// Loads a model file (glTF/GLB, OBJ with its MTL, IQM, VOX, M3D), or returns the cached handle if the same file
    /// (by full path) is already loaded. Units are meters, y-up.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be loaded.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public unsafe Model Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        if (_byPath.TryGetValue(full, out var cached)) return cached;
        if (!_window.IsOpen)
            throw new InvalidOperationException("Models need the window: load them in app.OnStartup or in a system, not while building the app.");
        if (!File.Exists(full)) throw new FileNotFoundException($"Model file not found: {full}", full);

        var native = Raylib.LoadModel(full);
        if (native.MeshCount == 0 || native.Meshes == null)
        {
            if (native.MeshCount != 0 || native.MaterialCount != 0) Free(native);
            throw new InvalidDataException($"Could not load model '{full}'.");
        }
        // raylib stores matrices transposed relative to System.Numerics' row-vector order.
        var transform = Matrix4x4.Transpose(native.Transform);
        var box = Raylib.GetModelBoundingBox(native); // includes the model transform
        _native.Add(native);
        _bounds.Add(BoundingSphere.FromBox(box.Min, box.Max));
        _transforms.Add(transform);
        _paths.Add(full);
        var model = new Model(_native.Count - 1);
        _byPath[full] = model;
        return model;
    }

    /// <summary>Whether <paramref name="model"/> is valid and still loaded.</summary>
    public bool IsLoaded(Model model) => model.Id > 0 && model.Id < _native.Count && _native[model.Id].MeshCount != 0;

    /// <summary>Frees the model and its textures. Its handles become unloaded and draw nothing. Unloading twice is harmless.</summary>
    public void Unload(Model model)
    {
        if (!IsLoaded(model)) return;
        Free(_native[model.Id]);
        _native[model.Id] = default;
        if (_paths[model.Id] is { } path) _byPath.Remove(path);
        _paths[model.Id] = null;
    }

    /// <summary>The backend model (mesh count 0 if unloaded or invalid).</summary>
    internal RlModel Native(int id) => (uint)id < (uint)_native.Count ? _native[id] : default;

    /// <summary>The bounding sphere in the model's space (after its own transform).</summary>
    internal BoundingSphere Bounds(int id) => (uint)id < (uint)_bounds.Count ? _bounds[id] : default;

    /// <summary>The model's own root transform, in System.Numerics order.</summary>
    internal Matrix4x4 Transform(int id) => (uint)id < (uint)_transforms.Count ? _transforms[id] : Matrix4x4.Identity;

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        for (var i = 1; i < _native.Count; i++)
            if (_native[i].MeshCount != 0) Free(_native[i]);
        _native.Clear();
        _native.Add(default);
        _bounds.Clear();
        _bounds.Add(default);
        _transforms.Clear();
        _transforms.Add(default);
        _paths.Clear();
        _paths.Add(null);
        _byPath.Clear();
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
            for (var i = 0; i < MaterialMapCount; i++)
            {
                var texture = maps[i].Texture;
                if (texture.Id == 0 || texture.Id == defaultTexture) continue;
                freed ??= [];
                if (freed.Add(texture.Id)) Raylib.UnloadTexture(texture);
            }
        }
        Raylib.UnloadModel(model);
    }

    /// <summary>raylib's <c>MAX_MATERIAL_MAPS</c>.</summary>
    internal const int MaterialMapCount = 12;
}
