using System.Numerics;
using Yeti;
using Yeti.Assets;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Sandbox3D;

/// <summary>
/// M18: the optional terrain around the sandbox (<c>--terrain</c> on client and server): rolling hills and a few cliffs
/// around a flat clearing level with the sandbox's ground box (hidden on clients while the terrain is on), painted with grass, dirt, rock and snow. The data is the
/// asset <c>assets/sandbox.terrain</c>, written by <see cref="Generate"/> through the server's <c>--save-terrain</c>;
/// the layer textures are client assets.
/// </summary>
public static class SandboxTerrain
{
    /// <summary>The terrain asset, relative to the asset root.</summary>
    public const string Asset = "sandbox.terrain";

    /// <summary>The terrain's size in meters (square), centered on the world origin.</summary>
    public const float Size = 160f;

    /// <summary>The flat clearing's half-size: the ground box (30 x 30 m) and a margin.</summary>
    public const float Clearing = 16f;

    /// <summary>The clearing's height in the terrain's local space; the terrain sits this far below y = 0.</summary>
    public const float ClearingHeight = 2f;

    /// <summary>Loads the asset (or generates the terrain if it's missing) and spawns the terrain entity.</summary>
    public static Entity Spawn(World world, AssetServer assets)
    {
        TerrainAsset handle;
        try
        {
            handle = TerrainAsset.LoadNow(assets, Asset);
        }
        catch (FileNotFoundException)
        {
            handle = TerrainAsset.Create(assets, Asset, Generate());
        }
        // The corner sits at (-Size/2, -ClearingHeight - 1 cm, -Size/2): the clearing is level with the ground box's top,
        // which clients then don't draw (SandboxGround), so what you see is exactly what you stand on.
        return world.CreateEntity(new Transform3D(new Vector3(-Size / 2, -ClearingHeight - 0.01f, -Size / 2)), new Terrain(handle));
    }

    /// <summary>Builds the terrain: deterministic noise hills, then paint by height and slope with <see cref="TerrainBrushes"/>' rules.</summary>
    public static TerrainData Generate()
    {
        var samples = TerrainData.SamplesFor(128); // 129 x 129: 1.25 m cells
        var data = new TerrainData(samples, samples, new Vector2(Size), heightScale: 40f, chunkSize: 16)
        {
            Layers =
            [
                new TerrainLayer("terrain_grass.png", 4f),
                new TerrainLayer("terrain_dirt.png", 3f),
                new TerrainLayer("terrain_rock.png", 6f) { Triplanar = true },
                new TerrainLayer("terrain_snow.png", 5f),
            ],
        };
        var cell = data.CellSize;
        var heights = data.Heights;
        for (var z = 0; z < samples; z++)
            for (var x = 0; x < samples; x++)
            {
                var p = new Vector2(x * cell.X - Size / 2, z * cell.Y - Size / 2);
                // Distance outside the clearing: 0 inside, growing outwards (a rounded square).
                var outside = Vector2.Max(Vector2.Abs(p) - new Vector2(Clearing), Vector2.Zero).Length();
                var rise = Smooth(outside / 18f);
                var hills = 6f * Fbm(p * 0.018f) + 3f * Fbm(p * 0.05f + new Vector2(7.1f, 3.3f));
                var ridge = 10f * MathF.Pow(Math.Clamp(1f - MathF.Abs(Fbm(p * 0.01f + new Vector2(2.7f, 9.1f)) * 2f - 1f), 0f, 1f), 6f);
                var h = ClearingHeight + rise * (2f + hills + ridge + outside * 0.12f);
                heights[z * samples + x] = Math.Clamp(h, 0f, data.HeightScale);
            }
        data.MarkHeightsChanged();

        // Paint: dirt on gentle slopes, rock on steep ones, snow up high, grass elsewhere (each texel sums to 255).
        var splat = data.Splat;
        for (var z = 0; z < data.SplatDepth; z++)
            for (var x = 0; x < data.SplatWidth; x++)
            {
                var local = new Vector2(x * data.Size.X / (data.SplatWidth - 1), z * data.Size.Y / (data.SplatDepth - 1));
                var h = data.SampleHeight(local.X, local.Y);
                var up = data.SampleNormal(local.X, local.Y).Y;
                var noise = Fbm(local * 0.15f);
                var rock = Smooth((0.86f - up) / 0.08f);
                var snow = Smooth((h - 15f + noise * 3f) / 3f) * (1f - rock);
                var dirt = Smooth((noise - 0.55f) / 0.1f) * (1f - rock) * (1f - snow);
                var grass = MathF.Max(0f, 1f - rock - snow - dirt);
                var sum = grass + dirt + rock + snow;
                var i = (z * data.SplatWidth + x) * 4;
                splat[i] = (byte)MathF.Round(255 * grass / sum);
                splat[i + 1] = (byte)MathF.Round(255 * dirt / sum);
                splat[i + 2] = (byte)MathF.Round(255 * rock / sum);
                splat[i + 3] = (byte)Math.Max(0, 255 - splat[i] - splat[i + 1] - splat[i + 2]);
            }
        // The worn path the hero takes from the clearing up the hill (+X), painted with the dirt brush.
        var brush = new TerrainBrush(2.5f, 0.6f);
        for (var t = 0f; t <= 1f; t += 0.02f)
            TerrainBrushes.Paint(data, new Vector2(Size / 2 + 14f + 30f * t, Size / 2 + 4f + 6f * MathF.Sin(t * 5f)), brush, 1, 0.8f);
        data.MarkSplatChanged();
        return data;
    }

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>Four octaves of value noise, 0..1, seeded by position only (deterministic).</summary>
    private static float Fbm(Vector2 p)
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
