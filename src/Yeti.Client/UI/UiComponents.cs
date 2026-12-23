using System.Numerics;
using Yeti.Graphics;
using Yeti.Scenes;

namespace Yeti.UI;

/// <summary>How a <see cref="UiCanvas"/> maps its layout units to screen pixels.</summary>
public enum UiScaleMode
{
    /// <summary>One layout unit is one screen pixel, whatever the window size.</summary>
    ConstantPixel,

    /// <summary>
    /// Layout units are scaled so <see cref="UiCanvas.ReferenceResolution"/> fits the window, blending between
    /// matching the width and the height by <see cref="UiCanvas.Match"/>.
    /// </summary>
    ScaleWithScreen,

    /// <summary>
    /// Layout units are scaled so that all of <see cref="UiCanvas.ReferenceResolution"/> is always on the screen, whatever its
    /// shape: for menus that need their whole size.
    /// </summary>
    Fit,
}

/// <summary>
/// Makes an entity the root of a game UI. Its children (entities with <see cref="UiRect"/>) lay out inside the whole
/// window. Canvases draw in <see cref="Phase.RenderUI"/>, sorted by <see cref="SortOrder"/>.
/// </summary>
/// <remarks>
/// Create it with <c>new UiCanvas()</c> or an object initializer, which run the defaults (1280x720 reference,
/// <see cref="UiScaleMode.ScaleWithScreen"/>, match 0.5). <c>default(UiCanvas)</c> is constant-pixel.
/// A canvas parented under another UI element is laid out as a child of it, filling it when it has no <see cref="UiRect"/>.
/// Focus navigation stays on the topmost canvas (highest <see cref="SortOrder"/>) that has an enabled widget.
/// </remarks>
public struct UiCanvas : IComponent
{
    /// <summary>The window size the layout was designed for, in layout units.</summary>
    public Vector2 ReferenceResolution;

    /// <summary>How layout units map to pixels.</summary>
    public UiScaleMode Mode;

    /// <summary>
    /// With <see cref="UiScaleMode.ScaleWithScreen"/>: 0 scales by the width ratio, 1 by the height ratio, and values
    /// between blend the two logarithmically (as Unity's Canvas Scaler does).
    /// </summary>
    [Range(0, 1)]
    public float Match;

    /// <summary>Draw order between canvases: higher draws later, on top, and is hit first by the pointer.</summary>
    public int SortOrder;

    /// <summary>Creates a canvas scaling a 1280x720 reference layout with the screen, matching width and height equally.</summary>
    public UiCanvas()
    {
        ReferenceResolution = new Vector2(1280, 720);
        Mode = UiScaleMode.ScaleWithScreen;
        Match = 0.5f;
    }
}

/// <summary>
/// The rectangle of a UI element, relative to its parent's, in the style of Unity's RectTransform. Coordinates are
/// layout units, y-down: (0, 0) is the parent's top-left corner and (1, 1) its bottom-right.
/// </summary>
/// <remarks>
/// <para>The element's top-left corner is the parent point at <see cref="AnchorMin"/> plus <see cref="OffsetMin"/>; its
/// bottom-right corner is the parent point at <see cref="AnchorMax"/> plus <see cref="OffsetMax"/>. Equal anchors give a
/// fixed size (<c>OffsetMax - OffsetMin</c>); anchors apart stretch with the parent.</para>
/// <para>Inside a <see cref="UiStack"/> the stack places the element and the anchors only decide its size. Use the
/// presets (<see cref="Center"/>, <see cref="Stretch"/>, <see cref="TopLeft"/>, ...) to build one.</para>
/// </remarks>
public struct UiRect : IComponent
{
    /// <summary>Normalized parent point the top-left corner hangs from.</summary>
    public Vector2 AnchorMin;

    /// <summary>Normalized parent point the bottom-right corner hangs from.</summary>
    public Vector2 AnchorMax;

    /// <summary>Offset of the top-left corner from the <see cref="AnchorMin"/> point, in layout units.</summary>
    public Vector2 OffsetMin;

    /// <summary>Offset of the bottom-right corner from the <see cref="AnchorMax"/> point, in layout units.</summary>
    public Vector2 OffsetMax;

    /// <summary>
    /// The normalized point of the element that <see cref="Anchored"/> positions and that <see cref="WithSize"/> keeps
    /// in place: (0, 0) top-left, (0.5, 0.5) center.
    /// </summary>
    public Vector2 Pivot;

    /// <summary>The element's size when both anchors are equal: <c>OffsetMax - OffsetMin</c>.</summary>
    public readonly Vector2 Size => OffsetMax - OffsetMin;

    /// <summary>
    /// An element of <paramref name="size"/> anchored to one parent point, with its <paramref name="pivot"/> point
    /// (default: the anchor) placed <paramref name="position"/> away from the anchor.
    /// </summary>
    public static UiRect Anchored(Vector2 anchor, Vector2 position, Vector2 size, Vector2? pivot = null)
    {
        var p = pivot ?? anchor;
        var min = position - p * size;
        return new UiRect { AnchorMin = anchor, AnchorMax = anchor, OffsetMin = min, OffsetMax = min + size, Pivot = p };
    }

    /// <summary>Fills the parent, inset by <paramref name="margins"/> (left, top, right, bottom).</summary>
    public static UiRect Stretch(Vector4 margins = default) => new()
    {
        AnchorMin = Vector2.Zero,
        AnchorMax = Vector2.One,
        OffsetMin = new Vector2(margins.X, margins.Y),
        OffsetMax = new Vector2(-margins.Z, -margins.W),
        Pivot = new Vector2(0.5f),
    };

    /// <summary>Spans the parent's width at a fixed <paramref name="height"/>, <paramref name="top"/> units from its top.</summary>
    public static UiRect StretchHorizontal(float height, float top = 0f) => new()
    {
        AnchorMin = Vector2.Zero,
        AnchorMax = new Vector2(1, 0),
        OffsetMin = new Vector2(0, top),
        OffsetMax = new Vector2(0, top + height),
        Pivot = new Vector2(0.5f, 0),
    };

    /// <summary>Centered in the parent, moved by <paramref name="offset"/>.</summary>
    public static UiRect Center(Vector2 size, Vector2 offset = default) => Anchored(new Vector2(0.5f), offset, size);

    /// <summary>Anchored to the parent's top-left corner.</summary>
    public static UiRect TopLeft(Vector2 position, Vector2 size) => Anchored(Vector2.Zero, position, size);

    /// <summary>Anchored to the middle of the parent's top edge.</summary>
    public static UiRect TopCenter(Vector2 position, Vector2 size) => Anchored(new Vector2(0.5f, 0), position, size);

    /// <summary>Anchored to the parent's top-right corner; <paramref name="position"/> is measured from it.</summary>
    public static UiRect TopRight(Vector2 position, Vector2 size) => Anchored(new Vector2(1, 0), position, size);

    /// <summary>Anchored to the parent's bottom-left corner.</summary>
    public static UiRect BottomLeft(Vector2 position, Vector2 size) => Anchored(new Vector2(0, 1), position, size);

    /// <summary>Anchored to the middle of the parent's bottom edge.</summary>
    public static UiRect BottomCenter(Vector2 position, Vector2 size) => Anchored(new Vector2(0.5f, 1), position, size);

    /// <summary>Anchored to the parent's bottom-right corner.</summary>
    public static UiRect BottomRight(Vector2 position, Vector2 size) => Anchored(Vector2.One, position, size);

    /// <summary>A fixed size and no position, for children of a <see cref="UiStack"/>.</summary>
    public static UiRect Sized(Vector2 size) => TopLeft(Vector2.Zero, size);

    /// <summary>
    /// This rect with a new fixed size, keeping its <see cref="Pivot"/> point where it is. Only meaningful with equal
    /// anchors.
    /// </summary>
    public readonly UiRect WithSize(Vector2 size)
    {
        var pivotPoint = OffsetMin + Pivot * Size;
        var r = this;
        r.OffsetMin = pivotPoint - Pivot * size;
        r.OffsetMax = r.OffsetMin + size;
        return r;
    }
}

/// <summary>A direction children are laid out in, or a slider runs along.</summary>
public enum UiAxis
{
    /// <summary>Left to right.</summary>
    Horizontal,

    /// <summary>Top to bottom.</summary>
    Vertical,
}

/// <summary>Where content sits along an axis when it doesn't fill the space.</summary>
public enum UiAlignment
{
    /// <summary>Left or top.</summary>
    Start,

    /// <summary>Centered.</summary>
    Center,

    /// <summary>Right or bottom.</summary>
    End,
}

/// <summary>
/// Lays out the entity's <see cref="UiRect"/> children one after another along <see cref="Axis"/>, in child order.
/// </summary>
/// <remarks>
/// Each child's length along the axis is its <see cref="UiLayoutElement.PreferredSize"/> if set, otherwise the size
/// its <see cref="UiRect"/> resolves to inside the stack's padded area; it is never below
/// <see cref="UiLayoutElement.MinSize"/>. With <see cref="ControlChildSize"/>, children fill the cross axis and share
/// leftover length by <see cref="UiLayoutElement.Flexible"/>. Children don't size the stack itself.
/// </remarks>
public struct UiStack : IComponent
{
    /// <summary>The layout direction.</summary>
    public UiAxis Axis;

    /// <summary>Gap between consecutive children, in layout units.</summary>
    public float Spacing;

    /// <summary>Inner padding: left, top, right, bottom.</summary>
    public Vector4 Padding;

    /// <summary>
    /// Where the children sit along the axis when they don't fill it, and across it when they don't fill that.
    /// </summary>
    public UiAlignment Alignment;

    /// <summary>Stretch children across the cross axis and grow flexible children along the axis.</summary>
    public bool ControlChildSize;

    /// <summary>Creates a stack.</summary>
    public UiStack(UiAxis axis, float spacing = 0f, UiAlignment alignment = UiAlignment.Start, bool controlChildSize = false)
    {
        Axis = axis;
        Spacing = spacing;
        Alignment = alignment;
        ControlChildSize = controlChildSize;
    }
}

/// <summary>Optional size hints for a child of a <see cref="UiStack"/>. Zero components mean "no hint".</summary>
public struct UiLayoutElement : IComponent
{
    /// <summary>The smallest size the stack may give the element.</summary>
    public Vector2 MinSize;

    /// <summary>The size the stack gives the element; overrides the <see cref="UiRect"/> size where non-zero.</summary>
    public Vector2 PreferredSize;

    /// <summary>
    /// Relative share of leftover length along the stack's axis, when the stack controls child size (0 = none).
    /// </summary>
    public Vector2 Flexible;
}

/// <summary>
/// The element's rectangle in window pixels, written every frame by the UI layout in <see cref="Phase.PostUpdate"/>.
/// Read-only for games; not saved in scenes.
/// </summary>
[Transient]
public struct UiComputedRect : IComponent
{
    /// <summary>The rectangle in window pixels, top-left origin.</summary>
    public Rect Rect;

    /// <summary>The canvas scale: window pixels per layout unit.</summary>
    public float Scale;
}

/// <summary>A filled rectangle, or a texture stretched or 9-sliced over the element's rectangle.</summary>
/// <remarks>Blocks the pointer by default (see <see cref="UiBlocker"/>).</remarks>
public struct UiPanel : IComponent
{
    /// <summary>Fill color, or the tint of <see cref="Texture"/>.</summary>
    public Color Color;

    /// <summary>Optional texture; invalid (the default) draws a plain rectangle.</summary>
    public Texture Texture;

    /// <summary>
    /// 9-slice borders in texture pixels (left, top, right, bottom). Corners keep their size (times the canvas scale),
    /// edges stretch along one axis and the middle stretches both ways. Zero stretches the whole texture.
    /// </summary>
    public Vector4 NineSlice;

    /// <summary>Creates a plain colored panel.</summary>
    public UiPanel(Color color) => Color = color;

    /// <summary>Creates a textured panel, 9-sliced by <paramref name="nineSlice"/> borders.</summary>
    public UiPanel(Texture texture, Vector4 nineSlice, Color? tint = null)
    {
        Texture = texture;
        NineSlice = nineSlice;
        Color = tint ?? Color.White;
    }
}

/// <summary>A texture (or part of one) drawn over the element's rectangle.</summary>
public struct UiImage : IComponent
{
    /// <summary>The texture to draw.</summary>
    public Texture Texture;

    /// <summary>The part of the texture to draw, in texture pixels; empty draws all of it.</summary>
    public Rect Source;

    /// <summary>Tint; <c>default</c> is transparent, so use the constructor.</summary>
    public Color Tint;

    /// <summary>Fit inside the rectangle keeping the aspect ratio, centered, instead of stretching.</summary>
    public bool PreserveAspect;

    /// <summary>Creates a white-tinted image of the whole texture.</summary>
    public UiImage(Texture texture, bool preserveAspect = false)
    {
        Texture = texture;
        Tint = Color.White;
        PreserveAspect = preserveAspect;
    }
}

/// <summary>Where text sits inside its rectangle.</summary>
public enum TextAlign
{
    /// <summary>Top-left.</summary>
    TopLeft,
    /// <summary>Top, centered horizontally.</summary>
    Top,
    /// <summary>Top-right.</summary>
    TopRight,
    /// <summary>Left, centered vertically.</summary>
    Left,
    /// <summary>Centered both ways.</summary>
    Center,
    /// <summary>Right, centered vertically.</summary>
    Right,
    /// <summary>Bottom-left.</summary>
    BottomLeft,
    /// <summary>Bottom, centered horizontally.</summary>
    Bottom,
    /// <summary>Bottom-right.</summary>
    BottomRight,
}

/// <summary>
/// Text drawn inside the element's rectangle (after its panel, button or image). On a <see cref="UiTextField"/> only
/// its font, size and color are used; on a <see cref="UiToggle"/> it is the label, right of the box.
/// </summary>
/// <remarks>Drawing allocates nothing; keep the same string instance while the text doesn't change.</remarks>
public struct UiText : IComponent
{
    /// <summary>The text; may contain newlines.</summary>
    public string? Text;

    /// <summary>The font; <c>default</c> is the built-in font.</summary>
    public Font Font;

    /// <summary>Line height in layout units (scaled by the canvas).</summary>
    public float Size;

    /// <summary>Text color.</summary>
    public Color Color;

    /// <summary>Placement inside the rectangle.</summary>
    public TextAlign Align;

    /// <summary>Break lines at spaces to fit the rectangle's width.</summary>
    public bool Wrap;

    /// <summary>
    /// Size the element to its text: the layout replaces the <see cref="UiRect"/>'s size with the measured size of
    /// <see cref="Text"/> (its widest line by its line count, in <see cref="Font"/> at <see cref="Size"/>), keeping the
    /// rect's <see cref="UiRect.Pivot"/> point where the rect puts it. Inside a <see cref="UiStack"/> the stack uses the
    /// measured size too (a non-zero <see cref="UiLayoutElement.PreferredSize"/> still wins). Measured lines don't wrap,
    /// so <see cref="Wrap"/> has no effect. Off by default: the rect decides the size.
    /// </summary>
    public bool SizeToText;

    /// <summary>
    /// Parse inline markup in <see cref="Text"/>: colors, bold, italic, sizes, icons and clickable links (see
    /// <see cref="RichText"/>; links report <see cref="UiEvents.LinkClicked"/>). <c>&lt;size=N&gt;</c> is in layout
    /// units. Wrapping and <see cref="SizeToText"/> measure the markup as drawn. Off by default: the text draws as written.
    /// </summary>
    public bool Markup;

    /// <summary>
    /// A localization key: when set and the app has a <c>Localizer</c> (<c>LocalizationPlugin</c>), the UI replaces
    /// <see cref="Text"/> with the key's string every frame, so the text follows locale switches and hot reloads. The
    /// string is used unformatted; for placeholders or plurals set <see cref="Text"/> from code instead. Null (the
    /// default) uses <see cref="Text"/> as written.
    /// </summary>
    public string? Key;

    /// <summary>
    /// Draws only the first this many characters of <see cref="Text"/>, laid out (wrapped, aligned, sized) as if all of
    /// it were shown, so a typewriter reveal never reflows: set the count each frame instead of cutting the string, which
    /// allocates nothing. With <see cref="Markup"/>, tags count as nothing and an icon as one character; a surrogate
    /// pair is one character. Null (the default) draws everything; 0 draws nothing.
    /// </summary>
    public int? MaxVisibleCharacters;

    /// <summary>Creates white, centered text in the default font.</summary>
    public UiText(string text, float size = 24f, TextAlign align = TextAlign.Center)
    {
        Text = text;
        Size = size;
        Color = Color.White;
        Align = align;
    }
}

/// <summary>
/// A clickable element: reports <see cref="UiEvents.Clicked"/> on a click or on <c>ui.submit</c> while focused.
/// Fills its rectangle with the state color, or tints the entity's <see cref="UiPanel"/> with it.
/// </summary>
/// <remarks>Use the constructor for usable default colors; <c>default(UiButton)</c> is transparent and not interactable.</remarks>
public struct UiButton : IComponent
{
    /// <summary>Color at rest.</summary>
    public Color Normal;

    /// <summary>Color while hovered or focused by navigation.</summary>
    public Color Hover;

    /// <summary>Color while held down.</summary>
    public Color Pressed;

    /// <summary>Color while not interactable.</summary>
    public Color Disabled;

    /// <summary>Whether the button reacts to input and can take focus.</summary>
    public bool Interactable;

    /// <summary>Creates an interactable button with the default dark theme colors.</summary>
    public UiButton()
    {
        Normal = new Color(52, 58, 72);
        Hover = new Color(70, 80, 100);
        Pressed = new Color(36, 40, 50);
        Disabled = new Color(45, 45, 50, 160);
        Interactable = true;
    }
}

/// <summary>A check box: a click or <c>ui.submit</c> flips <see cref="Value"/> and reports <see cref="UiEvents.ValueChanged"/> (1 or 0).</summary>
public struct UiToggle : IComponent
{
    /// <summary>Whether it is on.</summary>
    public bool Value;
}

/// <summary>
/// A draggable value. Dragging or <c>ui.navigate</c> along <see cref="Axis"/> while focused changes
/// <see cref="Value"/> and reports <see cref="UiEvents.ValueChanged"/>.
/// </summary>
public struct UiSlider : IComponent
{
    /// <summary>The value at the left (or top) end.</summary>
    public float Min;

    /// <summary>The value at the right (or bottom) end.</summary>
    public float Max;

    /// <summary>The current value, Min..Max.</summary>
    public float Value;

    /// <summary>Snap increment; 0 is continuous (navigation then moves a tenth of the range).</summary>
    public float Step;

    /// <summary>The direction the slider runs.</summary>
    public UiAxis Axis;

    /// <summary>Creates a horizontal slider.</summary>
    public UiSlider(float min, float max, float value, float step = 0f)
    {
        Min = min;
        Max = max;
        Value = value;
        Step = step;
    }
}

/// <summary>
/// A single-line text box. A click (or <c>ui.submit</c> while focused) starts editing: typed characters, Backspace,
/// Delete, Left/Right, Home/End edit at the caret, Enter reports <see cref="UiEvents.Submitted"/> and stops editing,
/// Escape stops editing. The keyboard is captured from game actions while editing.
/// </summary>
/// <remarks>Each edit replaces <see cref="Text"/> with a new string (allocation only when the text changes).</remarks>
public struct UiTextField : IComponent
{
    /// <summary>The current text.</summary>
    public string? Text;

    /// <summary>Shown dimmed while <see cref="Text"/> is empty.</summary>
    public string? Placeholder;

    /// <summary>Maximum number of characters; 0 is unlimited.</summary>
    public int MaxLength;

    /// <summary>Draw every character as <c>*</c>.</summary>
    public bool Password;
}

/// <summary>
/// The interaction state of a button, toggle, slider or text field, written every frame by the UI. Read-only for
/// games; not saved in scenes.
/// </summary>
[Transient]
public struct UiInteractable : IComponent
{
    /// <summary>The pointer is over it (and nothing on top blocks it).</summary>
    public bool Hovered;

    /// <summary>It is being held down by the pointer.</summary>
    public bool Pressed;

    /// <summary>It has focus (see <see cref="UiFocus"/>).</summary>
    public bool Focused;

    /// <summary>It is not interactable (<see cref="UiButton.Interactable"/> is false, or it has <see cref="UiDisabled"/>).</summary>
    public bool Disabled;
}

/// <summary>
/// Overrides whether the element stops the pointer. Panels and the interactive widgets block by default; text and
/// images don't. While the pointer is over a blocking element, game mouse actions don't fire
/// (<c>InputDevices.MouseCapturedByUI</c>).
/// </summary>
public struct UiBlocker : IComponent
{
    /// <summary>True to block the pointer, false to let it through.</summary>
    public bool Blocks;

    /// <summary>Creates a blocker override.</summary>
    public UiBlocker(bool blocks) => Blocks = blocks;
}

/// <summary>Clips the element's children (and their pointer hits) to its rectangle.</summary>
public struct UiMask : IComponent
{
}

/// <summary>
/// Explicit focus neighbours for <c>ui.navigate</c>. A live, visible, enabled entity overrides the spatial search in
/// that direction; the null entity (the default), or a target that is hidden or disabled, leaves it spatial.
/// </summary>
public struct UiNavigation : IComponent
{
    /// <summary>Focused on navigate up.</summary>
    public Entity Up;

    /// <summary>Focused on navigate down.</summary>
    public Entity Down;

    /// <summary>Focused on navigate left.</summary>
    public Entity Left;

    /// <summary>Focused on navigate right.</summary>
    public Entity Right;
}

/// <summary>
/// A tooltip for a widget (button, toggle, slider, text field or slot grid): shown after
/// <see cref="UiTheme.TooltipDelay"/> while the pointer hovers it, or while it has focus from keys or a gamepad. The
/// text may use inline markup (see <see cref="RichText"/>). Slot grids show their slots' own tooltips instead.
/// </summary>
public struct UiTooltip : IComponent
{
    /// <summary>The tooltip text; null or empty shows nothing.</summary>
    public string? Text;

    /// <summary>Creates a tooltip.</summary>
    public UiTooltip(string text) => Text = text;
}

/// <summary>Hides the element and its children: not laid out, drawn, hit or focusable.</summary>
public struct UiHidden : ITag
{
}

/// <summary>
/// Makes a widget non-interactable (the tag form of <see cref="UiButton.Interactable"/> = false). On a container it
/// disables every widget below it too.
/// </summary>
public struct UiDisabled : ITag
{
}
