using System.Numerics;

namespace Yeti.UI;

/// <summary>When <see cref="UiOnScreenKeyboard"/> opens by itself.</summary>
public enum OnScreenKeyboardMode
{
    /// <summary>When a text field starts editing from a gamepad (the default). Mouse, touch and keyboard users type as usual.</summary>
    Gamepad,

    /// <summary>Whenever a text field starts editing, however it was started (touch screens, kiosks).</summary>
    Always,

    /// <summary>Never by itself; the game may still call <see cref="UiOnScreenKeyboard.Open"/>.</summary>
    Never,
}

/// <summary>What a key of the <see cref="UiOnScreenKeyboard"/> does.</summary>
public enum OnScreenKeyKind
{
    /// <summary>Types its character (upper case while shifted).</summary>
    Character,

    /// <summary>Toggles upper case.</summary>
    Shift,

    /// <summary>Types a space.</summary>
    Space,

    /// <summary>Deletes the character before the caret.</summary>
    Backspace,

    /// <summary>Submits the field (like Enter) and closes the keyboard.</summary>
    Done,
}

/// <summary>
/// An on-screen keyboard for typing into a <see cref="UiTextField"/> with a gamepad. A resource added by
/// <see cref="UiPlugin"/>; it draws at the bottom of the window, above the game UI.
/// </summary>
/// <remarks>
/// <para>It opens when a text field starts editing from a gamepad (see <see cref="Mode"/>) and closes when editing
/// stops. While it is open, gamepads are captured from game actions (<c>InputDevices.GamepadCapturedByUI</c>) and
/// drive it directly: the d-pad or left stick moves between keys, A presses the key, X deletes, Y toggles Shift, Start
/// submits and B closes it (and stops editing). A physical keyboard keeps working, and a click or tap on a key presses it.</para>
/// <para>The layout is <see cref="Rows"/> of characters plus a last row of Shift, Space, Backspace and Done.</para>
/// </remarks>
public sealed class UiOnScreenKeyboard
{
    /// <summary>The default character rows: digits, then a QWERTY layout with a few symbols.</summary>
    public static readonly IReadOnlyList<string> DefaultRows = ["1234567890", "qwertyuiop", "asdfghjkl-", "zxcvbnm,.@"];

    private static readonly OnScreenKeyKind[] Specials =
        [OnScreenKeyKind.Shift, OnScreenKeyKind.Space, OnScreenKeyKind.Backspace, OnScreenKeyKind.Done];

    private IReadOnlyList<string> _rows = DefaultRows;
    private Rect _area;
    private float _key, _gap;
    private int _columns = 1;

    /// <summary>When the keyboard opens by itself. Defaults to <see cref="OnScreenKeyboardMode.Gamepad"/>.</summary>
    public OnScreenKeyboardMode Mode { get; set; } = OnScreenKeyboardMode.Gamepad;

    /// <summary>
    /// The character rows, top to bottom (each character is one key; surrogate pairs aren't supported). The special
    /// row is added below them. Defaults to <see cref="DefaultRows"/>; set it for other layouts or languages.
    /// </summary>
    public IReadOnlyList<string> Rows
    {
        get => _rows;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            foreach (var row in value)
                if (string.IsNullOrEmpty(row)) throw new ArgumentException("Keyboard rows can't be empty.", nameof(value));
            _rows = value;
            Clamp();
        }
    }

    /// <summary>Key height (and the width of character keys), in pixels at display scale 1. Defaults to 52.</summary>
    public float KeySize { get; set; } = 52f;

    /// <summary>Label of the Shift key. Defaults to "Shift".</summary>
    public string ShiftLabel { get; set; } = "Shift";

    /// <summary>Label of the Space key. Defaults to "Space".</summary>
    public string SpaceLabel { get; set; } = "Space";

    /// <summary>Label of the Backspace key. Defaults to "Delete".</summary>
    public string BackspaceLabel { get; set; } = "Delete";

    /// <summary>Label of the Done key. Defaults to "Done".</summary>
    public string DoneLabel { get; set; } = "Done";

    /// <summary>Whether the keyboard is showing.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Whether Shift is on: character keys type upper case.</summary>
    public bool Shifted { get; internal set; }

    /// <summary>The selected key's row (the special row is <c>Rows.Count</c>).</summary>
    public int Row { get; private set; }

    /// <summary>The selected key's index in its row.</summary>
    public int Column { get; private set; }

    /// <summary>The number of rows, including the special row.</summary>
    public int RowCount => _rows.Count + 1;

    /// <summary>
    /// Shows the keyboard, with the first key selected. It types into the text field being edited (see
    /// <see cref="UiFocus.Focus"/> with <c>edit: true</c>) and closes again when editing stops.
    /// </summary>
    public void Open()
    {
        if (IsOpen) return;
        IsOpen = true;
        Shifted = false;
        Row = 0;
        Column = 0;
    }

    /// <summary>Hides the keyboard. Editing goes on with a physical keyboard.</summary>
    public void Close() => IsOpen = false;

    /// <summary>The number of keys in <paramref name="row"/>.</summary>
    public int KeysInRow(int row) => row == _rows.Count ? Specials.Length : _rows[row].Length;

    /// <summary>What key (<paramref name="row"/>, <paramref name="column"/>) does; <paramref name="character"/> is what it types, if anything.</summary>
    public OnScreenKeyKind KeyAt(int row, int column, out char character)
    {
        if (row == _rows.Count)
        {
            var kind = Specials[column];
            character = kind == OnScreenKeyKind.Space ? ' ' : '\0';
            return kind;
        }
        var c = _rows[row][column];
        character = Shifted ? char.ToUpperInvariant(c) : c;
        return OnScreenKeyKind.Character;
    }

    /// <summary>The text drawn on a key: its character (shifted as typed) or the special key's label.</summary>
    internal string? Label(int row, int column, out char character) =>
        KeyAt(row, column, out character) switch
        {
            OnScreenKeyKind.Character => null,
            OnScreenKeyKind.Shift => ShiftLabel,
            OnScreenKeyKind.Space => SpaceLabel,
            OnScreenKeyKind.Backspace => BackspaceLabel,
            _ => DoneLabel,
        };

    /// <summary>
    /// Moves the selection one key in <paramref name="direction"/> (a unit axis vector, y down). Left and right wrap
    /// within the row; up and down keep the horizontal position as well as the rows' lengths allow, and stop at the
    /// first and last rows.
    /// </summary>
    internal void Move(Vector2 direction)
    {
        if (direction.X != 0)
        {
            var n = KeysInRow(Row);
            Column = ((Column + Math.Sign(direction.X)) % n + n) % n;
        }
        else if (direction.Y != 0)
        {
            var to = Math.Clamp(Row + Math.Sign(direction.Y), 0, RowCount - 1);
            if (to == Row) return;
            // The same relative position across rows of different lengths.
            var from = KeysInRow(Row);
            var n = KeysInRow(to);
            Column = Math.Clamp((int)MathF.Floor((Column + 0.5f) / from * n), 0, n - 1);
            Row = to;
        }
    }

    /// <summary>Selects key (<paramref name="row"/>, <paramref name="column"/>), clamped to the layout.</summary>
    internal void Select(int row, int column)
    {
        Row = row;
        Column = column;
        Clamp();
    }

    private void Clamp()
    {
        Row = Math.Clamp(Row, 0, RowCount - 1);
        Column = Math.Clamp(Column, 0, KeysInRow(Row) - 1);
    }

    /// <summary>Where the keyboard sits in the window (pixels), set by <see cref="Layout"/>.</summary>
    internal Rect Area => _area;

    /// <summary>
    /// Lays the keyboard out at the bottom of a <paramref name="window"/>-pixel window, centered, with keys of
    /// <see cref="KeySize"/> × <paramref name="scale"/> pixels (narrower if the window is too small).
    /// </summary>
    internal void Layout(Vector2 window, float scale)
    {
        _columns = Specials.Length;
        foreach (var row in _rows) _columns = Math.Max(_columns, row.Length);
        scale = scale > 0 ? scale : 1f;
        _gap = MathF.Round(6f * scale);
        _key = MathF.Max(1f, KeySize * scale);
        var width = MathF.Min(window.X, _columns * (_key + _gap) + _gap);
        var keyWidth = (width - _gap * (_columns + 1)) / _columns;
        _key = MathF.Max(1f, MathF.Min(_key, keyWidth));
        var height = RowCount * (_key + _gap) + _gap;
        _area = new Rect((window.X - width) * 0.5f, window.Y - height, width, height);
    }

    /// <summary>The pixel rectangle of key (<paramref name="row"/>, <paramref name="column"/>), after <see cref="Layout"/>.</summary>
    internal Rect KeyRect(int row, int column)
    {
        var y = _area.Y + _gap + row * (_key + _gap);
        var inner = _area.Width - 2 * _gap;
        if (row == _rows.Count)
        {
            // The special row shares the full width.
            var n = Specials.Length;
            var w = (inner - _gap * (n - 1)) / n;
            return new Rect(_area.X + _gap + column * (w + _gap), y, w, _key);
        }
        var keyWidth = (inner - _gap * (_columns - 1)) / _columns;
        var count = _rows[row].Length;
        var rowWidth = count * keyWidth + (count - 1) * _gap;
        var x0 = _area.X + (_area.Width - rowWidth) * 0.5f;
        return new Rect(x0 + column * (keyWidth + _gap), y, keyWidth, _key);
    }

    /// <summary>The key under <paramref name="point"/> (window pixels), if any.</summary>
    internal bool HitTest(Vector2 point, out int row, out int column)
    {
        if (IsOpen && _area.Contains(point))
            for (row = 0; row < RowCount; row++)
                for (column = 0; column < KeysInRow(row); column++)
                    if (KeyRect(row, column).Contains(point)) return true;
        row = column = -1;
        return false;
    }
}
