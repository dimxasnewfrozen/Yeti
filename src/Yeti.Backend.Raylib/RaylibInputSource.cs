using Raylib_cs;
using Yeti.Input;
using Rl = Raylib_cs.Raylib;
using RlGamepadAxis = Raylib_cs.GamepadAxis;
using RlGamepadButton = Raylib_cs.GamepadButton;
using RlMouseButton = Raylib_cs.MouseButton;

namespace Yeti.Backend.Raylib;

/// <summary>
/// raylib input: keyboard, typed characters, mouse, gamepads and (when asked) touch points into
/// <see cref="InputDevices"/>. Allocation-free per frame. The client's <c>InputBackendPlugin</c> polls it in
/// <c>Phase.First</c>, after Core's <see cref="InputDevices.BeginFrame"/>.
/// </summary>
/// <remarks>
/// <para>
/// Gamepad triggers are remapped from raylib's -1..1 (-1 at rest) to Core's 0..1; sticks pass through unchanged. Typed
/// characters from raylib's <c>GetCharPressed</c> queue go to <see cref="InputDevices.Text"/>. Gamepad slots
/// 0..<see cref="InputDevices.GamepadCount"/>-1 are polled (4 by default; GLFW supports up to 16).
/// </para>
/// <para>
/// Touch: when the plugin's <c>ReadTouch</c> is on, raylib's touch points (<c>GetTouchPointCount</c>,
/// <c>GetTouchPointId</c>, <c>GetTouchPosition</c>) become <see cref="InputDevices.Touches"/>: new ids begin, missing ones
/// end, and losing window focus cancels them all. It is off by default on desktops, where raylib's GLFW backend reports
/// the mouse as touch point 0, and on in browsers and on mobile.
/// </para>
/// <para>
/// Axis values are raw: the raylib 6.0 bundled with Raylib-cs 8.1.0 applies no deadzone in
/// <c>GetGamepadAxisMovement</c> (raylib 5.0 had a per-axis 0.1 cutoff, since removed), so the only stick deadzone is
/// the radial one in <c>InputActions.StickDeadzone</c>. Raylib does derive the digital
/// <see cref="Yeti.Input.GamepadButton.LeftTrigger2"/>/<see cref="Yeti.Input.GamepadButton.RightTrigger2"/> buttons
/// from the trigger axes with a raw threshold of 0.1, which is about 0.55 on Core's 0..1 scale.
/// </para>
/// </remarks>
internal sealed class RaylibInputSource : IPlatformInput
{
    private readonly int[] _touchIds = new int[16];
    private readonly bool[] _padSeen = new bool[InputDevices.MaxGamepads];
    private readonly GamepadLayout[] _padLayouts = new GamepadLayout[InputDevices.MaxGamepads];
    private bool _focused = true;

    private static readonly Key[] Keys = RaylibInputMapping.PollableKeys();
    private static readonly Yeti.Input.MouseButton[] MouseButtons = Enum.GetValues<Yeti.Input.MouseButton>();
    private static readonly Yeti.Input.GamepadAxis[] Axes = Enum.GetValues<Yeti.Input.GamepadAxis>();

    /// <inheritdoc />
    public void Poll(InputDevices devices, bool readTouch)
    {
        foreach (var key in Keys)
            devices.SetKey(key, Rl.IsKeyDown((KeyboardKey)(int)key));
        for (var c = Rl.GetCharPressed(); c != 0; c = Rl.GetCharPressed())
            devices.AddText(c);

        devices.SetMousePosition(Rl.GetMousePosition());
        devices.SetMouseDelta(Rl.GetMouseDelta());
        devices.SetMouseWheel(Rl.GetMouseWheelMove());
        foreach (var button in MouseButtons)
            devices.SetMouseButton(button, Rl.IsMouseButtonDown((RlMouseButton)(int)button));

        for (var pad = 0; pad < devices.GamepadCount; pad++)
        {
            var connected = Rl.IsGamepadAvailable(pad);
            devices.SetGamepadConnected(pad, connected);
            if (!connected)
            {
                _padSeen[pad] = false;
                continue;
            }
            if (!_padSeen[pad])
            {
                // M21 SR4: raylib reports only a name, so the layout is a guess from it (once per connect).
                _padSeen[pad] = true;
                _padLayouts[pad] = GamepadLayoutNames.FromName(Rl.GetGamepadName_(pad));
            }
            devices.SetGamepadLayout(pad, _padLayouts[pad]);

            for (var b = RaylibInputMapping.FirstGamepadButton; b <= RaylibInputMapping.LastGamepadButton; b++)
                devices.SetGamepadButton(pad, (Yeti.Input.GamepadButton)b, Rl.IsGamepadButtonDown(pad, (RlGamepadButton)b));

            foreach (var axis in Axes)
            {
                var raw = Rl.GetGamepadAxisMovement(pad, (RlGamepadAxis)(int)axis);
                devices.SetGamepadAxis(pad, axis, RaylibInputMapping.ConvertAxis(axis, raw));
            }
        }

        if (readTouch) PollTouch(devices);
    }

    private void PollTouch(InputDevices devices)
    {
        var focused = Rl.IsWindowFocused();
        if (!focused)
        {
            if (_focused) devices.CancelAllTouches();
            _focused = false;
            return;
        }
        _focused = true;
        var count = Math.Min(Rl.GetTouchPointCount(), _touchIds.Length);
        for (var i = 0; i < count; i++)
        {
            var id = Rl.GetTouchPointId(i);
            _touchIds[i] = id;
            devices.SetTouch(id, Rl.GetTouchPosition(i));
        }
        // Fingers no longer reported have lifted.
        var touches = devices.Touches;
        for (var t = 0; t < touches.Length; t++)
        {
            var touch = touches[t];
            if (!touch.IsDown || Array.IndexOf(_touchIds, touch.Id, 0, count) >= 0) continue;
            devices.EndTouch(touch.Id);
            touches = devices.Touches; // EndTouch rewrites the entry in place; re-read the span
        }
    }
}

/// <summary>Pure conversions between raylib's input values and Core's. Unit-tested.</summary>
internal static class RaylibInputMapping
{
    /// <summary>First real gamepad button (0 is <c>Unknown</c>).</summary>
    internal const int FirstGamepadButton = (int)Yeti.Input.GamepadButton.LeftFaceUp;

    /// <summary>Last gamepad button raylib defines.</summary>
    internal const int LastGamepadButton = (int)Yeti.Input.GamepadButton.RightThumb;

    /// <summary>Every <see cref="Key"/> worth polling: all defined values except <see cref="Key.None"/>.</summary>
    internal static Key[] PollableKeys()
    {
        var all = Enum.GetValues<Key>();
        var result = new List<Key>(all.Length);
        foreach (var key in all)
            if (key != Key.None) result.Add(key);
        return result.ToArray();
    }

    /// <summary>
    /// Converts a raylib trigger value (-1..1, -1 at rest) to Core's 0..1 (0 at rest).
    /// Out-of-range input is clamped and NaN becomes 0.
    /// </summary>
    internal static float RemapTrigger(float raylibValue) =>
        float.IsNaN(raylibValue) ? 0f : Math.Clamp((raylibValue + 1f) / 2f, 0f, 1f);

    /// <summary>
    /// Converts a raylib axis value to Core's convention: triggers via <see cref="RemapTrigger"/>,
    /// sticks unchanged (both use y-down, -1..1).
    /// </summary>
    internal static float ConvertAxis(Yeti.Input.GamepadAxis axis, float raylibValue) =>
        axis is Yeti.Input.GamepadAxis.LeftTrigger or Yeti.Input.GamepadAxis.RightTrigger
            ? RemapTrigger(raylibValue)
            : raylibValue;
}
