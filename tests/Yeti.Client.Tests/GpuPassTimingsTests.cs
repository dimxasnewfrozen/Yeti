using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>M23b B6 (D-077 D9): the graph's pass timings over a window of frames, and the A/B probe's GPU-time mode, with fake timings.</summary>
public class GpuPassTimingsTests
{
    private static readonly string[] Fog = ["fog *"];

    [Fact]
    public void Patterns_match_a_name_or_a_prefix()
    {
        Assert.True(GpuPassTimings.Matches("fog scatter", "fog *"));
        Assert.True(GpuPassTimings.Matches("camera", "camera"));
        Assert.False(GpuPassTimings.Matches("camera 2", "camera"));
        Assert.False(GpuPassTimings.Matches("foliage place", "fog *"));
        Assert.True(GpuPassTimings.Matches("ambient occlusion blur", "ambient occlusion*"));
    }

    [Fact]
    public void Sums_the_named_passes_and_takes_the_median_over_the_window()
    {
        var timings = new GpuPassTimings(windowFrames: 3);
        Assert.True(double.IsNaN(timings.FrameMilliseconds));
        Assert.True(double.IsNaN(timings.Last(Fog)));
        timings.Record([("camera", 10.0), ("fog inject", 0.05), ("fog scatter", 0.06), ("fog integrate", 0.03)]);
        timings.Record([("camera", 11.0), ("fog inject", 0.05), ("fog scatter", 0.09), ("fog integrate", 0.03)]);
        timings.Record([("camera", 12.0), ("fog inject", 0.05), ("fog scatter", 0.06), ("fog integrate", 0.03), ("camera", 1.0)]);
        Assert.Equal(3, timings.Frames);
        Assert.Equal(0.14, timings.Last(Fog), 9);
        Assert.Equal(0.14, timings.Median(Fog), 9); // 0.14, 0.17, 0.14
        Assert.Equal(11.0, timings.Median("camera"), 9); // 10, 11, 13: a pass that runs twice is summed
        Assert.Equal(11.17, timings.FrameMilliseconds, 9); // totals 10.14, 11.17, 13.14
        Assert.True(double.IsNaN(timings.Median("ssr *")));

        // The window rolls: three frames without fog leave it unmeasured.
        for (var i = 0; i < 3; i++) timings.Record([("camera", 10.0)]);
        Assert.True(double.IsNaN(timings.Median(Fog)));
        Assert.Equal(10.0, timings.FrameMilliseconds, 9);
        // A frame without the passes counts as 0 while others in the window ran them.
        timings.Record([("camera", 10.0), ("fog scatter", 0.3)]);
        Assert.Equal(0.0, timings.Median(Fog), 9);
        timings.Clear();
        Assert.True(double.IsNaN(timings.FrameMilliseconds));
    }

    [Fact]
    public void Grows_past_its_initial_pass_count()
    {
        var timings = new GpuPassTimings(windowFrames: 1);
        var passes = Enumerable.Range(0, 200).Select(i => ($"pass {i}", 0.01)).ToArray();
        timings.Record(passes);
        Assert.Equal(2.0, timings.Median("pass *"), 9);
    }

    private static FrameTimeProbeSettings Small() => new() { SettleFrames = 3, WindowFrames = 5, DiscardFrames = 3, Pairs = 4 };

    /// <summary>
    /// Runs <paramref name="probe"/> through <paramref name="probes"/>: each frame the GPU completes the frame recorded
    /// two frames earlier (frames in flight), whose passes depend on whether the feature was on then.
    /// </summary>
    private static void Run(FrameTimeProbes probes, GpuPassTimings timings, FrameTimeProbe probe, Func<bool> isOn,
        Func<bool, (string, double)[]> passes, Func<bool, double> frameTime)
    {
        var history = new Queue<bool>([isOn(), isOn()]);
        probes.Start(probe);
        for (var frame = 0; frame < 10_000 && probe.Running; frame++)
        {
            var completed = history.Dequeue();
            if (timings.Supported) timings.Record(passes(completed));
            probes.Step(frameTime(completed));
            history.Enqueue(isOn());
        }
    }

    [Fact]
    public void The_probe_sums_its_passes_on_and_off_and_labels_the_result_GPU_time()
    {
        var timings = new GpuPassTimings { Supported = true };
        var probes = new FrameTimeProbes(null, timings);
        var on = true;
        var probe = new FrameTimeProbe("fog", () => on, v => on = v, Small()) { Passes = Fog };
        Assert.Equal(FrameTimeProbeMode.GpuTime, probes.ModeFor(probe));
        // The fog's passes cost 0.13 ms; the camera (not named) and the frame time vary wildly and must not matter.
        var noise = 0;
        Run(probes, timings, probe, () => on,
            fog => fog ? [("camera", 10.0 + noise++ % 7), ("fog inject", 0.05), ("fog scatter", 0.06), ("fog integrate", 0.02)] : [("camera", 9.0 + noise++ % 5)],
            _ => 16.0 + noise % 3);
        Assert.Equal(FrameTimeProbeStage.Done, probe.Stage);
        var result = probe.Result!.Value;
        Assert.Equal(FrameTimeProbeMode.GpuTime, result.Mode);
        Assert.Equal(0.13, result.DeltaMilliseconds, 9);
        Assert.Equal((0.13, 0.0), (result.OnMilliseconds, result.OffMilliseconds), new ToleranceComparer());
        Assert.Equal("GPU time", result.Label);
        Assert.StartsWith("fog: GPU time +0.13 ms", result.ToString(), StringComparison.Ordinal);
        Assert.True(on);
    }

    [Fact]
    public void A_feature_that_replaces_a_fallback_measures_against_it()
    {
        // RT occlusion (0.12 ms + the shared blur) replaces GTAO (0.05 ms + the blur): the delta is RT minus GTAO.
        var timings = new GpuPassTimings { Supported = true };
        var probes = new FrameTimeProbes(null, timings);
        var on = false;
        var probe = new FrameTimeProbe("rt-ao", () => on, v => on = v, Small()) { Passes = ["ray tracing: ambient occlusion", "ambient occlusion*"] };
        Run(probes, timings, probe, () => on,
            rt => rt ? [("ray tracing: ambient occlusion", 0.12), ("ambient occlusion blur", 0.05)] : [("ambient occlusion", 0.05), ("ambient occlusion blur", 0.05)],
            _ => 16.0);
        Assert.Equal(0.07, probe.Result!.Value.DeltaMilliseconds, 9);
        Assert.False(on);
    }

    [Fact]
    public void Without_pass_timings_the_probe_falls_back_to_the_frame_time_delta()
    {
        foreach (var (supported, passes, prefer) in new[] { (false, Fog, true), (true, Array.Empty<string>(), true), (true, Fog, false) })
        {
            var timings = new GpuPassTimings { Supported = supported };
            var probes = new FrameTimeProbes(null, timings);
            var on = true;
            var settings = Small();
            settings.PreferGpuTime = prefer;
            var probe = new FrameTimeProbe("fog", () => on, v => on = v, settings) { Passes = passes };
            Assert.Equal(FrameTimeProbeMode.FrameTime, probes.ModeFor(probe));
            Run(probes, timings, probe, () => on, fog => fog ? [("fog scatter", 0.5)] : [], fog => fog ? 7.0 : 5.0);
            var result = probe.Result!.Value;
            Assert.Equal(FrameTimeProbeMode.FrameTime, result.Mode);
            Assert.Equal(2.0, result.DeltaMilliseconds, 9);
            Assert.Equal("frame time delta", result.Label);
            Assert.Contains("frame time delta +2.00 ms", result.ToString(), StringComparison.Ordinal);
        }
        // No GpuPassTimings at all (a headless app): the frame time delta.
        var none = new FrameTimeProbes(null);
        Assert.Equal(FrameTimeProbeMode.FrameTime, none.ModeFor(new FrameTimeProbe("fog", () => true, _ => { }) { Passes = Fog }));
    }

    [Fact]
    public void The_GPU_mode_steps_once_per_completed_frame()
    {
        var timings = new GpuPassTimings { Supported = true };
        var probes = new FrameTimeProbes(null, timings);
        var probe = new FrameTimeProbe("fog", () => true, _ => { }, new FrameTimeProbeSettings { SettleFrames = 4 }) { Passes = Fog };
        probes.Start(probe);
        for (var i = 0; i < 10; i++) probes.Step(16); // no frame completed: nothing advances
        Assert.Equal(0f, probe.Progress);
        timings.Record([("fog scatter", 0.1)]);
        probes.Step(16);
        probes.Step(16); // the same completed frame again
        Assert.Equal(1f / probe.Settings.TotalFrames, probe.Progress, 6);
        probes.Cancel();
    }

    [Fact]
    public void GPU_mode_needs_passes()
    {
        var probe = new FrameTimeProbe("x", () => true, _ => { });
        Assert.Throws<ArgumentException>(() => probe.Start(FrameTimeProbeMode.GpuTime));
    }

    private sealed class ToleranceComparer : IEqualityComparer<(double, double)>
    {
        public bool Equals((double, double) a, (double, double) b) => Math.Abs(a.Item1 - b.Item1) < 1e-9 && Math.Abs(a.Item2 - b.Item2) < 1e-9;
        public int GetHashCode((double, double) obj) => 0;
    }
}
