using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;

namespace Yeti.Editor;

/// <summary>
/// Scales Dear ImGui for the display: rebuilds the font atlas at the scaled pixel size (sharp text, not a stretched
/// texture) and scales the style's sizes from a saved unscaled copy, so applying a scale is idempotent. Also the scale
/// the editor's viewport drawing (gizmos, handles, pick radii, grid lines) multiplies its pixel sizes by.
/// </summary>
/// <remarks>
/// Dear ImGui has one global context, so this is static. <see cref="Apply"/> runs between frames (before
/// <c>ImGui.NewFrame</c>), only when the scale changes; it allocates then, never per frame. Text is Inter (Regular, and
/// SemiBold for names and titles) with Font Awesome 6 Free Solid merged into the Regular; code previews use ImGui's
/// built-in fixed-width font. The font files are embedded in this assembly (SIL OFL 1.1, D-073), the sizes come from
/// <see cref="EditorTheme"/>, and the atlas is uploaded by <see cref="ImGuiRenderer"/>. Glyphs are rasterized at whole
/// pixel sizes and advance by whole pixels, so text is sharp at every scale. Inter's digits all get one width, so
/// numbers line up in columns and don't jitter while they change.
/// </remarks>
internal static unsafe class UiScaling
{
    /// <summary>The icon glyph range: Font Awesome 6's private-use code points.</summary>
    public const ushort IconMin = 0xe005, IconMax = 0xf8ff;

    /// <summary>The embedded icon font's resource name.</summary>
    internal const string IconFontResource = "Yeti.Editor.Fonts.fa-solid-900.ttf";

    /// <summary>The embedded text fonts' resource names (Inter 4.1).</summary>
    internal const string TextFontResource = "Yeti.Editor.Fonts.Inter-Regular.ttf", BoldFontResource = "Yeti.Editor.Fonts.Inter-SemiBold.ttf";

    /// <summary>Inter's widest digit as a share of the line height, per weight.</summary>
    private const float DigitWidth = 1323f / 2478f, BoldDigitWidth = 1364f / 2478f;

    /// <summary>The smallest and largest scale applied.</summary>
    public const float Min = 0.25f, Max = 8f;

    private static ImGuiStyle _baseStyle;
    private static bool _haveBase;
    private static readonly Dictionary<string, (IntPtr Data, int Length)> FontFiles = new();
    private static ushort* _iconRanges, _largeIconRanges, _textRanges, _digitRanges;
    private static ImGuiRenderer? _renderer;

    /// <summary>The scale in effect: content scale × the overlay's and editor's UI scale × the editor zoom. 1 until applied.</summary>
    public static float Current { get; private set; } = 1f;

    /// <summary>SemiBold at the text size: names, section titles.</summary>
    public static ImFontPtr Bold { get; private set; }

    /// <summary>SemiBold at the title size (the hub), with the large icons (<see cref="Icons.Large"/>) merged in.</summary>
    public static ImFontPtr Title { get; private set; }

    /// <summary>The fixed-width font, for code.</summary>
    public static ImFontPtr Code { get; private set; }

    /// <summary><paramref name="pixels"/> (a size at 100%) times <see cref="Current"/>.</summary>
    public static float Px(float pixels) => pixels * Current;

    /// <summary>
    /// Adds the fonts at scale 1 and uploads the atlas with
    /// <paramref name="renderer"/> (null without a GPU: the atlas is built but not uploaded). Called once, right after
    /// the ImGui context is made.
    /// </summary>
    public static void Setup(ImGuiRenderer? renderer)
    {
        _renderer = renderer;
        var fonts = ImGui.GetIO().Fonts;
        AddFonts(fonts, 1f);
        Upload(fonts);
    }

    /// <summary>Forgets the renderer (at shutdown).</summary>
    public static void Shutdown() => _renderer = null;

    /// <summary>Saves the unscaled style. Called once, right after the ImGui context is set up.</summary>
    public static void CaptureBaseStyle()
    {
        _baseStyle = *ImGui.GetStyle().NativePtr;
        _haveBase = true;
        Current = 1f;
    }

    /// <summary>Whether <paramref name="scale"/> (clamped) differs from <see cref="Current"/>.</summary>
    public static bool Differs(float scale) => MathF.Abs(Math.Clamp(scale, Min, Max) - Current) > 0.001f;

    /// <summary>
    /// Scales the style and rebuilds the fonts for <paramref name="scale"/>. Call between frames, outside
    /// <c>NewFrame</c>/<c>Render</c> (inside a device frame, outside its passes: the atlas upload is recorded there).
    /// </summary>
    public static void Apply(float scale)
    {
        if (!_haveBase) return;
        scale = Math.Clamp(scale, Min, Max);
        Current = scale;

        // Sizes from the unscaled copy (no compounding); the colours stay whatever they are now.
        var style = ImGui.GetStyle().NativePtr;
        var scaled = _baseStyle;
        var colors = sizeof(Vector4) * (int)ImGuiCol.COUNT;
        Buffer.MemoryCopy(&style->Colors_0, &scaled.Colors_0, colors, colors);
        *style = scaled;
        ImGui.GetStyle().ScaleAllSizes(scale);

        var fonts = ImGui.GetIO().Fonts;
        fonts.Clear();
        AddFonts(fonts, scale);
        Upload(fonts);
    }

    /// <summary>Builds the atlas and uploads it (replacing the old texture), or just builds it without a renderer.</summary>
    private static void Upload(ImFontAtlasPtr fonts)
    {
        if (_renderer != null) _renderer.RebuildFontAtlas();
        else fonts.Build();
    }

    /// <summary>Whether the current context's first font (Inter Regular, icons merged in) has a glyph for <paramref name="c"/>.</summary>
    internal static bool HasGlyph(ushort c) => HasGlyph(ImGui.GetIO().Fonts.Fonts[0], c);

    /// <summary>Whether <paramref name="font"/> has a glyph for <paramref name="c"/>.</summary>
    internal static bool HasGlyph(ImFontPtr font, ushort c) => font.FindGlyphNoFallback(c).NativePtr != null;

    /// <summary>
    /// The four fonts at <paramref name="scale"/>, each at a whole pixel size. The first one is ImGui's default: Inter
    /// Regular with the icons merged in.
    /// </summary>
    private static void AddFonts(ImFontAtlasPtr fonts, float scale)
    {
        var theme = EditorTheme.Current;
        if (_iconRanges == null)
        {
            // Latin-1 as ImGui's built-in font had, plus typographic punctuation, arrows and a few signs.
            _textRanges = Ranges(0x20, 0x2f, 0x3a, 0xff, 0x2010, 0x2027, 0x2030, 0x203a, 0x20ac, 0x20ac, 0x2122, 0x2122,
                0x2190, 0x2193, 0x2212, 0x2212, 0x2248, 0x2248, 0x2260, 0x2265);
            _digitRanges = Ranges('0', '9');
            _iconRanges = Ranges(IconMin, IconMax);
            var large = new ushort[Icons.Large.Length * 2];
            for (var i = 0; i < large.Length; i++) large[i] = Icons.Large[i / 2]; // each its own range
            _largeIconRanges = Ranges(large);
        }
        var text = Pixels(theme.TextSize * scale);
        AddText(fonts, TextFontResource, text, DigitWidth);
        AddIcons(fonts, Pixels(theme.IconSize * scale), Pixels(theme.IconWidth * scale), _iconRanges);
        Bold = AddText(fonts, BoldFontResource, text, BoldDigitWidth);
        Title = AddText(fonts, BoldFontResource, Pixels(theme.TitleSize * scale), BoldDigitWidth);
        AddIcons(fonts, Pixels(theme.LargeIconSize * scale), 0f, _largeIconRanges);

        var config = ImGuiNative.ImFontConfig_ImFontConfig();
        config->SizePixels = Pixels(theme.CodeSize * scale);
        Code = fonts.AddFontDefault(config);
        ImGuiNative.ImFontConfig_destroy(config);
    }

    private static float Pixels(float size) => MathF.Max(1f, MathF.Round(size));

    /// <summary>One Inter weight: the letters, then the digits merged in at one shared width.</summary>
    private static ImFontPtr AddText(ImFontAtlasPtr fonts, string resource, float pixels, float digitWidth)
    {
        var (data, length) = FontFile(resource);
        var config = Config();
        var font = fonts.AddFontFromMemoryTTF(data, length, pixels, config, (IntPtr)_textRanges);
        config->MergeMode = 1;
        config->GlyphMinAdvanceX = config->GlyphMaxAdvanceX = MathF.Ceiling(digitWidth * pixels);
        fonts.AddFontFromMemoryTTF(data, length, pixels, config, (IntPtr)_digitRanges);
        ImGuiNative.ImFontConfig_destroy(config);
        return font;
    }

    /// <summary>Merges Font Awesome icons into the font added last, each centred in at least <paramref name="width"/> so rows line up.</summary>
    private static void AddIcons(ImFontAtlasPtr fonts, float pixels, float width, ushort* ranges)
    {
        var (data, length) = FontFile(IconFontResource);
        var config = Config();
        config->MergeMode = 1;
        config->GlyphMinAdvanceX = width;
        fonts.AddFontFromMemoryTTF(data, length, pixels, config, (IntPtr)ranges);
        ImGuiNative.ImFontConfig_destroy(config);
    }

    /// <summary>
    /// The atlas is sampled with nearest filtering, so glyphs are rasterized once per screen pixel (no oversampling) and
    /// start on whole pixels.
    /// </summary>
    private static ImFontConfig* Config()
    {
        var config = ImGuiNative.ImFontConfig_ImFontConfig();
        config->PixelSnapH = 1;
        config->OversampleH = config->OversampleV = 1;
        config->FontDataOwnedByAtlas = 0; // FontFile keeps the bytes for every rebuild
        return config;
    }

    /// <summary>A zero-ended glyph range list from first, last pairs. Never freed: any atlas may use it.</summary>
    private static ushort* Ranges(params ReadOnlySpan<ushort> pairs)
    {
        var list = (ushort*)NativeMemory.AllocZeroed((nuint)pairs.Length + 1, sizeof(ushort));
        pairs.CopyTo(new Span<ushort>(list, pairs.Length));
        return list;
    }

    /// <summary>An embedded font file in native memory: read once and kept, since every rebuild of the atlas reads it.</summary>
    internal static (IntPtr Data, int Length) FontFile(string resource)
    {
        if (FontFiles.TryGetValue(resource, out var file)) return file;
        using var stream = typeof(UiScaling).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The editor's font {resource} isn't embedded.");
        var length = (int)stream.Length;
        var data = (byte*)NativeMemory.Alloc((nuint)length);
        stream.ReadExactly(new Span<byte>(data, length));
        return FontFiles[resource] = ((IntPtr)data, length);
    }
}
