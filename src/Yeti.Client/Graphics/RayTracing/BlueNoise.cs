namespace Yeti.Graphics;

/// <summary>
/// A tileable blue-noise rank map (M23b B2), built deterministically by Ulichney's void-and-cluster method: every value
/// 0..size²-1 appears once, and pixels of nearby ranks lie far apart, so thresholding or offsetting it gives even,
/// clump-free sample patterns. The ray-traced effects read it as a 64×64 RGBA8 texture whose four channels are the map at
/// four toroidal offsets (decorrelated sequences), and step it each frame by the R2 sequence (spatiotemporal blue noise).
/// Pure and allocation-free after construction.
/// </summary>
internal static class BlueNoise
{
    /// <summary>The texture's side in pixels.</summary>
    public const int Size = 64;

    /// <summary>The seed of the initial pattern (fixed: the map is part of the engine's look).</summary>
    public const uint Seed = 0x9E3779B9u;

    /// <summary>The Gaussian's sigma, in pixels, that measures clustering (Ulichney's 1.5).</summary>
    private const float Sigma = 1.5f;

    /// <summary>The R2 sequence's steps (Roberts 2018): the per-frame offsets of the two channels a ray sample uses.</summary>
    public const float R2X = 0.7548776662f, R2Y = 0.5698402910f;

    /// <summary>The toroidal offsets of the texture's four channels.</summary>
    public static readonly (int X, int Y)[] ChannelOffsets = [(0, 0), (32, 32), (16, 48), (48, 16)];

    /// <summary>
    /// The rank of each pixel of a <paramref name="size"/>×<paramref name="size"/> tile (row-major), 0..size²-1, each
    /// once. Deterministic for a <paramref name="seed"/>.
    /// </summary>
    public static int[] Ranks(int size = Size, uint seed = Seed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 4);
        var n = size * size;
        var lut = Gaussian(size);
        var pattern = new bool[n];
        var energy = new float[n];
        var ranks = new int[n];

        // An initial pattern of about a tenth of the pixels, then relaxed: move the tightest cluster into the largest void
        // until they are the same pixel.
        var ones = Math.Max(1, n / 10);
        var state = seed == 0 ? 1u : seed;
        for (var placed = 0; placed < ones;)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            var p = (int)(state % (uint)n);
            if (pattern[p]) continue;
            pattern[p] = true;
            Splat(energy, lut, size, p, 1f);
            placed++;
        }
        for (var guard = 0; guard < n * 4; guard++)
        {
            var cluster = Extreme(energy, pattern, wantOnes: true, max: true);
            pattern[cluster] = false;
            Splat(energy, lut, size, cluster, -1f);
            var void_ = Extreme(energy, pattern, wantOnes: false, max: false);
            pattern[void_] = true;
            Splat(energy, lut, size, void_, 1f);
            if (void_ == cluster) break;
        }

        // Phase 1: rank the initial pattern's pixels: the tightest cluster is removed first and takes the highest rank.
        var work = (bool[])pattern.Clone();
        var workEnergy = (float[])energy.Clone();
        for (var rank = ones - 1; rank >= 0; rank--)
        {
            var cluster = Extreme(workEnergy, work, wantOnes: true, max: true);
            work[cluster] = false;
            Splat(workEnergy, lut, size, cluster, -1f);
            ranks[cluster] = rank;
        }

        // Phase 2 and 3: fill the largest void, one rank at a time, until every pixel has one.
        for (var rank = ones; rank < n; rank++)
        {
            var void_ = Extreme(energy, pattern, wantOnes: false, max: false);
            pattern[void_] = true;
            Splat(energy, lut, size, void_, 1f);
            ranks[void_] = rank;
        }
        return ranks;
    }

    /// <summary>
    /// The 64×64 RGBA8 texels the effects sample (row-major, 4 bytes each): each channel the rank map at one of
    /// <see cref="ChannelOffsets"/>, scaled to 0..255.
    /// </summary>
    public static byte[] Texels()
    {
        var ranks = Ranks();
        var n = Size * Size;
        var texels = new byte[n * 4];
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                for (var c = 0; c < 4; c++)
                {
                    var (ox, oy) = ChannelOffsets[c];
                    var rank = ranks[((y + oy) % Size) * Size + (x + ox) % Size];
                    texels[(y * Size + x) * 4 + c] = (byte)(rank * 256 / n);
                }
        return texels;
    }

    /// <summary>
    /// The sample a shader takes at frame <paramref name="frame"/> from a texel value <paramref name="value"/> (0..1) and
    /// R2 step <paramref name="step"/>: <c>fract(value + frame * step)</c>. Mirrors yeti_rt.glsl's yetiRtNoise.
    /// </summary>
    public static float Sample(float value, long frame, float step)
    {
        var f = value + (frame % 1_000_003) * (double)step;
        return (float)(f - Math.Floor(f));
    }

    /// <summary>A toroidal Gaussian of every offset (dx, dy) in a tile, row-major.</summary>
    private static float[] Gaussian(int size)
    {
        var lut = new float[size * size];
        var k = 1f / (2f * Sigma * Sigma);
        for (var dy = 0; dy < size; dy++)
            for (var dx = 0; dx < size; dx++)
            {
                var x = Math.Min(dx, size - dx);
                var y = Math.Min(dy, size - dy);
                lut[dy * size + dx] = MathF.Exp(-(x * x + y * y) * k);
            }
        return lut;
    }

    /// <summary>Adds <paramref name="sign"/> times pixel <paramref name="p"/>'s Gaussian to every pixel's energy.</summary>
    private static void Splat(float[] energy, float[] lut, int size, int p, float sign)
    {
        int px = p % size, py = p / size;
        for (var y = 0; y < size; y++)
        {
            var dy = (y - py + size) % size;
            var row = y * size;
            var lutRow = dy * size;
            for (var x = 0; x < size; x++)
                energy[row + x] += sign * lut[lutRow + (x - px + size) % size];
        }
    }

    /// <summary>The pixel with the largest (<paramref name="max"/>) or smallest energy among the ones (or the zeros); the first on ties.</summary>
    private static int Extreme(float[] energy, bool[] pattern, bool wantOnes, bool max)
    {
        var best = -1;
        var value = 0f;
        for (var i = 0; i < energy.Length; i++)
        {
            if (pattern[i] != wantOnes) continue;
            var e = energy[i];
            if (best < 0 || (max ? e > value : e < value))
            {
                best = i;
                value = e;
            }
        }
        return best;
    }
}
