using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Systems;

namespace Yeti.Graphics;

/// <summary>
/// The GPU time of each render-graph pass over the last frames, a resource that
/// <see cref="GpuPassTimingsPlugin"/> adds and fills. On the native Vulkan backend's full tier every graph pass is timed
/// with two timestamps, read the frame after it finished with no wait; this keeps the last
/// <see cref="WindowFrames"/> completed frames' pass times, so a panel, a profiler or <see cref="FrameTimeProbe"/>'s GPU
/// mode can ask what a group of passes costs. Elsewhere (SDL3 has no timestamps; OpenGL's six are the profiler's)
/// <see cref="Supported"/> is false and nothing is recorded.
/// </summary>
/// <remarks>
/// <para><b>Pass names.</b> Passes are named by the engine systems that record them: <c>camera</c> (a camera's scene
/// pass, with the lit draws, the grass and the particles' draw), <c>shadow atlas</c>, <c>light clusters</c>,
/// <c>fog inject</c>/<c>fog scatter</c>/<c>fog integrate</c>, <c>ambient occlusion</c> (with <c>... blur</c> and
/// <c>... history</c>), <c>ssr hi-z N</c> and <c>ssr trace</c>, <c>temporal anti-aliasing</c>, <c>bloom</c>,
/// <c>depth of field</c>, <c>exposure histogram</c>/<c>exposure adapt</c>, <c>post composite</c>, <c>particles ...</c>,
/// <c>foliage ...</c>, <c>meshlet ...</c>, <c>ray tracing: ...</c> and <c>variable rate shading: rate image</c>.
/// <c>YETI_DEBUG_GPU_PASSES=N</c> logs every name a scene uses with its median time.</para>
/// <para><b>Patterns.</b> The queries take pass names; one ending in <c>*</c> matches every pass whose name starts with
/// the text before it (<c>"fog *"</c> is the three fog passes). Passes that run several times in a frame (one per
/// camera, say) are summed.</para>
/// <para>Nothing is allocated per frame once the buffers have grown to the scene's pass count.</para>
/// </remarks>
public sealed class GpuPassTimings
{
    /// <summary>The default <see cref="WindowFrames"/>: 31 frames, half a second at 60 frames per second.</summary>
    public const int DefaultWindowFrames = 31;

    private readonly Frame[] _frames;
    private readonly double[] _scratch;
    private int _next, _count;

    /// <summary>One frame's passes with their GPU times.</summary>
    private sealed class Frame
    {
        public string[] Names = new string[64];
        public double[] Milliseconds = new double[64];
        public int Count;
        public double Total;
    }

    /// <summary>Timings kept over <paramref name="windowFrames"/> completed frames.</summary>
    /// <param name="windowFrames">The frames the medians cover (at least 1; default <see cref="DefaultWindowFrames"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="windowFrames"/> is below 1.</exception>
    public GpuPassTimings(int windowFrames = DefaultWindowFrames)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(windowFrames, 1);
        WindowFrames = windowFrames;
        _frames = new Frame[windowFrames];
        for (var i = 0; i < windowFrames; i++) _frames[i] = new Frame();
        _scratch = new double[windowFrames];
    }

    /// <summary>The completed frames the medians cover.</summary>
    public int WindowFrames { get; }

    /// <summary>
    /// Whether the device times graph passes (the native full tier with timestamps). False on SDL3, OpenGL and without a
    /// GPU; then every query returns NaN and <see cref="FrameTimeProbe"/> measures the frame time delta instead.
    /// </summary>
    public bool Supported { get; internal set; }

    /// <summary>Completed frames recorded so far; it grows by one for each frame whose timings were read.</summary>
    public long Frames { get; private set; }

    /// <summary>
    /// The median over the window of each frame's total: the sum of every timed pass, the "GPU frame" (idle gaps between
    /// passes not included). NaN before the first frame.
    /// </summary>
    public double FrameMilliseconds
    {
        get
        {
            if (_count == 0) return double.NaN;
            for (var i = 0; i < _count; i++) _scratch[i] = _frames[i].Total;
            return Median(_scratch.AsSpan(0, _count));
        }
    }

    /// <summary>
    /// The median over the window of the summed GPU time of the passes <paramref name="passes"/> names (see the remarks
    /// for patterns), in milliseconds; a frame in which none of them ran counts as 0. NaN when none of them ran in any
    /// frame of the window.
    /// </summary>
    public double Median(ReadOnlySpan<string> passes)
    {
        var matched = false;
        for (var i = 0; i < _count; i++)
        {
            _scratch[i] = Sum(_frames[i], passes, out var any);
            matched |= any;
        }
        return matched ? Median(_scratch.AsSpan(0, _count)) : double.NaN;
    }

    /// <summary>The median over the window of one pass (or pattern); NaN when it didn't run.</summary>
    public double Median(string pass) => Median(new ReadOnlySpan<string>(in pass));

    /// <summary>
    /// The summed GPU time of the passes <paramref name="passes"/> names in the most recent completed frame, in
    /// milliseconds; NaN when none of them ran in it (or before the first frame).
    /// </summary>
    public double Last(ReadOnlySpan<string> passes)
    {
        if (_count == 0) return double.NaN;
        var sum = Sum(_frames[(_next + WindowFrames - 1) % WindowFrames], passes, out var any);
        return any ? sum : double.NaN;
    }

    /// <summary>Whether pass <paramref name="pass"/> matches <paramref name="pattern"/>: equal, or, for a pattern ending in <c>*</c>, starting with the text before it.</summary>
    public static bool Matches(string pass, string pattern)
    {
        ArgumentNullException.ThrowIfNull(pass);
        ArgumentNullException.ThrowIfNull(pattern);
        return pattern.EndsWith('*')
            ? pass.AsSpan().StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.Ordinal)
            : string.Equals(pass, pattern, StringComparison.Ordinal);
    }

    /// <summary>Forgets every recorded frame (after a resolution or scene change, say).</summary>
    public void Clear()
    {
        _next = _count = 0;
        foreach (var f in _frames) (f.Count, f.Total) = (0, 0);
    }

    /// <summary>
    /// Records one completed frame's pass times (pass name, milliseconds) in pass order: what
    /// <see cref="GpuPassTimingsPlugin"/>'s system does each frame from the render graph. Public so a game can feed its
    /// own timings, and tests made-up ones.
    /// </summary>
    public void Record(ReadOnlySpan<(string Pass, double Milliseconds)> passes)
    {
        var f = _frames[_next];
        if (f.Names.Length < passes.Length)
        {
            var size = Math.Max(passes.Length, f.Names.Length * 2);
            f.Names = new string[size];
            f.Milliseconds = new double[size];
        }
        var total = 0.0;
        for (var i = 0; i < passes.Length; i++)
        {
            (f.Names[i], f.Milliseconds[i]) = passes[i];
            total += passes[i].Milliseconds;
        }
        (f.Count, f.Total) = (passes.Length, total);
        _next = (_next + 1) % WindowFrames;
        _count = Math.Min(_count + 1, WindowFrames);
        Frames++;
    }

    private static double Sum(Frame f, ReadOnlySpan<string> passes, out bool any)
    {
        var sum = 0.0;
        any = false;
        for (var i = 0; i < f.Count; i++)
            foreach (var p in passes)
                if (Matches(f.Names[i], p))
                {
                    sum += f.Milliseconds[i];
                    any = true;
                    break;
                }
        return sum;
    }

    private static double Median(Span<double> values)
    {
        values.Sort();
        var n = values.Length;
        return n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) * 0.5;
    }
}

/// <summary>
/// Adds <see cref="GpuPassTimings"/> and the system that fills it in <see cref="Phase.First"/> from the render graph's
/// pass timestamps (the native full tier; elsewhere it stays unsupported and empty). Optional: a game that shows no GPU
/// times leaves it out; <see cref="FrameTimeProbePlugin"/> adds it for the probe's GPU mode. Add it after the client
/// plugin. Insert your own <see cref="GpuPassTimings"/> first to change <see cref="GpuPassTimings.WindowFrames"/>.
/// </summary>
public sealed class GpuPassTimingsPlugin : IPlugin
{
    /// <inheritdoc/>
    public void Build(App app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var timings = app.Resources.GetOrInsert(() => new GpuPassTimings());
        app.AddSystem(Phase.First, new ActionSystem(new Collector(timings).Collect), SystemOrder.Engine + 5);
    }

    /// <summary>Reads the latest completed frame's pass times, once per frame the device completes.</summary>
    private sealed class Collector(GpuPassTimings timings)
    {
        private readonly List<(string Pass, double Milliseconds)> _frame = new(256);
        private long _last = long.MinValue;

        public void Collect()
        {
            if (GpuInterop.Recorder is not { } recorder)
            {
                timings.Supported = false;
                return;
            }
            var device = recorder.Device;
            timings.Supported = device.Caps2.IsFull && device.Caps2.Has(GpuFeatures2.Timestamps);
            if (!timings.Supported) return;
            var stamps = device.CompletedTimestamps;
            if (stamps.IsEmpty || stamps[0].Frame == _last) return;
            _frame.Clear();
            if (!recorder.Graph.ReadTimings(stamps, _frame)) return;
            _last = stamps[0].Frame;
            timings.Record(CollectionsMarshal.AsSpan(_frame));
        }
    }
}
