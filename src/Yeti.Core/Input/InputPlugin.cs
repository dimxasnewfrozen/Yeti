namespace Yeti.Input;

/// <summary>
/// Adds device-agnostic input: the <see cref="InputDevices"/>, <see cref="InputActions"/>, <see cref="InputRebinder"/>
/// and <see cref="InputNames"/> resources
/// and the systems that drive them. <see cref="App"/> adds it automatically (unless <see cref="AppConfig.DefaultPlugins"/> leaves it out), so every app has input;
/// on a headless server nothing writes the devices and every action stays neutral.
/// </summary>
/// <remarks>
/// Because the app adds it in its constructor, its systems run first in their phases:
/// <list type="bullet">
/// <item><see cref="Phase.First"/>: <see cref="InputDevices.BeginFrame"/>. A platform backend added
/// later writes device state after it, still in <see cref="Phase.First"/>.</item>
/// <item><see cref="Phase.PreUpdate"/>: UI capture is applied, then every <see cref="InputAction"/> is
/// evaluated from the devices.</item>
/// <item><see cref="Phase.First"/> (engine order + 100): the <see cref="InputRebinder"/> listens and, while it does,
/// captures every device; it gives the capture back in <see cref="Phase.PreUpdate"/> after the evaluation.</item>
/// <item><see cref="Phase.FixedUpdate"/>: at the start of each step, latched press/release edges
/// become <see cref="InputAction.WasPressedFixed"/>/<see cref="InputAction.WasReleasedFixed"/>.</item>
/// <item>At startup: the project's input file (<see cref="InputMap"/>, <see cref="AppConfig.InputMap"/>) is applied, if there is one.</item>
/// <item><see cref="Phase.Update"/>: on a frame that counted as paused (at its start or mid-frame) and ran
/// no fixed step, pending fixed edges are discarded, so input given while paused (e.g. in a pause menu,
/// including the press that unpauses it) never reaches FixedUpdate.</item>
/// </list>
/// </remarks>
public sealed class InputPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var devices = app.Resources.GetOrInsert(() => new InputDevices());
        var actions = app.Resources.GetOrInsert(() => new InputActions());
        var rebinder = app.Resources.GetOrInsert(() => new InputRebinder(devices, actions));
        app.Resources.GetOrInsert(() => new InputNames(devices, app.Resources));
        app.AddSystem(Phase.First, new BeginFrameSystem(devices), SystemOrder.Engine);
        // After the backend's poll (Engine order) and before the UI's capture (Late).
        app.AddSystem(Phase.First, new RebindListenSystem(rebinder), SystemOrder.Engine + 100);
        app.AddSystem(Phase.PreUpdate, new EvaluateActionsSystem(actions, devices), SystemOrder.Engine);
        app.AddSystem(Phase.PreUpdate, new RebindReleaseSystem(rebinder), SystemOrder.Engine + 1);
        app.AddSystem(Phase.FixedUpdate, new LatchFixedSystem(actions), SystemOrder.Engine);
        app.AddSystem(Phase.Update, new DropPausedEdgesSystem(actions, app.Time), SystemOrder.Engine);
        if (string.IsNullOrEmpty(app.Config.InputMap)) return;
        // The first startup callback: what the game and its plugins do at startup finds the file's actions.
        var map = new InputMapSystem(actions, app.Config.InputMap);
        app.AddSystem(Phase.PreUpdate, map, SystemOrder.Engine - 1);
        app.OnStartup(_ => map.Load());
    }

    /// <summary>Reads the devices at the start of the frame.</summary>
    private sealed class BeginFrameSystem(InputDevices devices) : GameSystem
    {
        protected override void OnUpdate() => devices.BeginFrame();
    }

    /// <summary>Listens for the key an open rebind waits for.</summary>
    private sealed class RebindListenSystem(InputRebinder rebinder) : GameSystem
    {
        protected override void OnUpdate() => rebinder.Listen();
    }

    /// <summary>Gives the devices back the capture a finished rebind held, after the actions were evaluated.</summary>
    private sealed class RebindReleaseSystem(InputRebinder rebinder) : GameSystem
    {
        protected override void OnUpdate() => rebinder.Release();
    }

    /// <summary>Evaluates the actions from this frame's devices.</summary>
    private sealed class EvaluateActionsSystem(InputActions actions, InputDevices devices) : GameSystem
    {
        protected override void OnUpdate()
        {
            devices.UpdateCapture();
            actions.Evaluate(devices);
        }
    }

    /// <summary>Drops presses made while paused, so they don't act in the first fixed step after it.</summary>
    private sealed class DropPausedEdgesSystem(InputActions actions, Time time) : GameSystem
    {
        protected override void OnUpdate()
        {
            if (time.PausedThisFrame && time.FixedStepsThisFrame == 0)
                actions.DiscardPendingFixed();
        }
    }

    /// <summary>Hands the frame's presses and releases to exactly one fixed step.</summary>
    private sealed class LatchFixedSystem(InputActions actions) : GameSystem
    {
        protected override void OnUpdate() => actions.LatchFixed();
    }
}
