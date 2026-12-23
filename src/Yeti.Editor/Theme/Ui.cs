using System.Numerics;
using ImGuiNET;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// The widgets the editor's panels share, drawn with <see cref="EditorTheme.Current"/>: icon buttons, rows with an icon,
/// labelled field rows, vector fields with coloured edges, filled sliders, section headers. None allocates per frame.
/// </summary>
internal static class Ui
{
    private static EditorTheme Theme => EditorTheme.Current;

    /// <summary>The item width that fills the line to the window's edge.</summary>
    public const float Fill = -1e-6f;

    /// <summary>A list clipper (native; call <c>End</c> and <c>Destroy</c> when done).</summary>
    public static unsafe ImGuiListClipperPtr NewClipper() => new(ImGuiNative.ImGuiListClipper_ImGuiListClipper());

    /// <summary>
    /// While set, windows don't take the focus as they appear. A docked window that does comes to the front of its tabs, so
    /// at startup, when all of them appear, the last one drawn would hide the tab the saved layout had in front.
    /// </summary>
    public static bool KeepTabs { get; set; }

    private static ImGuiWindowFlags WindowFlags => KeepTabs ? ImGuiWindowFlags.NoFocusOnAppearing : ImGuiWindowFlags.None;

    /// <summary>Begins an editor window (<see cref="KeepTabs"/>). Always pair with <c>ImGui.End</c>.</summary>
    public static bool BeginWindow(string title) => Seen(title, ImGui.Begin(title, WindowFlags));

    /// <summary>Begins an editor window with a close button.</summary>
    public static bool BeginWindow(string title, ref bool open) => Seen(title, ImGui.Begin(title, ref open, WindowFlags));

    /// <summary>When set, takes the titles of the windows that show: those whose tab is at the front.</summary>
    public static List<string>? Front { get; set; }

    private static bool Seen(string title, bool shows)
    {
        if (shows) Front?.Add(title);
        return shows;
    }

    // ---------------------------------------------------------------- text

    /// <summary>Greyed-out text, not parsed as a format string.</summary>
    public static void Dim(string text) => Colored(Theme.Muted, text);

    /// <summary>Text in <paramref name="color"/>, not parsed as a format string.</summary>
    public static void Colored(Vector4 color, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    /// <summary>A coloured line with an icon, wrapped at window position <paramref name="wrap"/> (0: the window's edge; negative: not wrapped).</summary>
    private static void Message(Vector4 color, string icon, string text, float wrap)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(icon);
        ImGui.SameLine();
        if (wrap >= 0) ImGui.PushTextWrapPos(wrap);
        ImGui.TextUnformatted(text);
        if (wrap >= 0) ImGui.PopTextWrapPos();
        ImGui.PopStyleColor();
    }

    /// <summary>An error with its icon. <paramref name="wrap"/>: 0 wraps at the window's edge, negative doesn't wrap.</summary>
    public static void Error(string text, float wrap = -1f) => Message(Theme.Error, Icons.Error, text, wrap);

    /// <summary>A warning with its icon, wrapped like <see cref="Error"/>.</summary>
    public static void Warning(string text, float wrap = -1f) => Message(Theme.Warning, Icons.Warning, text, wrap);

    /// <summary>SemiBold text.</summary>
    public static void Bold(string text)
    {
        ImGui.PushFont(UiScaling.Bold);
        ImGui.TextUnformatted(text);
        ImGui.PopFont();
    }

    private static uint _pressed; // the item the left button went down on

    /// <summary>
    /// Whether the item just drawn was clicked: pressed and let go over it without dragging. For what can also be dragged, so
    /// that starting a drag doesn't select it.
    /// </summary>
    public static bool ClickedWithoutDrag()
    {
        if (ImGui.IsItemClicked()) _pressed = ImGui.IsItemToggledOpen() ? 0 : ImGui.GetItemID();
        if (!ImGui.IsMouseReleased(ImGuiMouseButton.Left) || _pressed == 0 || _pressed != ImGui.GetItemID()) return false;
        _pressed = 0;
        return ImGui.IsItemHovered() && ImGui.GetMouseDragDelta(ImGuiMouseButton.Left) == Vector2.Zero;
    }

    /// <summary>Shows <paramref name="text"/> once the mouse rests on the previous widget (disabled ones too).</summary>
    public static void Tooltip(string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip) || text.Length == 0) return;
        ImGui.BeginTooltip();
        ImGui.TextUnformatted(text);
        ImGui.EndTooltip();
    }

    // ---------------------------------------------------------------- buttons

    /// <summary>
    /// A flat button for toolbars and panel headers: no fill until hovered. While <paramref name="on"/> it is filled and has
    /// a bar along its bottom edge, so its state shows without colour. Sizes are pixels at 100%; width 0 fits the label.
    /// </summary>
    public static bool FlatButton(string label, bool on = false, float width = 0f, float height = 0f)
    {
        var theme = Theme;
        ImGui.PushStyleColor(ImGuiCol.Button, on ? theme.Selection : theme.Panel with { W = 0f });
        ImGui.PushStyleColor(ImGuiCol.Text, theme.Text);
        var clicked = ImGui.Button(label, new Vector2(UiScaling.Px(width), UiScaling.Px(height)));
        ImGui.PopStyleColor(2);
        if (on)
        {
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            ImGui.GetWindowDrawList().AddRectFilled(new Vector2(min.X, max.Y - UiScaling.Px(theme.MarkWidth)), max, ImGui.GetColorU32(theme.Accent));
        }
        return clicked;
    }

    /// <summary>An icon-only <see cref="FlatButton"/> with a tooltip. <paramref name="label"/> is the icon and a <c>##id</c>.</summary>
    public static bool IconButton(string label, string tooltip, bool on = false, float height = 0f)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0, ImGui.GetStyle().FramePadding.Y));
        var clicked = FlatButton(label, on, Theme.IconButton, height);
        ImGui.PopStyleVar();
        Tooltip(tooltip);
        return clicked;
    }

    /// <summary>A button filled with <paramref name="fill"/>: the one action a view is about (Play, Create).</summary>
    public static bool FilledButton(string label, Vector4 fill, float width = 0f, float height = 0f)
    {
        var theme = Theme;
        ImGui.PushStyleColor(ImGuiCol.Button, fill);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Darker(0.15f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, Darker(0.3f));
        ImGui.PushStyleColor(ImGuiCol.Text, theme.OnAccent);
        var clicked = ImGui.Button(label, new Vector2(UiScaling.Px(width), UiScaling.Px(height)));
        ImGui.PopStyleColor(4);
        return clicked;

        Vector4 Darker(float by) => new(fill.X * (1f - by), fill.Y * (1f - by), fill.Z * (1f - by), fill.W);
    }

    /// <summary>A checkbox with an outline, so an empty one shows on a panel too.</summary>
    public static bool Checkbox(string label, ref bool value)
    {
        PushOutline();
        var changed = ImGui.Checkbox(label, ref value);
        PopOutline();
        return changed;
    }

    /// <summary>A radio button with an outline, like <see cref="Checkbox"/>.</summary>
    public static bool RadioButton(string label, bool on)
    {
        PushOutline();
        var clicked = ImGui.RadioButton(label, on);
        PopOutline();
        return clicked;
    }

    private static void PushOutline()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, MathF.Max(1f, MathF.Floor(UiScaling.Current)));
        ImGui.PushStyleColor(ImGuiCol.Border, Theme.Muted with { W = 0.6f });
    }

    private static void PopOutline()
    {
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
    }

    /// <summary>The bar along the previous widget's left edge that marks a selected row.</summary>
    public static void MarkLeft()
    {
        var min = ImGui.GetItemRectMin();
        ImGui.GetWindowDrawList().AddRectFilled(min, new Vector2(min.X + UiScaling.Px(Theme.MarkWidth), ImGui.GetItemRectMax().Y), ImGui.GetColorU32(Theme.Accent));
    }

    // ---------------------------------------------------------------- icon and text over a widget

    /// <summary>
    /// Draws an icon and a name over the previous widget (a row, a header) from <paramref name="x"/>, centred on its
    /// height and cut at <paramref name="right"/>. Returns where the text ends.
    /// </summary>
    public static float IconText(string icon, string text, float x, float right, Vector4 iconColor, Vector4 textColor, bool bold = false)
    {
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var y = MathF.Floor((min.Y + max.Y - ImGui.GetFontSize()) * 0.5f);
        x = MathF.Floor(x);
        var dl = ImGui.GetWindowDrawList();
        dl.PushClipRect(min, new Vector2(MathF.Max(right, min.X), max.Y), true);
        dl.AddText(new Vector2(x, y), ImGui.GetColorU32(iconColor), icon);
        x += MathF.Round(UiScaling.Px(Theme.IconWidth + 5f));
        if (bold) ImGui.PushFont(UiScaling.Bold);
        dl.AddText(new Vector2(x, y), ImGui.GetColorU32(textColor), text);
        x += ImGui.CalcTextSize(text).X;
        if (bold) ImGui.PopFont();
        dl.PopClipRect();
        return x;
    }

    /// <summary>Draws one icon at the right end of the previous widget, <paramref name="slot"/> icon widths in. Returns its left edge.</summary>
    public static float IconAtRight(string icon, Vector4 color, int slot = 0)
    {
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var x = MathF.Floor(max.X - UiScaling.Px((Theme.IconWidth + 2f) * (slot + 1) + 2f));
        var y = MathF.Floor((min.Y + max.Y - ImGui.GetFontSize()) * 0.5f);
        ImGui.GetWindowDrawList().AddText(new Vector2(x, y), ImGui.GetColorU32(color), icon);
        return x;
    }

    /// <summary>
    /// A collapsible section: a line above it, then the arrow, <paramref name="icon"/> and a SemiBold
    /// <paramref name="title"/> with an optional dim <paramref name="note"/>. With <paramref name="closable"/> it has a
    /// remove button that clears <paramref name="keep"/>. Scope it with an id: the header's own is always the same.
    /// </summary>
    public static bool Section(string icon, string title, string? note, bool closable, ref bool keep, bool defaultOpen = true, bool dim = false)
    {
        var theme = Theme;
        var clear = theme.Panel with { W = 0f };
        ImGui.PushStyleColor(ImGuiCol.Header, clear);
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, clear);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(UiScaling.Px(4f), UiScaling.Px(5f)));
        var flags = (defaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None) | ImGuiTreeNodeFlags.AllowOverlap;
        var open = closable ? ImGui.CollapsingHeader("###header", ref keep, flags) : ImGui.CollapsingHeader("###header", flags);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var right = max.X - (closable ? UiScaling.Px(24f) : 0f);
        var end = IconText(icon, title, min.X + ImGui.GetFontSize() + UiScaling.Px(11f), right, dim ? theme.Muted : theme.Accent, dim ? theme.Muted : theme.Text, bold: true);
        var dl = ImGui.GetWindowDrawList();
        if (note != null)
        {
            dl.PushClipRect(min, new Vector2(right, max.Y), true);
            dl.AddText(new Vector2(end + UiScaling.Px(8f), MathF.Floor((min.Y + max.Y - ImGui.GetFontSize()) * 0.5f)), ImGui.GetColorU32(theme.Muted), note);
            dl.PopClipRect();
        }
        dl.AddRectFilled(new Vector2(min.X, min.Y - MathF.Max(1f, UiScaling.Px(1f))), new Vector2(max.X, min.Y), ImGui.GetColorU32(theme.Line));
        return open;
    }

    /// <summary>A plain collapsible header (extension panels', tool panels'): SemiBold on a raised bar, unlike a selected row.</summary>
    public static bool Header(string label, bool defaultOpen = true)
    {
        ImGui.PushStyleColor(ImGuiCol.Header, Theme.Raised);
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, Theme.Hover);
        ImGui.PushFont(UiScaling.Bold);
        var open = ImGui.CollapsingHeader(label, defaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
        ImGui.PopFont();
        ImGui.PopStyleColor(2);
        return open;
    }

    // ---------------------------------------------------------------- field rows

    private static bool _labelled; // the next field's label is already on the line

    /// <summary>
    /// Begins a field row: the label on the left, cut to a column all rows of the window share (its tooltip shows a cut
    /// one), and the next widget filling the rest. Draw that widget with the id <c>##v</c>, then call <see cref="EndField"/>.
    /// </summary>
    public static void BeginField(string label, FieldHints? hints = null)
    {
        ImGui.PushID(label);
        if (_labelled) _labelled = false;
        else Label(label, hints);
        ImGui.SetNextItemWidth(Fill);
    }

    /// <summary>Ends a <see cref="BeginField"/>. The previous widget stays the field's.</summary>
    public static void EndField() => ImGui.PopID();

    /// <summary>Makes the next <see cref="BeginField"/> draw no label: the line already has one (or a checkbox, or buttons).</summary>
    public static void Labelled() => _labelled = true;

    /// <summary>A field whose help shows without the mouse (test support: screenshots).</summary>
    internal static string? HelpShownFor { get; set; }

    private static bool _labelMenu; // a label was right-clicked this frame

    /// <summary>Whether the last label (or tree node, <see cref="LabelItem"/>) was right-clicked; asking clears it.</summary>
    public static bool TakeLabelMenu()
    {
        var clicked = _labelMenu;
        _labelMenu = false;
        return clicked;
    }

    /// <summary>Puts back what <see cref="TakeLabelMenu"/> took, for the caller that owns the label.</summary>
    public static void KeepLabelMenu() => _labelMenu = true;

    /// <summary>Makes the previous widget act as a field's label: its help on hover, its menu on a right click.</summary>
    public static void LabelItem(FieldHints hints)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip | ImGuiHoveredFlags.AllowWhenDisabled)) Help(null, hints.Tooltip, hints.CodeName);
        _labelMenu |= ImGui.IsItemHovered() && ImGui.IsMouseReleased(ImGuiMouseButton.Right);
    }

    /// <summary>A help tooltip, wrapped to a comfortable width: an optional SemiBold title, then the text, then the name in code, dim.</summary>
    public static void Help(string? title, string text, string? code = null)
    {
        if (string.IsNullOrEmpty(title) && text.Length == 0 && code == null) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(UiScaling.Px(340f));
        if (!string.IsNullOrEmpty(title)) Bold(title);
        if (text.Length > 0) ImGui.TextUnformatted(text);
        if (code != null) Dim(code);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    /// <summary>
    /// Marks the row at <paramref name="y"/> (screen) as differing from its prefab: a bar at the window's left edge. The label is
    /// brighter too (<see cref="LabelDiffers"/>), so it doesn't rest on the bar's colour.
    /// </summary>
    public static void MarkOverridden(float y)
    {
        var x = ImGui.GetWindowPos().X + MathF.Max(0f, MathF.Floor(ImGui.GetStyle().WindowPadding.X * 0.5f) - UiScaling.Px(Theme.MarkWidth));
        ImGui.GetWindowDrawList().AddRectFilled(new Vector2(x, y), new Vector2(x + UiScaling.Px(Theme.MarkWidth), y + ImGui.GetFrameHeight()), ImGui.GetColorU32(Theme.Accent));
    }

    /// <summary>While set, labels are drawn as ones that differ from a prefab.</summary>
    public static bool LabelDiffers { get; set; }

    /// <summary>The title of a group of fields (<see cref="HeaderAttribute"/>).</summary>
    public static void GroupTitle(string title)
    {
        ImGui.Dummy(new Vector2(0, UiScaling.Px(2f)));
        Bold(title);
    }

    /// <summary>
    /// The left part of a field row: the label, and the cursor moved to the shared column. Hovering it shows the field's
    /// help, and its whole name when that is cut.
    /// </summary>
    public static void Label(string label, FieldHints? hints = null)
    {
        var hidden = label.IndexOf("##", StringComparison.Ordinal);
        var text = hidden < 0 ? label.AsSpan() : label.AsSpan(0, hidden);
        var start = ImGui.GetCursorPosX();
        var padding = ImGui.GetStyle().WindowPadding.X;
        var (share, min, max) = Theme.Labels;
        var column = padding + Math.Clamp((ImGui.GetWindowWidth() - padding * 2) * share, UiScaling.Px(min), UiScaling.Px(max));
        column = MathF.Floor(MathF.Max(column, start + UiScaling.Px(40f))); // deep nesting moves it
        var width = column - start - UiScaling.Px(6f);
        var at = ImGui.GetCursorScreenPos();
        var height = ImGui.GetFrameHeight();
        ImGui.Dummy(new Vector2(width, height));
        var dl = ImGui.GetWindowDrawList();
        dl.PushClipRect(at, at + new Vector2(width, height), true);
        dl.AddText(at + new Vector2(0, ImGui.GetStyle().FramePadding.Y), ImGui.GetColorU32(LabelDiffers ? Theme.Text : Theme.Muted), text);
        dl.PopClipRect();
        var cut = ImGui.CalcTextSize(text).X > width;
        if (HelpShownFor != null && (text.SequenceEqual(HelpShownFor) || hints?.CodeName == HelpShownFor))
        {
            ImGui.SetNextWindowPos(at + new Vector2(0, height + UiScaling.Px(4f)));
            Help(null, hints?.Tooltip ?? "", hints?.CodeName);
        }
        else if ((cut || hints != null) && ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip | ImGuiHoveredFlags.AllowWhenDisabled))
            Help(cut ? text.ToString() : null, hints?.Tooltip ?? "", hints?.CodeName);
        _labelMenu |= ImGui.IsItemHovered() && ImGui.IsMouseReleased(ImGuiMouseButton.Right);
        ImGui.SameLine(column);
    }

    /// <summary>A texture at <paramref name="size"/>, or the same space while it isn't loaded.</summary>
    public static void Image(Textures textures, Texture texture, Vector2 size)
    {
        var handle = textures.Handle(texture.Id);
        if (handle.IsNull) ImGui.Dummy(size);
        else ImGui.Image(ImGuiRenderer.TextureId(handle), size);
    }

    // ---------------------------------------------------------------- number fields

    /// <summary>What a field shows when the selected objects hold different values.</summary>
    public const string MixedText = "—";

    private static readonly Dictionary<string, string[]> Formats = new(StringComparer.Ordinal); // by unit: 0..3 decimals, then the integer's
    private static uint _editing; // the number field being dragged or typed in
    private static string _openedAs = "%.3f"; // the format it had when it was opened
    private static double _dragged; // a stepped field's value while dragged, before it is rounded to the step

    /// <summary>The number formats with <paramref name="unit"/> after the value: 0 to 3 decimals, then the integer format.</summary>
    private static string[] FormatsOf(string unit)
    {
        if (Formats.TryGetValue(unit, out var formats)) return formats;
        var suffix = unit.Length == 0 ? "" : (unit[0] is '°' or '%' ? "" : " ") + unit.Replace("%", "%%", StringComparison.Ordinal);
        return Formats[unit] = ["%.0f" + suffix, "%.1f" + suffix, "%.2f" + suffix, "%.3f" + suffix, "%d" + suffix];
    }

    /// <summary>The shortest format that shows <paramref name="value"/> to three decimals: 35, 4.2, 0.125.</summary>
    internal static string NumberFormat(float value, string unit = "")
    {
        var formats = FormatsOf(unit);
        if (!float.IsFinite(value) || MathF.Abs(value) >= 1e6f) return formats[0];
        var thousandths = (long)Math.Round(Math.Abs((double)value) * 1000);
        return thousandths % 1000 == 0 ? formats[0] : thousandths % 100 == 0 ? formats[1] : thousandths % 10 == 0 ? formats[2] : formats[3];
    }

    /// <summary>The nearest multiple of <paramref name="step"/> (the value itself without one).</summary>
    internal static double Snap(double value, double step) => step > 0 ? Math.Round(value / step) * step : value;

    /// <summary>
    /// A dragged or typed float without trailing zeros, followed by <paramref name="unit"/>. With a range it is filled to
    /// its value. With a <paramref name="step"/> dragging moves between its multiples. <paramref name="mixed"/> shows
    /// <see cref="MixedText"/> until it is edited.
    /// </summary>
    /// <remarks>
    /// A drag keeps three decimals, because ImGui rounds it to the format. Typing keeps the format the field was opened
    /// with: ImGui compares the text with the formatted value each frame, so another format would look like an edit and
    /// write the shortened text back into the value.
    /// </remarks>
    public static bool Number(string id, ref float value, float speed, float min = 0f, float max = 0f, string unit = "", bool mixed = false, double step = 0) =>
        Float(id, ref value, speed, min, max, unit, mixed, step, slider: false);

    /// <summary>A slider filled to its value; the rest as <see cref="Number"/>. A double-click or Ctrl+click types a value, also past the slider's ends.</summary>
    public static bool Slider(string id, ref float value, float min, float max, string unit = "", bool mixed = false, double step = 0) =>
        Float(id, ref value, 0f, min, max, unit, mixed, step, slider: true);

    /// <summary>Whether a digit was typed this frame. Ask before drawing the text box, which takes the characters.</summary>
    private static bool DigitTyped()
    {
        var typed = ImGui.GetIO().InputQueueCharacters;
        for (var i = 0; i < typed.Size; i++)
            if (typed[i] is >= '0' and <= '9') return true;
        return false;
    }

    /// <summary>
    /// ImGui's sliders take typing on Ctrl+click only, while dragged numbers do on a double-click: here a slider does on both.
    /// True when Ctrl was set for the slider drawn next, to be cleared after it.
    /// </summary>
    private static bool DoubleClickTypes()
    {
        var io = ImGui.GetIO();
        if (io.KeyCtrl || !ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) return false;
        return io.KeyCtrl = true;
    }

    private static bool Float(string id, ref float value, float speed, float min, float max, string unit, bool mixed, double step, bool slider)
    {
        var key = ImGui.GetID(id);
        var active = key == _editing;
        var typing = active && ImGui.GetIO().WantTextInput;
        var dragging = active && !typing;
        var shown = value;
        if (!dragging && MathF.Abs(shown) < 0.0005f) shown = 0f; // no "-0"
        var format = typing ? _openedAs : mixed && !active ? MixedText : dragging ? FormatsOf(unit)[3] : NumberFormat(shown, unit);
        var typed = mixed && typing && DigitTyped();
        if (dragging && step > 0)
        {
            if (!slider) shown = (float)_dragged;
            var rounded = (float)Snap(shown, step);
            format = rounded.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + FormatsOf(unit)[0]["%.0f".Length..]; // as it will be stored
        }
        var filled = min < max;
        if (filled) BeginFill(mixed && !active ? min : value, min, max);
        bool changed;
        if (slider)
        {
            ImGui.PushStyleColor(ImGuiCol.SliderGrab, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, Vector4.Zero);
            var types = DoubleClickTypes();
            changed = ImGui.SliderFloat(id, ref shown, min, max, format);
            if (types) ImGui.GetIO().KeyCtrl = false;
            ImGui.PopStyleColor(2);
        }
        else changed = ImGui.DragFloat(id, ref shown, speed, min, max, format);
        if (filled) EndFill();
        if (ImGui.IsItemActive())
        {
            if (!active) (_openedAs, _dragged) = (format, value);
            _editing = key;
        }
        else if (active) _editing = 0;
        if (!changed) return typed; // ImGui sees no change when the value typed over a mixed one is the shown object's
        if (typing || step <= 0) value = shown;
        else
        {
            _dragged = shown;
            var rounded = (float)Snap(shown, step);
            if (rounded == value && !mixed) return false; // still within the same step
            value = filled ? Math.Clamp(rounded, min, max) : rounded;
        }
        return true;
    }

    /// <summary>A dragged or typed integer; the options as <see cref="Number"/>, <paramref name="slider"/> draws a slider.</summary>
    public static bool Integer(string id, ref int value, float speed, int min = 0, int max = 0, string unit = "", bool mixed = false, int step = 0, bool slider = false)
    {
        var key = ImGui.GetID(id);
        var active = key == _editing;
        var typing = active && ImGui.GetIO().WantTextInput;
        var shown = value;
        var format = typing ? _openedAs : mixed && !active ? MixedText : FormatsOf(unit)[4];
        var typed = mixed && typing && DigitTyped();
        if (active && !typing && step > 1)
        {
            if (!slider) shown = (int)_dragged;
            format = ((int)Snap(shown, step)).ToString(System.Globalization.CultureInfo.InvariantCulture) + FormatsOf(unit)[4]["%d".Length..];
        }
        var filled = min < max;
        if (filled) BeginFill(mixed && !active ? min : value, min, max);
        bool changed;
        if (slider)
        {
            ImGui.PushStyleColor(ImGuiCol.SliderGrab, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, Vector4.Zero);
            var types = DoubleClickTypes();
            changed = ImGui.SliderInt(id, ref shown, min, max, format);
            if (types) ImGui.GetIO().KeyCtrl = false;
            ImGui.PopStyleColor(2);
        }
        else changed = ImGui.DragInt(id, ref shown, speed, min, max, format);
        if (filled) EndFill();
        if (ImGui.IsItemActive())
        {
            if (!active) (_openedAs, _dragged) = (format, value);
            _editing = key;
        }
        else if (active) _editing = 0;
        if (!changed) return typed;
        if (typing || step <= 1) value = shown;
        else
        {
            _dragged = shown;
            var rounded = (int)Snap(shown, step);
            if (rounded == value && !mixed) return false;
            value = filled ? Math.Clamp(rounded, min, max) : rounded;
        }
        return true;
    }

    /// <summary>
    /// Covers the previous widget's value with <see cref="MixedText"/> (a checkbox, a drop-down, a text box, a colour), for
    /// widgets that can't show it themselves. Not while it is being edited.
    /// </summary>
    public static void CoverMixed()
    {
        if (ImGui.IsItemActive()) return;
        var theme = Theme;
        var line = MathF.Max(1f, MathF.Floor(UiScaling.Current));
        var min = ImGui.GetItemRectMin() + new Vector2(line);
        var max = ImGui.GetItemRectMax() - new Vector2(line);
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(min, max, ImGui.GetColorU32(theme.Field), ImGui.GetStyle().FrameRounding);
        var size = ImGui.CalcTextSize(MixedText);
        var square = max.X - min.X < size.X * 3f; // a checkbox: centred
        dl.AddText(new Vector2(MathF.Floor(square ? (min.X + max.X - size.X) * 0.5f : min.X + ImGui.GetStyle().FramePadding.X),
            MathF.Floor((min.Y + max.Y - size.Y) * 0.5f)), ImGui.GetColorU32(theme.Text), MixedText);
    }

    /// <summary>Draws the next field's background, filled up to where <paramref name="value"/> lies in the range.</summary>
    private static void BeginFill(float value, float min, float max)
    {
        var theme = Theme;
        var at = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.CalcItemWidth(), ImGui.GetFrameHeight());
        var part = (value - min) / (max - min);
        var dl = ImGui.GetWindowDrawList();
        var rounding = ImGui.GetStyle().FrameRounding;
        dl.AddRectFilled(at, at + size, ImGui.GetColorU32(theme.Field), rounding);
        var x = MathF.Floor(size.X * (float.IsFinite(part) ? Math.Clamp(part, 0f, 1f) : 0f));
        if (x >= 1f) dl.AddRectFilled(at, at + new Vector2(x, size.Y), ImGui.GetColorU32(theme.Selection), rounding, ImDrawFlags.RoundCornersLeft);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, theme.Text with { W = 0.06f });
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, theme.Text with { W = 0.1f });
    }

    private static void EndFill() => ImGui.PopStyleColor(3);

    /// <summary>The component the last <see cref="Vector"/> edit changed, or -1.</summary>
    public static int EditedPart { get; private set; } = -1;

    /// <summary>
    /// The components of a vector side by side in the next item's width, each with its axis's coloured left edge
    /// (<paramref name="axes"/> false: plain fields, for components that aren't axes). The bits of <paramref name="mixed"/>
    /// say which components differ between the selected objects.
    /// </summary>
    public static bool Vector(Span<float> values, float speed, bool axes = true, int mixed = 0, double step = 0)
    {
        var gap = UiScaling.Px(3f);
        var width = ImGui.CalcItemWidth();
        var each = MathF.Floor((width - gap * (values.Length - 1)) / values.Length);
        var changed = false;
        EditedPart = -1;
        ImGui.BeginGroup();
        for (var i = 0; i < values.Length; i++)
        {
            ImGui.PushID(i);
            if (i > 0) ImGui.SameLine(0, gap);
            ImGui.SetNextItemWidth(i == values.Length - 1 ? width - (each + gap) * i : each);
            if (Number("##c", ref values[i], speed, mixed: (mixed >> i & 1) != 0, step: step))
            {
                EditedPart = i;
                changed = true;
            }
            if (axes)
            {
                var min = ImGui.GetItemRectMin();
                ImGui.GetWindowDrawList().AddRectFilled(min, new Vector2(min.X + UiScaling.Px(Theme.MarkWidth), ImGui.GetItemRectMax().Y),
                    ImGui.GetColorU32(Theme.Axis(i)));
            }
            ImGui.PopID();
        }
        ImGui.EndGroup();
        return changed;
    }

    /// <summary>
    /// A colour as a swatch over the next item's width. A click opens the picker (with RGB, HSV and hex boxes); dropping
    /// another swatch on it copies that colour; its tooltip shows the values.
    /// </summary>
    public static unsafe bool Swatch(string id, ref Vector4 value)
    {
        const string picker = "##picker";
        var changed = false;
        var size = new Vector2(ImGui.CalcItemWidth(), ImGui.GetFrameHeight());
        if (ImGui.ColorButton(id, value, ImGuiColorEditFlags.AlphaPreviewHalf, size)) ImGui.OpenPopup(picker);
        if (ImGui.BeginDragDropTarget())
        {
            var three = ImGui.AcceptDragDropPayload("_COL3F");
            if (three.NativePtr != null)
            {
                value = new Vector4(*(Vector3*)three.Data, value.W);
                changed = true;
            }
            var four = ImGui.AcceptDragDropPayload("_COL4F");
            if (four.NativePtr != null)
            {
                value = *(Vector4*)four.Data;
                changed = true;
            }
            ImGui.EndDragDropTarget();
        }
        if (ImGui.BeginPopup(picker))
        {
            ImGui.SetNextItemWidth(UiScaling.Px(240));
            changed |= ImGui.ColorPicker4("##p", ref value, ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf);
            ImGui.EndPopup();
        }
        return changed;
    }
}

/// <summary>A string cut to a width with an ellipsis, kept until the text, the width or the font size changes.</summary>
internal struct FittedText
{
    private string? _source, _fitted;
    private float _width, _fontSize;

    /// <summary><paramref name="text"/>, or as much of it as fits <paramref name="width"/> pixels and "…".</summary>
    public string Get(string text, float width)
    {
        var fontSize = ImGui.GetFontSize();
        if (_fitted != null && ReferenceEquals(text, _source) && width == _width && fontSize == _fontSize) return _fitted;
        (_source, _width, _fontSize) = (text, width, fontSize);
        if (ImGui.CalcTextSize(text).X <= width) return _fitted = text;
        var room = width - ImGui.CalcTextSize("…").X;
        int fits = 0, over = text.Length;
        while (over - fits > 1)
        {
            var middle = (fits + over) / 2;
            if (ImGui.CalcTextSize(text.AsSpan(0, middle)).X <= room) fits = middle;
            else over = middle;
        }
        if (fits > 0 && char.IsHighSurrogate(text[fits - 1])) fits--;
        return _fitted = string.Concat(text.AsSpan(0, fits).TrimEnd(), "…");
    }
}
