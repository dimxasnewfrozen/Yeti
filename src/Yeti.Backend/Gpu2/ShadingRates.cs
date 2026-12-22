namespace Yeti.Backend;

/// <summary>
/// A fragment size of variable-rate shading (M23b B4, D-077; <see cref="GpuFeatures2.VariableRateShading"/>): one fragment
/// shader invocation per Width×Height pixels. The values are Vulkan's encoding, <c>log2(width) &lt;&lt; 2 | log2(height)</c>,
/// which is also what a shading-rate image's texels hold.
/// </summary>
internal enum ShadingRate : byte
{
    /// <summary>Every pixel shaded (full rate).</summary>
    Rate1x1 = 0,

    /// <summary>One invocation per 1×2 pixels.</summary>
    Rate1x2 = 1,

    /// <summary>One invocation per 2×1 pixels.</summary>
    Rate2x1 = 4,

    /// <summary>One invocation per 2×2 pixels.</summary>
    Rate2x2 = 5,

    /// <summary>One invocation per 2×4 pixels.</summary>
    Rate2x4 = 6,

    /// <summary>One invocation per 4×2 pixels.</summary>
    Rate4x2 = 9,

    /// <summary>One invocation per 4×4 pixels.</summary>
    Rate4x4 = 10,
}

/// <summary>A set of <see cref="ShadingRate"/>s: bit <c>1 &lt;&lt; (int)rate</c> per rate.</summary>
[Flags]
internal enum ShadingRateSet : ushort
{
    /// <summary>None (no variable-rate shading).</summary>
    None = 0,

    /// <summary>1×1.</summary>
    Rate1x1 = 1 << ShadingRate.Rate1x1,

    /// <summary>1×2.</summary>
    Rate1x2 = 1 << ShadingRate.Rate1x2,

    /// <summary>2×1.</summary>
    Rate2x1 = 1 << ShadingRate.Rate2x1,

    /// <summary>2×2.</summary>
    Rate2x2 = 1 << ShadingRate.Rate2x2,

    /// <summary>2×4.</summary>
    Rate2x4 = 1 << ShadingRate.Rate2x4,

    /// <summary>4×2.</summary>
    Rate4x2 = 1 << ShadingRate.Rate4x2,

    /// <summary>4×4.</summary>
    Rate4x4 = 1 << ShadingRate.Rate4x4,

    /// <summary>The seven rates Vulkan's fragment shading rate defines for single-sampled targets.</summary>
    All = Rate1x1 | Rate1x2 | Rate2x1 | Rate2x2 | Rate2x4 | Rate4x2 | Rate4x4,
}

/// <summary>
/// How a draw's own rate (<see cref="ICommandEncoder.SetShadingRate"/>) and the pass's shading-rate image combine (the
/// second of Vulkan's two combiners; the first, with a primitive rate, always keeps the draw's).
/// </summary>
internal enum ShadingRateCombiner : byte
{
    /// <summary>The draw's rate; the image is ignored (text and anything that must stay sharp).</summary>
    Keep,

    /// <summary>The image's rate; the draw's is ignored.</summary>
    Replace,

    /// <summary>The finer of the two, per axis.</summary>
    Min,

    /// <summary>The coarser of the two, per axis (a draw's rate as a floor: the sky, particles). The device's default in a pass with an image.</summary>
    Max,
}

/// <summary>Helpers for <see cref="ShadingRate"/>.</summary>
internal static class ShadingRates
{
    /// <summary>A rate's fragment size in pixels.</summary>
    public static (int Width, int Height) Size(this ShadingRate rate) => (1 << ((int)rate >> 2 & 3), 1 << ((int)rate & 3));

    /// <summary>The rate whose fragment is 2^<paramref name="log2Width"/> × 2^<paramref name="log2Height"/> pixels (each 0..2).</summary>
    public static ShadingRate FromLog2(int log2Width, int log2Height) => (ShadingRate)(Math.Clamp(log2Width, 0, 2) << 2 | Math.Clamp(log2Height, 0, 2));

    /// <summary>"2x2" and so on.</summary>
    public static string Text(this ShadingRate rate)
    {
        var (w, h) = rate.Size();
        return $"{w}x{h}";
    }

    /// <summary>Whether <paramref name="set"/> holds <paramref name="rate"/>.</summary>
    public static bool Contains(this ShadingRateSet set, ShadingRate rate) => ((int)set & (1 << (int)rate)) != 0;

    /// <summary>
    /// The combiner a device applies for <paramref name="wanted"/>: <see cref="ShadingRateCombiner.Keep"/> in a pass without a
    /// shading-rate image (the draw's rate is all there is); without the non-trivial combiner operations
    /// (<paramref name="minMax"/> false), <see cref="ShadingRateCombiner.Min"/> and <see cref="ShadingRateCombiner.Max"/>
    /// become <see cref="ShadingRateCombiner.Replace"/> (the image wins; a draw's own rate is lost there).
    /// </summary>
    public static ShadingRateCombiner Effective(ShadingRateCombiner wanted, bool image, bool minMax) =>
        !image ? ShadingRateCombiner.Keep
        : wanted is ShadingRateCombiner.Min or ShadingRateCombiner.Max && !minMax ? ShadingRateCombiner.Replace
        : wanted;
}
