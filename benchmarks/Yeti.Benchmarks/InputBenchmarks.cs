using BenchmarkDotNet.Attributes;
using Friflo.Engine.ECS;
using Friflo.Engine.ECS.Systems;
using Yeti.Input;

namespace Yeti.Benchmarks;

/// <summary>
/// One <see cref="Phase.PreUpdate"/> evaluating 64 actions with 3 bindings each, a mix of buttons,
/// axes and vectors over keyboard, mouse and gamepad, with two pads connected and some input held.
/// </summary>
[MemoryDiagnoser]
public class InputBenchmarks
{
    private const int ActionCount = 64;

    private App _app = null!;
    private SystemGroup _preUpdate = null!;
    private UpdateTick _tick;

    /// <summary>Defines the actions, sets some device state and runs one frame.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _app = Scenes.CreateApp();
        var actions = _app.Resources.Get<InputActions>();
        var devices = _app.Resources.Get<InputDevices>();

        for (var i = 0; i < ActionCount; i++)
        {
            var key = (Key)((int)Key.A + i % 26);
            var key2 = (Key)((int)Key.A + (i + 7) % 26);
            switch (i % 3)
            {
                case 0:
                    actions.Button($"button{i}")
                        .Bind(key)
                        .Bind(MouseButton.Left)
                        .Bind(GamepadButton.RightFaceDown); // any pad: loops over all 4
                    break;
                case 1:
                    actions.Axis($"axis{i}")
                        .BindKeys(key, key2)
                        .Bind(GamepadAxis.LeftTrigger)
                        .Bind(GamepadAxis.RightX, pad: 1);
                    break;
                default:
                    actions.Vector2($"vector{i}")
                        .BindKeys(left: key, right: key2, up: Key.Up, down: Key.Down)
                        .BindStick(GamepadStick.Left)
                        .BindStick(GamepadStick.Right, pad: 0);
                    break;
            }
        }

        devices.SetGamepadConnected(0, true);
        devices.SetGamepadConnected(1, true);
        devices.SetGamepadAxis(0, GamepadAxis.LeftX, 0.6f);
        devices.SetGamepadAxis(1, GamepadAxis.RightX, -0.4f);
        devices.SetKey(Key.D, true);
        devices.SetKey(Key.Up, true);

        _app.Startup();
        _app.Update(_app.Time.FixedDelta * 0.5);
        _preUpdate = _app.GetPhase(Phase.PreUpdate);
        _tick = new UpdateTick((float)_app.Time.Delta, (float)_app.Time.Elapsed);
    }

    /// <summary>Releases the app.</summary>
    [GlobalCleanup]
    public void Cleanup() => _app.Shutdown();

    /// <summary>Runs the PreUpdate phase once (evaluates all 64 actions).</summary>
    [Benchmark]
    public void PreUpdate() => _preUpdate.Update(_tick);
}
