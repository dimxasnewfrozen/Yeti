namespace Yeti.Timing;

/// <summary>
/// Adds the <see cref="Timers"/>, <see cref="Tweens"/> and <see cref="Coroutines"/> resources and the system that ticks
/// them. <see cref="App"/> adds it automatically unless <see cref="AppConfig.DefaultPlugins"/> leaves it out; it is headless and runs on servers.
/// </summary>
/// <remarks>
/// The system runs once per frame in <see cref="Phase.Update"/> at <see cref="Order"/>, ticking timers, then tweens,
/// then coroutines. Scaled items advance by <see cref="Time.Delta"/> and don't advance at all on paused frames;
/// unscaled items advance by <see cref="Time.RealDelta"/>, paused or not. None of this belongs in
/// <see cref="Phase.FixedUpdate"/>: for deterministic, replicated gameplay count fixed ticks instead.
/// </remarks>
public sealed class TimingPlugin : IPlugin
{
    /// <summary>Where the timing system runs in <see cref="Phase.Update"/>: just before default game systems.</summary>
    public const int Order = SystemOrder.Default - 100;

    /// <inheritdoc />
    public void Build(App app)
    {
        var timers = app.Resources.GetOrInsert(() => new Timers(app.CreateLogger<Timers>()));
        var tweens = app.Resources.GetOrInsert(() => new Tweens(app.CreateLogger<Tweens>()));
        var coroutines = app.Resources.GetOrInsert(() => new Coroutines(app.CreateLogger<Coroutines>()));
        app.AddSystem(Phase.Update, new TimingSystem(app.Time, timers, tweens, coroutines), Order);
    }

    /// <summary>Ticks timers, tweens and coroutines, in that order.</summary>
    private sealed class TimingSystem(Time time, Timers timers, Tweens tweens, Coroutines coroutines) : GameSystem
    {
        protected override void OnUpdate()
        {
            var paused = time.PausedThisFrame;
            timers.Tick(time.Delta, time.RealDelta, paused);
            tweens.Tick(time.Delta, time.RealDelta, paused);
            coroutines.Tick(time.Delta, time.RealDelta, paused);
        }
    }
}
