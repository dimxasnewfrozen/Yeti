using System.Numerics;

namespace Yeti.Input;

/// <summary>What kind of value an <see cref="InputAction"/> produces.</summary>
public enum InputActionKind
{
    /// <summary>On/off. <see cref="InputAction.Value"/> is 0 or 1.</summary>
    Button,
    /// <summary>One signed analog axis. <see cref="InputAction.Value"/> is -1..1.</summary>
    Axis,
    /// <summary>A 2D direction, y-down. <see cref="InputAction.Vector"/> has length 0..1.</summary>
    Vector2,
}

/// <summary>
/// A named, device-agnostic game input ("jump", "move") with any number of bindings.
/// Create it with <see cref="InputActions.Button"/>, <see cref="InputActions.Axis"/> or
/// <see cref="InputActions.Vector2"/> and bind it fluently.
/// </summary>
/// <remarks>
/// <para>State is evaluated once per frame in <see cref="Phase.PreUpdate"/> from <see cref="InputDevices"/>.</para>
/// <para>
/// Combining bindings: a Button is down if any binding is (an analog axis counts above 0.5).
/// An Axis takes the binding with the largest absolute value. A Vector2 sums its bindings and clamps
/// the result to length 1; keyboard diagonals are normalised.
/// </para>
/// <para>
/// Gamepad bindings take <c>pad</c>: -1 (the default) means any connected pad, 0..3 a specific slot.
/// Disconnected pads are ignored; a pad disconnecting while held releases the action.
/// </para>
/// <para>
/// Game-supplied sources (<see cref="Bind(IInputSource)"/>, <see cref="Bind(Func{float})"/>,
/// <see cref="Bind(Func{Vector2})"/>) feed virtual and touch controls into the same actions.
/// </para>
/// <para>
/// Key and mouse bindings ignore input the UI has captured; see
/// <see cref="InputDevices.KeyboardCapturedByUI"/> and <see cref="InputDevices.MouseCapturedByUI"/>.
/// </para>
/// <para>
/// Edges are relative to the previous evaluation. A key already held at startup, or when the action is
/// defined or rebound at runtime, reports <see cref="WasPressed"/> (and then <see cref="WasPressedFixed"/>)
/// on the first evaluation that sees it. This is intentional: an action that starts held is a fresh press.
/// </para>
/// <para>
/// Y-axis: Vector2 actions are y-down, like 2D world space. The up key gives Y = -1, and so does a
/// stick pushed up (raylib reports sticks that way).
/// </para>
/// </remarks>
public sealed class InputAction
{
    internal const float PressThreshold = 0.5f;

    private readonly List<Binding> _bindings = new();
    private List<Binding>? _defaults;
    private BindingList? _defaultsView;
    private bool _pendingPressedFixed;
    private bool _pendingReleasedFixed;

    internal InputAction(string name, InputActionKind kind)
    {
        Name = name;
        Kind = kind;
        Bindings = new BindingList(_bindings);
    }

    /// <summary>The unique name this action was defined with.</summary>
    public string Name { get; }

    /// <summary>Whether this is a button, axis or vector action.</summary>
    public InputActionKind Kind { get; }

    /// <summary>Number of bindings.</summary>
    public int BindingCount => _bindings.Count;

    /// <summary>
    /// Whether this action keeps reading gamepads while <see cref="InputDevices.GamepadCapturedByUI"/> is set (and
    /// ignores the suppression of buttons held across a capture). Default false: captured gamepad input reaches no
    /// action. For the UI's own actions: a UI that captures gamepads from gameplay (an on-screen keyboard) still needs
    /// them itself. Key and mouse bindings stay subject to capture.
    /// </summary>
    /// <remarks><c>UiPlugin</c> sets it on its <c>ui.*</c> actions while no one else (an editor) has captured the
    /// gamepads.</remarks>
    public bool IgnoresGamepadCapture { get; set; }

    private bool PadButton(InputDevices devices, int pad, GamepadButton button) =>
        IgnoresGamepadCapture ? devices.IsGamepadButtonDown(pad, button) : devices.IsGamepadButtonDownForActions(pad, button);

    private float PadAxis(InputDevices devices, int pad, GamepadAxis axis) =>
        IgnoresGamepadCapture ? devices.GetGamepadAxis(pad, axis) : devices.GetGamepadAxisForActions(pad, axis);

    /// <summary>
    /// Whether the action is held. For Axis and Vector2 actions: whether its magnitude is at least 0.5,
    /// so they can also drive menus.
    /// </summary>
    public bool IsDown { get; private set; }

    /// <summary>Whether <see cref="IsDown"/> became true this frame. Read it in variable phases, not FixedUpdate.</summary>
    public bool WasPressed { get; private set; }

    /// <summary>Whether <see cref="IsDown"/> became false this frame. Read it in variable phases, not FixedUpdate.</summary>
    public bool WasReleased { get; private set; }

    /// <summary>
    /// For <see cref="Phase.FixedUpdate"/>: true during the first fixed step that runs after the action
    /// was pressed, even if that press happened in a frame with no fixed steps; false in later steps.
    /// </summary>
    /// <remarks>
    /// Edges do not carry across a pause. On a frame that counts as paused (<see cref="Time.Paused"/> was
    /// true at its start, or was set before or during its fixed steps) and runs no fixed step, pending
    /// edges are discarded. So a press in a pause menu never reaches gameplay, even the press that makes a
    /// PreUpdate menu unpause. On a <see cref="Time.StepOnce"/> frame the press is delivered to that one
    /// step. A frame that starts unpaused (unpaused before <see cref="App.Update"/>) behaves normally.
    /// <see cref="WasPressed"/>/<see cref="WasReleased"/> are unaffected and still work while paused.
    /// </remarks>
    public bool WasPressedFixed { get; private set; }

    /// <summary>
    /// For <see cref="Phase.FixedUpdate"/>: true during the first fixed step that runs after the action
    /// was released, even if that release happened in a frame with no fixed steps; false in later steps.
    /// </summary>
    /// <remarks>
    /// Edges do not carry across a pause. On a frame that counts as paused (<see cref="Time.Paused"/> was
    /// true at its start, or was set before or during its fixed steps) and runs no fixed step, pending
    /// edges are discarded. So a release in a pause menu never reaches gameplay, even the release that makes a
    /// PreUpdate menu unpause. On a <see cref="Time.StepOnce"/> frame the release is delivered to that one
    /// step. A frame that starts unpaused (unpaused before <see cref="App.Update"/>) behaves normally.
    /// <see cref="WasPressed"/>/<see cref="WasReleased"/> are unaffected and still work while paused.
    /// </remarks>
    public bool WasReleasedFixed { get; private set; }

    /// <summary>Button: 0 or 1. Axis: -1..1. Vector2: the vector's length (0..1).</summary>
    public float Value { get; private set; }

    /// <summary>Vector2: the direction (y-down, length ≤ 1). Button and Axis: (<see cref="Value"/>, 0).</summary>
    public Vector2 Vector { get; private set; }

    // ---------------------------------------------------------------- bindings as values

    /// <summary>
    /// The bindings, as values, in the order they were added. A live view (no copy): it reflects every later change.
    /// Change them with <see cref="SetBinding"/>, <see cref="SetControl"/>, <see cref="AddBinding"/> and
    /// <see cref="RemoveBinding"/>.
    /// </summary>
    public IReadOnlyList<InputBinding> Bindings { get; }

    /// <summary>
    /// The game's own bindings, which <see cref="ResetBindings"/> returns to. Captured by
    /// <see cref="InputActions.CaptureDefaults"/> (<c>InputBindingsPlugin</c> calls it once the app has started), or
    /// automatically by the first edit through this API. Until then it is the current bindings.
    /// </summary>
    public IReadOnlyList<InputBinding> DefaultBindings => _defaultsView ?? Bindings;

    /// <summary>
    /// The name to show for this action (text or a localization key); null shows <see cref="Name"/>. The settings
    /// menu's binding rows use it.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// The conflict group: two actions conflict over a control only when they are in the same group
    /// (<see cref="InputActions.FindConflicts"/>). Default <c>""</c>; the UI's own <c>ui.*</c> actions are in <c>"ui"</c>,
    /// so binding Enter to "interact" doesn't conflict with <c>ui.submit</c>.
    /// </summary>
    public string ConflictGroup
    {
        get;
        set => field = value ?? "";
    } = "";

    /// <summary>Whether players may rebind it (default true). A settings menu lists only rebindable actions.</summary>
    public bool Rebindable { get; set; } = true;

    /// <summary>Increases by one every time a binding changes (fluent <c>Bind</c> calls included); compare with a stored value to refresh a display.</summary>
    public int BindingsVersion { get; private set; }

    /// <summary>Whether the bindings are the defaults (<see cref="DefaultBindings"/>), so nothing needs saving.</summary>
    public bool IsDefault
    {
        get
        {
            if (_defaults == null) return true;
            if (_defaults.Count != _bindings.Count) return false;
            for (var i = 0; i < _bindings.Count; i++)
                if (_defaults[i] != _bindings[i]) return false;
            return true;
        }
    }

    /// <summary>Whether <paramref name="binding"/> fits this action's kind: Button takes Single, Axis Single or KeyAxis, Vector2 KeyVector or Stick.</summary>
    public bool Accepts(InputBinding binding) => binding.Kind switch
    {
        InputBindingKind.Single => Kind != InputActionKind.Vector2,
        InputBindingKind.KeyAxis => Kind == InputActionKind.Axis,
        InputBindingKind.KeyVector or InputBindingKind.Stick => Kind == InputActionKind.Vector2,
        _ => false,
    };

    /// <summary>
    /// Whether <paramref name="control"/> can go in part <paramref name="part"/> of binding <paramref name="index"/>: the
    /// part exists, and a Stick takes only gamepad axes. <see cref="InputControl.None"/> always fits (it unbinds the part).
    /// </summary>
    public bool CanSetControl(int index, int part, InputControl control)
    {
        if ((uint)index >= (uint)_bindings.Count) return false;
        var b = _bindings[index].Value;
        if ((uint)part >= (uint)b.PartCount) return false;
        if (control.IsNone) return true;
        return b.Kind != InputBindingKind.Stick
            || control.Device == InputDeviceKind.GamepadAxis && control.Code is >= (int)GamepadAxis.LeftX and <= (int)GamepadAxis.RightY;
    }

    /// <summary>Replaces binding <paramref name="index"/>. State follows at the next evaluation; a held control reports a fresh press.</summary>
    /// <exception cref="ArgumentOutOfRangeException">No binding at <paramref name="index"/>, or the pad is outside -1..<see cref="InputDevices.MaxGamepads"/>-1.</exception>
    /// <exception cref="ArgumentException">The binding doesn't fit this action (<see cref="Accepts"/>); Source bindings come only from <see cref="Bind(IInputSource)"/>.</exception>
    public void SetBinding(int index, InputBinding binding)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_bindings.Count, nameof(index));
        Check(binding);
        EnsureDefaults();
        _bindings[index] = new Binding(binding);
        BindingsVersion++;
    }

    /// <summary>
    /// Replaces one control of binding <paramref name="index"/> (part 0 of a Single, 0..1 of a KeyAxis, 0..3 of a
    /// KeyVector: left, right, up, down). For a Stick, any axis of a stick selects that stick.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">No binding <paramref name="index"/> or no part <paramref name="part"/> in it.</exception>
    /// <exception cref="ArgumentException">The control doesn't fit there (<see cref="CanSetControl"/>).</exception>
    public void SetControl(int index, int part, InputControl control)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_bindings.Count, nameof(index));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)part, (uint)_bindings[index].Value.PartCount, nameof(part));
        if (!CanSetControl(index, part, control))
            throw new ArgumentException($"Control {control} can't go in part {part} of binding {index} of action '{Name}'.", nameof(control));
        EnsureDefaults();
        _bindings[index] = new Binding(_bindings[index].Value.With(part, control));
        BindingsVersion++;
    }

    /// <summary>Adds a binding and returns its index.</summary>
    /// <exception cref="ArgumentException">The binding doesn't fit this action (<see cref="Accepts"/>).</exception>
    public int AddBinding(InputBinding binding)
    {
        Check(binding);
        EnsureDefaults();
        Add(binding);
        return _bindings.Count - 1;
    }

    /// <summary>Removes binding <paramref name="index"/>; later bindings move down one.</summary>
    /// <exception cref="ArgumentOutOfRangeException">No binding at <paramref name="index"/>.</exception>
    public void RemoveBinding(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_bindings.Count, nameof(index));
        EnsureDefaults();
        _bindings.RemoveAt(index);
        BindingsVersion++;
    }

    /// <summary>Returns the bindings to <see cref="DefaultBindings"/> (game sources included).</summary>
    public void ResetBindings()
    {
        if (_defaults == null) return; // never changed through this API
        _bindings.Clear();
        _bindings.AddRange(_defaults);
        BindingsVersion++;
    }

    /// <summary>Takes the current bindings as the defaults.</summary>
    internal void CaptureDefaults()
    {
        _defaults ??= [];
        _defaults.Clear();
        _defaults.AddRange(_bindings);
        _defaultsView ??= new BindingList(_defaults);
    }

    /// <summary>Replaces the bindings and the defaults, keeping the game's own sources (an <see cref="InputMap"/>).</summary>
    internal void SetDefaults(List<InputBinding> bindings)
    {
        _bindings.RemoveAll(static b => b.Source == null);
        for (var i = 0; i < bindings.Count; i++) _bindings.Insert(i, new Binding(bindings[i]));
        BindingsVersion++;
        CaptureDefaults();
    }

    /// <summary>Whether the defaults were captured (explicitly or by the first edit).</summary>
    internal bool HasDefaults => _defaults != null;

    private void EnsureDefaults()
    {
        if (_defaults == null) CaptureDefaults();
    }

    private void Add(InputBinding binding, IInputSource? source = null)
    {
        _bindings.Add(new Binding(binding, source));
        BindingsVersion++;
    }

    private void Check(InputBinding binding)
    {
        if (binding.Kind == InputBindingKind.Source)
            throw new ArgumentException($"Source bindings come from Bind(IInputSource) on action '{Name}'.", nameof(binding));
        if (!Accepts(binding))
            throw new ArgumentException($"A {binding.Kind} binding doesn't fit {Kind} action '{Name}'.", nameof(binding));
        CheckPad(binding.Pad);
    }

    /// <summary>
    /// Binds a key. Button: down while held. Axis: contributes +1 while held
    /// (use <see cref="BindKeys(Key, Key)"/> for a pair).
    /// </summary>
    /// <exception cref="InvalidOperationException">This is a Vector2 action.</exception>
    public InputAction Bind(Key key)
    {
        RequireKind(nameof(Bind), InputActionKind.Button, InputActionKind.Axis);
        Add(InputBinding.Single(InputControl.Of(key)));
        return this;
    }

    /// <summary>Binds a mouse button. Button: down while held. Axis: contributes +1 while held.</summary>
    /// <exception cref="InvalidOperationException">This is a Vector2 action.</exception>
    public InputAction Bind(MouseButton button)
    {
        RequireKind(nameof(Bind), InputActionKind.Button, InputActionKind.Axis);
        Add(InputBinding.Single(InputControl.Of(button)));
        return this;
    }

    /// <summary>
    /// Binds a gamepad button on <paramref name="pad"/> (-1 = any connected pad).
    /// Button: down while held. Axis: contributes +1 while held.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is a Vector2 action.</exception>
    public InputAction Bind(GamepadButton button, int pad = -1)
    {
        RequireKind(nameof(Bind), InputActionKind.Button, InputActionKind.Axis);
        Add(InputBinding.Single(InputControl.Of(button), CheckPad(pad)));
        return this;
    }

    /// <summary>
    /// Binds a gamepad axis on <paramref name="pad"/> (-1 = any connected pad).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Axis action: the value after <see cref="InputActions.AxisDeadzone"/> (rescaled), so its
    /// <see cref="IsDown"/> (|value| ≥ 0.5) needs a raw value of about 0.575 with the default 0.15 deadzone.
    /// </para>
    /// <para>
    /// Button action: down while the <b>raw</b> value is above 0.5, with no deadzone, e.g. an analog
    /// trigger pressed past halfway. So the same trigger bound as a Button presses slightly earlier than an
    /// Axis action reports <see cref="IsDown"/>. Only the positive direction counts: a stick axis bound to a
    /// Button fires when pushed right (X) or down (Y), never left or up. For the other direction, use an
    /// Axis action and read its sign.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">This is a Vector2 action.</exception>
    public InputAction Bind(GamepadAxis axis, int pad = -1)
    {
        RequireKind(nameof(Bind), InputActionKind.Button, InputActionKind.Axis);
        Add(InputBinding.Single(InputControl.Of(axis), CheckPad(pad)));
        return this;
    }

    /// <summary>Binds a key pair to an Axis action: <paramref name="negative"/> gives -1, <paramref name="positive"/> +1, both 0.</summary>
    /// <exception cref="InvalidOperationException">This is not an Axis action.</exception>
    public InputAction BindKeys(Key negative, Key positive)
    {
        RequireKind(nameof(BindKeys), InputActionKind.Axis, InputActionKind.Axis);
        Add(InputBinding.Axis(InputControl.Of(negative), InputControl.Of(positive)));
        return this;
    }

    /// <summary>
    /// Binds four keys to a Vector2 action, y-down: <paramref name="up"/> gives Y = -1,
    /// <paramref name="down"/> Y = +1. Diagonals are normalised to length 1.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is not a Vector2 action.</exception>
    public InputAction BindKeys(Key left, Key right, Key up, Key down)
    {
        RequireKind(nameof(BindKeys), InputActionKind.Vector2, InputActionKind.Vector2);
        Add(InputBinding.Vector(InputControl.Of(left), InputControl.Of(right), InputControl.Of(up), InputControl.Of(down)));
        return this;
    }

    /// <summary>
    /// Binds a thumbstick to a Vector2 action on <paramref name="pad"/> (-1 = any connected pad),
    /// with the radial <see cref="InputActions.StickDeadzone"/>. Y-down, as raylib reports sticks.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is not a Vector2 action.</exception>
    public InputAction BindStick(GamepadStick stick, int pad = -1)
    {
        RequireKind(nameof(BindStick), InputActionKind.Vector2, InputActionKind.Vector2);
        Add(InputBinding.Stick(stick, CheckPad(pad)));
        return this;
    }

    /// <summary>
    /// Binds a game-supplied <see cref="IInputSource"/> (a virtual joystick, a touch button, a scripted feed) to any
    /// kind of action. Button: down while its X is above 0.5. Axis: its X, clamped to -1..1. Vector2: its vector, summed
    /// with the other bindings. No deadzone or UI capture is applied.
    /// </summary>
    public InputAction Bind(IInputSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Add(new InputBinding(InputBindingKind.Source, default), source);
        return this;
    }

    /// <summary>
    /// Binds a delegate to a Button or Axis action, read once per evaluation: Button is down while it returns more
    /// than 0.5, Axis takes its value clamped to -1..1. Pass a cached delegate (a method group or a lambda that captures
    /// only fixed state) so nothing allocates per frame.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is a Vector2 action; use <see cref="Bind(Func{Vector2})"/>.</exception>
    public InputAction Bind(Func<float> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        RequireKind(nameof(Bind), InputActionKind.Button, InputActionKind.Axis);
        Add(new InputBinding(InputBindingKind.Source, default), new FloatSource(read));
        return this;
    }

    /// <summary>
    /// Binds a delegate to a Vector2 action (y-down), read once per evaluation and summed with the other bindings.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is not a Vector2 action; use <see cref="Bind(Func{float})"/>.</exception>
    public InputAction Bind(Func<Vector2> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        RequireKind(nameof(Bind), InputActionKind.Vector2, InputActionKind.Vector2);
        Add(new InputBinding(InputBindingKind.Source, default), new VectorSource(read));
        return this;
    }

    /// <summary>Removes all bindings, e.g. before applying user rebinds. State goes neutral next evaluation.</summary>
    public InputAction ClearBindings()
    {
        _bindings.Clear();
        BindingsVersion++;
        return this;
    }

    /// <summary>Evaluates this frame's state from the devices. Called once per frame in PreUpdate.</summary>
    internal void Evaluate(InputDevices devices, float axisDeadzone, float stickDeadzone)
    {
        var wasDown = IsDown;
        bool down;
        float value;
        Vector2 vector;

        switch (Kind)
        {
            case InputActionKind.Button:
                down = EvaluateButton(devices);
                value = down ? 1f : 0f;
                vector = new Vector2(value, 0);
                break;
            case InputActionKind.Axis:
                value = EvaluateAxis(devices, axisDeadzone);
                down = MathF.Abs(value) >= PressThreshold;
                vector = new Vector2(value, 0);
                break;
            default:
                vector = EvaluateVector(devices, stickDeadzone);
                value = vector.Length();
                down = value >= PressThreshold;
                break;
        }

        IsDown = down;
        Value = value;
        Vector = vector;
        WasPressed = down && !wasDown;
        WasReleased = !down && wasDown;
        if (WasPressed) _pendingPressedFixed = true;
        if (WasReleased) _pendingReleasedFixed = true;
    }

    /// <summary>Moves pending edges into the fixed-step flags. Called at the start of each fixed step.</summary>
    internal void LatchFixed()
    {
        WasPressedFixed = _pendingPressedFixed;
        WasReleasedFixed = _pendingReleasedFixed;
        _pendingPressedFixed = false;
        _pendingReleasedFixed = false;
    }

    /// <summary>Drops edges not yet delivered to a fixed step (used while paused).</summary>
    internal void DiscardPendingFixed()
    {
        _pendingPressedFixed = false;
        _pendingReleasedFixed = false;
    }

    private bool EvaluateButton(InputDevices devices)
    {
        for (var i = 0; i < _bindings.Count; i++)
        {
            var b = _bindings[i];
            if (b.Source != null)
            {
                if (b.Source.Read(devices).X > PressThreshold) return true;
                continue;
            }
            var c = b.Value.A;
            switch (c.Device)
            {
                case InputDeviceKind.Keyboard:
                    if (devices.IsKeyDownForActions((Key)c.Code)) return true;
                    break;
                case InputDeviceKind.Mouse:
                    if (devices.IsMouseDownForActions((MouseButton)c.Code)) return true;
                    break;
                case InputDeviceKind.GamepadButton:
                    for (var pad = FirstPad(b.Value.Pad); pad <= LastPad(b.Value.Pad, devices); pad++)
                        if (PadButton(devices, pad, (GamepadButton)c.Code)) return true;
                    break;
                case InputDeviceKind.GamepadAxis:
                    // The whole axis presses on its positive half (a trigger, a stick pushed right or down), raw, no deadzone.
                    var sign = c.Direction == AxisDirection.Negative ? -1f : 1f;
                    for (var pad = FirstPad(b.Value.Pad); pad <= LastPad(b.Value.Pad, devices); pad++)
                        if (sign * PadAxis(devices, pad, (GamepadAxis)c.Code) > PressThreshold) return true;
                    break;
            }
        }
        return false;
    }

    private float EvaluateAxis(InputDevices devices, float deadzone)
    {
        var best = 0f;
        for (var i = 0; i < _bindings.Count; i++)
        {
            var b = _bindings[i];
            if (b.Source != null)
            {
                var x = b.Source.Read(devices).X;
                best = Larger(best, float.IsNaN(x) ? 0f : Math.Clamp(x, -1f, 1f));
                continue;
            }
            var v = b.Value;
            if (v.Kind == InputBindingKind.KeyAxis)
                best = Larger(best, ReadPart(devices, v.B, v.Pad, deadzone) - ReadPart(devices, v.A, v.Pad, deadzone));
            else if (v.A.Device == InputDeviceKind.GamepadAxis && v.A.Direction == AxisDirection.None)
            {
                for (var pad = FirstPad(v.Pad); pad <= LastPad(v.Pad, devices); pad++)
                    best = Larger(best, ApplyAxisDeadzone(PadAxis(devices, pad, (GamepadAxis)v.A.Code), deadzone));
            }
            else best = Larger(best, ReadPart(devices, v.A, v.Pad, deadzone));
        }
        return best;
    }

    private Vector2 EvaluateVector(InputDevices devices, float deadzone)
    {
        var sum = Vector2.Zero;
        for (var i = 0; i < _bindings.Count; i++)
        {
            var b = _bindings[i];
            if (b.Source != null)
            {
                var s = b.Source.Read(devices);
                if (float.IsFinite(s.X) && float.IsFinite(s.Y)) sum += s;
                continue;
            }
            var v = b.Value;
            if (v.Kind == InputBindingKind.KeyVector)
            {
                var d = new Vector2(
                    ReadPart(devices, v.B, v.Pad, deadzone) - ReadPart(devices, v.A, v.Pad, deadzone),
                    ReadPart(devices, v.D, v.Pad, deadzone) - ReadPart(devices, v.C, v.Pad, deadzone));
                var lengthSq = d.LengthSquared();
                if (lengthSq > 1f) d /= MathF.Sqrt(lengthSq); // keyboard diagonals are normalised
                sum += d;
            }
            else if (v.Kind == InputBindingKind.Stick && v.A.Device == InputDeviceKind.GamepadAxis)
            {
                for (var pad = FirstPad(v.Pad); pad <= LastPad(v.Pad, devices); pad++)
                {
                    var raw = new Vector2(
                        PadAxis(devices, pad, (GamepadAxis)v.A.Code),
                        PadAxis(devices, pad, (GamepadAxis)v.B.Code));
                    sum += ApplyStickDeadzone(raw, deadzone);
                }
            }
        }
        var total = sum.LengthSquared();
        return total > 1f ? sum / MathF.Sqrt(total) : sum;
    }

    /// <summary>
    /// One part of a composite (KeyAxis, KeyVector) or a single digital control, 0..1: keys and buttons 0 or 1, an axis
    /// its half (the positive one when no direction is given) after the axis deadzone. The largest over the pads read.
    /// </summary>
    private float ReadPart(InputDevices devices, InputControl c, int padSlot, float deadzone)
    {
        switch (c.Device)
        {
            case InputDeviceKind.Keyboard:
                return devices.IsKeyDownForActions((Key)c.Code) ? 1f : 0f;
            case InputDeviceKind.Mouse:
                return devices.IsMouseDownForActions((MouseButton)c.Code) ? 1f : 0f;
            case InputDeviceKind.GamepadButton:
                for (var pad = FirstPad(padSlot); pad <= LastPad(padSlot, devices); pad++)
                    if (PadButton(devices, pad, (GamepadButton)c.Code)) return 1f;
                return 0f;
            case InputDeviceKind.GamepadAxis:
                var sign = c.Direction == AxisDirection.Negative ? -1f : 1f;
                var best = 0f;
                for (var pad = FirstPad(padSlot); pad <= LastPad(padSlot, devices); pad++)
                    best = MathF.Max(best, ApplyAxisDeadzone(MathF.Max(0f, sign * PadAxis(devices, pad, (GamepadAxis)c.Code)), deadzone));
                return best;
            default:
                return 0f;
        }
    }

    /// <summary>Zeroes |v| below the deadzone and rescales the rest so it starts near 0 and still reaches 1.</summary>
    internal static float ApplyAxisDeadzone(float v, float deadzone)
    {
        var abs = MathF.Abs(v);
        if (abs <= deadzone) return 0f;
        return MathF.Sign(v) * MathF.Min(1f, (abs - deadzone) / (1f - deadzone));
    }

    /// <summary>Radial deadzone: zeroes short vectors and rescales the length of the rest to 0..1, keeping direction.</summary>
    internal static Vector2 ApplyStickDeadzone(Vector2 v, float deadzone)
    {
        var length = v.Length();
        if (length <= deadzone) return Vector2.Zero;
        var scaled = MathF.Min(1f, (length - deadzone) / (1f - deadzone));
        return v * (scaled / length);
    }

    private static float Larger(float best, float candidate) =>
        MathF.Abs(candidate) > MathF.Abs(best) ? candidate : best;

    private static int FirstPad(int pad) => pad < 0 ? 0 : pad;
    private static int LastPad(int pad, InputDevices devices) => pad < 0 ? devices.GamepadCount - 1 : pad;

    private static int CheckPad(int pad)
    {
        if (pad < -1 || pad >= InputDevices.MaxGamepads)
            throw new ArgumentOutOfRangeException(nameof(pad), pad, $"Pad must be -1 (any) or 0..{InputDevices.MaxGamepads - 1}.");
        return pad;
    }

    private void RequireKind(string method, InputActionKind a, InputActionKind b)
    {
        if (Kind != a && Kind != b)
            throw new InvalidOperationException(
                a == b
                    ? $"{method} on action '{Name}' needs a {a} action, but it is a {Kind}."
                    : $"{method} on action '{Name}' needs a {a} or {b} action, but it is a {Kind}.");
    }

    /// <summary>One binding: its value, plus the game's source for <see cref="InputBindingKind.Source"/>.</summary>
    private readonly record struct Binding(InputBinding Value, IInputSource? Source = null);

    /// <summary>A read-only view of an action's bindings.</summary>
    private sealed class BindingList(List<Binding> list) : IReadOnlyList<InputBinding>
    {
        public InputBinding this[int index] => list[index].Value;

        public int Count => list.Count;

        public IEnumerator<InputBinding> GetEnumerator()
        {
            for (var i = 0; i < list.Count; i++) yield return list[i].Value;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>A custom one-axis source read through a delegate.</summary>
    private sealed class FloatSource(Func<float> read) : IInputSource
    {
        public Vector2 Read(InputDevices devices) => new(read(), 0);
    }

    /// <summary>A custom two-axis source read through a delegate.</summary>
    private sealed class VectorSource(Func<Vector2> read) : IInputSource
    {
        public Vector2 Read(InputDevices devices) => read();
    }
}
