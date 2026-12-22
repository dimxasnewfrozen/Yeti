using System.Numerics;
using System.Runtime.CompilerServices;
using ImGuiNET;

namespace Yeti.Editor;

/// <summary>
/// The editor's look: every colour, size and spacing its panels use, in one place. <see cref="Apply"/> makes a theme
/// <see cref="Current"/> and writes it into ImGui's style; the panels read <see cref="Current"/> and hold no colours of
/// their own. The colours are <c>required</c>, so another theme is one more set of values that can't leave one out. The
/// viewport's drawing (gizmos, selection, grid) has its own, game-settable colours: <see cref="EditorColors"/>.
/// </summary>
/// <remarks>
/// <see cref="Text"/>, <see cref="Muted"/>, <see cref="Link"/> and the state colours have at least 4.5:1 contrast on
/// <see cref="Panel"/>, <see cref="Field"/> and <see cref="Raised"/>, and the <c>On*</c> colours on their fills
/// (<c>EditorThemeTests</c> checks it). Sizes are pixels at 100%: ImGui's are scaled by <see cref="UiScaling"/>, others go
/// through <see cref="UiScaling.Px"/>.
/// </remarks>
internal sealed class EditorTheme
{
    // ---------------------------------------------------------------- surfaces

    /// <summary>Behind and between the panels.</summary>
    public required Vector4 Back { get; init; }

    /// <summary>Panels, the toolbar and tab bars.</summary>
    public required Vector4 Panel { get; init; }

    /// <summary>Popups, menus, tooltips and plain buttons, one step above a panel.</summary>
    public required Vector4 Raised { get; init; }

    /// <summary>A hovered button, row or header.</summary>
    public required Vector4 Hover { get; init; }

    /// <summary>Input fields, asset tiles and the toolbar's groups, one step below a panel.</summary>
    public required Vector4 Field { get; init; }

    /// <summary>Separators and borders.</summary>
    public required Vector4 Line { get; init; }

    // ---------------------------------------------------------------- text and accents

    /// <summary>Normal text.</summary>
    public required Vector4 Text { get; init; }

    /// <summary>Secondary text: labels, hints, runtime-only entities, idle icons.</summary>
    public required Vector4 Muted { get; init; }

    /// <summary>The accent on panels: section icons, the active tab's line, the selection's bar.</summary>
    public required Vector4 Accent { get; init; }

    /// <summary>The accent as a fill under <see cref="OnAccent"/>: Play, the active tool.</summary>
    public required Vector4 AccentFill { get; init; }

    /// <summary>Text and icons on <see cref="AccentFill"/> and <see cref="StopFill"/>.</summary>
    public required Vector4 OnAccent { get; init; }

    /// <summary>A selected row, and the filled part of a slider; <see cref="Text"/> is readable on it.</summary>
    public required Vector4 Selection { get; init; }

    /// <summary>Clickable or linked names.</summary>
    public required Vector4 Link { get; init; }

    /// <summary>The Stop button while the game runs.</summary>
    public required Vector4 StopFill { get; init; }

    /// <summary>Errors (always with an icon or the word itself).</summary>
    public required Vector4 Error { get; init; }

    /// <summary>Warnings and things to keep an eye on.</summary>
    public required Vector4 Warning { get; init; }

    /// <summary>The coloured edges of X, Y, Z and W fields.</summary>
    public required Vector4 AxisX { get; init; }

    /// <inheritdoc cref="AxisX"/>
    public required Vector4 AxisY { get; init; }

    /// <inheritdoc cref="AxisX"/>
    public required Vector4 AxisZ { get; init; }

    /// <inheritdoc cref="AxisX"/>
    public required Vector4 AxisW { get; init; }

    /// <summary>The colour of component <paramref name="index"/> of a vector.</summary>
    public Vector4 Axis(int index) => index switch { 0 => AxisX, 1 => AxisY, 2 => AxisZ, _ => AxisW };

    // ---------------------------------------------------------------- drawing over the scene or an image

    /// <summary>Marks drawn over the scene (handles, anchors), whatever is behind them.</summary>
    public required Vector4 OverlayMark { get; init; }

    /// <summary>The dark edge around <see cref="OverlayMark"/>.</summary>
    public required Vector4 OverlayEdge { get; init; }

    /// <summary>A line over an image (sprite-sheet cells).</summary>
    public required Vector4 OverlayLine { get; init; }

    /// <summary>Behind images with transparent parts (the tile palette).</summary>
    public required Vector4 ImageBack { get; init; }

    /// <summary>The node canvas of the Animation Graph panel.</summary>
    public required GraphColors Graph { get; init; }

    // ---------------------------------------------------------------- sizes (pixels at 100%)

    /// <summary>The line height of text (Inter's em is about 0.83 of it).</summary>
    public float TextSize { get; init; } = 16f;

    /// <summary>The line height of a title (the hub).</summary>
    public float TitleSize { get; init; } = 26f;

    /// <summary>The size of the icons, and the width each takes in a row.</summary>
    public float IconSize { get; init; } = 12f;

    /// <inheritdoc cref="IconSize"/>
    public float IconWidth { get; init; } = 16f;

    /// <summary>The size of the icons on asset tiles.</summary>
    public float LargeIconSize { get; init; } = 20f;

    /// <summary>The text size of code (file previews): ImGui's built-in bitmap font, whose own size is 13.</summary>
    public float CodeSize { get; init; } = 13f;

    /// <summary>A row of the hierarchy and of the asset list.</summary>
    public float RowHeight { get; init; } = 21f;

    /// <summary>The toolbar, and the buttons in it.</summary>
    public float BarHeight { get; init; } = 34f;

    /// <inheritdoc cref="BarHeight"/>
    public float BarButton { get; init; } = 24f;

    /// <summary>The width of an icon-only button in the toolbar and in panel headers.</summary>
    public float IconButton { get; init; } = 26f;

    /// <summary>The bar that marks a selected row or an active toggle, and a field's coloured edge.</summary>
    public float MarkWidth { get; init; } = 2f;

    /// <summary>An asset tile's icon box.</summary>
    public Vector2 Tile { get; init; } = new(84f, 48f);

    /// <summary>The gap between tiles, toolbar groups and the hub's cards.</summary>
    public float Gap { get; init; } = 8f;

    /// <summary>The corners of fields, buttons and tiles.</summary>
    public float Rounding { get; init; } = 3f;

    /// <summary>The share of a panel's width the field labels take, and its limits.</summary>
    public (float Share, float Min, float Max) Labels { get; init; } = (0.38f, 64f, 170f);

    // ---------------------------------------------------------------- themes

    /// <summary>The theme in effect.</summary>
    public static EditorTheme Current { get; private set; } = null!; // set by the static constructor, after Graphite

    /// <summary>The default: neutral dark greys, dense, one blue accent.</summary>
    public static EditorTheme Graphite { get; } = new()
    {
        Back = Rgb(0x111215),
        Panel = Rgb(0x1c1d21),
        Raised = Rgb(0x26282d),
        Hover = Rgb(0x32353c),
        Field = Rgb(0x121316),
        Line = Rgb(0x2b2d33),
        Text = Rgb(0xd6d8de),
        Muted = Rgb(0x9195a0),
        Accent = Rgb(0x5b93f5),
        AccentFill = Rgb(0x2f6bd6),
        OnAccent = Rgb(0xffffff),
        Selection = Rgb(0x27395c),
        Link = Rgb(0x73b2ff),
        StopFill = Rgb(0xb3372f),
        Error = Rgb(0xff8078),
        Warning = Rgb(0xf2c14e),
        AxisX = Rgb(0xe5534b),
        AxisY = Rgb(0x57ab5a),
        AxisZ = Rgb(0x539bf5),
        AxisW = Rgb(0x9195a0),
        OverlayMark = new Vector4(1f, 1f, 1f, 0.92f),
        OverlayEdge = new Vector4(0f, 0f, 0f, 0.8f),
        OverlayLine = new Vector4(1f, 0.85f, 0.3f, 0.6f),
        ImageBack = Rgb(0x303030),
        Graph = GraphColors.Dark,
    };

    static EditorTheme() => Current = Graphite;

    /// <summary>
    /// ImGui's own light colours under this theme's names, for <see cref="DebugOverlayConfig.DarkTheme"/> = false: what
    /// that option showed before the editor had themes, with state colours dark enough to read on it.
    /// </summary>
    private static EditorTheme FromImGuiLight()
    {
        var c = ImGui.GetStyle().Colors;
        return new EditorTheme
        {
            Back = c[(int)ImGuiCol.MenuBarBg],
            Panel = c[(int)ImGuiCol.WindowBg],
            Raised = Rgb(0xdcdee3),
            Hover = Rgb(0xc9d6ea),
            Field = c[(int)ImGuiCol.FrameBg],
            Line = Rgb(0xc4c6cc),
            Text = c[(int)ImGuiCol.Text],
            Muted = Rgb(0x55585f),
            Accent = Rgb(0x1f5fc4),
            AccentFill = Rgb(0x1f5fc4),
            OnAccent = Rgb(0xffffff),
            Selection = Rgb(0xb9d2f7),
            Link = Rgb(0x1a52ab),
            StopFill = Rgb(0xb3372f),
            Error = Rgb(0xa32018),
            Warning = Rgb(0x744900),
            AxisX = Rgb(0xc93a32),
            AxisY = Rgb(0x2f8a36),
            AxisZ = Rgb(0x2f6bd6),
            AxisW = Rgb(0x55585f),
            OverlayMark = Graphite.OverlayMark,
            OverlayEdge = Graphite.OverlayEdge,
            OverlayLine = Graphite.OverlayLine,
            ImageBack = Graphite.ImageBack,
            Graph = GraphColors.Dark,
        };
    }

    /// <summary>
    /// Makes the dark theme (or ImGui's light colours) current and writes it to the ImGui style, sizes unscaled. Called
    /// once, before <see cref="UiScaling.CaptureBaseStyle"/>.
    /// </summary>
    public static void Apply(bool dark)
    {
        if (dark) ImGui.StyleColorsDark();
        else ImGui.StyleColorsLight();
        Current = dark ? Graphite : FromImGuiLight();
        Current.ApplyToStyle(ImGui.GetStyle());
    }

    /// <summary>Writes the theme into <paramref name="style"/>: every widget the panels and extensions draw follows it.</summary>
    private void ApplyToStyle(ImGuiStylePtr style)
    {
        style.WindowPadding = new Vector2(8, 8);
        style.FramePadding = new Vector2(7, 3);
        style.CellPadding = new Vector2(6, 3);
        style.ItemSpacing = new Vector2(6, 5);
        style.ItemInnerSpacing = new Vector2(6, 4);
        style.IndentSpacing = 15;
        style.ScrollbarSize = 11;
        style.GrabMinSize = 9;
        style.WindowBorderSize = 1;
        style.ChildBorderSize = 1;
        style.PopupBorderSize = 1;
        style.FrameBorderSize = 0;
        style.TabBorderSize = 0;
        style.TabBarBorderSize = 1;
        style.TabBarOverlineSize = 2;
        style.DockingSeparatorSize = 1;
        style.WindowRounding = 0;
        style.ChildRounding = Rounding;
        style.FrameRounding = Rounding;
        style.PopupRounding = Rounding + 1;
        style.ScrollbarRounding = Rounding;
        style.GrabRounding = Rounding;
        style.TabRounding = 0;
        style.WindowMenuButtonPosition = ImGuiDir.Right; // the tab bar's own menu (Hide Tab Bar), out of the first tab's way
        style.DisabledAlpha = 0.65f;

        var none = Panel with { W = 0f };
        Set(ImGuiCol.Text, Text);
        Set(ImGuiCol.TextDisabled, Muted);
        Set(ImGuiCol.WindowBg, Panel);
        Set(ImGuiCol.ChildBg, none);
        Set(ImGuiCol.PopupBg, Raised);
        Set(ImGuiCol.Border, Line);
        Set(ImGuiCol.BorderShadow, none);
        Set(ImGuiCol.FrameBg, Field);
        Set(ImGuiCol.FrameBgHovered, Hover);
        Set(ImGuiCol.FrameBgActive, Selection);
        Set(ImGuiCol.TitleBg, Panel);
        Set(ImGuiCol.TitleBgActive, Panel);
        Set(ImGuiCol.TitleBgCollapsed, Panel);
        Set(ImGuiCol.MenuBarBg, Panel);
        Set(ImGuiCol.ScrollbarBg, none);
        Set(ImGuiCol.ScrollbarGrab, Hover);
        Set(ImGuiCol.ScrollbarGrabHovered, Muted);
        Set(ImGuiCol.ScrollbarGrabActive, Accent);
        Set(ImGuiCol.CheckMark, Accent);
        Set(ImGuiCol.SliderGrab, Accent);
        Set(ImGuiCol.SliderGrabActive, Text);
        Set(ImGuiCol.Button, Raised);
        Set(ImGuiCol.ButtonHovered, Hover);
        Set(ImGuiCol.ButtonActive, Selection);
        Set(ImGuiCol.Header, Selection);
        Set(ImGuiCol.HeaderHovered, Hover);
        Set(ImGuiCol.HeaderActive, Selection);
        Set(ImGuiCol.Separator, Line);
        Set(ImGuiCol.SeparatorHovered, Accent);
        Set(ImGuiCol.SeparatorActive, Accent);
        Set(ImGuiCol.ResizeGrip, Line);
        Set(ImGuiCol.ResizeGripHovered, Accent);
        Set(ImGuiCol.ResizeGripActive, Accent);
        Set(ImGuiCol.TabHovered, Hover);
        Set(ImGuiCol.Tab, Panel);
        Set(ImGuiCol.TabSelected, Raised);
        Set(ImGuiCol.TabSelectedOverline, Accent);
        Set(ImGuiCol.TabDimmed, Panel);
        Set(ImGuiCol.TabDimmedSelected, Raised);
        Set(ImGuiCol.TabDimmedSelectedOverline, Accent);
        Set(ImGuiCol.DockingPreview, Accent with { W = 0.5f });
        Set(ImGuiCol.DockingEmptyBg, Back);
        Set(ImGuiCol.PlotLines, Accent);
        Set(ImGuiCol.PlotLinesHovered, Text);
        Set(ImGuiCol.PlotHistogram, Selection); // progress bars have text on them
        Set(ImGuiCol.PlotHistogramHovered, Accent);
        Set(ImGuiCol.TableHeaderBg, Raised);
        Set(ImGuiCol.TableBorderStrong, Line);
        Set(ImGuiCol.TableBorderLight, Line);
        Set(ImGuiCol.TableRowBg, none);
        Set(ImGuiCol.TableRowBgAlt, Text with { W = 0.03f });
        Set(ImGuiCol.TextLink, Link);
        Set(ImGuiCol.TextSelectedBg, Accent with { W = 0.4f });
        Set(ImGuiCol.DragDropTarget, Accent);
        Set(ImGuiCol.NavCursor, Accent);
        Set(ImGuiCol.ModalWindowDimBg, Back with { W = 0.6f });

        void Set(ImGuiCol color, Vector4 value) => style.Colors[(int)color] = value;
    }

    /// <summary>An opaque colour from <c>0xRRGGBB</c>.</summary>
    internal static Vector4 Rgb(uint rgb) => new((rgb >> 16 & 255) / 255f, (rgb >> 8 & 255) / 255f, (rgb & 255) / 255f, 1f);

    /// <summary>
    /// The WCAG contrast ratio of two opaque colours, 1 to 21: 4.5 is the least for normal text.
    /// </summary>
    internal static float Contrast(Vector4 a, Vector4 b)
    {
        float la = Luminance(a), lb = Luminance(b);
        return (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f);

        static float Luminance(Vector4 c) => 0.2126f * Linear(c.X) + 0.7152f * Linear(c.Y) + 0.0722f * Linear(c.Z);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static float Linear(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    }
}

/// <summary>The Animation Graph canvas's colours (the AI and Dialogue packages' canvases use the same background and text).</summary>
internal sealed class GraphColors
{
    public required Color Back { get; init; }
    public required Color Grid { get; init; }
    public required Color Node { get; init; }
    public required Color TreeNode { get; init; }
    public required Color Border { get; init; }
    public required Color Selected { get; init; }
    public required Color Active { get; init; }
    public required Color Next { get; init; }
    public required Color AnyState { get; init; }
    public required Color Entry { get; init; }
    public required Color Edge { get; init; }
    public required Color Text { get; init; }
    public required Color Dim { get; init; }
    public required Color Warning { get; init; }

    /// <summary>For a dark theme. The canvas is dark in ImGui's light colours too, as the extensions' canvases are.</summary>
    public static GraphColors Dark { get; } = new()
    {
        Back = new Color(30, 32, 38),
        Grid = new Color(44, 47, 55),
        Node = new Color(58, 64, 78),
        TreeNode = new Color(52, 74, 84),
        Border = new Color(110, 118, 135),
        Selected = new Color(255, 196, 64),
        Active = new Color(160, 82, 18),
        Next = new Color(250, 220, 90),
        AnyState = new Color(70, 92, 140),
        Entry = new Color(52, 108, 62),
        Edge = new Color(170, 176, 190),
        Text = new Color(235, 235, 240),
        Dim = new Color(150, 150, 160),
        Warning = new Color(255, 120, 100),
    };
}
