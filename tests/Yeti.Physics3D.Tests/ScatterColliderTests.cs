using System.Numerics;
using Yeti.Scatter;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Physics3D.Tests;

/// <summary>M18: scatter instances get static colliders only near a focus, scaled per instance, and lose them again.</summary>
public class ScatterColliderTests
{
    [Fact]
    public void Colliders_stream_in_around_the_focus_and_out_again()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new Physics3DPlugin()));
        var data = new ScatterData(10f);
        for (var x = 0; x < 10; x++) data.Add(new ScatterInstance(new Vector3(x * 10 + 5, 0, 5), Quaternion.Identity, x == 0 ? 2f : 1f, x % 2));
        t.Files.Write("trees.scatter", data.ToBytes());
        var asset = ScatterAsset.LoadNow(t.Assets, "trees.scatter");
        // Prototype 0: a capsule; prototype 1: no collider.
        t.World.CreateEntity(new Transform3D(), new ScatterColliders(asset, Collider3D.Capsule(0.5f, 4f, new Vector3(0, 2, 0)), default) { Radius = 12f, UnloadRadius = 12f });
        var focus = t.World.CreateEntity(new Transform3D(new Vector3(0, 0, 5)));
        focus.AddTag<ScatterFocus>();
        t.StepFixed(2);

        // Chunks 0 and 1 (x 0..20) are within 12 m of x = 0; only chunk 0's instance has a collider.
        var bodies = WorldAssert.All<ScatterCollider>(t.World).ToList();
        var body = Assert.Single(bodies);
        Assert.Equal(new Vector3(5, 0, 5), body.Get<Transform3D>().Position);
        Assert.Equal(1f, body.Get<Collider3D>().Radius, 1e-5f); // scaled by the instance's 2
        Assert.Equal(new Vector3(0, 4, 0), body.Get<Collider3D>().Offset);
        var physics = t.Get<PhysicsWorld3D>();
        Assert.True(physics.Raycast(new Vector3(5, 3, -5), Vector3.UnitZ, 20f, out var hit));
        Assert.Equal(body, hit.Entity);

        // Walking along: the colliders follow.
        focus.Teleport(new Transform3D(new Vector3(60, 0, 5)));
        t.StepFixed(2);
        Assert.Equal([45f, 65f], WorldAssert.All<ScatterCollider>(t.World).Select(e => e.Get<Transform3D>().Position.X).Order());
        Assert.False(body.IsAlive);

        // No focus: none. Radius 0: all of them.
        focus.Delete();
        t.StepFixed(1);
        t.AssertNone<ScatterCollider>();
        foreach (var e in WorldAssert.All<ScatterColliders>(t.World)) e.Get<ScatterColliders>().Radius = 0;
        t.StepFixed(1);
        Assert.Equal(5, WorldAssert.All<ScatterCollider>(t.World).Count());
    }

    /// <summary>One instance per 10 m chunk along x (at x = 5, 15, ...), all with a 0.5 m capsule.</summary>
    private static (TestApp App, Entity Field) Row(int count, int perChunk = 1, Physics3DConfig? config = null, float radius = 12f, float unload = 16f)
    {
        var t = TestApp.Create(app => app.AddPlugin(new Physics3DPlugin(config)));
        var data = new ScatterData(10f);
        for (var x = 0; x < count; x++)
            for (var k = 0; k < perChunk; k++)
                data.Add(new ScatterInstance(new Vector3(x * 10 + 1 + k * 8f / perChunk, 0, 5), Quaternion.Identity, 1f, 0));
        t.Files.Write("row.scatter", data.ToBytes());
        var asset = ScatterAsset.LoadNow(t.Assets, "row.scatter");
        var field = t.World.CreateEntity(new Transform3D(), new ScatterColliders(asset, Collider3D.Capsule(0.5f, 4f, new Vector3(0, 2, 0))) { Radius = radius, UnloadRadius = unload });
        return (t, field);
    }

    [Fact]
    public void Pacing_along_a_chunk_border_does_not_churn_colliders()
    {
        var (t, _) = Row(10);
        using (t)
        {
            // Chunk 3 spans x 30..40; with a 12 m load radius it loads once the focus is at x >= 18.
            var focus = t.World.CreateEntity(new Transform3D(new Vector3(18.5f, 0, 5)));
            focus.AddTag<ScatterFocus>();
            t.StepFixed(2);
            var bodies = WorldAssert.All<ScatterCollider>(t.World).ToList();
            Assert.Contains(bodies, b => b.Get<Transform3D>().Position.X == 31f);
            var created = bodies.ToHashSet();

            // Pace back and forth across the load border (x 17.5 .. 18.5) for two seconds: nothing is deleted or made.
            for (var step = 0; step < 120; step++)
            {
                focus.Teleport(new Transform3D(new Vector3(step % 2 == 0 ? 17.5f : 18.5f, 0, 5)));
                t.StepFixed(1);
                Assert.True(created.SetEquals(WorldAssert.All<ScatterCollider>(t.World)), $"colliders changed at step {step}");
            }

            // Past the unload radius (16 m: focus below x = 14) chunk 3 lets go.
            focus.Teleport(new Transform3D(new Vector3(13.5f, 0, 5)));
            t.StepFixed(2);
            Assert.DoesNotContain(WorldAssert.All<ScatterCollider>(t.World), b => b.Get<Transform3D>().Position.X == 31f);
        }
    }

    [Fact]
    public void Spawning_respects_the_per_step_budget_nearest_chunks_first()
    {
        var (t, _) = Row(4, perChunk: 5, config: new Physics3DConfig { ScatterSpawnBudget = 3 }, radius: 0);
        using (t)
        {
            var focus = t.World.CreateEntity(new Transform3D(new Vector3(35, 0, 5)));
            focus.AddTag<ScatterFocus>();
            // The first step the field and focus have world matrices is the first that spawns.
            List<Entity> first = [];
            for (var step = 0; step < 3 && first.Count == 0; step++)
            {
                t.StepFixed(1);
                first = WorldAssert.All<ScatterCollider>(t.World).ToList();
            }
            Assert.Equal(3, first.Count);
            Assert.All(first, b => Assert.InRange(b.Get<Transform3D>().Position.X, 30f, 40f)); // the focus's chunk first
            var counts = new List<int>();
            for (var step = 0; step < 7; step++)
            {
                t.StepFixed(1);
                counts.Add(WorldAssert.All<ScatterCollider>(t.World).Count());
            }
            Assert.Equal([6, 9, 12, 15, 18, 20, 20], counts);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics3DPlugin(new Physics3DConfig { ScatterSpawnBudget = -1 }));
    }

    [Fact]
    public void Moving_the_field_moves_its_colliders()
    {
        var (t, field) = Row(3, radius: 0);
        using (t)
        {
            t.StepFixed(2);
            var bodies = WorldAssert.All<ScatterCollider>(t.World).OrderBy(b => b.Get<Transform3D>().Position.X).ToList();
            Assert.Equal([1f, 11f, 21f], bodies.Select(b => b.Get<Transform3D>().Position.X));
            var physics = t.Get<PhysicsWorld3D>();

            // Moved 100 m along z and scaled 2x: the same bodies, at the new place, with bigger capsules.
            field.Get<Transform3D>().Position = new Vector3(0, 0, 100);
            field.Get<Transform3D>().Scale = new Vector3(2);
            t.StepFixed(2);
            Assert.All(bodies, b => Assert.True(b.IsAlive));
            Assert.Equal([2f, 22f, 42f], bodies.Select(b => b.Get<Transform3D>().Position.X));
            Assert.All(bodies, b => Assert.Equal(110f, b.Get<Transform3D>().Position.Z, 1e-4f));
            Assert.All(bodies, b => Assert.Equal(1f, b.Get<Collider3D>().Radius, 1e-5f));
            Assert.True(physics.Raycast(new Vector3(22, 3, 90), Vector3.UnitZ, 40f, out var hit));
            Assert.Equal(bodies[1], hit.Entity);
            Assert.False(physics.Raycast(new Vector3(11, 3, -5), Vector3.UnitZ, 20f, out _)); // nothing left at the old place
        }
    }
}
