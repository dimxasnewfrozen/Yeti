using System.Diagnostics.CodeAnalysis;

namespace Yeti.Input;

/// <summary>
/// The set of named <see cref="InputAction"/>s a game defines. An app resource added by
/// <see cref="InputPlugin"/>; every action is re-evaluated from <see cref="InputDevices"/> once per
/// frame in <see cref="Phase.PreUpdate"/>.
/// </summary>
/// <example>
/// <code>
/// var actions = app.Resources.Get&lt;InputActions&gt;();
/// var jump = actions.Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
/// var move = actions.Vector2("move").BindKeys(left: Key.A, right: Key.D, up: Key.W, down: Key.S)
///                                   .BindStick(GamepadStick.Left);
/// </code>
/// </example>
public sealed class InputActions
{
    private readonly Dictionary<string, InputAction> _byName = new();
    private readonly List<InputAction> _all = new();
    private float _stickDeadzone = 0.15f;
    private float _axisDeadzone = 0.15f;

    /// <summary>
    /// Radial deadzone for stick bindings (0..1, default 0.15). Shorter stick vectors read as zero;
    /// longer ones are rescaled so values just outside the deadzone start near 0 and full tilt is 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside [0, 1).</exception>
    public float StickDeadzone
    {
        get => _stickDeadzone;
        set => _stickDeadzone = CheckDeadzone(value);
    }

    /// <summary>Deadzone for single gamepad axes bound to Axis actions (0..1, default 0.15), rescaled like <see cref="StickDeadzone"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside [0, 1).</exception>
    public float AxisDeadzone
    {
        get => _axisDeadzone;
        set => _axisDeadzone = CheckDeadzone(value);
    }

    /// <summary>Number of defined actions.</summary>
    public int Count => _all.Count;

    /// <summary>Defines an on/off action.</summary>
    /// <exception cref="ArgumentException">An action with this name already exists, or the name is empty.</exception>
    public InputAction Button(string name) => Define(name, InputActionKind.Button);

    /// <summary>Defines a one-dimensional action with a value in -1..1.</summary>
    /// <exception cref="ArgumentException">An action with this name already exists, or the name is empty.</exception>
    public InputAction Axis(string name) => Define(name, InputActionKind.Axis);

    /// <summary>Defines a two-dimensional, y-down direction action with length 0..1.</summary>
    /// <exception cref="ArgumentException">An action with this name already exists, or the name is empty.</exception>
    public InputAction Vector2(string name) => Define(name, InputActionKind.Vector2);

    /// <summary>Gets an action by name.</summary>
    /// <exception cref="KeyNotFoundException">No action has this name.</exception>
    public InputAction Get(string name) =>
        _byName.TryGetValue(name, out var action)
            ? action
            : throw new KeyNotFoundException($"Input action '{name}' is not defined.");

    /// <summary>Gets an action by name if it exists.</summary>
    public bool TryGet(string name, [NotNullWhen(true)] out InputAction? action) =>
        _byName.TryGetValue(name, out action);

    /// <summary>Evaluates every action from the devices. Run by InputPlugin in PreUpdate.</summary>
    internal void Evaluate(InputDevices devices)
    {
        for (var i = 0; i < _all.Count; i++)
            _all[i].Evaluate(devices, _axisDeadzone, _stickDeadzone);
    }

    /// <summary>Moves pending edges into the fixed-step flags. Run by InputPlugin at the start of each fixed step.</summary>
    internal void LatchFixed()
    {
        for (var i = 0; i < _all.Count; i++)
            _all[i].LatchFixed();
    }

    /// <summary>Drops edges not yet delivered to a fixed step. Run by InputPlugin on paused frames without a step.</summary>
    internal void DiscardPendingFixed()
    {
        for (var i = 0; i < _all.Count; i++)
            _all[i].DiscardPendingFixed();
    }

    private InputAction Define(string name, InputActionKind kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (_byName.ContainsKey(name))
            throw new ArgumentException($"Input action '{name}' is already defined.", nameof(name));
        var action = new InputAction(name, kind);
        _byName.Add(name, action);
        _all.Add(action);
        return action;
    }

    private static float CheckDeadzone(float value)
    {
        if (!(value >= 0f && value < 1f))
            throw new ArgumentOutOfRangeException(nameof(value), value, "Deadzone must be in [0, 1).");
        return value;
    }
}
