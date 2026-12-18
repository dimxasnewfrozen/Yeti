using System.Numerics;
using Yeti.Assets;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Tests.Terrains;

/// <summary>The examples from docs/guides/terrain.md, compiled and run so the guide stays correct.</summary>
public class TerrainGuideExampleTests
{
    [Fact]
    public void The_guide_examples_run()
    {
        var root = Directory.CreateTempSubdirectory("yeti-terrain-guide-").FullName;
        var app = new App(new AppConfig { Assets = new AssetConfig { Root = root, HotReload = false } });
        TerrainData? created = null;

        // "Making a terrain": in code.
        app.OnStartup(a =>
        {
            var assets = a.Resources.Get<AssetServer>();
            // 257 x 257 samples over 256 m: 1 m cells. Heights live in 0..100 m.
            var data = new TerrainData(257, 257, new Vector2(256), heightScale: 100f)
            {
                Layers = [new TerrainLayer("grass.png", tiling: 4f), new TerrainLayer("rock.png", 6f) { Triplanar = true }],
            };
            for (var z = 0; z < data.SamplesZ; z++)
                for (var x = 0; x < data.SamplesX; x++)
                    data.SetHeight(x, z, 20f + 8f * MathF.Sin(x * 0.05f) * MathF.Cos(z * 0.04f));
            data.MarkHeightsChanged();

            var handle = TerrainAsset.Create(assets, "terrains/hills.terrain", data);
            // The entity's position is the terrain's corner, so this centers it on the origin.
            a.World.CreateEntity(new Transform3D(new Vector3(-128, 0, -128)), new Terrain(handle));
            Assert.True(handle.TryGet(assets, out created)); // the asset's own copy, with the same values
        });
        app.Startup();
        try
        {
            Assert.True(File.Exists(Path.Combine(root, "terrains", "hills.terrain")));

            // "Asking questions".
            var position = new Vector3(10, 0, 10);
            var origin = new Vector3(0, 100, 0);
            var direction = -Vector3.UnitY;
            var terrains = app.Resources.Get<TerrainQueries>();
            if (terrains.SampleHeight(position, out var ground))
                position.Y = ground;                                  // snap a spawn point to the ground
            terrains.SampleNormal(position, out var up);              // align a prop to the slope
            if (terrains.Raycast(origin, direction, 200f, out var hit))
                Console.WriteLine($"{hit.Entity} at {hit.Point}");
            Assert.Equal(created!.SampleHeight(138, 138), position.Y, 3);
            Assert.True(up.Y > 0.5f);
            Assert.True(hit.Entity.IsAlive);

            // "Brushes in code".
            var data = created;
            var before = data.SampleHeight(64, 80);
            var brush = new TerrainBrush(radius: 3f, falloff: 0.5f);
            // Dig a 1.5 m crater at a local point (meters from the terrain's corner, X and Z)...
            TerrainBrushes.Sculpt(data, new Vector2(64, 80), brush, TerrainSculpt.Lower, amount: 1.5f);
            // ...and scorch it with layer 1, only where the ground is flatter than 40 degrees.
            TerrainBrushes.Paint(data, new Vector2(64, 80), brush, layer: 1, amount: 0.8f, maxSlope: 40f);
            Assert.Equal(before - 1.5f, data.SampleHeight(64, 80), 3);
            Assert.True(data.GetWeight(64, 80, 1) > 100);
        }
        finally
        {
            app.Shutdown();
            Directory.Delete(root, true);
        }
    }
}
