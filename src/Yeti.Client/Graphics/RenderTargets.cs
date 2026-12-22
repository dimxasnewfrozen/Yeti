using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A handle to an off-screen image that cameras can draw into, made by <see cref="RenderTargets.Create"/> or loaded from
/// a render-target asset with <see cref="RenderTargets.Load"/>. Copy it freely; <c>default</c> is invalid.
/// </summary>
/// <remarks>
/// <para>Set it as a camera's <see cref="Camera2D.Target"/> or <see cref="Camera3D.Target"/> to draw that camera into
/// the image instead of the window (a minimap, a mirror, a security-camera screen). Then show it anywhere a
/// <see cref="Graphics.Texture"/> goes: a <see cref="Sprite"/>, a <see cref="Material.Texture"/>, a UI image or
/// <see cref="DrawList.Texture(Graphics.Texture, Rect, Color)"/>, through <see cref="Texture"/> or the implicit
/// conversion.</para>
/// <para><b>Assets.</b> A <c>.rendertarget.data.json</c> file (<see cref="RenderTargetSettings"/>: size and filter) is
/// a render target that scenes can save: a camera's <c>Target</c> and any texture field (material, sprite, UI image)
/// holding it save as the file's path, and loading the scene creates the target. That is how a security-camera screen is
/// authored in the editor: drop the file on the camera's Target and on the screen's material texture. Editing the file
/// hot-reloads the target at its new size. Targets from <see cref="RenderTargets.Create"/> have no path and save as
/// none.</para>
/// </remarks>
public readonly struct RenderTarget : IEquatable<RenderTarget>, Yeti.Assets.IAssetHandle<RenderTarget>
{
    private readonly int _textureId;

    internal RenderTarget(int id, int textureId, int width, int height)
    {
        Id = id;
        _textureId = textureId;
        Width = width;
        Height = height;
    }

    /// <summary>
    /// The target's id: positive for targets from <see cref="RenderTargets.Create"/>, negative (minus the asset id) for
    /// targets loaded from an asset, 0 for invalid.
    /// </summary>
    public int Id { get; }

    /// <summary>The width in pixels when the handle was made; <see cref="RenderTargets.Size"/> reads the current size.</summary>
    public int Width { get; }

    /// <summary>The height in pixels when the handle was made; <see cref="RenderTargets.Size"/> reads the current size.</summary>
    public int Height { get; }

    /// <summary>Whether this handle refers to a target (it may have been released since).</summary>
    public bool IsValid => Id != 0;

    /// <summary>
    /// The target's image as a texture, for sprites, materials, UI images and <see cref="Draw"/>. It stays valid across
    /// <see cref="RenderTargets.Resize"/> (drawing always uses the current image) and draws nothing once the target is
    /// released.
    /// </summary>
    /// <remarks>
    /// Handles are values, so this texture's <see cref="Graphics.Texture.Width"/> and <see cref="Graphics.Texture.Height"/>
    /// are the size when this handle was made, like <see cref="Width"/> and <see cref="Height"/>. After a resize, read
    /// the current size with <see cref="RenderTargets.Size"/>, or get a texture handle that carries it from
    /// <see cref="RenderTargets.CurrentTexture"/>.
    /// </remarks>
    public Texture Texture => new(_textureId, Width, Height);

    /// <summary>The target's image as a texture (<see cref="Texture"/>).</summary>
    public static implicit operator Texture(RenderTarget target) => target.Texture;

    /// <summary>The <see cref="Yeti.Assets.AssetServer"/> id of a target loaded from an asset; 0 for created targets and invalid handles.</summary>
    public int AssetId => Id < 0 ? -Id : 0;

    /// <summary>The asset type render-target assets load as (they are textures with a framebuffer).</summary>
    public static Type AssetType => typeof(TextureAsset);

    /// <summary>A handle for the render-target asset with <see cref="Yeti.Assets.AssetServer"/> id <paramref name="id"/>. Its <see cref="Width"/> and <see cref="Height"/> are 0.</summary>
    public static RenderTarget FromAssetId(int id) => id > 0 ? new RenderTarget(-id, id, 0, 0) : default;

    /// <inheritdoc />
    public bool Equals(RenderTarget other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is RenderTarget other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same target.</summary>
    public static bool operator ==(RenderTarget left, RenderTarget right) => left.Equals(right);

    /// <summary>Whether two handles refer to different targets.</summary>
    public static bool operator !=(RenderTarget left, RenderTarget right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"RenderTarget({Id}, {Width}x{Height})" : "RenderTarget(invalid)";
}

/// <summary>
/// Creates, resizes and releases <see cref="RenderTarget"/>s. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para>A target is a color image (8 bits per channel) with its own depth buffer, so 3D cameras depth-test inside it.
/// Cameras that draw into a target render before the cameras that draw to the window, so the window cameras see this
/// frame's image. A target that no camera draws into keeps its last image.</para>
/// <para>Targets live on the GPU: create them in <c>app.OnStartup</c> callbacks or in systems, from the main thread.
/// Every target still alive is freed at shutdown.</para>
/// </remarks>
public sealed class RenderTargets
{
    private readonly Window _window;
    private readonly Textures _textures;
    private readonly List<Entry> _entries = [default]; // index = Id
    private int _count;

    private struct Entry
    {
        public DeviceTarget Native;
        public int TextureId;
        public TextureFilter Filter;
        public TextureAsset? Asset; // set for targets loaded from a .rendertarget.data.json asset
    }

    internal RenderTargets(Window window, Textures textures)
    {
        _window = window;
        _textures = textures;
        textures.Targets = this;
        IsWindowOpen = () => _window.IsOpen;
    }

    // The GPU side, replaceable so the bookkeeping can be tested without a window.
    internal Func<int, int, TextureFilter, DeviceTarget> AllocateNative = Allocate;
    internal Action<DeviceTarget> FreeNative = static native => GpuInterop.Destroy(native);
    internal Func<bool> IsWindowOpen;

    /// <summary>The number of live targets.</summary>
    public int Count => _count;

    /// <summary>Creates a target of <paramref name="width"/> x <paramref name="height"/> pixels, cleared to transparent black.</summary>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="filter">How its texture is sampled when drawn scaled; bilinear by default.</param>
    /// <exception cref="ArgumentOutOfRangeException">The size is not positive.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet, or the GPU refused the target.</exception>
    public RenderTarget Create(int width, int height, TextureFilter filter = TextureFilter.Bilinear)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!IsWindowOpen())
            throw new InvalidOperationException("Render targets need the window: create them in app.OnStartup or in a system, not while building the app.");
        var native = AllocateNative(width, height, filter);
        var textureId = _textures.AddExternal(native.Texture);
        _entries.Add(new Entry { Native = native, TextureId = textureId, Filter = filter });
        _count++;
        return new RenderTarget(_entries.Count - 1, textureId, width, height);
    }

    /// <summary>
    /// Loads a render-target asset (a <c>.rendertarget.data.json</c> file holding <see cref="RenderTargetSettings"/>) now,
    /// or returns the handle of the same file if it is loaded. Adds a reference; <see cref="Release"/> drops it. Scenes
    /// save the handle as the file's path.
    /// </summary>
    /// <exception cref="ArgumentException">The path doesn't end in <c>.rendertarget.data.json</c>.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't valid render-target settings.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet, or the GPU refused the target.</exception>
    public RenderTarget Load(string path)
    {
        CheckAssetPath(path);
        if (!IsWindowOpen())
            throw new InvalidOperationException("Render targets need the window: load them in app.OnStartup or in a system, not while building the app.");
        return RenderTarget.FromAssetId(_textures.Assets.LoadNow<TextureAsset>(path));
    }

    /// <summary>Starts loading a render-target asset (see <see cref="Load"/>) and returns its handle at once. Cameras skip it until it is loaded.</summary>
    /// <exception cref="ArgumentException">The path doesn't end in <c>.rendertarget.data.json</c>.</exception>
    public RenderTarget LoadAsync(string path)
    {
        CheckAssetPath(path);
        return RenderTarget.FromAssetId(_textures.Assets.Load<TextureAsset>(path));
    }

    /// <summary>A loaded target's load state; created targets are <see cref="Yeti.Assets.LoadState.Loaded"/> until released.</summary>
    public Yeti.Assets.LoadState GetState(RenderTarget target) =>
        target.Id < 0 ? _textures.Assets.GetState(-target.Id)
        : IsLoaded(target) ? Yeti.Assets.LoadState.Loaded : Yeti.Assets.LoadState.NotLoaded;

    private static void CheckAssetPath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!RenderTargetSettings.IsAssetPath(path))
            throw new ArgumentException($"A render-target asset is a '{RenderTargetSettings.Suffix}' file; got '{path}'.", nameof(path));
    }

    /// <summary>Creates the framebuffer of a render-target asset (its loader, main thread). Returns the entry index.</summary>
    internal int CreateForAsset(TextureAsset asset, RenderTargetSettings settings, string path)
    {
        if (!IsWindowOpen())
            throw new InvalidOperationException($"Render targets need the window: '{path}' can't load before the app starts.");
        var native = AllocateNative(settings.Width, settings.Height, settings.Filter);
        _entries.Add(new Entry { Native = native, Filter = settings.Filter, Asset = asset });
        _count++;
        asset.Gpu = native.Texture;
        asset.RenderTarget = _entries.Count - 1;
        return asset.RenderTarget;
    }

    /// <summary>Frees a render-target asset's framebuffer (its loader's unload). Harmless if already freed.</summary>
    internal void FreeForAsset(TextureAsset asset)
    {
        var index = asset.RenderTarget;
        if (index > 0 && index < _entries.Count && ReferenceEquals(_entries[index].Asset, asset) && _entries[index].Native.IsValid)
        {
            FreeNative(_entries[index].Native);
            _entries[index] = default;
            _count--;
        }
        asset.Gpu = default;
        asset.RenderTarget = 0;
    }

    /// <summary>
    /// Changes the target's size, keeping its handle and texture handle. The image is cleared. Does nothing for a
    /// released target or an unchanged size.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The size is not positive.</exception>
    public void Resize(RenderTarget target, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!TryGetEntry(target.Id, out var index)) return;
        var entry = _entries[index];
        if (entry.Native.Width == width && entry.Native.Height == height) return;
        FreeNative(entry.Native);
        entry.Native = AllocateNative(width, height, entry.Filter);
        _entries[index] = entry;
        if (entry.Asset != null) entry.Asset.Gpu = entry.Native.Texture;
        else _textures.SetExternal(entry.TextureId, entry.Native.Texture);
    }

    /// <summary>
    /// Frees a created target now; its handles (and its texture handle) draw nothing afterwards. For a target loaded
    /// from an asset, drops one reference instead: the target is freed when none are left. Releasing a created target
    /// twice is harmless.
    /// </summary>
    public void Release(RenderTarget target)
    {
        if (target.Id < 0)
        {
            _textures.Assets.Release(-target.Id);
            return;
        }
        if (!TryGetEntry(target.Id, out var index)) return;
        var entry = _entries[index];
        FreeNative(entry.Native);
        _textures.SetExternal(entry.TextureId, default);
        _entries[index] = default;
        _count--;
    }

    /// <summary>Whether <paramref name="target"/> is valid and not released.</summary>
    public bool IsLoaded(RenderTarget target) => TryGetEntry(target.Id, out _);

    /// <summary>The current size in pixels; zero once released.</summary>
    public Vector2 Size(RenderTarget target) =>
        TryGetEntry(target.Id, out var index) ? new Vector2(_entries[index].Native.Width, _entries[index].Native.Height) : Vector2.Zero;

    /// <summary>
    /// The target's image as a texture handle carrying its current size (unlike <see cref="RenderTarget.Texture"/>, which
    /// keeps the size the handle was made with); invalid once released.
    /// </summary>
    public Texture CurrentTexture(RenderTarget target)
    {
        if (!TryGetEntry(target.Id, out var index)) return default;
        var entry = _entries[index];
        return new Texture(target.Id < 0 ? -target.Id : entry.TextureId, entry.Native.Width, entry.Native.Height);
    }

    /// <summary>The device textures of a live target.</summary>
    internal bool TryGet(int id, out DeviceTarget native)
    {
        if (TryGetEntry(id, out var index))
        {
            native = _entries[index].Native;
            return true;
        }
        native = default;
        return false;
    }

    /// <summary>The current pixel size of a live target, for camera views; false if released or invalid.</summary>
    internal bool TrySize(int id, out int width, out int height)
    {
        if (TryGetEntry(id, out var index))
        {
            width = _entries[index].Native.Width;
            height = _entries[index].Native.Height;
            return true;
        }
        width = height = 0;
        return false;
    }

    private bool TryGetEntry(int id, out int index)
    {
        index = id;
        if (id < 0)
            index = _textures.Assets.TryGet<TextureAsset>(-id, out var asset) ? asset.RenderTarget : 0; // a loaded asset's target
        return index > 0 && index < _entries.Count && _entries[index].Native.IsValid;
    }

    private static DeviceTarget Allocate(int width, int height, TextureFilter filter)
    {
        // raylib's LoadRenderTexture (RGBA8 colour, depth) on the device, filtered as asked and clamped.
        var sampler = GpuInterop.WithFilter(new SamplerDesc(WrapU: WrapMode.Clamp, WrapV: WrapMode.Clamp), filter, 1);
        var native = GpuInterop.CreateTarget(width, height, TextureFormat.Rgba8, TextureFormat.Depth24, sampler, name: "render target");
        if (native.Color.IsNull) throw new InvalidOperationException($"Could not create a {width}x{height} render target.");
        // Start transparent black rather than whatever the driver hands out (M19 S8: an upload of zeros, at load time or
        // on the frame's command list; the depth needs nothing, since the first camera drawing on it clears it).
        ClearToTransparent(native.Color, width, height);
        return native;
    }

    /// <summary>Fills an RGBA8 texture with transparent black, in strips of rows so the zero buffer stays small.</summary>
    private static void ClearToTransparent(GpuTexture color, int width, int height)
    {
        var rows = Math.Max(1, Math.Min(height, (1 << 20) / (width * 4)));
        var zeros = new byte[width * 4 * rows];
        for (var y = 0; y < height; y += rows)
        {
            var h = Math.Min(rows, height - y);
            GpuInterop.Upload(color, new TextureRegion(0, y, width, h), zeros.AsSpan(0, width * 4 * h));
        }
    }

    /// <summary>Frees every target. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        for (var i = 1; i < _entries.Count; i++)
        {
            if (!_entries[i].Native.IsValid) continue;
            FreeNative(_entries[i].Native);
            if (_entries[i].Asset is { } asset)
            {
                asset.Gpu = default; // its loader's unload then frees nothing
                asset.RenderTarget = 0;
            }
            else _textures.SetExternal(_entries[i].TextureId, default);
        }
        _entries.Clear();
        _entries.Add(default);
        _count = 0;
    }
}

/// <summary>
/// A render-target asset: a <c>.rendertarget.data.json</c> data asset with the target's size and filter, loaded as a
/// <see cref="RenderTarget"/> by <see cref="RenderTargets.Load"/> or by a scene that references it (see
/// <see cref="RenderTarget"/>). Edit it in the editor like any data asset; saving it re-creates the target at the new size.
/// </summary>
[Yeti.Assets.DataAsset, Yeti.Scenes.SceneName("yeti.render-target")]
public sealed class RenderTargetSettings
{
    /// <summary>The file suffix of render-target assets: <c>.rendertarget.data.json</c>.</summary>
    public const string Suffix = ".rendertarget.data.json";

    /// <summary>The largest width or height an asset may ask for: 16384.</summary>
    public const int MaxSize = 16384;

    /// <summary>Width in pixels, 1..<see cref="MaxSize"/>. Default 256.</summary>
    public int Width = 256;

    /// <summary>Height in pixels, 1..<see cref="MaxSize"/>. Default 256.</summary>
    public int Height = 256;

    /// <summary>How the image is sampled when drawn scaled. Default <see cref="TextureFilter.Bilinear"/>.</summary>
    public TextureFilter Filter = TextureFilter.Bilinear;

    /// <summary>Whether <paramref name="path"/> names a render-target asset (ends in <see cref="Suffix"/>, ignoring case).</summary>
    public static bool IsAssetPath(string path) => path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Where a camera draws: the window, or an off-screen framebuffer. Off-screen images are rendered upside down
/// (the projection's Y is flipped), so their row 0 is the top like any loaded image, and they draw upright as plain
/// textures. That flip reverses triangle winding, so off-screen 2D drawing runs without face culling and 3D drawing
/// culls front faces (see <see cref="Renderer3D"/>).
/// </summary>
/// <remarks>
/// M23 A6b (D-077 A6 answer 1): on a device whose window is top row first (<see cref="GpuConventions.WindowFlipY"/>, the
/// native Vulkan backend) the window is drawn the same way (<see cref="FlipY"/>): projection flipped, rectangles counted
/// from its top row, so the back buffer is presented without a flip.
/// </remarks>
/// <remarks>
/// <para>Logical sizes are the camera's pixel space (the window's screen size); <see cref="Scale"/> maps them to
/// framebuffer pixels (high DPI).</para>
/// <para>M19 S8: a surface names its device target explicitly (<see cref="Pass"/>: the swapchain, or the colour and
/// depth textures of an off-screen target), so device passes never ask the backend which framebuffer is bound. It may
/// also carry a <see cref="Clear"/> that the first pass drawn on it applies as its load operation.</para>
/// </remarks>
internal readonly struct RenderSurface
{
    /// <summary>True for a framebuffer (flipped), false for the window.</summary>
    public readonly bool Offscreen;

    /// <summary>
    /// Whether drawing on this surface flips Y (row 0 at the image's top): every off-screen surface, and the window where
    /// the device draws it like one (<see cref="GpuConventions.WindowFlipY"/>, M23 A6b).
    /// </summary>
    public readonly bool FlipY;

    /// <summary>Framebuffer size in pixels.</summary>
    public readonly int PixelWidth, PixelHeight;

    /// <summary>Logical size: what camera viewports are relative to.</summary>
    public readonly int Width, Height;

    /// <summary>The colour and depth textures of an off-screen surface on the device (null for the window, or none).</summary>
    public readonly GpuTexture Color, Depth;

    /// <summary>
    /// The colour (and depth 1) the first device pass on this surface clears it to, as its load operation; null keeps
    /// the contents. Set on the surface value handed to the first drawing only (<see cref="WithClear"/>).
    /// </summary>
    public readonly Color? Clear;

    // M24: the vertical scale when it differs from the horizontal one (an upscaling camera's scene buffer); 0: Scale.
    private readonly float _scaleY;

    private RenderSurface(bool offscreen, int pixelWidth, int pixelHeight, int width, int height, GpuTexture color, GpuTexture depth, Color? clear,
        float scaleY = 0f)
    {
        _scaleY = scaleY;
        Offscreen = offscreen;
        FlipY = offscreen || (GpuInterop.HasDevice && GpuInterop.Device.Conventions.WindowFlipY);
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Width = width;
        Height = height;
        Color = color;
        Depth = depth;
        Clear = clear;
    }

    /// <summary>Framebuffer pixels per logical unit.</summary>
    public float Scale => Width > 0 ? (float)PixelWidth / Width : 1f;

    /// <summary>
    /// Framebuffer pixels per logical unit vertically: <see cref="Scale"/>, except on a surface made with
    /// <see cref="Scaled"/> (M24: a temporal-upscaling scene buffer, whose width and height are each rounded from the
    /// output's), where it is <see cref="PixelHeight"/> / <see cref="Height"/>.
    /// </summary>
    public float ScaleY => _scaleY > 0f ? _scaleY : Scale;


    /// <summary>The window, with its logical (screen) size and its render (framebuffer) size, as sampled this frame.</summary>
    public static RenderSurface Window(Window window) => Window(window.RenderWidth, window.RenderHeight, window.Width, window.Height);

    /// <summary>The window, with its render (framebuffer) size and its logical (screen) size given (tests without a <see cref="Graphics.Window"/>).</summary>
    internal static RenderSurface Window(int pixelWidth, int pixelHeight, int width, int height) =>
        new(false, pixelWidth, pixelHeight, width, height, default, default, null);

    /// <summary>An off-screen target (<see cref="GpuInterop.CreateTarget"/>), addressed in the given logical size.</summary>
    public static RenderSurface Target(in DeviceTarget target, int width, int height) =>
        new(true, target.Width, target.Height, width, height, target.Color, target.Depth, null);

    /// <summary>An off-screen target of device textures: the post-processing buffers.</summary>
    public static RenderSurface Target(GpuTexture color, GpuTexture depth, int pixelWidth, int pixelHeight, int width, int height) =>
        new(true, pixelWidth, pixelHeight, width, height, color, depth, null);

    /// <summary>
    /// An off-screen target of device textures scaled on each axis on its own (M24: a temporal-upscaling camera's scene
    /// buffer): logical sizes map to pixels by <see cref="Scale"/> across and <see cref="ScaleY"/> down, so a viewport
    /// covering the logical size covers every pixel.
    /// </summary>
    public static RenderSurface Scaled(GpuTexture color, GpuTexture depth, int pixelWidth, int pixelHeight, int width, int height) =>
        new(true, pixelWidth, pixelHeight, width, height, color, depth, null, height > 0 ? (float)pixelHeight / height : 0f);

    /// <summary>This surface, with <paramref name="clear"/> applied by the first pass drawn on it (null: keep the contents).</summary>
    public RenderSurface WithClear(Color? clear) =>
        new(Offscreen, PixelWidth, PixelHeight, Width, Height, Color, Depth, clear, _scaleY);

    /// <summary>
    /// The device pass that draws on this surface and keeps its contents (or clears them with <see cref="Clear"/> when
    /// <paramref name="clear"/>): the swapchain, or the target's colour and depth textures.
    /// </summary>
    public RenderPassDesc Pass(bool clear = false)
    {
        var load = clear && Clear.HasValue ? LoadOp.Clear : LoadOp.Load;
        var color = Clear ?? default;
        if (!Offscreen) return RenderPassDesc.Swapchain(load, color);
        return new RenderPassDesc(Color.IsNull ? 0 : 1, new ColorAttachment(Color, load, StoreOp.Store, color),
            Depth.IsNull ? default : new DepthAttachment(Depth, load), Name: "target");
    }

    /// <summary>
    /// The 2D projection of an off-screen target of <paramref name="width"/> by <paramref name="height"/> logical units:
    /// top-left origin, y = 0 at clip -1 (framebuffer row 0). The float array <c>rlMultMatrixf</c> takes.
    /// </summary>
    public static Matrix4x4 FlippedOrtho(int width, int height)
    {
        var ortho = default(Matrix4x4);
        ortho.M11 = 2f / Math.Max(1, width);
        ortho.M22 = 2f / Math.Max(1, height);
        ortho.M33 = -2f;
        ortho.M41 = -1f;
        ortho.M42 = -1f;
        ortho.M43 = -1f;
        ortho.M44 = 1f;
        return ortho;
    }

    /// <summary>A logical rectangle as a device scissor or viewport (GL window coordinates, framebuffer pixels).</summary>
    public Backend.RectI GlRect(int x, int y, int width, int height)
    {
        Pixels(x, y, width, height, out var px, out var py, out var pw, out var ph);
        return new Backend.RectI(px, py, pw, ph);
    }

    /// <summary>A camera projection for this surface: Y flipped where it draws flipped (<see cref="FlipY"/>: row 0 at the top).</summary>
    public Matrix4x4 Projection(in Matrix4x4 projection)
    {
        if (!FlipY) return projection;
        var p = projection;
        p.M12 = -p.M12;
        p.M22 = -p.M22;
        p.M32 = -p.M32;
        p.M42 = -p.M42;
        return p;
    }

    /// <summary>A logical rectangle as a viewport: x, y, width, height in framebuffer pixels.</summary>
    public Vector4 GlViewport(int x, int y, int width, int height)
    {
        Pixels(x, y, width, height, out var px, out var py, out var pw, out var ph);
        return new Vector4(px, py, pw, ph);
    }

    /// <summary>A logical rectangle (top-left origin) in GL framebuffer pixels (bottom-left origin, or top-left where the surface flips).</summary>
    private void Pixels(int x, int y, int width, int height, out int px, out int py, out int pw, out int ph)
    {
        var s = Scale;
        var sy = ScaleY;
        px = WholePixels(x * s);
        pw = WholePixels(width * s);
        ph = WholePixels(height * sy);
        py = Offscreen ? WholePixels(y * sy) : PixelHeight - WholePixels((y + height) * sy);
        if (!Offscreen && FlipY) py = PixelHeight - py - ph; // the window drawn like a target (A6b): GL's rows, counted from the top
    }

    /// <summary>
    /// Scaled logical units as whole pixels: truncated, but a value a rounding error below a whole pixel counts as that
    /// pixel (M24: a render scale such as 1072/1600 maps a 900-unit viewport to 602.99997 pixels, which must be the
    /// buffer's 603 rows).
    /// </summary>
    internal static int WholePixels(float v) => (int)(v + 1e-3f);

    /// <summary>A scaled rectangle in whole pixels, at least one each way (<see cref="WholePixels(float)"/>).</summary>
    internal static Backend.RectI WholePixels(in Rect r) =>
        new(WholePixels(r.X), WholePixels(r.Y), Math.Max(1, WholePixels(r.Width)), Math.Max(1, WholePixels(r.Height)));

    /// <summary>
    /// Creates an off-screen framebuffer: half-float color when <paramref name="hdr"/> and supported (else 8-bit), optional
    /// depth: a renderbuffer, or with <paramref name="depthTexture"/> a texture that shaders can sample (SSAO, decals).
    /// </summary>
    /// <remarks>
    /// On the device (M19 S4): the depth buffer is always a depth texture (24-bit, what raylib's renderbuffer got), and
    /// <paramref name="depthTexture"/> only says that shaders will sample it. Free it with
    /// <see cref="GpuInterop.Destroy(in DeviceTarget)"/>.
    /// </remarks>
    public static DeviceTarget CreateBuffer(int width, int height, bool hdr, bool depth, bool depthTexture = false)
    {
        _ = depthTexture;
        var sampler = new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp); // bilinear, clamped
        return GpuInterop.CreateTarget(width, height, hdr ? TextureFormat.Rgba16F : TextureFormat.Rgba8,
            depth ? TextureFormat.Depth24 : TextureFormat.None, sampler, name: hdr ? "post buffer (HDR)" : "post buffer");
    }
}
