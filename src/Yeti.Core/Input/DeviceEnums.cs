namespace Yeti.Input;

/// <summary>A mouse button. Values equal raylib's <c>MouseButton</c>, so a backend can cast directly.</summary>
public enum MouseButton
{
    /// <summary>Left (primary) button.</summary>
    Left = 0,
    /// <summary>Right (secondary) button.</summary>
    Right = 1,
    /// <summary>Middle button (pressing the wheel).</summary>
    Middle = 2,
    /// <summary>Side button on advanced mice.</summary>
    Side = 3,
    /// <summary>Extra button on advanced mice.</summary>
    Extra = 4,
    /// <summary>Forward button on advanced mice.</summary>
    Forward = 5,
    /// <summary>Back button on advanced mice.</summary>
    Back = 6,
}

/// <summary>
/// A gamepad button, named by position rather than by label so bindings work on any controller.
/// Values equal raylib's <c>GamepadButton</c>, so a backend can cast directly.
/// </summary>
/// <remarks>
/// <para>
/// "Left face" is the d-pad and "right face" is the four action buttons, each named by where it sits
/// in the diamond:
/// </para>
/// <list type="table">
/// <listheader><term>Button</term><description>Xbox / PlayStation / Nintendo label</description></listheader>
/// <item><term><see cref="RightFaceDown"/></term><description>A / Cross / B</description></item>
/// <item><term><see cref="RightFaceRight"/></term><description>B / Circle / A</description></item>
/// <item><term><see cref="RightFaceLeft"/></term><description>X / Square / Y</description></item>
/// <item><term><see cref="RightFaceUp"/></term><description>Y / Triangle / X</description></item>
/// </list>
/// <para>
/// Triggers "1" are the shoulder bumpers (LB/RB, L1/R1) and triggers "2" the back triggers (LT/RT,
/// L2/R2) as digital buttons; their analog values are <see cref="GamepadAxis.LeftTrigger"/> and
/// <see cref="GamepadAxis.RightTrigger"/>.
/// </para>
/// </remarks>
public enum GamepadButton
{
    /// <summary>Unknown button; never reported as down by a well-behaved backend.</summary>
    Unknown = 0,
    /// <summary>D-pad up.</summary>
    LeftFaceUp = 1,
    /// <summary>D-pad right.</summary>
    LeftFaceRight = 2,
    /// <summary>D-pad down.</summary>
    LeftFaceDown = 3,
    /// <summary>D-pad left.</summary>
    LeftFaceLeft = 4,
    /// <summary>Top action button (Xbox Y, PlayStation Triangle).</summary>
    RightFaceUp = 5,
    /// <summary>Right action button (Xbox B, PlayStation Circle).</summary>
    RightFaceRight = 6,
    /// <summary>Bottom action button (Xbox A, PlayStation Cross). The usual "confirm" or "jump".</summary>
    RightFaceDown = 7,
    /// <summary>Left action button (Xbox X, PlayStation Square).</summary>
    RightFaceLeft = 8,
    /// <summary>Left bumper (LB, L1).</summary>
    LeftTrigger1 = 9,
    /// <summary>Left trigger as a digital button (LT, L2).</summary>
    LeftTrigger2 = 10,
    /// <summary>Right bumper (RB, R1).</summary>
    RightTrigger1 = 11,
    /// <summary>Right trigger as a digital button (RT, R2).</summary>
    RightTrigger2 = 12,
    /// <summary>Left center button (Back/View, Select/Share).</summary>
    MiddleLeft = 13,
    /// <summary>Middle center button (Xbox/Guide, PS).</summary>
    Middle = 14,
    /// <summary>Right center button (Start/Menu, Options).</summary>
    MiddleRight = 15,
    /// <summary>Left stick pressed in (L3).</summary>
    LeftThumb = 16,
    /// <summary>Right stick pressed in (R3).</summary>
    RightThumb = 17,
}

/// <summary>
/// A gamepad analog axis. Values equal raylib's <c>GamepadAxis</c>, so a backend can cast directly.
/// </summary>
/// <remarks>
/// Stick axes range -1..1 and are y-down: pushing a stick up gives a negative Y, matching raylib and
/// Yeti's 2D world space. Triggers range 0 (released) to 1 (fully pressed) in
/// <see cref="InputDevices"/>; raylib reports them as -1..1, so a backend remaps with <c>(v + 1) / 2</c>.
/// </remarks>
public enum GamepadAxis
{
    /// <summary>Left stick horizontal, -1 left to 1 right.</summary>
    LeftX = 0,
    /// <summary>Left stick vertical, -1 up to 1 down.</summary>
    LeftY = 1,
    /// <summary>Right stick horizontal, -1 left to 1 right.</summary>
    RightX = 2,
    /// <summary>Right stick vertical, -1 up to 1 down.</summary>
    RightY = 3,
    /// <summary>Left analog trigger, 0 released to 1 pressed.</summary>
    LeftTrigger = 4,
    /// <summary>Right analog trigger, 0 released to 1 pressed.</summary>
    RightTrigger = 5,
}

/// <summary>A gamepad thumbstick, for binding both of its axes to a Vector2 action.</summary>
public enum GamepadStick
{
    /// <summary>The left stick (<see cref="GamepadAxis.LeftX"/>, <see cref="GamepadAxis.LeftY"/>).</summary>
    Left,
    /// <summary>The right stick (<see cref="GamepadAxis.RightX"/>, <see cref="GamepadAxis.RightY"/>).</summary>
    Right,
}

/// <summary>
/// A gamepad's button layout, for labels and icons (<see cref="InputNames"/>): the same position
/// (<see cref="GamepadButton.RightFaceDown"/>) is A on Xbox, Cross on PlayStation and B on Nintendo pads.
/// </summary>
public enum GamepadLayout : byte
{
    /// <summary>Unknown: position names (South, East, ...).</summary>
    Generic,
    /// <summary>Xbox style: A, B, X, Y, LB, RT.</summary>
    Xbox,
    /// <summary>PlayStation style: Cross, Circle, Square, Triangle, L1, R2.</summary>
    PlayStation,
    /// <summary>Nintendo style: B, A, Y, X, L, ZR.</summary>
    Nintendo,
}
