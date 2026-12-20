namespace Yeti.Input;

/// <summary>How <see cref="InputRebinder.Begin"/> listens.</summary>
public sealed record RebindOptions
{
    /// <summary>The defaults: every device, Escape or Start cancels, axes count past 0.6.</summary>
    public static RebindOptions Default { get; } = new();

    /// <summary>Which devices may answer. Default all.</summary>
    public InputDeviceMask Devices { get; init; } = InputDeviceMask.All;

    /// <summary>The key that cancels listening instead of being bound; <see cref="Key.None"/> lets every key bind. Default Escape.</summary>
    public Key CancelKey { get; init; } = Key.Escape;

    /// <summary>
    /// The gamepad button that cancels listening; <see cref="GamepadButton.Unknown"/> lets every button bind. Default
    /// <see cref="GamepadButton.MiddleRight"/> (Start/Menu/Options).
    /// </summary>
    public GamepadButton CancelButton { get; init; } = GamepadButton.MiddleRight;

    /// <summary>How far (0..1) an axis must move from rest before it counts, with its direction. Default 0.6.</summary>
    public float AxisThreshold { get; init; } = 0.6f;

    /// <summary>Controls that are ignored (never bound), such as the keys a menu needs. Default none.</summary>
    public IReadOnlyList<InputControl>? Excluded { get; init; }

    /// <summary>The pad slot to listen to; -1 (the default) any connected pad.</summary>
    public int Pad { get; init; } = -1;
}

/// <summary>What <see cref="InputRebinder"/> heard, available for one frame as <see cref="InputRebinder.Result"/>.</summary>
/// <param name="Action">The action being rebound.</param>
/// <param name="BindingIndex">Its binding.</param>
/// <param name="Part">The binding's part.</param>
/// <param name="Cancelled">True when listening was cancelled (the cancel key or button, or <see cref="InputRebinder.Cancel"/>); nothing else is set then.</param>
/// <param name="Control">The control that was pressed.</param>
/// <param name="Previous">The control bound there before.</param>
/// <param name="Conflicts">Other places in the action's <see cref="InputAction.ConflictGroup"/> that already use <paramref name="Control"/>.</param>
public readonly record struct RebindResult(InputAction Action, int BindingIndex, int Part, bool Cancelled, InputControl Control,
    InputControl Previous, IReadOnlyList<InputConflict> Conflicts)
{
    /// <summary>The place being rebound.</summary>
    public InputConflict Target => new(Action, BindingIndex, Part);
}

/// <summary>What <see cref="InputRebinder.Apply"/> does with the places that conflict with a new control.</summary>
public enum ConflictResolution
{
    /// <summary>They get the target's previous control (the usual choice).</summary>
    Swap,
    /// <summary>They are unbound.</summary>
    Clear,
    /// <summary>They keep it: both places use the control.</summary>
    Allow,
}

/// <summary>
/// Listens for the next key, mouse button, gamepad button or axis direction, so a player can rebind an action. A
/// resource added by <see cref="InputPlugin"/>. Headless: it only reads <see cref="InputDevices"/>.
/// </summary>
/// <remarks>
/// <para>While listening it captures every device (<see cref="InputDevices.KeyboardCapturedByUI"/>,
/// <see cref="InputDevices.MouseCapturedByUI"/>, <see cref="InputDevices.GamepadCapturedByUI"/>) in
/// <see cref="Phase.First"/>, so neither gameplay nor the UI's own actions see the presses, and the press it takes
/// stays away from actions until it is released. It takes the first <b>new</b> press: controls already held when
/// listening began are ignored, and an axis must return to rest before it can count.</para>
/// <para>It never changes bindings itself. The game reads <see cref="Result"/> (set for one frame), then calls
/// <see cref="Apply"/> or rejects it. Conflicts are reported, never resolved behind the game's back.</para>
/// </remarks>
public sealed class InputRebinder
{
    private static readonly Key[] Keys = Enum.GetValues<Key>().Where(static k => k != Key.None).ToArray();
    private static readonly MouseButton[] MouseButtons = Enum.GetValues<MouseButton>();
    private static readonly GamepadAxis[] Axes = Enum.GetValues<GamepadAxis>();
    private static readonly IReadOnlyList<InputConflict> NoConflicts = [];

    private readonly InputDevices _devices;
    private readonly InputActions _actions;
    private RebindOptions _options = RebindOptions.Default;
    private InputAction? _action;
    private int _index, _part;
    private bool[] _armed = [];
    private bool _wrote, _baseKeyboard, _baseMouse, _baseGamepad;

    /// <summary>Creates a rebinder over the app's devices and actions.</summary>
    public InputRebinder(InputDevices devices, InputActions actions)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(actions);
        _devices = devices;
        _actions = actions;
    }

    /// <summary>Whether it is listening.</summary>
    public bool IsListening => _action != null;

    /// <summary>The place being rebound while listening.</summary>
    public InputConflict? Target => _action != null ? new InputConflict(_action, _index, _part) : null;

    /// <summary>
    /// What was heard, for the rest of the frame it was heard in (from <see cref="Phase.First"/>; a <see cref="Cancel"/>
    /// call sets it at once). Null otherwise.
    /// </summary>
    public RebindResult? Result { get; private set; }

    /// <summary>Raised when a result is set.</summary>
    public event Action<RebindResult>? Completed;

    /// <summary>
    /// Starts listening for a control for part <paramref name="part"/> of binding <paramref name="bindingIndex"/> of
    /// <paramref name="action"/>, replacing any listening already going on (which is cancelled). Only controls that fit
    /// the place count (<see cref="InputAction.CanSetControl"/>: a stick takes axes).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The binding or part doesn't exist.</exception>
    public void Begin(InputAction action, int bindingIndex, int part, RebindOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!action.CanSetControl(bindingIndex, part, InputControl.None))
            throw new ArgumentOutOfRangeException(nameof(bindingIndex), $"Action '{action.Name}' has no binding {bindingIndex} with a part {part}.");
        if (_action != null) Cancel();
        _action = action;
        _index = bindingIndex;
        _part = part;
        _options = options ?? RebindOptions.Default;
        Arm(initial: true); // axes already deflected must come back to rest first
    }

    /// <summary>Stops listening and sets a cancelled <see cref="Result"/>. Does nothing when not listening.</summary>
    public void Cancel()
    {
        if (_action == null) return;
        Finish(cancelled: true, default);
    }

    /// <summary>
    /// Puts <paramref name="result"/>'s control at its target and deals with its conflicts as
    /// <paramref name="resolution"/> says. Does nothing for a cancelled result.
    /// </summary>
    public void Apply(in RebindResult result, ConflictResolution resolution = ConflictResolution.Swap)
    {
        if (result.Cancelled) return;
        result.Action.SetControl(result.BindingIndex, result.Part, result.Control);
        foreach (var conflict in result.Conflicts)
        {
            if (resolution == ConflictResolution.Swap)
            {
                if (conflict.Action.CanSetControl(conflict.BindingIndex, conflict.Part, result.Previous))
                    conflict.Action.SetControl(conflict.BindingIndex, conflict.Part, result.Previous);
                else _actions.Clear(conflict);
            }
            else if (resolution == ConflictResolution.Clear) _actions.Clear(conflict);
        }
    }

    /// <summary>Phase.First, after the backend polled and before the UI: drops last frame's result, captures and listens.</summary>
    internal void Listen()
    {
        Result = null;
        if (_action == null) return;
        Capture();
        var o = _options;
        var d = _devices;
        if (o.CancelKey != Key.None && d.WasKeyPressed(o.CancelKey))
        {
            Finish(cancelled: true, default);
            return;
        }
        for (var pad = FirstPad(); pad <= LastPad(); pad++)
        {
            if (o.CancelButton != GamepadButton.Unknown && d.WasGamepadButtonPressed(pad, o.CancelButton))
            {
                Finish(cancelled: true, default);
                return;
            }
        }
        if ((o.Devices & InputDeviceMask.Keyboard) != 0)
            foreach (var key in Keys)
                if (d.WasKeyPressed(key) && TryTake(InputControl.Of(key))) return;
        if ((o.Devices & InputDeviceMask.Mouse) != 0)
            foreach (var button in MouseButtons)
                if (d.WasMousePressed(button) && TryTake(InputControl.Of(button))) return;
        if ((o.Devices & InputDeviceMask.Gamepad) != 0)
        {
            for (var pad = FirstPad(); pad <= LastPad(); pad++)
                for (var b = (int)GamepadButton.LeftFaceUp; b <= (int)GamepadButton.RightThumb; b++)
                    if (d.WasGamepadButtonPressed(pad, (GamepadButton)b) && TryTake(InputControl.Of((GamepadButton)b))) return;
            Arm(initial: false);
            for (var pad = FirstPad(); pad <= LastPad(); pad++)
                foreach (var axis in Axes)
                {
                    var v = d.GetGamepadAxis(pad, axis);
                    if (!_armed[pad * Axes.Length + (int)axis] || MathF.Abs(v) < o.AxisThreshold) continue;
                    var direction = v < 0 ? AxisDirection.Negative : AxisDirection.Positive;
                    if (TryTake(InputControl.Of(axis, direction))) return;
                }
        }
    }

    /// <summary>Phase.PreUpdate, after actions were evaluated: gives the devices back the capture they had.</summary>
    internal void Release()
    {
        if (!_wrote) return;
        _wrote = false;
        if (_devices.KeyboardCapturedByUI) _devices.KeyboardCapturedByUI = _baseKeyboard;
        if (_devices.MouseCapturedByUI) _devices.MouseCapturedByUI = _baseMouse;
        if (_devices.GamepadCapturedByUI) _devices.GamepadCapturedByUI = _baseGamepad;
    }

    private void Capture()
    {
        _baseKeyboard = _devices.KeyboardCapturedByUI;
        _baseMouse = _devices.MouseCapturedByUI;
        _baseGamepad = _devices.GamepadCapturedByUI;
        _devices.KeyboardCapturedByUI = _devices.MouseCapturedByUI = _devices.GamepadCapturedByUI = true;
        _wrote = true;
    }

    private void Arm(bool initial)
    {
        var count = _devices.GamepadCount * Axes.Length;
        if (_armed.Length != count) _armed = new bool[count];
        for (var pad = 0; pad < _devices.GamepadCount; pad++)
            foreach (var axis in Axes)
            {
                var i = pad * Axes.Length + (int)axis;
                var rest = MathF.Abs(_devices.GetGamepadAxis(pad, axis)) < _options.AxisThreshold * 0.5f;
                _armed[i] = initial ? rest : _armed[i] || rest;
            }
    }

    private bool TryTake(InputControl control)
    {
        if (_options.Excluded is { } excluded)
            foreach (var e in excluded)
                if (e.Overlaps(control)) return false;
        if (!_action!.CanSetControl(_index, _part, control)) return false;
        Finish(cancelled: false, control);
        return true;
    }

    private void Finish(bool cancelled, InputControl control)
    {
        var action = _action!;
        var binding = action.Bindings[_index];
        var previous = binding[_part];
        var conflicts = cancelled || control == previous
            ? NoConflicts
            : _actions.FindConflicts(control, action.ConflictGroup, new InputConflict(action, _index, _part), binding.Pad);
        _action = null;
        var result = new RebindResult(action, _index, _part, cancelled, control, previous, conflicts);
        Result = result;
        Completed?.Invoke(result);
    }

    private int FirstPad() => _options.Pad < 0 ? 0 : _options.Pad;

    private int LastPad() => _options.Pad < 0 ? _devices.GamepadCount - 1 : Math.Min(_options.Pad, _devices.GamepadCount - 1);
}
