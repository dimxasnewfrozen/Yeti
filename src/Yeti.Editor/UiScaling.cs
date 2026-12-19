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
/// <c>ImGui.NewFrame</c>), only when the scale changes; it allocates then, never per frame. The fonts are ImGui's
/// default font with Font Awesome 6 Free Solid merged in (embedded in this assembly, SIL OFL 1.1, D-073; the same
/// file and glyph range rlImGui-cs used), and the atlas is uploaded by <see cref="ImGuiRenderer"/>.
/// </remarks>
internal static unsafe class UiScaling
{
    /// <summary>ImGui's built-in font (ProggyClean) is designed for 13 px.</summary>
    private const float BaseFontPixels = 13f;

    /// <summary>The size the Font Awesome icons are merged in at, at scale 1 (rlImGui's).</summary>
    private const float BaseIconPixels = 11f;

    /// <summary>The icon glyph range: Font Awesome 6's private-use code points.</summary>
    public const ushort IconMin = 0xe005, IconMax = 0xf8ff;

    /// <summary>The embedded icon font's resource name.</summary>
    internal const string IconFontResource = "Yeti.Editor.Fonts.fa-solid-900.ttf";

    /// <summary>The smallest and largest scale applied.</summary>
    public const float Min = 0.25f, Max = 8f;

    private static ImGuiStyle _baseStyle;
    private static bool _haveBase;
    private static byte[]? _iconFont;
    private static ushort* _iconRanges;
    private static ImGuiRenderer? _renderer;

    /// <summary>The scale in effect: content scale × the overlay's and editor's UI scale × the editor zoom. 1 until applied.</summary>
    public static float Current { get; private set; } = 1f;

    /// <summary><paramref name="pixels"/> (a size at 100%) times <see cref="Current"/>.</summary>
    public static float Px(float pixels) => pixels * Current;

    /// <summary>
    /// Adds the fonts at scale 1 (ImGui's default font and the icons) and uploads the atlas with
    /// <paramref name="renderer"/> (null without a GPU: the atlas is built but not uploaded). Called once, right after
    /// the ImGui context is made.
    /// </summary>
    public static void Setup(ImGuiRenderer? renderer)
    {
        _renderer = renderer;
        var fonts = ImGui.GetIO().Fonts;
        fonts.AddFontDefault();
        AddIcons(fonts, BaseIconPixels);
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
        var config = ImGuiNative.ImFontConfig_ImFontConfig();
        config->SizePixels = MathF.Round(BaseFontPixels * scale); // whole pixels keep the bitmap-style font crisp
        fonts.AddFontDefault(config);
        ImGuiNative.ImFontConfig_destroy(config);
        AddIcons(fonts, MathF.Round(BaseIconPixels * scale));
        Upload(fonts);
    }

    /// <summary>Builds the atlas and uploads it (replacing the old texture), or just builds it without a renderer.</summary>
    private static void Upload(ImFontAtlasPtr fonts)
    {
        if (_renderer != null) _renderer.RebuildFontAtlas();
        else fonts.Build();
    }

    /// <summary>Whether the current context's first font (the default one, icons merged in) has a glyph for <paramref name="c"/>.</summary>
    internal static bool HasGlyph(ushort c) => ImGui.GetIO().Fonts.Fonts[0].FindGlyphNoFallback(c).NativePtr != null;

    /// <summary>The embedded Font Awesome font's bytes (read once).</summary>
    internal static byte[] IconFont()
    {
        if (_iconFont != null) return _iconFont;
        using var stream = typeof(UiScaling).Assembly.GetManifestResourceStream(IconFontResource)
            ?? throw new InvalidOperationException($"The editor's icon font ({IconFontResource}) isn't embedded.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return _iconFont = bytes;
    }

    /// <summary>Merges the Font Awesome icons into the default font, as rlImGui-cs's <c>Setup</c> did.</summary>
    private static void AddIcons(ImFontAtlasPtr fonts, float pixels)
    {
        var font = IconFont();
        if (_iconRanges == null)
        {
            _iconRanges = (ushort*)NativeMemory.Alloc(3, sizeof(ushort)); // lives as long as any atlas may use it
            _iconRanges[0] = IconMin;
            _iconRanges[1] = IconMax;
            _iconRanges[2] = 0;
        }
        var data = ImGui.MemAlloc((uint)font.Length); // the atlas owns and frees it (ImGui's allocator)
        Marshal.Copy(font, 0, data, font.Length);
        var config = ImGuiNative.ImFontConfig_ImFontConfig();
        config->MergeMode = 1;
        config->PixelSnapH = 1;
        config->FontDataOwnedByAtlas = 1;
        fonts.AddFontFromMemoryTTF(data, font.Length, pixels, config, (IntPtr)_iconRanges);
        ImGuiNative.ImFontConfig_destroy(config);
    }
}
