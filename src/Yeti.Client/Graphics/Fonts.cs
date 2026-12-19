using System.Numerics;
using Raylib_cs;
using Yeti.Assets;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a font managed by <see cref="Fonts"/>. <c>default</c> is the built-in default font, so text works
/// without loading anything.
/// </summary>
/// <remarks>
/// A loaded font's handle wraps its <see cref="AssetServer"/> id; scenes save it as its path, with the options as a
/// query unless they are the defaults (e.g. <c>fonts/ui.ttf?size=48&amp;glyphs=ascii,latin1</c>; see <see cref="FontOptions"/>). <see cref="BaseSize"/> is the size the handle was
/// made with; a handle from <see cref="FromAssetId"/> doesn't know it, so use <see cref="Fonts.GetBaseSize"/>.
/// </remarks>
public readonly struct Font : IEquatable<Font>, IAssetHandle<Font>
{
    private readonly int _baseSize;

    internal Font(int id, int baseSize)
    {
        Id = id;
        _baseSize = baseSize;
    }

    /// <summary>The handle's id: the font's <see cref="AssetServer"/> id, or 0 for the built-in default font.</summary>
    public int Id { get; }

    /// <summary>
    /// The pixel size the glyphs were rasterized at; text looks sharpest at this size. 10 for the default font, and
    /// for handles made with <see cref="FromAssetId"/> (see the remarks).
    /// </summary>
    public int BaseSize => _baseSize == 0 ? 10 : _baseSize;

    /// <summary>Whether this is the built-in default font.</summary>
    public bool IsDefault => Id == 0;

    /// <summary>The <see cref="AssetServer"/> id; 0 for the default font.</summary>
    public int AssetId => Id;

    /// <summary>The asset type fonts are registered under.</summary>
    public static Type AssetType => typeof(FontAsset);

    /// <summary>A handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>; 0 is the default font.</summary>
    public static Font FromAssetId(int id) => new(id > 0 ? id : 0, 0);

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

/// <summary>A font asset: glyphs and atlas image rasterized on a worker, then the atlas texture once finished.</summary>
internal sealed unsafe class FontAsset
{
    public int BaseSize;
    public TextureFilter Filter;
    public GlyphInfo* RaylibGlyphs;
    public Rectangle* Recs;
    public int GlyphCount;
    public Image Atlas;
    public GpuTexture Texture;

    /// <summary>The glyphs as text is laid out and drawn with (M19 S6), once the atlas is on the device.</summary>
    public FontGlyphs? Glyphs;
}

/// <summary>
/// Rasterizes TTF/OTF fonts on a worker and uploads the atlas on the main thread. The path may end in a query naming
/// the pixel size, the glyphs and the filter (see <see cref="FontKey"/>); the defaults are 32 px, ASCII, bilinear.
/// </summary>
internal sealed unsafe class FontLoader(Window window) : IAssetLoader<FontAsset>
{
    public const int DefaultSize = FontOptions.DefaultSize;
    private const int Padding = 4; // raylib's FONT_TTF_DEFAULT_CHARS_PADDING

    private static readonly string[] FontExtensions = [".ttf", ".otf"];

    public IReadOnlyList<string> Extensions => []; // the query hides the extension; checked below

    /// <summary>Splits <c>file?size=N</c> (and any other options) into the file and the size.</summary>
    public static (string File, int Size) Split(string path)
    {
        var key = FontKey.Parse(path);
        return (key.File, key.Size);
    }

    /// <summary>The canonical asset path for a file at a size, with the default glyphs and filter.</summary>
    public static string Join(string file, int size) => FontKey.Join(file, new FontOptions { Size = size });

    public FontAsset LoadOnWorker(AssetLoadContext context)
    {
        var key = FontKey.Parse(context.Path);
        var file = key.File;
        if (Array.IndexOf(FontExtensions, Path.GetExtension(file).ToLowerInvariant()) < 0)
            throw new NotSupportedException($"Can't load '{Path.GetExtension(file)}' files as fonts ({file}); expected .ttf, .otf.");
        var full = context.Dependency(file); // the real file, so editing it hot-reloads every size
        var bytes = context.ReadAllBytes(full);
        var codepoints = FontKey.Codepoints(key.Glyphs);

        var asset = new FontAsset { BaseSize = key.Size, Filter = key.Filter };
        int count;
        fixed (byte* data = bytes)
        fixed (int* cps = codepoints)
            asset.RaylibGlyphs = Raylib.LoadFontData(data, bytes.Length, key.Size, cps, codepoints.Length, FontType.Default, &count);
        asset.GlyphCount = count;
        if (asset.RaylibGlyphs == null || count == 0)
            throw new InvalidDataException($"Could not load font '{full}'.");
        Rectangle* recs = null;
        asset.Atlas = Raylib.GenImageFontAtlas(asset.RaylibGlyphs, &recs, count, key.Size, Padding, 0);
        asset.Recs = recs;
        if (asset.Atlas.Data == null)
        {
            Unload(asset);
            throw new InvalidDataException($"Could not build the glyph atlas for '{full}' ({count} glyphs at {key.Size} px).");
        }
        // raylib's atlas is grey+alpha (R = 255, G = coverage), uploaded as RG8 with a swizzle that samples (1, 1, 1, G).
        // The device has no swizzles (SDL3), so it becomes RGBA8 (255, 255, 255, coverage) here: the same texels.
        asset.Atlas = ExpandGrayAlpha(asset.Atlas);
        return asset;
    }

    /// <summary>
    /// A grey+alpha image as RGBA8 with exactly the texels raylib's RG8 swizzle (R, R, R, G) samples, byte for byte
    /// (raylib's <c>ImageFormat</c> converts through floats and may round). Frees <paramref name="image"/>; other formats
    /// are returned as they are.
    /// </summary>
    internal static Image ExpandGrayAlpha(Image image)
    {
        if (image.Format != PixelFormat.UncompressedGrayAlpha) return image;
        var count = image.Width * image.Height;
        var rgba = (byte*)Raylib.MemAlloc((uint)(count * 4));
        ExpandGrayAlpha(new ReadOnlySpan<byte>(image.Data, count * 2), new Span<byte>(rgba, count * 4));
        Raylib.UnloadImage(image);
        return new Image { Data = rgba, Width = image.Width, Height = image.Height, Mipmaps = 1, Format = PixelFormat.UncompressedR8G8B8A8 };
    }

    /// <summary>Grey+alpha pairs to RGBA (grey, grey, grey, alpha).</summary>
    internal static void ExpandGrayAlpha(ReadOnlySpan<byte> grayAlpha, Span<byte> rgba)
    {
        for (int i = 0, o = 0; i + 1 < grayAlpha.Length; i += 2, o += 4)
        {
            var g = grayAlpha[i];
            rgba[o] = g;
            rgba[o + 1] = g;
            rgba[o + 2] = g;
            rgba[o + 3] = grayAlpha[i + 1];
        }
    }

    public bool FinishOnMainThread(FontAsset asset, AssetLoadContext context)
    {
        if (!window.IsOpen)
            throw new InvalidOperationException("Fonts need the window: load them in app.OnStartup or in a system, not while building the app.");
        try
        {
            asset.Texture = GpuInterop.CreateTexture(asset.Atlas, TextureFormat.Rgba8, GpuInterop.WithFilter(new SamplerDesc(), asset.Filter, 1), context.Path);
        }
        finally
        {
            Raylib.UnloadImage(asset.Atlas);
            asset.Atlas = default;
        }
        var desc = GpuInterop.Device.Describe(asset.Texture);
        asset.Glyphs = TextRenderer.FromRaylib(asset.BaseSize, Padding, asset.GlyphCount, asset.RaylibGlyphs, asset.Recs,
            new TextureView(asset.Texture, desc.Width, desc.Height));
        return true;
    }

    public void Unload(FontAsset asset)
    {
        // What raylib's UnloadFont frees (glyph images, glyphs, recs), with the atlas texture on the device (destroyed
        // after the frame, so text queued with it this frame still draws).
        GpuInterop.Destroy(asset.Texture);
        if (asset.Atlas.Data != null) Raylib.UnloadImage(asset.Atlas);
        if (asset.RaylibGlyphs != null) Raylib.UnloadFontData(asset.RaylibGlyphs, asset.GlyphCount);
        if (asset.Recs != null) Raylib.MemFree(asset.Recs);
        asset.Texture = default;
        asset.Glyphs = null;
        asset.Atlas = default;
        asset.RaylibGlyphs = null;
        asset.Recs = null;
    }
}

/// <summary>
/// Loads fonts through the app's <see cref="AssetServer"/>. A resource added by <see cref="Client.ClientPlugin"/>.
/// Everything still loaded is freed at shutdown.
/// </summary>
/// <remarks>
/// <para>Each file and set of <see cref="FontOptions"/> is one asset (path <c>file?size=N&amp;glyphs=...</c>, or just
/// <c>file</c> for the defaults: 32 px, ASCII, bilinear). Each load adds a reference; <see cref="Release"/> drops one. With hot reload on, saving the font file reloads every size of it.</para>
/// <para>Text in a font that is still loading, failed, or was unloaded draws in the default font.</para>
/// <para>Load fonts once the window exists: in <c>app.OnStartup</c> callbacks or in systems.</para>
/// </remarks>
public sealed class Fonts
{
    private readonly Window _window;
    private readonly AssetServer _assets;
    private FontGlyphs? _default;
    private object? _defaultDevice;

    internal Fonts(Window window, AssetServer assets)
    {
        _window = window;
        _assets = assets;
        assets.Register(new FontLoader(window));
    }

    /// <summary>The built-in default font (a small pixel font). Same as <c>default(Font)</c>.</summary>
    public Font Default => default;

    /// <summary>
    /// Loads a TTF/OTF font rasterized at <paramref name="baseSize"/> pixels (ASCII glyphs) now, or returns the handle
    /// for the same file and size. Adds a reference. Fonts are bilinear-filtered so they scale smoothly. For other
    /// glyphs (accents, Cyrillic, Greek, CJK, symbols) use <see cref="Load(string, FontOptions)"/>.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be loaded as a font.</exception>
    /// <exception cref="NotSupportedException">The file isn't .ttf or .otf.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Font Load(string path, int baseSize = FontOptions.DefaultSize) => Load(path, new FontOptions { Size = baseSize });

    /// <summary>
    /// Loads a TTF/OTF font with the given size, glyph ranges and filter now, or returns the handle for the same file
    /// and options. Adds a reference. The asset's path records the options (<c>file?size=48&amp;glyphs=ascii,cyrillic</c>),
    /// so scenes save and reload them; the same file with other options is another asset.
    /// </summary>
    /// <remarks>
    /// Only the listed codepoints are rasterized; others draw as the font's fallback glyph (usually <c>?</c>). Text is
    /// drawn left to right, one glyph per codepoint: right-to-left scripts, bidirectional text and shaping (Arabic
    /// joining, Indic clusters, ligatures) are not supported. A big glyph set (thousands of CJK characters) makes a big
    /// atlas; prefer <see cref="UnicodeRanges.FromText"/> with the text the game actually shows.
    /// </remarks>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be loaded as a font.</exception>
    /// <exception cref="NotSupportedException">The file isn't .ttf or .otf.</exception>
    /// <exception cref="ArgumentException">The options are invalid (size not positive, an empty or reversed range).</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Font Load(string path, FontOptions options)
    {
        var key = Key(path, options);
        if (!_window.IsOpen)
            throw new InvalidOperationException("Fonts need the window: load them in app.OnStartup or in a system, not while building the app.");
        var id = _assets.LoadNow<FontAsset>(key);
        return new Font(id, options.Size);
    }

    /// <summary>
    /// Starts loading a font in the background and returns its handle at once. Adds a reference. Text in it draws in
    /// the default font until it is <see cref="LoadState.Loaded"/>.
    /// </summary>
    public Font LoadAsync(string path, int baseSize = FontOptions.DefaultSize) => LoadAsync(path, new FontOptions { Size = baseSize });

    /// <summary>Starts loading a font with options (see <see cref="Load(string, FontOptions)"/>) in the background. Adds a reference.</summary>
    public Font LoadAsync(string path, FontOptions options)
    {
        var id = _assets.Load<FontAsset>(Key(path, options));
        return new Font(id, options.Size);
    }

    /// <summary>The font's load state; <see cref="LoadState.Loaded"/> for the default font.</summary>
    public LoadState GetState(Font font) => font.IsDefault ? LoadState.Loaded : _assets.GetState(font.Id);

    /// <summary>The pixel size the font is rasterized at: its own once loaded, otherwise the handle's.</summary>
    public int GetBaseSize(Font font) =>
        font.Id > 0 && _assets.TryGet<FontAsset>(font.Id, out var asset) ? asset.BaseSize : font.BaseSize;

    /// <summary>Drops a reference added by <see cref="Load(string, FontOptions)"/> or <see cref="LoadAsync(string, FontOptions)"/>; the font is unloaded when none are left.</summary>
    public void Release(Font font)
    {
        if (font.Id > 0) _assets.Release(font.Id);
    }

    /// <summary>
    /// Frees a loaded font now, whatever its references. Text using it afterwards falls back to the default font. The
    /// default font can't be unloaded. Prefer <see cref="Release"/> when the font may be shared.
    /// </summary>
    public void Unload(Font font)
    {
        if (font.Id <= 0 || _assets.GetPath(font.Id) == null) return;
        while (_assets.GetRefCount(font.Id) > 0) _assets.Release(font.Id);
        _assets.Unpin(font.Id);
    }

    /// <summary>The size of <paramref name="text"/> drawn in <paramref name="font"/> at <paramref name="size"/> (line height).</summary>
    public Vector2 Measure(Font font, string text, float size)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TextRenderer.Measure(Glyphs(font), text, size, Spacing(font, size));
    }

    /// <summary>The font's glyphs: the default font's for id 0 and for fonts that aren't loaded.</summary>
    internal FontGlyphs Glyphs(Font font) =>
        font.Id > 0 && _assets.TryGet<FontAsset>(font.Id, out var asset) && asset.Glyphs != null ? asset.Glyphs : DefaultGlyphs();

    /// <summary>
    /// The built-in default font: raylib's, which <c>InitWindow</c> made (its glyphs copied, its atlas adopted on the
    /// device); empty without the window's GL device. Transitional until S11, when the default font becomes Yeti's.
    /// </summary>
    internal unsafe FontGlyphs DefaultGlyphs()
    {
        var device = GpuInterop.Gl;
        if (device == null) return FontGlyphs.Empty;
        if (_default != null && ReferenceEquals(_defaultDevice, device)) return _default;
        var font = Raylib.GetFontDefault();
        if (font.Texture.Id == 0) return FontGlyphs.Empty;
        _default = TextRenderer.FromRaylib(font.BaseSize, font.GlyphPadding, font.GlyphCount, font.Glyphs, font.Recs,
            new TextureView(GpuInterop.RaylibDefaultFontTexture(), font.Texture.Width, font.Texture.Height));
        _defaultDevice = device;
        return _default;
    }

    /// <summary>Letter spacing: what raylib's <c>DrawText</c> uses for the default font, none for loaded fonts.</summary>
    internal static float Spacing(Font font, float size) =>
        font.IsDefault ? MathF.Floor(MathF.Max(size, 10f) / 10f) : 0f;

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll() => _assets.UnloadAll<FontAsset>();

    private static string Key(string path, FontOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Size, nameof(options));
        return FontKey.Join(path, options);
    }
}
