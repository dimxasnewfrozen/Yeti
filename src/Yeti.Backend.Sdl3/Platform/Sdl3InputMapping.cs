using SDL3;
using Yeti.Input;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// Pure conversions between SDL3's input values and Core's, with the semantics of the raylib (GLFW) backend
/// (<c>RaylibInputMapping</c>), so a game behaves the same on either backend. Unit-tested. SDL values are passed and
/// returned as their numeric ABI values, so tests need no SDL types.
/// </summary>
internal static class Sdl3InputMapping
{
    /// <summary>Every <see cref="Key"/> worth polling (all but <see cref="Key.None"/>), in the order of <see cref="Scancodes"/>.</summary>
    internal static readonly Key[] Keys = BuildKeys();

    /// <summary>The SDL scancode of each entry of <see cref="Keys"/>.</summary>
    internal static readonly int[] Scancodes = BuildScancodes(Keys);

    /// <summary>
    /// The digital <see cref="GamepadButton.LeftTrigger2"/>/<see cref="GamepadButton.RightTrigger2"/> threshold on Core's
    /// 0..1 trigger scale: raylib's GLFW backend presses them when the raw -1..1 axis passes 0.1, which is 0.55 here.
    /// </summary>
    internal const float Trigger2Threshold = 0.55f;

    /// <summary>
    /// The SDL scancode (positional, like GLFW's key codes) for <paramref name="key"/>; 0 (<c>SDL_SCANCODE_UNKNOWN</c>)
    /// for <see cref="Key.None"/> and undefined values.
    /// </summary>
    internal static int ToScancode(Key key) => (int)(key switch
    {
        Key.Apostrophe => SDL.Scancode.Apostrophe,
        Key.Comma => SDL.Scancode.Comma,
        Key.Minus => SDL.Scancode.Minus,
        Key.Period => SDL.Scancode.Period,
        Key.Slash => SDL.Scancode.Slash,
        Key.Zero => SDL.Scancode.Alpha0,
        Key.One => SDL.Scancode.Alpha1,
        Key.Two => SDL.Scancode.Alpha2,
        Key.Three => SDL.Scancode.Alpha3,
        Key.Four => SDL.Scancode.Alpha4,
        Key.Five => SDL.Scancode.Alpha5,
        Key.Six => SDL.Scancode.Alpha6,
        Key.Seven => SDL.Scancode.Alpha7,
        Key.Eight => SDL.Scancode.Alpha8,
        Key.Nine => SDL.Scancode.Alpha9,
        Key.Semicolon => SDL.Scancode.Semicolon,
        Key.Equal => SDL.Scancode.Equals,
        >= Key.A and <= Key.Z => SDL.Scancode.A + (key - Key.A),
        Key.LeftBracket => SDL.Scancode.Leftbracket,
        Key.Backslash => SDL.Scancode.Backslash,
        Key.RightBracket => SDL.Scancode.Rightbracket,
        Key.Grave => SDL.Scancode.Grave,
        Key.Space => SDL.Scancode.Space,
        Key.Escape => SDL.Scancode.Escape,
        Key.Enter => SDL.Scancode.Return,
        Key.Tab => SDL.Scancode.Tab,
        Key.Backspace => SDL.Scancode.Backspace,
        Key.Insert => SDL.Scancode.Insert,
        Key.Delete => SDL.Scancode.Delete,
        Key.Right => SDL.Scancode.Right,
        Key.Left => SDL.Scancode.Left,
        Key.Down => SDL.Scancode.Down,
        Key.Up => SDL.Scancode.Up,
        Key.PageUp => SDL.Scancode.Pageup,
        Key.PageDown => SDL.Scancode.Pagedown,
        Key.Home => SDL.Scancode.Home,
        Key.End => SDL.Scancode.End,
        Key.CapsLock => SDL.Scancode.Capslock,
        Key.ScrollLock => SDL.Scancode.Scrolllock,
        Key.NumLock => SDL.Scancode.NumLockClear,
        Key.PrintScreen => SDL.Scancode.Printscreen,
        Key.Pause => SDL.Scancode.Pause,
        >= Key.F1 and <= Key.F12 => SDL.Scancode.F1 + (key - Key.F1),
        Key.Keypad0 => SDL.Scancode.Kp0,
        >= Key.Keypad1 and <= Key.Keypad9 => SDL.Scancode.Kp1 + (key - Key.Keypad1),
        Key.KeypadDecimal => SDL.Scancode.KpPeriod,
        Key.KeypadDivide => SDL.Scancode.KpDivide,
        Key.KeypadMultiply => SDL.Scancode.KpMultiply,
        Key.KeypadSubtract => SDL.Scancode.KpMinus,
        Key.KeypadAdd => SDL.Scancode.KpPlus,
        Key.KeypadEnter => SDL.Scancode.KpEnter,
        Key.KeypadEqual => SDL.Scancode.KpEquals,
        Key.LeftShift => SDL.Scancode.LShift,
        Key.LeftControl => SDL.Scancode.LCtrl,
        Key.LeftAlt => SDL.Scancode.LAlt,
        Key.LeftSuper => SDL.Scancode.LGUI,
        Key.RightShift => SDL.Scancode.RShift,
        Key.RightControl => SDL.Scancode.RCtrl,
        Key.RightAlt => SDL.Scancode.RAlt,
        Key.RightSuper => SDL.Scancode.RGUI,
        Key.Menu => SDL.Scancode.Application, // the context-menu key: GLFW's KEY_MENU, SDL's APPLICATION (SDL's MENU is another HID usage)
        _ => SDL.Scancode.Unknown,
    });

    /// <summary>
    /// The <c>SDL_MouseButtonFlags</c> bit for <paramref name="button"/>, or 0 when SDL has none. Matches GLFW's button
    /// numbering, which raylib passes through: X1 is <see cref="MouseButton.Side"/> and X2 is <see cref="MouseButton.Extra"/>;
    /// <see cref="MouseButton.Forward"/>/<see cref="MouseButton.Back"/> are never reported on desktops, as with raylib.
    /// </summary>
    internal static uint ToButtonMask(MouseButton button) => (uint)(button switch
    {
        MouseButton.Left => SDL.MouseButtonFlags.Left,
        MouseButton.Right => SDL.MouseButtonFlags.Right,
        MouseButton.Middle => SDL.MouseButtonFlags.Middle,
        MouseButton.Side => SDL.MouseButtonFlags.X1,
        MouseButton.Extra => SDL.MouseButtonFlags.X2,
        _ => (SDL.MouseButtonFlags)0,
    });

    /// <summary>
    /// The SDL gamepad button (<c>SDL_GamepadButton</c>) for <paramref name="button"/> by position, or -1 when SDL has no
    /// such button: <see cref="GamepadButton.LeftTrigger2"/>/<see cref="GamepadButton.RightTrigger2"/> are derived from
    /// the trigger axes (<see cref="Trigger2Threshold"/>), as raylib does, and <see cref="GamepadButton.Unknown"/> is never down.
    /// </summary>
    internal static int ToSdlButton(GamepadButton button) => (int)(button switch
    {
        GamepadButton.LeftFaceUp => SDL.GamepadButton.DPadUp,
        GamepadButton.LeftFaceRight => SDL.GamepadButton.DPadRight,
        GamepadButton.LeftFaceDown => SDL.GamepadButton.DPadDown,
        GamepadButton.LeftFaceLeft => SDL.GamepadButton.DPadLeft,
        GamepadButton.RightFaceUp => SDL.GamepadButton.North,
        GamepadButton.RightFaceRight => SDL.GamepadButton.East,
        GamepadButton.RightFaceDown => SDL.GamepadButton.South,
        GamepadButton.RightFaceLeft => SDL.GamepadButton.West,
        GamepadButton.LeftTrigger1 => SDL.GamepadButton.LeftShoulder,
        GamepadButton.RightTrigger1 => SDL.GamepadButton.RightShoulder,
        GamepadButton.MiddleLeft => SDL.GamepadButton.Back,
        GamepadButton.Middle => SDL.GamepadButton.Guide,
        GamepadButton.MiddleRight => SDL.GamepadButton.Start,
        GamepadButton.LeftThumb => SDL.GamepadButton.LeftStick,
        GamepadButton.RightThumb => SDL.GamepadButton.RightStick,
        _ => SDL.GamepadButton.Invalid,
    });

    /// <summary>
    /// The trigger axis a derived digital trigger button follows (<see cref="GamepadButton.LeftTrigger2"/> →
    /// <see cref="GamepadAxis.LeftTrigger"/>), or null for other buttons.
    /// </summary>
    internal static GamepadAxis? TriggerAxisOf(GamepadButton button) => button switch
    {
        GamepadButton.LeftTrigger2 => GamepadAxis.LeftTrigger,
        GamepadButton.RightTrigger2 => GamepadAxis.RightTrigger,
        _ => null,
    };

    /// <summary>The SDL axis (<c>SDL_GamepadAxis</c>) for <paramref name="axis"/>; the numbering is the same.</summary>
    internal static int ToSdlAxis(GamepadAxis axis) => (int)(axis switch
    {
        GamepadAxis.LeftX => SDL.GamepadAxis.LeftX,
        GamepadAxis.LeftY => SDL.GamepadAxis.LeftY,
        GamepadAxis.RightX => SDL.GamepadAxis.RightX,
        GamepadAxis.RightY => SDL.GamepadAxis.RightY,
        GamepadAxis.LeftTrigger => SDL.GamepadAxis.LeftTrigger,
        GamepadAxis.RightTrigger => SDL.GamepadAxis.RightTrigger,
        _ => SDL.GamepadAxis.Invalid,
    });

    /// <summary>
    /// Converts an SDL axis value to Core's convention: sticks -32768..32767 to -1..1 (y-down, as SDL and raylib both
    /// report), triggers 0..32767 to 0..1. No deadzone, as raylib 6.0 applies none.
    /// </summary>
    internal static float ConvertAxis(GamepadAxis axis, short raw) =>
        axis is GamepadAxis.LeftTrigger or GamepadAxis.RightTrigger
            ? Math.Clamp(raw / 32767f, 0f, 1f)
            : Math.Max(raw / 32767f, -1f);

    /// <summary>
    /// raylib's <c>GetMouseWheelMove</c> from a frame's summed SDL wheel motion: the larger of the two axes, vertical on a
    /// tie. Units are notches (1 per wheel click) on both. SDL's horizontal axis is positive to the right; GLFW's (and so
    /// raylib's) is positive to the left, so it is negated. SDL's "flipped" direction is not undone, as GLFW doesn't.
    /// </summary>
    internal static float WheelMove(float sdlX, float sdlY)
    {
        var x = -sdlX;
        return MathF.Abs(x) > MathF.Abs(sdlY) ? x : sdlY;
    }

    /// <summary>The SDL system cursor (<c>SDL_SystemCursor</c>) for <paramref name="shape"/>.</summary>
    internal static int ToSystemCursor(CursorShape shape) => (int)(shape switch
    {
        CursorShape.Arrow => SDL.SystemCursor.Default,
        CursorShape.IBeam => SDL.SystemCursor.Text,
        CursorShape.Crosshair => SDL.SystemCursor.Crosshair,
        CursorShape.PointingHand => SDL.SystemCursor.Pointer,
        CursorShape.ResizeEW => SDL.SystemCursor.EWResize,
        CursorShape.ResizeNS => SDL.SystemCursor.NSResize,
        CursorShape.ResizeNWSE => SDL.SystemCursor.NWSEResize,
        CursorShape.ResizeNESW => SDL.SystemCursor.NESWResize,
        CursorShape.ResizeAll => SDL.SystemCursor.Move,
        CursorShape.NotAllowed => SDL.SystemCursor.NotAllowed,
        _ => SDL.SystemCursor.Default,
    });

    private static Key[] BuildKeys()
    {
        var all = Enum.GetValues<Key>();
        var keys = new List<Key>(all.Length);
        foreach (var key in all)
            if (key != Key.None) keys.Add(key);
        return [.. keys];
    }

    private static int[] BuildScancodes(Key[] keys)
    {
        var codes = new int[keys.Length];
        for (var i = 0; i < keys.Length; i++) codes[i] = ToScancode(keys[i]);
        return codes;
    }
}
