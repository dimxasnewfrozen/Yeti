using System.Numerics;
using Yeti.Input;

namespace Yeti.Testing;

/// <summary>
/// Simulated input for a <see cref="TestApp"/>: a fake device backend plus per-action virtual sources. Changes made
/// between frames take effect in the next frame, exactly as a real backend's would: they are applied in
/// <see cref="Phase.First"/> after <see cref="InputDevices.BeginFrame"/>, so <see cref="InputAction.WasPressed"/>,
/// <see cref="InputAction.WasPressedFixed"/> and the device edges all fire as in a game.
/// </summary>
/// <remarks>
/// <para>
/// <b>Keys, buttons, touches</b> write <see cref="InputDevices"/>. A press stays down until released;
/// <see cref="Hold(Key, int)"/> and <see cref="Tap(Key)"/> release by themselves after a number of frames.
/// </para>
/// <para>
/// <b>Actions</b> (<see cref="Press(string)"/>, <see cref="SetAxis(string, float)"/>, <see cref="SetVector"/>) bind one
/// <see cref="IInputSource"/> per action the first time they are used, and set its value. Its value combines with the
/// action's other bindings as usual, so a test can drive an action without knowing its key bindings.
/// </para>
/// </remarks>
public sealed class TestInput
{
    private readonly InputDevices _devices;
    private readonly InputActions? _actions;
    private readonly List<Action<InputDevices>> _queued = [];
    private readonly List<(int Frames, Action<InputDevices> Write)> _later = [];
    private readonly Dictionary<InputAction, ActionSource> _sources = [];

    internal TestInput(InputDevices devices, InputActions? actions)
    {
        _devices = devices;
        _actions = actions;
    }

    /// <summary>The device state the app reads.</summary>
    public InputDevices Devices => _devices;

    // ---------------------------------------------------------------- keys

    /// <summary>Presses <paramref name="key"/> from the next frame on, until <see cref="Release(Key)"/>.</summary>
    public TestInput Press(Key key) => Queue(d => d.SetKey(key, true));

    /// <summary>Releases <paramref name="key"/> from the next frame on.</summary>
    public TestInput Release(Key key) => Queue(d => d.SetKey(key, false));

    /// <summary>Presses <paramref name="key"/> for the next <paramref name="frames"/> frames, then releases it.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frames"/> is less than 1.</exception>
    public TestInput Hold(Key key, int frames)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frames, 1);
        Queue(d => d.SetKey(key, true));
        _later.Add((frames, d => d.SetKey(key, false)));
        return this;
    }

    /// <summary>Presses <paramref name="key"/> for exactly the next frame.</summary>
    public TestInput Tap(Key key) => Hold(key, 1);

    // ---------------------------------------------------------------- mouse

    /// <summary>Presses a mouse button from the next frame on.</summary>
    public TestInput Press(MouseButton button) => Queue(d => d.SetMouseButton(button, true));

    /// <summary>Releases a mouse button from the next frame on.</summary>
    public TestInput Release(MouseButton button) => Queue(d => d.SetMouseButton(button, false));

    /// <summary>Moves the mouse to <paramref name="position"/> (window pixels) in the next frame, with the matching delta.</summary>
    public TestInput MoveMouse(Vector2 position) => Queue(d =>
    {
        d.SetMouseDelta(position - d.Mouse.Position);
        d.SetMousePosition(position);
    });

    // ---------------------------------------------------------------- gamepads

    /// <summary>Presses a gamepad button from the next frame on (connecting the pad).</summary>
    public TestInput Press(GamepadButton button, int pad = 0) => Queue(d =>
    {
        d.SetGamepadConnected(pad, true);
        d.SetGamepadButton(pad, button, true);
    });

    /// <summary>Releases a gamepad button from the next frame on.</summary>
    public TestInput Release(GamepadButton button, int pad = 0) => Queue(d => d.SetGamepadButton(pad, button, false));

    /// <summary>Sets a gamepad axis from the next frame on (connecting the pad).</summary>
    public TestInput SetAxis(GamepadAxis axis, float value, int pad = 0) => Queue(d =>
    {
        d.SetGamepadConnected(pad, true);
        d.SetGamepadAxis(pad, axis, value);
    });

    // ---------------------------------------------------------------- touch

    /// <summary>Puts finger <paramref name="id"/> down at, or moves it to, <paramref name="position"/> in the next frame.</summary>
    public TestInput Touch(int id, Vector2 position) => Queue(d => d.SetTouch(id, position));

    /// <summary>Lifts finger <paramref name="id"/> (or cancels it) in the next frame.</summary>
    public TestInput Lift(int id, bool canceled = false) => Queue(d => d.EndTouch(id, canceled));

    // ---------------------------------------------------------------- actions

    /// <summary>Presses the button action <paramref name="action"/> from the next frame on, until <see cref="Release(string)"/>.</summary>
    /// <exception cref="KeyNotFoundException">No action has that name.</exception>
    public TestInput Press(string action) => SetSource(action, Vector2.UnitX);

    /// <summary>Releases the action <paramref name="action"/> (sets its simulated value to zero).</summary>
    /// <exception cref="KeyNotFoundException">No action has that name.</exception>
    public TestInput Release(string action) => SetSource(action, Vector2.Zero);

    /// <summary>Presses the action for the next <paramref name="frames"/> frames, then releases it.</summary>
    /// <exception cref="KeyNotFoundException">No action has that name.</exception>
    public TestInput Hold(string action, int frames)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frames, 1);
        var source = SourceFor(action);
        Queue(_ => source.Value = Vector2.UnitX);
        _later.Add((frames, _ => source.Value = Vector2.Zero));
        return this;
    }

    /// <summary>Presses the action for exactly the next frame.</summary>
    public TestInput Tap(string action) => Hold(action, 1);

    /// <summary>Sets an axis action's simulated value (-1..1) from the next frame on.</summary>
    public TestInput SetAxis(string action, float value) => SetSource(action, new Vector2(value, 0));

    /// <summary>Sets a vector action's simulated value (y-down) from the next frame on.</summary>
    public TestInput SetVector(string action, Vector2 value) => SetSource(action, value);

    /// <summary>Releases every key, mouse button, gamepad button and action, and lifts every finger, in the next frame.</summary>
    public TestInput ReleaseAll()
    {
        _later.Clear();
        foreach (var source in _sources.Values)
        {
            var s = source;
            Queue(_ => s.Value = Vector2.Zero);
        }
        return Queue(d =>
        {
            foreach (var key in Enum.GetValues<Key>()) if (d.IsKeyDown(key)) d.SetKey(key, false);
            foreach (var b in Enum.GetValues<MouseButton>()) if (d.IsMouseDown(b)) d.SetMouseButton(b, false);
            for (var pad = 0; pad < d.GamepadCount; pad++)
                foreach (var b in Enum.GetValues<GamepadButton>()) if (d.IsGamepadButtonDown(pad, b)) d.SetGamepadButton(pad, b, false);
            foreach (var t in d.Touches.ToArray()) d.EndTouch(t.Id);
        });
    }

    private TestInput SetSource(string action, Vector2 value)
    {
        var source = SourceFor(action);
        return Queue(_ => source.Value = value);
    }

    private ActionSource SourceFor(string name)
    {
        if (_actions == null)
            throw new InvalidOperationException("There is no InputActions resource (DefaultPlugins.Input was left out).");
        var action = _actions.Get(name);
        if (!_sources.TryGetValue(action, out var source))
        {
            source = new ActionSource();
            action.Bind(source);
            _sources[action] = source;
        }
        return source;
    }

    private TestInput Queue(Action<InputDevices> write)
    {
        _queued.Add(write);
        return this;
    }

    /// <summary>Applies queued changes; runs in Phase.First right after BeginFrame.</summary>
    internal void Apply()
    {
        // Timed releases first count down: one queued for "after N frames" fires at the start of frame N+1.
        for (var i = 0; i < _later.Count; i++)
        {
            var (frames, write) = _later[i];
            if (frames <= 0)
            {
                write(_devices);
                _later.RemoveAt(i--);
            }
        }
        foreach (var write in _queued) write(_devices);
        _queued.Clear();
        for (var i = 0; i < _later.Count; i++)
            _later[i] = (_later[i].Frames - 1, _later[i].Write);
    }

    /// <summary>The value a test set for an action.</summary>
    private sealed class ActionSource : IInputSource
    {
        public Vector2 Value;

        public Vector2 Read(InputDevices devices) => Value;
    }
}
