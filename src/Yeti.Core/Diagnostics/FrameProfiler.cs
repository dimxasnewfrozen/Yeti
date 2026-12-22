using System.Diagnostics;
using System.Text.Json;

namespace Yeti.Diagnostics;

/// <summary>What a <see cref="FrameProfiler"/> marker measures; tools group and colour by it.</summary>
public enum ProfilerCategory : byte
{
    /// <summary>A whole frame, from one <see cref="App.Update"/> to the next.</summary>
    Frame,
    /// <summary>One <see cref="Yeti.Phase"/> (FixedUpdate sums its steps).</summary>
    Phase,
    /// <summary>One system's <c>OnUpdate</c>.</summary>
    System,
    /// <summary>CPU time of a render pass (shadows, scene, post-processing), recorded by the client.</summary>
    Render,
    /// <summary>GPU time of a render pass, from timer queries, a few frames late.</summary>
    Gpu,
    /// <summary>A game's own scope (<see cref="FrameProfiler.Register"/>).</summary>
    Custom,
}

/// <summary>The time a marker took per frame, over <see cref="FrameProfiler.HistoryLength"/> frames.</summary>
/// <param name="Last">Milliseconds in the last finished frame.</param>
/// <param name="Min">The fewest milliseconds in one frame of the history.</param>
/// <param name="Average">The mean milliseconds per frame over the history.</param>
/// <param name="Max">The most milliseconds in one frame of the history.</param>
/// <param name="Frames">How many frames the history holds (up to <see cref="FrameProfiler.HistoryLength"/>).</param>
public readonly record struct ProfilerStats(double Last, double Min, double Average, double Max, int Frames);

/// <summary>Ends a <see cref="FrameProfiler"/> scope when disposed. A struct: <c>using</c> it allocates nothing.</summary>
public readonly struct ProfilerScope : IDisposable
{
    private readonly FrameProfiler? _profiler;
    private readonly int _marker;

    internal ProfilerScope(FrameProfiler? profiler, int marker)
    {
        _profiler = profiler;
        _marker = marker;
    }

    /// <summary>Ends the scope (nothing if the profiler was off when it began).</summary>
    public void Dispose() => _profiler?.End(_marker);
}

/// <summary>
/// Measures where each frame's CPU time goes: every <see cref="Phase"/>, every system, the client's render passes (and
/// their GPU time where timer queries exist), and a game's own scopes. A resource every <see cref="App"/> has; off by
/// default.
/// </summary>
/// <remarks>
/// <para><b>Off</b> (the default), it costs one flag test per phase: no timestamps, no markers, no memory.
/// <b>On</b>, the app reads a high-resolution timestamp around each phase and each system; markers are registered on
/// first use (a small allocation the first frame), after that profiling allocates nothing.</para>
/// <para><b>History.</b> Each marker keeps its milliseconds per frame for the last <see cref="HistoryLength"/> frames
/// (120 by default): <see cref="GetStats"/> gives the last, min, average and max. A system that didn't run in a frame
/// counts 0 that frame; FixedUpdate sums its steps.</para>
/// <para><b>Captures.</b> <see cref="StartCapture"/> records every scope of the next frames as begin/duration events,
/// and <see cref="WriteChromeTrace"/> saves them in the Chrome trace format (open it in <c>chrome://tracing</c>,
/// Perfetto or Speedscope).</para>
/// <para>Timestamps come from <see cref="Stopwatch"/>, which is wall-clock time: it is for measuring only and never
/// feeds the simulation (rule 9). Main thread only.</para>
/// </remarks>
public sealed class FrameProfiler
{
    private const int MaxDepth = 64;

    private readonly List<string> _names = [];
    private readonly List<ProfilerCategory> _categories = [];
    private readonly List<int> _parents = [];
    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);
    private long[] _frameTicks = new long[64];
    private double[] _frameExtra = new double[64]; // milliseconds recorded directly (GPU)
    private float[] _history = new float[64 * 120];
    private int _historyLength = 120;
    private int _cursor;   // the history slot the next finished frame goes into
    private int _filled;   // frames in the history
    private readonly int[] _stackMarker = new int[MaxDepth];
    private readonly long[] _stackStart = new long[MaxDepth];
    private int _depth;
    private int _dropped; // Begins refused past MaxDepth and not ended yet: their Ends are dropped too
    private bool _enabled, _inFrame;
    private long _frameStart;
    private int _frameMarker = -1;
    private readonly int[] _phaseMarkers = [-1, -1, -1, -1, -1, -1, -1, -1];

    // Capture: preallocated by StartCapture.
    private CaptureEvent[] _capture = [];
    private int _captureCount, _captureFramesLeft, _capturedFrames;
    private long _captureOrigin;
    private bool _captureOverflow;

    /// <summary>One measured span of a capture, in stopwatch ticks.</summary>
    private struct CaptureEvent
    {
        public int Marker;
        public long Start, End;
    }

    /// <summary>Creates a profiler, off.</summary>
    public FrameProfiler() { }

    /// <summary>
    /// Whether the app measures its phases and systems. Turning it on starts a new frame at the next
    /// <see cref="App.Update"/>; turning it off keeps the history (see <see cref="Reset"/>).
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            _inFrame = false;
            _depth = _dropped = 0;
        }
    }

    /// <summary>
    /// Whether the client also times its render passes on the GPU (timer queries), when the driver has them. Default
    /// true; only matters while <see cref="Enabled"/>. Each timed pass flushes the draw batch, a small cost.
    /// </summary>
    public bool GpuTimings { get; set; } = true;

    /// <summary>
    /// How many frames of history each marker keeps (default 120, at least 1). Changing it clears the history.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Less than 1.</exception>
    public int HistoryLength
    {
        get => _historyLength;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            if (value == _historyLength) return;
            _historyLength = value;
            _history = new float[Math.Max(_names.Count, 64) * value];
            _cursor = _filled = 0;
        }
    }

    /// <summary>How many markers are registered (phases, systems, passes, the game's).</summary>
    public int MarkerCount => _names.Count;

    /// <summary>Finished frames in the history (up to <see cref="HistoryLength"/>).</summary>
    public int FrameCount => _filled;

    /// <summary>The marker that times whole frames, or -1 before the first profiled frame.</summary>
    public int FrameMarker => _frameMarker;

    /// <summary>The marker's name.</summary>
    public string GetName(int marker) => _names[marker];

    /// <summary>The marker's category.</summary>
    public ProfilerCategory GetCategory(int marker) => _categories[marker];

    /// <summary>The marker it is shown under (a system's phase), or -1.</summary>
    public int GetParent(int marker) => _parents[marker];

    /// <summary>The marker of <paramref name="phase"/>, or -1 if that phase hasn't been profiled yet.</summary>
    public int GetPhaseMarker(Phase phase) => _phaseMarkers[(int)phase];

    /// <summary>
    /// Registers a named marker for a game's own scope (or returns the one already registered under that name) for
    /// <see cref="Scope"/>, <see cref="Begin"/>/<see cref="End"/> or <see cref="Record"/>. Register once, while
    /// building; it allocates.
    /// </summary>
    public int Register(string name, ProfilerCategory category = ProfilerCategory.Custom, int parent = -1)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (_byName.TryGetValue(name, out var existing)) return existing;
        var id = Add(name, category, parent);
        _byName[name] = id;
        return id;
    }

    /// <summary>A marker for one system instance (two systems of the same type get two markers).</summary>
    internal int RegisterSystem(GameSystem system, Phase phase) =>
        Add(system.GetType().Name, ProfilerCategory.System, PhaseMarker(phase));

    private int PhaseMarker(Phase phase)
    {
        ref var id = ref _phaseMarkers[(int)phase];
        if (id < 0) id = Register(phase.ToString(), ProfilerCategory.Phase);
        return id;
    }

    private int Add(string name, ProfilerCategory category, int parent)
    {
        var id = _names.Count;
        _names.Add(name);
        _categories.Add(category);
        _parents.Add(parent);
        if (id >= _frameTicks.Length)
        {
            Array.Resize(ref _frameTicks, _frameTicks.Length * 2);
            Array.Resize(ref _frameExtra, _frameExtra.Length * 2);
        }
        if ((id + 1) * _historyLength > _history.Length)
            Array.Resize(ref _history, Math.Max(_history.Length * 2, (id + 1) * _historyLength));
        return id;
    }

    /// <summary>Starts timing <paramref name="marker"/> (does nothing while off). Pair with <see cref="End"/>, or use <see cref="Scope"/>.</summary>
    public void Begin(int marker)
    {
        if (!_enabled || !_inFrame || (uint)marker >= (uint)_names.Count) return;
        if (_depth >= MaxDepth)
        {
            _dropped++; // too deep: not timed, and its End must not close an outer scope
            return;
        }
        _stackMarker[_depth] = marker;
        _stackStart[_depth] = Stopwatch.GetTimestamp();
        _depth++;
    }

    /// <summary>
    /// Stops timing <paramref name="marker"/>, the innermost open scope (does nothing if it isn't). Scopes begun past the
    /// nesting limit (64) aren't timed; their ends are ignored, so they never close an outer scope.
    /// </summary>
    public void End(int marker)
    {
        if (!_enabled) return;
        if (_dropped > 0)
        {
            _dropped--;
            return;
        }
        if (_depth == 0 || _stackMarker[_depth - 1] != marker) return;
        var end = Stopwatch.GetTimestamp();
        _depth--;
        var start = _stackStart[_depth];
        _frameTicks[marker] += end - start;
        if (_captureFramesLeft > 0) Capture(marker, start, end);
    }

    /// <summary>Times <paramref name="marker"/> until the returned scope is disposed: <c>using (profiler.Scope(id)) { ... }</c>.</summary>
    public ProfilerScope Scope(int marker)
    {
        if (!_enabled || !_inFrame) return default;
        Begin(marker);
        return new ProfilerScope(this, marker);
    }

    /// <summary>
    /// Adds <paramref name="milliseconds"/> measured elsewhere (a GPU timer, another thread's job) to
    /// <paramref name="marker"/>'s current frame.
    /// </summary>
    public void Record(int marker, double milliseconds)
    {
        if (!_enabled || (uint)marker >= (uint)_names.Count || !double.IsFinite(milliseconds) || milliseconds < 0) return;
        _frameExtra[marker] += milliseconds;
    }

    /// <summary>The last, min, average and max milliseconds per frame of <paramref name="marker"/> over the history.</summary>
    public ProfilerStats GetStats(int marker)
    {
        if ((uint)marker >= (uint)_names.Count || _filled == 0) return default;
        var row = marker * _historyLength;
        var last = _history[row + (_cursor - 1 + _historyLength) % _historyLength];
        double min = double.MaxValue, max = 0, sum = 0;
        for (var i = 0; i < _filled; i++)
        {
            double v = _history[row + i];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }
        return new ProfilerStats(last, min, sum / _filled, max, _filled);
    }

    /// <summary>
    /// Copies <paramref name="marker"/>'s history, oldest frame first, into <paramref name="destination"/> (for graphs).
    /// Returns how many frames were written.
    /// </summary>
    public int CopyHistory(int marker, Span<float> destination)
    {
        if ((uint)marker >= (uint)_names.Count) return 0;
        var n = Math.Min(_filled, destination.Length);
        var row = marker * _historyLength;
        var first = (_cursor - n + _historyLength) % _historyLength;
        for (var i = 0; i < n; i++) destination[i] = _history[row + (first + i) % _historyLength];
        return n;
    }

    /// <summary>Clears the history (markers stay registered).</summary>
    public void Reset()
    {
        Array.Clear(_history);
        Array.Clear(_frameTicks);
        Array.Clear(_frameExtra);
        _cursor = _filled = 0;
    }

    // ---------------------------------------------------------------- frames (called by App)

    /// <summary>Ends the frame in progress (into the history) and starts the next. Called by <see cref="App.Update"/> while enabled.</summary>
    internal void FrameBoundary()
    {
        var now = Stopwatch.GetTimestamp();
        if (_frameMarker < 0) _frameMarker = Register("Frame", ProfilerCategory.Frame);
        if (_inFrame)
        {
            _frameTicks[_frameMarker] += now - _frameStart;
            if (_captureFramesLeft > 0)
            {
                Capture(_frameMarker, _frameStart, now);
                _capturedFrames++;
                _captureFramesLeft--;
            }
            Commit();
        }
        _depth = _dropped = 0;
        _inFrame = true;
        _frameStart = now;
    }

    private void Commit()
    {
        var toMs = 1000.0 / Stopwatch.Frequency;
        var n = _names.Count;
        for (var m = 0; m < n; m++)
        {
            _history[m * _historyLength + _cursor] = (float)(_frameTicks[m] * toMs + _frameExtra[m]);
            _frameTicks[m] = 0;
            _frameExtra[m] = 0;
        }
        _cursor = (_cursor + 1) % _historyLength;
        if (_filled < _historyLength) _filled++;
    }

    internal int BeginPhase(Phase phase)
    {
        if (!_inFrame) return -1;
        var marker = PhaseMarker(phase);
        Begin(marker);
        return marker;
    }

    internal void BeginSystem(GameSystem system, Phase phase)
    {
        if (system.ProfilerMarker < 0) system.ProfilerMarker = RegisterSystem(system, phase);
        Begin(system.ProfilerMarker);
    }

    internal void EndSystem(GameSystem system) => End(system.ProfilerMarker);

    // ---------------------------------------------------------------- capture

    /// <summary>
    /// Records every scope of the next <paramref name="frames"/> frames for <see cref="WriteChromeTrace"/>, up to
    /// <paramref name="maxEvents"/> events (later ones are dropped). Allocates the event buffer now; turns profiling on.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frames"/> or <paramref name="maxEvents"/> is less than 1.</exception>
    public void StartCapture(int frames, int maxEvents = 65536)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frames, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);
        if (_capture.Length != maxEvents) _capture = new CaptureEvent[maxEvents];
        _captureCount = 0;
        _capturedFrames = 0;
        _captureOverflow = false;
        _captureOrigin = 0;
        _captureFramesLeft = frames;
        Enabled = true;
    }

    /// <summary>Whether a capture is still recording frames.</summary>
    public bool IsCapturing => _captureFramesLeft > 0;

    /// <summary>Frames recorded by the last <see cref="StartCapture"/>.</summary>
    public int CapturedFrames => _capturedFrames;

    /// <summary>Events recorded by the last capture.</summary>
    public int CapturedEvents => _captureCount;

    /// <summary>Whether the last capture ran out of room and dropped events.</summary>
    public bool CaptureOverflowed => _captureOverflow;

    private void Capture(int marker, long start, long end)
    {
        if (_captureCount == _capture.Length)
        {
            _captureOverflow = true;
            return;
        }
        if (_captureOrigin == 0) _captureOrigin = start;
        _capture[_captureCount++] = new CaptureEvent { Marker = marker, Start = start, End = end };
    }

    /// <summary>
    /// Writes the last capture as Chrome trace JSON (the "JSON object" format: complete <c>"X"</c> events in
    /// microseconds, one thread) to <paramref name="stream"/>, left open. Open it in <c>chrome://tracing</c> or
    /// <c>ui.perfetto.dev</c>. Allocates; call it outside the frame loop or after the capture ends.
    /// </summary>
    public void WriteChromeTrace(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });
        var toUs = 1_000_000.0 / Stopwatch.Frequency;
        var origin = _captureOrigin;
        for (var i = 0; i < _captureCount; i++) origin = Math.Min(origin, _capture[i].Start);
        json.WriteStartObject();
        json.WriteString("displayTimeUnit", "ms");
        json.WriteStartArray("traceEvents");
        json.WriteStartObject();
        json.WriteString("name", "thread_name");
        json.WriteString("ph", "M");
        json.WriteNumber("pid", 1);
        json.WriteNumber("tid", 1);
        json.WriteStartObject("args");
        json.WriteString("name", "Main");
        json.WriteEndObject();
        json.WriteEndObject();
        for (var i = 0; i < _captureCount; i++)
        {
            ref readonly var e = ref _capture[i];
            json.WriteStartObject();
            json.WriteString("name", _names[e.Marker]);
            json.WriteString("cat", _categories[e.Marker].ToString());
            json.WriteString("ph", "X");
            json.WriteNumber("ts", Math.Round((e.Start - origin) * toUs, 3));
            json.WriteNumber("dur", Math.Round((e.End - e.Start) * toUs, 3));
            json.WriteNumber("pid", 1);
            json.WriteNumber("tid", 1);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteStartObject("otherData");
        json.WriteNumber("frames", _capturedFrames);
        json.WriteBoolean("truncated", _captureOverflow);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>Saves the last capture to <paramref name="path"/> (see <see cref="WriteChromeTrace"/>), creating its folder.</summary>
    public void SaveChromeTrace(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        using var file = File.Create(full);
        WriteChromeTrace(file);
    }
}
