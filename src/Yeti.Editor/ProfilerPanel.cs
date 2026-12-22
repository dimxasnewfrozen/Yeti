using System.Globalization;
using System.Numerics;
using System.Text;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Diagnostics;

namespace Yeti.Editor;

/// <summary>Writes short UTF-8 lines into a reused buffer and shows them with ImGui, so per-frame text allocates nothing.</summary>
internal sealed class Utf8Text
{
    private readonly byte[] _buffer = new byte[256];
    private int _length;

    public Utf8Text Clear()
    {
        _length = 0;
        return this;
    }

    public Utf8Text Add(ReadOnlySpan<byte> utf8)
    {
        var n = Math.Min(utf8.Length, _buffer.Length - _length);
        utf8[..n].CopyTo(_buffer.AsSpan(_length));
        _length += n;
        return this;
    }

    public Utf8Text Add(double value, string format = "F2")
    {
        if (value.TryFormat(_buffer.AsSpan(_length), out var written, format, CultureInfo.InvariantCulture)) _length += written;
        return this;
    }

    public Utf8Text Add(int value)
    {
        if (value.TryFormat(_buffer.AsSpan(_length), out var written, default, CultureInfo.InvariantCulture)) _length += written;
        return this;
    }

    public ReadOnlySpan<byte> Span => _buffer.AsSpan(0, _length);

    /// <summary>Shows the line with <c>TextUnformatted</c>.</summary>
    public unsafe void Show()
    {
        fixed (byte* p = _buffer) ImGuiNative.igTextUnformatted(p, p + _length);
    }

    /// <summary>Shows the line greyed out.</summary>
    public void ShowDisabled()
    {
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Current.Muted);
        Show();
        ImGui.PopStyleColor();
    }
}

/// <summary>Each marker's name as UTF-8, encoded once.</summary>
internal sealed class MarkerNames(FrameProfiler profiler)
{
    private readonly List<byte[]> _names = [];

    public ReadOnlySpan<byte> Get(int marker)
    {
        while (_names.Count < profiler.MarkerCount) _names.Add(Encoding.UTF8.GetBytes(profiler.GetName(_names.Count)));
        return _names[marker];
    }
}

/// <summary>
/// The F1 overlay's profiler lines, while the <see cref="FrameProfiler"/> is on: the frame time (last, average, max) and
/// the systems that cost the most on average.
/// </summary>
internal sealed class ProfilerSummary(FrameProfiler profiler)
{
    /// <summary>How many of the costliest systems are listed.</summary>
    public const int TopCount = 5;

    private readonly Utf8Text _line = new();
    private readonly MarkerNames _names = new(profiler);
    private readonly int[] _top = new int[TopCount];
    private readonly double[] _topAverage = new double[TopCount];

    public void Draw()
    {
        if (!profiler.Enabled || profiler.FrameMarker < 0 || profiler.FrameCount == 0) return;
        ImGui.Separator();
        var frame = profiler.GetStats(profiler.FrameMarker);
        _line.Clear().Add("Profiler   frame "u8).Add(frame.Last).Add(" ms (avg "u8).Add(frame.Average).Add(", max "u8).Add(frame.Max).Add(")"u8).Show();
        double cpu = 0, gpu = 0;
        for (var m = 0; m < profiler.MarkerCount; m++)
        {
            var category = profiler.GetCategory(m);
            if (category == ProfilerCategory.Render) cpu += profiler.GetStats(m).Average;
            else if (category == ProfilerCategory.Gpu) gpu += profiler.GetStats(m).Average;
        }
        _line.Clear().Add("Render passes  CPU "u8).Add(cpu).Add(" ms   GPU "u8);
        if (gpu > 0) _line.Add(gpu).Add(" ms"u8);
        else _line.Add("n/a"u8);
        _line.Show();
        var n = Top(profiler, _top, _topAverage, ProfilerCategory.System);
        for (var i = 0; i < n; i++)
            _line.Clear().Add("  "u8).Add(_names.Get(_top[i])).Add("  "u8).Add(_topAverage[i], "F3").Add(" ms"u8).Show();
    }

    /// <summary>The markers of <paramref name="category"/> with the highest average, into <paramref name="top"/> (descending). Returns how many.</summary>
    internal static int Top(FrameProfiler profiler, Span<int> top, Span<double> averages, ProfilerCategory category)
    {
        var n = 0;
        for (var m = 0; m < profiler.MarkerCount; m++)
        {
            if (profiler.GetCategory(m) != category) continue;
            var average = profiler.GetStats(m).Average;
            var at = n < top.Length ? n : top.Length;
            while (at > 0 && averages[at - 1] < average) at--;
            if (at >= top.Length) continue;
            for (var k = Math.Min(n, top.Length - 1); k > at; k--)
            {
                top[k] = top[k - 1];
                averages[k] = averages[k - 1];
            }
            top[at] = m;
            averages[at] = average;
            if (n < top.Length) n++;
        }
        return n;
    }
}

/// <summary>
/// The editor's Profiler window (M18 phase B), built on the public extension API (D-040): turn the
/// <see cref="FrameProfiler"/> on, watch the frame-time graph and a table of every phase, system and render pass (last,
/// average, min and max over the history), and capture frames to a Chrome trace file.
/// </summary>
internal sealed class ProfilerPanel(App app) : IEditorPanel
{
    private readonly FrameProfiler _profiler = app.Profiler;
    private readonly MarkerNames _names = new(app.Profiler);
    private readonly Utf8Text _text = new();
    private float[] _graph = new float[120];
    private int _captureFrames = 120;
    private string _capturePath = "profiler-capture.json";
    private string? _message;
    private bool _wasCapturing, _sortByAverage;
    private int[] _order = new int[64];
    private double[] _keys = new double[64];

    /// <inheritdoc />
    public string Title => "Profiler";

    /// <inheritdoc />
    public void Draw(EditorContext context)
    {
        var on = _profiler.Enabled;
        if (Ui.Checkbox("Profile", ref on)) _profiler.Enabled = on;
        ImGui.SameLine();
        var gpu = _profiler.GpuTimings;
        if (Ui.Checkbox("GPU timings", ref gpu)) _profiler.GpuTimings = gpu;
        ImGui.SameLine();
        if (ImGui.Button("Reset")) _profiler.Reset();
        ImGui.SameLine();
        Ui.Checkbox("Sort by average", ref _sortByAverage);

        ImGui.SetNextItemWidth(UiScaling.Px(80));
        ImGui.InputInt("frames", ref _captureFrames);
        _captureFrames = Math.Clamp(_captureFrames, 1, 3600);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(UiScaling.Px(220));
        ImGui.InputText("##path", ref _capturePath, 260);
        ImGui.SameLine();
        if (_profiler.IsCapturing)
        {
            _text.Clear().Add("Capturing "u8).Add(_profiler.CapturedFrames).Add("/"u8).Add(_captureFrames).Add("..."u8).ShowDisabled();
        }
        else if (ImGui.Button("Capture"))
        {
            _profiler.StartCapture(_captureFrames);
            _message = null;
        }
        if (_wasCapturing && !_profiler.IsCapturing) Save(context); // finished this frame
        _wasCapturing = _profiler.IsCapturing;
        if (_message != null) ImGui.TextWrapped(_message);

        if (!_profiler.Enabled || _profiler.FrameCount == 0 || _profiler.FrameMarker < 0)
        {
            Ui.Dim("Off. Profiling times every phase and system each frame; it costs nothing while off.");
            return;
        }

        var frame = _profiler.FrameMarker;
        if (_graph.Length != _profiler.HistoryLength) _graph = new float[_profiler.HistoryLength];
        var n = _profiler.CopyHistory(frame, _graph);
        var stats = _profiler.GetStats(frame);
        _text.Clear().Add("Frame "u8).Add(stats.Last).Add(" ms   avg "u8).Add(stats.Average).Add("   min "u8).Add(stats.Min).Add("   max "u8).Add(stats.Max).Show();
        if (n > 0)
            ImGui.PlotLines("##frame", ref _graph[0], n, 0, null, 0f, (float)Math.Max(stats.Max * 1.1, 1.0), new Vector2(-1, UiScaling.Px(60)));

        if (!ImGui.BeginTable("markers", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable)) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Last ms", ImGuiTableColumnFlags.WidthFixed, UiScaling.Px(70));
        ImGui.TableSetupColumn("Avg ms", ImGuiTableColumnFlags.WidthFixed, UiScaling.Px(70));
        ImGui.TableSetupColumn("Min ms", ImGuiTableColumnFlags.WidthFixed, UiScaling.Px(70));
        ImGui.TableSetupColumn("Max ms", ImGuiTableColumnFlags.WidthFixed, UiScaling.Px(70));
        ImGui.TableHeadersRow();
        for (var p = 0; p < 7; p++)
        {
            var phase = _profiler.GetPhaseMarker((Phase)p);
            if (phase < 0) continue;
            var open = Row(phase, tree: true);
            if (!open) continue;
            var count = Children(phase);
            for (var i = 0; i < count; i++) Row(_order[i], tree: false);
            ImGui.TreePop();
        }
        Category(ProfilerCategory.Render, "Render passes (CPU)");
        Category(ProfilerCategory.Gpu, "Render passes (GPU, a few frames late)");
        Category(ProfilerCategory.Custom, "Custom");
        ImGui.EndTable();
    }

    private void Category(ProfilerCategory category, string label)
    {
        var any = false;
        for (var m = 0; m < _profiler.MarkerCount && !any; m++) any = _profiler.GetCategory(m) == category;
        if (!any) return;
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        if (!ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.SpanFullWidth)) return;
        for (var m = 0; m < _profiler.MarkerCount; m++)
            if (_profiler.GetCategory(m) == category) Row(m, tree: false);
        ImGui.TreePop();
    }

    /// <summary>The systems under <paramref name="phase"/> into <see cref="_order"/>, in run order or by average.</summary>
    private int Children(int phase)
    {
        if (_order.Length < _profiler.MarkerCount)
        {
            _order = new int[_profiler.MarkerCount * 2];
            _keys = new double[_order.Length];
        }
        var n = 0;
        for (var m = 0; m < _profiler.MarkerCount; m++)
        {
            if (_profiler.GetParent(m) != phase) continue;
            _order[n] = m;
            _keys[n] = -_profiler.GetStats(m).Average;
            n++;
        }
        if (_sortByAverage) Array.Sort(_keys, _order, 0, n);
        return n;
    }

    private bool Row(int marker, bool tree)
    {
        var s = _profiler.GetStats(marker);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var open = false;
        if (tree)
        {
            ImGui.PushID(marker);
            open = ImGui.TreeNodeEx("##phase", ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.SpanFullWidth);
            ImGui.PopID();
            ImGui.SameLine();
        }
        else ImGui.Indent();
        _text.Clear().Add(_names.Get(marker)).Show();
        if (!tree) ImGui.Unindent();
        ImGui.TableNextColumn();
        _text.Clear().Add(s.Last, "F3").Show();
        ImGui.TableNextColumn();
        _text.Clear().Add(s.Average, "F3").Show();
        ImGui.TableNextColumn();
        _text.Clear().Add(s.Min, "F3").Show();
        ImGui.TableNextColumn();
        _text.Clear().Add(s.Max, "F3").Show();
        return open;
    }

    private void Save(EditorContext context)
    {
        try
        {
            _profiler.SaveChromeTrace(_capturePath);
            _message = $"Saved {_profiler.CapturedFrames} frames ({_profiler.CapturedEvents} events{(_profiler.CaptureOverflowed ? ", truncated" : "")}) to {Path.GetFullPath(_capturePath)}. Open it in chrome://tracing or ui.perfetto.dev.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _message = $"Couldn't save the capture: {e.Message}";
            context.App.CreateLogger<ProfilerPanel>().LogWarning("Profiler capture: {Message}", e.Message);
        }
    }
}
