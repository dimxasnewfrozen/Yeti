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
        t.World.CreateEntity(new Transform3D(), new ScatterColliders(asset, Collider3D.Capsule(0.5f, 4f, new Vector3(0, 2, 0)), default) { Radius = 12f });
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
}
