using System.Numerics;
using Yeti.Transforms;
using static Yeti.Physics3D.Tests.Kit3D;

namespace Yeti.Physics3D.Tests;

/// <summary>Joint3D lifecycle (D-039, D-041 review notes): creation, body loss, rebuilds, restores, breaking, runtime changes, roles, no-collide.</summary>
public class Joints3DTests
{
    private static readonly RigidBody3D Floating = new() { GravityScale = 0 };
    private static readonly Vector3 Pivot = new(0, 1, 0);

    /// <summary>A joint holding a cube at the origin from the world point (0, 1, 0).</summary>
    private static Joint3D JointOf(JointType3D type) => type switch
    {
        JointType3D.BallSocket => Joint3D.BallSocket(default, Pivot, Pivot),
        JointType3D.Hinge => Joint3D.Hinge(default, Pivot, Pivot, Vector3.UnitZ, Vector3.UnitZ),
        JointType3D.Distance => Joint3D.Distance(default, Vector3.Zero, Pivot, 1),
        JointType3D.Weld => Joint3D.Weld(default, Vector3.Zero, Vector3.Zero),
        JointType3D.Slider => Joint3D.Slider(default, Vector3.Zero, Vector3.Zero, Vector3.UnitX),
        JointType3D.SwingTwist => Joint3D.SwingTwist(default, Pivot, Pivot, Vector3.UnitY, Vector3.UnitY, 0.5f, -0.3f, 0.3f),
        _ => Joint3D.TargetJoint(new Vector3(0, 2, 0), maxForce: 1000),
    };

    [Theory]
    [InlineData(JointType3D.BallSocket)]
    [InlineData(JointType3D.Hinge)]
    [InlineData(JointType3D.Distance)]
    [InlineData(JointType3D.Weld)]
    [InlineData(JointType3D.Slider)]
    [InlineData(JointType3D.SwingTwist)]
    [InlineData(JointType3D.Target)]
    public void Each_joint_type_is_built_and_holds_its_body(JointType3D type)
    {
        var app = NewApp(out var rec);
        var cube = app.Cube(Vector3.Zero);
        cube.Add(JointOf(type));
        app.Step();
        Assert.True(app.Physics().HasJoint(cube));
        Assert.Equal(1, app.Physics().JointCount);

        app.Step(120);
        var p = cube.Pos();
        switch (type)
        {
            case JointType3D.Target:
                Assert.True(p.Y > 1.5f, $"the target joint lifts the cube, got {p}");
                break;
            case JointType3D.Distance:
                Assert.Equal(1f, Vector3.Distance(p, Pivot), 0.05f);
                break;
            default: // hanging straight below the pivot, or held in place: it doesn't fall
                Near(Vector3.Zero, p, 0.05f);
                break;
        }
        Assert.Empty(rec.Broken);
    }

    [Fact]
    public void Deleting_a_body_reports_BodyRemoved_exactly_once()
    {
        var app = NewApp(out var rec);
        var a = app.Cube(Vector3.Zero);
        var b = app.Body(Pivot * 2, RigidBody3D.Static, Collider3D.Box(new Vector3(0.2f, 0.2f, 0.2f)));
        var joint = app.World.CreateEntity(Joint3D.Distance(b, Vector3.Zero, Vector3.Zero, 2) with { BodyA = a });
        app.Step();
        Assert.True(app.Physics().HasJoint(joint));

        b.Delete();
        app.Step(30);
        var e = Assert.Single(rec.Broken);
        Assert.Equal((joint, JointBreakReason3D.BodyRemoved, 0f), (e.Joint, e.Reason, e.Magnitude));
        Assert.False(app.Physics().HasJoint(joint));
        Assert.False(joint.Get<Joint3D>().Broken);
        Assert.True(a.Pos().Y < -1, "the body falls once its anchor is gone");
    }

    [Fact]
    public void Removing_a_body_component_reports_once_and_re_adding_it_rebuilds_silently()
    {
        var app = NewApp(out var rec);
        var cube = app.Cube(Vector3.Zero);
        cube.Add(JointOf(JointType3D.Distance));
        app.Step();
        var body = cube.Get<RigidBody3D>();
        cube.Remove<RigidBody3D>();
        app.Step(5);
        Assert.Equal(JointBreakReason3D.BodyRemoved, Assert.Single(rec.Broken).Reason);

        rec.Clear();
        cube.Get<Transform3D>().Position = Vector3.Zero;
        cube.Add(body);
        app.Step(60);
        Assert.True(app.Physics().HasJoint(cube));
        Assert.Empty(rec.Broken);
        Assert.Equal(1f, Vector3.Distance(cube.Pos(), Pivot), 0.05f);
    }

    [Fact]
    public void Rebuilding_a_body_for_a_new_shape_or_type_keeps_the_joint_silently()
    {
        var app = NewApp(out var rec);
        var anchor = app.Body(Pivot, RigidBody3D.Static, Collider3D.Sphere(0.1f));
        var cube = app.Cube(Vector3.Zero);
        cube.Add(Joint3D.Distance(anchor, Vector3.Zero, Vector3.Zero, 1));
        app.Step(30);

        cube.Get<Collider3D>() = Collider3D.Sphere(0.4f); // shape change: the Bepu body is rebuilt
        app.Step();
        Assert.True(app.Physics().HasJoint(cube));
        anchor.Get<Collider3D>() = Collider3D.Sphere(0.2f); // and the static side's anchor
        app.Step();
        cube.Get<RigidBody3D>().Type = BodyType3D.Kinematic;
        app.Step();
        cube.Get<RigidBody3D>().Type = BodyType3D.Dynamic;
        app.Step(60);

        Assert.True(app.Physics().HasJoint(cube));
        Assert.Empty(rec.Broken);
        Assert.Equal(1f, Vector3.Distance(cube.Pos(), Pivot), 0.05f);
    }

    [Fact]
    public void A_moved_static_anchor_carries_its_joints()
    {
        var app = NewApp();
        var anchor = app.Body(Pivot, RigidBody3D.Static, Collider3D.Sphere(0.1f));
        var cube = app.Cube(Vector3.Zero);
        cube.Add(Joint3D.Distance(anchor, Vector3.Zero, Vector3.Zero, 1) with { CollideConnected = true });
        app.Step(30);
        anchor.Get<Transform3D>().Position = new Vector3(5, 1, 0);
        app.Step(240);
        Assert.Equal(1f, Vector3.Distance(cube.Pos(), new Vector3(5, 1, 0)), 0.05f);
    }

    [Fact]
    public void Joints_are_rebuilt_after_a_world_snapshot_restore()
    {
        var app = NewApp(out var rec);
        var anchor = app.Body(Pivot, RigidBody3D.Static, Collider3D.Sphere(0.1f));
        var cube = app.Cube(new Vector3(1, 1, 0)); // starts sideways: it swings
        cube.Add(Joint3D.BallSocket(anchor, new Vector3(-1, 0, 0), Vector3.Zero));
        app.Step(10);

        var scenes = app.Resources.Get<Scenes.Scenes>();
        using var stream = new MemoryStream();
        scenes.Save(app.World, stream);
        anchor.Delete();
        cube.Delete();
        stream.Position = 0;
        Span<Entity> roots = new Entity[4];
        var n = scenes.SpawnAll(scenes.Load(stream), app.World, roots);
        app.NotifyWorldRestored();

        var restored = roots[..n].ToArray().Single(e => e.Has<Joint3D>());
        var restoredAnchor = restored.Get<Joint3D>().BodyB;
        Assert.True(app.Physics().HasJoint(restored));
        Assert.Equal(1, app.Physics().JointCount);
        app.Step(120);
        Assert.Empty(rec.Broken);
        Assert.Equal(1f, Vector3.Distance(restored.Pos(), restoredAnchor.Pos()), 0.05f);
        Assert.Equal(1, Assert.Single(app.NoCollide().Values.Cast<int>())); // the old joint's pair was released
    }

    [Fact]
    public void Break_force_breaks_once_and_clearing_Broken_restores_the_joint()
    {
        var app = NewApp(out var rec);
        var cube = app.Cube(Vector3.Zero);
        cube.Add(JointOf(JointType3D.Distance) with { BreakForce = 0.5f }); // the cube weighs about 9.8 N
        app.Step(10);
        var e = Assert.Single(rec.Broken);
        Assert.Equal(JointBreakReason3D.Force, e.Reason);
        Assert.True(e.Magnitude > 0.5f);
        Assert.True(cube.Get<Joint3D>().Broken);
        Assert.Equal(0, app.Physics().JointCount);
        app.Step(10);
        Assert.Single(rec.Broken);

        cube.Get<Transform3D>().Position = Vector3.Zero;
        app.Physics().SetVelocity(cube, Vector3.Zero);
        ref var j = ref cube.Get<Joint3D>();
        j.BreakForce = 0;
        j.Broken = false;
        rec.Clear();
        app.Step(120);
        Assert.True(app.Physics().HasJoint(cube));
        Assert.Empty(rec.Broken);
        Assert.Equal(1f, Vector3.Distance(cube.Pos(), Pivot), 0.05f);
    }

    [Fact]
    public void Break_torque_breaks_a_weld_carrying_an_offset_weight()
    {
        var app = NewApp(out var rec);
        var cube = app.Cube(new Vector3(2, 0, 0));
        cube.Add(Joint3D.Weld(default, new Vector3(-2, 0, 0), Vector3.Zero) with { BreakTorque = 0.5f });
        app.Step(10);
        var e = Assert.Single(rec.Broken);
        Assert.Equal(JointBreakReason3D.Torque, e.Reason);
        Assert.True(cube.Get<Joint3D>().Broken);
    }

    [Fact]
    public void Runtime_motor_changes_take_effect_and_turn_A_about_the_axis_by_the_right_hand_rule()
    {
        var app = NewApp();
        var wheel = app.Body(Vector3.Zero, Floating, Collider3D.Sphere(0.5f));
        wheel.Add(Joint3D.Hinge(default, Vector3.Zero, Vector3.Zero, Vector3.UnitY, Vector3.UnitY) with
        {
            EnableMotor = true,
            MotorSpeed = 2f,
            MaxMotorForce = 1000f,
        });
        app.Step(30);
        Assert.Equal(2f, app.Physics().GetAngularVelocity(wheel).Y, 0.1f);
        Assert.True(Yaw(wheel.Rot()) > 0.5f, "a positive speed turns counter-clockwise seen from +Y");

        wheel.Get<Joint3D>().MotorSpeed = -3f;
        app.Step(15);
        Assert.Equal(-3f, app.Physics().GetAngularVelocity(wheel).Y, 0.1f);
    }

    [Fact]
    public void Runtime_limit_changes_take_effect()
    {
        var app = NewApp();
        var door = app.Body(Vector3.Zero, Floating, Collider3D.Box(new Vector3(1, 2, 0.1f)));
        door.Add(Joint3D.Hinge(default, Vector3.Zero, Vector3.Zero, Vector3.UnitY, Vector3.UnitY) with
        {
            EnableMotor = true,
            MotorSpeed = 2f,
            MaxMotorForce = 2f,
            EnableLimit = true,
            Lower = -0.5f,
            Upper = 0.5f,
        });
        app.Step(90);
        Assert.Equal(0.5f, Yaw(door.Rot()), 0.05f);

        door.Get<Joint3D>().Upper = 0.2f;
        app.Step(90);
        Assert.Equal(0.2f, Yaw(door.Rot()), 0.05f);

        ref var j = ref door.Get<Joint3D>();
        j.MotorSpeed = -2f;
        j.Lower = -0.3f;
        app.Step(120);
        Assert.Equal(-0.3f, Yaw(door.Rot()), 0.05f);
    }

    [Fact]
    public void Motor_speed_is_A_relative_to_B()
    {
        var app = NewApp();
        var b = app.Body(new Vector3(0, 0, 2), Floating, Collider3D.Sphere(0.5f));
        var a = app.Body(Vector3.Zero, Floating, Collider3D.Sphere(0.5f));
        a.Add(Joint3D.Hinge(b, Vector3.Zero, new Vector3(0, 0, -2), Vector3.UnitY, Vector3.UnitY) with
        {
            EnableMotor = true,
            MotorSpeed = 1.5f,
            MaxMotorForce = 1000f,
        });
        app.Step(30);
        var relative = app.Physics().GetAngularVelocity(a).Y - app.Physics().GetAngularVelocity(b).Y;
        Assert.Equal(1.5f, relative, 0.1f);
    }

    [Fact]
    public void Slider_motor_moves_A_along_B_s_axis()
    {
        var app = NewApp();
        var b = app.Body(Vector3.Zero, RigidBody3D.Static, Collider3D.Box(new Vector3(0.2f, 0.2f, 0.2f)));
        var a = app.Body(Vector3.Zero, Floating, Collider3D.Box(new Vector3(0.2f, 0.2f, 0.2f)));
        a.Add(Joint3D.Slider(b, Vector3.Zero, Vector3.Zero, Vector3.UnitX) with { EnableMotor = true, MotorSpeed = 1f, MaxMotorForce = 1000f });
        app.Step(60);
        Assert.Equal(1f, a.Pos().X, 0.1f);
        Assert.Equal(0f, a.Pos().Y, 0.02f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollideConnected_controls_contacts_and_no_collide_refcounts_return_to_zero(bool collide)
    {
        var app = NewApp(out var rec);
        var a = app.Cube(Vector3.Zero);
        var b = app.Body(new Vector3(0.8f, 0, 0), Floating, Collider3D.Box(Vector3.One)); // overlapping a
        a.Get<RigidBody3D>().GravityScale = 0;
        var j1 = app.World.CreateEntity(Joint3D.Distance(b, Vector3.Zero, Vector3.Zero, 0.8f) with { BodyA = a, CollideConnected = collide });
        var j2 = app.World.CreateEntity(Joint3D.BallSocket(b, new Vector3(0.4f, 0, 0), new Vector3(-0.4f, 0, 0)) with { BodyA = a, CollideConnected = collide });
        app.Step(10);
        Assert.Equal(collide, rec.Touched(a, b));
        var counts = app.NoCollide();
        if (collide) Assert.Empty(counts);
        else Assert.Equal(2, Assert.Single(counts.Values.Cast<int>()));

        j1.Delete();
        app.Step(5);
        if (!collide) Assert.Equal(1, Assert.Single(app.NoCollide().Values.Cast<int>()));
        j2.Get<Joint3D>().Broken = true; // a broken joint releases its pair too
        app.Step(5);
        Assert.Empty(app.NoCollide());
        j2.Delete();
        b.Delete();
        app.Step(5);
        Assert.Empty(app.NoCollide());
        Assert.Equal(0, app.Physics().JointCount);
    }

    [Fact]
    public void No_collide_refcounts_return_to_zero_after_body_loss_rebuild_and_restore()
    {
        var app = NewApp();
        var a = app.Cube(Vector3.Zero);
        var b = app.Cube(new Vector3(0, 2, 0));
        a.Add(Joint3D.Distance(b, Vector3.Zero, Vector3.Zero, 2));
        app.Step();
        Assert.Single(app.NoCollide());

        b.Get<Collider3D>() = Collider3D.Sphere(0.5f); // rebuild
        app.Step();
        Assert.Equal(1, Assert.Single(app.NoCollide().Values.Cast<int>()));
        app.NotifyWorldRestored();
        app.Step();
        Assert.Equal(1, Assert.Single(app.NoCollide().Values.Cast<int>()));

        b.Delete(); // body loss
        app.Step();
        Assert.Empty(app.NoCollide());
        a.Delete();
        app.Step();
        Assert.Empty(app.NoCollide());
    }
}
