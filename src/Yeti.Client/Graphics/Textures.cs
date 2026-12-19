using System.Numerics;
using Raylib_cs;
using Yeti.Assets;
using Yeti.Backend;
using RlTexture = Raylib_cs.Texture2D;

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
}

/// <summary>A texture asset: decoded pixels on a worker, then the GPU texture once finished on the main thread.</summary>
internal sealed class TextureAsset
{
    /// <summary>The decoded image (converted to <see cref="CpuFormat"/> on the worker) until it is uploaded.</summary>
    public Image Cpu;
    public TextureFormat CpuFormat;

    /// <summary>The device texture (M19 S4); null for a render-target asset, whose texture <see cref="RenderTargets"/> owns.</summary>
    public GpuTexture Handle;

    /// <summary>The raylib view of the texture for code that still draws with raylib (transitional, S11).</summary>
    public RlTexture Gpu;

    /// <summary>For a render-target asset: its settings (read on the worker) and its <see cref="RenderTargets"/> entry (0 once freed).</summary>
    public RenderTargetSettings? Target;
    public int RenderTarget;
}

/// <summary>Decodes image files on a worker and uploads them on the main thread.</summary>
/// <remarks>
/// Also loads render-target assets (<c>.rendertarget.data.json</c>, <see cref="RenderTargetSettings"/>) as textures
/// backed by a <see cref="RenderTargets"/> framebuffer, so every texture field can show them and scenes save them by path.
/// </remarks>
internal sealed class TextureLoader(Window window, Func<string, TextureFilter> filterFor, Func<RenderTargets?> targets, Microsoft.Extensions.Logging.ILogger log)
    : IAssetLoader<TextureAsset>
{
    public IReadOnlyList<string> Extensions { get; } =
        [".png", ".bmp", ".tga", ".jpg", ".jpeg", ".gif", ".qoi", ".hdr", ".psd", ".pic", ".ppm", ".pgm", ".json"];

    public TextureAsset LoadOnWorker(AssetLoadContext context)
    {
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
        var bytes = context.ReadAllBytes();
        var image = Raylib.LoadImageFromMemory(Path.GetExtension(context.Path).ToLowerInvariant(), bytes);
        if (!Raylib.IsImageValid(image))
        {
            if (image.Width != 0 || image.Height != 0) Raylib.UnloadImage(image);
            throw new InvalidDataException($"Could not decode the image '{context.Path}'.");
        }
        try
        {
            var format = GpuInterop.ToDeviceFormat(ref image); // RGBA8 (or float) on the worker: the device has no swizzles
            return new TextureAsset { Cpu = image, CpuFormat = format };
        }
        catch
        {
            Raylib.UnloadImage(image);
            throw;
        }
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
        var sampler = GpuInterop.WithFilter(new SamplerDesc(), filterFor(AssetServer.ToKey(context.Path)), 1);
        try
        {
            asset.Handle = GpuInterop.CreateTexture(asset.Cpu, asset.CpuFormat, sampler, context.Path);
        }
        finally
        {
            Raylib.UnloadImage(asset.Cpu);
            asset.Cpu = default;
        }
        asset.Gpu = GpuInterop.AsRaylib(asset.Handle);
        return true;
    }

    public void Unload(TextureAsset asset)
    {
        if (asset.Target != null)
        {
            if (targets() is { } owner) owner.FreeForAsset(asset); // the framebuffer owns the color texture
            return;
        }
        if (asset.Cpu.Width != 0 || asset.Cpu.Height != 0) Raylib.UnloadImage(asset.Cpu);
        GpuInterop.Destroy(asset.Handle); // deferred to the end of the frame: a hot reload's old texture may still be drawn
        asset.Cpu = default;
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
    private readonly List<RlTexture> _created = [default]; // procedural textures; index = -Id
    private readonly List<GpuTexture> _createdHandles = [default]; // their device textures (null for external entries)
    private readonly List<bool> _external = [false]; // created entries owned elsewhere (render target views)
    private int _createdCount;
    private GpuTexture _missingHandle;
    private RlTexture _missing;

    internal Textures(Window window, AssetServer assets)
    {
        _window = window;
        _assets = assets;
        assets.Register(new TextureLoader(window, key => _filters.TryGetValue(key, out var filter) ? filter : DefaultFilter, () => Targets, assets.Log));
    }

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
    /// Loads an image file (PNG, BMP, TGA, JPG, GIF, QOI, ...) as a texture now, or returns the handle of the same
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
        var native = GpuInterop.AsRaylib(handle);
        _created.Add(native);
        _createdHandles.Add(handle);
        _external.Add(false);
        _createdCount++;
        return new Texture(-(_created.Count - 1), native.Width, native.Height);
    }

    /// <summary>Registers a texture owned elsewhere (a render target's color buffer) and returns its (negative) id.</summary>
    internal int AddExternal(RlTexture native)
    {
        _created.Add(native);
        _createdHandles.Add(default);
        _external.Add(true);
        return -(_created.Count - 1);
    }

    /// <summary>Points an external entry at a new texture (after a render target resize), or clears it with <c>default</c>.</summary>
    internal void SetExternal(int id, RlTexture native)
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
        var native = Native(texture.Id);
        if (native.Id != 0) ApplyFilter(native, filter);
    }

    /// <summary>Whether <paramref name="texture"/> is valid and loaded.</summary>
    public bool IsLoaded(Texture texture) => Native(texture.Id).Id != 0;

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
        if (index <= 0 || index >= _created.Count || _created[index].Id == 0 || _external[index]) return;
        GpuInterop.Destroy(_createdHandles[index]);
        _created[index] = default;
        _createdHandles[index] = default;
        _createdCount--;
    }

    /// <summary>The backend texture if loaded or created; an empty one (id 0) otherwise.</summary>
    internal RlTexture Native(int id)
    {
        if (id > 0) return _assets.TryGet<TextureAsset>(id, out var asset) ? asset.Gpu : default;
        var index = -id;
        return index > 0 && index < _created.Count ? _created[index] : default;
    }

    /// <summary>
    /// What to draw for <paramref name="id"/>: the texture if loaded or created, the missing texture while it is
    /// loading or failed, and an empty one (id 0, draw nothing) for invalid or unloaded handles.
    /// </summary>
    internal RlTexture Resolve(int id)
    {
        var native = Native(id);
        if (native.Id != 0 || id <= 0) return native;
        return _assets.GetState(id) is LoadState.Loading or LoadState.Failed ? Missing() : default;
    }

    /// <summary>
    /// <see cref="Resolve"/> as a device texture and its size, for drawing on the device (M19 S6): the texture if loaded
    /// or created, the missing texture while it is loading or failed, default (draw nothing) otherwise.
    /// </summary>
    internal TextureView View(int id)
    {
        var native = Resolve(id);
        return native.Id == 0 ? default : new TextureView(GpuInterop.HandleOf(native.Id), native.Width, native.Height);
    }

    /// <summary>The asset server the textures are loaded through.</summary>
    internal AssetServer Assets => _assets;

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        _assets.UnloadAll<TextureAsset>();
        _ids.Clear();
        for (var i = 1; i < _created.Count; i++)
            if (_created[i].Id != 0 && !_external[i]) GpuInterop.Destroy(_createdHandles[i]);
        _created.Clear();
        _created.Add(default);
        _createdHandles.Clear();
        _createdHandles.Add(default);
        _external.Clear();
        _external.Add(false);
        _createdCount = 0;
        GpuInterop.Destroy(_missingHandle);
        _missingHandle = default;
        _missing = default;
    }

    /// <summary>Sets the filter of a texture the device knows by its raylib view (render-target colour buffers included).</summary>
    internal static void ApplyFilter(RlTexture texture, TextureFilter filter) => GpuInterop.SetFilter(GpuInterop.HandleOf(texture.Id), filter);

    /// <summary>The device texture behind a loaded or created texture; null while it isn't loaded.</summary>
    internal GpuTexture Handle(int id)
    {
        if (id > 0) return _assets.TryGet<TextureAsset>(id, out var asset) ? (asset.Handle.IsNull ? GpuInterop.HandleOf(asset.Gpu.Id) : asset.Handle) : default;
        var index = -id;
        if (index <= 0 || index >= _created.Count) return default;
        return _external[index] ? GpuInterop.HandleOf(_created[index].Id) : _createdHandles[index];
    }

    /// <summary>
    /// Makes sure a loaded or created texture has a full mip chain (raylib's <c>GenTextureMipmaps</c>), and returns its
    /// raylib view. A device texture's mip count is fixed when it is made, so a texture with one level is replaced by
    /// a copy with every level (the old one is destroyed after the frame, as a hot reload does); the copy keeps the
    /// texture's own sampling. Render-target textures are returned unchanged.
    /// </summary>
    internal RlTexture EnsureMipmaps(int id)
    {
        var handle = Handle(id);
        var native = Native(id);
        if (handle.IsNull || !GpuInterop.HasDevice) return native;
        var device = GpuInterop.Device;
        var desc = device.Describe(handle);
        if (desc.MipLevels > 1 || (desc.Usage & TextureUsage.RenderTarget) != 0) return native;
        var levels = GpuInterop.FullMipLevels(desc.Width, desc.Height);
        if (levels <= 1) return native;
        var copy = GpuInterop.Register(device.CreateTexture(desc with { MipLevels = levels, Usage = desc.Usage | TextureUsage.RenderTarget }));
        device.SetTextureSampler(copy, device.TextureSampler(handle)); // as raylib: new levels, the texture's own filter unchanged
        GpuInterop.Copy(new TextureCopy(handle, copy, new Backend.RectI(0, 0, desc.Width, desc.Height)));
        GpuInterop.GenerateMipmaps(copy);
        var replaced = GpuInterop.AsRaylib(copy);
        if (id > 0 && _assets.TryGet<TextureAsset>(id, out var asset))
        {
            asset.Handle = copy;
            asset.Gpu = replaced;
        }
        else
        {
            _createdHandles[-id] = copy;
            _created[-id] = replaced;
        }
        GpuInterop.Destroy(handle);
        return replaced;
    }

    /// <summary>The built-in missing texture: a 16x16 magenta and black checker of 8-pixel squares, made on first use.</summary>
    private RlTexture Missing()
    {
        if (_missing.Id != 0 || !_window.IsOpen) return _missing;
        Span<Color> pixels = stackalloc Color[16 * 16];
        var magenta = new Color(255, 0, 255);
        for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16; x++)
                pixels[y * 16 + x] = ((x >> 3) ^ (y >> 3)) == 0 ? magenta : Color.Black;
        _missingHandle = Upload(16, 16, pixels);
        _missing = GpuInterop.AsRaylib(_missingHandle);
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
