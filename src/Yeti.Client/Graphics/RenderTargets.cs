using System.Numerics;
using Raylib_cs;
using Yeti.Backend;
using RlRenderTexture = Raylib_cs.RenderTexture2D;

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
        public RlRenderTexture Native;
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
    internal Func<int, int, TextureFilter, RlRenderTexture> AllocateNative = Allocate;
    internal Action<RlRenderTexture> FreeNative = static native => GpuInterop.DestroyRenderTexture(native);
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
        if (index > 0 && index < _entries.Count && ReferenceEquals(_entries[index].Asset, asset) && _entries[index].Native.Id != 0)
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
        if (entry.Native.Texture.Width == width && entry.Native.Texture.Height == height) return;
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
        TryGetEntry(target.Id, out var index) ? new Vector2(_entries[index].Native.Texture.Width, _entries[index].Native.Texture.Height) : Vector2.Zero;

    /// <summary>
    /// The target's image as a texture handle carrying its current size (unlike <see cref="RenderTarget.Texture"/>, which
    /// keeps the size the handle was made with); invalid once released.
    /// </summary>
    public Texture CurrentTexture(RenderTarget target)
    {
        if (!TryGetEntry(target.Id, out var index)) return default;
        var entry = _entries[index];
        return new Texture(target.Id < 0 ? -target.Id : entry.TextureId, entry.Native.Texture.Width, entry.Native.Texture.Height);
    }

    /// <summary>The backend render texture of a live target.</summary>
    internal bool TryGet(int id, out RlRenderTexture native)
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
            width = _entries[index].Native.Texture.Width;
            height = _entries[index].Native.Texture.Height;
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
        return index > 0 && index < _entries.Count && _entries[index].Native.Id != 0;
    }

    private static RlRenderTexture Allocate(int width, int height, TextureFilter filter)
    {
        // raylib's LoadRenderTexture (RGBA8 colour, depth) on the device, filtered as asked and clamped.
        var sampler = GpuInterop.WithFilter(new SamplerDesc(WrapU: WrapMode.Clamp, WrapV: WrapMode.Clamp), filter, 1);
        var native = GpuInterop.CreateRenderTexture(width, height, TextureFormat.Rgba8, TextureFormat.Depth24, sampler, name: "render target");
        if (native.Id == 0 || native.Texture.Id == 0) throw new InvalidOperationException($"Could not create a {width}x{height} render target.");
        // Start transparent black rather than whatever the driver hands out (M19 S8: an upload of zeros, at load time or
        // on the frame's command list; the depth needs nothing, since the first camera drawing on it clears it).
        if (GpuInterop.TryGetRenderTexture(native, out var color, out _) && !color.IsNull) ClearToTransparent(color, width, height);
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
            if (_entries[i].Native.Id == 0) continue;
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
/// <para>Logical sizes are the camera's pixel space (the window's screen size); <see cref="Scale"/> maps them to
/// framebuffer pixels (high DPI).</para>
/// <para>M19 S8: a surface names its device target explicitly (<see cref="Pass"/>: the swapchain, or the colour and
/// depth textures of an off-screen target), so device passes never ask raylib or GL which framebuffer is bound. It may
/// also carry a <see cref="Clear"/> that the first pass drawn on it applies as its load operation. Transitional (until
/// S11): <see cref="Begin"/> still binds the target in raylib for the raylib-side setup of cameras.</para>
/// </remarks>
internal readonly struct RenderSurface
{
    /// <summary>True for a framebuffer (flipped), false for the window.</summary>
    public readonly bool Offscreen;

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

    private readonly RlRenderTexture _native;

    private RenderSurface(bool offscreen, int pixelWidth, int pixelHeight, int width, int height, GpuTexture color, GpuTexture depth,
        in RlRenderTexture native, Color? clear)
    {
        Offscreen = offscreen;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Width = width;
        Height = height;
        Color = color;
        Depth = depth;
        _native = native;
        Clear = clear;
    }

    /// <summary>Framebuffer pixels per logical unit.</summary>
    public float Scale => Width > 0 ? (float)PixelWidth / Width : 1f;

    /// <summary>The GL framebuffer raylib binds for an off-screen surface (transitional, for declared raylib state); 0 for the window.</summary>
    public uint Framebuffer => _native.Id;

    /// <summary>Whether the device knows the surface's target (always for the window; for a target made on the device).</summary>
    public bool OnDevice => !Offscreen || !Color.IsNull || !Depth.IsNull;

    /// <summary>The window, with its logical (screen) size and its render (framebuffer) size.</summary>
    public static RenderSurface Window(int width, int height) =>
        new(false, Raylib.GetRenderWidth(), Raylib.GetRenderHeight(), width, height, default, default, default, null);

    /// <summary>
    /// An off-screen target (made by <see cref="GpuInterop.CreateRenderTexture"/>), addressed in the given logical
    /// size; its device textures come from the target itself.
    /// </summary>
    public static RenderSurface Target(in RlRenderTexture target, int width, int height)
    {
        GpuInterop.TryGetRenderTexture(target, out var color, out var depth);
        return new(true, target.Texture.Width, target.Texture.Height, width, height, color, depth, target, null);
    }

    /// <summary>An off-screen target of device textures only (no raylib framebuffer): the post-processing buffers.</summary>
    public static RenderSurface Target(GpuTexture color, GpuTexture depth, int pixelWidth, int pixelHeight, int width, int height) =>
        new(true, pixelWidth, pixelHeight, width, height, color, depth, default, null);

    /// <summary>This surface, with <paramref name="clear"/> applied by the first pass drawn on it (null: keep the contents).</summary>
    public RenderSurface WithClear(Color? clear) =>
        new(Offscreen, PixelWidth, PixelHeight, Width, Height, Color, Depth, _native, clear);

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
    /// Binds the off-screen target in raylib with a flipped top-left-origin projection in logical units and no face
    /// culling (transitional: for the raylib-side setup of the cameras drawing on it).
    /// </summary>
    public unsafe void Begin()
    {
        Raylib.BeginTextureMode(_native); // flushes, binds, sets the viewport to the whole framebuffer
        var ortho = FlippedOrtho(Width, Height);
        Rlgl.MatrixMode(MatrixMode.Projection);
        Rlgl.LoadIdentity();
        Rlgl.MultMatrixf((float*)&ortho);
        Rlgl.MatrixMode(MatrixMode.ModelView);
        Rlgl.LoadIdentity();
        Rlgl.DisableBackfaceCulling();
    }

    /// <summary>
    /// The projection <see cref="Begin"/> sets for a target of <paramref name="width"/> by <paramref name="height"/>
    /// logical units: top-left origin, y = 0 at clip -1 (framebuffer row 0). The float array <c>rlMultMatrixf</c> takes.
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

    /// <summary>A logical rectangle as the GL scissor or viewport <see cref="BeginScissor"/> and <see cref="SetViewport"/> set.</summary>
    public Backend.RectI GlRect(int x, int y, int width, int height)
    {
        Pixels(x, y, width, height, out var px, out var py, out var pw, out var ph);
        return new Backend.RectI(px, py, pw, ph);
    }

    /// <summary>Ends <see cref="Begin"/>: flushes, restores culling and the window framebuffer.</summary>
    public static void End()
    {
        Rlgl.DrawRenderBatchActive();
        Rlgl.EnableBackfaceCulling();
        Raylib.EndTextureMode();
    }

    /// <summary>Limits drawing to a logical rectangle.</summary>
    public void BeginScissor(int x, int y, int width, int height)
    {
        Rlgl.DrawRenderBatchActive();
        Rlgl.EnableScissorTest();
        Pixels(x, y, width, height, out var px, out var py, out var pw, out var ph);
        Rlgl.Scissor(px, py, pw, ph);
    }

    /// <summary>Ends <see cref="BeginScissor"/>.</summary>
    public static void EndScissor()
    {
        Rlgl.DrawRenderBatchActive();
        Rlgl.DisableScissorTest();
    }

    /// <summary>Sets the GL viewport to a logical rectangle.</summary>
    public void SetViewport(int x, int y, int width, int height)
    {
        Pixels(x, y, width, height, out var px, out var py, out var pw, out var ph);
        Rlgl.Viewport(px, py, pw, ph);
    }

    /// <summary>Restores the viewport to the whole framebuffer.</summary>
    public void ResetViewport() => Rlgl.Viewport(0, 0, PixelWidth, PixelHeight);

    /// <summary>A camera projection for this surface: Y flipped off-screen (row 0 at the top).</summary>
    public Matrix4x4 Projection(in Matrix4x4 projection)
    {
        if (!Offscreen) return projection;
        var p = projection;
        p.M12 = -p.M12;
        p.M22 = -p.M22;
        p.M32 = -p.M32;
        p.M42 = -p.M42;
        return p;
    }

    /// <summary>A logical rectangle as the GL viewport <see cref="SetViewport"/> sets: x, y, width, height in framebuffer pixels.</summary>
    public Vector4 GlViewport(int x, int y, int width, int height)
    {
        Pixels(x, y, width, height, out var px, out var py, out var pw, out var ph);
        return new Vector4(px, py, pw, ph);
    }

    /// <summary>A logical rectangle (top-left origin) in GL framebuffer pixels (bottom-left origin, or top-left off-screen).</summary>
    private void Pixels(int x, int y, int width, int height, out int px, out int py, out int pw, out int ph)
    {
        var s = Scale;
        px = (int)(x * s);
        pw = (int)(width * s);
        ph = (int)(height * s);
        py = Offscreen ? (int)(y * s) : PixelHeight - (int)((y + height) * s);
    }

    /// <summary>
    /// Creates an off-screen framebuffer: half-float color when <paramref name="hdr"/> and supported (else 8-bit), optional
    /// depth: a renderbuffer, or with <paramref name="depthTexture"/> a texture that shaders can sample (SSAO, decals).
    /// </summary>
    /// <remarks>
    /// On the device (M19 S4): the depth buffer is always a depth texture (24-bit, what raylib's renderbuffer got), and
    /// <paramref name="depthTexture"/> only says that shaders will sample it. Free it with
    /// <see cref="GpuInterop.DestroyRenderTexture"/>.
    /// </remarks>
    public static RlRenderTexture CreateBuffer(int width, int height, bool hdr, bool depth, bool depthTexture = false)
    {
        _ = depthTexture;
        var sampler = new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp); // bilinear, clamped
        return GpuInterop.CreateRenderTexture(width, height, hdr ? TextureFormat.Rgba16F : TextureFormat.Rgba8,
            depth ? TextureFormat.Depth24 : TextureFormat.None, sampler, name: hdr ? "post buffer (HDR)" : "post buffer");
    }
}
