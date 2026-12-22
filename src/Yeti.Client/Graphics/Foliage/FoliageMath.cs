using System.Numerics;
using Yeti.Scatter;
using Yeti.Terrains;

namespace Yeti.Graphics;

/// <summary>
/// One foliage layer's placement inputs, resolved for a frame: the terrain, the rules in the form both paths
/// use, the tile grid and the prototype weights. <see cref="FoliageMath.Place"/> and foliage_place.comp read the same.
/// </summary>
internal sealed class FoliagePlacementRules
{
    public TerrainData Terrain = null!;
    public Vector3 Origin;
    public int SplatLayer = -1;
    public FoliageDensityMap? Map;
    public uint Seed;
    public float TileSize = 8f;
    /// <summary>Candidates per tile side.</summary>
    public int Cells = 1;
    /// <summary>The chance a candidate is kept before the density map and terrain layer.</summary>
    public float Acceptance = 1f;
    public float HeightMin = float.NegativeInfinity, HeightMax = float.PositiveInfinity;
    /// <summary>The bounds of a surface normal's Y (cosines of the steepest and flattest slopes).</summary>
    public float CosMin, CosMax = 1f;
    public float YawRange, ScaleMin = 1f, ScaleMax = 1f, Align, Offset;
    /// <summary>The prototypes' cumulative weights, normalized (the last is 1).</summary>
    public readonly float[] Pick = new float[FoliageLayer.MaxPrototypes];
    public int Prototypes;

    /// <summary>Fills the rules from a layer's <paramref name="rules"/>, at <paramref name="densityScale"/>.</summary>
    public void Set(in ScatterBrushSettings rules, float densityScale)
    {
        var density = MathF.Max(0f, float.IsFinite(rules.Density) ? rules.Density : 0f);
        Cells = FoliageMath.Cells(density, TileSize, densityScale);
        Acceptance = FoliageMath.Acceptance(density, TileSize, densityScale, Cells);
        HeightMin = rules.HeightMin;
        HeightMax = rules.HeightMax;
        CosMin = MathF.Cos(Math.Clamp(rules.SlopeMax, 0f, 90f) * (MathF.PI / 180f));
        CosMax = MathF.Cos(Math.Clamp(rules.SlopeMin, 0f, 90f) * (MathF.PI / 180f));
        YawRange = Math.Clamp(rules.RandomYaw, 0f, 360f) * (MathF.PI / 180f);
        ScaleMin = MathF.Min(rules.ScaleMin, rules.ScaleMax);
        ScaleMax = MathF.Max(rules.ScaleMin, rules.ScaleMax);
        Align = Math.Clamp(rules.AlignToNormal, 0f, 1f);
        Offset = rules.Offset;
    }

    /// <summary>Fills <see cref="Pick"/> from the prototypes' weights; false when none can be picked.</summary>
    public bool SetWeights(ReadOnlySpan<FoliagePrototype> prototypes)
    {
        Prototypes = Math.Min(prototypes.Length, FoliageLayer.MaxPrototypes);
        var total = 0f;
        for (var i = 0; i < Prototypes; i++) total += MathF.Max(0f, prototypes[i].Weight);
        if (!(total > 0f)) return false;
        var sum = 0f;
        for (var i = 0; i < Prototypes; i++)
        {
            sum += MathF.Max(0f, prototypes[i].Weight);
            Pick[i] = i == Prototypes - 1 ? 1f : sum / total;
        }
        return true;
    }
}

/// <summary>
/// Pure foliage math, shared by the CPU path and the tests, and mirrored line by line in foliage_place.comp and
/// foliage.vert: the candidate hash, placement, the tile grid and the wind. No GPU, no allocation.
/// </summary>
internal static class FoliageMath
{
    /// <summary>The most candidates per tile side.</summary>
    public const int MaxCells = 256;

    /// <summary>A 32-bit integer hash (lowbias32): well mixed, the same in C# and GLSL.</summary>
    public static uint Hash(uint x)
    {
        unchecked
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }
    }

    /// <summary>The hash of candidate <paramref name="cell"/> of tile (<paramref name="tx"/>, <paramref name="tz"/>) for <paramref name="seed"/>.</summary>
    public static uint CandidateHash(uint seed, int tx, int tz, uint cell) =>
        Hash(seed ^ Hash(unchecked((uint)tx) ^ Hash(unchecked((uint)tz) ^ Hash(cell))));

    /// <summary>The <paramref name="k"/>th random float in [0, 1) of a candidate (24 bits, exact in both languages).</summary>
    public static float Random(uint hash, uint k) => (Hash(unchecked(hash + k * 0x9E3779B9u)) >> 8) * (1f / 16777216f);

    /// <summary>Candidates per tile side: the fewest whose grid reaches <paramref name="density"/> × max(1, <paramref name="scale"/>).</summary>
    public static int Cells(float density, float tileSize, float scale)
    {
        var target = density * MathF.Max(1f, scale);
        if (!(target > 0f) || !(tileSize > 0f)) return 1;
        return Math.Clamp((int)MathF.Ceiling(tileSize * MathF.Sqrt(target)), 1, MaxCells);
    }

    /// <summary>The chance a candidate of an n×n grid is kept to make <paramref name="density"/> × <paramref name="scale"/> per m².</summary>
    public static float Acceptance(float density, float tileSize, float scale, int cells) =>
        Math.Clamp(density * MathF.Max(scale, 0f) * tileSize * tileSize / ((float)cells * cells), 0f, 1f);

    /// <summary>The tiles (first and count per axis) of the square around <paramref name="eye"/> that holds the ring of <paramref name="radius"/>.</summary>
    public static (int X, int Z, int CountX, int CountZ) Grid(Vector3 eye, float radius, float tileSize)
    {
        var x0 = (int)MathF.Floor((eye.X - radius) / tileSize);
        var z0 = (int)MathF.Floor((eye.Z - radius) / tileSize);
        var x1 = (int)MathF.Floor((eye.X + radius) / tileSize);
        var z1 = (int)MathF.Floor((eye.Z + radius) / tileSize);
        return (x0, z0, x1 - x0 + 1, z1 - z0 + 1);
    }

    /// <summary>Whether tile (<paramref name="tx"/>, <paramref name="tz"/>) touches the ring of <paramref name="radius"/> around <paramref name="eye"/> (on XZ).</summary>
    public static bool TileInRing(int tx, int tz, float tileSize, Vector3 eye, float radius)
    {
        var minX = tx * tileSize;
        var minZ = tz * tileSize;
        var nx = Math.Clamp(eye.X, minX, minX + tileSize) - eye.X;
        var nz = Math.Clamp(eye.Z, minZ, minZ + tileSize) - eye.Z;
        return MathF.Sqrt(nx * nx + nz * nz) <= radius;
    }

    /// <summary>
    /// Places candidate <paramref name="cell"/> of tile (<paramref name="tx"/>, <paramref name="tz"/>) by
    /// <paramref name="rules"/>: false when the rules reject it, else its matrix (<see cref="ScatterInstance.ToMatrix"/>)
    /// and prototype. Exclusions and the ring are tested when drawing.
    /// </summary>
    public static bool Place(FoliagePlacementRules rules, int tx, int tz, int cell, out Matrix4x4 world, out int prototype)
    {
        world = default;
        prototype = 0;
        var n = rules.Cells;
        var h = CandidateHash(rules.Seed, tx, tz, (uint)cell);
        float u = Random(h, 0), v = Random(h, 1), keep = Random(h, 2), pick = Random(h, 3), yawRandom = Random(h, 4), scaleRandom = Random(h, 5);
        var tileSize = rules.TileSize;
        var tileMin = new Vector2(tx * tileSize, tz * tileSize);
        var cx = (float)(cell % n);
        var cz = (float)(cell / n);
        var xz = tileMin + new Vector2(cx + u, cz + v) * (tileSize / n);
        var accept = rules.Acceptance;
        if (rules.Map != null) accept *= rules.Map.Sample(xz);
        var data = rules.Terrain;
        var local = xz - new Vector2(rules.Origin.X, rules.Origin.Z);
        if (local.X < 0f || local.Y < 0f || local.X > data.Size.X || local.Y > data.Size.Y) return false;
        if (rules.SplatLayer >= 0) accept *= SplatWeight(data, local, rules.SplatLayer);
        if (!(keep < accept)) return false;
        var point = new Vector3(xz.X, data.SampleHeight(local.X, local.Y) + rules.Origin.Y, xz.Y);
        var normal = data.SampleNormal(local.X, local.Y);
        if (!(point.Y >= rules.HeightMin) || !(point.Y <= rules.HeightMax)) return false;
        if (normal.Y < rules.CosMin - 1e-5f || normal.Y > rules.CosMax + 1e-5f) return false;
        var yaw = (yawRandom - 0.5f) * rules.YawRange;
        var scale = rules.ScaleMin + (rules.ScaleMax - rules.ScaleMin) * scaleRandom;
        if (!(scale > 0f)) scale = 1f;
        prototype = rules.Prototypes - 1;
        for (var i = 0; i < rules.Prototypes; i++)
            if (pick < rules.Pick[i])
            {
                prototype = i;
                break;
            }
        var rotation = ScatterPlacement.Orientation(yaw, normal, rules.Align);
        if (rules.Offset != 0f) point += Vector3.Transform(Vector3.UnitY, rotation) * (rules.Offset * scale);
        world = new ScatterInstance(point, rotation, scale, prototype).ToMatrix();
        return true;
    }

    /// <summary>One terrain layer's weight at a local point, 0..1 (<see cref="TerrainData.SampleWeights"/> over 255).</summary>
    public static float SplatWeight(TerrainData data, Vector2 local, int layer)
    {
        var w = data.SplatWidth;
        var d = data.SplatDepth;
        var gx = Math.Clamp(local.X / data.Size.X * (w - 1), 0f, w - 1);
        var gz = Math.Clamp(local.Y / data.Size.Y * (d - 1), 0f, d - 1);
        var ix = Math.Min((int)gx, w - 2);
        var iz = Math.Min((int)gz, d - 2);
        float fx = gx - ix, fz = gz - iz;
        float w00 = data.GetWeight(ix, iz, layer), w10 = data.GetWeight(ix + 1, iz, layer);
        float w01 = data.GetWeight(ix, iz + 1, layer), w11 = data.GetWeight(ix + 1, iz + 1, layer);
        return ((w00 * (1 - fx) + w10 * fx) * (1 - fz) + (w01 * (1 - fx) + w11 * fx) * fz) / 255f;
    }

    /// <summary>Whether <paramref name="xz"/> is inside one of the exclusion circles (xyz center, w radius).</summary>
    public static bool Excluded(ReadOnlySpan<Vector4> exclusions, Vector2 xz)
    {
        foreach (ref readonly var e in exclusions)
        {
            float dx = xz.X - e.X, dz = xz.Y - e.Z;
            if (dx * dx + dz * dz < e.W * e.W) return true;
        }
        return false;
    }

    /// <summary>
    /// The upper estimate of a layer's instances in the ring of <paramref name="radius"/>: the ring's area (padded by
    /// half a tile) times <paramref name="density"/> per m², with 10% for chance and a floor of 64.
    /// </summary>
    public static int Estimate(float radius, float tileSize, float density)
    {
        var r = radius + tileSize * 0.5f;
        var n = MathF.PI * r * r * MathF.Max(density, 0f) * 1.1f;
        return (int)Math.Min(n + 64f, int.MaxValue / 4);
    }
}

/// <summary>The wind and interaction displacement: the C# twin of foliage.vert's <c>foliageOffset</c>, for tests and tools.</summary>
internal static class FoliageWind
{
    /// <summary>The uniforms foliage.vert reads for the wind, from <paramref name="settings"/> at <paramref name="time"/>.</summary>
    public static (Vector4 Wind, Vector4 Wave, float GustNumber) Uniforms(FoliageSettings settings, float time)
    {
        var d = settings.WindDirection;
        d = d.LengthSquared() > 1e-12f ? Vector2.Normalize(d) : Vector2.Zero;
        var strength = d == Vector2.Zero ? 0f : settings.WindStrength;
        var gust = d == Vector2.Zero ? 0f : MathF.Max(settings.GustStrength, 0f);
        return (new Vector4(d, strength, time),
            new Vector4(settings.WindFrequency * MathF.Tau, MathF.Tau / MathF.Max(settings.WindWaveLength, 0.01f), gust, settings.GustFrequency * MathF.Tau),
            MathF.Tau / MathF.Max(settings.GustWaveLength, 0.01f));
    }

    /// <summary>
    /// The horizontal displacement (meters) at full bend of a plant rooted at <paramref name="root"/> with wind response
    /// <paramref name="response"/> (1 / stiffness), from the wind and the first interactors (xyz, radius) with their
    /// strengths, capped at <paramref name="maxBend"/>.
    /// </summary>
    public static Vector2 Offset(Vector3 root, Vector4 wind, Vector4 wave, float gustNumber, float response, float maxBend,
        ReadOnlySpan<Vector4> interactors, ReadOnlySpan<float> strengths)
    {
        var direction = new Vector2(wind.X, wind.Y);
        var along = root.X * direction.X + root.Z * direction.Y;
        var time = wind.W;
        var w = MathF.Sin(time * wave.X - along * wave.Y);
        var gust = MathF.Max(MathF.Sin(time * wave.W - along * gustNumber), 0f);
        var amount = wind.Z * (0.65f + 0.35f * w) + wave.Z * gust * gust;
        var offset = direction * (amount * response);
        for (var i = 0; i < interactors.Length; i++)
        {
            var interactor = interactors[i];
            var away = new Vector2(root.X - interactor.X, root.Z - interactor.Z);
            var distance = away.Length();
            if (!(distance < interactor.W)) continue;
            var f = 1f - distance / interactor.W;
            f = f * f * (3f - 2f * f);
            var push = distance > 1e-4f ? away / distance : direction;
            offset += push * (strengths[i] * f * response);
        }
        var length = offset.Length();
        if (length > maxBend) offset *= maxBend / length;
        return offset;
    }

    /// <summary>How much of the offset a vertex at object-space height <paramref name="height"/> takes: (height / bend height)², clamped.</summary>
    public static float Bend(float height, float bendHeight)
    {
        var h = Math.Clamp(height / MathF.Max(bendHeight, 1e-4f), 0f, 1f);
        return h * h;
    }
}

/// <summary>
/// The interactors foliage bends away from this frame: every <see cref="FoliageInteractor"/> where it is, and
/// behind each a trail of footprints whose push fades smoothly to nothing over
/// <see cref="FoliageSettings.InteractionRecovery"/>, so grass springs back after it passed. Uploaded as at most
/// <see cref="FoliageSettings.MaxInteractors"/> circles, the live ones first, then the freshest footprints.
/// </summary>
internal sealed class FoliageInteraction
{
    /// <summary>One place an interactor pressed the plants down, fading with age.</summary>
    private struct Footprint
    {
        public Vector3 Position;
        public float Radius, Strength, Age;
    }

    private readonly Dictionary<int, Vector3> _lastStamp = [];
    private readonly List<int> _stale = [];
    private readonly HashSet<int> _seen = [];
    private Footprint[] _trail = new Footprint[64];
    private int _trailCount;

    /// <summary>The circles (xyz, radius) for this frame.</summary>
    public readonly Vector4[] Circles = new Vector4[FoliageSettings.MaxInteractors];

    /// <summary>Their strengths (meters).</summary>
    public readonly float[] Strengths = new float[FoliageSettings.MaxInteractors];

    /// <summary>How many of <see cref="Circles"/> are used.</summary>
    public int Count { get; private set; }

    /// <summary>Starts a frame: ages the footprints by <paramref name="dt"/> and drops the ones that recovered.</summary>
    public void Begin(float dt, float recovery)
    {
        Count = 0;
        _seen.Clear();
        var write = 0;
        for (var i = 0; i < _trailCount; i++)
        {
            var f = _trail[i];
            f.Age += dt;
            if (recovery > 0f && f.Age < recovery) _trail[write++] = f;
        }
        _trailCount = write;
    }

    /// <summary>
    /// Adds a live interactor (<paramref name="id"/>: its entity) at <paramref name="position"/>. Once it moved half its
    /// radius from its last footprint, that spot becomes a fading footprint.
    /// </summary>
    public void Add(int id, Vector3 position, float radius, float strength, float recovery)
    {
        if (!(radius > 0f) || !(strength > 0f)) return;
        _seen.Add(id);
        if (!_lastStamp.TryGetValue(id, out var last))
        {
            _lastStamp[id] = position;
        }
        else if (Vector2.Distance(new Vector2(last.X, last.Z), new Vector2(position.X, position.Z)) > radius * 0.5f)
        {
            if (recovery > 0f)
            {
                if (_trailCount == _trail.Length) Array.Resize(ref _trail, _trail.Length * 2);
                _trail[_trailCount++] = new Footprint { Position = last, Radius = radius, Strength = strength };
            }
            _lastStamp[id] = position;
        }
        if (Count < Circles.Length)
        {
            Circles[Count] = new Vector4(position, radius);
            Strengths[Count] = strength;
            Count++;
        }
    }

    /// <summary>Finishes the frame: forgets interactors that are gone and fills the free circles with the freshest footprints.</summary>
    public void End(float recovery)
    {
        foreach (var id in _lastStamp.Keys)
            if (!_seen.Contains(id)) _stale.Add(id);
        foreach (var id in _stale) _lastStamp.Remove(id);
        _stale.Clear();
        for (var i = _trailCount - 1; i >= 0 && Count < Circles.Length; i--) // the freshest are last
        {
            ref readonly var f = ref _trail[i];
            Circles[Count] = new Vector4(f.Position, f.Radius);
            Strengths[Count] = f.Strength * Recovery(f.Age, recovery);
            Count++;
        }
    }

    /// <summary>How much push a footprint <paramref name="age"/> seconds old keeps: 1 − smoothstep over the recovery time.</summary>
    public static float Recovery(float age, float recovery)
    {
        if (!(recovery > 0f)) return 0f;
        var t = Math.Clamp(age / recovery, 0f, 1f);
        return 1f - t * t * (3f - 2f * t);
    }

    /// <summary>Footprints still fading (tests).</summary>
    public int TrailCount => _trailCount;
}
