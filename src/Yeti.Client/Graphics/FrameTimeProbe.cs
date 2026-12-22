using System.Globalization;
using Yeti.Systems;

namespace Yeti.Graphics;

/// <summary>Where a <see cref="FrameTimeProbe"/> is in its run.</summary>
public enum FrameTimeProbeStage
{
    /// <summary>Not started.</summary>
    Idle,

    /// <summary>Running frames with the feature as it was, so caches, pipelines and the GPU's clocks settle.</summary>
    Settling,

    /// <summary>Alternating the feature off and on over windows of frames and recording their times.</summary>
    Measuring,

    /// <summary>Finished: <see cref="FrameTimeProbe.Result"/> holds the measurement and the feature is back as it was.</summary>
    Done,

    /// <summary>Stopped early by <see cref="FrameTimeProbe.Cancel"/>; the feature is back as it was.</summary>
    Cancelled,
}

/// <summary>What a <see cref="FrameTimeProbe"/> measures.</summary>
public enum FrameTimeProbeMode
{
    /// <summary>
    /// The <b>frame time delta</b> (D-076 D4): each frame's whole time, CPU and GPU together. Every backend; the only mode
    /// without GPU pass timings (SDL3, OpenGL).
    /// </summary>
    FrameTime,

    /// <summary>
    /// The <b>GPU time</b> (M23b B6, D-077 D9): each completed frame's summed GPU time of the passes the probe names
    /// (<see cref="FrameTimeProbe.Passes"/>), from <see cref="GpuPassTimings"/>. The native full tier only.
    /// </summary>
    GpuTime,
}

/// <summary>The settings of a <see cref="FrameTimeProbe"/>; every value has a documented default.</summary>
public sealed class FrameTimeProbeSettings
{
    private int _settleFrames = 120, _windowFrames = 60, _discardFrames = 8, _pairs = 6;

    /// <summary>Frames run before measuring starts, with the feature unchanged (default 120).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int SettleFrames
    {
        get => _settleFrames;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _settleFrames = value;
        }
    }

    /// <summary>Frames recorded in each window, with the feature either off or on throughout (default 60).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1.</exception>
    public int WindowFrames
    {
        get => _windowFrames;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _windowFrames = value;
        }
    }

    /// <summary>
    /// Frames dropped at the start of each window, after the feature switched (default 8): the switch itself may build
    /// pipelines or targets, temporal effects restart their history, and the first frame after it still ran with the old
    /// state, because a frame's time is only known when the next one starts.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int DiscardFrames
    {
        get => _discardFrames;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _discardFrames = value;
        }
    }

    /// <summary>
    /// Off/on pairs of windows (default 6). Pairs alternate their order (off then on, then on then off, ...), so a slow
    /// drift in the frame time (thermal throttling, a background task) cancels out instead of biasing the result.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1.</exception>
    public int Pairs
    {
        get => _pairs;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _pairs = value;
        }
    }

    /// <summary>
    /// Whether <see cref="FrameTimeProbes"/> turns v-sync and the frame cap off while the probe runs and restores them
    /// afterwards (default true), so the frame time is the time the frame took rather than the display's refresh
    /// interval. Backends that can't turn v-sync off still measure, but a delta smaller than the headroom below the
    /// refresh interval then reads as 0.
    /// </summary>
    public bool DisableVSync { get; set; } = true;

    /// <summary>
    /// Whether <see cref="FrameTimeProbes"/> measures in <see cref="FrameTimeProbeMode.GpuTime"/> when it can: the probe
    /// names its <see cref="FrameTimeProbe.Passes"/> and <see cref="GpuPassTimings.Supported"/> (default true). False
    /// keeps the frame time delta everywhere.
    /// </summary>
    public bool PreferGpuTime { get; set; } = true;

    /// <summary>The frames a whole run takes: settling, then every window with its dropped frames.</summary>
    public int TotalFrames => SettleFrames + 2 * Pairs * (DiscardFrames + WindowFrames);
}

/// <summary>
/// What a <see cref="FrameTimeProbe"/> measured: the median over the pairs of (time with the feature on − time with it
/// off), each window reduced to its median frame. In <see cref="FrameTimeProbeMode.FrameTime"/> it is the <b>frame time
/// delta</b>, the whole frame's cost of the feature, CPU and GPU together; in <see cref="FrameTimeProbeMode.GpuTime"/> the
/// <b>GPU time</b> of the probe's passes (with a fallback among them, the feature's cost against its fallback).
/// </summary>
/// <param name="Feature">The feature's name, as given to the probe.</param>
/// <param name="DeltaMilliseconds">The frame time delta in milliseconds: positive when the feature costs time.</param>
/// <param name="SpreadMilliseconds">The median absolute deviation of the pairs' deltas from <paramref name="DeltaMilliseconds"/>: how far one pair typically strays. A delta smaller than about twice this is noise.</param>
/// <param name="OnMilliseconds">The median of the windows' median frame times with the feature on.</param>
/// <param name="OffMilliseconds">The median of the windows' median frame times with the feature off.</param>
/// <param name="Pairs">How many off/on pairs were measured.</param>
/// <param name="WindowFrames">Frames recorded in each window.</param>
/// <param name="Mode">What was measured: the frame time (the default) or the GPU time of the probe's passes.</param>
public readonly record struct FrameTimeProbeResult(string Feature, double DeltaMilliseconds, double SpreadMilliseconds, double OnMilliseconds,
    double OffMilliseconds, int Pairs, int WindowFrames, FrameTimeProbeMode Mode = FrameTimeProbeMode.FrameTime)
{
    /// <summary>The label of what was measured: <c>"GPU time"</c> or <c>"frame time delta"</c>.</summary>
    public string Label => LabelOf(Mode);

    /// <summary>The label of <paramref name="mode"/>: <c>"GPU time"</c> or <c>"frame time delta"</c>.</summary>
    public static string LabelOf(FrameTimeProbeMode mode) => mode == FrameTimeProbeMode.GpuTime ? "GPU time" : "frame time delta";

    /// <summary>
    /// One line for a log or a label, e.g. <c>ssr: frame time delta +0.84 ms (+/-0.05; on 6.10 ms, off 5.26 ms; 6 pairs x 60 frames)</c>
    /// or <c>fog: GPU time +0.13 ms (...)</c>.
    /// </summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Feature}: {Label} {DeltaMilliseconds:+0.00;-0.00;0.00} ms (+/-{SpreadMilliseconds:0.00}; on {OnMilliseconds:0.00} ms, off {OffMilliseconds:0.00} ms; {Pairs} pairs x {WindowFrames} frames)");
}

/// <summary>
/// An A/B probe (D-076 D4, D-077 D9): measures what one feature costs per frame by switching it off and on over
/// alternating windows of frames and comparing their median times. Where the GPU times graph passes (the native full
/// tier, <see cref="GpuPassTimings"/>) and the probe names the feature's <see cref="Passes"/>, it compares their summed
/// <b>GPU time</b>; elsewhere (SDL_gpu has no timestamps) the whole frame's time, a <b>frame time delta</b>.
/// </summary>
/// <remarks>
/// <para>The probe is pure logic: it doesn't read a clock. Something calls <see cref="Step"/> once per frame with the
/// time the previous frame took; <see cref="FrameTimeProbes"/> does that from <see cref="Time.RealDelta"/>, and tests
/// pass their own times. A run is <see cref="FrameTimeProbeSettings.SettleFrames"/> frames with the feature unchanged,
/// then <see cref="FrameTimeProbeSettings.Pairs"/> pairs of windows (off/on, then on/off, alternating), each dropping
/// <see cref="FrameTimeProbeSettings.DiscardFrames"/> frames after the switch and recording
/// <see cref="FrameTimeProbeSettings.WindowFrames"/>. At the end, or on <see cref="Cancel"/>, the feature goes back to
/// the state it had when <see cref="Start(FrameTimeProbeMode)"/> was called.</para>
/// <para>Measure with a steady view: a camera that moves, or a scene that changes, adds its own variation to the windows.
/// Nothing is allocated after construction.</para>
/// </remarks>
public sealed class FrameTimeProbe
{
    private readonly Func<bool> _get;
    private readonly Action<bool> _set;
    private double[] _samples = [];
    private double[] _windows = [];
    private double[] _scratch = [];
    private bool _original;
    private int _window, _frame, _recorded, _settle, _discard; // _settle, _discard and the buffers' sizes: Settings as Start saw them

    /// <summary>A probe of one feature.</summary>
    /// <param name="feature">The feature's name, for the result.</param>
    /// <param name="isOn">Reads whether the feature is on now (read once, by <see cref="Start(FrameTimeProbeMode)"/>).</param>
    /// <param name="setOn">Turns the feature on (true) or off (false); takes effect from the next frame.</param>
    /// <param name="settings">How long to settle and measure; null for the defaults.</param>
    public FrameTimeProbe(string feature, Func<bool> isOn, Action<bool> setOn, FrameTimeProbeSettings? settings = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(feature);
        ArgumentNullException.ThrowIfNull(isOn);
        ArgumentNullException.ThrowIfNull(setOn);
        Feature = feature;
        _get = isOn;
        _set = setOn;
        Settings = settings ?? new FrameTimeProbeSettings();
    }

    /// <summary>The feature's name.</summary>
    public string Feature { get; }

    /// <summary>
    /// The render-graph passes the feature owns, for <see cref="FrameTimeProbeMode.GpuTime"/> (names or <c>*</c> patterns,
    /// as <see cref="GpuPassTimings"/> takes them; default none: the frame time delta). For a feature that replaces a
    /// fallback, name the fallback's passes too, so the result is the feature's cost against it; for one whose cost sits
    /// inside another pass (a camera's scene pass, <c>"camera"</c>), name that pass.
    /// </summary>
    public string[] Passes { get; init; } = [];

    /// <summary>What the current (or last) run measures; set by <see cref="Start(FrameTimeProbeMode)"/>.</summary>
    public FrameTimeProbeMode Mode { get; private set; }

    /// <summary>The settle and window lengths. Changes take effect at the next <see cref="Start(FrameTimeProbeMode)"/>.</summary>
    public FrameTimeProbeSettings Settings { get; }

    /// <summary>Where the probe is in its run.</summary>
    public FrameTimeProbeStage Stage { get; private set; }

    /// <summary>True while settling or measuring.</summary>
    public bool Running => Stage is FrameTimeProbeStage.Settling or FrameTimeProbeStage.Measuring;

    /// <summary>The last completed measurement; null until a run is <see cref="FrameTimeProbeStage.Done"/>.</summary>
    public FrameTimeProbeResult? Result { get; private set; }

    /// <summary>How far the run is, 0..1 (1 when done).</summary>
    public float Progress
    {
        get
        {
            if (Stage == FrameTimeProbeStage.Done) return 1f;
            if (!Running) return 0f;
            var perWindow = _discard + _samples.Length;
            var done = Stage == FrameTimeProbeStage.Settling ? _frame : _settle + _window * perWindow + _frame;
            return Math.Clamp((float)done / Math.Max(1, _settle + _windows.Length * perWindow), 0f, 1f);
        }
    }

    /// <summary>
    /// Whether window <paramref name="window"/> (0-based, two per pair) runs with the feature on: pair 0 is off then on,
    /// pair 1 on then off, and so on.
    /// </summary>
    public static bool IsOnWindow(int window) => (window / 2 % 2 == 0) == (window % 2 == 1);

    /// <summary>Starts (or restarts) a run measuring the frame time delta, remembering the feature's current state to restore at the end.</summary>
    public void Start() => Start(FrameTimeProbeMode.FrameTime);

    /// <summary>
    /// Starts (or restarts) a run in <paramref name="mode"/>, remembering the feature's current state to restore at the
    /// end. In <see cref="FrameTimeProbeMode.GpuTime"/> the caller passes <see cref="Step"/> the GPU time of
    /// <see cref="Passes"/> in each completed frame (<see cref="FrameTimeProbes"/> does).
    /// </summary>
    /// <exception cref="ArgumentException"><see cref="FrameTimeProbeMode.GpuTime"/> without <see cref="Passes"/>.</exception>
    public void Start(FrameTimeProbeMode mode)
    {
        if (mode == FrameTimeProbeMode.GpuTime && Passes.Length == 0)
            throw new ArgumentException($"The probe of '{Feature}' names no passes to time on the GPU.", nameof(mode));
        if (Running) _set(_original);
        Mode = mode;
        _original = _get();
        var windows = 2 * Settings.Pairs;
        if (_samples.Length != Settings.WindowFrames) _samples = new double[Settings.WindowFrames];
        if (_windows.Length != windows) _windows = new double[windows];
        if (_scratch.Length != Settings.Pairs) _scratch = new double[Settings.Pairs];
        Result = null;
        _window = _frame = _recorded = 0;
        (_settle, _discard) = (Settings.SettleFrames, Settings.DiscardFrames);
        Stage = FrameTimeProbeStage.Settling;
        if (_settle == 0) BeginWindow();
    }

    /// <summary>Stops a run early and puts the feature back as it was. Does nothing when not running.</summary>
    public void Cancel()
    {
        if (!Running) return;
        _set(_original);
        Stage = FrameTimeProbeStage.Cancelled;
    }

    /// <summary>
    /// Advances the run by one frame. Call it once per frame, before the frame's work, with the time the previous frame
    /// took (in <see cref="FrameTimeProbeMode.GpuTime"/>: once per completed frame, with its passes' GPU time). Does
    /// nothing unless running.
    /// </summary>
    /// <param name="frameMilliseconds">The previous frame's time (or GPU time) in milliseconds.</param>
    public void Step(double frameMilliseconds)
    {
        switch (Stage)
        {
            case FrameTimeProbeStage.Settling:
                if (++_frame >= _settle) BeginWindow();
                return;
            case FrameTimeProbeStage.Measuring:
                if (++_frame <= _discard) return;
                _samples[_recorded++] = frameMilliseconds;
                if (_recorded < _samples.Length) return;
                _windows[_window++] = Median(_samples);
                if (_window < _windows.Length) BeginWindow();
                else Finish();
                return;
            default:
                return;
        }
    }

    private void BeginWindow()
    {
        Stage = FrameTimeProbeStage.Measuring;
        _frame = _recorded = 0;
        _set(IsOnWindow(_window));
    }

    private void Finish()
    {
        _set(_original);
        var pairs = _windows.Length / 2; // as sized by Start: Settings may have changed since
        // Each pair's delta (on − off), then the median of the on and of the off windows.
        for (var p = 0; p < pairs; p++)
        {
            double a = _windows[2 * p], b = _windows[2 * p + 1];
            _scratch[p] = IsOnWindow(2 * p) ? a - b : b - a;
        }
        var delta = Median(_scratch);
        for (var p = 0; p < pairs; p++) _scratch[p] = Math.Abs(_scratch[p] - delta);
        var spread = Median(_scratch);
        for (var p = 0; p < pairs; p++) _scratch[p] = _windows[IsOnWindow(2 * p) ? 2 * p : 2 * p + 1];
        var on = Median(_scratch);
        for (var p = 0; p < pairs; p++) _scratch[p] = _windows[IsOnWindow(2 * p) ? 2 * p + 1 : 2 * p];
        var off = Median(_scratch);
        Result = new FrameTimeProbeResult(Feature, delta, spread, on, off, pairs, _samples.Length, Mode);
        Stage = FrameTimeProbeStage.Done;
    }

    /// <summary>The median of <paramref name="values"/> (sorted in place; the mean of the middle two for an even count).</summary>
    internal static double Median(double[] values)
    {
        Array.Sort(values);
        var n = values.Length;
        return n == 0 ? 0 : n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) * 0.5;
    }
}

/// <summary>
/// Runs <see cref="FrameTimeProbe"/>s in a client app (a resource, added by <see cref="FrameTimeProbePlugin"/>): steps the
/// running probe at the start of each frame with <see cref="Time.RealDelta"/> or, in
/// <see cref="FrameTimeProbeMode.GpuTime"/>, once per completed frame with the GPU time of its passes
/// (<see cref="GpuPassTimings"/>), and while it runs turns v-sync and the frame cap off
/// (<see cref="FrameTimeProbeSettings.DisableVSync"/>), restoring the window's settings afterwards. One probe runs at a time.
/// </summary>
public sealed class FrameTimeProbes
{
    private readonly Window? _window;
    private readonly GpuPassTimings? _timings;
    private bool _vsync;
    private int _targetFps;
    private bool _overrode;
    private long _gpuFrame;

    internal FrameTimeProbes(Window? window, GpuPassTimings? timings = null) => (_window, _timings) = (window, timings);

    /// <summary>
    /// The mode <see cref="Start"/> would run <paramref name="probe"/> in now: <see cref="FrameTimeProbeMode.GpuTime"/> when
    /// it names passes, prefers it (<see cref="FrameTimeProbeSettings.PreferGpuTime"/>) and the device times graph passes;
    /// else <see cref="FrameTimeProbeMode.FrameTime"/>.
    /// </summary>
    public FrameTimeProbeMode ModeFor(FrameTimeProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return probe.Passes.Length > 0 && probe.Settings.PreferGpuTime && _timings is { Supported: true }
            ? FrameTimeProbeMode.GpuTime
            : FrameTimeProbeMode.FrameTime;
    }

    /// <summary>The probe that is running, or the last one that ran; null before the first.</summary>
    public FrameTimeProbe? Current { get; private set; }

    /// <summary>True while a probe runs.</summary>
    public bool Running => Current?.Running == true;

    /// <summary>Starts <paramref name="probe"/>, cancelling one that is still running.</summary>
    public void Start(FrameTimeProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        if (Running) Cancel();
        Current = probe;
        probe.Start(ModeFor(probe));
        _gpuFrame = _timings?.Frames ?? 0;
        if (probe.Settings.DisableVSync && _window != null)
        {
            (_vsync, _targetFps, _overrode) = (_window.VSync, _window.TargetFps, true);
            _window.VSync = false;
            _window.TargetFps = 0;
        }
    }

    /// <summary>Cancels the running probe (its feature goes back as it was) and restores the window's v-sync.</summary>
    public void Cancel()
    {
        Current?.Cancel();
        Restore();
    }

    /// <summary>
    /// Steps the running probe with one frame's time; <see cref="FrameTimeProbePlugin"/>'s system calls it. In
    /// <see cref="FrameTimeProbeMode.GpuTime"/> the probe instead steps once per frame <see cref="GpuPassTimings"/> recorded
    /// since, with that frame's GPU time of its passes (0 when none ran). Once the probe stops (finished, or cancelled
    /// directly with <see cref="FrameTimeProbe.Cancel"/>), restores v-sync and the frame cap.
    /// </summary>
    /// <param name="frameMilliseconds">The previous frame's time in milliseconds.</param>
    public void Step(double frameMilliseconds)
    {
        if (Current is not { } probe) return;
        if (probe.Running && probe.Mode == FrameTimeProbeMode.GpuTime)
        {
            if (_timings != null && _timings.Frames != _gpuFrame)
            {
                _gpuFrame = _timings.Frames;
                var gpu = _timings.Last(probe.Passes);
                probe.Step(double.IsNaN(gpu) ? 0 : gpu);
            }
        }
        else if (probe.Running) probe.Step(frameMilliseconds);
        if (!probe.Running) Restore(); // finished, or cancelled on the probe itself: the window's settings come back
    }

    private void Restore()
    {
        if (!_overrode || _window == null) return;
        _overrode = false;
        _window.VSync = _vsync;
        _window.TargetFps = _targetFps;
    }
}

/// <summary>
/// Adds <see cref="FrameTimeProbes"/> (the A/B probe runner, D-076 D4) and the system that steps it in
/// <see cref="Phase.First"/>, and <see cref="GpuPassTimingsPlugin"/> when <see cref="GpuPassTimings"/> isn't there yet
/// (the probe's GPU mode, D-077 D9). Optional: a game that measures nothing leaves it out. Add it after the client
/// plugin, so it finds the <see cref="Window"/>.
/// </summary>
public sealed class FrameTimeProbePlugin : IPlugin
{
    /// <inheritdoc/>
    public void Build(App app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!app.Resources.TryGet<GpuPassTimings>(out _)) app.AddPlugin(new GpuPassTimingsPlugin());
        var probes = app.Resources.Insert(new FrameTimeProbes(app.Resources.TryGet<Window>(out var window) ? window : null, app.Resources.Get<GpuPassTimings>()));
        var time = app.Time;
        app.AddSystem(Phase.First, new ActionSystem(() => probes.Step(time.RealDelta * 1000.0)), SystemOrder.Engine + 10);
    }
}
