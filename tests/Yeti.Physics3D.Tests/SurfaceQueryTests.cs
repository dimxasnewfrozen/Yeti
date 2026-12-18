using System.Numerics;
using Yeti.Assets;
using Yeti.Surfaces;
using Yeti.Terrains;
using Yeti.Transforms;
using static Yeti.Physics3D.Tests.Kit3D;

namespace Yeti.Physics3D.Tests;

/// <summary>M18 phase B: surface materials on colliders and terrain layers (<see cref="PhysicsWorld3D.SurfaceAt"/>), and the sphere cast.</summary>
public class SurfaceQueryTests
{
    private static readonly SurfaceMaterial Grass = new(1), Rock = new(2), Wood = new(3);

    [Fact]
    public void SurfaceAt_reads_collider_tags_and_the_dominant_terrain_layer()
    {
        var app = NewApp();
        var assets = app.Resources.Get<AssetServer>();
        var handle = TerrainAsset.LoadNow(assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=100");
        Assert.True(handle.TryGet(assets, out var data));
        data.Layers = [new TerrainLayer { Surface = Grass }, new TerrainLayer { Surface = Rock }];
        // Rock on the half with x >= 32 m (splat texels follow the samples here: one per meter).
        for (var z = 0; z < data.SplatDepth; z++)
            for (var x = 32; x < data.SplatWidth; x++)
            {
                data.SetWeight(x, z, 0, 0);
                data.SetWeight(x, z, 1, 255);
            }
        data.MarkSplatChanged();
        var terrain = app.World.CreateEntity(new Transform3D(new Vector3(-10, 0, -10)), new Terrain(handle));
        // A wooden crate standing on the grass half.
        var crate = app.Body(new Vector3(0, 0.5f, 0), RigidBody3D.Static, Collider3D.Box(Vector3.One));
        crate.Add(new ColliderSurface(Wood));
        // A box without a material.
        app.Body(new Vector3(5, 0.5f, 0), RigidBody3D.Static, Collider3D.Box(Vector3.One));
        app.Step();
        var physics = app.Physics();

        Assert.Equal(Wood, physics.SurfaceAt(new Vector3(0, 1f, 0)));
        Assert.Equal(SurfaceMaterial.None, physics.SurfaceAt(new Vector3(5, 1f, 0)));
        Assert.Equal(Grass, physics.SurfaceAt(new Vector3(-5, 0.1f, 10))); // local x 5: grass
        Assert.Equal(Rock, physics.SurfaceAt(new Vector3(40, 0.1f, 10)));  // local x 50: rock
        Assert.Equal(SurfaceMaterial.None, physics.SurfaceAt(new Vector3(-50, 0.1f, 10))); // off the terrain: nothing below

        Assert.True(physics.Raycast(new Vector3(40, 5, 10), -Vector3.UnitY, 10, out var hit));
        Assert.Equal(terrain, hit.Entity);
        Assert.Equal(Rock, physics.SurfaceOf(hit));
        // The headless terrain query agrees without physics.
        Assert.True(app.Resources.Get<TerrainQueries>().SurfaceAt(new Vector3(40, 0, 10), out var headless));
        Assert.Equal(Rock, headless);
        app.Shutdown();
    }

    [Fact]
    public void Terrain_layer_materials_survive_a_save_and_load()
    {
        var data = new TerrainData(33, 33, new Vector2(32, 32), chunkSize: 16)
        {
            Layers = [new TerrainLayer { Surface = Grass }, new TerrainLayer { Surface = Rock }],
        };
        using var stream = new MemoryStream();
        TerrainFile.Write(data, stream);
        stream.Position = 0;
        var loaded = TerrainFile.Read(stream);
        Assert.Equal(Grass, loaded.Layers[0].Surface);
        Assert.Equal(Rock, loaded.Layers[1].Surface);
        Assert.Equal(Grass, loaded.SurfaceAt(5, 5)); // layer 0 everywhere by default
    }

    [Fact]
    public void SphereCast_stops_where_the_sphere_touches_and_skips_triggers_and_starting_overlaps()
    {
        var app = NewApp();
        // A wall whose near face is at x = 4.
        app.Body(new Vector3(4.5f, 1, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 4, 4)));
        // A trigger in the way, and a box around the start.
        app.Body(new Vector3(2, 1, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(0.5f, 4, 4)) with { IsTrigger = true });
        app.Body(new Vector3(0, 1, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 1, 1)) with { Category = 2 });
        app.Step();
        var physics = app.Physics();

        Assert.True(physics.SphereCast(new Vector3(0, 1, 0), Vector3.UnitX, 10f, 0.5f, ~2u, out var hit));
        Assert.Equal(3.5f, hit.Distance, 2); // the center stops a radius short of the face
        Assert.Equal(4f, hit.Point.X, 2);
        Assert.True(hit.Normal.X < -0.99f);
        Assert.False(physics.SphereCast(new Vector3(0, 1, 0), Vector3.UnitX, 3f, 0.5f, ~2u, out _)); // too short
        // Overlapping the start box (all categories): skipped, the wall still answers.
        Assert.True(physics.SphereCast(new Vector3(0, 1, 0), Vector3.UnitX, 10f, 0.25f, out hit));
        Assert.Equal(3.75f, hit.Distance, 2);
        app.Shutdown();
    }
}
