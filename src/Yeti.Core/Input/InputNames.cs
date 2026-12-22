using System.Text;
using Yeti.Localization;

namespace Yeti.Input;

/// <summary>How to show a control: text for a label, and a stable key for the game's own icon sprite.</summary>
/// <param name="Text">The name to show, localized when a string table has <c>input.&lt;IconKey&gt;</c> (for example <c>input.key.space</c>).</param>
/// <param name="IconKey">A stable key such as <c>key.space</c>, <c>mouse.left</c> or <c>pad.xbox.a</c>; the game maps it to its own sprites.</param>
public readonly record struct InputGlyph(string Text, string IconKey);

/// <summary>
/// Names and icon keys for controls and bindings, for settings screens and prompts ("Press A", "Jump: Space"). A
/// resource added by <see cref="InputPlugin"/>. Headless; the client fills in the keyboard layout's key names.
/// </summary>
/// <remarks>
/// <para><b>Text.</b> Each control's text is looked up as <c>input.</c> + its icon key (<c>input.key.space</c>,
/// <c>input.pad.ps.cross</c>) in the <see cref="Localizer"/> when the game has one, and for gamepads then without the
/// layout (<c>input.pad.dpad.left</c>, <c>input.pad.ls.up</c>), so one key covers every layout; otherwise the keyboard layout's
/// name (<see cref="KeyNames"/>, so the W key reads "Z" on AZERTY where the backend knows the layout), and otherwise
/// English.</para>
/// <para><b>Gamepads.</b> Labels follow the pad's layout (<see cref="InputDevices.GetGamepadLayout"/>, which the backend
/// detects), or <see cref="LayoutOverride"/>: the same button is A on Xbox, Cross on PlayStation and B on Nintendo.</para>
/// </remarks>
public sealed class InputNames
{
    private readonly InputDevices _devices;
    private readonly Resources? _resources;

    /// <summary>Creates names over the app's devices; <paramref name="resources"/> is where a <see cref="Localizer"/> is looked up (optional).</summary>
    public InputNames(InputDevices devices, Resources? resources = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        _devices = devices;
        _resources = resources;
    }

    /// <summary>Forces a gamepad layout for every pad (a game's "button prompts" option); null (the default) follows each pad.</summary>
    public GamepadLayout? LayoutOverride { get; set; }

    /// <summary>
    /// The platform's name for a key in the current keyboard layout, or null to use the built-in English table. Set by
    /// the client from its backend (native Vulkan and SDL3 know the layout; raylib doesn't). A game may replace it.
    /// </summary>
    public Func<Key, string?>? KeyNames { get; set; }

    /// <summary>The layout labels follow for <paramref name="pad"/> (-1: the first connected pad).</summary>
    public GamepadLayout LayoutOf(int pad = -1)
    {
        if (LayoutOverride is { } forced) return forced;
        if (pad >= 0) return pad < _devices.GamepadCount ? _devices.GetGamepadLayout(pad) : GamepadLayout.Generic;
        for (var p = 0; p < _devices.GamepadCount; p++)
            if (_devices.IsGamepadConnected(p)) return _devices.GetGamepadLayout(p);
        return GamepadLayout.Generic;
    }

    /// <summary>The text and icon key for <paramref name="control"/>; gamepad labels follow <paramref name="pad"/>'s layout.</summary>
    public InputGlyph Get(InputControl control, int pad = -1)
    {
        string icon, english;
        string? layoutName = null;
        switch (control.Device)
        {
            case InputDeviceKind.Keyboard:
                var key = (Key)control.Code;
                icon = "key." + Lower(Enum.GetName(key) ?? control.Code.ToString(System.Globalization.CultureInfo.InvariantCulture));
                english = EnglishKey(key);
                layoutName = KeyNames?.Invoke(key);
                break;
            case InputDeviceKind.Mouse:
                var mouse = (MouseButton)control.Code;
                icon = "mouse." + Lower(Enum.GetName(mouse) ?? control.Code.ToString(System.Globalization.CultureInfo.InvariantCulture));
                english = mouse switch
                {
                    MouseButton.Left => "Left Mouse",
                    MouseButton.Right => "Right Mouse",
                    MouseButton.Middle => "Middle Mouse",
                    MouseButton.Side => "Mouse 4",
                    MouseButton.Extra => "Mouse 5",
                    MouseButton.Forward => "Mouse Forward",
                    MouseButton.Back => "Mouse Back",
                    _ => "Mouse " + control.Code,
                };
                break;
            case InputDeviceKind.GamepadButton:
            {
                var layout = LayoutOf(pad);
                var (id, text) = PadButton(layout, (GamepadButton)control.Code);
                icon = $"pad.{LayoutId(layout)}.{id}";
                english = text;
                layoutName = LocalizedKey("input.pad." + id);
                break;
            }
            case InputDeviceKind.GamepadAxis:
            {
                var layout = LayoutOf(pad);
                var (id, text) = PadAxis(layout, (GamepadAxis)control.Code, control.Direction);
                icon = $"pad.{LayoutId(layout)}.{id}";
                english = text;
                layoutName = LocalizedKey("input.pad." + id);
                break;
            }
            default:
                return new InputGlyph("", "none");
        }
        return new InputGlyph(Localized(icon) ?? layoutName ?? english, icon);
    }

    /// <summary>
    /// The text of a whole binding: one control's name, the parts of a composite joined with <c>/</c> (W/A/S/D), or the
    /// stick's name. Unbound parts are left out; a binding with nothing bound is empty. Allocates.
    /// </summary>
    public string GetText(InputBinding binding)
    {
        switch (binding.Kind)
        {
            case InputBindingKind.Source:
                return "";
            case InputBindingKind.Stick:
                if (binding.A.IsNone) return "";
                var layout = LayoutOf(binding.Pad);
                var left = binding.A.Code == (int)GamepadAxis.LeftX;
                var icon = $"pad.{LayoutId(layout)}.{(left ? "ls" : "rs")}";
                return Localized(icon) ?? LocalizedKey(left ? "input.pad.ls" : "input.pad.rs") ?? (left ? "Left Stick" : "Right Stick");
            case InputBindingKind.KeyVector:
                // Shown in the usual up/left/down/right order (W/A/S/D).
                return Join(binding, [2, 0, 3, 1]);
            default:
                return Join(binding, binding.Kind == InputBindingKind.KeyAxis ? [0, 1] : [0]);
        }
    }

    /// <summary>The text of binding <paramref name="index"/> of <paramref name="action"/>; empty when there is none.</summary>
    public string GetText(InputAction action, int index)
    {
        ArgumentNullException.ThrowIfNull(action);
        return (uint)index < (uint)action.Bindings.Count ? GetText(action.Bindings[index]) : "";
    }

    /// <summary>
    /// The action's name to show: its <see cref="InputAction.DisplayName"/> (localized when it is a key in the string
    /// tables), or else its <see cref="InputAction.Name"/> made readable: the last dot-separated segment, with dashes and
    /// underscores as spaces and the first letter capitalized (<c>forest.fast-time</c> reads "Fast time").
    /// </summary>
    public string ActionName(InputAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action.DisplayName is { } display) return LocalizedKey(display) ?? display;
        return LocalizedKey(action.Name) ?? Humanize(action.Name);
    }

    /// <summary>The last dot-separated segment of <paramref name="name"/>, with <c>-</c> and <c>_</c> as spaces and a capital first letter.</summary>
    internal static string Humanize(string name)
    {
        var segment = name.AsSpan();
        var dot = segment.TrimEnd('.').LastIndexOf('.');
        if (dot >= 0) segment = segment[(dot + 1)..];
        segment = segment.Trim("-_. ");
        if (segment.IsEmpty) return name;
        var chars = segment.ToArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] is '-' or '_') chars[i] = ' ';
        chars[0] = char.ToUpperInvariant(chars[0]);
        return new string(chars);
    }

    private string Join(InputBinding binding, ReadOnlySpan<int> parts)
    {
        var sb = new StringBuilder();
        foreach (var p in parts)
        {
            var c = binding[p];
            if (c.IsNone) continue;
            if (sb.Length > 0) sb.Append('/');
            sb.Append(Get(c, binding.Pad).Text);
        }
        return sb.ToString();
    }

    /// <summary>The string table's text for a control's icon key (<c>input.</c> + icon), or null.</summary>
    private string? Localized(string icon) => LocalizedKey("input." + icon);

    private string? LocalizedKey(string key) =>
        _resources != null && _resources.TryGet<Localizer>(out var loc) && loc.TryGet(key, out var text) ? text : null;

    private static string Lower(string name) => name.ToLowerInvariant();

    private static string LayoutId(GamepadLayout layout) => layout switch
    {
        GamepadLayout.Xbox => "xbox",
        GamepadLayout.PlayStation => "ps",
        GamepadLayout.Nintendo => "nintendo",
        _ => "generic",
    };

    /// <summary>English names for keys whose enum name isn't what a player reads.</summary>
    private static string EnglishKey(Key key) => key switch
    {
        Key.Apostrophe => "'",
        Key.Comma => ",",
        Key.Minus => "-",
        Key.Period => ".",
        Key.Slash => "/",
        >= Key.Zero and <= Key.Nine => ((char)('0' + (key - Key.Zero))).ToString(),
        Key.Semicolon => ";",
        Key.Equal => "=",
        Key.LeftBracket => "[",
        Key.Backslash => "\\",
        Key.RightBracket => "]",
        Key.Grave => "`",
        Key.Escape => "Esc",
        Key.Left => "Left Arrow",
        Key.Right => "Right Arrow",
        Key.Up => "Up Arrow",
        Key.Down => "Down Arrow",
        Key.Delete => "Del",
        Key.Insert => "Ins",
        Key.PageUp => "Page Up",
        Key.PageDown => "Page Down",
        Key.CapsLock => "Caps Lock",
        Key.ScrollLock => "Scroll Lock",
        Key.NumLock => "Num Lock",
        Key.PrintScreen => "Print Screen",
        >= Key.Keypad0 and <= Key.Keypad9 => "Num " + (char)('0' + (key - Key.Keypad0)),
        Key.KeypadDecimal => "Num .",
        Key.KeypadDivide => "Num /",
        Key.KeypadMultiply => "Num *",
        Key.KeypadSubtract => "Num -",
        Key.KeypadAdd => "Num +",
        Key.KeypadEnter => "Num Enter",
        Key.KeypadEqual => "Num =",
        Key.LeftShift => "Left Shift",
        Key.LeftControl => "Left Ctrl",
        Key.LeftAlt => "Left Alt",
        Key.LeftSuper => "Left Super",
        Key.RightShift => "Right Shift",
        Key.RightControl => "Right Ctrl",
        Key.RightAlt => "Right Alt",
        Key.RightSuper => "Right Super",
        _ => Enum.GetName(key) ?? ((int)key).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>A pad button's icon id and English label in <paramref name="layout"/>.</summary>
    private static (string Id, string Text) PadButton(GamepadLayout layout, GamepadButton button)
    {
        switch (button)
        {
            case GamepadButton.LeftFaceUp: return ("dpad.up", "D-pad Up");
            case GamepadButton.LeftFaceDown: return ("dpad.down", "D-pad Down");
            case GamepadButton.LeftFaceLeft: return ("dpad.left", "D-pad Left");
            case GamepadButton.LeftFaceRight: return ("dpad.right", "D-pad Right");
        }
        return layout switch
        {
            GamepadLayout.Xbox => button switch
            {
                GamepadButton.RightFaceDown => ("a", "A"),
                GamepadButton.RightFaceRight => ("b", "B"),
                GamepadButton.RightFaceLeft => ("x", "X"),
                GamepadButton.RightFaceUp => ("y", "Y"),
                GamepadButton.LeftTrigger1 => ("lb", "LB"),
                GamepadButton.LeftTrigger2 => ("lt", "LT"),
                GamepadButton.RightTrigger1 => ("rb", "RB"),
                GamepadButton.RightTrigger2 => ("rt", "RT"),
                GamepadButton.MiddleLeft => ("view", "View"),
                GamepadButton.Middle => ("guide", "Xbox"),
                GamepadButton.MiddleRight => ("menu", "Menu"),
                GamepadButton.LeftThumb => ("ls.press", "LS"),
                GamepadButton.RightThumb => ("rs.press", "RS"),
                _ => ("unknown", "?"),
            },
            GamepadLayout.PlayStation => button switch
            {
                GamepadButton.RightFaceDown => ("cross", "Cross"),
                GamepadButton.RightFaceRight => ("circle", "Circle"),
                GamepadButton.RightFaceLeft => ("square", "Square"),
                GamepadButton.RightFaceUp => ("triangle", "Triangle"),
                GamepadButton.LeftTrigger1 => ("l1", "L1"),
                GamepadButton.LeftTrigger2 => ("l2", "L2"),
                GamepadButton.RightTrigger1 => ("r1", "R1"),
                GamepadButton.RightTrigger2 => ("r2", "R2"),
                GamepadButton.MiddleLeft => ("create", "Create"),
                GamepadButton.Middle => ("ps", "PS"),
                GamepadButton.MiddleRight => ("options", "Options"),
                GamepadButton.LeftThumb => ("l3", "L3"),
                GamepadButton.RightThumb => ("r3", "R3"),
                _ => ("unknown", "?"),
            },
            GamepadLayout.Nintendo => button switch
            {
                GamepadButton.RightFaceDown => ("b", "B"),
                GamepadButton.RightFaceRight => ("a", "A"),
                GamepadButton.RightFaceLeft => ("y", "Y"),
                GamepadButton.RightFaceUp => ("x", "X"),
                GamepadButton.LeftTrigger1 => ("l", "L"),
                GamepadButton.LeftTrigger2 => ("zl", "ZL"),
                GamepadButton.RightTrigger1 => ("r", "R"),
                GamepadButton.RightTrigger2 => ("zr", "ZR"),
                GamepadButton.MiddleLeft => ("minus", "-"),
                GamepadButton.Middle => ("home", "Home"),
                GamepadButton.MiddleRight => ("plus", "+"),
                GamepadButton.LeftThumb => ("ls.press", "Left Stick Press"),
                GamepadButton.RightThumb => ("rs.press", "Right Stick Press"),
                _ => ("unknown", "?"),
            },
            _ => button switch
            {
                GamepadButton.RightFaceDown => ("south", "South Button"),
                GamepadButton.RightFaceRight => ("east", "East Button"),
                GamepadButton.RightFaceLeft => ("west", "West Button"),
                GamepadButton.RightFaceUp => ("north", "North Button"),
                GamepadButton.LeftTrigger1 => ("lb", "Left Bumper"),
                GamepadButton.LeftTrigger2 => ("lt", "Left Trigger"),
                GamepadButton.RightTrigger1 => ("rb", "Right Bumper"),
                GamepadButton.RightTrigger2 => ("rt", "Right Trigger"),
                GamepadButton.MiddleLeft => ("select", "Select"),
                GamepadButton.Middle => ("guide", "Guide"),
                GamepadButton.MiddleRight => ("start", "Start"),
                GamepadButton.LeftThumb => ("ls.press", "Left Stick Press"),
                GamepadButton.RightThumb => ("rs.press", "Right Stick Press"),
                _ => ("unknown", "?"),
            },
        };
    }

    /// <summary>A pad axis's icon id and English label: sticks by direction, triggers by the layout's trigger name.</summary>
    private static (string Id, string Text) PadAxis(GamepadLayout layout, GamepadAxis axis, AxisDirection direction)
    {
        if (axis == GamepadAxis.LeftTrigger) return PadButton(layout, GamepadButton.LeftTrigger2);
        if (axis == GamepadAxis.RightTrigger) return PadButton(layout, GamepadButton.RightTrigger2);
        var left = axis is GamepadAxis.LeftX or GamepadAxis.LeftY;
        var stick = left ? "ls" : "rs";
        var stickText = left ? "Left Stick" : "Right Stick";
        var horizontal = axis is GamepadAxis.LeftX or GamepadAxis.RightX;
        return direction switch
        {
            AxisDirection.Negative => horizontal ? ($"{stick}.left", stickText + " Left") : ($"{stick}.up", stickText + " Up"),
            AxisDirection.Positive => horizontal ? ($"{stick}.right", stickText + " Right") : ($"{stick}.down", stickText + " Down"),
            _ => horizontal ? ($"{stick}.x", stickText + " X") : ($"{stick}.y", stickText + " Y"),
        };
    }
}
