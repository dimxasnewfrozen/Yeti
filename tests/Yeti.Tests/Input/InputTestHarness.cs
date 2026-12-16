using Yeti.Input;
using Yeti.Systems;

namespace Yeti.Tests.Input;

/// <summary>
/// A started app with a fake backend: writes queued with <see cref="Write"/> are applied in
/// Phase.First after BeginFrame, like a real backend.
/// </summary>
internal sealed class InputTestHarness
{
    private readonly List<Action<InputDevices>> _pending = new();

    public InputTestHarness(double fixedHz = 50)
    {
        App = new App(new AppConfig { FixedHz = fixedHz, MaxFrameDelta = 1 });
        Devices = App.Resources.Get<InputDevices>();
        Actions = App.Resources.Get<InputActions>();
        App.AddSystem(Phase.First, new ActionSystem(() =>
        {
            foreach (var write in _pending) write(Devices);
            _pending.Clear();
        }));
    }

    public App App { get; }
    public InputDevices Devices { get; }
    public InputActions Actions { get; }
    public double FixedDelta => App.Time.FixedDelta;

    public InputTestHarness Start()
    {
        App.Startup();
        return this;
    }

    public InputTestHarness Write(Action<InputDevices> write)
    {
        _pending.Add(write);
        return this;
    }

    /// <summary>Runs a frame long enough for <paramref name="fixedSteps"/> steps (tiny leftover only); 0 runs a zero-length frame.</summary>
    public void Frame(int fixedSteps = 1)
    {
        App.Update(fixedSteps == 0 ? 0 : FixedDelta * fixedSteps + 1e-9);
        Assert.Equal(fixedSteps, App.Time.FixedStepsThisFrame);
    }
}
