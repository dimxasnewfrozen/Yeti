using System.Numerics;
using Yeti.Assets;
using Yeti.Navigation.Physics3D;
using Yeti.Physics3D;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Navigation.Tests;

/// <summary>
/// M18 integration: scatter placed onto a terrain (<see cref="ScatterPlacement.OnTerrain(TerrainQueries)"/>) stands on
/// it, its streamed colliders sit there too, and a navmesh baked from the terrain and the scatter goes around the trees.
/// </summary>
public class TerrainScatterNavTests
{
    [Fact]
    public void Trees_scattered_on_a_terrain_stand_on_it_collide_and_block_paths()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new Physics3DPlugin()).AddPlugin(new NavigationPlugin()).AddPlugin(new NavigationPhysics3DPlugin()));
        var handle = TerrainAsset.LoadNow(t.Assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=50");
        Assert.True(handle.TryGet(t.Assets, out var data));
        for (var z = 0; z < 65; z++)
            for (var x = 0; x < 65; x++)
                data.SetHeight(x, z, 6f + 1.5f * MathF.Sin(x * 0.15f) + MathF.Cos(z * 0.2f));
        data.MarkHeightsChanged();
        t.World.CreateEntity(new Transform3D(new Vector3(-32, 0, -32)), new Terrain(handle));
        var terrains = t.Get<TerrainQueries>();

        // A row of trees across the terrain at x = 0, from z = -24 to 24: placed through the terrain probe.
        var probe = ScatterPlacement.OnTerrain(terrains);
        var scatter = new ScatterData(16f);
        for (var z = -24f; z <= 24f; z += 0.8f)
        {
            Assert.True(probe(new Vector2(0, z), out var point, out var normal));
            Assert.True(terrains.SampleHeight(point, out var ground));
            Assert.Equal(ground, point.Y, 4);
            Assert.True(normal.Y > 0.8f);
            scatter.Add(new ScatterInstance(point, Quaternion.Identity, 1f, 0));
        }
        Assert.False(probe(new Vector2(40, 0), out _, out _)); // off the terrain: no surface
        t.Files.Write("row.scatter", scatter.ToBytes());
        var asset = ScatterAsset.LoadNow(t.Assets, "row.scatter");
        t.World.CreateEntity(new Transform3D(), new ScatterColliders(asset, Collider3D.Capsule(0.45f, 4f, new Vector3(0, 2, 0))) { Radius = 0 });
        t.StepFixed(2);

        // Every tree got a collider at its instance, on the ground, and rays across the row hit a tree, not the terrain.
        var colliders = WorldAssert.All<ScatterCollider>(t.World).ToList();
        Assert.Equal(scatter.Count, colliders.Count);
        foreach (var c in colliders)
        {
            var p = c.Get<Transform3D>().Position;
            Assert.True(terrains.SampleHeight(p, out var ground));
            Assert.Equal(ground, p.Y, 3);
        }
        Assert.True(terrains.SampleHeight(new Vector3(-3, 0, 4), out var y));
        var physics = t.Get<PhysicsWorld3D>();
        Assert.True(physics.Raycast(new Vector3(-3, y + 1.5f, 4), Vector3.UnitX, 6f, out var hit));
        Assert.True(hit.Entity.Has<ScatterCollider>(), "the ray should stop at the row of trees");

        // The navmesh: the terrain plus the trees (every instance, streamed in or not). The straight line crosses the
        // row, so the path goes around its end, past |z| = 24.
        var mesh = t.Get<NavMesh3D>();
        Assert.Contains(mesh.Sources, s => s is TerrainNavGeometrySource);
        Assert.Contains(mesh.Sources, s => s is ScatterNavGeometrySource);
        var geometry = new NavGeometry();
        foreach (var source in mesh.Sources) source.Collect(t.World, geometry);
        mesh.Bake(geometry);
        Assert.True(mesh.IsReady);
        Assert.True(terrains.SampleHeight(new Vector3(-12, 0, 0), out var startY));
        Assert.True(terrains.SampleHeight(new Vector3(12, 0, 0), out var endY));
        Span<Vector3> corners = stackalloc Vector3[64];
        var status = mesh.FindPath(new Vector3(-12, startY, 0), new Vector3(12, endY, 0), corners, out var n);
        Assert.Equal(NavPathStatus.Complete, status);
        var maxZ = 0f;
        for (var i = 0; i < n; i++)
        {
            Assert.True(terrains.SampleHeight(corners[i], out var ground));
            Assert.InRange(corners[i].Y, ground - 1f, ground + 1f); // on the terrain
            maxZ = MathF.Max(maxZ, MathF.Abs(corners[i].Z));
        }
        Assert.True(maxZ > 24f, $"the path should go around the row of trees (max |z| {maxZ})");
    }
}
