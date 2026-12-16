namespace Yeti;

/// <summary>Frame and simulation timing. Available as an app resource.</summary>
/// <remarks>
/// <para>
/// Each frame the runner passes a real (wall-clock) delta to <see cref="App.Update"/>. It is clamped
/// to <see cref="AppConfig.MaxFrameDelta"/> (<see cref="RealDelta"/>), then multiplied by
/// <see cref="Scale"/>, or replaced by 0 while <see cref="Paused"/>, to give <see cref="Delta"/>.
/// The fixed-step accumulator advances by <see cref="Delta"/>, so scaling and pausing slow down or
/// stop <see cref="Phase.FixedUpdate"/> as well.
/// </para>
/// <para>
/// While paused, the variable phases (First, PreUpdate, Update, PostUpdate, Render, RenderUI) still
/// run with <see cref="Delta"/> = 0, so menus, UI and input keep working; no fixed steps run
/// (except one per <see cref="StepOnce"/>), and <see cref="FixedAlpha"/> stays frozen so
/// interpolated rendering does not move.
/// </para>
/// </remarks>
public sealed class Time
{
    private double _scale = 1;

    internal Time(double fixedDelta) => FixedDelta = fixedDelta;

    /// <summary>
    /// Scaled seconds since the previous frame: the clamped real delta × <see cref="Scale"/>,
    /// or 0 while <see cref="Paused"/>. Variable-rate systems receive it as <see cref="GameSystem.Delta"/>.
    /// </summary>
    public double Delta { get; internal set; }

    /// <summary>Scaled seconds since startup, summed from <see cref="Delta"/>. Does not advance while paused.</summary>
    public double Elapsed { get; internal set; }

    /// <summary>
    /// Unscaled seconds since the previous frame, still clamped to <see cref="AppConfig.MaxFrameDelta"/>.
    /// Unaffected by <see cref="Scale"/> and <see cref="Paused"/>; use it for UI animation and menus.
    /// </summary>
    public double RealDelta { get; internal set; }

    /// <summary>Unscaled seconds since startup, summed from <see cref="RealDelta"/>.</summary>
    public double RealElapsed { get; internal set; }

    /// <summary>
    /// Time scale applied to <see cref="Delta"/> and to the fixed-step accumulator. 1 is normal speed,
    /// 0.5 is half speed (half as many fixed steps), 0 freezes the simulation like a pause.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative, NaN or infinite.</exception>
    public double Scale
    {
        get => _scale;
        set
        {
            if (!double.IsFinite(value) || value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Time scale must be a finite, non-negative number.");
            _scale = value;
        }
    }

    /// <summary>
    /// When true, <see cref="Delta"/> is 0, no fixed steps run (see <see cref="StepOnce"/>) and
    /// <see cref="FixedAlpha"/> is frozen. Variable phases still run so UI and input keep working.
    /// Input edges that happen on a paused frame without a step are dropped for fixed-step readers
    /// (<see cref="Input.InputAction.WasPressedFixed"/>), so pause-menu input never leaks into gameplay;
    /// the per-frame <see cref="Input.InputAction.WasPressed"/> still reports them.
    /// </summary>
    public bool Paused { get; set; }

    /// <summary>True when <see cref="StepOnce"/> was called and the next update has not consumed it yet.</summary>
    public bool StepRequested { get; private set; }

    /// <summary>
    /// While <see cref="Paused"/>, makes the next <see cref="App.Update"/> run exactly one fixed step
    /// (frame-by-frame debugging). The request is consumed by the next update; it has no effect
    /// when that update is not paused.
    /// </summary>
    public void StepOnce() => StepRequested = true;

    /// <summary>Consumes a pending <see cref="StepOnce"/> request.</summary>
    internal bool ConsumeStep()
    {
        var requested = StepRequested;
        StepRequested = false;
        return requested;
    }

    /// <summary>Seconds per fixed step.</summary>
    public double FixedDelta { get; }

    /// <summary>Simulated seconds, advanced in <see cref="FixedDelta"/> steps.</summary>
    public double FixedElapsed { get; internal set; }

    /// <summary>
    /// How far between the last and next fixed step the frame is (0..1).
    /// Renderers use it to interpolate simulation state. Frozen while <see cref="Paused"/>.
    /// </summary>
    public double FixedAlpha { get; internal set; }

    /// <summary>Number of frames updated. Counts paused frames too.</summary>
    public long Frame { get; internal set; }

    /// <summary>Number of fixed steps simulated. Doubles as the network tick.</summary>
    public long FixedTick { get; internal set; }

    /// <summary>
    /// Whether the current frame counted as paused: <see cref="Paused"/> was true at its start, became
    /// true before its fixed steps, or became true during them. Set before <see cref="Phase.Update"/>.
    /// Input uses it to drop fixed-step edges from paused frames, even if a menu unpauses mid-frame.
    /// </summary>
    internal bool PausedThisFrame { get; set; }

    /// <summary>Fixed steps run during the current frame.</summary>
    public int FixedStepsThisFrame { get; internal set; }
}
