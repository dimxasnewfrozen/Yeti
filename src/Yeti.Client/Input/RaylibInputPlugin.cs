using Raylib_cs;
using Yeti.Input;
using RlGamepadAxis = Raylib_cs.GamepadAxis;
using RlGamepadButton = Raylib_cs.GamepadButton;
using RlMouseButton = Raylib_cs.MouseButton;

namespace Yeti.Client.Input;

/// <summary>
/// Raylib input backend: each frame, writes keyboard, mouse, gamepad and touch state into Core's
/// <see cref="InputDevices"/> resource so <see cref="InputActions"/> can evaluate it.
/// <see cref="ClientPlugin"/> adds it (unless <see cref="WindowConfig.Features"/> leaves out
/// <see cref="ClientFeatures.Input"/>), so games don't need to.
/// </summary>
/// <remarks>
/// <para>
/// The system runs in <see cref="Phase.First"/>, after <see cref="InputPlugin"/> has called
/// <see cref="InputDevices.BeginFrame"/>. Gamepad triggers are remapped from raylib's -1..1
/// (-1 at rest) to Core's 0..1; sticks pass through unchanged. Typed characters from raylib's
/// <c>GetCharPressed</c> queue go to <see cref="InputDevices.Text"/>. Gamepad slots 0..<see cref="InputDevices.GamepadCount"/>-1
/// are polled (4 by default; GLFW supports up to 16).
/// </para>
/// <para>
/// Touch: with <see cref="ReadTouch"/> on, raylib's touch points (<c>GetTouchPointCount</c>, <c>GetTouchPointId</c>,
/// <c>GetTouchPosition</c>) become <see cref="InputDevices.Touches"/>: new ids begin, missing ones end, and losing window
/// focus cancels them all. It is off by default on desktops, where raylib's GLFW backend reports the mouse as touch
/// point 0, and on in browsers and on mobile.
/// </para>
/// <para>
/// Axis values are raw: the raylib 6.0 bundled with Raylib-cs 8.1.0 applies no deadzone in
/// <c>GetGamepadAxisMovement</c> (raylib 5.0 had a per-axis 0.1 cutoff, since removed), so the only
/// stick deadzone is the radial one in <see cref="InputActions.StickDeadzone"/>. Raylib does derive
/// the digital <see cref="Yeti.Input.GamepadButton.LeftTrigger2"/>/<see cref="Yeti.Input.GamepadButton.RightTrigger2"/>
/// buttons from the trigger axes with a raw threshold of 0.1, which is about 0.55 on Core's 0..1 scale.
/// </para>
/// </remarks>
public sealed class RaylibInputPlugin : IPlugin
{
    /// <summary>
    /// Whether raylib's touch points are written to <see cref="InputDevices.Touches"/>. Defaults to true in browsers and
    /// on Android and iOS, false on desktops (where raylib reports the mouse as a touch point).
    /// </summary>
    public bool ReadTouch { get; init; } = OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();

    /// <inheritdoc />
    public void Build(App app)
    {
        var devices = app.Resources.GetOrInsert(() => new InputDevices());
        app.AddSystem(Phase.First, new PollRaylibInputSystem(devices, ReadTouch), SystemOrder.Engine); // after Core's BeginFrame
    }

    /// <summary>Polls raylib and writes <see cref="InputDevices"/>. Allocation-free per frame.</summary>
    internal sealed class PollRaylibInputSystem(InputDevices devices, bool readTouch) : GameSystem
    {
        private readonly int[] _touchIds = new int[16];
        private bool _focused = true;

        private static readonly Key[] Keys = RaylibInputMapping.PollableKeys();
        private static readonly Yeti.Input.MouseButton[] MouseButtons = Enum.GetValues<Yeti.Input.MouseButton>();
        private static readonly Yeti.Input.GamepadAxis[] Axes = Enum.GetValues<Yeti.Input.GamepadAxis>();

        protected override void OnUpdate()
        {
            foreach (var key in Keys)
                devices.SetKey(key, Raylib.IsKeyDown((KeyboardKey)(int)key));
            for (var c = Raylib.GetCharPressed(); c != 0; c = Raylib.GetCharPressed())
                devices.AddText(c);

            devices.SetMousePosition(Raylib.GetMousePosition());
            devices.SetMouseDelta(Raylib.GetMouseDelta());
            devices.SetMouseWheel(Raylib.GetMouseWheelMove());
            foreach (var button in MouseButtons)
                devices.SetMouseButton(button, Raylib.IsMouseButtonDown((RlMouseButton)(int)button));

            for (var pad = 0; pad < devices.GamepadCount; pad++)
            {
                var connected = Raylib.IsGamepadAvailable(pad);
                devices.SetGamepadConnected(pad, connected);
                if (!connected) continue;

                for (var b = RaylibInputMapping.FirstGamepadButton; b <= RaylibInputMapping.LastGamepadButton; b++)
                    devices.SetGamepadButton(pad, (Yeti.Input.GamepadButton)b, Raylib.IsGamepadButtonDown(pad, (RlGamepadButton)b));

                foreach (var axis in Axes)
                {
                    var raw = Raylib.GetGamepadAxisMovement(pad, (RlGamepadAxis)(int)axis);
                    devices.SetGamepadAxis(pad, axis, RaylibInputMapping.ConvertAxis(axis, raw));
                }
            }

            if (readTouch) PollTouch();
        }

        private void PollTouch()
        {
            var focused = Raylib.IsWindowFocused();
            if (!focused)
            {
                if (_focused) devices.CancelAllTouches();
                _focused = false;
                return;
            }
            _focused = true;
            var count = Math.Min(Raylib.GetTouchPointCount(), _touchIds.Length);
            for (var i = 0; i < count; i++)
            {
                var id = Raylib.GetTouchPointId(i);
                _touchIds[i] = id;
                devices.SetTouch(id, Raylib.GetTouchPosition(i));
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
