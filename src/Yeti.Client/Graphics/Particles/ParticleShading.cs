using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// The light and fog math of <see cref="ParticleLighting"/>: evaluated on the CPU once per particle (at its center)
/// and baked into the quad's vertex color, so particles keep their single batched draw and need no shader of their
/// own. Pure (no GPU, no allocation), so it is tested headless. Colors are linear 0..1 (and above, before the vertex
/// color clamps), matching the lit shader's light colors (color × intensity).
/// </summary>
internal static class ParticleShading
{
    /// <summary>
    /// The light reaching a camera-facing card at <paramref name="position"/> whose normal points at the camera:
    /// <paramref name="ambient"/>, plus each light's color times its half-Lambert term (0.5 + 0.5 n·l, so a light behind
    /// the card still gives half), with the lit shader's distance falloff for point and spot lights and its cone for spots.
    /// </summary>
    public static Vector3 Light(Vector3 position, Vector3 normal, Vector3 ambient,
        ReadOnlySpan<Vector3> directions, ReadOnlySpan<Vector3> directionalColors,
        ReadOnlySpan<LightData> points, ReadOnlySpan<int> pointIndices,
        ReadOnlySpan<LightData> spots, ReadOnlySpan<int> spotIndices)
    {
        var light = ambient;
        var count = Math.Min(directions.Length, directionalColors.Length);
        for (var i = 0; i < count; i++)
            light += directionalColors[i] * HalfLambert(-Vector3.Dot(normal, directions[i])); // directions are where light travels
        foreach (var index in pointIndices)
        {
            ref readonly var p = ref points[index];
            if (Falloff(p, position, normal, out var l) is var f and > 0) light += p.Color * (f * HalfLambert(Vector3.Dot(normal, l)));
        }
        foreach (var index in spotIndices)
        {
            ref readonly var s = ref spots[index];
            if (Falloff(s, position, normal, out var l) is not (var f and > 0)) continue;
            var cone = SmoothStep(s.Cone.Y, s.Cone.X, -Vector3.Dot(l, s.Direction));
            if (cone > 0) light += s.Color * (f * cone * HalfLambert(Vector3.Dot(normal, l)));
        }
        return light;
    }

    /// <summary>A wrapped diffuse term, 0..1: 1 facing the light, 0.5 edge-on, 0 facing away.</summary>
    public static float HalfLambert(float nDotL) => Math.Clamp(nDotL * 0.5f + 0.5f, 0f, 1f);

    /// <summary>The lit shader's smooth range falloff, (1 - x²)² with x the distance in ranges; outputs the unit direction to the light.</summary>
    private static float Falloff(in LightData light, Vector3 position, Vector3 normal, out Vector3 toLight)
    {
        var d = light.Position - position;
        var dist = d.Length();
        toLight = dist > 1e-5f ? d / dist : normal; // at the light itself: fully lit
        var x = Math.Clamp(dist / MathF.Max(light.Range, 1e-4f), 0f, 1f);
        var k = 1f - x * x;
        return k * k;
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>How clear of fog a point <paramref name="distance"/> from the camera is: 1 before <paramref name="start"/>, 0 from <paramref name="end"/> on, linear between (the lit shader's fog).</summary>
    public static float Visibility(float distance, float start, float end) =>
        Math.Clamp((end - distance) / MathF.Max(end - start, 1e-4f), 0f, 1f);

    /// <summary>
    /// Fogs a particle color (rgb and alpha, 0..1) by <paramref name="visibility"/>: alpha-blended particles mix towards
    /// <paramref name="fog"/> (as surfaces do), additive ones fade to nothing (adding fog color would brighten the fog).
    /// </summary>
    public static Vector4 ApplyFog(Vector4 color, float visibility, Vector3 fog, bool additive)
    {
        if (additive) return new Vector4(new Vector3(color.X, color.Y, color.Z) * visibility, color.W);
        var rgb = Vector3.Lerp(fog, new Vector3(color.X, color.Y, color.Z), visibility);
        return new Vector4(rgb, color.W);
    }

    /// <summary>
    /// Picks the lights of <paramref name="all"/> whose range reaches the sphere (<paramref name="center"/>,
    /// <paramref name="radius"/>), the strongest first by <see cref="LightSelection.Score"/> seen from the center, up to
    /// <c>picked.Length</c>. Returns how many.
    /// </summary>
    public static int Select(ReadOnlySpan<LightData> all, Vector3 center, float radius, Span<int> picked, Span<float> scores)
    {
        var max = Math.Min(picked.Length, scores.Length);
        if (max == 0) return 0;
        var count = 0;
        for (var i = 0; i < all.Length; i++)
        {
            ref readonly var light = ref all[i];
            var reach = light.Range + radius;
            if (Vector3.DistanceSquared(light.Position, center) > reach * reach) continue;
            var s = LightSelection.Score(light, center);
            if (count == max && s <= scores[count - 1]) continue;
            var j = count < max ? count++ : count - 1;
            while (j > 0 && scores[j - 1] < s)
            {
                scores[j] = scores[j - 1];
                picked[j] = picked[j - 1];
                j--;
            }
            scores[j] = s;
            picked[j] = i;
        }
        return count;
    }
}
