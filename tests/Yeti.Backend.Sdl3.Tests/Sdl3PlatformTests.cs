using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Backend.Raylib;
using Yeti.Input;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M20 P1 (D-074, design 4): the SDL3 platform's input tables match the raylib backend's semantics. SDL values are
/// compared as their ABI numbers (SDL_scancode.h, SDL_gamepad.h, SDL_mouse.h), so no SDL types are needed here.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class Sdl3PlatformTests
{
    [Fact]
    public void Every_key_maps_to_a_distinct_scancode()
    {
        var keys = Enum.GetValues<Key>().Where(k => k != Key.None).ToArray();
        Assert.Equal(keys, Sdl3InputMapping.Keys);
        Assert.Equal(keys.Length, Sdl3InputMapping.Scancodes.Length);

        var unmapped = keys.Where(k => Sdl3InputMapping.ToScancode(k) == 0).ToArray();
        Assert.True(unmapped.Length == 0, "Keys with no SDL scancode: " + string.Join(", ", unmapped));
        Assert.Equal(keys.Length, Sdl3InputMapping.Scancodes.Distinct().Count());
        Assert.Equal(0, Sdl3InputMapping.ToScancode(Key.None));
    }

    [Theory]
    [InlineData(Key.A, 4)]
    [InlineData(Key.Z, 29)]
    [InlineData(Key.One, 30)]
    [InlineData(Key.Zero, 39)]
    [InlineData(Key.Enter, 40)]
    [InlineData(Key.Escape, 41)]
    [InlineData(Key.Space, 44)]
    [InlineData(Key.Grave, 53)]
    [InlineData(Key.F1, 58)]
    [InlineData(Key.F12, 69)]
    [InlineData(Key.Right, 79)]
    [InlineData(Key.Up, 82)]
    [InlineData(Key.NumLock, 83)]
    [InlineData(Key.Keypad1, 89)]
    [InlineData(Key.Keypad9, 97)]
    [InlineData(Key.Keypad0, 98)]
    [InlineData(Key.KeypadDecimal, 99)]
    [InlineData(Key.KeypadEqual, 103)]
    [InlineData(Key.Menu, 101)]          // the context-menu key is SDL's APPLICATION, not MENU (118)
    [InlineData(Key.LeftControl, 224)]
    [InlineData(Key.LeftSuper, 227)]
    [InlineData(Key.RightSuper, 231)]
    public void Keys_map_to_the_scancode_at_their_position(Key key, int scancode) =>
        Assert.Equal(scancode, Sdl3InputMapping.ToScancode(key));

    [Fact]
    public void Mouse_buttons_follow_glfw_numbering()
    {
        Assert.Equal(1u, Sdl3InputMapping.ToButtonMask(MouseButton.Left));    // SDL_BUTTON_LMASK
        Assert.Equal(4u, Sdl3InputMapping.ToButtonMask(MouseButton.Right));   // SDL_BUTTON_RMASK
        Assert.Equal(2u, Sdl3InputMapping.ToButtonMask(MouseButton.Middle));  // SDL_BUTTON_MMASK
        Assert.Equal(8u, Sdl3InputMapping.ToButtonMask(MouseButton.Side));    // X1, GLFW button 4
        Assert.Equal(16u, Sdl3InputMapping.ToButtonMask(MouseButton.Extra));  // X2, GLFW button 5
        Assert.Equal(0u, Sdl3InputMapping.ToButtonMask(MouseButton.Forward)); // never reported on desktops, as with raylib
        Assert.Equal(0u, Sdl3InputMapping.ToButtonMask(MouseButton.Back));
    }

    [Fact]
    public void Every_raylib_gamepad_button_is_mapped_by_position_or_derived_from_its_trigger()
    {
        var sdl = new List<int>();
        for (var b = RaylibInputMapping.FirstGamepadButton; b <= RaylibInputMapping.LastGamepadButton; b++)
        {
            var button = (GamepadButton)b;
            var mapped = Sdl3InputMapping.ToSdlButton(button);
            var trigger = Sdl3InputMapping.TriggerAxisOf(button);
            Assert.True(mapped >= 0 ^ trigger != null, $"{button} must be either an SDL button or a trigger: {mapped}, {trigger}");
            if (mapped >= 0)
            {
                Assert.InRange(mapped, 0, 14); // SDL's standard buttons (South..DPadRight)
                sdl.Add(mapped);
            }
        }
        Assert.Equal(sdl.Count, sdl.Distinct().Count());
        Assert.Equal(15, sdl.Count); // every standard SDL button is used once
        Assert.Equal(-1, Sdl3InputMapping.ToSdlButton(GamepadButton.Unknown));
        Assert.Equal(GamepadAxis.LeftTrigger, Sdl3InputMapping.TriggerAxisOf(GamepadButton.LeftTrigger2));
        Assert.Equal(GamepadAxis.RightTrigger, Sdl3InputMapping.TriggerAxisOf(GamepadButton.RightTrigger2));
    }

    [Theory]
    [InlineData(GamepadButton.RightFaceDown, 0)]  // South: A / Cross
    [InlineData(GamepadButton.RightFaceRight, 1)] // East: B / Circle
    [InlineData(GamepadButton.RightFaceLeft, 2)]  // West: X / Square
    [InlineData(GamepadButton.RightFaceUp, 3)]    // North: Y / Triangle
    [InlineData(GamepadButton.MiddleLeft, 4)]     // Back
    [InlineData(GamepadButton.Middle, 5)]         // Guide
    [InlineData(GamepadButton.MiddleRight, 6)]    // Start
    [InlineData(GamepadButton.LeftThumb, 7)]
    [InlineData(GamepadButton.RightThumb, 8)]
    [InlineData(GamepadButton.LeftTrigger1, 9)]   // left shoulder
    [InlineData(GamepadButton.RightTrigger1, 10)]
    [InlineData(GamepadButton.LeftFaceUp, 11)]
    [InlineData(GamepadButton.LeftFaceDown, 12)]
    [InlineData(GamepadButton.LeftFaceLeft, 13)]
    [InlineData(GamepadButton.LeftFaceRight, 14)]
    public void Gamepad_buttons_map_by_position(GamepadButton button, int sdlButton) =>
        Assert.Equal(sdlButton, Sdl3InputMapping.ToSdlButton(button));

    [Fact]
    public void Gamepad_axes_match_the_raylib_conventions()
    {
        foreach (var axis in Enum.GetValues<GamepadAxis>())
            Assert.Equal((int)axis, Sdl3InputMapping.ToSdlAxis(axis)); // same numbering as SDL_GamepadAxis

        foreach (var trigger in new[] { GamepadAxis.LeftTrigger, GamepadAxis.RightTrigger })
        {
            // Rest and full press equal raylib's -1..1 remapped to 0..1.
            Assert.Equal(RaylibInputMapping.ConvertAxis(trigger, -1f), Sdl3InputMapping.ConvertAxis(trigger, 0));
            Assert.Equal(RaylibInputMapping.ConvertAxis(trigger, 1f), Sdl3InputMapping.ConvertAxis(trigger, short.MaxValue));
            Assert.Equal(0.5f, Sdl3InputMapping.ConvertAxis(trigger, 16384), 3);
            Assert.Equal(0f, Sdl3InputMapping.ConvertAxis(trigger, -5)); // clamped
        }
        foreach (var stick in new[] { GamepadAxis.LeftX, GamepadAxis.LeftY, GamepadAxis.RightX, GamepadAxis.RightY })
        {
            Assert.Equal(0f, Sdl3InputMapping.ConvertAxis(stick, 0)); // no deadzone, raw like raylib 6.0
            Assert.Equal(1f, Sdl3InputMapping.ConvertAxis(stick, short.MaxValue));
            Assert.Equal(-1f, Sdl3InputMapping.ConvertAxis(stick, short.MinValue));
            Assert.Equal(RaylibInputMapping.ConvertAxis(stick, 0.25f), Sdl3InputMapping.ConvertAxis(stick, 8192), 3);
        }
        // SDL's Y is down-positive (-32768 up), like raylib's and Core's.
        Assert.True(Sdl3InputMapping.ConvertAxis(GamepadAxis.LeftY, short.MinValue) < 0);
    }

    [Fact]
    public void Digital_triggers_press_at_raylibs_threshold()
    {
        // raylib presses LeftTrigger2/RightTrigger2 when its raw -1..1 axis passes 0.1.
        Assert.Equal(Sdl3InputMapping.Trigger2Threshold, RaylibInputMapping.RemapTrigger(0.1f), 5);
    }

    [Theory]
    [InlineData(0f, 1f, 1f)]      // one notch away from the user
    [InlineData(0f, -1f, -1f)]    // one notch towards the user
    [InlineData(0f, 2.5f, 2.5f)]  // a frame's notches are summed before the conversion; fractions pass through
    [InlineData(1f, 0f, -1f)]     // tilt right: SDL +x, GLFW (raylib) -x
    [InlineData(-1f, 0f, 1f)]
    [InlineData(2f, 1f, -2f)]     // the larger axis wins, as in GetMouseWheelMove
    [InlineData(1f, 1f, 1f)]      // a tie is vertical
    [InlineData(0f, 0f, 0f)]
    public void Wheel_moves_in_raylib_units(float sdlX, float sdlY, float expected) =>
        Assert.Equal(expected, Sdl3InputMapping.WheelMove(sdlX, sdlY));

    [Theory]
    [InlineData((int)CursorShape.Default, 0)]       // SDL_SYSTEM_CURSOR_DEFAULT
    [InlineData((int)CursorShape.Arrow, 0)]
    [InlineData((int)CursorShape.IBeam, 1)]         // TEXT
    [InlineData((int)CursorShape.Crosshair, 3)]
    [InlineData((int)CursorShape.PointingHand, 11)] // POINTER
    [InlineData((int)CursorShape.ResizeEW, 7)]
    [InlineData((int)CursorShape.ResizeNS, 8)]
    [InlineData((int)CursorShape.ResizeNWSE, 5)]
    [InlineData((int)CursorShape.ResizeNESW, 6)]
    [InlineData((int)CursorShape.ResizeAll, 9)]     // MOVE
    [InlineData((int)CursorShape.NotAllowed, 10)]
    public void Cursor_shapes_map_to_system_cursors(int shape, int systemCursor) =>
        Assert.Equal(systemCursor, Sdl3InputMapping.ToSystemCursor((CursorShape)shape)); // CursorShape is internal: passed as int

    [Fact]
    public void Every_cursor_shape_but_default_has_its_own_system_cursor()
    {
        var shapes = Enum.GetValues<CursorShape>().Where(s => s != CursorShape.Default).Select(Sdl3InputMapping.ToSystemCursor).ToArray();
        Assert.Equal(shapes.Length, shapes.Distinct().Count());
    }

    [Theory]
    [InlineData(1, LogLevel.Trace)]
    [InlineData(2, LogLevel.Trace)]
    [InlineData(3, LogLevel.Debug)]
    [InlineData(4, LogLevel.Information)]
    [InlineData(5, LogLevel.Warning)]
    [InlineData(6, LogLevel.Error)]
    [InlineData(7, LogLevel.Critical)]
    public void Sdl_log_priorities_map_to_log_levels(int priority, LogLevel level) =>
        Assert.Equal(level, Sdl3Platform.ToLogLevel(priority));

    /// <summary>
    /// Opens a real SDL3 window and pumps it for about three seconds: create, show, a borderless round trip, cursors,
    /// the clipboard and input polling. Needs a display, so it only runs with <c>YETI_GUI_TESTS=1</c>.
    /// </summary>
    [Fact]
    public void Gui_window_opens_and_pumps_events()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("YETI_GUI_TESTS") == "1", "Set YETI_GUI_TESTS=1 to open an SDL3 window.");
        var platform = new Sdl3Platform();
        var window = platform.Window;
        var devices = new InputDevices();
        try
        {
            window.Create(new WindowOptions("Yeti SDL3 P1", 640, 360, Resizable: true, VSync: true, MsaaSamples: 0,
                ExitOnEscape: true, ScaleWithDpi: true, Maximized: false), NullLogger.Instance);
            Assert.NotEqual(0, platform.Surface.Handle);
            var scale = window.Show(null);
            Assert.True(scale > 0);
            Assert.True(window.MonitorCount > 0);
            var monitor = window.GetMonitor(0);
            Assert.True(monitor.Width > 0 && monitor.Height > 0, monitor.ToString());

            // Round trip, unless the session may not open the clipboard at all (Win32 OpenClipboard: access denied).
            platform.SetClipboard("yeti sdl3");
            var clipboard = platform.GetClipboard();
            Assert.True(clipboard is null or "yeti sdl3", clipboard);

            var shapes = Enum.GetValues<CursorShape>();
            var request = new WindowRequest(WindowMode.Windowed, null, null, VSync: true, TargetFps: 60);
            for (var frame = 0; frame < 180; frame++)
            {
                platform.PumpEvents();
                if (window.ShouldClose()) break;
                request = request with { Mode = frame is >= 60 and < 120 ? WindowMode.Borderless : WindowMode.Windowed };
                window.Apply(request);
                var sample = window.Sample();
                Assert.True(sample.Width > 0 && sample.RenderWidth > 0, sample.ToString());
                devices.BeginFrame();
                platform.Input.Poll(devices, readTouch: true);
                platform.SetCursor(shapes[frame / 16 % shapes.Length]);
                window.BeginFrame();
                window.Present();
            }
            Assert.InRange(platform.Fps, 30, 70); // the 60 FPS cap
            Assert.True(float.IsFinite(devices.Mouse.Position.X) && float.IsFinite(devices.Mouse.Position.Y));
        }
        finally
        {
            window.Close();
            platform.Dispose();
        }
    }
}
