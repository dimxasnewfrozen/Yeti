using System.Numerics;
using Raylib_cs;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a GPU texture owned by <see cref="Textures"/>. Copy it freely; <c>default</c> is invalid.
/// </summary>
public readonly struct Texture : IEquatable<Texture>
{
    internal Texture(int id, int width, int height)
    {
        Id = id;
        Width = width;
        Height = height;
    }

    /// <summary>The handle's id: 1-based, 0 means invalid. Ids are never reused, so a handle to an unloaded texture stays invalid.</summary>
    public int Id { get; }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    /// <summary>The size in pixels.</summary>
    public Vector2 Size => new(Width, Height);

    /// <summary>True if the handle came from <see cref="Textures"/> (it may since have been unloaded).</summary>
    public bool IsValid => Id > 0;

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

/// <summary>
/// Loads and owns GPU textures. A resource added by <see cref="Client.ClientPlugin"/>. Everything still loaded is
/// freed at shutdown.
/// </summary>
/// <remarks>
/// Textures live on the GPU, so load them once the window exists: in <c>app.OnStartup</c> callbacks or in systems,
/// not while building the app. Call from the main thread (any phase).
/// </remarks>
public sealed class Textures
{
    private readonly Window _window;
    private readonly List<RlTexture> _native = [default]; // index 0 = invalid
    private readonly List<string?> _paths = [null];
    private readonly Dictionary<string, Texture> _byPath = new(StringComparer.Ordinal);

    internal Textures(Window window) => _window = window;

    /// <summary>The number of textures currently loaded.</summary>
    public int Count => _byPath.Count + _created;

    private int _created;

    /// <summary>
    /// Loads an image file (PNG, BMP, TGA, JPG, GIF, QOI, ...) as a texture, or returns the cached handle if the same
    /// file (by full path) is already loaded.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be decoded.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Texture Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        if (_byPath.TryGetValue(full, out var cached)) return cached;
        EnsureWindow();
        if (!File.Exists(full)) throw new FileNotFoundException($"Texture file not found: {full}", full);

        var native = Raylib.LoadTexture(full);
        if (native.Id == 0) throw new InvalidDataException($"Could not load texture '{full}'.");
        var texture = Register(native, full);
        _byPath[full] = texture;
        return texture;
    }

    /// <summary>
    /// Creates a texture from pixels, row by row from the top-left, for procedurally generated art.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The size is not positive.</exception>
    /// <exception cref="ArgumentException"><paramref name="pixels"/> doesn't hold exactly <c>width * height</c> colors.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public unsafe Texture Create(int width, int height, ReadOnlySpan<Color> pixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (pixels.Length != width * height)
            throw new ArgumentException($"Expected {width * height} pixels for {width}x{height}, got {pixels.Length}.", nameof(pixels));
        EnsureWindow();

        RlTexture native;
        fixed (Color* data = pixels) // Yeti.Color is 4 bytes R, G, B, A: the same layout as R8G8B8A8
        {
            var image = new Image
            {
                Data = data,
                Width = width,
                Height = height,
                Mipmaps = 1,
                Format = PixelFormat.UncompressedR8G8B8A8,
            };
            native = Raylib.LoadTextureFromImage(image); // copies to the GPU; the image memory stays ours
        }
        if (native.Id == 0) throw new InvalidOperationException("Could not create the texture.");
        _created++;
        return Register(native, null);
    }

    /// <summary>Sets how <paramref name="texture"/> is sampled. Textures start with <see cref="TextureFilter.Point"/>.</summary>
    public void SetFilter(Texture texture, TextureFilter filter)
    {
        if (!IsLoaded(texture)) return;
        Raylib.SetTextureFilter(_native[texture.Id],
            filter == TextureFilter.Bilinear ? Raylib_cs.TextureFilter.Bilinear : Raylib_cs.TextureFilter.Point);
    }

    /// <summary>Whether <paramref name="texture"/> is valid and still loaded.</summary>
    public bool IsLoaded(Texture texture) =>
        texture.Id > 0 && texture.Id < _native.Count && _native[texture.Id].Id != 0;

    /// <summary>Frees the texture's GPU memory. Its handles become unloaded; drawing them draws nothing. Unloading twice is harmless.</summary>
    public void Unload(Texture texture)
    {
        if (!IsLoaded(texture)) return;
        Raylib.UnloadTexture(_native[texture.Id]);
        _native[texture.Id] = default;
        if (_paths[texture.Id] is { } path) _byPath.Remove(path);
        else _created--;
        _paths[texture.Id] = null;
    }

    /// <summary>The backend texture, or an empty one (id 0) if unloaded or invalid.</summary>
    internal RlTexture Native(int id) => (uint)id < (uint)_native.Count ? _native[id] : default;

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        for (var i = 1; i < _native.Count; i++)
            if (_native[i].Id != 0) Raylib.UnloadTexture(_native[i]);
        _native.Clear();
        _native.Add(default);
        _paths.Clear();
        _paths.Add(null);
        _byPath.Clear();
        _created = 0;
    }

    private Texture Register(RlTexture native, string? path)
    {
        _native.Add(native);
        _paths.Add(path);
        return new Texture(_native.Count - 1, native.Width, native.Height);
    }

    private void EnsureWindow()
    {
        if (!_window.IsOpen)
            throw new InvalidOperationException("Textures need the window: load them in app.OnStartup or in a system, not while building the app.");
    }
}
