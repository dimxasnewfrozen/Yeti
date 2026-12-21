using Yeti.Backend;
using Yeti.Diagnostics;

namespace Yeti.Graphics;

/// <summary>The render passes the profiler times.</summary>
internal enum RenderPassTiming
{
    Shadows,
    Scene,
    Post,
}

/// <summary>
/// Times the client's render passes for the <see cref="FrameProfiler"/>: CPU time always (while profiling), and GPU time
/// through the device's timestamps (<see cref="ICommandList.Timestamp"/>, M19 S9) when it has them
/// (<see cref="GpuCaps.TimestampQueries"/>; GL timer queries, none on SDL3). The device reads the results back a few
/// frames later, without stalling, and the profiler reports each completed frame once. Nothing at all while profiling is
/// off.
/// </summary>
internal sealed class RenderProfiler(FrameProfiler profiler)
{
    private const int PassCount = 3;
    private static readonly string[] CpuNames = ["Render.Shadows", "Render.Scene", "Render.PostProcess"];
    private static readonly string[] GpuNames = ["GPU.Shadows", "GPU.Scene", "GPU.PostProcess"];
    private readonly int[] _cpu = [-1, -1, -1];
    private readonly int[] _gpu = [-1, -1, -1];
    private readonly ulong[] _open = new ulong[PassCount];
    private readonly double[] _sum = new double[PassCount];
    private ICommandList? _commands;
    private long _reported = -1;

    /// <summary>Whether GPU timings are available (the device has timestamps; known once a device is attached).</summary>
    public bool GpuAvailable => GpuInterop.HasDevice && GpuInterop.Device.Caps.TimestampQueries;

    public bool Active => profiler.Enabled;

    /// <summary>The timestamp query id of a pass's begin or end mark.</summary>
    internal static int Query(RenderPassTiming pass, bool begin) => (int)pass * 2 + (begin ? 0 : 1);

    public void BeginFrame()
    {
        _commands = null;
        if (!profiler.Enabled) return;
        if (_cpu[0] < 0)
            for (var i = 0; i < PassCount; i++)
            {
                _cpu[i] = profiler.Register(CpuNames[i], ProfilerCategory.Render);
                _gpu[i] = profiler.Register(GpuNames[i], ProfilerCategory.Gpu);
            }
        if (!profiler.GpuTimings || !GpuAvailable) return;
        var device = GpuInterop.Device;
        Collect(device.CompletedTimestamps);
        _commands = GpuInterop.Commands(device);
    }

    public void Begin(RenderPassTiming pass)
    {
        if (!profiler.Enabled || _cpu[0] < 0) return;
        profiler.Begin(_cpu[(int)pass]);
        _commands?.Timestamp(Query(pass, begin: true));
    }

    public void End(RenderPassTiming pass)
    {
        if (!profiler.Enabled || _cpu[0] < 0) return;
        _commands?.Timestamp(Query(pass, begin: false));
        profiler.End(_cpu[(int)pass]);
    }

    public void EndFrame() => _commands = null;

    /// <summary>
    /// Sums the begin/end spans of each pass in a completed frame's timestamps and reports them, once per frame (the
    /// device keeps the latest completed frame until a newer one is in).
    /// </summary>
    internal void Collect(ReadOnlySpan<GpuTimestamp> stamps)
    {
        if (stamps.IsEmpty || stamps[0].Frame == _reported) return;
        _reported = stamps[0].Frame;
        Array.Clear(_open);
        Array.Clear(_sum);
        foreach (var t in stamps)
        {
            var pass = t.Query / 2;
            if ((uint)pass >= PassCount) continue;
            if (t.Query % 2 == 0) _open[pass] = t.Nanoseconds;
            else if (_open[pass] != 0 && t.Nanoseconds >= _open[pass])
            {
                _sum[pass] += (t.Nanoseconds - _open[pass]) / 1_000_000.0; // ns → ms
                _open[pass] = 0;
            }
        }
        for (var p = 0; p < PassCount; p++)
            if (_sum[p] > 0) profiler.Record(_gpu[p], _sum[p]);
    }

    /// <summary>Nothing to free: the device owns the queries.</summary>
    public void Unload() => _commands = null;
}
