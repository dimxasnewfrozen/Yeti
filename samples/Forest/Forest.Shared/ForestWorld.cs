using System.Numerics;
using Yeti.Scatter;
using Yeti.Surfaces;
using Yeti.Terrains;

namespace Forest;

/// <summary>
/// Where things are in the slice, in world space: the clearing is at the origin (world y = 0), the hut and campfire in
/// it, the golden gear out in the forest to the north-east, and the enemies' patrol routes between the two. The scene
/// (<c>forest.scene.json</c>) places the prefabs at these points; gameplay and the smoke flow read them too.
/// </summary>
public static class ForestLayout
{
    /// <summary>The terrain's side in meters; it is centered on the origin.</summary>
    public const float TerrainSize = 512f;

    /// <summary>Inside this radius the ground is flat and treeless: the clearing with the hut and the campfire.</summary>
    public const float ClearingRadius = 22f;

    /// <summary>The clearing's height in the terrain's local space: the terrain's corner sits this far below y = 0.</summary>
    public const float ClearingHeight = 14f;

    /// <summary>The terrain entity's position: its corner.</summary>
    public static readonly Vector3 TerrainCorner = new(-TerrainSize / 2, -ClearingHeight, -TerrainSize / 2);

    /// <summary>The hut's floor center and its outer size (the door is in the middle of its +Z wall).</summary>
    public static readonly Vector3 HutCenter = new(-9f, 0f, -8f), HutSize = new(5f, 2.8f, 5f);

    /// <summary>The campfire, in front of the hut.</summary>
    public static readonly Vector3 Campfire = new(-2f, 0f, -2f);

    /// <summary>Where the NPC robot stands: just outside the hut's door, facing the clearing.</summary>
    public static readonly Vector3 NpcSpot = new(-7.4f, 0f, -4.4f);

    /// <summary>Where the player starts (and respawns).</summary>
    public static readonly Vector3 PlayerSpawn = new(2f, 0f, 9f);

    /// <summary>The golden gear's spot in the forest, on the ground (its height comes from the terrain).</summary>
    public static readonly Vector2 GearSpot = new(46f, -58f);

    /// <summary>The dirt paths, as polylines on the ground plane (x, z).</summary>
    public static readonly Vector2[][] Paths =
    [
        [new(0, 0), new(12, -12), new(24, -22), new(34, -38), new(42, -52), new(46, -58)],
        [new(0, 0), new(-18, 14), new(-40, 30), new(-70, 36), new(-110, 58), new(-150, 70)],
        [new(0, 0), new(16, 20), new(30, 48), new(40, 90), new(64, 128)],
        [new(-9, -8), new(-14, -30), new(-30, -60), new(-36, -100)],
    ];

    /// <summary>
    /// The enemies' patrol routes. Each enemy walks the route whose first point is nearest to where it was placed
    /// (linked prefabs have no per-instance values, so the route is found, not stored on the enemy).
    /// </summary>
    public static readonly Vector2[][] PatrolRoutes =
    [
        [new(26, -24), new(38, -28), new(40, -44), new(26, -40)],
        [new(52, -48), new(64, -56), new(58, -72), new(44, -68)],
    ];
}

/// <summary>The game's surface materials (Yeti defines none): footsteps pick their sounds by these.</summary>
public static class ForestSurfaces
{
    /// <summary>The terrain layers' and the hut floor's materials.</summary>
    public static readonly SurfaceMaterial Grass = new(1), Dirt = new(2), Rock = new(3), Snow = new(4), Wood = new(5);
}

/// <summary>
/// The terrain: a flat clearing at the origin, rolling forest hills around it, mountains with rock and snow at the
/// edges, and worn dirt paths out of the clearing. Deterministic; written once to <c>assets/forest.terrain</c> by the
/// client's <c>--build-world</c> tool and committed.
/// </summary>
public static class ForestTerrain
{
    /// <summary>The terrain asset, relative to the asset root.</summary>
    public const string Asset = "forest.terrain";

    /// <summary>Terrain layer indices.</summary>
    public const int Grass = 0, Dirt = 1, Rock = 2, Snow = 3;

    /// <summary>Local height above which snow lies (a few meters of noise around it).</summary>
    public const float SnowLine = 58f;

    /// <summary>Builds the terrain: 257 × 257 samples (2 m cells), a 513 × 513 splat map (1 m texels), four layers.</summary>
    public static TerrainData Generate()
    {
        const int samples = 257;
        var data = new TerrainData(samples, samples, new Vector2(ForestLayout.TerrainSize), heightScale: 110f, chunkSize: 32, splatWidth: 513, splatDepth: 513)
        {
            Layers =
            [
                new TerrainLayer("terrain_grass.png", 5f) { Surface = ForestSurfaces.Grass, Tint = new Yeti.Color(200, 225, 180) },
                new TerrainLayer("terrain_dirt.png", 3f) { Surface = ForestSurfaces.Dirt },
                new TerrainLayer("terrain_rock.png", 7f) { Triplanar = true, Surface = ForestSurfaces.Rock },
                new TerrainLayer("terrain_snow.png", 6f) { Surface = ForestSurfaces.Snow },
            ],
        };
        var cell = data.CellSize;
        for (var z = 0; z < samples; z++)
            for (var x = 0; x < samples; x++)
            {
                var p = new Vector2(x * cell.X, z * cell.Y) - new Vector2(ForestLayout.TerrainSize / 2);
                data.Heights[z * samples + x] = Math.Clamp(Height(p), 0f, data.HeightScale);
            }
        data.MarkHeightsChanged();

        // Paint by height and slope, then the paths with the engine's paint brush.
        var splat = data.Splat;
        for (var z = 0; z < data.SplatDepth; z++)
            for (var x = 0; x < data.SplatWidth; x++)
            {
                var local = new Vector2(x * data.Size.X / (data.SplatWidth - 1), z * data.Size.Y / (data.SplatDepth - 1));
                var h = data.SampleHeight(local.X, local.Y);
                var up = data.SampleNormal(local.X, local.Y).Y;
                var noise = Noise.Fbm(local * 0.11f);
                var rock = Smooth((0.84f - up) / 0.07f);
                var snow = Smooth((h - SnowLine + noise * 6f) / 4f) * (1f - rock * 0.6f);
                var dirt = Smooth((noise - 0.62f) / 0.08f) * (1f - rock) * (1f - snow) * 0.8f;
                var grass = MathF.Max(0f, 1f - rock - snow - dirt);
                var sum = MathF.Max(grass + dirt + rock + snow, 1e-4f);
                var i = (z * data.SplatWidth + x) * 4;
                splat[i] = (byte)MathF.Round(255 * grass / sum);
                splat[i + 1] = (byte)MathF.Round(255 * dirt / sum);
                splat[i + 2] = (byte)MathF.Round(255 * rock / sum);
                splat[i + 3] = (byte)Math.Max(0, 255 - splat[i] - splat[i + 1] - splat[i + 2]);
            }
        var half = new Vector2(ForestLayout.TerrainSize / 2);
        var brush = new TerrainBrush(1.8f, 0.5f);
        foreach (var path in ForestLayout.Paths)
            for (var s = 0; s + 1 < path.Length; s++)
            {
                var length = Vector2.Distance(path[s], path[s + 1]);
                for (var t = 0f; t <= length; t += 0.7f)
                {
                    var at = Vector2.Lerp(path[s], path[s + 1], t / length);
                    // A little wander, so the path isn't ruler-straight between its points.
                    at += new Vector2(Noise.Fbm(at * 0.05f) - 0.5f, Noise.Fbm(at * 0.05f + new Vector2(9, 3)) - 0.5f) * 3f;
                    TerrainBrushes.Paint(data, at + half, brush, Dirt, 0.9f);
                }
            }
        // The trodden ground around the campfire and in front of the hut.
        TerrainBrushes.Paint(data, new Vector2(ForestLayout.Campfire.X, ForestLayout.Campfire.Z) + half, new TerrainBrush(4.5f, 0.7f), Dirt, 0.7f);
        TerrainBrushes.Paint(data, new Vector2(ForestLayout.NpcSpot.X, ForestLayout.NpcSpot.Z) + half, new TerrainBrush(3f, 0.7f), Dirt, 0.6f);
        data.MarkSplatChanged();
        return data;
    }

    /// <summary>The terrain's local height at a world point on the ground plane (the clearing at the origin).</summary>
    public static float Height(Vector2 p)
    {
        var r = p.Length();
        // Rolling hills that start at the clearing's edge.
        var rise = Smooth((r - ForestLayout.ClearingRadius) / 26f);
        var hills = 9f * (Noise.Fbm(p * 0.009f) - 0.5f) + 4f * (Noise.Fbm(p * 0.028f + new Vector2(7.1f, 3.3f)) - 0.5f);
        // Paths and patrol areas stay walkable: the hills are gentler near them.
        hills *= 1f - 0.6f * Smooth(1f - PathDistance(p) / 12f);
        // Mountains towards the edges (a rounded square), with ridges.
        var edge = MathF.Max(MathF.Abs(p.X), MathF.Abs(p.Y)) * 0.75f + r * 0.25f;
        var mountain = Smooth((edge - 175f) / 70f);
        var ridge = MathF.Pow(Math.Clamp(1f - MathF.Abs(Noise.Fbm(p * 0.012f + new Vector2(2.7f, 9.1f)) * 2f - 1f), 0f, 1f), 3f);
        return ForestLayout.ClearingHeight + rise * (hills + 3f) + mountain * (38f + 40f * ridge + 10f * Noise.Fbm(p * 0.04f));
    }

    /// <summary>The distance from a point to the nearest dirt path.</summary>
    public static float PathDistance(Vector2 p)
    {
        var best = float.MaxValue;
        foreach (var path in ForestLayout.Paths)
            for (var s = 0; s + 1 < path.Length; s++)
            {
                var a = path[s];
                var ab = path[s + 1] - a;
                var t = Math.Clamp(Vector2.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f);
                best = MathF.Min(best, Vector2.Distance(p, a + ab * t));
            }
        return best;
    }

    internal static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}

/// <summary>
/// The forest: firs and rocks scattered over the terrain with the engine's placement rules
/// (<see cref="ScatterPlacement"/>), kept out of the clearing, off the paths and below the snow. One
/// <see cref="ScatterData"/> (not one entity per tree), written to <c>assets/forest.scatter</c> and committed, so the
/// editor's scatter brush can paint on it. Clients draw it; client and server both give the instances near the player
/// colliders (<c>ScatterColliders</c>) and bake all of them into the navmesh.
/// </summary>
public static class ForestScatter
{
    /// <summary>The scatter asset, relative to the asset root.</summary>
    public const string Asset = "forest.scatter";

    /// <summary>Prototype indices.</summary>
    public const int Fir = 0, Rock = 1;

    /// <summary>Scatters the forest over <paramref name="data"/> (placed at <paramref name="corner"/>).</summary>
    public static ScatterData Generate(TerrainData data, Vector3 corner)
    {
        var terrain = ScatterPlacement.OnTerrain(data, corner);
        var gear = ForestLayout.GearSpot;
        var hut = new Vector2(ForestLayout.HutCenter.X, ForestLayout.HutCenter.Z);
        ScatterSurfaceProbe probe = (Vector2 xz, out Vector3 point, out Vector3 normal) =>
        {
            point = normal = default;
            var edge = MathF.Max(MathF.Abs(xz.X), MathF.Abs(xz.Y));
            if (xz.Length() < ForestLayout.ClearingRadius + 6f || edge > ForestLayout.TerrainSize / 2 - 6f) return false;
            if (ForestTerrain.PathDistance(xz) < 3.2f || Vector2.Distance(xz, gear) < 6f || Vector2.Distance(xz, hut) < 8f) return false;
            return terrain(xz, out point, out normal);
        };
        var result = new ScatterData(32f);
        var placed = new List<ScatterInstance>();
        var random = new ScatterRandom(2026);
        var snow = corner.Y + ForestTerrain.SnowLine - 6f;
        // Firs: dense in the valley, thinning on the slopes; sunk a little so trunks stay in the ground on slopes.
        var firs = new ScatterBrushSettings { Radius = 9f, Density = 0.016f, Spacing = 3.4f, ScaleMin = 0.7f, ScaleMax = 1.4f, SlopeMax = 32f, HeightMax = snow, Offset = -0.25f };
        var rocks = new ScatterBrushSettings { Radius = 9f, Density = 0.004f, Spacing = 2.5f, ScaleMin = 0.5f, ScaleMax = 1.8f, AlignToNormal = 1f, SlopeMax = 55f, Offset = -0.3f };
        foreach (var (settings, prototype) in new[] { (firs, Fir), (rocks, Rock) })
            for (var x = -ForestLayout.TerrainSize / 2; x <= ForestLayout.TerrainSize / 2; x += 16f)
                for (var z = -ForestLayout.TerrainSize / 2; z <= ForestLayout.TerrainSize / 2; z += 16f)
                {
                    placed.Clear();
                    ScatterPlacement.Place(new Vector3(x, 0, z), settings, [new ScatterChoice(prototype, 1f)], ref random, probe, result, placed);
                    result.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(placed));
                }
        return result;
    }
}

/// <summary>Deterministic value noise (seeded by position only), for the terrain and paths.</summary>
public static class Noise
{
    /// <summary>Four octaves of value noise, 0..1.</summary>
    public static float Fbm(Vector2 p)
    {
        float sum = 0, amplitude = 0.5f, norm = 0;
        for (var o = 0; o < 4; o++)
        {
            sum += Value(p) * amplitude;
            norm += amplitude;
            p *= 2.03f;
            amplitude *= 0.5f;
        }
        return sum / norm;
    }

    private static float Value(Vector2 p)
    {
        var i = new Vector2(MathF.Floor(p.X), MathF.Floor(p.Y));
        var f = p - i;
        var u = f * f * (new Vector2(3f) - 2f * f);
        float a = Hash(i), b = Hash(i + Vector2.UnitX), c = Hash(i + Vector2.UnitY), d = Hash(i + Vector2.One);
        return a + (b - a) * u.X + (c - a) * u.Y + (a - b - c + d) * u.X * u.Y;
    }

    private static float Hash(Vector2 p)
    {
        var h = (uint)((int)p.X * 374761393 + (int)p.Y * 668265263);
        h = (h ^ (h >> 13)) * 1274126177u;
        return (h ^ (h >> 16)) / (float)uint.MaxValue;
    }
}
