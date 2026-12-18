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
    private bool _pendingPressedFixed;
    private bool _pendingReleasedFixed;

    internal InputAction(string name, InputActionKind kind)
    {
        Name = name;
        Kind = kind;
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

    /// <summary>
    /// Binds a key. Button: down while held. Axis: contributes +1 while held
    /// (use <see cref="BindKeys(Key, Key)"/> for a pair).
    /// </summary>
    /// <exception cref="InvalidOperationException">This is a Vector2 action.</exception>
    public InputAction Bind(Key key)
    {
        RequireKind(nameof(Bind), InputActionKind.Button, InputActionKind.Axis);
        _bindings.Add(new Binding { Type = BindingType.Key, A = (int)key });
        return this;
    }

    /// <summary>Binds a mouse button. Button: down while held. Axis: contributes +1 while held.</summary>
    /// <exception cref="InvalidOperationException">This is a Vector2 action.</exception>
    public InputAction Bind(MouseButton button)
    {
        RequireKind(nameof(Bind), InputActionKind.Button, InputActionKind.Axis);
        _bindings.Add(new Binding { Type = BindingType.MouseButton, A = (int)button });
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
        _bindings.Add(new Binding { Type = BindingType.GamepadButton, A = (int)button, Pad = CheckPad(pad) });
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
        _bindings.Add(new Binding { Type = BindingType.GamepadAxis, A = (int)axis, Pad = CheckPad(pad) });
        return this;
    }

    /// <summary>Binds a key pair to an Axis action: <paramref name="negative"/> gives -1, <paramref name="positive"/> +1, both 0.</summary>
    /// <exception cref="InvalidOperationException">This is not an Axis action.</exception>
    public InputAction BindKeys(Key negative, Key positive)
    {
        RequireKind(nameof(BindKeys), InputActionKind.Axis, InputActionKind.Axis);
        _bindings.Add(new Binding { Type = BindingType.KeyAxis, A = (int)negative, B = (int)positive });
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
        _bindings.Add(new Binding { Type = BindingType.KeyVector, A = (int)left, B = (int)right, C = (int)up, D = (int)down });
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
        var x = stick == GamepadStick.Left ? GamepadAxis.LeftX : GamepadAxis.RightX;
        var y = stick == GamepadStick.Left ? GamepadAxis.LeftY : GamepadAxis.RightY;
        _bindings.Add(new Binding { Type = BindingType.Stick, A = (int)x, B = (int)y, Pad = CheckPad(pad) });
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
        _bindings.Add(new Binding { Type = BindingType.Source, Source = source });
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
        _bindings.Add(new Binding { Type = BindingType.Source, Source = new FloatSource(read) });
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
        _bindings.Add(new Binding { Type = BindingType.Source, Source = new VectorSource(read) });
        return this;
    }

    /// <summary>Removes all bindings, e.g. before applying user rebinds. State goes neutral next evaluation.</summary>
    public InputAction ClearBindings()
    {
        _bindings.Clear();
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
            switch (b.Type)
            {
                case BindingType.Key:
                    if (devices.IsKeyDownForActions((Key)b.A)) return true;
                    break;
                case BindingType.MouseButton:
                    if (devices.IsMouseDownForActions((MouseButton)b.A)) return true;
                    break;
                case BindingType.GamepadButton:
                    for (var pad = FirstPad(b); pad <= LastPad(b, devices); pad++)
                        if (PadButton(devices, pad, (GamepadButton)b.A)) return true;
                    break;
                case BindingType.GamepadAxis:
                    for (var pad = FirstPad(b); pad <= LastPad(b, devices); pad++)
                        if (PadAxis(devices, pad, (GamepadAxis)b.A) > PressThreshold) return true;
                    break;
                case BindingType.Source:
                    if (b.Source!.Read(devices).X > PressThreshold) return true;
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
            switch (b.Type)
            {
                case BindingType.Key:
                    best = Larger(best, devices.IsKeyDownForActions((Key)b.A) ? 1f : 0f);
                    break;
                case BindingType.MouseButton:
                    best = Larger(best, devices.IsMouseDownForActions((MouseButton)b.A) ? 1f : 0f);
                    break;
                case BindingType.GamepadButton:
                    for (var pad = FirstPad(b); pad <= LastPad(b, devices); pad++)
                        best = Larger(best, PadButton(devices, pad, (GamepadButton)b.A) ? 1f : 0f);
                    break;
                case BindingType.GamepadAxis:
                    for (var pad = FirstPad(b); pad <= LastPad(b, devices); pad++)
                        best = Larger(best, ApplyAxisDeadzone(PadAxis(devices, pad, (GamepadAxis)b.A), deadzone));
                    break;
                case BindingType.KeyAxis:
                    var v = (devices.IsKeyDownForActions((Key)b.B) ? 1f : 0f) - (devices.IsKeyDownForActions((Key)b.A) ? 1f : 0f);
                    best = Larger(best, v);
                    break;
                case BindingType.Source:
                    var x = b.Source!.Read(devices).X;
                    best = Larger(best, float.IsNaN(x) ? 0f : Math.Clamp(x, -1f, 1f));
                    break;
            }
        }
        return best;
    }

    private Vector2 EvaluateVector(InputDevices devices, float deadzone)
    {
        var sum = Vector2.Zero;
        for (var i = 0; i < _bindings.Count; i++)
        {
            var b = _bindings[i];
            if (b.Type == BindingType.KeyVector)
            {
                var v = new Vector2(
                    (devices.IsKeyDownForActions((Key)b.B) ? 1f : 0f) - (devices.IsKeyDownForActions((Key)b.A) ? 1f : 0f),
                    (devices.IsKeyDownForActions((Key)b.D) ? 1f : 0f) - (devices.IsKeyDownForActions((Key)b.C) ? 1f : 0f));
                if (v.X != 0 && v.Y != 0) v = Vector2.Normalize(v);
                sum += v;
            }
            else if (b.Type == BindingType.Stick)
            {
                for (var pad = FirstPad(b); pad <= LastPad(b, devices); pad++)
                {
                    var raw = new Vector2(
                        PadAxis(devices, pad, (GamepadAxis)b.A),
                        PadAxis(devices, pad, (GamepadAxis)b.B));
                    sum += ApplyStickDeadzone(raw, deadzone);
                }
            }
            else if (b.Type == BindingType.Source)
            {
                var v = b.Source!.Read(devices);
                if (float.IsFinite(v.X) && float.IsFinite(v.Y)) sum += v;
            }
        }
        var lengthSq = sum.LengthSquared();
        return lengthSq > 1f ? sum / MathF.Sqrt(lengthSq) : sum;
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

    private static int FirstPad(in Binding b) => b.Pad < 0 ? 0 : b.Pad;
    private static int LastPad(in Binding b, InputDevices devices) => b.Pad < 0 ? devices.GamepadCount - 1 : b.Pad;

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

    private enum BindingType : byte { Key, MouseButton, GamepadButton, GamepadAxis, KeyAxis, KeyVector, Stick, Source }

    /// <summary>One binding. A..D are enum values whose meaning depends on <see cref="Type"/>.</summary>
    private struct Binding
    {
        public BindingType Type;
        public int A, B, C, D;
        public int Pad; // -1 = any connected pad
        public IInputSource? Source; // BindingType.Source
    }

    private sealed class FloatSource(Func<float> read) : IInputSource
    {
        public Vector2 Read(InputDevices devices) => new(read(), 0);
    }

    private sealed class VectorSource(Func<Vector2> read) : IInputSource
    {
        public Vector2 Read(InputDevices devices) => read();
    }
}
