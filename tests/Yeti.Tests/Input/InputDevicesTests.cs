using System.Numerics;
using Yeti.Input;

namespace Yeti.Tests.Input;

public class InputDevicesTests
{
    [Fact]
    public void Enum_values_match_raylib()
    {
        Assert.Equal(32, (int)Key.Space);
        Assert.Equal(65, (int)Key.A);
        Assert.Equal(90, (int)Key.Z);
        Assert.Equal(48, (int)Key.Zero);
        Assert.Equal(256, (int)Key.Escape);
        Assert.Equal(257, (int)Key.Enter);
        Assert.Equal(265, (int)Key.Up);
        Assert.Equal(290, (int)Key.F1);
        Assert.Equal(301, (int)Key.F12);
        Assert.Equal(320, (int)Key.Keypad0);
        Assert.Equal(336, (int)Key.KeypadEqual);
        Assert.Equal(340, (int)Key.LeftShift);
        Assert.Equal(347, (int)Key.RightSuper);
        Assert.Equal(96, (int)Key.Grave);

        Assert.Equal(0, (int)MouseButton.Left);
        Assert.Equal(2, (int)MouseButton.Middle);
        Assert.Equal(6, (int)MouseButton.Back);

        Assert.Equal(1, (int)GamepadButton.LeftFaceUp);
        Assert.Equal(7, (int)GamepadButton.RightFaceDown);
        Assert.Equal(12, (int)GamepadButton.RightTrigger2);
        Assert.Equal(15, (int)GamepadButton.MiddleRight);
        Assert.Equal(17, (int)GamepadButton.RightThumb);

        Assert.Equal(0, (int)GamepadAxis.LeftX);
        Assert.Equal(3, (int)GamepadAxis.RightY);
        Assert.Equal(5, (int)GamepadAxis.RightTrigger);
    }

    [Fact]
    public void Begin_frame_tracks_edges_and_resets_per_frame_mouse()
    {
        var d = new InputDevices();
        d.SetKey(Key.A, true);
        d.SetMouseButton(MouseButton.Right, true);
        d.SetMousePosition(new Vector2(10, 20));
        d.SetMouseDelta(new Vector2(3, 4));
        d.SetMouseWheel(1);
        Assert.True(d.WasKeyPressed(Key.A));
        Assert.True(d.WasMousePressed(MouseButton.Right));
        Assert.Equal(new Vector2(3, 4), d.Mouse.Delta);

        d.BeginFrame();
        Assert.True(d.IsKeyDown(Key.A));
        Assert.False(d.WasKeyPressed(Key.A));
        Assert.Equal(Vector2.Zero, d.Mouse.Delta);
        Assert.Equal(0f, d.Mouse.Wheel);
        Assert.Equal(new Vector2(10, 20), d.Mouse.Position);

        d.SetKey(Key.A, false);
        d.SetMouseButton(MouseButton.Right, false);
        Assert.True(d.WasKeyReleased(Key.A));
        Assert.True(d.WasMouseReleased(MouseButton.Right));
    }

    [Fact]
    public void Gamepad_state_and_bounds()
    {
        var d = new InputDevices();
        d.SetGamepadConnected(0, true);
        d.SetGamepadButton(0, GamepadButton.RightFaceUp, true);
        d.SetGamepadAxis(0, GamepadAxis.LeftY, -2f);
        Assert.True(d.IsGamepadConnected(0));
        Assert.True(d.WasGamepadButtonPressed(0, GamepadButton.RightFaceUp));
        Assert.Equal(-1f, d.GetGamepadAxis(0, GamepadAxis.LeftY));   // clamped
        d.BeginFrame();
        Assert.True(d.IsGamepadButtonDown(0, GamepadButton.RightFaceUp));
        Assert.False(d.WasGamepadButtonPressed(0, GamepadButton.RightFaceUp));

        Assert.Throws<ArgumentOutOfRangeException>(() => d.IsGamepadConnected(InputDevices.MaxGamepads));
        Assert.Throws<ArgumentOutOfRangeException>(() => d.SetGamepadButton(-1, GamepadButton.Middle, true));
        d.SetKey((Key)9999, true);                                   // ignored
        Assert.False(d.IsKeyDown((Key)9999));
    }
}
