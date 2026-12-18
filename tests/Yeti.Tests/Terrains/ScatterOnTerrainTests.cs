using System.Numerics;
using Yeti.Assets;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Tests.Terrains;

/// <summary>M18 integration: <see cref="ScatterPlacement"/> places onto terrains, through the world's terrains or one terrain's data.</summary>
public class ScatterOnTerrainTests
{
    private static float HillHeight(int x, int z) => 10f + 4f * MathF.Sin(x * 0.2f) * MathF.Cos(z * 0.15f);

    private static TerrainData Hills() => Shape(new TerrainData(65, 65, new Vector2(64), 50f, chunkSize: 16));

    private static TerrainData Shape(TerrainData data)
    {
        for (var z = 0; z < 65; z++)
            for (var x = 0; x < 65; x++)
                data.SetHeight(x, z, HillHeight(x, z));
        data.MarkHeightsChanged();
        return data;
    }

    [Fact]
    public void A_brush_dab_through_the_world_terrain_probe_lands_every_instance_on_the_terrain()
    {
        using var t = TestApp.Create();
        var origin = new Vector3(-32, 3, -32);
        var handle = TerrainAsset.LoadNow(t.Assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=50");
        Assert.True(handle.TryGet(t.Assets, out var data));
        Shape(data);
        t.World.CreateEntity(new Transform3D(origin), new Terrain(handle));
        var terrains = t.Get<TerrainQueries>();

        var rules = new ScatterBrushSettings { Radius = 20f, Density = 0.1f, Spacing = 1.5f, SlopeMax = 90f };
        var random = new ScatterRandom(5);
        var placed = new List<ScatterInstance>();
        var n = ScatterPlacement.Place(new Vector3(0, 0, 0), rules, [new ScatterChoice(0, 1f)], ref random, ScatterPlacement.OnTerrain(terrains), null, placed);
        Assert.True(n > 60, $"placed {n}");
        foreach (var instance in placed)
        {
            Assert.True(terrains.SampleHeight(instance.Position, out var ground));
            Assert.Equal(ground, instance.Position.Y, 4); // neither floating nor sunk
            Assert.True(ground > origin.Y + 5f, "the terrain's height and its entity's position both count");
        }

        // The data-only probe agrees with the world one, and both miss off the terrain.
        var direct = ScatterPlacement.OnTerrain(Hills(), origin);
        var world = ScatterPlacement.OnTerrain(terrains);
        foreach (var xz in new[] { new Vector2(0, 0), new Vector2(-20.3f, 17.9f), new Vector2(31f, -31f) })
        {
            Assert.True(direct(xz, out var a, out var na));
            Assert.True(world(xz, out var b, out var nb));
            Assert.Equal(a.Y, b.Y, 4);
            Assert.True(Vector3.Distance(na, nb) < 1e-4f);
        }
        Assert.False(direct(new Vector2(40, 0), out _, out _));
        Assert.False(world(new Vector2(40, 0), out _, out _));

        // Slope limits use the terrain's normal: a flat-only brush places nowhere steep.
        var flatOnly = rules with { SlopeMax = 5f };
        placed.Clear();
        random = new ScatterRandom(5);
        ScatterPlacement.Place(Vector3.Zero, flatOnly, [new ScatterChoice(0, 1f)], ref random, world, null, placed);
        foreach (var instance in placed)
        {
            Assert.True(terrains.SampleNormal(instance.Position, out var normal));
            Assert.True(ScatterPlacement.SlopeDegrees(normal) <= 5.01f);
        }
    }

    [Fact]
    public void The_terrain_guide_scatter_example_runs()
    {
        using var t = TestApp.Create();
        var handle = TerrainAsset.LoadNow(t.Assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=50");
        Assert.True(handle.TryGet(t.Assets, out var terrain));
        Shape(terrain);
        t.World.CreateEntity(new Transform3D(new Vector3(-32, 0, -32)), new Terrain(handle));
        var app = t.App;

        // docs/guides/terrain.md, "Scattering on a terrain".
        var probe = ScatterPlacement.OnTerrain(app.Resources.Get<TerrainQueries>()); // misses where no terrain is
        var data = new ScatterData(chunkSize: 32f);
        var random = new ScatterRandom(seed: 7);
        var placed = new List<ScatterInstance>();
        var rules = new ScatterBrushSettings { Radius = 10f, Density = 0.03f, Spacing = 3f, SlopeMax = 30f, Offset = -0.2f };
        for (var x = -120f; x <= 120f; x += 16f)
            for (var z = -120f; z <= 120f; z += 16f)
            {
                placed.Clear();
                ScatterPlacement.Place(new Vector3(x, 0, z), rules, [new ScatterChoice(0, 1f)], ref random, probe, data, placed);
                data.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(placed));
            }

        Assert.InRange(data.Count, 40, 300); // 0.03/m² over the 64 m terrain only, less the spacing misses
        foreach (var chunk in data.Chunks)
            foreach (var instance in chunk.Instances)
            {
                Assert.True(t.Get<TerrainQueries>().SampleHeight(instance.Position, out var ground));
                Assert.Equal(ground - 0.2f * instance.Scale, instance.Position.Y, 3); // the Offset sinks it, times its scale
            }
    }
}
