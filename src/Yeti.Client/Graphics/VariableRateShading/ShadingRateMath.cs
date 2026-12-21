using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The rate image's heuristics (M23b B4), pure so the tests drive them; vrs_rate.comp mirrors them per tile. Levels are
/// log2 of a fragment's side on one axis: 0 (1 pixel), 1 (2), 2 (4).
/// </summary>
internal static class ShadingRateMath
{
    /// <summary>Flags of the kernel's sources (the parameters' <c>flags</c>).</summary>
    public const uint ContrastFlag = 1, MotionFlag = 2, FogFlag = 4, EdgesFlag = 8, BiasFlag = 16, DebugFlag = 32, HdrFlag = 64;

    /// <summary>
    /// The contrast threshold at <paramref name="aggressiveness"/> (0..1): the share of a tile's brightness a coarser
    /// rate's estimated error may reach, 0.2 % to 2 %.
    /// </summary>
    public static float ContrastThreshold(float aggressiveness) => 0.002f + 0.018f * Math.Clamp(aggressiveness, 0f, 1f);

    /// <summary>The motion, in pixels per frame, that counts as fast at <paramref name="aggressiveness"/>: 24 down to 6.</summary>
    public static float MotionPixels(float aggressiveness) => 24f - 18f * Math.Clamp(aggressiveness, 0f, 1f);

    /// <summary>The fog transmittance under which a tile goes to the next rate, at <paramref name="aggressiveness"/>: 15 % up to 45 % (and 40 % of that for the one after).</summary>
    public static float FogTransmittance(float aggressiveness) => 0.15f + 0.3f * Math.Clamp(aggressiveness, 0f, 1f);

    /// <summary>A perceptual luminance, 0..1: the Rec. 709 luminance of <paramref name="r"/>, <paramref name="g"/>, <paramref name="b"/>, tone-mapped (Reinhard) and gamma-encoded when <paramref name="hdr"/> (a linear scene buffer).</summary>
    public static float Luma(float r, float g, float b, bool hdr)
    {
        var l = MathF.Max(0f, 0.2126f * r + 0.7152f * g + 0.0722f * b);
        return hdr ? MathF.Pow(l / (1f + l), 1f / 2.2f) : MathF.Min(l, 1f);
    }

    /// <summary>
    /// The contrast level on one axis: a tile whose mean absolute luminance step to the next pixel along that axis is
    /// <paramref name="gradient"/>, mean luminance <paramref name="luma"/>. Half rate repeats a value over 2 pixels, an error
    /// of about half a step; quarter rate about 2.13 times that (Yang et al. 2019). A rate is allowed while its error stays
    /// under <paramref name="threshold"/> × (luma + 0.05) × <paramref name="motionScale"/> (Weber's law, relaxed by motion).
    /// </summary>
    public static int ContrastLevel(float gradient, float luma, float threshold, float motionScale)
    {
        var tolerance = threshold * (MathF.Max(luma, 0f) + 0.05f) * MathF.Max(motionScale, 1f);
        var half = 0.5f * MathF.Max(gradient, 0f);
        if (!(half < tolerance)) return 0;
        return 2.13f * half < tolerance ? 2 : 1;
    }

    /// <summary>
    /// A tile's gradient on one axis for <see cref="ContrastLevel"/>: the mean step, or a quarter of the largest where that
    /// is more, so one sharp edge (a silhouette, a window frame) keeps an otherwise smooth tile at full rate.
    /// </summary>
    public static float TileGradient(float mean, float largest) => MathF.Max(mean, 0.25f * largest);

    /// <summary>How much motion relaxes the contrast test: 1 + speed / <paramref name="motionPixels"/> (speed in pixels per frame).</summary>
    public static float MotionScale(float speed, float motionPixels) => 1f + MathF.Max(speed, 0f) / MathF.Max(motionPixels, 1e-3f);

    /// <summary>The motion level: 1 from <paramref name="motionPixels"/> per frame, 2 from four times that.</summary>
    public static int MotionLevel(float speed, float motionPixels) => speed >= 4f * motionPixels ? 2 : speed >= motionPixels ? 1 : 0;

    /// <summary>
    /// The fog level: 1 under <paramref name="threshold"/> transmittance, 2 under 40 % of it; 0 for a tile with a
    /// <paramref name="sharpEdge"/> (<see cref="SharpEdge"/>), which shows through the fog.
    /// </summary>
    public static int FogLevel(float transmittance, float threshold, bool sharpEdge = false) =>
        sharpEdge ? 0 : transmittance < 0.4f * threshold ? 2 : transmittance < threshold ? 1 : 0;

    /// <summary>Whether a tile's largest luminance step (<paramref name="largest"/>, either axis) is a sharp edge: a quarter of it alone fails the contrast test without motion.</summary>
    public static bool SharpEdge(float largest, float luma, float threshold) => ContrastLevel(0.25f * largest, luma, threshold, 1f) == 0;

    /// <summary>
    /// The screen-edge level of a tile centred at viewport uv (<paramref name="u"/>, <paramref name="v"/>, 0..1): its distance
    /// from the centre as a share of the distance to a corner; 1 past <paramref name="start"/>, 2 halfway from there to the corner.
    /// </summary>
    public static int EdgeLevel(float u, float v, float start)
    {
        float x = 2f * u - 1f, y = 2f * v - 1f;
        var r = MathF.Sqrt((x * x + y * y) * 0.5f);
        if (!(r > start)) return 0;
        return r > start + 0.5f * (1f - start) ? 2 : 1;
    }

    /// <summary>
    /// The tile's rate from the per-axis levels: each axis the coarsest of its sources plus the game's
    /// <paramref name="bias"/>, clamped to 0..<paramref name="max"/>; then an axis at most one level coarser than the other
    /// by lowering the coarser one (4×1 and 1×4 aren't among the rates every device has).
    /// </summary>
    public static ShadingRate Combine(int x, int y, int bias, int max)
    {
        max = Math.Clamp(max, 0, 2);
        x = Math.Clamp(x + bias, 0, max);
        y = Math.Clamp(y + bias, 0, max);
        x = Math.Min(x, y + 1);
        y = Math.Min(y, x + 1);
        return ShadingRates.FromLog2(x, y);
    }

    /// <summary>The level of <paramref name="level"/> (0, 1, 2).</summary>
    public static int LevelOf(ShadingRateLevel level) => level switch
    {
        ShadingRateLevel.Rate4x4 => 2,
        ShadingRateLevel.Rate2x2 => 1,
        _ => 0,
    };

    /// <summary>The debug view's colour of <paramref name="rate"/> (RGBA): clear at 1×1, blue for 2×1 and 1×2, green 2×2, yellow 4×2 and 2×4, red 4×4.</summary>
    public static (byte R, byte G, byte B, byte A) DebugColor(ShadingRate rate) => rate switch
    {
        ShadingRate.Rate1x1 => (0, 0, 0, 0),
        ShadingRate.Rate1x2 or ShadingRate.Rate2x1 => (40, 110, 255, 110),
        ShadingRate.Rate2x2 => (40, 220, 60, 110),
        ShadingRate.Rate2x4 or ShadingRate.Rate4x2 => (255, 220, 40, 120),
        _ => (255, 40, 40, 130),
    };
}
