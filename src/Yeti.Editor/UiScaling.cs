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
/// <c>rlImGui.Begin</c>), only when the scale changes; it allocates then, never per frame.
/// </remarks>
internal static unsafe class UiScaling
{
    /// <summary>ImGui's built-in font (ProggyClean) is designed for 13 px.</summary>
    private const float BaseFontPixels = 13f;

    /// <summary>The size rlImGui merges its Font Awesome icons in at, at scale 1.</summary>
    private const float BaseIconPixels = 11f;

    /// <summary>The smallest and largest scale applied.</summary>
    public const float Min = 0.25f, Max = 8f;

    private static ImGuiStyle _baseStyle;
    private static bool _haveBase;
    private static byte[]? _iconFont;
    private static ushort* _iconRanges;

    /// <summary>The scale in effect: content scale × the overlay's and editor's UI scale × the editor zoom. 1 until applied.</summary>
    public static float Current { get; private set; } = 1f;

    /// <summary><paramref name="pixels"/> (a size at 100%) times <see cref="Current"/>.</summary>
    public static float Px(float pixels) => pixels * Current;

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
    /// <c>NewFrame</c>/<c>Render</c>, with the raylib window open.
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
        rlImGui_cs.rlImGui.ReloadFonts(); // builds the atlas, uploads it and frees the old texture
    }

    /// <summary>Merges rlImGui's Font Awesome icons into the default font, as <c>rlImGui.Setup</c> does.</summary>
    private static void AddIcons(ImFontAtlasPtr fonts, float pixels)
    {
        if (!rlImGui_cs.rlImGui.LoadFontAwesome) return;
        if (_iconFont == null)
        {
            // rlImGui keeps the font internal; read it once. If a future rlImGui moves it, the icons are just left out.
            var field = typeof(IconFonts.FontAwesome6).GetField("IconFontData",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            _iconFont = field?.GetValue(null) is string base64 ? Convert.FromBase64String(base64) : [];
        }
        if (_iconFont.Length == 0) return;
        if (_iconRanges == null)
        {
            _iconRanges = (ushort*)NativeMemory.Alloc(3, sizeof(ushort)); // lives as long as the atlas may use it
            _iconRanges[0] = (ushort)IconFonts.FontAwesome6.IconMin;
            _iconRanges[1] = (ushort)IconFonts.FontAwesome6.IconMax16;
            _iconRanges[2] = 0;
        }
        var data = ImGui.MemAlloc((uint)_iconFont.Length); // the atlas owns and frees it (ImGui's allocator)
        Marshal.Copy(_iconFont, 0, data, _iconFont.Length);
        var config = ImGuiNative.ImFontConfig_ImFontConfig();
        config->MergeMode = 1;
        config->PixelSnapH = 1;
        config->FontDataOwnedByAtlas = 1;
        fonts.AddFontFromMemoryTTF(data, _iconFont.Length, pixels, config, (IntPtr)_iconRanges);
        ImGuiNative.ImFontConfig_destroy(config);
    }
}
