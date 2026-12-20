using System.Numerics;

namespace Yeti.Input;

/// <summary>Per-frame mouse state, read through <see cref="InputDevices.Mouse"/>.</summary>
public struct MouseState
{
    /// <summary>Cursor position in window pixels, origin top-left, y-down.</summary>
    public Vector2 Position { readonly get; internal set; }

    /// <summary>Cursor movement this frame in pixels. Reset to zero by <see cref="InputDevices.BeginFrame"/>.</summary>
    public Vector2 Delta { readonly get; internal set; }

    /// <summary>
    /// Vertical wheel movement this frame (positive = away from the user, as raylib reports it).
    /// Reset to zero by <see cref="InputDevices.BeginFrame"/>.
    /// </summary>
    public float Wheel { readonly get; internal set; }
}

/// <summary>Where a <see cref="TouchPoint"/> is in its life.</summary>
public enum TouchPhase : byte
{
    /// <summary>The finger went down this frame.</summary>
    Began,
    /// <summary>Down, and moved this frame.</summary>
    Moved,
    /// <summary>Down, and didn't move this frame.</summary>
    Stationary,
    /// <summary>Lifted this frame. The point is gone next frame.</summary>
    Ended,
    /// <summary>Taken away by the system this frame (a gesture, a call). The point is gone next frame.</summary>
    Canceled,
}

/// <summary>One touch on a touch screen, as listed by <see cref="InputDevices.Touches"/>.</summary>
/// <param name="Id">The backend's id for this finger, stable while it is down. Ids may be reused after it lifts.</param>
/// <param name="Position">Position in window pixels, origin top-left, y-down.</param>
/// <param name="Delta">Movement this frame in pixels.</param>
/// <param name="Phase">Where the touch is in its life.</param>
public readonly record struct TouchPoint(int Id, Vector2 Position, Vector2 Delta, TouchPhase Phase)
{
    /// <summary>True while the finger is on the screen (<see cref="TouchPhase.Began"/>, <see cref="TouchPhase.Moved"/>
    /// or <see cref="TouchPhase.Stationary"/>).</summary>
    public bool IsDown => Phase is TouchPhase.Began or TouchPhase.Moved or TouchPhase.Stationary;
}

/// <summary>
/// Raw device state: what is held this frame and what was held last frame, for edge detection.
/// An app resource added by <see cref="InputPlugin"/>.
/// </summary>
/// <remarks>
/// <para>
/// A platform backend (e.g. raylib in Yeti.Client) writes this during <see cref="Phase.First"/>,
/// after <see cref="InputPlugin"/> has called <see cref="BeginFrame"/>. Current state persists between
/// frames, so a backend may either write every key each frame or only report changes.
/// Core never writes it, so on a headless server everything reads as released.
/// </para>
/// <para>
/// Out-of-range <see cref="Key"/>, <see cref="MouseButton"/>, <see cref="GamepadButton"/> and
/// <see cref="GamepadAxis"/> values are ignored by setters and read as released / 0. Pad indices outside
/// 0..<see cref="MaxGamepads"/>-1 throw; pads from <see cref="GamepadCount"/> up to that limit always read as
/// disconnected and ignore writes. A disconnected pad reads as released / 0, and button and axis
/// writes to it are ignored, so a backend calls <see cref="SetGamepadConnected"/> before writing a pad.
/// </para>
/// <para>
/// UI capture: an immediate-mode UI that has the mouse or keyboard sets <see cref="MouseCapturedByUI"/> /
/// <see cref="KeyboardCapturedByUI"/> / <see cref="GamepadCapturedByUI"/>. The raw queries on this class are unaffected; only
/// <see cref="InputAction"/> bindings honour capture.
/// </para>
/// <para>
/// Touch: a backend reports fingers with <see cref="SetTouch"/> and <see cref="EndTouch"/>; games read
/// <see cref="Touches"/>, or bind touch controls to actions through an <see cref="IInputSource"/>. Touches don't
/// emulate the mouse here; a backend may do that itself.
/// </para>
/// Storage is fixed-size arrays; nothing allocates per frame (the touch list grows once if more fingers than
/// expected are down, then is reused).
/// </remarks>
public sealed class InputDevices
{
    /// <summary>
    /// The most gamepad slots any backend supports: 16 (GLFW's joystick limit). Pad indices are validated against it;
    /// how many slots are polled is <see cref="GamepadCount"/>.
    /// </summary>
    public const int MaxGamepads = 16;

    /// <summary>The default <see cref="GamepadCount"/>: 4.</summary>
    public const int DefaultGamepadCount = 4;

    private const int KeyCount = 512;           // GLFW keys top out at 348
    private const int MouseButtonCount = 8;     // raylib defines 0..6
    private const int GamepadButtonCount = 18;  // raylib defines 0..17
    private const int GamepadAxisCount = 6;

    private readonly bool[] _keys = new bool[KeyCount];
    private readonly bool[] _prevKeys = new bool[KeyCount];
    private readonly bool[] _mouse = new bool[MouseButtonCount];
    private readonly bool[] _prevMouse = new bool[MouseButtonCount];
    private int _gamepadCount;
    private bool[] _padConnected = [];
    private GamepadLayout[] _padLayouts = [];
    private bool[] _padButtons = [];
    private bool[] _prevPadButtons = [];
    private float[] _padAxes = [];
    private readonly bool[] _keySuppressed = new bool[KeyCount];
    private readonly bool[] _mouseSuppressed = new bool[MouseButtonCount];
    private bool[] _padButtonSuppressed = [];
    private bool[] _padAxisSuppressed = [];
    private MouseState _mouseState;
    private char[] _text = new char[32];
    private int _textCount;
    private TouchPoint[] _touches = new TouchPoint[10];
    private int _touchCount;

    /// <summary>Creates the devices with <paramref name="gamepadCount"/> gamepad slots (see <see cref="GamepadCount"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gamepadCount"/> is outside 0..<see cref="MaxGamepads"/>.</exception>
    public InputDevices(int gamepadCount = DefaultGamepadCount) => GamepadCount = gamepadCount;

    /// <summary>
    /// How many gamepad slots are tracked and polled, 0..<see cref="MaxGamepads"/>; 4 by default. Pads 0..GamepadCount-1
    /// can connect; higher indices read as disconnected. Set it while building the app (e.g.
    /// <c>app.Resources.Get&lt;InputDevices&gt;().GamepadCount = 8</c>); changing it reallocates and clears all pad state.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..<see cref="MaxGamepads"/>.</exception>
    public int GamepadCount
    {
        get => _gamepadCount;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxGamepads);
            _gamepadCount = value;
            _padConnected = new bool[value];
            _padLayouts = new GamepadLayout[value];
            _padButtons = new bool[value * GamepadButtonCount];
            _prevPadButtons = new bool[value * GamepadButtonCount];
            _padAxes = new float[value * GamepadAxisCount];
            _padButtonSuppressed = new bool[value * GamepadButtonCount];
            _padAxisSuppressed = new bool[value * GamepadAxisCount];
        }
    }

    /// <summary>
    /// Set by the UI while it owns the mouse (e.g. the cursor is over a window or a widget is being
    /// dragged). While true, mouse-button bindings of <see cref="InputAction"/>s contribute nothing, so a
    /// click on the UI never presses a gameplay action. A button that is held when capture begins reads as
    /// released to actions (they report <see cref="InputAction.WasReleased"/>, so nothing sticks down), and a
    /// button pressed during capture stays ignored by actions until it is released, even if capture ends
    /// first, so ending capture never creates a press edge. Raw queries (<see cref="IsMouseDown"/> etc.),
    /// <see cref="Mouse"/> position, delta and wheel still report the truth.
    /// </summary>
    /// <remarks>Persists until changed. The UI is expected to set it every frame; Core never sets it.</remarks>
    public bool MouseCapturedByUI { get; set; }

    /// <summary>
    /// Set by the UI while it owns the keyboard (e.g. a text field has focus). While true, key bindings of
    /// <see cref="InputAction"/>s contribute nothing, with the same release and re-press rules as
    /// <see cref="MouseCapturedByUI"/>. Raw queries (<see cref="IsKeyDown"/> etc.) still report the truth.
    /// Gamepads are captured separately, by <see cref="GamepadCapturedByUI"/>.
    /// </summary>
    /// <remarks>Persists until changed. The UI is expected to set it every frame; Core never sets it.</remarks>
    public bool KeyboardCapturedByUI { get; set; }

    /// <summary>
    /// Set by a UI that takes the gamepads too (e.g. an in-game editor while editing). While true, gamepad button,
    /// axis and stick bindings of <see cref="InputAction"/>s contribute nothing, with the same release and re-press
    /// rules as <see cref="MouseCapturedByUI"/>: a held button or a deflected axis (past the press threshold) stays
    /// ignored by actions until it is released or returns to rest, so ending capture never creates a press edge.
    /// Raw queries (<see cref="IsGamepadButtonDown"/>, <see cref="GetGamepadAxis"/> etc.) still report the truth.
    /// </summary>
    /// <remarks>Persists until changed. The UI is expected to set it every frame; Core never sets it.</remarks>
    public bool GamepadCapturedByUI { get; set; }

    /// <summary>
    /// Starts a new frame: copies current button state to the previous-frame state and resets the
    /// per-frame mouse <see cref="MouseState.Delta"/> and <see cref="MouseState.Wheel"/>.
    /// <see cref="InputPlugin"/> calls this first thing in <see cref="Phase.First"/>; backends don't.
    /// </summary>
    public void BeginFrame()
    {
        Array.Copy(_keys, _prevKeys, KeyCount);
        Array.Copy(_mouse, _prevMouse, MouseButtonCount);
        Array.Copy(_padButtons, _prevPadButtons, _padButtons.Length);
        _mouseState.Delta = Vector2.Zero;
        _mouseState.Wheel = 0;
        _textCount = 0;
        // Lifted touches go; the rest start the frame still, until the backend reports movement.
        var kept = 0;
        for (var i = 0; i < _touchCount; i++)
        {
            var t = _touches[i];
            if (!t.IsDown) continue;
            _touches[kept++] = t with { Delta = Vector2.Zero, Phase = TouchPhase.Stationary };
        }
        _touchCount = kept;
    }

    /// <summary>
    /// Updates which held keys/buttons actions must ignore because of UI capture: anything held while its
    /// device is captured is suppressed until released. Called by InputPlugin before evaluating actions.
    /// </summary>
    internal void UpdateCapture()
    {
        UpdateSuppression(_keys, _keySuppressed, KeyboardCapturedByUI);
        UpdateSuppression(_mouse, _mouseSuppressed, MouseCapturedByUI);
        UpdateSuppression(_padButtons, _padButtonSuppressed, GamepadCapturedByUI);
        for (var i = 0; i < _padAxes.Length; i++) // an axis counts as held while deflected past the press threshold
            _padAxisSuppressed[i] = MathF.Abs(_padAxes[i]) > InputAction.PressThreshold && (GamepadCapturedByUI || _padAxisSuppressed[i]);
    }

    private static void UpdateSuppression(bool[] down, bool[] suppressed, bool captured)
    {
        for (var i = 0; i < down.Length; i++)
            suppressed[i] = down[i] && (captured || suppressed[i]);
    }

    /// <summary>Key state as actions see it: false while captured by the UI or suppressed.</summary>
    internal bool IsKeyDownForActions(Key key) =>
        (uint)key < KeyCount && _keys[(int)key] && !_keySuppressed[(int)key];

    /// <summary>Mouse-button state as actions see it: false while captured by the UI or suppressed.</summary>
    internal bool IsMouseDownForActions(MouseButton button) =>
        (uint)button < MouseButtonCount && _mouse[(int)button] && !_mouseSuppressed[(int)button];

    /// <summary>Gamepad button state as actions see it: false while captured by the UI or suppressed.</summary>
    internal bool IsGamepadButtonDownForActions(int pad, GamepadButton button) =>
        IsGamepadButtonDown(pad, button) && !_padButtonSuppressed[pad * GamepadButtonCount + (int)button]; // down implies pad < count

    /// <summary>A gamepad axis as actions see it: 0 while captured by the UI, or while deflected since capture.</summary>
    internal float GetGamepadAxisForActions(int pad, GamepadAxis axis)
    {
        var v = GetGamepadAxis(pad, axis);
        if (v == 0f) return 0f;
        var i = pad * GamepadAxisCount + (int)axis;
        return GamepadCapturedByUI || _padAxisSuppressed[i] ? 0f : v;
    }

    // ---- Keyboard ----

    /// <summary>Sets whether <paramref name="key"/> is held this frame.</summary>
    public void SetKey(Key key, bool down)
    {
        if ((uint)key < KeyCount) _keys[(int)key] = down;
    }

    /// <summary>Whether <paramref name="key"/> is held this frame.</summary>
    public bool IsKeyDown(Key key) => (uint)key < KeyCount && _keys[(int)key];

    /// <summary>Whether <paramref name="key"/> went down this frame.</summary>
    public bool WasKeyPressed(Key key) => (uint)key < KeyCount && _keys[(int)key] && !_prevKeys[(int)key];

    /// <summary>Whether <paramref name="key"/> was let go this frame.</summary>
    public bool WasKeyReleased(Key key) => (uint)key < KeyCount && !_keys[(int)key] && _prevKeys[(int)key];

    // ---- Text ----

    /// <summary>
    /// The characters typed this frame, in order, as UTF-16 (a character outside the BMP is a surrogate pair). It
    /// holds printable text only, with the OS keyboard layout and key repeat applied; editing keys (Backspace,
    /// Delete, Enter, arrows, Home/End) aren't in it, so read them with <see cref="WasKeyPressed"/>. Emptied by
    /// <see cref="BeginFrame"/>. Unaffected by <see cref="KeyboardCapturedByUI"/>: a focused text field is what reads it.
    /// </summary>
    /// <remarks>The span is valid until the next <see cref="BeginFrame"/> or <see cref="AddText(int)"/>.</remarks>
    public ReadOnlySpan<char> Text => _text.AsSpan(0, _textCount);

    /// <summary>
    /// Appends a typed Unicode code point to <see cref="Text"/>. Called by the platform backend in
    /// <see cref="Phase.First"/>; control characters and invalid code points are ignored.
    /// </summary>
    public void AddText(int codePoint)
    {
        if (codePoint < 0x20 || codePoint is 0x7F or > 0x10FFFF || codePoint is >= 0xD800 and <= 0xDFFF) return;
        if (_textCount + 2 > _text.Length) Array.Resize(ref _text, _text.Length * 2); // grows once, then reused
        if (codePoint < 0x10000)
        {
            _text[_textCount++] = (char)codePoint;
            return;
        }
        var v = codePoint - 0x10000;
        _text[_textCount++] = (char)(0xD800 + (v >> 10));
        _text[_textCount++] = (char)(0xDC00 + (v & 0x3FF));
    }

    // ---- Mouse ----

    /// <summary>Cursor position, movement and wheel for this frame.</summary>
    public MouseState Mouse => _mouseState;

    /// <summary>Sets the cursor position in window pixels.</summary>
    public void SetMousePosition(Vector2 position) => _mouseState.Position = position;

    /// <summary>Sets this frame's cursor movement in pixels.</summary>
    public void SetMouseDelta(Vector2 delta) => _mouseState.Delta = delta;

    /// <summary>Sets this frame's vertical wheel movement.</summary>
    public void SetMouseWheel(float wheel) => _mouseState.Wheel = wheel;

    /// <summary>Sets whether a mouse button is held this frame.</summary>
    public void SetMouseButton(MouseButton button, bool down)
    {
        if ((uint)button < MouseButtonCount) _mouse[(int)button] = down;
    }

    /// <summary>Whether a mouse button is held this frame.</summary>
    public bool IsMouseDown(MouseButton button) => (uint)button < MouseButtonCount && _mouse[(int)button];

    /// <summary>Whether a mouse button went down this frame.</summary>
    public bool WasMousePressed(MouseButton button) =>
        (uint)button < MouseButtonCount && _mouse[(int)button] && !_prevMouse[(int)button];

    /// <summary>Whether a mouse button was let go this frame.</summary>
    public bool WasMouseReleased(MouseButton button) =>
        (uint)button < MouseButtonCount && !_mouse[(int)button] && _prevMouse[(int)button];

    // ---- Touch ----

    /// <summary>
    /// The touches this frame, in the order they began: fingers that are down, plus those that ended or were canceled
    /// this frame. Valid until the next <see cref="BeginFrame"/>, <see cref="SetTouch"/> or <see cref="EndTouch"/>.
    /// Empty on desktops and servers.
    /// </summary>
    public ReadOnlySpan<TouchPoint> Touches => _touches.AsSpan(0, _touchCount);

    /// <summary>Gets the touch with <paramref name="id"/>, if it is listed in <see cref="Touches"/> this frame.</summary>
    public bool TryGetTouch(int id, out TouchPoint touch)
    {
        var i = IndexOfTouch(id);
        touch = i >= 0 ? _touches[i] : default;
        return i >= 0;
    }

    /// <summary>
    /// Reports finger <paramref name="id"/> down at <paramref name="position"/> (window pixels). A new id begins a touch
    /// (<see cref="TouchPhase.Began"/>); a known one moves (<see cref="TouchPhase.Moved"/>, adding to its delta) if the
    /// position changed. Called by the platform backend in <see cref="Phase.First"/>. An id that ended this frame is
    /// ignored until the next frame; report it again then to begin a new touch.
    /// </summary>
    public void SetTouch(int id, Vector2 position)
    {
        var i = IndexOfTouch(id);
        if (i >= 0)
        {
            var t = _touches[i];
            if (!t.IsDown || t.Position == position) return;
            _touches[i] = t with
            {
                Position = position,
                Delta = t.Delta + (position - t.Position),
                Phase = t.Phase == TouchPhase.Began ? TouchPhase.Began : TouchPhase.Moved,
            };
            return;
        }
        if (_touchCount == _touches.Length) Array.Resize(ref _touches, _touches.Length * 2); // grows once, then reused
        _touches[_touchCount++] = new TouchPoint(id, position, Vector2.Zero, TouchPhase.Began);
    }

    /// <summary>
    /// Reports finger <paramref name="id"/> lifted (<see cref="TouchPhase.Ended"/>) or, with
    /// <paramref name="canceled"/>, taken away by the system (<see cref="TouchPhase.Canceled"/>). It stays in
    /// <see cref="Touches"/> for this frame. Unknown ids are ignored.
    /// </summary>
    public void EndTouch(int id, bool canceled = false)
    {
        var i = IndexOfTouch(id);
        if (i < 0 || !_touches[i].IsDown) return;
        _touches[i] = _touches[i] with { Phase = canceled ? TouchPhase.Canceled : TouchPhase.Ended };
    }

    /// <summary>Ends every touch as <see cref="TouchPhase.Canceled"/>, e.g. when the window loses focus.</summary>
    public void CancelAllTouches()
    {
        for (var i = 0; i < _touchCount; i++)
            if (_touches[i].IsDown)
                _touches[i] = _touches[i] with { Phase = TouchPhase.Canceled };
    }

    private int IndexOfTouch(int id)
    {
        for (var i = 0; i < _touchCount; i++)
            if (_touches[i].Id == id) return i;
        return -1;
    }

    // ---- Gamepads ----

    /// <summary>Whether a gamepad is connected in slot <paramref name="pad"/>.</summary>
    public bool IsGamepadConnected(int pad) => HasPad(pad) && _padConnected[pad];

    /// <summary>
    /// Marks slot <paramref name="pad"/> as connected or not. Disconnecting clears the pad's buttons
    /// and axes, so it reads as neutral and a later reconnect produces clean press edges. Buttons held at
    /// the moment of disconnecting report <see cref="WasGamepadButtonReleased"/> on that frame.
    /// </summary>
    public void SetGamepadConnected(int pad, bool connected)
    {
        if (!HasPad(pad)) return;
        _padConnected[pad] = connected;
        if (!connected)
        {
            Array.Clear(_padButtons, pad * GamepadButtonCount, GamepadButtonCount);
            Array.Clear(_padAxes, pad * GamepadAxisCount, GamepadAxisCount);
        }
    }

    /// <summary>Sets whether a gamepad button is held this frame. Ignored while the pad is disconnected.</summary>
    public void SetGamepadButton(int pad, GamepadButton button, bool down)
    {
        if (!IsGamepadConnected(pad)) return;
        if ((uint)button < GamepadButtonCount) _padButtons[pad * GamepadButtonCount + (int)button] = down;
    }

    /// <summary>
    /// Sets a gamepad axis value: -1..1 for sticks (y-down), 0..1 for triggers. Values are clamped
    /// to -1..1; NaN reads as 0. Deadzones are applied later by <see cref="InputActions"/>, not here.
    /// Ignored while the pad is disconnected.
    /// </summary>
    public void SetGamepadAxis(int pad, GamepadAxis axis, float value)
    {
        if (!IsGamepadConnected(pad)) return;
        if ((uint)axis < GamepadAxisCount)
            _padAxes[pad * GamepadAxisCount + (int)axis] = float.IsNaN(value) ? 0 : Math.Clamp(value, -1f, 1f);
    }

    /// <summary>Whether a gamepad button is held this frame. False for a disconnected pad.</summary>
    public bool IsGamepadButtonDown(int pad, GamepadButton button) =>
        IsGamepadConnected(pad) && (uint)button < GamepadButtonCount
        && _padButtons[pad * GamepadButtonCount + (int)button];

    /// <summary>Whether a gamepad button went down this frame. False for a disconnected pad.</summary>
    public bool WasGamepadButtonPressed(int pad, GamepadButton button)
    {
        if (!IsGamepadConnected(pad) || (uint)button >= GamepadButtonCount) return false;
        var i = pad * GamepadButtonCount + (int)button;
        return _padButtons[i] && !_prevPadButtons[i];
    }

    /// <summary>
    /// Whether a gamepad button was let go this frame, including because the pad disconnected while it
    /// was held (matching <see cref="InputAction.WasReleased"/>).
    /// </summary>
    public bool WasGamepadButtonReleased(int pad, GamepadButton button)
    {
        if (!HasPad(pad) || (uint)button >= GamepadButtonCount) return false;
        var i = pad * GamepadButtonCount + (int)button;
        return !_padButtons[i] && _prevPadButtons[i];
    }

    /// <summary>A gamepad axis's raw value (no deadzone). 0 for a disconnected pad.</summary>
    public float GetGamepadAxis(int pad, GamepadAxis axis) =>
        IsGamepadConnected(pad) && (uint)axis < GamepadAxisCount
            ? _padAxes[pad * GamepadAxisCount + (int)axis]
            : 0f;

    /// <summary>
    /// The button layout of the pad in slot <paramref name="pad"/>, for showing the right labels (A or Cross); the backend
    /// sets it when the pad connects. <see cref="GamepadLayout.Generic"/> when unknown or nothing is connected.
    /// </summary>
    public GamepadLayout GetGamepadLayout(int pad) => IsGamepadConnected(pad) ? _padLayouts[pad] : GamepadLayout.Generic;

    /// <summary>Sets the button layout of the pad in slot <paramref name="pad"/> (backends, tests). Ignored for a slot that isn't tracked.</summary>
    public void SetGamepadLayout(int pad, GamepadLayout layout)
    {
        if (HasPad(pad)) _padLayouts[pad] = layout;
    }

    /// <summary>Whether slot <paramref name="pad"/> is tracked (below <see cref="GamepadCount"/>); throws outside 0..<see cref="MaxGamepads"/>-1.</summary>
    private bool HasPad(int pad)
    {
        if ((uint)pad >= MaxGamepads)
            throw new ArgumentOutOfRangeException(nameof(pad), pad, $"Gamepad index must be 0..{MaxGamepads - 1}.");
        return pad < _gamepadCount;
    }
}
