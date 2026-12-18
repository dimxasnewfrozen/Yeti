using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Tests;

/// <summary>
/// <see cref="WorldTransforms"/>: world positions and teleports through a parent chain, computed from the transforms
/// themselves, so they hold before propagation updates <see cref="WorldMatrix"/>.
/// </summary>
public class WorldTransformsTests
{
    private static void Near(Vector2 expected, Vector2 actual) =>
        Assert.True(Vector2.Distance(expected, actual) < 1e-3f, $"expected {expected}, got {actual}");

    private static void Near(Vector3 expected, Vector3 actual) =>
        Assert.True(Vector3.Distance(expected, actual) < 1e-3f, $"expected {expected}, got {actual}");

    [Fact]
    public void World_positions_compose_the_parent_chain_without_propagation()
    {
        var world = new World();
        var root = world.CreateEntity(new Transform2D { Position = new Vector2(100, 0), Rotation = MathF.PI / 2, Scale = new Vector2(2) });
        var group = world.CreateEntity(); // no transform: identity
        var child = world.CreateEntity(new Transform2D { Position = new Vector2(10, 0), Scale = Vector2.One });
        root.AddChild(group);
        group.AddChild(child);

        Near(new Vector2(100, 20), child.WorldPosition2D()); // (10, 0) * 2, turned 90 degrees
        Near(new Vector2(100, 0), root.WorldPosition2D());
        Near(new Vector2(100, 22), child.LocalToWorld(new Vector2(1, 0)));
        Assert.Equal(Matrix4x4.Identity, root.ParentWorldMatrix());
    }

    [Fact]
    public void Teleporting_to_a_world_point_sets_the_local_position_and_the_interpolation_snapshot()
    {
        var world = new World();
        var root = world.CreateEntity(new Transform2D { Position = new Vector2(100, 0), Scale = new Vector2(2) });
        var child = world.CreateEntity(new Transform2D { Position = Vector2.Zero, Rotation = 1f, Scale = Vector2.One });
        root.AddChild(child);
        child.EnableInterpolation();

        child.TeleportToWorld(new Vector2(120, 40));
        Near(new Vector2(10, 20), child.Get<Transform2D>().Position);
        Assert.Equal(1f, child.Get<Transform2D>().Rotation);
        Assert.Equal(child.Get<Transform2D>(), child.Get<PreviousTransform2D>().Value);
        Near(new Vector2(120, 40), child.WorldPosition2D());
    }

    [Fact]
    public void Three_d_entities_teleport_in_three_d_and_bad_chains_throw()
    {
        var world = new World();
        var root = world.CreateEntity(new Transform3D(new Vector3(0, 5, 0)));
        var child = world.CreateEntity(new Transform3D(Vector3.Zero));
        root.AddChild(child);
        child.TeleportToWorld(new Vector3(1, 2, 3));
        Near(new Vector3(1, -3, 3), child.Get<Transform3D>().Position);
        Near(new Vector3(1, 2, 3), child.WorldPosition());

        Assert.Throws<InvalidOperationException>(() => world.CreateEntity().TeleportToWorld(Vector3.One));
        var flat = world.CreateEntity(new Transform3D(Vector3.Zero, Quaternion.Identity, Vector3.Zero));
        var under = world.CreateEntity(new Transform3D(Vector3.Zero));
        flat.AddChild(under);
        Assert.Throws<InvalidOperationException>(() => under.TeleportToWorld(Vector3.One));
    }
}
