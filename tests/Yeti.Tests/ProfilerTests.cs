using System.Text.Json;
using Yeti.Diagnostics;

namespace Yeti.Tests;

/// <summary>M18 phase B: the frame profiler (per-phase and per-system timings, history, Chrome trace export).</summary>
public class ProfilerTests
{
    private sealed class Busy(int spins) : GameSystem
    {
        public int Runs;

        protected override void OnUpdate()
        {
            Runs++;
            var x = 0.0;
            for (var i = 0; i < spins; i++) x += Math.Sqrt(i);
            if (x < 0) Runs--; // keep the loop
        }
    }

    private sealed class Scoped(FrameProfiler profiler, int marker) : GameSystem
    {
        protected override void OnUpdate()
        {
            using (profiler.Scope(marker))
            {
                var x = 0.0;
                for (var i = 0; i < 2000; i++) x += Math.Sqrt(i);
                if (x < 0) throw new InvalidOperationException();
            }
        }
    }

    private static App NewApp(out Busy update, out Busy fixedStep)
    {
        var app = new App(new AppConfig { FixedHz = 60, DefaultPlugins = DefaultPlugins.None });
        app.AddSystem(Phase.Update, update = new Busy(5000));
        app.AddSystem(Phase.FixedUpdate, fixedStep = new Busy(1000));
        app.Startup();
        return app;
    }

    /// <summary>The fewest bytes one of several windows of <paramref name="run"/> allocated (JIT tiering can add a little once).</summary>
    private static long FewestAllocated(Action run, int windows = 5)
    {
        var fewest = long.MaxValue;
        for (var w = 0; w < windows && fewest != 0; w++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            run();
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return fewest;
    }

    [Fact]
    public void Off_by_default_it_registers_nothing_records_nothing_and_allocates_nothing()
    {
        var app = NewApp(out var update, out _);
        var profiler = app.Profiler;
        Assert.Same(profiler, app.Resources.Get<FrameProfiler>());
        Assert.False(profiler.Enabled);
        for (var i = 0; i < 10; i++) app.Update(1.0 / 60);
        Assert.Equal(0, profiler.MarkerCount);
        Assert.Equal(0, profiler.FrameCount);
        Assert.Equal(-1, update.ProfilerMarker);
        Action frames = () =>
        {
            for (var i = 0; i < 20; i++) app.Update(1.0 / 60);
        };
        Assert.Equal(0, FewestAllocated(frames));
    }

    [Fact]
    public void On_it_times_phases_and_systems_without_allocating()
    {
        var app = NewApp(out var update, out var fixedStep);
        var profiler = app.Profiler;
        profiler.Enabled = true;
        for (var i = 0; i < 5; i++) app.Update(1.0 / 60); // markers register on first use
        var markers = profiler.MarkerCount;
        Action frames = () =>
        {
            for (var i = 0; i < 20; i++) app.Update(1.0 / 60);
        };
        Assert.Equal(0, FewestAllocated(frames));
        Assert.Equal(markers, profiler.MarkerCount);

        var u = update.ProfilerMarker;
        Assert.True(u >= 0);
        Assert.Equal("Busy", profiler.GetName(u));
        Assert.Equal(ProfilerCategory.System, profiler.GetCategory(u));
        Assert.Equal(profiler.GetPhaseMarker(Phase.Update), profiler.GetParent(u));
        Assert.Equal(profiler.GetPhaseMarker(Phase.FixedUpdate), profiler.GetParent(fixedStep.ProfilerMarker));
        var stats = profiler.GetStats(u);
        Assert.True(stats.Average > 0);
        Assert.InRange(stats.Min, 0, stats.Average);
        Assert.True(stats.Max >= stats.Average);
        Assert.True(stats.Frames > 0);
        // A phase covers its systems; the frame covers its phases.
        var phase = profiler.GetStats(profiler.GetPhaseMarker(Phase.Update));
        Assert.True(phase.Average >= stats.Average);
        Assert.True(profiler.GetStats(profiler.FrameMarker).Average >= phase.Average);
    }

    [Fact]
    public void History_is_a_ring_with_min_average_and_max()
    {
        var profiler = new FrameProfiler { HistoryLength = 4 };
        var marker = profiler.Register("gpu", ProfilerCategory.Gpu);
        profiler.Enabled = true;
        profiler.FrameBoundary();
        foreach (var ms in new[] { 1.0, 2.0, 3.0, 4.0, 10.0 })
        {
            profiler.Record(marker, ms);
            profiler.FrameBoundary();
        }
        var stats = profiler.GetStats(marker);
        Assert.Equal(4, stats.Frames); // the oldest (1 ms) was overwritten
        Assert.Equal(10.0, stats.Last, 3);
        Assert.Equal(2.0, stats.Min, 3);
        Assert.Equal(10.0, stats.Max, 3);
        Assert.Equal((2 + 3 + 4 + 10) / 4.0, stats.Average, 3);
        Span<float> history = stackalloc float[8];
        Assert.Equal(4, profiler.CopyHistory(marker, history));
        Assert.Equal(new[] { 2f, 3f, 4f, 10f }, history[..4].ToArray());
        Assert.Equal(marker, profiler.Register("gpu")); // registering again finds it
    }

    [Fact]
    public void A_capture_exports_well_formed_chrome_trace_json()
    {
        var app = NewApp(out _, out _);
        var profiler = app.Profiler;
        var custom = profiler.Register("Game.Pathfinding");
        app.AddSystem(Phase.Update, new Scoped(profiler, custom));
        profiler.StartCapture(frames: 3);
        Assert.True(profiler.Enabled);
        for (var i = 0; i < 6; i++) app.Update(1.0 / 60);
        Assert.False(profiler.IsCapturing);
        Assert.Equal(3, profiler.CapturedFrames);
        Assert.False(profiler.CaptureOverflowed);

        using var stream = new MemoryStream();
        profiler.WriteChromeTrace(stream);
        using var json = JsonDocument.Parse(stream.ToArray());
        var events = json.RootElement.GetProperty("traceEvents");
        var names = new HashSet<string>();
        var frames = 0;
        foreach (var e in events.EnumerateArray())
        {
            var ph = e.GetProperty("ph").GetString();
            if (ph == "M") continue;
            Assert.Equal("X", ph);
            Assert.True(e.GetProperty("ts").GetDouble() >= 0);
            Assert.True(e.GetProperty("dur").GetDouble() >= 0);
            Assert.Equal(1, e.GetProperty("pid").GetInt32());
            var name = e.GetProperty("name").GetString()!;
            names.Add(name);
            if (name == "Frame") frames++;
        }
        Assert.Equal(3, frames);
        Assert.Contains("Update", names);
        Assert.Contains("FixedUpdate", names);
        Assert.Contains("Busy", names);
        Assert.Contains("Scoped", names);
        Assert.Contains("Game.Pathfinding", names);
        Assert.Equal(3, json.RootElement.GetProperty("otherData").GetProperty("frames").GetInt32());
    }

    [Fact]
    public void A_full_capture_buffer_drops_events_and_says_so()
    {
        var app = NewApp(out _, out _);
        app.Profiler.StartCapture(frames: 5, maxEvents: 4);
        for (var i = 0; i < 8; i++) app.Update(1.0 / 60);
        Assert.Equal(4, app.Profiler.CapturedEvents);
        Assert.True(app.Profiler.CaptureOverflowed);
    }

    [Fact]
    public void An_End_whose_Begin_was_dropped_past_the_depth_limit_doesnt_close_an_outer_scope()
    {
        var profiler = new FrameProfiler { Enabled = true };
        var filler = profiler.Register("filler");
        var a = profiler.Register("a");
        profiler.FrameBoundary();
        for (var i = 0; i < 63; i++) profiler.Begin(filler);
        profiler.Begin(a);   // the 64th scope: the last that fits
        profiler.Begin(a);   // past the limit: dropped
        profiler.End(a);     // ends the dropped one, not the outer "a"
        var x = 0.0;
        for (var i = 0; i < 400_000; i++) x += Math.Sqrt(i);
        Assert.True(x > 0);
        profiler.End(a);     // the real end: still open until here, so "a" covers the work
        for (var i = 0; i < 63; i++) profiler.End(filler);
        profiler.FrameBoundary();

        // Each filler scope covers the work once (63 of them sum into "filler"); "a" must cover it too.
        var perFiller = profiler.GetStats(filler).Last / 63;
        Assert.True(perFiller > 0);
        Assert.True(profiler.GetStats(a).Last >= perFiller * 0.5, $"a: {profiler.GetStats(a).Last} ms, one filler scope: {perFiller} ms");

        // Balanced again: a new scope after the frame times normally.
        profiler.Begin(a);
        for (var i = 0; i < 100_000; i++) x += Math.Sqrt(i);
        profiler.End(a);
        profiler.FrameBoundary();
        Assert.True(profiler.GetStats(a).Last > 0);
    }
}
