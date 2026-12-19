using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Physics3D.Tests;

/// <summary>M15 polish: waking on filter changes, children following their bodies, trigger raycasts, joint debug shapes, local anchors.</summary>
public class Polish3DTests
{
    // ---------------------------------------------------------------- a changed filter wakes sleepers

    [Fact]
    public void A_body_sleeping_on_a_static_wakes_and_falls_when_the_static_stops_colliding()
    {
        var app = Kit3D.NewApp(out var rec);
        var ground = app.Ground();
        var cube = app.Cube(new Vector3(0, 0.5f, 0));
        app.Step(180);
        Assert.False(app.Physics().IsAwake(cube), "the cube should have gone to sleep on the ground");
        rec.Clear();

        ground.Get<Collider3D>().Mask = 0; // the floor stops colliding with everything
        app.Step(30);

        Assert.Contains(rec.End, e => (e.A == cube && e.B == ground) || (e.A == ground && e.B == cube));
        Assert.True(cube.Pos().Y < -0.5f, $"the cube should fall through, at {cube.Pos()}");
    }

    [Fact]
    public void A_body_sleeping_on_a_kinematic_wakes_when_the_kinematic_stops_colliding()
    {
        var app = Kit3D.NewApp();
        var platform = app.Body(new Vector3(0, -0.5f, 0), RigidBody3D.Kinematic, Collider3D.Box(new Vector3(10, 1, 10)));
        var cube = app.Cube(new Vector3(0, 0.5f, 0));
        app.Step(180);
        Assert.False(app.Physics().IsAwake(cube));

        platform.Get<Collider3D>().Mask = 0; // only the platform changes: kinematics aren't in the cube's island
        app.Step(30);
        Assert.True(cube.Pos().Y < -0.5f, $"{cube.Pos()}");
    }

    // ---------------------------------------------------------------- children follow in the same step

    [Theory]
    [InlineData(BodyType3D.Static)]
    [InlineData(BodyType3D.Kinematic)]
    public void Static_and_kinematic_children_follow_a_moving_body_in_the_same_step(BodyType3D childType)
    {
        var app = Kit3D.NewApp(new Physics3DConfig { Gravity = Vector3.Zero });
        var parent = app.Cube(Vector3.Zero);
        var child = app.World.CreateEntity(new Transform3D(new Vector3(3, 0, 0)), new RigidBody3D(childType),
            Collider3D.Sphere(0.1f) with { IsTrigger = true });
        parent.AddChild(child);
        app.Step();
        app.Physics().SetVelocity(parent, new Vector3(0, 0, 30)); // 0.5 m per step

        var found = new List<Entity>();
        for (var step = 0; step < 10; step++)
        {
            app.Step();
            var expected = parent.Pos() + new Vector3(3, 0, 0);
            app.Physics().OverlapSphere(expected, 0.01f, found);
            Assert.True(found.Contains(child), $"step {step}: the child's body should be at {expected}, with its parent");
        }
    }

    // ---------------------------------------------------------------- raycasts and triggers

    [Fact]
    public void Raycasts_skip_triggers_by_default_and_can_include_them()
    {
        var app = Kit3D.NewApp();
        var trigger = app.Body(new Vector3(5, 0, 0), RigidBody3D.Static, Collider3D.Box(Vector3.One) with { IsTrigger = true });
        var wall = app.Body(new Vector3(10, 0, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 4, 4)));
        app.Step();

        Assert.True(app.Physics().Raycast(Vector3.Zero, Vector3.UnitX, 20, out var hit));
        Assert.Equal(wall, hit.Entity);
        Assert.True(app.Physics().Raycast(Vector3.Zero, Vector3.UnitX, 20, uint.MaxValue, includeTriggers: true, out hit));
        Assert.Equal(trigger, hit.Entity);
        Assert.Equal(4.5f, hit.Point.X, 0.01f);
    }

    // ---------------------------------------------------------------- joint debug shapes

    [Fact]
    public void Joint_debug_shapes_give_world_anchors_axes_limits_and_angle()
    {
        var app = Kit3D.NewApp(new Physics3DConfig { Gravity = Vector3.Zero });
        var door = app.Cube(new Vector3(2, 1, 0));
        door.Add(Joint3D.Hinge(default, new Vector3(-0.5f, 0, 0), new Vector3(1.5f, 1, 0), Vector3.UnitY, Vector3.UnitY) with
        {
            EnableLimit = true,
            Lower = -1f,
            Upper = 1f,
            EnableMotor = true,
            MotorSpeed = 0.6f,
            MaxMotorForce = 1000,
        });
        var pulled = app.Cube(new Vector3(-3, 0, 0));
        pulled.Add(Joint3D.TargetJoint(new Vector3(-3, 2, 0), 100f));
        app.Step();

        var shapes = new List<JointDebugShape3D>();
        Assert.Equal(2, app.Physics().GetJointDebugShapes(shapes));
        var h = shapes.Single(s => s.Joint == door);
        Kit3D.Near(new Vector3(1.5f, 1, 0), h.AnchorB, 1e-3f);
        Kit3D.Near(h.AnchorB, h.AnchorA, 0.02f);
        Kit3D.Near(Vector3.UnitY, h.AxisB, 1e-4f);
        Assert.True(MathF.Abs(Vector3.Dot(h.ZeroDirection, h.AxisB)) < 1e-4f, "the zero direction is perpendicular to the axis");
        Assert.True(h.LimitEnabled);
        Assert.Equal(1f, h.Upper);

        app.Step(30); // the motor turns the door at 0.6 rad/s
        app.Physics().GetJointDebugShapes(shapes);
        h = shapes.Single(s => s.Joint == door);
        Assert.InRange(h.Angle, 0.2f, 0.4f);
        Assert.Equal(Kit3D.Yaw(door.Rot()), h.Angle, 0.02f); // right-handed about +Y, like the door's own rotation

        var t = shapes.Single(s => s.Joint == pulled);
        Kit3D.Near(new Vector3(-3, 2, 0), t.AnchorB, 1e-4f);
    }

    // ---------------------------------------------------------------- anchors relative to the placement

    [Fact]
    public void A_local_world_anchor_holds_the_body_at_its_placement()
    {
        var app = Kit3D.NewApp();
        var local = app.Cube(new Vector3(5, 3, 0));
        local.Add(Joint3D.BallSocket(default, Vector3.Zero, Vector3.Zero) with { AnchorSpace = AnchorSpace3D.Local });
        var world = app.Cube(new Vector3(-5, 3, 0));
        world.Add(Joint3D.BallSocket(default, Vector3.Zero, Vector3.Zero)); // pulled to the world origin
        app.Step(90);

        Kit3D.Near(new Vector3(5, 3, 0), local.Pos(), 0.05f);
        Assert.True(Vector3.Distance(new Vector3(-5, 3, 0), world.Pos()) > 1f, $"{world.Pos()}");
    }

    [Fact]
    public void A_local_hinge_turns_with_the_placement_so_its_angle_starts_at_zero()
    {
        var app = Kit3D.NewApp(new Physics3DConfig { Gravity = Vector3.Zero });
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f);
        var root = app.World.CreateEntity(new Transform3D(new Vector3(0, 2, 0), yaw));
        var door = app.Cube(Vector3.Zero);
        root.AddChild(door);
        // Hinge about the entity's own +X (world: +X turned by the yaw), anchored 1 m along its +Z.
        door.Add(Joint3D.Hinge(default, new Vector3(0, 0, 1), new Vector3(0, 0, 1), Vector3.UnitX, Vector3.UnitX) with
        {
            AnchorSpace = AnchorSpace3D.Local,
        });
        var plain = app.Cube(new Vector3(10, 0, 0));
        plain.Get<Transform3D>().Rotation = yaw;
        plain.Add(Joint3D.Hinge(default, Vector3.Zero, new Vector3(10, 0, 0), Vector3.UnitY, Vector3.UnitY));
        app.Step();

        var shapes = new List<JointDebugShape3D>();
        app.Physics().GetJointDebugShapes(shapes);
        var d = shapes.Single(s => s.Joint == door);
        Kit3D.Near(Vector3.Transform(new Vector3(0, 0, 1), yaw) + new Vector3(0, 2, 0), d.AnchorB, 1e-3f);
        Kit3D.Near(Vector3.Transform(Vector3.UnitX, yaw), d.AxisB, 1e-4f);
        Assert.Equal(0f, d.Angle, 1e-3f);
        // A world-space hinge on a body that starts turned reads that turn as its angle.
        Assert.Equal(0.5f, shapes.Single(s => s.Joint == plain).Angle, 1e-3f);
    }

    [Fact]
    public void Moving_the_entity_outside_the_simulation_moves_a_local_anchor()
    {
        var app = Kit3D.NewApp();
        var cube = app.Cube(new Vector3(0, 3, 0));
        cube.Add(Joint3D.BallSocket(default, Vector3.Zero, Vector3.Zero) with { AnchorSpace = AnchorSpace3D.Local });
        app.Step(30);
        cube.Get<Transform3D>().Position = new Vector3(4, 6, -2); // an edit or teleport
        app.Step(60);
        Kit3D.Near(new Vector3(4, 6, -2), cube.Pos(), 0.05f);
    }
}
