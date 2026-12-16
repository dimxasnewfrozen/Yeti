using Friflo.Engine.ECS.Systems;

namespace Yeti.Input;

/// <summary>
/// Adds device-agnostic input: the <see cref="InputDevices"/> and <see cref="InputActions"/> resources
/// and the systems that drive them. <see cref="App"/> adds it automatically, so every app has input;
/// on a headless server nothing writes the devices and every action stays neutral.
/// </summary>
/// <remarks>
/// Because the app adds it in its constructor, its systems run first in their phases:
/// <list type="bullet">
/// <item><see cref="Phase.First"/>: <see cref="InputDevices.BeginFrame"/>. A platform backend added
/// later writes device state after it, still in <see cref="Phase.First"/>.</item>
/// <item><see cref="Phase.PreUpdate"/>: UI capture is applied, then every <see cref="InputAction"/> is
/// evaluated from the devices.</item>
/// <item><see cref="Phase.FixedUpdate"/>: at the start of each step, latched press/release edges
/// become <see cref="InputAction.WasPressedFixed"/>/<see cref="InputAction.WasReleasedFixed"/>.</item>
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
        app.AddSystem(Phase.First, new BeginFrameSystem(devices));
        app.AddSystem(Phase.PreUpdate, new EvaluateActionsSystem(actions, devices));
        app.AddSystem(Phase.FixedUpdate, new LatchFixedSystem(actions));
        app.AddSystem(Phase.Update, new DropPausedEdgesSystem(actions, app.Time));
    }

    private sealed class BeginFrameSystem(InputDevices devices) : BaseSystem
    {
        protected override void OnUpdateGroup() => devices.BeginFrame();
    }

    private sealed class EvaluateActionsSystem(InputActions actions, InputDevices devices) : BaseSystem
    {
        protected override void OnUpdateGroup()
        {
            devices.UpdateCapture();
            actions.Evaluate(devices);
        }
    }

    private sealed class DropPausedEdgesSystem(InputActions actions, Time time) : BaseSystem
    {
        protected override void OnUpdateGroup()
        {
            if (time.PausedThisFrame && time.FixedStepsThisFrame == 0)
                actions.DiscardPendingFixed();
        }
    }

    private sealed class LatchFixedSystem(InputActions actions) : BaseSystem
    {
        protected override void OnUpdateGroup() => actions.LatchFixed();
    }
}
