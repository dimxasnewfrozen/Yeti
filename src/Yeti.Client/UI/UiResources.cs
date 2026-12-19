namespace Yeti.UI;

/// <summary>A button was clicked (pointer release over it, or <c>ui.submit</c> while focused).</summary>
public readonly record struct UiClicked(Entity Entity);

/// <summary>A toggle or slider changed. Toggles report 1 (on) or 0 (off).</summary>
public readonly record struct UiValueChanged(Entity Entity, float Value)
{
    /// <summary>The value as a toggle state: true when non-zero.</summary>
    public bool IsOn => Value != 0f;
}

/// <summary>Enter was pressed in a text field; <see cref="Text"/> is its text at that moment.</summary>
public readonly record struct UiSubmitted(Entity Entity, string Text);

/// <summary>A link in UI text with <see cref="UiText.Markup"/> was clicked; <see cref="Id"/> is its <c>&lt;link=id&gt;</c>.</summary>
public readonly record struct UiLinkClicked(Entity Entity, string Id);

/// <summary>
/// What the game UI reported this frame. A resource added by <see cref="UiPlugin"/>, filled in
/// <see cref="Phase.PreUpdate"/> and valid until the next frame's, so read it in <see cref="Phase.Update"/>.
/// </summary>
/// <remarks>Allocation-free once its buffers have grown.</remarks>
public sealed class UiEvents
{
    private UiClicked[] _clicked = new UiClicked[8];
    private UiValueChanged[] _changed = new UiValueChanged[8];
    private UiSubmitted[] _submitted = new UiSubmitted[4];
    private UiLinkClicked[] _links = new UiLinkClicked[2];
    private int _clickedCount, _changedCount, _submittedCount, _linkCount;

    /// <summary>Buttons clicked this frame.</summary>
    public ReadOnlySpan<UiClicked> Clicked => _clicked.AsSpan(0, _clickedCount);

    /// <summary>Toggles and sliders changed this frame.</summary>
    public ReadOnlySpan<UiValueChanged> ValueChanged => _changed.AsSpan(0, _changedCount);

    /// <summary>Text fields submitted with Enter this frame.</summary>
    public ReadOnlySpan<UiSubmitted> Submitted => _submitted.AsSpan(0, _submittedCount);

    /// <summary>Links clicked this frame (in <see cref="UiText"/> with <see cref="UiText.Markup"/>).</summary>
    public ReadOnlySpan<UiLinkClicked> LinkClicked => _links.AsSpan(0, _linkCount);

    /// <summary>Whether a link with <paramref name="id"/> was clicked this frame.</summary>
    public bool WasLinkClicked(string id)
    {
        foreach (var e in LinkClicked)
            if (e.Id == id) return true;
        return false;
    }

    /// <summary>Whether <c>ui.cancel</c> (Escape, gamepad B) was pressed this frame while no text field was being edited.</summary>
    public bool Cancel { get; private set; }

    /// <summary>Whether <paramref name="button"/> was clicked this frame.</summary>
    public bool WasClicked(Entity button)
    {
        foreach (var e in Clicked)
            if (e.Entity == button) return true;
        return false;
    }

    /// <summary>Whether <paramref name="widget"/> changed this frame, and its new value.</summary>
    public bool TryGetValueChanged(Entity widget, out float value)
    {
        foreach (var e in ValueChanged)
            if (e.Entity == widget) { value = e.Value; return true; }
        value = 0f;
        return false;
    }

    /// <summary>Whether <paramref name="field"/> was submitted this frame, and its text.</summary>
    public bool TryGetSubmitted(Entity field, out string text)
    {
        foreach (var e in Submitted)
            if (e.Entity == field) { text = e.Text; return true; }
        text = "";
        return false;
    }

    internal void Clear()
    {
        _clickedCount = _changedCount = 0;
        Array.Clear(_submitted, 0, _submittedCount); // drop string references
        _submittedCount = 0;
        Array.Clear(_links, 0, _linkCount);
        _linkCount = 0;
        Cancel = false;
    }

    internal void AddClicked(Entity e) => Push(ref _clicked, ref _clickedCount, new UiClicked(e));
    internal void AddChanged(Entity e, float v) => Push(ref _changed, ref _changedCount, new UiValueChanged(e, v));
    internal void AddSubmitted(Entity e, string text) => Push(ref _submitted, ref _submittedCount, new UiSubmitted(e, text));
    internal void AddLinkClicked(Entity e, string id) => Push(ref _links, ref _linkCount, new UiLinkClicked(e, id));
    internal void SetCancel() => Cancel = true;

    private static void Push<T>(ref T[] items, ref int count, T item)
    {
        if (count == items.Length) Array.Resize(ref items, items.Length * 2);
        items[count++] = item;
    }
}

/// <summary>
/// Which UI element has focus and how. A resource added by <see cref="UiPlugin"/>.
/// </summary>
/// <remarks>
/// Focus moves with the pointer (pressing a widget focuses it), with <c>ui.navigate</c> (spatially, or by
/// <see cref="UiNavigation"/>), and from code. When a gamepad is used and nothing has focus, the first selectable
/// widget takes it. The focus outline is shown while navigating with keys or a gamepad, and hidden again once the
/// mouse moves.
/// </remarks>
public sealed class UiFocus
{
    /// <summary>The focused widget, or the null entity.</summary>
    public Entity Focused { get; internal set; }

    /// <summary>The widget under the pointer, or the null entity.</summary>
    public Entity Hovered { get; internal set; }

    /// <summary>Whether the pointer is over a blocking UI element this frame (game mouse actions are captured).</summary>
    public bool IsPointerOverUi { get; internal set; }

    /// <summary>Whether the focused text field is being edited (the keyboard is captured).</summary>
    public bool IsEditing { get; internal set; }

    /// <summary>Whether the focus outline is drawn (last input was keyboard or gamepad navigation).</summary>
    public bool ShowOutline { get; internal set; }

    /// <summary>The caret position, in characters, in the text field being edited.</summary>
    public int Caret { get; internal set; }

    /// <summary>
    /// Seconds a navigation direction or an editing key (arrows, Backspace, Delete) is held before it starts repeating.
    /// Defaults to 0.4.
    /// </summary>
    public float RepeatDelay { get; set; } = 0.4f;

    /// <summary>Seconds between repeated focus moves while a navigation direction is held. Defaults to 0.12.</summary>
    public float NavigationRepeatInterval { get; set; } = 0.12f;

    /// <summary>Seconds between repeated editing keys in a text field while held. Defaults to 0.04.</summary>
    public float KeyRepeatInterval { get; set; } = 0.04f;

    /// <summary>
    /// Focuses <paramref name="widget"/>; a text field also starts editing when <paramref name="edit"/> is true. The
    /// focus outline shows unless <paramref name="showOutline"/> is false (for a field that is plainly active already,
    /// such as a name entry that opens focused). It shows again once the player navigates.
    /// </summary>
    public void Focus(Entity widget, bool edit = false, bool showOutline = true)
    {
        Focused = widget;
        ShowOutline = showOutline;
        IsEditing = edit && widget.IsAlive && widget.Has<UiTextField>();
        Caret = IsEditing ? (widget.Get<UiTextField>().Text?.Length ?? 0) : 0;
    }

    /// <summary>Removes focus (and stops editing).</summary>
    public void ClearFocus()
    {
        Focused = default;
        IsEditing = false;
    }
}

/// <summary>
/// Colors and sizes for the parts of widgets their components don't specify (check boxes, slider tracks, text field
/// boxes, the focus outline). A resource added by <see cref="UiPlugin"/>; change it at any time.
/// </summary>
public sealed class UiTheme
{
    /// <summary>Highlight: toggle check, slider fill and handle, text field border while editing.</summary>
    public Color Accent { get; set; } = new(90, 160, 255);

    /// <summary>Background of check boxes, slider tracks and text fields.</summary>
    public Color WidgetBackground { get; set; } = new(30, 33, 42);

    /// <summary>Border of check boxes and text fields.</summary>
    public Color WidgetBorder { get; set; } = new(110, 118, 135);

    /// <summary>Text field text (when the entity has no <see cref="UiText"/>) and the caret.</summary>
    public Color Text { get; set; } = Color.OffWhite;

    /// <summary>Text field placeholder text.</summary>
    public Color Placeholder { get; set; } = new(130, 135, 145);

    /// <summary>The outline color of the focused element (keyboard and gamepad navigation).</summary>
    public Color FocusOutline { get; set; } = new(255, 210, 80);

    /// <summary>Text size in layout units for text fields without a <see cref="UiText"/>.</summary>
    public float TextSize { get; set; } = 22f;

    /// <summary>The tooltip background color.</summary>
    public Color TooltipBackground { get; set; } = new(20, 22, 28, 240);

    /// <summary>The tooltip border color.</summary>
    public Color TooltipBorder { get; set; } = new(110, 118, 135);

    /// <summary>Tooltip text color.</summary>
    public Color TooltipText { get; set; } = Color.OffWhite;

    /// <summary>Tooltip text size, in the hovered element's layout units. Defaults to 18.</summary>
    public float TooltipTextSize { get; set; } = 18f;

    /// <summary>Tooltips wrap at this width, in layout units. Defaults to 320.</summary>
    public float TooltipMaxWidth { get; set; } = 320f;

    /// <summary>Seconds of hover (or focus) before a tooltip shows. Defaults to 0.4.</summary>
    public float TooltipDelay { get; set; } = 0.4f;
}

/// <summary>
/// A full-window color overlay for scene transitions and fades, drawn after every UI canvas (and
/// <c>Draw.Screen</c>) and below the editor. A resource added by <see cref="UiPlugin"/>; nothing is drawn at
/// <see cref="Alpha"/> 0. The scene manager drives it during transitions; games may also set it directly.
/// </summary>
public sealed class ScreenFade
{
    private float _alpha;

    /// <summary>Opacity, 0 (invisible, the default) to 1 (fully covered); clamped.</summary>
    public float Alpha
    {
        get => _alpha;
        set => _alpha = float.IsNaN(value) ? 0f : Math.Clamp(value, 0f, 1f);
    }

    /// <summary>The overlay color; its own alpha is multiplied by <see cref="Alpha"/>. Default black.</summary>
    public Color Color { get; set; } = Color.Black;
}
