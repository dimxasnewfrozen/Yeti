using System.Numerics;

namespace Showcase;

/// <summary>One point of the tour: where the camera is and what it looks at (both as X, height above the ground, Z).</summary>
/// <param name="Time">Seconds since the tour started.</param>
/// <param name="Eye">The camera: X, meters above the ground, Z.</param>
/// <param name="Target">What it looks at: X, meters above the ground, Z.</param>
/// <param name="Day">The time-of-day slider, 0 (21:00) .. 1 (9:00).</param>
/// <param name="Walk">Whether the camera walks here (the grass bends away from it).</param>
internal readonly record struct TourKey(float Time, Vector3 Eye, Vector3 Target, float Day, bool Walk = false);

/// <summary>
/// The guided tour (<c>--tour</c>, the panel's Tour button): a fixed camera path from night to dawn for the pitch video.
/// Over the stream and its lanterns, down to the village and the campfire's embers, through the fireflies, a walk through
/// the meadow (the grass bends away), the spheres and the stream (screen-space reflections) as the sky brightens, and up
/// over the valley at dawn. Pure data and math: the same time always gives the same shot (<c>TourSystem</c> turns
/// it into a camera and the time of day).
/// </summary>
internal static class TourPath
{
    /// <summary>The keys, in time order. Heights are above the ground, so the path follows the terrain.</summary>
    public static readonly TourKey[] Keys =
    [
        new(0f, new(-2f, 9f, 80f), new(2f, 1.5f, 20f), 0.08f),      // 22:00, high over the stream: the lantern path
        new(9f, new(4f, 4f, 36f), new(16f, 1f, 14f), 0.12f),        // down towards the village
        new(17f, new(11f, 2.2f, 19f), new(16f, 0.8f, 14f), 0.16f),  // the campfire: flames, embers, smoke
        new(25f, new(28f, 2.5f, 26f), new(40f, 1.5f, 44f), 0.25f),  // the fireflies
        new(33f, new(40f, 1.7f, 40f), new(46f, 1.2f, 52f), 0.55f, Walk: true), // a walk through the meadow
        new(41f, new(44f, 1.7f, 48f), new(40f, 1f, 62f), 0.7f, Walk: true),
        new(49f, new(14f, 3f, 30f), new(10f, 1.2f, 22f), 0.76f),    // the spheres and the stream (SSR), first light
        new(57f, new(6f, 2.5f, 33f), new(10f, 1f, 22f), 0.8f),
        new(66f, new(-40f, 40f, 120f), new(10f, 5f, 0f), 0.875f),   // the valley at dawn, 7:30
        new(70f, new(-40f, 40f, 120f), new(10f, 5f, 0f), 0.875f),   // hold
    ];

    /// <summary>The tour's length in seconds.</summary>
    public static float Duration => Keys[^1].Time;

    /// <summary>The camera and time of day at <paramref name="time"/> seconds (clamped to the tour).</summary>
    public static TourKey Sample(float time)
    {
        time = Math.Clamp(time, 0f, Duration);
        var i = 0;
        while (i < Keys.Length - 2 && time >= Keys[i + 1].Time) i++;
        TourKey k0 = Keys[Math.Max(i - 1, 0)], k1 = Keys[i], k2 = Keys[i + 1], k3 = Keys[Math.Min(i + 2, Keys.Length - 1)];
        var t = Math.Clamp((time - k1.Time) / (k2.Time - k1.Time), 0f, 1f);
        var eased = t * t * (3f - 2f * t);
        return new TourKey(time, CatmullRom(k0.Eye, k1.Eye, k2.Eye, k3.Eye, t), CatmullRom(k0.Target, k1.Target, k2.Target, k3.Target, t),
            k1.Day + (k2.Day - k1.Day) * eased, k1.Walk && k2.Walk);
    }

    /// <summary>The camera's yaw (0 looks down -Z) and pitch, in radians, looking from <paramref name="eye"/> to <paramref name="target"/>.</summary>
    public static (float Yaw, float Pitch) Look(Vector3 eye, Vector3 target)
    {
        var d = target - eye;
        if (d.LengthSquared() < 1e-8f) return (0f, 0f);
        d = Vector3.Normalize(d);
        return (MathF.Atan2(-d.X, -d.Z), MathF.Asin(Math.Clamp(d.Y, -1f, 1f)));
    }

    private static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        float t2 = t * t, t3 = t2 * t;
        return 0.5f * (2f * p1 + (p2 - p0) * t + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 + (3f * p1 - p0 - 3f * p2 + p3) * t3);
    }
}

/// <summary>
/// The fixed shots for goldens (<c>--golden night|dawn|rain</c>, D-076 D5): each sets the time of day, the view, the
/// weather and the fireflies, hides the panel, and saves <c>showcase-&lt;name&gt;.png</c> at <see cref="Frames"/> with a
/// fixed frame time (<c>--smoke-frames</c>), so two runs show the same frame.
/// </summary>
/// <param name="Name">night, dawn or rain.</param>
/// <param name="Hour">The time of day (21..24 and 0..9).</param>
/// <param name="View">The starting view (<c>--view</c>).</param>
/// <param name="Rain">Whether it rains.</param>
/// <param name="Fireflies">Lit fireflies.</param>
/// <param name="Frames">The frame the screenshot is taken at.</param>
internal sealed record GoldenPreset(string Name, float Hour, string View, bool Rain, int Fireflies, int Frames)
{
    /// <summary>The three shots.</summary>
    public static readonly GoldenPreset[] All =
    [
        new("night", 23f, "huts", Rain: false, Fireflies: 600, Frames: 120),
        new("dawn", 6.75f, "valley", Rain: false, Fireflies: 0, Frames: 120),
        new("rain", 8f, "spheres", Rain: true, Fireflies: 0, Frames: 120),
    ];

    /// <summary>The screenshot's file name.</summary>
    public string Screenshot => $"showcase-{Name}.png";

    /// <summary>The preset called <paramref name="name"/>.</summary>
    /// <exception cref="ArgumentException">There is no such preset.</exception>
    public static GoldenPreset Parse(string name) =>
        Array.Find(All, p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"--golden takes night, dawn or rain, not '{name}'.", nameof(name));
}
