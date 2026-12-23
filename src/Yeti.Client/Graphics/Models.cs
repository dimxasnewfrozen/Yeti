using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Yeti.Assets;
using Yeti.Backend;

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
    /// <summary>The imported model (meshes with their device side, materials, skeleton); empty until loaded.</summary>
    public ModelData Native = new();
    public BoundingSphere Bounds;
    /// <summary>The model's own root transform, in System.Numerics order.</summary>
    public Matrix4x4 Transform = Matrix4x4.Identity;
    /// <summary>
    /// For an OBJ read from a provider other than the disk: a temporary folder holding copies of the OBJ, its material
    /// libraries and textures, and the OBJ's path there. raylib's OBJ loader opens <c>.mtl</c> files itself (not through
    /// its file callbacks), so they must exist on disk. Deleted once the model is loaded.
    /// </summary>
    public string? StagedDirectory, StagedPath;

    /// <summary>
    /// Per material, the <see cref="TextureStreaming"/> entries of its maps (null for none), and per mesh its
    /// <see cref="Graphics.UvDensity"/> in the model's space; null while nothing of the model can stream.
    /// </summary>
    public int[]?[]? StreamedMaps;

    /// <summary>See <see cref="StreamedMaps"/>.</summary>
    public float[] UvDensity = [];

    /// <summary>The bone index/weight buffers GPU skinning added to the meshes (<see cref="GpuSkinning.EnsureBoneAttributes"/>).</summary>
    public readonly BoneBuffers Bones = new();

    /// <summary>What the glTF JSON says that raylib doesn't keep (cutout, double-sided, LOD node names); null for other formats.</summary>
    public GltfExtras? Gltf;

    /// <summary>Per raylib material: the alpha cutout (glTF <c>MASK</c>), 0 for none. Empty when the file declares none.</summary>
    public float[] MaterialCutoff = [];

    /// <summary>Per raylib material: two-sided (glTF <c>doubleSided</c> on a <c>MASK</c> material).</summary>
    public bool[] MaterialTwoSided = [];

    /// <summary>Per raylib mesh: its LOD level from a <c>_LOD&lt;n&gt;</c> node name, or -1 (drawn at every level). Empty when the file has no LOD names.</summary>
    public int[] MeshLod = [];

    /// <summary>The highest LOD level a mesh is tagged with (0 without tags).</summary>
    public int MaxLod;

    /// <summary>The skeleton's bone count (0 for a static model).</summary>
    public int BoneCount => Native.Bones.Length;

    /// <summary>The skeleton's bind pose, read in place as <see cref="BonePose"/>s (the same layout).</summary>
    public ReadOnlySpan<BonePose> BindPose => System.Runtime.InteropServices.MemoryMarshal.Cast<PoseData, BonePose>(Native.BindPose.AsSpan());

    /// <summary>The alpha cutout of material <paramref name="material"/> (0 for none).</summary>
    public float Cutoff(int material) => (uint)material < (uint)MaterialCutoff.Length ? MaterialCutoff[material] : 0f;

    /// <summary>Whether material <paramref name="material"/> is two-sided.</summary>
    public bool TwoSided(int material) => (uint)material < (uint)MaterialTwoSided.Length && MaterialTwoSided[material];

    /// <summary>Whether mesh <paramref name="mesh"/> draws at LOD <paramref name="level"/>: untagged meshes always do.</summary>
    public bool InLod(int mesh, int level) => (uint)mesh >= (uint)MeshLod.Length || MeshLod[mesh] < 0 || MeshLod[mesh] == Math.Min(level, MaxLod);
}

/// <summary>
/// The parts of a glTF file's JSON that raylib's loader drops: per material the alpha mode (cutout) and double-sidedness,
/// and per node its name, from which <c>_LOD0</c>, <c>_LOD1</c>... suffixes tag meshes with a LOD level. Pure (no GPU).
/// </summary>
internal sealed class GltfExtras
{
    /// <summary>Per glTF material: its cutoff (alphaMode MASK: alphaCutoff, default 0.5), else 0.</summary>
    public float[] Cutoff = [];

    /// <summary>Per glTF material: doubleSided.</summary>
    public bool[] DoubleSided = [];

    /// <summary>
    /// Per raylib mesh, in raylib's order (nodes in file order, each node's mesh's triangle primitives): the LOD level of
    /// the node (its name, else its mesh's name, ends in <c>_LOD&lt;n&gt;</c> or <c>LOD&lt;n&gt;</c>), or -1.
    /// </summary>
    public int[] MeshLod = [];

    /// <summary>
    /// Per glTF material: its <c>pbrMetallicRoughness.baseColorFactor</c> (linear light, as glTF defines it), or null
    /// when it gives none. The importers keep raylib's bytes (the linear factor times 255); <see cref="Models"/> turns
    /// them into the display colour every Yeti tint is, so the lit shader's decode gets the factor back.
    /// </summary>
    public Vector4?[] BaseColor = [];

    public static GltfExtras Parse(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var extras = new GltfExtras();
        if (root.TryGetProperty("materials", out var materials) && materials.ValueKind == JsonValueKind.Array)
        {
            var n = materials.GetArrayLength();
            extras.Cutoff = new float[n];
            extras.DoubleSided = new bool[n];
            extras.BaseColor = new Vector4?[n];
            var i = 0;
            foreach (var m in materials.EnumerateArray())
            {
                if (m.ValueKind == JsonValueKind.Object)
                {
                    extras.BaseColor[i] = BaseColorFactor(m);
                    if (m.TryGetProperty("alphaMode", out var mode) && mode.ValueKind == JsonValueKind.String && mode.GetString() == "MASK")
                        extras.Cutoff[i] = m.TryGetProperty("alphaCutoff", out var c) && c.ValueKind == JsonValueKind.Number ? MathF.Max(c.GetSingle(), 1e-3f) : 0.5f;
                    extras.DoubleSided[i] = m.TryGetProperty("doubleSided", out var d) && d.ValueKind == JsonValueKind.True;
                }
                i++;
            }
        }
        if (root.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
            && root.TryGetProperty("meshes", out var meshes) && meshes.ValueKind == JsonValueKind.Array)
        {
            var tags = new List<int>();
            var any = false;
            var meshCount = meshes.GetArrayLength();
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("mesh", out var meshIndex) || meshIndex.ValueKind != JsonValueKind.Number) continue;
                var index = meshIndex.GetInt32();
                if ((uint)index >= (uint)meshCount) continue;
                var mesh = meshes[index];
                var name = node.TryGetProperty("name", out var nn) && nn.ValueKind == JsonValueKind.String ? nn.GetString() : null;
                var level = LodSuffix(name);
                if (level < 0 && mesh.TryGetProperty("name", out var mn) && mn.ValueKind == JsonValueKind.String) level = LodSuffix(mn.GetString());
                any |= level >= 0;
                if (!mesh.TryGetProperty("primitives", out var primitives) || primitives.ValueKind != JsonValueKind.Array) continue;
                foreach (var primitive in primitives.EnumerateArray())
                {
                    var mode = primitive.TryGetProperty("mode", out var md) && md.ValueKind == JsonValueKind.Number ? md.GetInt32() : 4;
                    if (mode == 4) tags.Add(level); // raylib loads triangle primitives only
                }
            }
            if (any) extras.MeshLod = tags.ToArray();
        }
        return extras;
    }

    private static Vector4? BaseColorFactor(JsonElement material)
    {
        if (!material.TryGetProperty("pbrMetallicRoughness", out var pbr) || pbr.ValueKind != JsonValueKind.Object
            || !pbr.TryGetProperty("baseColorFactor", out var f) || f.ValueKind != JsonValueKind.Array || f.GetArrayLength() < 4)
            return null;
        Span<float> v = stackalloc float[4];
        for (var k = 0; k < 4; k++)
        {
            if (f[k].ValueKind != JsonValueKind.Number || !f[k].TryGetSingle(out v[k]) || !float.IsFinite(v[k])) return null;
            v[k] = Math.Clamp(v[k], 0f, 1f);
        }
        return new Vector4(v[0], v[1], v[2], v[3]);
    }

    /// <summary>
    /// A glTF linear colour (a <c>baseColorFactor</c>) as the display colour Yeti's tints are: RGB encoded with the lit
    /// shader's 2.2 curve (<c>yetiToDisplay</c>, so its <c>yetiToLinear</c> gives the factor back), alpha (coverage) as is.
    /// </summary>
    public static Color ToDisplay(Vector4 linear) => new(Encode(linear.X), Encode(linear.Y), Encode(linear.Z),
        (byte)MathF.Round(Math.Clamp(linear.W, 0f, 1f) * 255f));

    private static byte Encode(float linear) => (byte)MathF.Round(MathF.Pow(Math.Clamp(linear, 0f, 1f), 1f / 2.2f) * 255f);

    /// <summary>The display byte of each linear byte (glTF <c>COLOR_0</c> as the importers keep it: linear times 255).</summary>
    private static readonly byte[] LinearToDisplayByte = BuildDisplayTable();

    private static byte[] BuildDisplayTable()
    {
        var table = new byte[256];
        for (var i = 0; i < 256; i++) table[i] = Encode(i / 255f);
        return table;
    }

    /// <summary>
    /// Re-encodes a glTF mesh's vertex colours (RGBA8, <c>COLOR_0</c>: linear in glTF) as display colours, in place;
    /// alpha stays. Vertex colours multiply the albedo before the lit shader decodes it, so they must be display values too.
    /// </summary>
    public static void VertexColorsToDisplay(byte[]? colors)
    {
        if (colors == null) return;
        for (var i = 0; i + 3 < colors.Length; i += 4)
        {
            colors[i] = LinearToDisplayByte[colors[i]];
            colors[i + 1] = LinearToDisplayByte[colors[i + 1]];
            colors[i + 2] = LinearToDisplayByte[colors[i + 2]];
        }
    }

    /// <summary>The LOD level a name's <c>_LOD&lt;n&gt;</c> (or <c>LOD&lt;n&gt;</c>, any case) suffix gives, or -1.</summary>
    public static int LodSuffix(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        var end = name.Length;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(name[start - 1])) start--;
        if (start == end || end - start > 2 || start < 3) return -1;
        if (!name.AsSpan(start - 3, 3).Equals("LOD", StringComparison.OrdinalIgnoreCase)) return -1;
        return int.Parse(name.AsSpan(start, end - start), System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Loads model files. The backend's importer (raylib's <c>LoadModel</c>) parses a model on the main thread, so the worker
/// only reads the file to find the textures and buffers it references (declared as dependencies for hot reload). The
/// importer reads the model and every side file through the asset server's <see cref="IFileProvider"/>, so models load
/// from packed archives too; the meshes are then uploaded to the device.
/// </summary>
internal sealed class ModelLoader(Window window, Func<TextureStreaming?>? streaming = null) : IAssetLoader<ModelAsset>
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
        try
        {
            if (GltfJson(context) is { } json) asset.Gltf = GltfExtras.Parse(json);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or IOException or InvalidOperationException or FormatException)
        {
            // The extras are optional; raylib reports a broken file when it loads it.
        }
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

    public bool FinishOnMainThread(ModelAsset asset, AssetLoadContext context)
    {
        if (!window.IsOpen)
            throw new InvalidOperationException("Models need the window: load them in app.OnStartup or in a system, not while building the app.");
        ModelData native;
        try
        {
            // The backend's importer (raylib: LoadModel, reading side files through the asset server's provider, or a
            // staged OBJ's copies on disk); its material textures are on the device already.
            native = GpuInterop.Importers.ImportModel(context, asset.StagedPath, GpuInterop.Device, streaming?.Invoke()?.ModelStartBytes(context.Path) ?? 0);
        }
        finally
        {
            Unstage(asset);
        }
        // glTF's vertex colours are linear light; Yeti's are display colours, like its tints (the lit shader decodes them).
        if (asset.Gltf != null)
            foreach (var mesh in native.Meshes) GltfExtras.VertexColorsToDisplay(mesh.Colors);
        foreach (var mesh in native.Meshes)
            if (mesh.VertexCount > 0 && mesh.Vertices != null) GpuInterop.UploadMesh(mesh, dynamic: false);
        asset.Native = native;
        DetailSampling(native);
        // The importer keeps raylib's (column-vector) order; System.Numerics is row-vector.
        asset.Transform = Matrix4x4.Transpose(native.Transform);
        asset.Bounds = BoundingSphere.FromBox(native.BoundsMin, native.BoundsMax); // includes the model transform
        ApplyGltf(asset);
        streaming?.Invoke()?.Loaded(asset, context.Path);
        return true;
    }

    /// <summary>Maps the glTF extras onto raylib's materials (glTF material i is raylib's i + 1) and meshes: base colours, cutout, double-sidedness, LOD tags.</summary>
    internal static void ApplyGltf(ModelAsset asset)
    {
        var gltf = asset.Gltf;
        if (gltf == null) return;
        var materials = asset.Native.MaterialCount;
        // The base colour factors are linear light; the material's albedo colour (colDiffuse) is a display colour.
        for (var i = 0; i < gltf.BaseColor.Length && i + 1 < materials; i++)
            if (gltf.BaseColor[i] is { } factor) asset.Native.Materials[i + 1].Maps[DrawMaterial.Albedo].Color = GltfExtras.ToDisplay(factor);
        var any = false;
        foreach (var c in gltf.Cutoff) any |= c > 0;
        if (any && materials > 0)
        {
            asset.MaterialCutoff = new float[materials];
            asset.MaterialTwoSided = new bool[materials];
            for (var i = 0; i < gltf.Cutoff.Length && i + 1 < materials; i++)
            {
                asset.MaterialCutoff[i + 1] = gltf.Cutoff[i];
                asset.MaterialTwoSided[i + 1] = gltf.Cutoff[i] > 0 && gltf.DoubleSided[i];
            }
        }
        // Only when the counts agree: otherwise the order guess is off, and every mesh draws at every level.
        if (gltf.MeshLod.Length > 0 && gltf.MeshLod.Length == asset.Native.MeshCount)
        {
            asset.MeshLod = gltf.MeshLod;
            asset.MaxLod = 0;
            foreach (var l in gltf.MeshLod) asset.MaxLod = Math.Max(asset.MaxLod, l);
        }
    }

    public void Unload(ModelAsset asset)
    {
        Unstage(asset);
        streaming?.Invoke()?.Unloaded(asset);
        asset.Bones.Release(GpuInterop.Destroy); // GPU skinning's buffers, made on the device
        Free(asset.Native);
        asset.Native = new ModelData();
    }

    /// <summary>
    /// Gives a model's mipmapped material textures (SDL3 and native Vulkan import them with a mip chain) the
    /// current anisotropy and mip bias, and registers them in <see cref="GpuInterop.DetailTextures"/> so they follow
    /// later changes. Textures kept at one level (raylib's, or a glTF <c>NEAREST</c> sampler) aren't eligible and stay as
    /// they are.
    /// </summary>
    internal static void DetailSampling(ModelData model)
    {
        if (!GpuInterop.HasDevice) return;
        var device = GpuInterop.Device;
        var white = device.White;
        for (var m = 0; m < model.MaterialCount; m++)
            for (var i = 0; i < MaterialMaps.Count; i++)
            {
                var texture = model.Materials[m].Maps[i].Texture;
                if (texture.IsNull || texture == white) continue;
                var current = device.TextureSampler(texture);
                if (!GpuInterop.AnisotropyEligible(current) || !GpuInterop.DetailTextures.Add(texture)) continue;
                var wanted = GpuInterop.Anisotropic(current);
                if (wanted != current) device.SetTextureSampler(texture, wanted);
            }
    }

    /// <summary>
    /// Destroys a model's device side (after the frame): every mesh's buffers and every material texture the importer
    /// made, each once (the device's white texture is shared and stays).
    /// </summary>
    private static void Free(ModelData model)
    {
        foreach (var mesh in model.Meshes) GpuInterop.Destroy(mesh);
        if (!GpuInterop.HasDevice) return;
        var white = GpuInterop.Device.White;
        HashSet<GpuTexture>? freed = null;
        for (var m = 0; m < model.MaterialCount; m++)
            for (var i = 0; i < MaterialMaps.Count; i++)
            {
                var texture = model.Materials[m].Maps[i].Texture;
                if (texture.IsNull || texture == white) continue;
                freed ??= [];
                if (!freed.Add(texture)) continue;
                GpuInterop.DetailTextures.Remove(texture);
                GpuInterop.Destroy(texture);
            }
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
        assets.Register(new ModelLoader(window, () => Streaming));
        assets.Register(new AnimationClipsLoader(window, assets.Log));
    }

    /// <summary>Texture streaming, which models' material maps load into when it is on; set by the client plugin.</summary>
    internal TextureStreaming? Streaming { get; set; }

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

    /// <summary>How many materials the model's file has (0 until it is loaded): the range of <see cref="MaterialSlot.Index"/>.</summary>
    public int MaterialCount(Model model) => _assets.TryGet<ModelAsset>(model.Id, out var asset) ? asset.Native.MaterialCount : 0;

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
}
