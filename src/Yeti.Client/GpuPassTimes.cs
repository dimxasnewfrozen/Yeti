using System.Globalization;
using System.Text;
using Yeti.Backend;

namespace Yeti.Client;

/// <summary>
/// The debug switch <c>YETI_DEBUG_GPU_PASSES=N</c> (M23b B0a): after 120 frames to settle, collect the GPU time of every
/// render-graph pass for N completed frames (passes of the same name summed per frame), then log each name's median and
/// spread and the frame's total, once. Single-frame timings (<c>YETI_DEBUG_FRAME_GRAPH</c>) are too noisy for changes of a
/// few hundredths of a millisecond. Full tier only (the native device times every graph pass). Debug only: it allocates
/// while it collects. Not a game setting.
/// </summary>
internal sealed class GpuPassTimes(int frames)
{
    /// <summary>The environment variable.</summary>
    public const string Variable = "YETI_DEBUG_GPU_PASSES";

    private const int Settle = 120;
    private readonly Dictionary<string, List<double>> _byName = new(StringComparer.Ordinal);
    private readonly List<double> _totals = [];
    private readonly List<(string Pass, double Milliseconds)> _frame = [];
    private readonly Dictionary<string, double> _sums = new(StringComparer.Ordinal);
    private readonly List<double> _spans = [];
    private long _lastFrame = -1;
    private int _seen;

    /// <summary>The collector the environment asks for, or null.</summary>
    public static GpuPassTimes? FromEnvironment() =>
        int.TryParse(Environment.GetEnvironmentVariable(Variable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? new GpuPassTimes(n) : null;

    /// <summary>Whether it has collected its frames (the report is ready).</summary>
    public bool Done => _totals.Count >= frames;

    /// <summary>Collects the latest completed frame's pass times from <paramref name="graph"/> (each completed frame once).</summary>
    public void Collect(RenderGraph graph, IGpuDevice2 device)
    {
        if (Done || ++_seen < Settle) return;
        var stamps = device.CompletedTimestamps;
        if (stamps.IsEmpty || stamps[0].Frame == _lastFrame) return;
        _frame.Clear();
        if (!graph.ReadTimings(stamps, _frame)) return;
        _lastFrame = stamps[0].Frame;
        // The frame's span on the GPU: its first timestamp to its last (the present's included), gaps between passes too.
        ulong first = ulong.MaxValue, last = 0;
        foreach (var t in stamps)
        {
            first = Math.Min(first, t.Nanoseconds);
            last = Math.Max(last, t.Nanoseconds);
        }
        _spans.Add(last > first ? (last - first) / 1_000_000.0 : 0);
        _sums.Clear();
        var total = 0.0;
        foreach (var (pass, ms) in _frame)
        {
            _sums[pass] = _sums.GetValueOrDefault(pass) + ms;
            total += ms;
        }
        foreach (var (pass, ms) in _sums)
        {
            if (!_byName.TryGetValue(pass, out var list)) _byName[pass] = list = [];
            list.Add(ms);
        }
        _totals.Add(total);
    }

    /// <summary>
    /// The report: one line per pass name (median, 10th and 90th percentile, in ms), heaviest first, then their total and the
    /// frame's span (its first timestamp to its last, the present's included: the passes plus the gaps between them).
    /// </summary>
    public string Report()
    {
        var text = new StringBuilder();
        text.Append(_totals.Count).AppendLine(" frames");
        foreach (var (name, list) in _byName.OrderByDescending(p => Percentile(p.Value, 0.5)))
            text.Append("  ").Append(name).Append(": ").Append(Format(list)).AppendLine();
        text.Append("  total: ").Append(Format(_totals)).AppendLine();
        text.Append("  span: ").Append(Format(_spans));
        return text.ToString();
    }

    private static string Format(List<double> values) => string.Create(CultureInfo.InvariantCulture,
        $"{Percentile(values, 0.5):0.000} ms (p10 {Percentile(values, 0.1):0.000}, p90 {Percentile(values, 0.9):0.000}, n {values.Count})");

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.Order().ToArray();
        return sorted[(int)Math.Clamp(Math.Round(p * (sorted.Length - 1)), 0, sorted.Length - 1)];
    }
}
