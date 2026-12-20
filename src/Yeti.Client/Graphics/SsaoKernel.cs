using System.Numerics;

namespace Yeti.Graphics;

/// <summary>The SSAO sample kernel and rotation noise: pure and seeded, so every run (and every test) gets the same ones.</summary>
internal static class SsaoKernel
{
    /// <summary>The kernel's size; <see cref="AmbientOcclusion.Samples"/> uses its first N samples.</summary>
    public const int MaxSamples = 64;

    /// <summary>The rotation noise tile's side.</summary>
    public const int NoiseSize = 4;

    /// <summary>The fixed seed of the built-in kernel.</summary>
    public const int Seed = 1817;

    /// <summary>
    /// Fills <paramref name="kernel"/> with sample offsets in the unit hemisphere around +Z (z ≥ 0, length ≤ 1), denser
    /// near the centre: sample i is scaled by lerp(0.1, 1, (i / n)²). Any prefix is a spread of near and far samples.
    /// </summary>
    public static void Generate(Span<Vector3> kernel, int seed)
    {
        var random = new XorShift(seed);
        for (var i = 0; i < kernel.Length; i++)
        {
            Vector3 v;
            do
            {
                v = new Vector3(random.Next() * 2f - 1f, random.Next() * 2f - 1f, random.Next());
            }
            while (v.LengthSquared() is < 1e-4f or > 1f); // inside the unit hemisphere, not at its centre
            v = Vector3.Normalize(v) * random.Next();
            // Interleave scales: i spreads over the whole 0..1 range at every prefix length (bit-reversed order).
            var t = Reverse(i, kernel.Length);
            v *= 0.1f + 0.9f * t * t;
            kernel[i] = v;
        }
    }

    /// <summary>Fills <paramref name="noise"/> with random unit rotations in the XY plane.</summary>
    public static void Noise(Span<Vector2> noise, int seed)
    {
        var random = new XorShift(seed);
        for (var i = 0; i < noise.Length; i++)
        {
            var angle = random.Next() * MathF.Tau;
            noise[i] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        }
    }

    /// <summary>Index <paramref name="i"/> of <paramref name="n"/> in bit-reversed (van der Corput) order, as a fraction 0..1.</summary>
    internal static float Reverse(int i, int n)
    {
        if (n <= 1) return 0f;
        var x = (uint)i;
        var result = 0f;
        var weight = 0.5f;
        while (x != 0)
        {
            if ((x & 1) != 0) result += weight;
            x >>= 1;
            weight *= 0.5f;
        }
        return result;
    }

    /// <summary>A tiny deterministic generator (xorshift32), independent of the runtime's <see cref="Random"/>.</summary>
    private struct XorShift(int seed)
    {
        private uint _state = seed == 0 ? 0x9E3779B9u : (uint)seed;

        /// <summary>A float in [0, 1).</summary>
        public float Next()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return (_state >> 8) * (1f / 16777216f);
        }
    }
}
