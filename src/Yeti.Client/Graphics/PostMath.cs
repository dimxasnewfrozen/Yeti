using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// The exposure math of <see cref="AutoExposure"/> (M22 S3), mirrored by the exposure shaders (exposure_*.frag,
/// exposure_*.comp) and checked by the unit tests. EV here is EV100, a reflected-light meter's reading:
/// <c>EV = log2(L · 100 / 12.5)</c>, so luminance 0.125 is EV 0 and each EV doubles the luminance.
/// </summary>
internal static class ExposureMath
{
    /// <summary>The luminance the metered average is brought to: middle grey, 18%.</summary>
    public const float MiddleGrey = 0.18f;

    /// <summary>The reflected-light meter constant K (ISO 2720), 12.5.</summary>
    public const float MeterConstant = 12.5f;

    /// <summary>Rec. 709 luminance weights of linear RGB.</summary>
    public static readonly Vector3 LuminanceWeights = new(0.2126f, 0.7152f, 0.0722f);

    /// <summary>The EV100 reading of a luminance (non-positive luminance reads as <paramref name="floorEv"/>).</summary>
    public static float LuminanceToEv(float luminance, float floorEv = -16f) =>
        luminance > 0f ? MathF.Max(MathF.Log2(luminance * 100f / MeterConstant), floorEv) : floorEv;

    /// <summary>The luminance an EV100 reading stands for.</summary>
    public static float EvToLuminance(float ev) => MathF.Pow(2f, ev) * MeterConstant / 100f;

    /// <summary>
    /// The linear exposure that brings a metered EV to middle grey, with <paramref name="compensation"/> EV on top:
    /// <c>0.18 / L(ev) · 2^compensation</c>.
    /// </summary>
    public static float ExposureForEv(float ev, float compensation) => MiddleGrey / EvToLuminance(ev) * MathF.Pow(2f, compensation);

    /// <summary>
    /// One frame of eye adaptation: moves <paramref name="current"/> towards <paramref name="target"/> (both EV)
    /// exponentially, with rate <paramref name="speedUp"/> (per second) when the scene got brighter (target above
    /// current) and <paramref name="speedDown"/> when it got darker. A rate of 0 or less, or a negative step, holds.
    /// </summary>
    public static float Adapt(float current, float target, float dt, float speedUp, float speedDown)
    {
        var speed = target > current ? speedUp : speedDown;
        if (!(dt > 0f) || !(speed > 0f)) return current;
        return current + (target - current) * (1f - MathF.Exp(-dt * speed));
    }

    /// <summary>
    /// The metering weight of a pixel at <paramref name="uv"/> (0..1 across the camera's viewport):
    /// 1 everywhere for <see cref="MeteringMode.Average"/>; for <see cref="MeteringMode.CentreWeighted"/>,
    /// <c>1 - smoothstep(0, 1, r)</c> with r the distance from the centre, 1 at the corners.
    /// </summary>
    public static float MeteringWeight(MeteringMode mode, Vector2 uv)
    {
        if (mode != MeteringMode.CentreWeighted) return 1f;
        var r = Math.Clamp((uv - new Vector2(0.5f)).Length() * MathF.Sqrt(2f), 0f, 1f);
        return 1f - r * r * (3f - 2f * r);
    }

    /// <summary>
    /// The histogram's mean EV, as exposure_adapt.comp computes it: bin i covers
    /// <c>minEv + (i + 0.5) · (maxEv - minEv) / bins</c>; the darkest <paramref name="low"/> and brightest
    /// 1 - <paramref name="high"/> of the weight are left out. An empty histogram returns <paramref name="fallback"/>.
    /// </summary>
    public static float HistogramMean(ReadOnlySpan<uint> bins, float minEv, float maxEv, float low, float high, float fallback)
    {
        double total = 0;
        foreach (var b in bins) total += b;
        if (total <= 0) return fallback;
        low = Math.Clamp(low, 0f, 1f);
        high = Math.Clamp(high, low, 1f);
        double from = total * low, to = total * high, seen = 0, sum = 0, weight = 0;
        var width = (maxEv - minEv) / bins.Length;
        for (var i = 0; i < bins.Length; i++)
        {
            double count = bins[i];
            // The part of this bin inside [from, to] of the cumulative weight.
            var take = Math.Max(0, Math.Min(seen + count, to) - Math.Max(seen, from));
            seen += count;
            if (take <= 0) continue;
            sum += take * (minEv + (i + 0.5) * width);
            weight += take;
        }
        return weight > 0 ? (float)(sum / weight) : fallback;
    }

    /// <summary>The histogram bin of an EV (clamped into the range), as exposure_histogram.comp bins it.</summary>
    public static int Bin(float ev, float minEv, float maxEv, int bins)
    {
        var t = (ev - minEv) / MathF.Max(maxEv - minEv, 1e-5f);
        return Math.Clamp((int)(t * bins), 0, bins - 1);
    }
}

/// <summary>
/// The tone-mapping curves of <see cref="ToneMapper"/>, mirrored by post_final.frag and checked by the unit tests. Each
/// maps linear (exposed) colour to linear display colour 0..1; the post stack then encodes it for the display.
/// </summary>
internal static class ToneMapMath
{
    /// <summary>Applies <paramref name="mode"/> to <paramref name="c"/>.</summary>
    public static Vector3 Apply(ToneMapper mode, Vector3 c) => mode switch
    {
        ToneMapper.Reinhard => c / (Vector3.One + c),
        ToneMapper.Aces => AcesNarkowicz(c),
        ToneMapper.AcesFitted => AcesFitted(c),
        ToneMapper.AgX => AgX(c),
        _ => c,
    };

    /// <summary>Narkowicz's single-curve fit of ACES (the pre-M22 <see cref="ToneMapper.Aces"/>).</summary>
    public static Vector3 AcesNarkowicz(Vector3 x)
    {
        const float a = 2.51f, b = 0.03f, c = 2.43f, d = 0.59f, e = 0.14f;
        return Vector3.Clamp(x * (a * x + new Vector3(b)) / (x * (c * x + new Vector3(d)) + new Vector3(e)), Vector3.Zero, Vector3.One);
    }

    /// <summary>
    /// Stephen Hill's fit of the ACES RRT and sRGB ODT, with the sRGB to AP1 (and back) matrices and the usual 1/0.6
    /// exposure bias, so mid grey lands near <see cref="ToneMapper.Aces"/>'s.
    /// </summary>
    public static Vector3 AcesFitted(Vector3 c)
    {
        c /= 0.6f;
        c = new Vector3(
            0.59719f * c.X + 0.35458f * c.Y + 0.04823f * c.Z,
            0.07600f * c.X + 0.90834f * c.Y + 0.01566f * c.Z,
            0.02840f * c.X + 0.13383f * c.Y + 0.83777f * c.Z);
        var a = c * (c + new Vector3(0.0245786f)) - new Vector3(0.000090537f);
        var b = c * (0.983729f * c + new Vector3(0.4329510f)) + new Vector3(0.238081f);
        c = a / b;
        c = new Vector3(
            1.60475f * c.X - 0.53108f * c.Y - 0.07367f * c.Z,
            -0.10208f * c.X + 1.10813f * c.Y - 0.00605f * c.Z,
            -0.00327f * c.X - 0.07276f * c.Y + 1.07602f * c.Z);
        return Vector3.Clamp(c, Vector3.Zero, Vector3.One);
    }

    /// <summary>The AgX log range (EV below and above middle grey) of the minimal AgX fit.</summary>
    internal const float AgxMinEv = -12.47393f, AgxMaxEv = 4.026069f;

    /// <summary>
    /// Troy Sobotka's AgX, as the widely used minimal fit (inset matrix, log2 encode over
    /// [<see cref="AgxMinEv"/>, <see cref="AgxMaxEv"/>], a 6th-order sigmoid polynomial, outset matrix), decoded to
    /// linear display colour with the 2.2 power it is designed for.
    /// </summary>
    public static Vector3 AgX(Vector3 c)
    {
        // The inset matrix (column-major in the GLSL: these are its rows).
        c = new Vector3(
            0.842479062253094f * c.X + 0.0784335999999992f * c.Y + 0.0792237451477643f * c.Z,
            0.0423282422610123f * c.X + 0.878468636469772f * c.Y + 0.0791661274605434f * c.Z,
            0.0423756549057051f * c.X + 0.0784336f * c.Y + 0.879142973793104f * c.Z);
        c = new Vector3(Encode(c.X), Encode(c.Y), Encode(c.Z));
        c = new Vector3(Contrast(c.X), Contrast(c.Y), Contrast(c.Z));
        c = new Vector3(
            1.19687900512017f * c.X - 0.0980208811401368f * c.Y - 0.0990297440797205f * c.Z,
            -0.0528968517574562f * c.X + 1.15190312990417f * c.Y - 0.0989611768448433f * c.Z,
            -0.0529716355144438f * c.X - 0.0980434501171241f * c.Y + 1.15107367264116f * c.Z);
        c = Vector3.Clamp(c, Vector3.Zero, Vector3.One);
        return new Vector3(MathF.Pow(c.X, 2.2f), MathF.Pow(c.Y, 2.2f), MathF.Pow(c.Z, 2.2f));

        static float Encode(float v) => (Math.Clamp(MathF.Log2(MathF.Max(v, 1e-10f)), AgxMinEv, AgxMaxEv) - AgxMinEv) / (AgxMaxEv - AgxMinEv);

        static float Contrast(float x)
        {
            float x2 = x * x, x4 = x2 * x2;
            return 15.5f * x4 * x2 - 40.14f * x4 * x + 31.96f * x4 - 6.868f * x2 * x + 0.4298f * x2 + 0.1191f * x - 0.00232f;
        }
    }

    /// <summary>The engine's display encoding of linear light (yetiToDisplay): a 2.2 power.</summary>
    public static Vector3 ToDisplay(Vector3 c) => new(MathF.Pow(MathF.Max(c.X, 0f), 1f / 2.2f), MathF.Pow(MathF.Max(c.Y, 0f), 1f / 2.2f), MathF.Pow(MathF.Max(c.Z, 0f), 1f / 2.2f));
}

/// <summary>The circle-of-confusion and GTAO arithmetic of the post stack (M22 S3), mirrored by the shaders.</summary>
internal static class PostLensMath
{
    /// <summary>
    /// The signed blur radius in pixels of a point at view distance <paramref name="z"/> (metres, positive) for
    /// <see cref="DepthOfField"/>: a thin lens of diameter <paramref name="aperture"/> focused at
    /// <paramref name="focus"/>, whose blur angle is <c>aperture · |1/z - 1/focus|</c>. Points within
    /// <paramref name="range"/> of the focus are sharp; the distance beyond the band counts. Negative in front of the
    /// focus, positive behind; capped at <paramref name="maxRadius"/> pixels. <paramref name="projectionY"/> is the
    /// projection's <c>M22</c> (1 / tan(fov/2)) and <paramref name="height"/> the viewport height in pixels.
    /// </summary>
    public static float CocPixels(float z, float focus, float range, float aperture, float projectionY, float height, float maxRadius)
    {
        focus = MathF.Max(focus, 1e-3f);
        z = MathF.Max(z, 1e-3f);
        var d = z - focus;
        d = MathF.Sign(d) * MathF.Max(MathF.Abs(d) - MathF.Max(range, 0f), 0f);
        var zb = focus + d;
        var angle = aperture * (1f / focus - 1f / zb); // positive behind the focus
        var radius = angle * projectionY * height * 0.25f;
        return Math.Clamp(radius, -maxRadius, maxRadius);
    }

    /// <summary>
    /// GTAO's cosine-weighted visibility of one slice side (Jimenez 2016, eq. 10, one arc): the horizon angle
    /// <paramref name="h"/> and the projected normal's angle <paramref name="n"/>, both from the view vector, in radians.
    /// A slice open on both sides (h = ±π/2 around n = 0) sums to 1.
    /// </summary>
    public static float GtaoArc(float h, float n) => 0.25f * (-MathF.Cos(2f * h - n) + MathF.Cos(n) + 2f * h * MathF.Sin(n));

    /// <summary>
    /// The GTAO slice direction angle of slice <paramref name="slice"/> of <paramref name="slices"/>, turned by the
    /// pixel's noise <paramref name="noise"/> (0..1): slices spread evenly over half a turn.
    /// </summary>
    public static float GtaoSliceAngle(int slice, int slices, float noise) => (slice + noise) / Math.Max(slices, 1) * MathF.PI;
}
