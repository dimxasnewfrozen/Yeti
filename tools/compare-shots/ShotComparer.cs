namespace Yeti.Tools.CompareShots;

/// <summary>The result of comparing two images.</summary>
/// <param name="SameSize">False when the sizes differ; the other numbers are then 0.</param>
/// <param name="Pixels">Pixels compared.</param>
/// <param name="DifferentPixels">Pixels with any channel different.</param>
/// <param name="MaxDifference">Largest absolute difference of one channel (0..255).</param>
/// <param name="MeanDifference">Mean absolute difference over every channel of every pixel (0..255).</param>
internal readonly record struct ShotDiff(bool SameSize, long Pixels, long DifferentPixels, int MaxDifference, double MeanDifference)
{
    /// <summary>Fraction of pixels that differ (0..1).</summary>
    public double DifferentFraction => Pixels == 0 ? 0 : (double)DifferentPixels / Pixels;

    /// <summary>
    /// Passes when the images are identical, or when no channel differs by more than <paramref name="tolerance"/> and
    /// at most <paramref name="maxFraction"/> of the pixels differ at all.
    /// </summary>
    public bool Passes(int tolerance, double maxFraction) =>
        SameSize && (DifferentPixels == 0 || (MaxDifference <= tolerance && DifferentFraction <= maxFraction));
}

/// <summary>Per-pixel comparison of two RGBA images (alpha included).</summary>
internal static class ShotComparer
{
    public static ShotDiff Compare(RgbaImage expected, RgbaImage actual, RgbaImage? diff = null)
    {
        if (expected.Width != actual.Width || expected.Height != actual.Height) return new ShotDiff(false, 0, 0, 0, 0);
        var a = expected.Pixels;
        var b = actual.Pixels;
        long different = 0, sum = 0;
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
            if (diff != null)
            {
                // Unchanged pixels as a dim grey copy of the expected image; changed ones in red, brighter for bigger changes.
                var o = diff.Pixels;
                if (pixelMax == 0)
                {
                    var grey = (byte)((a[i] * 77 + a[i + 1] * 150 + a[i + 2] * 29) >> 10);
                    o[i] = o[i + 1] = o[i + 2] = grey;
                }
                else
                {
                    o[i] = (byte)Math.Min(255, 128 + pixelMax * 4);
                    o[i + 1] = o[i + 2] = 0;
                }
                o[i + 3] = 255;
            }
        }
        long pixels = a.Length / 4;
        return new ShotDiff(true, pixels, different, max, a.Length == 0 ? 0 : (double)sum / a.Length);
    }
}
