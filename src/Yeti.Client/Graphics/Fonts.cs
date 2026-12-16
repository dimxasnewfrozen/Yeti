using System.Numerics;
using Raylib_cs;
using RlFont = Raylib_cs.Font;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a font owned by <see cref="Fonts"/>. <c>default</c> is the built-in default font, so text works
/// without loading anything.
/// </summary>
public readonly struct Font : IEquatable<Font>
{
    private readonly int _baseSize;

    internal Font(int id, int baseSize)
    {
        Id = id;
        _baseSize = baseSize;
    }

    /// <summary>The handle's id; 0 is the built-in default font.</summary>
    public int Id { get; }

    /// <summary>The pixel size the glyphs were rasterized at; text looks sharpest at this size. 10 for the default font.</summary>
    public int BaseSize => _baseSize == 0 ? 10 : _baseSize;

    /// <summary>Whether this is the built-in default font.</summary>
    public bool IsDefault => Id == 0;

    /// <inheritdoc />
    public bool Equals(Font other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Font other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same font.</summary>
    public static bool operator ==(Font left, Font right) => left.Equals(right);

    /// <summary>Whether two handles refer to different fonts.</summary>
    public static bool operator !=(Font left, Font right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsDefault ? "Font(default)" : $"Font({Id}, {BaseSize}px)";
}

/// <summary>
/// Loads and owns fonts. A resource added by <see cref="Client.ClientPlugin"/>. Everything still loaded is freed at
/// shutdown.
/// </summary>
/// <remarks>Load fonts once the window exists: in <c>app.OnStartup</c> callbacks or in systems.</remarks>
public sealed class Fonts
{
    private readonly Window _window;
    private readonly List<RlFont> _native = [default]; // index 0 = the default font, resolved lazily
    private readonly Dictionary<(string Path, int Size), Font> _byKey = new();

    internal Fonts(Window window) => _window = window;

    /// <summary>The built-in default font (a small pixel font). Same as <c>default(Font)</c>.</summary>
    public Font Default => default;

    /// <summary>
    /// Loads a TTF/OTF font rasterized at <paramref name="baseSize"/> pixels (ASCII glyphs), or returns the cached
    /// handle for the same file and size. Fonts are bilinear-filtered so they scale smoothly.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be loaded as a font.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Font Load(string path, int baseSize = 32)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(baseSize);
        var full = Path.GetFullPath(path);
        if (_byKey.TryGetValue((full, baseSize), out var cached)) return cached;
        if (!_window.IsOpen)
            throw new InvalidOperationException("Fonts need the window: load them in app.OnStartup or in a system, not while building the app.");
        if (!File.Exists(full)) throw new FileNotFoundException($"Font file not found: {full}", full);

        var native = Raylib.LoadFontEx(full, baseSize, null, 0);
        if (native.Texture.Id == 0 || native.GlyphCount == 0 || native.Texture.Id == Raylib.GetFontDefault().Texture.Id)
            throw new InvalidDataException($"Could not load font '{full}'.");
        Raylib.SetTextureFilter(native.Texture, Raylib_cs.TextureFilter.Bilinear);
        _native.Add(native);
        var font = new Font(_native.Count - 1, baseSize);
        _byKey[(full, baseSize)] = font;
        return font;
    }

    /// <summary>Frees a loaded font. Text using it afterwards falls back to the default font. The default font can't be unloaded.</summary>
    public void Unload(Font font)
    {
        if (font.IsDefault || font.Id >= _native.Count || _native[font.Id].Texture.Id == 0) return;
        Raylib.UnloadFont(_native[font.Id]);
        _native[font.Id] = default;
        foreach (var (key, value) in _byKey)
            if (value.Id == font.Id) { _byKey.Remove(key); break; }
    }

    /// <summary>The size of <paramref name="text"/> drawn in <paramref name="font"/> at <paramref name="size"/> (line height).</summary>
    public Vector2 Measure(Font font, string text, float size)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Raylib.MeasureTextEx(Native(font), text, size, Spacing(font, size));
    }

    /// <summary>The backend font: the default font for id 0 and for unloaded or invalid handles.</summary>
    internal RlFont Native(Font font)
    {
        if (font.Id > 0 && font.Id < _native.Count && _native[font.Id].Texture.Id != 0) return _native[font.Id];
        return Raylib.GetFontDefault();
    }

    /// <summary>Letter spacing: what raylib's <c>DrawText</c> uses for the default font, none for loaded fonts.</summary>
    internal static float Spacing(Font font, float size) =>
        font.IsDefault ? MathF.Floor(MathF.Max(size, 10f) / 10f) : 0f;

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        for (var i = 1; i < _native.Count; i++)
            if (_native[i].Texture.Id != 0) Raylib.UnloadFont(_native[i]);
        _native.Clear();
        _native.Add(default);
        _byKey.Clear();
    }
}
