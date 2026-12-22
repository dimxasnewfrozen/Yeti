using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a texture managed by <see cref="Textures"/>. Copy it freely; <c>default</c> is invalid.
/// </summary>
/// <remarks>
/// <para>A loaded texture's handle wraps its <see cref="AssetServer"/> id, so a hot reload swaps the image in under the
/// same handle and scenes save it as its path. A texture made with <see cref="Textures.Create"/> has a negative
/// <see cref="Id"/>, has no path, and can't be saved in a scene.</para>
/// <para><see cref="Width"/> and <see cref="Height"/> are the size when the handle was made: correct for
/// <see cref="Textures.Load"/> and <see cref="Textures.Create"/>, but 0 for <see cref="Textures.LoadAsync"/> and
/// <see cref="FromAssetId"/> handles, and not updated by a hot reload. <see cref="Textures.Size"/> always reads the
/// current size.</para>
/// </remarks>
public readonly struct Texture : IEquatable<Texture>, IAssetHandle<Texture>
{
    internal Texture(int id, int width, int height)
    {
        Id = id;
        Width = width;
        Height = height;
    }

    /// <summary>
    /// The handle's id: positive for loaded textures (their <see cref="AssetServer"/> id), negative for textures made
    /// with <see cref="Textures.Create"/>, 0 for invalid. Ids are never reused.
    /// </summary>
    public int Id { get; }

    /// <summary>Width in pixels when the handle was made; 0 for handles from <see cref="Textures.LoadAsync"/> (see the remarks).</summary>
    public int Width { get; }

    /// <summary>Height in pixels when the handle was made; 0 for handles from <see cref="Textures.LoadAsync"/> (see the remarks).</summary>
    public int Height { get; }

    /// <summary>The size in pixels when the handle was made (see the remarks).</summary>
    public Vector2 Size => new(Width, Height);

    /// <summary>True if the handle came from <see cref="Textures"/> (it may not be loaded).</summary>
    public bool IsValid => Id != 0;

    /// <summary>The <see cref="AssetServer"/> id; 0 for invalid handles and for textures made with <see cref="Textures.Create"/>.</summary>
    public int AssetId => Id > 0 ? Id : 0;

    /// <summary>The asset type textures are registered under.</summary>
    public static Type AssetType => typeof(TextureAsset);

    /// <summary>A handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>. Its <see cref="Width"/> and <see cref="Height"/> are 0.</summary>
    public static Texture FromAssetId(int id) => new(id > 0 ? id : 0, 0, 0);

    /// <inheritdoc />
    public bool Equals(Texture other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Texture other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same texture.</summary>
    public static bool operator ==(Texture left, Texture right) => left.Equals(right);

    /// <summary>Whether two handles refer to different textures.</summary>
    public static bool operator !=(Texture left, Texture right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"Texture({Id}, {Width}x{Height})" : "Texture(invalid)";
}

/// <summary>How a texture is sampled when drawn larger or smaller than its pixels.</summary>
public enum TextureFilter
{
    /// <summary>Nearest pixel: crisp pixel art. The default.</summary>
    Point,

    /// <summary>Bilinear: smooth when scaled or rotated.</summary>
    Bilinear,

    /// <summary>
    /// Trilinear: bilinear within and between mip levels, with a full mip chain, generated on the GPU when an image
    /// file loads (a KTX2 file brings its own levels; <see cref="Textures.SetFilter"/> on a loaded texture adds them).
    /// For tiling photo textures in 3D: no shimmer in the distance, and the levels let
    /// <see cref="RenderQuality.Anisotropy"/> and <see cref="TemporalAntiAliasing.MipBias"/> reach the texture. Costs a third
    /// more memory. Render targets and fonts sample it as <see cref="Bilinear"/>.
    /// </summary>
    Trilinear,
}

/// <summary>A texture asset: decoded pixels on a worker, then the GPU texture once finished on the main thread.</summary>
internal sealed class TextureAsset
{
    /// <summary>The decoded image (RGBA8 or float, rows top-down) until it is uploaded.</summary>
    public ImageData? Cpu;

    /// <summary>The device texture; null for a render-target asset, whose texture <see cref="RenderTargets"/> owns.</summary>
    public GpuTexture Handle;

    /// <summary>The texture to draw and its size: <see cref="Handle"/>, or a render-target asset's colour texture.</summary>
    public TextureView Gpu;

    /// <summary>For a render-target asset: its settings (read on the worker) and its <see cref="RenderTargets"/> entry (0 once freed).</summary>
    public RenderTargetSettings? Target;
    public int RenderTarget;

    /// <summary>For a KTX2 file: the levels to upload, prepared on the worker, until they are uploaded.</summary>
    public TextureLevels? Levels;

    /// <summary>For a KTX2 file: its header, kept for streaming (which re-reads levels from the file).</summary>
    public Ktx2Header? Ktx;

    /// <summary>The mip of the file that is level 0 of <see cref="Handle"/> (0 unless streaming left the top levels out).</summary>
    public int TopLevel;
}

/// <summary>
/// Mip levels ready to upload: <paramref name="Format"/> is what the device creates, compressed when it
/// supports the file's format, else RGBA8 decoded on the worker by <see cref="Bcdec"/>.
/// </summary>
/// <param name="Format">The texture's device format.</param>
/// <param name="Width">The first level's width.</param>
/// <param name="Height">The first level's height.</param>
/// <param name="Data">Each level's bytes, largest first.</param>
/// <param name="Decoded">Whether the blocks were decoded on the CPU because the device lacks the file's format.</param>
internal sealed record TextureLevels(TextureFormat Format, int Width, int Height, byte[][] Data, bool Decoded);

/// <summary>Decodes image files on a worker and uploads them on the main thread.</summary>
/// <remarks>
/// Also loads render-target assets (<c>.rendertarget.data.json</c>, <see cref="RenderTargetSettings"/>) as textures
/// backed by a <see cref="RenderTargets"/> framebuffer, so every texture field can show them and scenes save them by path.
/// </remarks>
internal sealed class TextureLoader(Window window, Func<string, TextureFilter> filterFor, Func<RenderTargets?> targets, Microsoft.Extensions.Logging.ILogger log,
    IAssetImporters importers, Func<TextureStreaming?>? streaming = null) : IAssetLoader<TextureAsset>
{
    public IReadOnlyList<string> Extensions { get; } =
        [.. ImageFiles.Loadable, .. ImageFiles.Unsupported, ".json", ".ktx2"]; // the unsupported ones fail with a reason

    private static int _cpuDecodeWarned; // TextureFormat bits already logged: the CPU fallback is reported once per format

    /// <summary>
    /// The levels of a KTX2 file from <paramref name="firstLevel"/> on, as the attached device takes them: the file's
    /// blocks when it supports the format (<see cref="GpuInterop.SupportsFormat"/>), else RGBA8 decoded with
    /// <see cref="Bcdec"/>. Pure, for workers.
    /// </summary>
    internal static TextureLevels PrepareLevels(Ktx2Header header, ReadOnlySpan<byte> file, int firstLevel, Func<TextureFormat, bool> supports)
    {
        var data = new byte[header.Levels.Count - firstLevel][];
        for (var i = 0; i < data.Length; i++) data[i] = header.LevelData(file, firstLevel + i).ToArray();
        return PrepareLevels(header, data, firstLevel, supports);
    }

    /// <summary>
    /// <see cref="PrepareLevels(Ktx2Header, ReadOnlySpan{byte}, int, Func{TextureFormat, bool})"/> from levels already read
    /// (<paramref name="files"/>[i] is file level <paramref name="firstLevel"/> + i; kept as they are when not decoded): all
    /// the rest, or only the first few of them (texture streaming copies those the texture has on the GPU).
    /// </summary>
    internal static TextureLevels PrepareLevels(Ktx2Header header, byte[][] files, int firstLevel, Func<TextureFormat, bool> supports)
    {
        var count = files.Length;
        if (count == 0 || count > header.Levels.Count - firstLevel) throw new ArgumentException($"{count} levels from mip {firstLevel} of {header.Levels.Count}.", nameof(files));
        var data = new byte[count][];
        var decode = header.Format.IsBlockCompressed() && !supports(header.Format);
        for (var i = 0; i < count; i++)
        {
            var level = header.Levels[firstLevel + i];
            data[i] = decode ? Bcdec.DecodeLevel(header.Format, files[i], level.Width, level.Height) : files[i];
        }
        var top = header.Levels[firstLevel];
        return new TextureLevels(decode ? TextureFormat.Rgba8 : header.Format, top.Width, top.Height, data, decode);
    }

    private TextureAsset LoadKtx2(AssetLoadContext context)
    {
        var bytes = context.ReadAllBytes();
        var header = Ktx2Header.Parse(bytes, bytes.Length);
        // Streaming: only the smallest mips that fit its starting budget; the rest stream in later.
        var top = streaming?.Invoke()?.StartTop(header, GpuInterop.SupportsFormat, context.Path) ?? 0;
        var levels = PrepareLevels(header, bytes, top, GpuInterop.SupportsFormat);
        var bit = 1 << (int)header.Format;
        if (levels.Decoded && (Interlocked.Or(ref _cpuDecodeWarned, bit) & bit) == 0)
            log.LogWarning("This GPU can't sample {Format} textures: they are decoded on the CPU and use {Factor}x the memory ({Path} and any others)",
                header.Format, 64 / header.Format.BlockBytes(), context.Path);
        return new TextureAsset { Levels = levels, Ktx = header, TopLevel = top };
    }

    public TextureAsset LoadOnWorker(AssetLoadContext context)
    {
        if (Path.GetExtension(context.Path).Equals(".ktx2", StringComparison.OrdinalIgnoreCase)) return LoadKtx2(context);
        if (Path.GetExtension(context.Path).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            if (!RenderTargetSettings.IsAssetPath(context.Path))
                throw new NotSupportedException($"Only '{RenderTargetSettings.Suffix}' JSON files load as textures ({context.Path}).");
            var (data, _) = DataAssets.Parse(context.ReadAllBytes(), context.Path, typeof(RenderTargetSettings), log);
            var settings = (RenderTargetSettings)data;
            if (settings.Width is < 1 or > RenderTargetSettings.MaxSize || settings.Height is < 1 or > RenderTargetSettings.MaxSize)
                throw new InvalidDataException($"{context.Path}: a render target is 1..{RenderTargetSettings.MaxSize} pixels wide and high, not {settings.Width}x{settings.Height}.");
            return new TextureAsset { Target = settings };
        }
        if (ImageFiles.WhyUnsupported(context.Path) is { } why) throw new NotSupportedException($"Could not load '{context.Path}': {why}");
        var bytes = context.ReadAllBytes();
        // RGBA8 (or float) on the worker: the device has no swizzles.
        if (!importers.TryDecodeImage(bytes, Path.GetExtension(context.Path).ToLowerInvariant(), out var image, out var error))
            throw error != null && error.Contains("format", StringComparison.Ordinal)
                ? new NotSupportedException($"Could not decode the image '{context.Path}': {error}")
                : new InvalidDataException($"Could not decode the image '{context.Path}'{(error != null ? ": " + error : "")}.");
        return new TextureAsset { Cpu = image };
    }

    public bool FinishOnMainThread(TextureAsset asset, AssetLoadContext context)
    {
        if (asset.Target != null)
        {
            var owner = targets() ?? throw new InvalidOperationException($"'{context.Path}' is a render target, which needs the RenderTargets resource.");
            owner.CreateForAsset(asset, asset.Target, context.Path);
            return true;
        }
        if (!window.IsOpen)
            throw new InvalidOperationException("Textures need the window: load them in app.OnStartup or in a system, not while building the app.");
        if (asset.Levels is { } levels)
        {
            asset.Levels = null;
            // The filter is kept by the asset's key, which is the source's even when the file read is its import product.
            var filter = filterFor(AssetServer.ToKey(SourceOfProduct(context.Path)));
            asset.Handle = CreateFromLevels(levels, filter, context.Path);
            var header = asset.Ktx!;
            asset.Gpu = new TextureView(asset.Handle, header.Width, header.Height); // the file's size, whatever mips are resident
            if (header.Levels.Count > 1) streaming?.Invoke()?.Loaded(asset, context.Path, filter);
            return true;
        }
        var imageFilter = filterFor(AssetServer.ToKey(context.Path));
        var image = asset.Cpu ?? throw new InvalidOperationException($"'{context.Path}' has no decoded image.");
        asset.Cpu = null;
        var mipmapped = imageFilter == TextureFilter.Trilinear && image.Format == TextureFormat.Rgba8 && Math.Max(image.Width, image.Height) > 1;
        // With streaming, only the smallest mips (made on the CPU); the rest stream in later.
        asset.TopLevel = mipmapped ? streaming?.Invoke()?.StartTop(image.Width, image.Height, context.Path) ?? 0 : 0;
        if (asset.TopLevel > 0)
        {
            var (w, h) = TextureFormats.LevelSize(image.Width, image.Height, asset.TopLevel);
            var data = MipChain.Build(image, asset.TopLevel, MipChain.Levels(image.Width, image.Height) - asset.TopLevel);
            asset.Handle = CreateFromLevels(new TextureLevels(image.Format, w, h, data, false), TextureFilter.Trilinear, context.Path);
        }
        else asset.Handle = mipmapped ? CreateMipmapped(image, context.Path)
            : GpuInterop.CreateTexture(image, GpuInterop.WithFilter(new SamplerDesc(), imageFilter, 1), context.Path);
        asset.Gpu = new TextureView(asset.Handle, image.Width, image.Height);
        if (mipmapped) streaming?.Invoke()?.Loaded(asset, context.Path, imageFilter);
        return true;
    }

    /// <summary>
    /// The source an import product was made from, by the product naming rule <c>&lt;source&gt;.ktx2</c>
    /// (<c>rock.png.ktx2</c> → <c>rock.png</c>); a KTX2 file that is its own source is returned as it is.
    /// </summary>
    internal static string SourceOfProduct(string path)
    {
        if (!path.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase)) return path;
        var source = path[..^5];
        return Path.HasExtension(source) ? source : path;
    }

    /// <summary>
    /// Creates a texture from <paramref name="image"/> with a full mip chain generated on the GPU, sampled trilinear with
    /// the current anisotropy and mip bias (<see cref="TextureFilter.Trilinear"/>).
    /// </summary>
    internal static GpuTexture CreateMipmapped(ImageData image, string? name)
    {
        var device = GpuInterop.Device;
        var levels = TextureChecks.FullMipLevels(image.Width, image.Height);
        var usage = levels > 1 ? TextureUsage.Sampled | TextureUsage.RenderTarget : TextureUsage.Sampled; // the GPU writes the levels
        var texture = device.CreateTexture(new TextureDesc(image.Width, image.Height, image.Format, usage, levels, Name: name));
        device.SetTextureSampler(texture, GpuInterop.Anisotropic(GpuInterop.WithFilter(new SamplerDesc(), TextureFilter.Trilinear, levels)));
        GpuInterop.Upload(texture, new TextureRegion(0, 0, image.Width, image.Height), image.Pixels);
        if (levels > 1) GpuInterop.GenerateMipmaps(texture);
        return texture;
    }

    /// <summary>Creates a sampled texture holding every level of <paramref name="levels"/>, sampled with <paramref name="filter"/> (nearest mip, as raylib with mipmaps; linear with <see cref="TextureFilter.Trilinear"/>).</summary>
    internal static GpuTexture CreateFromLevels(TextureLevels levels, TextureFilter filter, string? name) =>
        CreateFromLevels(levels, GpuInterop.WithFilter(new SamplerDesc(), filter, levels.Data.Length), name);

    /// <summary>
    /// Creates a sampled texture holding every level of <paramref name="levels"/>, sampled with <paramref name="sampler"/>
    /// at the current anisotropy (<see cref="GpuInterop.Anisotropic"/>).
    /// </summary>
    internal static GpuTexture CreateFromLevels(TextureLevels levels, in SamplerDesc sampler, string? name)
    {
        var device = GpuInterop.Device;
        var count = levels.Data.Length;
        var texture = device.CreateTexture(new TextureDesc(levels.Width, levels.Height, levels.Format, TextureUsage.Sampled, count, Name: name));
        device.SetTextureSampler(texture, GpuInterop.Anisotropic(sampler));
        for (var i = 0; i < count; i++)
        {
            var (w, h) = TextureFormats.LevelSize(levels.Width, levels.Height, i);
            GpuInterop.Upload(texture, new TextureRegion(0, 0, w, h, i), levels.Data[i]);
        }
        return texture;
    }

    public void Unload(TextureAsset asset)
    {
        if (asset.Target != null)
        {
            if (targets() is { } owner) owner.FreeForAsset(asset); // the framebuffer owns the color texture
            return;
        }
        // The handle is invalid at once (the GL texture is deleted at the end of the frame). Draws still batched with it
        // this frame (a 2D batch, ImGui) bind the device's white texture instead.
        GpuInterop.Destroy(asset.Handle);
        asset.Cpu = null;
        asset.Handle = default;
        asset.Gpu = default;
    }
}

/// <summary>
/// Loads textures through the app's <see cref="AssetServer"/> and owns procedurally created ones. A resource added
/// by <see cref="Client.ClientPlugin"/>. Everything still loaded is freed at shutdown.
/// </summary>
/// <remarks>
/// <para><b>Paths</b> resolve against <see cref="AssetServer.Root"/>; <see cref="Load"/> and <see cref="LoadAsync"/>
/// share one cache with the server. Each load adds a reference; <see cref="Release"/> drops one.</para>
/// <para><b>Missing texture.</b> A texture that is still loading or failed to load draws as a magenta and black
/// checker, so nothing is silently invisible. Unloaded and invalid handles draw nothing.</para>
/// <para><b>Hot reload.</b> With the server's hot reload on, saving an image swaps the new pixels in under the same
/// handle; sprites, tile layers and materials pick it up on their next draw.</para>
/// <para>Textures live on the GPU: <see cref="Load"/> and <see cref="Create"/> need the window, so call them in
/// <c>app.OnStartup</c> callbacks or in systems, not while building the app. Call from the main thread.</para>
/// </remarks>
public sealed class Textures
{
    private readonly Window _window;
    private readonly AssetServer _assets;
    private readonly HashSet<int> _ids = [];
    private readonly Dictionary<string, TextureFilter> _filters = new(AssetServer.PathComparer); // non-default, by path key
    private readonly List<TextureView> _created = [default]; // procedural textures and render-target views; index = -Id
    private readonly List<bool> _external = [false]; // created entries owned elsewhere (render target views)
    private int _createdCount;
    private TextureView _missing;

    internal Textures(Window window, AssetServer assets)
    {
        _window = window;
        _assets = assets;
        assets.Register(new TextureLoader(window, key => _filters.TryGetValue(key, out var filter) ? filter : DefaultFilter, () => Targets, assets.Log,
            GpuInterop.Importers, () => Streaming));
    }

    /// <summary>Texture streaming, which KTX2 textures load into when it is on; set by the client plugin.</summary>
    internal TextureStreaming? Streaming { get; set; }

    /// <summary>The render targets that render-target texture assets live in; set by <see cref="RenderTargets"/>.</summary>
    internal RenderTargets? Targets { get; set; }

    /// <summary>
    /// The filter loaded textures start with, unless <see cref="SetFilter"/> chose one for that file:
    /// <see cref="TextureFilter.Point"/> by default (crisp pixel art); <see cref="TextureFilter.Bilinear"/> suits
    /// smooth, scaled art. Applies to textures loaded (or reloaded) after it is set. Created textures start Point.
    /// </summary>
    public TextureFilter DefaultFilter { get; set; } = TextureFilter.Point;

    /// <summary>The number of textures currently loaded, including created ones.</summary>
    public int Count
    {
        get
        {
            var n = _createdCount;
            foreach (var id in _ids)
                if (_assets.GetState(id) == LoadState.Loaded) n++;
            return n;
        }
    }

    /// <summary>
    /// Loads an image file (PNG, BMP, GIF or QOI) as a texture now, or returns the handle of the same
    /// file if it is already loaded. Adds a reference. Relative paths resolve against <see cref="AssetServer.Root"/>.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be decoded.</exception>
    /// <exception cref="NotSupportedException">The file isn't an image format raylib reads.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Texture Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        EnsureWindow();
        var id = _assets.LoadNow<TextureAsset>(path);
        _ids.Add(id);
        _assets.TryGet<TextureAsset>(id, out var asset);
        return new Texture(id, asset?.Gpu.Width ?? 0, asset?.Gpu.Height ?? 0);
    }

    /// <summary>
    /// Starts loading an image file in the background and returns its handle at once. Adds a reference. Until it is
    /// <see cref="LoadState.Loaded"/> it draws as the missing texture, and the handle's <see cref="Texture.Width"/>
    /// and <see cref="Texture.Height"/> stay 0; use <see cref="Size"/>.
    /// </summary>
    public Texture LoadAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var id = _assets.Load<TextureAsset>(path);
        _ids.Add(id);
        return _assets.TryGet<TextureAsset>(id, out var asset) ? new Texture(id, asset.Gpu.Width, asset.Gpu.Height) : new Texture(id, 0, 0);
    }

    /// <summary>The texture's load state. Created textures are <see cref="LoadState.Loaded"/> until unloaded.</summary>
    public LoadState GetState(Texture texture) =>
        texture.Id < 0 ? (IsLoaded(texture) ? LoadState.Loaded : LoadState.NotLoaded) : _assets.GetState(texture.Id);

    /// <summary>The current size in pixels; zero while it isn't loaded.</summary>
    public Vector2 Size(Texture texture)
    {
        var native = Native(texture.Id);
        return new Vector2(native.Width, native.Height);
    }

    /// <summary>
    /// Creates a texture from pixels, row by row from the top-left, for procedurally generated art. It isn't an asset:
    /// it has no path, can't be saved in a scene, and stays loaded until <see cref="Unload"/> or shutdown.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The size is not positive.</exception>
    /// <exception cref="ArgumentException"><paramref name="pixels"/> doesn't hold exactly <c>width * height</c> colors.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Texture Create(int width, int height, ReadOnlySpan<Color> pixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (pixels.Length != width * height)
            throw new ArgumentException($"Expected {width * height} pixels for {width}x{height}, got {pixels.Length}.", nameof(pixels));
        EnsureWindow();
        var handle = Upload(width, height, pixels);
        _created.Add(new TextureView(handle, width, height));
        _external.Add(false);
        _createdCount++;
        return new Texture(-(_created.Count - 1), width, height);
    }

    /// <summary>Registers a texture owned elsewhere (a render target's color buffer) and returns its (negative) id.</summary>
    internal int AddExternal(TextureView native)
    {
        _created.Add(native);
        _external.Add(true);
        return -(_created.Count - 1);
    }

    /// <summary>Points an external entry at a new texture (after a render target resize), or clears it with <c>default</c>.</summary>
    internal void SetExternal(int id, TextureView native)
    {
        var index = -id;
        if (index > 0 && index < _created.Count && _external[index]) _created[index] = native;
    }

    /// <summary>
    /// Sets how <paramref name="texture"/> is sampled. Loaded textures start with <see cref="DefaultFilter"/>. For a
    /// loaded texture the setting is kept for later reloads, and applies once an async load finishes.
    /// </summary>
    public void SetFilter(Texture texture, TextureFilter filter)
    {
        if (texture.Id > 0 && _assets.GetPath(texture.Id) is { } key)
        {
            _filters[key] = filter;
        }
        var native = filter == TextureFilter.Trilinear ? EnsureMipmaps(texture.Id) : Native(texture.Id);
        if (native.IsValid) GpuInterop.SetFilter(native.Handle, filter);
    }

    /// <summary>
    /// Gives every loaded texture file's sampler, and every <see cref="GpuInterop.DetailTextures"/> one, the current
    /// <see cref="GpuInterop.Anisotropy"/> and <see cref="GpuInterop.MipBias"/> where it is eligible (mipmapped, linear,
    /// tiling: <see cref="GpuInterop.AnisotropyEligible"/>); the <see cref="AnisotropySystem"/> calls it when
    /// <see cref="RenderQuality.Anisotropy"/> or the bias changes. Returns how many samplers changed.
    /// </summary>
    internal int ApplyAnisotropy()
    {
        if (!GpuInterop.HasDevice) return 0;
        var device = GpuInterop.Device;
        var changed = 0;
        foreach (var id in _ids)
        {
            if (!_assets.TryGet<TextureAsset>(id, out var asset) || asset.Handle.IsNull || asset.Target != null) continue;
            var current = device.TextureSampler(asset.Handle);
            var wanted = GpuInterop.Anisotropic(current);
            if (wanted == current) continue;
            device.SetTextureSampler(asset.Handle, wanted);
            changed++;
        }
        foreach (var texture in GpuInterop.DetailTextures)
        {
            var current = device.TextureSampler(texture);
            var wanted = GpuInterop.Anisotropic(current);
            if (wanted == current) continue;
            device.SetTextureSampler(texture, wanted);
            changed++;
        }
        return changed;
    }

    /// <summary>Whether <paramref name="texture"/> is valid and loaded.</summary>
    public bool IsLoaded(Texture texture) => Native(texture.Id).IsValid;

    /// <summary>Drops a reference added by <see cref="Load"/> or <see cref="LoadAsync"/>; the texture is unloaded when none are left. Created textures are unloaded at once.</summary>
    public void Release(Texture texture)
    {
        if (texture.Id > 0) _assets.Release(texture.Id);
        else if (texture.Id < 0) Unload(texture);
    }

    /// <summary>
    /// Frees the texture's GPU memory now, whatever its references. Its handles become unloaded and draw nothing until
    /// it is loaded again. Unloading twice is harmless. Prefer <see cref="Release"/> when the texture may be shared.
    /// A <see cref="RenderTarget"/>'s texture is ignored here; release the target with <see cref="RenderTargets.Release"/>.
    /// </summary>
    public void Unload(Texture texture)
    {
        if (texture.Id > 0)
        {
            if (_assets.GetPath(texture.Id) == null) return;
            while (_assets.GetRefCount(texture.Id) > 0) _assets.Release(texture.Id);
            _assets.Unpin(texture.Id);
            return;
        }
        var index = -texture.Id;
        if (index <= 0 || index >= _created.Count || !_created[index].IsValid || _external[index]) return;
        GpuInterop.Destroy(_created[index].Handle);
        _created[index] = default;
        _createdCount--;
    }

    /// <summary>The device texture and its size if loaded or created; an empty one otherwise.</summary>
    internal TextureView Native(int id)
    {
        if (id > 0) return _assets.TryGet<TextureAsset>(id, out var asset) ? asset.Gpu : default;
        var index = -id;
        return index > 0 && index < _created.Count ? _created[index] : default;
    }

    /// <summary>
    /// What to draw for <paramref name="id"/>: the texture if loaded or created, the missing texture while it is
    /// loading or failed, and an empty one (id 0, draw nothing) for invalid or unloaded handles.
    /// </summary>
    internal TextureView Resolve(int id)
    {
        var native = Native(id);
        if (native.IsValid || id <= 0) return native;
        return _assets.GetState(id) is LoadState.Loading or LoadState.Failed ? Missing() : default;
    }

    /// <summary>
    /// <see cref="Resolve"/>, for drawing on the device: the texture if loaded or created, the missing texture
    /// while it is loading or failed, default (draw nothing) otherwise.
    /// </summary>
    internal TextureView View(int id) => Resolve(id);

    /// <summary>The asset server the textures are loaded through.</summary>
    internal AssetServer Assets => _assets;

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        _assets.UnloadAll<TextureAsset>();
        _ids.Clear();
        for (var i = 1; i < _created.Count; i++)
            if (_created[i].IsValid && !_external[i]) GpuInterop.Destroy(_created[i].Handle);
        _created.Clear();
        _created.Add(default);
        _external.Clear();
        _external.Add(false);
        _createdCount = 0;
        GpuInterop.Destroy(_missing.Handle);
        _missing = default;
    }

    /// <summary>The device texture behind a loaded or created texture; null while it isn't loaded.</summary>
    internal GpuTexture Handle(int id) => Native(id).Handle;

    /// <summary>
    /// Makes sure a loaded or created texture has a full mip chain (raylib's <c>GenTextureMipmaps</c>), and returns its
    /// raylib view. A device texture's mip count is fixed when it is made, so a texture with one level is replaced by
    /// a copy with every level (the old one is destroyed after the frame, as a hot reload does); the copy keeps the
    /// texture's own sampling. Render-target textures are returned unchanged.
    /// </summary>
    internal TextureView EnsureMipmaps(int id)
    {
        var native = Native(id);
        var handle = native.Handle;
        if (handle.IsNull || !GpuInterop.HasDevice) return native;
        var device = GpuInterop.Device;
        var desc = device.Describe(handle);
        // Compressed textures bring their mips from the file and can't be copied or mipmapped on the GPU.
        if (desc.MipLevels > 1 || (desc.Usage & TextureUsage.RenderTarget) != 0 || desc.Format.IsBlockCompressed()) return native;
        var levels = TextureChecks.FullMipLevels(desc.Width, desc.Height);
        if (levels <= 1) return native;
        var copy = device.CreateTexture(desc with { MipLevels = levels, Usage = desc.Usage | TextureUsage.RenderTarget });
        device.SetTextureSampler(copy, device.TextureSampler(handle)); // as raylib: new levels, the texture's own filter unchanged
        GpuInterop.Copy(new TextureCopy(handle, copy, new Backend.RectI(0, 0, desc.Width, desc.Height)));
        GpuInterop.GenerateMipmaps(copy);
        var replaced = new TextureView(copy, desc.Width, desc.Height);
        if (id > 0 && _assets.TryGet<TextureAsset>(id, out var asset))
        {
            asset.Handle = copy;
            asset.Gpu = replaced;
            if (desc.Format == TextureFormat.Rgba8 && asset.Ktx == null && _assets.GetPath(id) is { } key) Streaming?.Loaded(asset, _assets.ResolvePath(key), TextureFilter.Trilinear); // it has mips to stream now
        }
        else _created[-id] = replaced;
        GpuInterop.Destroy(handle);
        return replaced;
    }

    /// <summary>The built-in missing texture: a 16x16 magenta and black checker of 8-pixel squares, made on first use.</summary>
    private TextureView Missing()
    {
        if (_missing.IsValid || !_window.IsOpen || !GpuInterop.HasDevice) return _missing;
        Span<Color> pixels = stackalloc Color[16 * 16];
        var magenta = new Color(255, 0, 255);
        for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16; x++)
                pixels[y * 16 + x] = ((x >> 3) ^ (y >> 3)) == 0 ? magenta : Color.Black;
        _missing = new TextureView(Upload(16, 16, pixels), 16, 16);
        return _missing;
    }

    /// <summary>A new RGBA8 device texture from colours (Yeti.Color is 4 bytes R, G, B, A), sampled like raylib's default (nearest, repeat).</summary>
    private static GpuTexture Upload(int width, int height, ReadOnlySpan<Color> pixels) =>
        GpuInterop.CreateTexture(width, height, TextureFormat.Rgba8, System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels), new SamplerDesc(Filter.Nearest, Filter.Nearest));

    private void EnsureWindow()
    {
        if (!_window.IsOpen)
            throw new InvalidOperationException("Textures need the window: load them in app.OnStartup or in a system, not while building the app.");
    }
}
