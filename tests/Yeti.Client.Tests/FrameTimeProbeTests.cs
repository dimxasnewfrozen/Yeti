using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>M22 S9 (D-076 D4): the A/B frame-time probe, driven by an injected clock (frame times passed in), no GPU.</summary>
public class FrameTimeProbeTests
{
    private static FrameTimeProbeSettings Small(int settle = 3, int window = 5, int discard = 2, int pairs = 4) =>
        new() { SettleFrames = settle, WindowFrames = window, DiscardFrames = discard, Pairs = pairs };

    /// <summary>A feature flag with a log of every switch the probe makes.</summary>
    private sealed class Feature(bool on)
    {
        public bool On = on;
        public readonly List<bool> Switches = [];
        public FrameTimeProbe Probe(FrameTimeProbeSettings settings) => new("feature", () => On, v => { On = v; Switches.Add(v); }, settings);
    }

    /// <summary>Runs the probe to the end with a clock that gives each frame <paramref name="cost"/>(feature on).</summary>
    private static int Run(FrameTimeProbe probe, Feature feature, Func<bool, int, double> cost)
    {
        var frames = 0;
        // A frame's time is passed at the start of the next frame, so it reflects the state set one step earlier.
        var renderedWith = feature.On;
        while (probe.Running && frames < 100_000)
        {
            probe.Step(cost(renderedWith, frames));
            renderedWith = feature.On;
            frames++;
        }
        return frames;
    }

    [Fact]
    public void Windows_alternate_off_on_then_on_off()
    {
        Assert.Equal([false, true, true, false, false, true, true, false], Enumerable.Range(0, 8).Select(FrameTimeProbe.IsOnWindow));
    }

    [Fact]
    public void Settles_first_without_touching_the_feature()
    {
        var feature = new Feature(on: true);
        var probe = feature.Probe(Small(settle: 10));
        probe.Start();
        for (var i = 0; i < 9; i++) probe.Step(5);
        Assert.Equal(FrameTimeProbeStage.Settling, probe.Stage);
        Assert.Empty(feature.Switches);
        probe.Step(5);
        Assert.Equal(FrameTimeProbeStage.Measuring, probe.Stage);
        Assert.Equal([false], feature.Switches); // the first window is off
    }

    [Fact]
    public void Switches_once_per_window_and_restores_the_original_state()
    {
        var feature = new Feature(on: true);
        var settings = Small();
        var probe = feature.Probe(settings);
        probe.Start();
        var frames = Run(probe, feature, (_, _) => 4.0);
        Assert.Equal(FrameTimeProbeStage.Done, probe.Stage);
        Assert.Equal(settings.TotalFrames, frames);
        // 8 windows, then the restore.
        Assert.Equal([false, true, true, false, false, true, true, false, true], feature.Switches);
        Assert.True(feature.On);
        Assert.Equal(1f, probe.Progress);
    }

    [Fact]
    public void Reports_the_median_delta_of_a_feature_that_costs_time()
    {
        var feature = new Feature(on: false);
        var probe = feature.Probe(Small(window: 9, discard: 2, pairs: 5));
        probe.Start();
        // 10 ms off, 12.5 ms on, with a little deterministic jitter and an outlier every 7th frame.
        Run(probe, feature, (on, i) => (on ? 12.5 : 10.0) + (i % 3) * 0.1 + (i % 7 == 0 ? 30 : 0));
        var result = Assert.NotNull(probe.Result);
        Assert.InRange(result.DeltaMilliseconds, 2.3, 2.7);
        Assert.InRange(result.SpreadMilliseconds, 0, 0.2);
        Assert.InRange(result.OnMilliseconds, 12.5, 12.7);
        Assert.InRange(result.OffMilliseconds, 10.0, 10.2);
        Assert.Equal(5, result.Pairs);
        Assert.False(feature.On);
        Assert.Contains("frame time delta +2.", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Drops_the_frames_right_after_a_switch()
    {
        // The switch frame is very slow (a pipeline build): with enough discarded frames it never reaches a window.
        var feature = new Feature(on: false);
        var probe = feature.Probe(Small(window: 4, discard: 2, pairs: 2));
        var last = false;
        probe.Start();
        var renderedWith = feature.On;
        while (probe.Running)
        {
            var spike = renderedWith != last;
            last = renderedWith;
            probe.Step(spike ? 500 : renderedWith ? 3 : 2);
            renderedWith = feature.On;
        }
        var result = Assert.NotNull(probe.Result);
        Assert.Equal(1.0, result.DeltaMilliseconds, 6);
        Assert.Equal(0.0, result.SpreadMilliseconds, 6);
    }

    [Fact]
    public void A_drifting_clock_cancels_out_over_the_alternating_pairs()
    {
        // A steady slowdown (thermal throttling) and a feature that costs nothing: the delta stays near 0.
        var feature = new Feature(on: true);
        var probe = feature.Probe(Small(settle: 0, window: 10, discard: 0, pairs: 4));
        probe.Start();
        Run(probe, feature, (_, i) => 5.0 + i * 0.01);
        var result = Assert.NotNull(probe.Result);
        Assert.InRange(result.DeltaMilliseconds, -0.11, 0.11);
    }

    [Fact]
    public void Cancel_restores_the_feature()
    {
        var feature = new Feature(on: true);
        var probe = feature.Probe(Small(settle: 0));
        probe.Start();
        probe.Step(1);
        Assert.False(feature.On); // the first window is off
        probe.Cancel();
        Assert.True(feature.On);
        Assert.Equal(FrameTimeProbeStage.Cancelled, probe.Stage);
        Assert.Null(probe.Result);
        probe.Step(1); // ignored
        Assert.True(feature.On);
    }

    [Fact]
    public void Cancelling_the_probe_directly_restores_vsync_and_the_frame_cap_on_the_next_step()
    {
        var window = new Window("probe", 64, 64) { VSync = true, TargetFps = 144 };
        var probes = new FrameTimeProbes(window);
        var feature = new Feature(on: true);
        var probe = feature.Probe(Small(settle: 0));
        probes.Start(probe);
        probes.Step(1);
        Assert.False(window.VSync);
        Assert.Equal(0, window.TargetFps);
        probe.Cancel(); // on the probe, not the runner
        probes.Step(1);
        Assert.True(window.VSync);
        Assert.Equal(144, window.TargetFps);
        Assert.True(feature.On);
        // A later step changes nothing again (the window's own settings since then stay).
        window.TargetFps = 30;
        probes.Step(1);
        Assert.Equal(30, window.TargetFps);
    }

    [Fact]
    public void Raising_pairs_mid_run_takes_effect_at_the_next_start()
    {
        var feature = new Feature(on: false);
        var settings = Small(settle: 1, window: 3, discard: 1, pairs: 2);
        var probe = feature.Probe(settings);
        probe.Start();
        probe.Step(1);
        settings.Pairs = 10; // mid-run: the buffers were sized for 2
        settings.WindowFrames = 50;
        settings.DiscardFrames = 20;
        var frames = Run(probe, feature, (on, _) => on ? 3 : 2);
        var result = Assert.NotNull(probe.Result);
        Assert.Equal(2, result.Pairs);
        Assert.Equal(3, result.WindowFrames);
        Assert.Equal(1.0, result.DeltaMilliseconds, 6);
        Assert.Equal(2 * 2 * (1 + 3), frames); // the run kept its own lengths (after the one settle frame)
        Assert.Equal(1f, probe.Progress);
    }

    [Fact]
    public void Restarting_keeps_the_state_from_before_the_first_start()
    {
        var feature = new Feature(on: true);
        var probe = feature.Probe(Small(settle: 0));
        probe.Start();
        Assert.False(feature.On);
        probe.Start(); // restores first, then remembers "on" again
        Run(probe, feature, (_, _) => 1);
        Assert.True(feature.On);
    }

    [Fact]
    public void Median_of_odd_and_even_counts()
    {
        Assert.Equal(3, FrameTimeProbe.Median([5, 1, 3]));
        Assert.Equal(2.5, FrameTimeProbe.Median([4, 1, 3, 2]));
    }

    [Fact]
    public void Settings_reject_bad_values()
    {
        var settings = new FrameTimeProbeSettings();
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.WindowFrames = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.Pairs = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.SettleFrames = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.DiscardFrames = -1);
        Assert.Equal(120 + 2 * 6 * (8 + 60), settings.TotalFrames);
    }

    [Fact]
    public void The_plugin_steps_the_running_probe_from_the_frame_clock()
    {
        var app = new App(new AppConfig { Name = "probe" });
        app.AddPlugin(new FrameTimeProbePlugin());
        app.Startup();
        var probes = app.Resources.Get<FrameTimeProbes>();
        var feature = new Feature(on: true);
        var probe = feature.Probe(Small(settle: 0, window: 2, discard: 0, pairs: 1));
        probes.Start(probe);
        Assert.True(probes.Running);
        for (var i = 0; i < 4; i++) app.Update(0.004);
        Assert.False(probes.Running);
        Assert.Equal(FrameTimeProbeStage.Done, probe.Stage);
        Assert.Equal(4.0, probe.Result!.Value.OffMilliseconds, 6);
        Assert.True(feature.On);
        app.Shutdown();
    }
}
