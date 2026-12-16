using Friflo.Engine.ECS.Systems;
using Yeti.Systems;

namespace Yeti.Tests;

public class TimeScaleTests
{
    private static (App app, Counts counts) Started(double fixedHz = 50)
    {
        var app = new App(new AppConfig { FixedHz = fixedHz, MaxFrameDelta = 1 });
        var counts = new Counts();
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(() => counts.Fixed++));
        app.AddSystem(Phase.Update, new ActionSystem(() => counts.Update++));
        app.Startup();
        return (app, counts);
    }

    [Fact]
    public void Pause_stops_fixed_steps_but_update_still_runs_with_zero_delta()
    {
        var (app, counts) = Started();          // 0.02 s per step
        var probe = new DeltaProbe();
        app.AddSystem(Phase.Update, probe);
        app.Update(0.03);                       // 1 step, 0.01 left
        var alpha = app.Time.FixedAlpha;
        var elapsed = app.Time.Elapsed;

        app.Time.Paused = true;
        for (var i = 0; i < 10; i++) app.Update(0.05);

        Assert.Equal(1, counts.Fixed);
        Assert.Equal(11, counts.Update);
        Assert.Equal(0, app.Time.Delta);
        Assert.Equal(0f, probe.Delta);
        Assert.Equal(0, app.Time.FixedStepsThisFrame);
        Assert.Equal(alpha, app.Time.FixedAlpha);
        Assert.Equal(elapsed, app.Time.Elapsed);
        Assert.Equal(0.05, app.Time.RealDelta, 9);
        Assert.Equal(0.53, app.Time.RealElapsed, 9);

        app.Time.Paused = false;
        app.Update(0.011);                      // resumes from the frozen accumulator: ~0.01 + 0.011
        Assert.Equal(2, counts.Fixed);
    }

    [Fact]
    public void Half_scale_halves_fixed_steps_and_delta()
    {
        var (app, counts) = Started();
        var probe = new DeltaProbe();
        app.AddSystem(Phase.Update, probe);
        app.Time.Scale = 0.5;
        for (var i = 0; i < 10; i++) app.Update(0.02);

        Assert.Equal(5, counts.Fixed);
        Assert.Equal(0.01, app.Time.Delta, 9);
        Assert.Equal(0.01f, probe.Delta, 6);
        Assert.Equal(0.02, app.Time.RealDelta, 9);
        Assert.Equal(0.1, app.Time.Elapsed, 9);
        Assert.Equal(0.2, app.Time.RealElapsed, 9);
    }

    [Fact]
    public void Double_scale_doubles_fixed_steps_and_fixed_systems_still_get_fixed_delta()
    {
        var (app, counts) = Started();
        var fixedProbe = new DeltaProbe();
        app.AddSystem(Phase.FixedUpdate, fixedProbe);
        app.Time.Scale = 2;
        for (var i = 0; i < 10; i++) app.Update(0.02);

        Assert.Equal(20, counts.Fixed);
        Assert.Equal(0.04, app.Time.Delta, 9);
        Assert.Equal(0.02f, fixedProbe.Delta, 6);
    }

    [Fact]
    public void Scale_applies_after_the_real_delta_clamp()
    {
        var app = new App(new AppConfig { FixedHz = 50, MaxFrameDelta = 0.1 });
        app.Startup();
        app.Time.Scale = 2;
        app.Update(5);
        Assert.Equal(0.1, app.Time.RealDelta, 9);
        Assert.Equal(0.2, app.Time.Delta, 9);
    }

    [Fact]
    public void Step_once_runs_exactly_one_fixed_step_while_paused()
    {
        var (app, counts) = Started();
        app.Update(0.03);                       // 1 step
        var alpha = app.Time.FixedAlpha;
        app.Time.Paused = true;

        app.Time.StepOnce();
        Assert.True(app.Time.StepRequested);
        app.Update(0.5);
        Assert.Equal(2, counts.Fixed);
        Assert.Equal(1, app.Time.FixedStepsThisFrame);
        Assert.Equal(2, app.Time.FixedTick);
        Assert.Equal(alpha, app.Time.FixedAlpha);
        Assert.False(app.Time.StepRequested);

        app.Update(0.5);                        // consumed: no more steps
        Assert.Equal(2, counts.Fixed);
    }

    [Fact]
    public void Step_once_while_running_does_not_add_a_step()
    {
        var (app, counts) = Started();
        app.Time.StepOnce();
        app.Update(0.01);                       // not enough for a step
        Assert.Equal(0, counts.Fixed);
        app.Time.Paused = true;
        app.Update(0.01);                       // request was consumed by the previous update
        Assert.Equal(0, counts.Fixed);
    }

    [Fact]
    public void Zero_scale_freezes_simulation()
    {
        var (app, counts) = Started();
        app.Time.Scale = 0;
        for (var i = 0; i < 10; i++) app.Update(0.05);
        Assert.Equal(0, counts.Fixed);
        Assert.Equal(10, counts.Update);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Invalid_scale_throws(double scale)
    {
        var app = new App();
        Assert.Throws<ArgumentOutOfRangeException>(() => app.Time.Scale = scale);
        Assert.Equal(1, app.Time.Scale);
    }

    [Fact]
    public void Negative_and_nan_real_deltas_count_as_zero()
    {
        var (app, counts) = Started();
        app.Update(-1);
        app.Update(double.NaN);
        Assert.Equal(0, app.Time.Elapsed);
        Assert.Equal(0, app.Time.RealElapsed);
        Assert.Equal(0, counts.Fixed);
    }

    [Fact]
    public void Pausing_from_a_fixed_system_stops_the_remaining_steps()
    {
        var (app, counts) = Started();
        var pauseOnce = true;
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
        {
            if (pauseOnce) app.Time.Paused = true;
            pauseOnce = false;
        }));
        app.Update(0.061);                      // 3 steps' worth

        Assert.Equal(1, counts.Fixed);
        Assert.Equal(1, app.Time.FixedStepsThisFrame);
        Assert.InRange(app.Time.FixedAlpha, 0, 1);
        Assert.Equal(1, counts.Update);         // variable phases still finish the frame

        app.Update(0.1);
        Assert.Equal(1, counts.Fixed);

        app.Time.Paused = false;
        app.Update(0);                          // the frozen leftover (2 steps) is kept for after unpausing
        Assert.Equal(3, counts.Fixed);
    }

    [Fact]
    public void Pausing_in_pre_update_skips_this_frames_fixed_steps()
    {
        var (app, counts) = Started();
        app.AddSystem(Phase.PreUpdate, new ActionSystem(() => app.Time.Paused = true));
        app.Update(0.05);
        Assert.Equal(0, counts.Fixed);
        Assert.Equal(1, counts.Update);
    }

    private sealed class Counts { public int Fixed, Update; }

    private sealed class DeltaProbe : BaseSystem
    {
        public float Delta = -1;
        protected override void OnUpdateGroup() => Delta = Tick.deltaTime;
    }
}
