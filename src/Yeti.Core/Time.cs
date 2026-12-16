namespace Yeti;

/// <summary>Frame and simulation timing. Available as an app resource.</summary>
public sealed class Time
{
    internal Time(double fixedDelta) => FixedDelta = fixedDelta;

    /// <summary>Seconds since the previous frame (clamped).</summary>
    public double Delta { get; internal set; }

    /// <summary>Seconds since startup, summed from <see cref="Delta"/>.</summary>
    public double Elapsed { get; internal set; }

    /// <summary>Seconds per fixed step.</summary>
    public double FixedDelta { get; }

    /// <summary>Simulated seconds, advanced in <see cref="FixedDelta"/> steps.</summary>
    public double FixedElapsed { get; internal set; }

    /// <summary>
    /// How far between the last and next fixed step the frame is (0..1).
    /// Renderers use it to interpolate simulation state.
    /// </summary>
    public double FixedAlpha { get; internal set; }

    /// <summary>Number of frames updated.</summary>
    public long Frame { get; internal set; }

    /// <summary>Number of fixed steps simulated. Doubles as the network tick.</summary>
    public long FixedTick { get; internal set; }

    /// <summary>Fixed steps run during the current frame.</summary>
    public int FixedStepsThisFrame { get; internal set; }
}
