namespace Yeti.Timing;

/// <summary>
/// Easing curves for <see cref="Tweens"/>: the standard Penner set. <c>In</c> starts slow, <c>Out</c> ends slow,
/// <c>InOut</c> does both. Evaluate one with <see cref="Easing.Evaluate"/>.
/// </summary>
public enum Ease
{
    /// <summary>Constant speed.</summary>
    Linear,
    /// <summary>t².</summary>
    QuadIn,
    /// <summary>Mirror of <see cref="QuadIn"/>.</summary>
    QuadOut,
    /// <summary><see cref="QuadIn"/> then <see cref="QuadOut"/>.</summary>
    QuadInOut,
    /// <summary>t³.</summary>
    CubicIn,
    /// <summary>Mirror of <see cref="CubicIn"/>.</summary>
    CubicOut,
    /// <summary><see cref="CubicIn"/> then <see cref="CubicOut"/>.</summary>
    CubicInOut,
    /// <summary>A quarter sine wave.</summary>
    SineIn,
    /// <summary>Mirror of <see cref="SineIn"/>.</summary>
    SineOut,
    /// <summary><see cref="SineIn"/> then <see cref="SineOut"/>.</summary>
    SineInOut,
    /// <summary>2^(10(t-1)): very slow start, sharp finish.</summary>
    ExpoIn,
    /// <summary>Mirror of <see cref="ExpoIn"/>.</summary>
    ExpoOut,
    /// <summary><see cref="ExpoIn"/> then <see cref="ExpoOut"/>.</summary>
    ExpoInOut,
    /// <summary>Pulls back slightly (below 0) before moving.</summary>
    BackIn,
    /// <summary>Overshoots slightly (above 1) and settles.</summary>
    BackOut,
    /// <summary><see cref="BackIn"/> then <see cref="BackOut"/>.</summary>
    BackInOut,
    /// <summary>A growing spring oscillation at the start.</summary>
    ElasticIn,
    /// <summary>A decaying spring oscillation at the end.</summary>
    ElasticOut,
    /// <summary><see cref="ElasticIn"/> then <see cref="ElasticOut"/>.</summary>
    ElasticInOut,
    /// <summary>Bounces at the start.</summary>
    BounceIn,
    /// <summary>Bounces at the end, like a dropped ball.</summary>
    BounceOut,
    /// <summary><see cref="BounceIn"/> then <see cref="BounceOut"/>.</summary>
    BounceInOut,
}

/// <summary>Evaluates <see cref="Ease"/> curves. Allocation-free.</summary>
public static class Easing
{
    private const float Back = 1.70158f;
    private const float BackInOut = Back * 1.525f;
    private const float ElasticPeriod = 2f * MathF.PI / 3f;
    private const float ElasticInOutPeriod = 2f * MathF.PI / 4.5f;

    /// <summary>
    /// Maps linear progress <paramref name="t"/> (clamped to 0..1) through <paramref name="ease"/>. Every curve gives 0
    /// at 0 and 1 at 1; Back and Elastic go outside 0..1 in between.
    /// </summary>
    public static float Evaluate(this Ease ease, float t)
    {
        if (!(t > 0f)) return 0f; // also NaN
        if (t >= 1f) return 1f;
        switch (ease)
        {
            case Ease.Linear: return t;
            case Ease.QuadIn: return t * t;
            case Ease.QuadOut: return 1f - (1f - t) * (1f - t);
            case Ease.QuadInOut: return t < 0.5f ? 2f * t * t : 1f - Sq(-2f * t + 2f) / 2f;
            case Ease.CubicIn: return t * t * t;
            case Ease.CubicOut: return 1f - Cube(1f - t);
            case Ease.CubicInOut: return t < 0.5f ? 4f * t * t * t : 1f - Cube(-2f * t + 2f) / 2f;
            case Ease.SineIn: return 1f - MathF.Cos(t * MathF.PI / 2f);
            case Ease.SineOut: return MathF.Sin(t * MathF.PI / 2f);
            case Ease.SineInOut: return -(MathF.Cos(MathF.PI * t) - 1f) / 2f;
            case Ease.ExpoIn: return MathF.Pow(2f, 10f * t - 10f);
            case Ease.ExpoOut: return 1f - MathF.Pow(2f, -10f * t);
            case Ease.ExpoInOut:
                return t < 0.5f ? MathF.Pow(2f, 20f * t - 10f) / 2f : (2f - MathF.Pow(2f, -20f * t + 10f)) / 2f;
            case Ease.BackIn: return (Back + 1f) * t * t * t - Back * t * t;
            case Ease.BackOut: return 1f + (Back + 1f) * Cube(t - 1f) + Back * Sq(t - 1f);
            case Ease.BackInOut:
                return t < 0.5f
                    ? Sq(2f * t) * ((BackInOut + 1f) * 2f * t - BackInOut) / 2f
                    : (Sq(2f * t - 2f) * ((BackInOut + 1f) * (t * 2f - 2f) + BackInOut) + 2f) / 2f;
            case Ease.ElasticIn: return -MathF.Pow(2f, 10f * t - 10f) * MathF.Sin((t * 10f - 10.75f) * ElasticPeriod);
            case Ease.ElasticOut: return MathF.Pow(2f, -10f * t) * MathF.Sin((t * 10f - 0.75f) * ElasticPeriod) + 1f;
            case Ease.ElasticInOut:
                return t < 0.5f
                    ? -(MathF.Pow(2f, 20f * t - 10f) * MathF.Sin((20f * t - 11.125f) * ElasticInOutPeriod)) / 2f
                    : MathF.Pow(2f, -20f * t + 10f) * MathF.Sin((20f * t - 11.125f) * ElasticInOutPeriod) / 2f + 1f;
            case Ease.BounceIn: return 1f - BounceOut(1f - t);
            case Ease.BounceOut: return BounceOut(t);
            case Ease.BounceInOut:
                return t < 0.5f ? (1f - BounceOut(1f - 2f * t)) / 2f : (1f + BounceOut(2f * t - 1f)) / 2f;
            default: return t;
        }
    }

    private static float Sq(float x) => x * x;
    private static float Cube(float x) => x * x * x;

    private static float BounceOut(float t)
    {
        const float n = 7.5625f, d = 2.75f;
        if (t < 1f / d) return n * t * t;
        if (t < 2f / d) { t -= 1.5f / d; return n * t * t + 0.75f; }
        if (t < 2.5f / d) { t -= 2.25f / d; return n * t * t + 0.9375f; }
        t -= 2.625f / d;
        return n * t * t + 0.984375f;
    }
}
