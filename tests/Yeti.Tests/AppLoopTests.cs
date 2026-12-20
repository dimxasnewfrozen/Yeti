using Microsoft.Extensions.Logging;
using Yeti.Systems;

namespace Yeti.Tests;

public class AppLoopTests
{
    private static App StartedApp(AppConfig? config = null)
    {
        var app = new App(config ?? new AppConfig { FixedHz = 50 });
        app.Startup();
        return app;
    }

    [Fact]
    public void Fixed_steps_follow_accumulated_time()
    {
        var app = StartedApp();          // 50 Hz => 0.02 s per step
        var steps = 0;
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(() => steps++));

        app.Update(0.01);                // not enough for a step
        Assert.Equal(0, steps);
        app.Update(0.015);               // 0.025 accumulated => 1 step, 0.005 left
        Assert.Equal(1, steps);
        app.Update(0.04);                // 0.045 => 2 steps
        Assert.Equal(3, steps);
        Assert.Equal(3, app.Time.FixedTick);
        Assert.Equal(0.25, app.Time.FixedAlpha, 6);
    }

    [Fact]
    public void Slow_frames_are_capped_to_avoid_spiral_of_death()
    {
        var app = StartedApp(new AppConfig { FixedHz = 100, MaxFixedStepsPerFrame = 4, MaxFrameDelta = 1 });
        app.Update(1.0);
        Assert.Equal(4, app.Time.FixedStepsThisFrame);
        Assert.True(app.Time.FixedAlpha < 1);
    }

    [Fact]
    public void Startup_catch_up_is_not_falling_behind()
    {
        var warnings = new FellBehindCounter();
        var app = new App(new AppConfig { FixedHz = 50, ConfigureLogging = b => b.AddProvider(warnings) });
        app.Startup();
        app.Update(0);     // frame 1: a runner's first delta is 0, no fixed steps
        app.Update(0.25);  // frame 2: covers startup and the first render; the first fixed steps run (capped)
        app.Update(0.25);  // frame 3: covers the first fixed steps (physics build); still startup
        Assert.Equal(0, warnings.Count);
        app.Update(0.25);  // frame 4: a real hitch
        Assert.Equal(1, warnings.Count);
    }

    [Fact]
    public void Startup_grace_frames_is_a_setting()
    {
        var warnings = new FellBehindCounter();
        var app = new App(new AppConfig { FixedHz = 50, StartupGraceFrames = 0, ConfigureLogging = b => b.AddProvider(warnings) });
        app.Startup();
        app.Update(0.25);  // frame 1 runs the first fixed steps: always exempt
        Assert.Equal(0, warnings.Count);
        app.Update(0.25);
        Assert.Equal(1, warnings.Count);
    }

    private sealed class FellBehindCounter : ILoggerProvider, ILogger
    {
        public int Count;
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("fell behind", StringComparison.Ordinal)) Count++;
        }
    }

    [Fact]
    public void Phases_run_in_order()
    {
        var app = new App();
        var order = new List<Phase>();
        foreach (var phase in Enum.GetValues<Phase>())
            app.AddSystem(phase, new ActionSystem(() => order.Add(phase)));
        app.Startup();

        app.Update(app.Time.FixedDelta);
        app.Render();

        Assert.Equal(Enum.GetValues<Phase>(), order);
    }

    [Fact]
    public void Fixed_systems_receive_fixed_delta()
    {
        var app = StartedApp();
        var seen = new DeltaProbe();
        app.AddSystem(Phase.FixedUpdate, seen);
        app.Update(0.033);
        Assert.Equal(0.02f, seen.Seen, 5);
    }

    [Fact]
    public void Plugins_are_added_once_per_type()
    {
        var app = new App();
        app.AddPlugin<CountingPlugin>().AddPlugin<CountingPlugin>();
        Assert.Equal(1, app.Resources.Get<Counter>().Value);
        Assert.True(app.HasPlugin<CountingPlugin>());
    }

    [Fact]
    public void Configuration_is_locked_after_startup()
    {
        var app = StartedApp();
        Assert.Throws<InvalidOperationException>(() => app.AddPlugin<CountingPlugin>());
    }

    [Fact]
    public void Headless_runner_runs_until_exit_requested_and_shuts_down()
    {
        var app = new App(new AppConfig { HeadlessTickHz = 1000, FixedHz = 1000 });
        var shutdown = false;
        app.AddSystem(Phase.Update, new ActionSystem(() => { if (app.Time.Frame >= 5) app.RequestExit(); }));
        app.OnShutdown(_ => shutdown = true);

        app.Run();

        Assert.Equal(5, app.Time.Frame);
        Assert.True(shutdown);
        Assert.False(app.IsRunning);
    }

    private sealed class Counter { public int Value; }

    private sealed class CountingPlugin : IPlugin
    {
        public void Build(App app) => app.Resources.GetOrInsert(() => new Counter()).Value++;
    }

    private sealed class DeltaProbe : GameSystem
    {
        public float Seen;
        protected override void OnUpdate() => Seen = Delta;
    }
}
