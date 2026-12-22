using System.Numerics;

namespace Yeti.Graphics;

/// <summary>A point or spot light gathered for the frame, in world space, before per-camera selection.</summary>
internal struct LightData
{
    public Vector3 Position, Color, Direction;
    public float Range, Intensity;

    /// <summary>Spot lights: (cos inner, cos outer) of the cone; unused for point lights.</summary>
    public Vector2 Cone;

    /// <summary>Whether the light wants to cast shadows (<see cref="PointLight.CastShadows"/>, <see cref="SpotLight.CastShadows"/>).</summary>
    public bool CastShadows;

    /// <summary>Whether it is a spot light (M22 S5: clustered lighting keeps both kinds in one list).</summary>
    public bool Spot;
}

/// <summary>
/// Picks each camera's point and spot lights: the strongest ones whose range reaches into the view. Pure (no GPU, no
/// allocation), so the choice can be tested without a window.
/// </summary>
internal static class LightSelection
{
    /// <summary>
    /// How much a light matters to a camera at <paramref name="eye"/>: its intensity, falling off with the squared
    /// distance measured in light ranges. Higher wins.
    /// </summary>
    public static float Score(in LightData light, Vector3 eye) =>
        light.Intensity / (1f + Vector3.DistanceSquared(light.Position, eye) / (light.Range * light.Range));

    /// <summary>
    /// Keeps the best <c>picked.Length</c> lights of <paramref name="all"/> whose range sphere touches
    /// <paramref name="frustum"/>, writing their indices into <paramref name="picked"/> best first (ties keep gather
    /// order) and their scores into <paramref name="scores"/>. Returns how many were picked. Insertion into a small
    /// array: the light limits are small.
    /// </summary>
    public static int Select(ReadOnlySpan<LightData> all, in Frustum frustum, Vector3 eye, Span<int> picked, Span<float> scores)
    {
        var max = Math.Min(picked.Length, scores.Length);
        if (max == 0) return 0;
        var count = 0;
        for (var i = 0; i < all.Length; i++)
        {
            ref readonly var light = ref all[i];
            if (!frustum.Intersects(light.Position, light.Range)) continue;
            Insert(i, Score(light, eye), max, ref count, picked, scores);
        }
        return count;
    }

    /// <summary>
    /// Puts light <paramref name="index"/> among the best <paramref name="max"/> picked so far (<paramref name="picked"/> and
    /// <paramref name="scores"/>, best first; ties keep the order of insertion), dropping the worst when full.
    /// </summary>
    public static void Insert(int index, float score, int max, ref int count, Span<int> picked, Span<float> scores)
    {
        if (count == max && score <= scores[count - 1]) return;
        var j = count < max ? count++ : count - 1;
        while (j > 0 && scores[j - 1] < score)
        {
            scores[j] = scores[j - 1];
            picked[j] = picked[j - 1];
            j--;
        }
        scores[j] = score;
        picked[j] = index;
    }

    /// <summary>
    /// Moves the first <paramref name="maxShadowed"/> shadow-casting lights of <paramref name="picked"/> (indices into
    /// <paramref name="all"/>, best first) to the front, keeping the order within both groups, so the shader can give
    /// light <c>i</c> shadow slot <c>i</c>. Returns how many lights get shadows. Casters past the limit stay where they
    /// were and light without shadows. No allocation (the light limits are small; at most 64 picked).
    /// </summary>
    public static int ShadowedFirst(ReadOnlySpan<LightData> all, Span<int> picked, int maxShadowed)
    {
        if (maxShadowed <= 0 || picked.IsEmpty) return 0;
        Span<int> rest = stackalloc int[Math.Min(picked.Length, 64)];
        int shadowed = 0, others = 0;
        for (var i = 0; i < picked.Length; i++)
        {
            var index = picked[i];
            if (shadowed < maxShadowed && all[index].CastShadows) picked[shadowed++] = index;
            else if (others < rest.Length) rest[others++] = index;
        }
        rest[..others].CopyTo(picked[shadowed..]);
        return shadowed;
    }

    /// <summary>
    /// A spot light's (cos inner, cos outer) from its angles in degrees: non-finite angles fall back to 30 (outer) and 0
    /// (inner), outer is clamped to 0.1..89 and inner to 0..outer, and the two cosines stay at least 1e-4 apart for the
    /// shader's smoothstep.
    /// </summary>
    public static Vector2 SpotCone(float innerAngle, float outerAngle)
    {
        var outer = Math.Clamp(float.IsFinite(outerAngle) ? outerAngle : 30f, 0.1f, 89f);
        var inner = Math.Clamp(float.IsFinite(innerAngle) ? innerAngle : 0f, 0f, outer);
        var cosOuter = MathF.Cos(outer * (MathF.PI / 180f));
        var cosInner = MathF.Cos(inner * (MathF.PI / 180f));
        if (cosInner - cosOuter < 1e-4f) cosInner = cosOuter + 1e-4f; // smoothstep needs edge0 != edge1
        return new Vector2(cosInner, cosOuter);
    }
}
