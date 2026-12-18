using System.Numerics;
using Raylib_cs;
using RlRenderTexture = Raylib_cs.RenderTexture2D;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// A handle to an off-screen image that cameras can draw into, made by <see cref="RenderTargets.Create"/>. Copy it
/// freely; <c>default</c> is invalid.
/// </summary>
/// <remarks>
/// <para>Set it as a camera's <see cref="Camera2D.Target"/> or <see cref="Camera3D.Target"/> to draw that camera into
/// the image instead of the window (a minimap, a mirror, a security-camera screen). Then show it anywhere a
/// <see cref="Graphics.Texture"/> goes: a <see cref="Sprite"/>, a <see cref="Material.Texture"/>, a UI image or
/// <see cref="DrawList.Texture(Graphics.Texture, Rect, Color)"/>, through <see cref="Texture"/> or the implicit
/// conversion.</para>
/// <para>Render targets aren't assets: they have no path, and scenes don't save them (a texture field holding one is
/// saved empty, like a <see cref="Textures.Create"/> texture). Create them in code.</para>
/// </remarks>
public readonly struct RenderTarget : IEquatable<RenderTarget>
{
    private readonly int _textureId;

    internal RenderTarget(int id, int textureId, int width, int height)
    {
        Id = id;
        _textureId = textureId;
        Width = width;
        Height = height;
    }

    /// <summary>The target's id in <see cref="RenderTargets"/>; 0 is invalid.</summary>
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
    }

    internal RenderTargets(Window window, Textures textures)
    {
        _window = window;
        _textures = textures;
        IsWindowOpen = () => _window.IsOpen;
    }

    // The GPU side, replaceable so the bookkeeping can be tested without a window.
    internal Func<int, int, TextureFilter, RlRenderTexture> AllocateNative = Allocate;
    internal Action<RlRenderTexture> FreeNative = Raylib.UnloadRenderTexture;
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
        _textures.SetExternal(entry.TextureId, entry.Native.Texture);
    }

    /// <summary>Frees the target now. Its handles (and its texture handle) draw nothing afterwards. Releasing twice is harmless.</summary>
    public void Release(RenderTarget target)
    {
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
        return new Texture(entry.TextureId, entry.Native.Texture.Width, entry.Native.Texture.Height);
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
        return id > 0 && id < _entries.Count && _entries[id].Native.Id != 0;
    }

    private static RlRenderTexture Allocate(int width, int height, TextureFilter filter)
    {
        var native = Raylib.LoadRenderTexture(width, height);
        if (native.Id == 0 || native.Texture.Id == 0) throw new InvalidOperationException($"Could not create a {width}x{height} render target.");
        Textures.ApplyFilter(native.Texture, filter);
        Raylib.SetTextureWrap(native.Texture, TextureWrap.Clamp);
        // Start transparent black rather than whatever the driver hands out.
        Raylib.BeginTextureMode(native);
        Raylib.ClearBackground(new Raylib_cs.Color(0, 0, 0, 0));
        Raylib.EndTextureMode();
        return native;
    }

    /// <summary>Frees every target. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        for (var i = 1; i < _entries.Count; i++)
        {
            if (_entries[i].Native.Id == 0) continue;
            FreeNative(_entries[i].Native);
            _textures.SetExternal(_entries[i].TextureId, default);
        }
        _entries.Clear();
        _entries.Add(default);
        _count = 0;
    }
}

/// <summary>
/// Where a camera draws: the window, or an off-screen framebuffer. Off-screen images are rendered upside down
/// (the projection's Y is flipped), so their row 0 is the top like any loaded image, and they draw upright as plain
/// textures. That flip reverses triangle winding, so off-screen 2D drawing runs without face culling and 3D drawing
/// culls front faces (see <see cref="Renderer3D"/>).
/// </summary>
/// <remarks>Logical sizes are the camera's pixel space (the window's screen size); <see cref="Scale"/> maps them to framebuffer pixels (high DPI).</remarks>
internal readonly struct RenderSurface
{
    /// <summary>True for a framebuffer (flipped), false for the window.</summary>
    public readonly bool Offscreen;

    /// <summary>Framebuffer size in pixels.</summary>
    public readonly int PixelWidth, PixelHeight;

    /// <summary>Logical size: what camera viewports are relative to.</summary>
    public readonly int Width, Height;

    private RenderSurface(bool offscreen, int pixelWidth, int pixelHeight, int width, int height)
    {
        Offscreen = offscreen;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Width = width;
        Height = height;
    }

    /// <summary>Framebuffer pixels per logical unit.</summary>
    public float Scale => Width > 0 ? (float)PixelWidth / Width : 1f;

    /// <summary>The window, with its logical (screen) size and its render (framebuffer) size.</summary>
    public static RenderSurface Window(int width, int height) =>
        new(false, Raylib.GetRenderWidth(), Raylib.GetRenderHeight(), width, height);

    /// <summary>An off-screen framebuffer of the given pixel size, addressed in the given logical size.</summary>
    public static RenderSurface Target(int pixelWidth, int pixelHeight, int width, int height) =>
        new(true, pixelWidth, pixelHeight, width, height);

    /// <summary>Binds <paramref name="target"/> with a flipped top-left-origin projection in logical units and no face culling.</summary>
    public unsafe void Begin(in RlRenderTexture target)
    {
        Raylib.BeginTextureMode(target); // flushes, binds, sets the viewport to the whole framebuffer
        var ortho = default(Matrix4x4); // y = 0 maps to clip -1, i.e. framebuffer row 0
        ortho.M11 = 2f / Math.Max(1, Width);
        ortho.M22 = 2f / Math.Max(1, Height);
        ortho.M33 = -2f;
        ortho.M41 = -1f;
        ortho.M42 = -1f;
        ortho.M43 = -1f;
        ortho.M44 = 1f;
        Rlgl.MatrixMode(MatrixMode.Projection);
        Rlgl.LoadIdentity();
        Rlgl.MultMatrixf((float*)&ortho);
        Rlgl.MatrixMode(MatrixMode.ModelView);
        Rlgl.LoadIdentity();
        Rlgl.DisableBackfaceCulling();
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

    /// <summary>A logical rectangle (top-left origin) in GL framebuffer pixels (bottom-left origin, or top-left off-screen).</summary>
    private void Pixels(int x, int y, int width, int height, out int px, out int py, out int pw, out int ph)
    {
        var s = Scale;
        px = (int)(x * s);
        pw = (int)(width * s);
        ph = (int)(height * s);
        py = Offscreen ? (int)(y * s) : PixelHeight - (int)((y + height) * s);
    }

    /// <summary>Creates an off-screen framebuffer: half-float color when <paramref name="hdr"/> and supported (else 8-bit), optional depth renderbuffer.</summary>
    public static unsafe RlRenderTexture CreateBuffer(int width, int height, bool hdr, bool depth)
    {
        var fbo = Rlgl.LoadFramebuffer();
        if (fbo == 0) return default;
        var format = PixelFormat.UncompressedR8G8B8A8;
        uint color = 0;
        if (hdr)
        {
            format = PixelFormat.UncompressedR16G16B16A16;
            color = Rlgl.LoadTexture(null, width, height, format, 1);
        }
        if (color == 0)
        {
            format = PixelFormat.UncompressedR8G8B8A8;
            color = Rlgl.LoadTexture(null, width, height, format, 1);
        }
        const int colorChannel0 = 0, depthAttachment = 100, texture2D = 100, renderBuffer = 200;
        Rlgl.FramebufferAttach(fbo, color, colorChannel0, texture2D, 0);
        uint depthId = 0;
        if (depth)
        {
            depthId = Rlgl.LoadTextureDepth(width, height, true);
            Rlgl.FramebufferAttach(fbo, depthId, depthAttachment, renderBuffer, 0);
        }
        var target = new RlRenderTexture
        {
            Id = fbo,
            Texture = new RlTexture { Id = color, Width = width, Height = height, Mipmaps = 1, Format = format },
            Depth = new RlTexture { Id = depthId, Width = width, Height = height, Mipmaps = 1, Format = (PixelFormat)19 },
        };
        if (color == 0 || !Rlgl.FramebufferComplete(fbo))
        {
            Raylib.UnloadRenderTexture(target);
            return default;
        }
        Raylib.SetTextureFilter(target.Texture, Raylib_cs.TextureFilter.Bilinear);
        Raylib.SetTextureWrap(target.Texture, TextureWrap.Clamp);
        return target;
    }
}
