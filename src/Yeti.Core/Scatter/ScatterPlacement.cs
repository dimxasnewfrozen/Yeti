using System.Numerics;
using Yeti.Terrains;

namespace Yeti.Scatter;

/// <summary>
/// The rules one brush dab follows when placing instances (<see cref="ScatterPlacement.Place"/>): how many, how far
/// apart, how they are turned and scaled, and which surfaces they accept. Every field has a documented default; create
/// it with <c>new ScatterBrushSettings()</c> to get them.
/// </summary>
public struct ScatterBrushSettings
{
    /// <summary>The brush radius in meters. Default 4.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>The target number of instances per square meter inside the brush. A dab adds only what is missing, so painting over an area again doesn't pile up. Default 0.05 (one per 20 m²).</summary>
    [Range(0)]
    public float Density;

    /// <summary>The smallest distance between two instances on the XZ plane, in meters, counting the ones already there. 0 for none. Default 1.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Spacing;

    /// <summary>How much random yaw (turn about the up axis), in degrees: 0 keeps them all facing the same way, 360 any way. Default 360.</summary>
    [Range(0, 360), Unit(FieldUnit.Degrees)]
    public float RandomYaw;

    /// <summary>The smallest random uniform scale. Default 0.8.</summary>
    [Range(0)]
    public float ScaleMin;

    /// <summary>The largest random uniform scale. Default 1.2.</summary>
    [Range(0)]
    public float ScaleMax;

    /// <summary>How far the instance's up axis leans to the surface normal: 0 stays upright (trees), 1 follows the surface (rocks, debris). Default 0.</summary>
    [Range(0, 1)]
    public float AlignToNormal;

    /// <summary>The flattest surface accepted: its angle from horizontal, in degrees. Default 0.</summary>
    [Range(0, 90), Unit(FieldUnit.Degrees)]
    public float SlopeMin;

    /// <summary>The steepest surface accepted, in degrees. Default 35.</summary>
    [Range(0, 90), Unit(FieldUnit.Degrees)]
    public float SlopeMax;

    /// <summary>The lowest surface height accepted (world Y, meters). Default negative infinity.</summary>
    [Unit(FieldUnit.Meters)]
    public float HeightMin;

    /// <summary>The highest surface height accepted. Default positive infinity.</summary>
    [Unit(FieldUnit.Meters)]
    public float HeightMax;

    /// <summary>Moves each instance along its up axis after placing it, in meters (negative sinks it into the ground). Default 0.</summary>
    [Unit(FieldUnit.Meters)]
    public float Offset;

    /// <summary>Creates the defaults listed on each field.</summary>
    public ScatterBrushSettings()
    {
        Radius = 4f;
        Density = 0.05f;
        Spacing = 1f;
        RandomYaw = 360f;
        ScaleMin = 0.8f;
        ScaleMax = 1.2f;
        SlopeMax = 35f;
        HeightMin = float.NegativeInfinity;
        HeightMax = float.PositiveInfinity;
    }
}

/// <summary>
/// Finds the surface under a point for <see cref="ScatterPlacement"/>: the highest surface point at (<paramref name="xz"/>.X,
/// <paramref name="xz"/>.Y) and its normal. Return false where there is no surface (the candidate is skipped).
/// </summary>
public delegate bool ScatterSurfaceProbe(Vector2 xz, out Vector3 point, out Vector3 normal);

/// <summary>A prototype the brush may place, with its relative <see cref="Weight"/>.</summary>
/// <param name="Prototype">The prototype index.</param>
/// <param name="Weight">Its relative chance (0 never picks it).</param>
public readonly record struct ScatterChoice(int Prototype, float Weight);

/// <summary>
/// Small, fast, seedable random numbers (SplitMix64) that give the same sequence on every platform and .NET version,
/// so scatter placement is reproducible from a seed. A struct: copy it to fork a sequence.
/// </summary>
public struct ScatterRandom
{
    private ulong _state;

    /// <summary>Starts a sequence from <paramref name="seed"/>.</summary>
    public ScatterRandom(ulong seed) => _state = seed;

    /// <summary>The next 64 random bits.</summary>
    public ulong NextUInt64()
    {
        var z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>A float in [0, 1).</summary>
    public float NextFloat() => (NextUInt64() >> 40) * (1f / (1UL << 24));

    /// <summary>A float in [<paramref name="min"/>, <paramref name="max"/>).</summary>
    public float Range(float min, float max) => min + (max - min) * NextFloat();
}

/// <summary>
/// Pure scatter placement: the rules of a brush dab, deterministic for a seed, with no GPU and no physics. The editor's
/// scatter brush calls it with a probe that raycasts the scene; games can call it to scatter procedurally (with a probe
/// that samples their terrain).
/// </summary>
public static class ScatterPlacement
{
    /// <summary>
    /// Places instances for one dab of the brush at <paramref name="center"/> (its XZ; the height comes from the probe)
    /// and adds them to <paramref name="output"/> (not to <paramref name="existing"/>). Returns how many were placed.
    /// </summary>
    /// <param name="center">The brush center.</param>
    /// <param name="settings">The brush rules.</param>
    /// <param name="choices">The prototypes to pick from, by weight. Empty places nothing.</param>
    /// <param name="random">The random sequence; it advances.</param>
    /// <param name="probe">Finds the surface under a candidate point.</param>
    /// <param name="existing">The instances already placed, counted against the density and the spacing; null for none.</param>
    /// <param name="output">Receives the new instances.</param>
    /// <remarks>
    /// The dab aims for <c>Density × π × Radius²</c> instances in the circle. It subtracts the instances already there,
    /// then tries up to 4 random points per missing instance (uniform in the disk), skipping points the probe misses,
    /// whose slope or height is outside the limits, or that are closer than <see cref="ScatterBrushSettings.Spacing"/>
    /// to another instance.
    /// </remarks>
    public static int Place(Vector3 center, in ScatterBrushSettings settings, ReadOnlySpan<ScatterChoice> choices, ref ScatterRandom random,
        ScatterSurfaceProbe probe, ScatterData? existing, List<ScatterInstance> output)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(output);
        var radius = settings.Radius;
        if (!(radius > 0) || !(settings.Density > 0) || !float.IsFinite(radius)) return 0;
        var totalWeight = 0f;
        foreach (var choice in choices)
            if (choice.Weight > 0) totalWeight += choice.Weight;
        if (!(totalWeight > 0)) return 0;

        var target = (int)MathF.Round(settings.Density * MathF.PI * radius * radius);
        var already = 0;
        if (existing != null) // only the prototypes this dab places count against its density
            foreach (var item in existing.Near(center, radius))
                if (Chosen(choices, item.Prototype)) already++;
        var first = output.Count;
        var missing = Math.Min(target - already, 100_000);
        if (missing <= 0) return 0;
        var spacing = MathF.Max(0f, settings.Spacing);
        var cosMin = MathF.Cos(Math.Clamp(settings.SlopeMax, 0f, 90f) * (MathF.PI / 180f)); // steeper → smaller normal.Y
        var cosMax = MathF.Cos(Math.Clamp(settings.SlopeMin, 0f, 90f) * (MathF.PI / 180f));
        var placed = 0;
        for (var attempt = 0; attempt < missing * 4 && placed < missing; attempt++)
        {
            // Uniform in the disk: sqrt of a uniform radius.
            var r = radius * MathF.Sqrt(random.NextFloat());
            var a = random.NextFloat() * MathF.Tau;
            var xz = new Vector2(center.X + r * MathF.Cos(a), center.Z + r * MathF.Sin(a));
            // Draw the rest of this candidate's numbers now, so a rejected candidate doesn't shift the next one's.
            var pick = random.NextFloat() * totalWeight;
            var yaw = (random.NextFloat() - 0.5f) * Math.Clamp(settings.RandomYaw, 0f, 360f) * (MathF.PI / 180f);
            var scale = random.Range(MathF.Min(settings.ScaleMin, settings.ScaleMax), MathF.Max(settings.ScaleMin, settings.ScaleMax));
            if (!probe(xz, out var point, out var normal)) continue;
            if (!Accepts(point, normal, settings, cosMin, cosMax)) continue;
            if (spacing > 0 && (existing?.AnyWithin(point, spacing) == true || NearAny(output, first, point, spacing))) continue;
            var rotation = Orientation(yaw, normal, settings.AlignToNormal);
            if (settings.Offset != 0) point += Vector3.Transform(Vector3.UnitY, rotation) * (settings.Offset * scale);
            output.Add(new ScatterInstance(point, rotation, scale > 0 ? scale : 1f, Pick(choices, pick)));
            placed++;
        }
        return placed;
    }

    /// <summary>
    /// A probe that places onto every <see cref="Terrain"/> in the world: the ground height under the point from
    /// <see cref="TerrainQueries.SampleHeight(Vector3, out float)"/> (the same triangles collision uses) and the smooth
    /// normal there. It misses where no terrain covers the point. Create it once and reuse it: it allocates only here.
    /// </summary>
    /// <example>
    /// <code>
    /// var probe = ScatterPlacement.OnTerrain(app.Resources.Get&lt;TerrainQueries&gt;());
    /// ScatterPlacement.Place(center, rules, choices, ref random, probe, data, placed);
    /// </code>
    /// </example>
    public static ScatterSurfaceProbe OnTerrain(TerrainQueries terrains)
    {
        ArgumentNullException.ThrowIfNull(terrains);
        return (Vector2 xz, out Vector3 point, out Vector3 normal) =>
        {
            var at = new Vector3(xz.X, 0f, xz.Y);
            if (!terrains.SampleHeight(at, out var height, out var terrain) || !terrains.TryGetData(terrain, out var data))
            {
                point = normal = default;
                return false;
            }
            point = at with { Y = height };
            var local = at - Terrain.GetOrigin(terrain);
            normal = data.SampleNormal(local.X, local.Z);
            return true;
        };
    }

    /// <summary>
    /// A probe that places onto one terrain's <paramref name="data"/> whose corner is at <paramref name="origin"/> (world
    /// space), with no world: for tools and offline generation. It misses outside the terrain.
    /// </summary>
    public static ScatterSurfaceProbe OnTerrain(TerrainData data, Vector3 origin)
    {
        ArgumentNullException.ThrowIfNull(data);
        return (Vector2 xz, out Vector3 point, out Vector3 normal) =>
        {
            float x = xz.X - origin.X, z = xz.Y - origin.Z;
            if (!(x >= 0 && z >= 0 && x <= data.Size.X && z <= data.Size.Y))
            {
                point = normal = default;
                return false;
            }
            point = new Vector3(xz.X, data.SampleHeight(x, z) + origin.Y, xz.Y);
            normal = data.SampleNormal(x, z);
            return true;
        };
    }

    /// <summary>Whether a surface point passes the slope and height limits (<paramref name="cosMin"/>/<paramref name="cosMax"/>: the normal's Y bounds).</summary>
    internal static bool Accepts(Vector3 point, Vector3 normal, in ScatterBrushSettings settings, float cosMin, float cosMax)
    {
        if (!(point.Y >= settings.HeightMin) || !(point.Y <= settings.HeightMax)) return false;
        var length = normal.Length();
        if (!(length > 1e-6f)) return false;
        var up = normal.Y / length; // cos of the slope angle
        return up >= cosMin - 1e-5f && up <= cosMax + 1e-5f;
    }

    /// <summary>The slope of a surface normal, in degrees from horizontal (0 flat, 90 a wall).</summary>
    public static float SlopeDegrees(Vector3 normal)
    {
        var length = normal.Length();
        return length > 1e-6f ? MathF.Acos(Math.Clamp(normal.Y / length, -1f, 1f)) * (180f / MathF.PI) : 90f;
    }

    /// <summary>A yaw about world up, then leaned by <paramref name="align"/> (0..1) from up toward <paramref name="normal"/>.</summary>
    public static Quaternion Orientation(float yaw, Vector3 normal, float align)
    {
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        align = Math.Clamp(align, 0f, 1f);
        if (align <= 0 || !(normal.LengthSquared() > 1e-12f)) return turn;
        var n = Vector3.Normalize(normal);
        var target = Vector3.Normalize(Vector3.Lerp(Vector3.UnitY, n, align));
        var axis = Vector3.Cross(Vector3.UnitY, target);
        var sin = axis.Length();
        if (sin < 1e-6f) return target.Y >= 0 ? turn : Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI) * turn;
        var lean = Quaternion.CreateFromAxisAngle(axis / sin, MathF.Atan2(sin, target.Y));
        return Quaternion.Normalize(lean * turn); // yaw first, then lean (Concatenate order: turn, then lean)
    }

    private static bool Chosen(ReadOnlySpan<ScatterChoice> choices, int prototype)
    {
        foreach (var choice in choices)
            if (choice.Prototype == prototype && choice.Weight > 0) return true;
        return false;
    }

    private static bool NearAny(List<ScatterInstance> list, int from, Vector3 point, float spacing)
    {
        var s2 = spacing * spacing;
        for (var i = from; i < list.Count; i++)
        {
            var d = list[i].Position - point;
            if (d.X * d.X + d.Z * d.Z < s2) return true;
        }
        return false;
    }

    private static int Pick(ReadOnlySpan<ScatterChoice> choices, float pick)
    {
        var last = 0;
        foreach (var choice in choices)
        {
            if (!(choice.Weight > 0)) continue;
            last = choice.Prototype;
            if (pick < choice.Weight) return choice.Prototype;
            pick -= choice.Weight;
        }
        return last;
    }
}
