using Yeti.Assets;
using Yeti.Backend.Raylib;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The SDL3 backend's CPU importers (D-074, docs/design/sdl3-backend.md 5). Images and fonts go through raylib's CPU
/// decoders (stb_image, stb_truetype) in <c>Yeti.Backend.Raylib</c>, so they decode to the same pixels; the default font
/// and primitive meshes are the C# ports shared with the raylib backend; glTF/GLB and OBJ are C# ports of raylib's loaders
/// (<see cref="GltfImporter"/>, <see cref="ObjImporter"/>). None of it needs a GPU context.
/// </summary>
/// <remarks>IQM, VOX and M3D models aren't supported on this backend (design Q6): they raise a clear error.</remarks>
internal sealed class Sdl3Importers : IAssetImporters
{
    /// <summary>The importers every SDL3 backend shares.</summary>
    public static readonly Sdl3Importers Instance = new();

    private DefaultFontData? _defaultFont;

    private Sdl3Importers() { }

    /// <inheritdoc />
    public DefaultFontData? DefaultFont => _defaultFont;

    /// <summary>
    /// Makes the default font available once the window is open; its shapes rectangle depends on MSAA, as raylib's
    /// <c>InitWindow</c> picks it. The window calls this (raylib's counterpart is <c>RaylibImporters.CaptureDefaultFont</c>).
    /// </summary>
    internal void WindowOpened(bool msaa) => _defaultFont = Backend.DefaultFont.Create(msaa);

    /// <summary>Forgets the default font (the window closed).</summary>
    internal void WindowClosed() => _defaultFont = null;

    /// <inheritdoc />
    public bool TryDecodeImage(ReadOnlySpan<byte> data, string extension, out ImageData? image, out string? error) =>
        RaylibImporters.Instance.TryDecodeImage(data, extension, out image, out error);

    /// <inheritdoc />
    public FontData? RasterizeFont(ReadOnlySpan<byte> data, int size, ReadOnlySpan<int> codepoints, int padding) =>
        RaylibImporters.Instance.RasterizeFont(data, size, codepoints, padding);

    /// <inheritdoc />
    public MeshData GenerateMesh(MeshPrimitive shape, float a, float b, float c, int i, int j) => MeshGen.Generate(shape, a, b, c, i, j);

    /// <inheritdoc />
    public ModelData ImportModel(AssetLoadContext context, string? stagedPath, IGpuDevice device, int startBytes = 0)
    {
        var cpu = LoadModel(context, stagedPath);
        return Upload(cpu, device, startBytes);
    }

    /// <summary>The CPU half of <see cref="ImportModel"/>: meshes, materials, skeleton, and the decoded material images.</summary>
    /// <exception cref="InvalidDataException">The file couldn't be loaded, or its format isn't supported here.</exception>
    internal static CpuModel LoadModel(AssetLoadContext context, string? stagedPath)
    {
        var extension = Path.GetExtension(context.Path).ToLowerInvariant();
        var side = stagedPath != null ? SideFiles.FromDisk(Path.GetDirectoryName(stagedPath)!) : SideFiles.FromContext(context);
        byte[] file;
        try
        {
            file = stagedPath != null ? File.ReadAllBytes(stagedPath) : context.ReadAllBytes();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidDataException($"Could not load model '{context.Path}': {e.Message}", e);
        }
        return extension switch
        {
            ".gltf" or ".glb" => GltfImporter.LoadModel(file, context.Path, side, Decode),
            ".obj" => ObjImporter.Load(file, context.Path, side, Decode),
            ".iqm" or ".vox" or ".m3d" => throw NotSupported(context.Path, extension),
            _ => throw new InvalidDataException($"Could not load model '{context.Path}': '{extension}' isn't a model format."),
        };
    }

    /// <inheritdoc />
    public AnimationData[] ImportAnimations(AssetLoadContext context)
    {
        var extension = Path.GetExtension(context.Path).ToLowerInvariant();
        if (extension is ".iqm" or ".m3d") throw NotSupported(context.Path, extension);
        AnimationData[] clips = [];
        if (extension is ".gltf" or ".glb")
        {
            byte[] file;
            try
            {
                file = context.ReadAllBytes();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new InvalidDataException($"Could not read '{context.Path}': {e.Message}", e);
            }
            clips = GltfImporter.LoadAnimations(file, context.Path, SideFiles.FromContext(context));
        }
        if (clips.Length == 0) throw new InvalidDataException($"No skeletal animations in '{context.Path}'.");
        return clips;
    }

    private static InvalidDataException NotSupported(string path, string extension) =>
        new($"Could not load '{path}': {extension.TrimStart('.').ToUpperInvariant()} models are not supported on the SDL3 backend. " +
            "Convert it to glTF/GLB or OBJ, or use the raylib backend (WindowConfig.Backend = null).");

    /// <summary>raylib's image decoding (stb_image) for material textures; null when it can't decode them.</summary>
    private static ImageData? Decode(ReadOnlySpan<byte> data, string extension) =>
        data.IsEmpty || !RaylibImporters.Instance.TryDecodeImage(data, extension, out var image, out _) ? null : image;

    /// <summary>
    /// Creates the material textures on <paramref name="device"/>: each map gets its own texture with a full mip chain
    /// (generated on the GPU at load) and a repeat, trilinear sampler (M24: imported models used to be point sampled with
    /// one level, as raylib's <c>LoadTextureFromImage</c> leaves them, and shimmered). A map whose glTF sampler asks for
    /// <c>NEAREST</c> (<see cref="CpuModel.Nearest"/>), or an image that can't be mipmapped on the GPU, keeps one level
    /// and point sampling. A default map gets the device's white texture. The client gives the mipmapped ones its
    /// anisotropy and mip bias. With <paramref name="startBytes"/> (M24 A7, texture streaming), a mipmapped map whose image
    /// can be read again (<see cref="CpuModel.Sources"/>) is created with only its smallest mips that fit it.
    /// </summary>
    internal static ModelData Upload(CpuModel cpu, IGpuDevice device, int startBytes = 0)
    {
        var model = cpu.Model;
        var created = new List<GpuTexture>();
        try
        {
            foreach (var (material, map, image) in cpu.Textures)
            {
                if (image == null)
                {
                    model.Materials[material].Maps[map].Texture = device.White;
                    continue;
                }
                var levels = Mipmapped(cpu, material, map, image) ? MipLevels(image.Width, image.Height) : 1;
                if (levels > 1 && cpu.Sources.TryGetValue((material, map), out var source))
                {
                    var top = startBytes > 0 ? MipChain.StartLevel(image.Width, image.Height, startBytes) : 0;
                    model.Streamed.Add(new StreamedMap(material, map, source, image.Width, image.Height, top));
                    if (top > 0)
                    {
                        var data = MipChain.Build(image, top, levels - top);
                        var (w, h) = TextureFormats.LevelSize(image.Width, image.Height, top);
                        var small = device.CreateTexture(new TextureDesc(w, h, image.Format, TextureUsage.Sampled, data.Length, Name: "model"));
                        created.Add(small);
                        for (var i = 0; i < data.Length; i++)
                        {
                            var (lw, lh) = TextureFormats.LevelSize(w, h, i);
                            device.UploadTexture(small, new TextureRegion(0, 0, lw, lh, i), data[i]);
                        }
                        device.SetTextureSampler(small, SamplerDesc.TiledTrilinear);
                        model.Materials[material].Maps[map].Texture = small;
                        continue;
                    }
                }
                var usage = levels > 1 ? TextureUsage.Sampled | TextureUsage.RenderTarget : TextureUsage.Sampled; // the GPU writes the levels
                var texture = device.CreateTexture(new TextureDesc(image.Width, image.Height, image.Format, usage, levels, Name: "model"));
                created.Add(texture);
                device.UploadTexture(texture, new TextureRegion(0, 0, image.Width, image.Height), image.Pixels);
                if (levels > 1)
                {
                    device.UploadMipmaps(texture);
                    device.SetTextureSampler(texture, SamplerDesc.TiledTrilinear);
                }
                else device.SetTextureSampler(texture, new SamplerDesc(Filter.Nearest, Filter.Nearest));
                model.Materials[material].Maps[map].Texture = texture;
            }
        }
        catch
        {
            foreach (var texture in created) device.Destroy(texture);
            throw;
        }
        MeshTangents.Ensure(model, device.White); // M22 S2: normal-mapped meshes without tangents get generated ones
        return model;
    }

    /// <summary>Whether a material map's image gets a mip chain: not asked for exact texels, uncompressed RGBA8, larger than 1x1.</summary>
    internal static bool Mipmapped(CpuModel cpu, int material, int map, ImageData image) =>
        !cpu.Nearest.Contains((material, map)) && image.Format == TextureFormat.Rgba8 && Math.Max(image.Width, image.Height) > 1;

    /// <summary>A full mip chain's level count: 1 + floor(log2(max(width, height))).</summary>
    internal static int MipLevels(int width, int height)
    {
        var levels = 1;
        for (var size = Math.Max(width, height); size > 1; size >>= 1) levels++;
        return levels;
    }
}

/// <summary>Decodes an image file's bytes by its extension (with the dot), or null.</summary>
internal delegate ImageData? ImageDecoder(ReadOnlySpan<byte> data, string extension);

/// <summary>A model imported on the CPU: the model (textures not created yet) and the images its material maps use.</summary>
internal sealed class CpuModel
{
    /// <summary>The model; its material map textures are filled in by <see cref="Sdl3Importers.Upload"/>.</summary>
    public ModelData Model { get; } = new();

    /// <summary>Material maps with a texture: the image to create, or null for the device's white texture.</summary>
    public List<(int Material, int Map, ImageData? Image)> Textures { get; } = [];

    /// <summary>Material maps whose texture must keep exact texels (a glTF sampler asking for <c>NEAREST</c>): one level, point sampled.</summary>
    public HashSet<(int Material, int Map)> Nearest { get; } = [];

    /// <summary>Where a map's image can be read from again (M24 A7, texture streaming); absent for data URIs and OBJ textures.</summary>
    public Dictionary<(int Material, int Map), ImageSource> Sources { get; } = [];

    /// <summary>
    /// Sets a map's texture: an image, or none (null, which also drops a default white texture); <paramref name="nearest"/>
    /// keeps its exact texels (<see cref="Nearest"/>); <paramref name="source"/> is where it was read from
    /// (<see cref="Sources"/>).
    /// </summary>
    public void SetTexture(int material, int map, ImageData? image, bool nearest = false, ImageSource? source = null)
    {
        if (image != null && source != null) Sources[(material, map)] = source;
        else Sources.Remove((material, map));
        Textures.RemoveAll(t => t.Material == material && t.Map == map);
        if (image != null) Textures.Add((material, map, image));
        if (nearest) Nearest.Add((material, map));
        else Nearest.Remove((material, map));
    }
}

/// <summary>
/// A model's side files (glTF buffers and images, OBJ material libraries and textures), relative to the model: read
/// through the asset context's file provider, or from a staged copy on disk. A name that isn't found is retried
/// URI-unescaped (glTF image URIs such as <c>my%20image.png</c>); the names that were missing are recorded.
/// </summary>
internal sealed class SideFiles
{
    private readonly Func<string, byte[]?> _read;

    private readonly Func<string, string?>? _path;

    private SideFiles(Func<string, byte[]?> read, Func<string, string?>? path = null)
    {
        _read = read;
        _path = path;
    }

    /// <summary>
    /// The path of a side file in the asset server's provider, for reading it again later (M24 A7), as <see cref="Read"/>
    /// finds it; null when it doesn't exist or the files are a staged copy.
    /// </summary>
    public string? PathOf(string name)
    {
        if (_path == null || string.IsNullOrEmpty(name)) return null;
        return _path(name) ?? (Uri.UnescapeDataString(name) is var unescaped && unescaped != name ? _path(unescaped) : null);
    }

    /// <summary>Files asked for that weren't found.</summary>
    public List<string> Missing { get; } = [];

    /// <summary>Side files through <paramref name="context"/> (resolved against the model's folder, inside the asset root).</summary>
    public static SideFiles FromContext(AssetLoadContext context) => new(name =>
    {
        try
        {
            return context.Exists(name) ? context.ReadAllBytes(name) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }, name => context.Exists(name) ? context.Resolve(name) : null);

    /// <summary>
    /// Side files from <paramref name="directory"/> on disk (a staged model's copies). A name that resolves outside it
    /// (<c>../</c>, an absolute path, another drive) isn't read, as <c>AssetLoadContext</c> keeps reads inside the asset
    /// root: a model file is untrusted input.
    /// </summary>
    public static SideFiles FromDisk(string directory) => new(name =>
    {
        try
        {
            var root = Path.GetFullPath(directory);
            var path = Path.GetFullPath(name, root);
            if (!IsInside(path, root)) return null;
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    });

    /// <summary>
    /// Whether <paramref name="fullPath"/> is <paramref name="folder"/> or inside it (both absolute): the rule
    /// <c>AssetLoadContext.IsInside</c> applies (forward slashes, case-insensitive on Windows and macOS).
    /// </summary>
    internal static bool IsInside(string fullPath, string folder)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var key = Key(fullPath);
        var dir = Key(folder).TrimEnd('/');
        return dir.Length > 0 && (key.Equals(dir, comparison) || key.StartsWith(dir + "/", comparison));

        static string Key(string path) => Path.DirectorySeparatorChar == '\\' ? path.Replace('\\', '/') : path;
    }

    /// <summary>A side file's bytes, or null (recorded in <see cref="Missing"/>).</summary>
    public byte[]? Read(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (_read(name) is { } bytes) return bytes;
        var unescaped = Uri.UnescapeDataString(name);
        if (unescaped != name && _read(unescaped) is { } found) return found;
        Missing.Add(name);
        return null;
    }
}
