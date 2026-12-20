namespace Yeti.Tools.CompareShots;

/// <summary>The result of comparing two images.</summary>
/// <param name="SameSize">False when the sizes differ; the other numbers are then 0.</param>
/// <param name="Pixels">Pixels compared.</param>
/// <param name="DifferentPixels">Pixels with any channel different.</param>
/// <param name="MaxDifference">Largest absolute difference of one channel (0..255).</param>
/// <param name="MeanDifference">Mean absolute difference over every channel of every pixel (0..255).</param>
/// <param name="OverThreshold">Pixels with a channel that differs by more than the comparison's threshold (<see cref="ShotComparer.Compare"/>).</param>
/// <param name="WorstBlockFraction">The largest fraction (0..1) of one 8×8 block's pixels that are over the threshold.</param>
internal readonly record struct ShotDiff(bool SameSize, long Pixels, long DifferentPixels, int MaxDifference, double MeanDifference,
    long OverThreshold = 0, double WorstBlockFraction = 0)
{
    /// <summary>Fraction of pixels that differ (0..1).</summary>
    public double DifferentFraction => Pixels == 0 ? 0 : (double)DifferentPixels / Pixels;

    /// <summary>Fraction of pixels over the threshold (0..1).</summary>
    public double OverThresholdFraction => Pixels == 0 ? 0 : (double)OverThreshold / Pixels;

    /// <summary>
    /// Passes when the images are identical, or when no channel differs by more than <paramref name="tolerance"/> and
    /// at most <paramref name="maxFraction"/> of the pixels differ at all.
    /// </summary>
    public bool Passes(int tolerance, double maxFraction) =>
        SameSize && (DifferentPixels == 0 || (MaxDifference <= tolerance && DifferentFraction <= maxFraction));

    /// <summary>Passes <paramref name="rule"/> (the numbers must come from a comparison with its threshold).</summary>
    public bool Passes(CrossBackendRule rule) =>
        SameSize && OverThresholdFraction <= rule.MaxOverFraction && MeanDifference <= rule.MaxMean && WorstBlockFraction <= rule.MaxBlockFraction;
}

/// <summary>
/// The cross-backend match rule (docs/design/sdl3-backend.md 7.2, D-074), for the same scene and frame captured on two
/// backends on one machine: at most <see cref="MaxOverFraction"/> of the pixels differ by more than
/// <see cref="Threshold"/> LSB in a channel, the mean absolute difference is at most <see cref="MaxMean"/> LSB, and no
/// 8×8 block has more than <see cref="MaxBlockFraction"/> of its pixels over the threshold (a missing object or a moved
/// glyph that the global numbers would average away).
/// </summary>
internal readonly record struct CrossBackendRule(int Threshold, double MaxOverFraction, double MaxMean, double MaxBlockFraction)
{
    /// <summary>The M20 rule: 3 LSB, 0.5 %, 0.5 LSB, 25 %.</summary>
    public static CrossBackendRule Default => new(3, 0.005, 0.5, 0.25);
}

/// <summary>Per-pixel comparison of two RGBA images (alpha included).</summary>
internal static class ShotComparer
{
    /// <summary>The side of the square blocks <see cref="ShotDiff.WorstBlockFraction"/> is measured over.</summary>
    public const int Block = 8;

    /// <summary>
    /// Compares two images. <paramref name="threshold"/> sets what counts as over it (<see cref="ShotDiff.OverThreshold"/>,
    /// the block numbers) and, when above 0, how <paramref name="diff"/> draws changes: over it in red, brighter for bigger
    /// ones; at or under it in dark blue. With 0 every change is red.
    /// </summary>
    public static ShotDiff Compare(RgbaImage expected, RgbaImage actual, RgbaImage? diff = null, int threshold = 0)
    {
        if (expected.Width != actual.Width || expected.Height != actual.Height) return new ShotDiff(false, 0, 0, 0, 0);
        var a = expected.Pixels;
        var b = actual.Pixels;
        var width = expected.Width;
        var blocksX = (width + Block - 1) / Block;
        var blocksY = (expected.Height + Block - 1) / Block;
        var blockOver = new int[blocksX * blocksY];
        long different = 0, over = 0, sum = 0;
        var max = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            var pixelMax = 0;
            for (var c = 0; c < 4; c++)
            {
                var d = Math.Abs(a[i + c] - b[i + c]);
                sum += d;
                if (d > pixelMax) pixelMax = d;
            }
            if (pixelMax > 0) different++;
            if (pixelMax > max) max = pixelMax;
            if (pixelMax > threshold)
            {
                over++;
                var p = i / 4;
                blockOver[p / width / Block * blocksX + p % width / Block]++;
            }
            if (diff != null)
            {
                // Unchanged pixels as a dim grey copy of the expected image; changed ones in red, brighter for bigger
                // changes (or dark blue when within the threshold).
                var o = diff.Pixels;
                if (pixelMax == 0)
                {
                    var grey = (byte)((a[i] * 77 + a[i + 1] * 150 + a[i + 2] * 29) >> 10);
                    o[i] = o[i + 1] = o[i + 2] = grey;
                }
                else if (pixelMax <= threshold)
                {
                    o[i] = o[i + 1] = 0;
                    o[i + 2] = 160;
                }
                else
                {
                    o[i] = (byte)Math.Min(255, 128 + pixelMax * 4);
                    o[i + 1] = o[i + 2] = 0;
                }
                o[i + 3] = 255;
            }
        }
        var worstBlock = 0.0;
        for (var by = 0; by < blocksY; by++)
            for (var bx = 0; bx < blocksX; bx++)
            {
                var count = blockOver[by * blocksX + bx];
                if (count == 0) continue;
                var size = Math.Min(Block, width - bx * Block) * Math.Min(Block, expected.Height - by * Block);
                worstBlock = Math.Max(worstBlock, (double)count / size);
            }
        long pixels = a.Length / 4;
        return new ShotDiff(true, pixels, different, max, a.Length == 0 ? 0 : (double)sum / a.Length, over, worstBlock);
    }
}
