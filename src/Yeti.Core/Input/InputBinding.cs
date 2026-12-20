using System.Globalization;

namespace Yeti.Input;

/// <summary>Which device an <see cref="InputControl"/> is on.</summary>
public enum InputDeviceKind : byte
{
    /// <summary>No control: an unbound part of a binding.</summary>
    None = 0,
    /// <summary>A keyboard key (<see cref="Key"/>).</summary>
    Keyboard,
    /// <summary>A mouse button (<see cref="MouseButton"/>).</summary>
    Mouse,
    /// <summary>A gamepad button (<see cref="Input.GamepadButton"/>).</summary>
    GamepadButton,
    /// <summary>A gamepad axis (<see cref="Input.GamepadAxis"/>), whole or one direction of it.</summary>
    GamepadAxis,
}

/// <summary>Device filter for <c>RebindOptions.Devices</c>.</summary>
[Flags]
public enum InputDeviceMask : byte
{
    /// <summary>No device.</summary>
    None = 0,
    /// <summary>Keyboard keys.</summary>
    Keyboard = 1,
    /// <summary>Mouse buttons.</summary>
    Mouse = 2,
    /// <summary>Gamepad buttons and axes.</summary>
    Gamepad = 4,
    /// <summary>Every device.</summary>
    All = Keyboard | Mouse | Gamepad,
}

/// <summary>Which half of a gamepad axis a control means.</summary>
public enum AxisDirection : sbyte
{
    /// <summary>The whole axis (-1..1).</summary>
    None = 0,
    /// <summary>The negative half: a stick pushed left or up.</summary>
    Negative = -1,
    /// <summary>The positive half: a stick pushed right or down, or a trigger pressed.</summary>
    Positive = 1,
}

/// <summary>
/// One physical control: a key, a mouse button, a gamepad button, or a gamepad axis (whole or one direction). A plain
/// value, so it can be compared, listed, saved (<see cref="ToString"/>/<see cref="TryParse"/>) and shown
/// (<see cref="InputNames"/>). <c>default</c> is <see cref="None"/>, an unbound part.
/// </summary>
/// <param name="Device">The device.</param>
/// <param name="Code">The <see cref="Key"/>, <see cref="MouseButton"/>, <see cref="Input.GamepadButton"/> or <see cref="Input.GamepadAxis"/> value.</param>
/// <param name="Direction">For <see cref="InputDeviceKind.GamepadAxis"/>: the half of the axis, or <see cref="AxisDirection.None"/> for all of it.</param>
public readonly record struct InputControl(InputDeviceKind Device, int Code, AxisDirection Direction = AxisDirection.None)
{
    /// <summary>No control.</summary>
    public static InputControl None => default;

    /// <summary>Whether this is <see cref="None"/>.</summary>
    public bool IsNone => Device == InputDeviceKind.None;

    /// <summary>Whether this is a gamepad button or axis.</summary>
    public bool IsGamepad => Device is InputDeviceKind.GamepadButton or InputDeviceKind.GamepadAxis;

    /// <summary>The device as an <see cref="InputDeviceMask"/> bit.</summary>
    public InputDeviceMask Mask => Device switch
    {
        InputDeviceKind.Keyboard => InputDeviceMask.Keyboard,
        InputDeviceKind.Mouse => InputDeviceMask.Mouse,
        InputDeviceKind.GamepadButton or InputDeviceKind.GamepadAxis => InputDeviceMask.Gamepad,
        _ => InputDeviceMask.None,
    };

    /// <summary>A keyboard key.</summary>
    public static InputControl Of(Key key) => key == Input.Key.None ? default : new(InputDeviceKind.Keyboard, (int)key);

    /// <summary>A mouse button.</summary>
    public static InputControl Of(MouseButton button) => new(InputDeviceKind.Mouse, (int)button);

    /// <summary>A gamepad button.</summary>
    public static InputControl Of(GamepadButton button) => new(InputDeviceKind.GamepadButton, (int)button);

    /// <summary>A gamepad axis, whole (<see cref="AxisDirection.None"/>) or one half of it.</summary>
    public static InputControl Of(GamepadAxis axis, AxisDirection direction = AxisDirection.None) =>
        new(InputDeviceKind.GamepadAxis, (int)axis, direction);

    /// <summary>The key, or <see cref="Key.None"/> when this isn't a keyboard control.</summary>
    public Key Key => Device == InputDeviceKind.Keyboard ? (Key)Code : Input.Key.None;

    /// <summary>
    /// Whether two controls press the same thing: equal, or the same gamepad axis where one of them means the whole
    /// axis. Used for conflicts.
    /// </summary>
    public bool Overlaps(InputControl other) =>
        Device == other.Device && Code == other.Code && !IsNone
        && (Direction == other.Direction || Device == InputDeviceKind.GamepadAxis && (Direction == AxisDirection.None || other.Direction == AxisDirection.None));

    /// <summary>
    /// The save format, <c>Device:Name</c> with enum names so files survive renumbering: <c>Keyboard:Space</c>,
    /// <c>Mouse:Left</c>, <c>GamepadButton:RightFaceDown</c>, <c>GamepadAxis:LeftY-</c> (a direction ends in <c>+</c>
    /// or <c>-</c>), and <c>None</c>.
    /// </summary>
    public override string ToString()
    {
        var name = Device switch
        {
            InputDeviceKind.None => null,
            InputDeviceKind.Keyboard => Enum.GetName((Key)Code),
            InputDeviceKind.Mouse => Enum.GetName((MouseButton)Code),
            InputDeviceKind.GamepadButton => Enum.GetName((GamepadButton)Code),
            _ => Enum.GetName((GamepadAxis)Code),
        };
        if (Device == InputDeviceKind.None) return "None";
        name ??= Code.ToString(CultureInfo.InvariantCulture);
        var suffix = Direction switch { AxisDirection.Positive => "+", AxisDirection.Negative => "-", _ => "" };
        return $"{Device}:{name}{suffix}";
    }

    /// <summary>Parses the <see cref="ToString"/> format (case-insensitive names; a number also works for the code).</summary>
    public static bool TryParse(string? text, out InputControl control)
    {
        control = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (text.Equals("None", StringComparison.OrdinalIgnoreCase)) return true;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || !Enum.TryParse<InputDeviceKind>(text[..colon], ignoreCase: true, out var device) || device == InputDeviceKind.None)
            return false;
        var name = text[(colon + 1)..];
        var direction = AxisDirection.None;
        if (device == InputDeviceKind.GamepadAxis && name.Length > 1 && (name[^1] == '+' || name[^1] == '-'))
        {
            direction = name[^1] == '+' ? AxisDirection.Positive : AxisDirection.Negative;
            name = name[..^1];
        }
        int code;
        if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) code = number;
        else
        {
            var ok = device switch
            {
                InputDeviceKind.Keyboard => Parse<Key>(name, out code),
                InputDeviceKind.Mouse => Parse<MouseButton>(name, out code),
                InputDeviceKind.GamepadButton => Parse<GamepadButton>(name, out code),
                _ => Parse<GamepadAxis>(name, out code),
            };
            if (!ok) return false;
        }
        control = new InputControl(device, code, direction);
        return true;
    }

    private static bool Parse<T>(string name, out int code) where T : struct, Enum
    {
        // Enum.TryParse also accepts numbers and comma lists; names only here (numbers are handled by the caller).
        foreach (var n in Enum.GetNames<T>())
        {
            if (!n.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            code = Convert.ToInt32(Enum.Parse<T>(n), CultureInfo.InvariantCulture);
            return true;
        }
        code = 0;
        return false;
    }
}

/// <summary>The shape of an <see cref="InputBinding"/>.</summary>
public enum InputBindingKind : byte
{
    /// <summary>One control (<see cref="InputBinding.A"/>). Button and Axis actions.</summary>
    Single,
    /// <summary>
    /// Two controls for an Axis action: <see cref="InputBinding.A"/> gives -1 and <see cref="InputBinding.B"/> +1
    /// (usually keys; <see cref="InputAction.BindKeys(Key, Key)"/>).
    /// </summary>
    KeyAxis,
    /// <summary>
    /// Four controls for a Vector2 action: left, right, up, down in <see cref="InputBinding.A"/>..<see cref="InputBinding.D"/>
    /// (usually keys; <see cref="InputAction.BindKeys(Key, Key, Key, Key)"/>).
    /// </summary>
    KeyVector,
    /// <summary>A thumbstick for a Vector2 action: <see cref="InputBinding.A"/> is its X axis, <see cref="InputBinding.B"/> its Y axis.</summary>
    Stick,
    /// <summary>A game-supplied <see cref="IInputSource"/> or delegate. It has no controls and can't be rebound or saved.</summary>
    Source,
}

/// <summary>
/// One binding of an <see cref="InputAction"/>, as a plain value: its shape, 1 to 4 controls (the parts) and a pad
/// slot. List them with <see cref="InputAction.Bindings"/> and change them with <see cref="InputAction.SetBinding"/> or
/// <see cref="InputAction.SetControl"/>. A part that is <see cref="InputControl.None"/> is unbound and contributes nothing.
/// </summary>
/// <param name="Kind">The shape.</param>
/// <param name="A">Part 0.</param>
/// <param name="B">Part 1 (<see cref="InputBindingKind.KeyAxis"/>, <see cref="InputBindingKind.KeyVector"/>, <see cref="InputBindingKind.Stick"/>).</param>
/// <param name="C">Part 2 (<see cref="InputBindingKind.KeyVector"/>: up).</param>
/// <param name="D">Part 3 (<see cref="InputBindingKind.KeyVector"/>: down).</param>
/// <param name="Pad">The gamepad slot its gamepad controls read: -1 any connected pad, 0.. a specific one. Build bindings with the factory methods, which default it to -1.</param>
public readonly record struct InputBinding(InputBindingKind Kind, InputControl A, InputControl B = default,
    InputControl C = default, InputControl D = default, int Pad = -1)
{
    /// <summary>How many parts a player can rebind: 1 (Single, Stick), 2 (KeyAxis), 4 (KeyVector), 0 (Source).</summary>
    public int PartCount => Kind switch
    {
        InputBindingKind.Single or InputBindingKind.Stick => 1,
        InputBindingKind.KeyAxis => 2,
        InputBindingKind.KeyVector => 4,
        _ => 0,
    };

    /// <summary>Part <paramref name="part"/> (0..3).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not 0..3.</exception>
    public InputControl this[int part] => part switch
    {
        0 => A,
        1 => B,
        2 => C,
        3 => D,
        _ => throw new ArgumentOutOfRangeException(nameof(part), part, "A binding has parts 0..3."),
    };

    /// <summary>Whether a player can rebind it: everything but <see cref="InputBindingKind.Source"/>.</summary>
    public bool IsRebindable => Kind != InputBindingKind.Source;

    /// <summary>A copy with part <paramref name="part"/> replaced. For a Stick, any axis of a stick picks that stick.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not 0..3.</exception>
    public InputBinding With(int part, InputControl control)
    {
        if (Kind == InputBindingKind.Stick)
        {
            if (control.IsNone) return this with { A = default, B = default };
            var left = control.Code is (int)GamepadAxis.LeftX or (int)GamepadAxis.LeftY;
            return this with
            {
                A = InputControl.Of(left ? GamepadAxis.LeftX : GamepadAxis.RightX),
                B = InputControl.Of(left ? GamepadAxis.LeftY : GamepadAxis.RightY),
            };
        }
        return part switch
        {
            0 => this with { A = control },
            1 => this with { B = control },
            2 => this with { C = control },
            3 => this with { D = control },
            _ => throw new ArgumentOutOfRangeException(nameof(part), part, "A binding has parts 0..3."),
        };
    }

    /// <summary>A one-control binding (Button and Axis actions).</summary>
    public static InputBinding Single(InputControl control, int pad = -1) => new(InputBindingKind.Single, control, Pad: pad);

    /// <summary>A two-control binding for an Axis action: <paramref name="negative"/> gives -1, <paramref name="positive"/> +1.</summary>
    public static InputBinding Axis(InputControl negative, InputControl positive, int pad = -1) =>
        new(InputBindingKind.KeyAxis, negative, positive, Pad: pad);

    /// <summary>A four-control binding for a Vector2 action (y-down: <paramref name="up"/> gives Y = -1).</summary>
    public static InputBinding Vector(InputControl left, InputControl right, InputControl up, InputControl down, int pad = -1) =>
        new(InputBindingKind.KeyVector, left, right, up, down, pad);

    /// <summary>A thumbstick binding for a Vector2 action.</summary>
    public static InputBinding Stick(GamepadStick stick, int pad = -1) => stick == GamepadStick.Left
        ? new(InputBindingKind.Stick, InputControl.Of(GamepadAxis.LeftX), InputControl.Of(GamepadAxis.LeftY), Pad: pad)
        : new(InputBindingKind.Stick, InputControl.Of(GamepadAxis.RightX), InputControl.Of(GamepadAxis.RightY), Pad: pad);

    /// <summary>Whether part <paramref name="part"/> of this binding presses <paramref name="control"/> (a Stick matches either of its axes).</summary>
    public bool PartOverlaps(int part, InputControl control)
    {
        if (Kind == InputBindingKind.Stick)
            return part == 0 && control.Device == InputDeviceKind.GamepadAxis && !A.IsNone
                && (control.Code == A.Code || control.Code == B.Code);
        return this[part].Overlaps(control);
    }
}

/// <summary>Where a control is bound: an action, a binding index and a part. Reported by <see cref="InputActions.FindConflicts"/>.</summary>
/// <param name="Action">The action.</param>
/// <param name="BindingIndex">The index into <see cref="InputAction.Bindings"/>.</param>
/// <param name="Part">The part of that binding (0..3).</param>
public readonly record struct InputConflict(InputAction Action, int BindingIndex, int Part)
{
    /// <summary>The control bound there now.</summary>
    public InputControl Control => Action.Bindings[BindingIndex][Part];
}
