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
/// 0..<see cref="MaxGamepads"/>-1 throw. A disconnected pad reads as released / 0.
/// </para>
/// Storage is fixed-size arrays; nothing allocates per frame.
/// </remarks>
public sealed class InputDevices
{
    /// <summary>Number of gamepad slots (pads 0..3).</summary>
    public const int MaxGamepads = 4;

    private const int KeyCount = 512;           // GLFW keys top out at 348
    private const int MouseButtonCount = 8;     // raylib defines 0..6
    private const int GamepadButtonCount = 18;  // raylib defines 0..17
    private const int GamepadAxisCount = 6;

    private readonly bool[] _keys = new bool[KeyCount];
    private readonly bool[] _prevKeys = new bool[KeyCount];
    private readonly bool[] _mouse = new bool[MouseButtonCount];
    private readonly bool[] _prevMouse = new bool[MouseButtonCount];
    private readonly bool[] _padConnected = new bool[MaxGamepads];
    private readonly bool[] _padButtons = new bool[MaxGamepads * GamepadButtonCount];
    private readonly bool[] _prevPadButtons = new bool[MaxGamepads * GamepadButtonCount];
    private readonly float[] _padAxes = new float[MaxGamepads * GamepadAxisCount];
    private MouseState _mouseState;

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

    // ---- Gamepads ----

    /// <summary>Whether a gamepad is connected in slot <paramref name="pad"/>.</summary>
    public bool IsGamepadConnected(int pad) => _padConnected[CheckPad(pad)];

    /// <summary>
    /// Marks slot <paramref name="pad"/> as connected or not. Disconnecting clears the pad's buttons
    /// and axes, so it reads as neutral and a later reconnect produces clean press edges.
    /// </summary>
    public void SetGamepadConnected(int pad, bool connected)
    {
        _padConnected[CheckPad(pad)] = connected;
        if (!connected)
        {
            Array.Clear(_padButtons, pad * GamepadButtonCount, GamepadButtonCount);
            Array.Clear(_padAxes, pad * GamepadAxisCount, GamepadAxisCount);
        }
    }

    /// <summary>Sets whether a gamepad button is held this frame.</summary>
    public void SetGamepadButton(int pad, GamepadButton button, bool down)
    {
        CheckPad(pad);
        if ((uint)button < GamepadButtonCount) _padButtons[pad * GamepadButtonCount + (int)button] = down;
    }

    /// <summary>
    /// Sets a gamepad axis value: -1..1 for sticks (y-down), 0..1 for triggers. Values are clamped
    /// to -1..1; NaN reads as 0. Deadzones are applied later by <see cref="InputActions"/>, not here.
    /// </summary>
    public void SetGamepadAxis(int pad, GamepadAxis axis, float value)
    {
        CheckPad(pad);
        if ((uint)axis < GamepadAxisCount)
            _padAxes[pad * GamepadAxisCount + (int)axis] = float.IsNaN(value) ? 0 : Math.Clamp(value, -1f, 1f);
    }

    /// <summary>Whether a gamepad button is held this frame. False for a disconnected pad.</summary>
    public bool IsGamepadButtonDown(int pad, GamepadButton button) =>
        _padConnected[CheckPad(pad)] && (uint)button < GamepadButtonCount
        && _padButtons[pad * GamepadButtonCount + (int)button];

    /// <summary>Whether a gamepad button went down this frame. False for a disconnected pad.</summary>
    public bool WasGamepadButtonPressed(int pad, GamepadButton button)
    {
        if (!_padConnected[CheckPad(pad)] || (uint)button >= GamepadButtonCount) return false;
        var i = pad * GamepadButtonCount + (int)button;
        return _padButtons[i] && !_prevPadButtons[i];
    }

    /// <summary>Whether a gamepad button was let go this frame. False for a disconnected pad.</summary>
    public bool WasGamepadButtonReleased(int pad, GamepadButton button)
    {
        if (!_padConnected[CheckPad(pad)] || (uint)button >= GamepadButtonCount) return false;
        var i = pad * GamepadButtonCount + (int)button;
        return !_padButtons[i] && _prevPadButtons[i];
    }

    /// <summary>A gamepad axis's raw value (no deadzone). 0 for a disconnected pad.</summary>
    public float GetGamepadAxis(int pad, GamepadAxis axis) =>
        _padConnected[CheckPad(pad)] && (uint)axis < GamepadAxisCount
            ? _padAxes[pad * GamepadAxisCount + (int)axis]
            : 0f;

    private static int CheckPad(int pad)
    {
        if ((uint)pad >= MaxGamepads)
            throw new ArgumentOutOfRangeException(nameof(pad), pad, $"Gamepad index must be 0..{MaxGamepads - 1}.");
        return pad;
    }
}
