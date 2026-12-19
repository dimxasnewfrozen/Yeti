using System.Numerics;
using Yeti.Transforms;
using static Yeti.Physics2D.Tests.Kit2D;

namespace Yeti.Physics2D.Tests;

/// <summary>Joint2D lifecycle (D-039): creation, body loss, rebuilds, restores, breaking, runtime changes and roles.</summary>
public class Joints2DTests
{
    private static readonly RigidBody2D Floating = new() { GravityScale = 0 };

    /// <summary>A dynamic body at (0, 0) hanging from the world point (0, -50) by a joint of <paramref name="type"/>.</summary>
    private static Joint2D JointOf(JointType2D type) => type switch
    {
        JointType2D.Revolute => Joint2D.Revolute(default, new Vector2(0, -50), new Vector2(0, -50)), // pivot 50 px above
        JointType2D.Distance => Joint2D.Distance(default, Vector2.Zero, new Vector2(0, -50), 50),
        JointType2D.Prismatic => Joint2D.Prismatic(default, new Vector2(0, -50), new Vector2(0, -50), Vector2.UnitX),
        JointType2D.Wheel => Joint2D.Wheel(default, Vector2.Zero, new Vector2(0, -50), Vector2.UnitY) with { EnableLimit = true, Lower = 40, Upper = 60 },
        JointType2D.Weld => Joint2D.Weld(default, Vector2.Zero, Vector2.Zero),
        _ => Joint2D.TargetJoint(new Vector2(0, -50), maxForce: 1e7f),
    };

    [Theory]
    [InlineData(JointType2D.Revolute)]
    [InlineData(JointType2D.Distance)]
    [InlineData(JointType2D.Prismatic)]
    [InlineData(JointType2D.Wheel)]
    [InlineData(JointType2D.Weld)]
    [InlineData(JointType2D.Target)]
    public void Each_joint_type_is_built_and_holds_its_body(JointType2D type)
    {
        var app = NewApp(out var rec);
        var body = app.Box(Vector2.Zero);
        body.Add(JointOf(type));
        app.Step();
        Assert.True(app.Physics().HasJoint(body));
        Assert.Equal(1, app.Physics().JointCount);

        app.Step(120);
        var p = body.Pos();
        Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y));
        switch (type)
        {
            case JointType2D.Revolute: // hangs from the pivot: the body's anchor stays on (0, -50)
                Assert.Equal(new Vector2(0, -50), Vector2.Transform(new Vector2(0, -50), Matrix3x2.CreateRotation(body.Rot())) + p, new Vec2Tolerance(0.5f));
                break;
            case JointType2D.Distance: // a rod of length 50 from (0, -50)
                Assert.Equal(50f, Vector2.Distance(p, new Vector2(0, -50)), 1f);
                break;
            case JointType2D.Prismatic: // may only slide along x: gravity can't move it
                Assert.Equal(0f, p.Y, 0.5f);
                Assert.Equal(0f, body.Rot(), 0.01f);
                break;
            case JointType2D.Wheel: // hangs on its suspension, within the 40..60 px limit below the anchor
                Assert.InRange(p.Y + 50, 39f, 61f);
                Assert.Equal(0f, p.X, 0.5f);
                break;
            case JointType2D.Weld: // glued to the world where it started
                Assert.Equal(Vector2.Zero, p, new Vec2Tolerance(0.5f));
                break;
            default: // pulled up to the target against gravity
                Assert.True(p.Y < -40, $"target joint should lift the body, got {p}");
                break;
        }
        Assert.Empty(rec.Broken);
    }

    [Fact]
    public void Deleting_a_body_reports_BodyRemoved_exactly_once_and_the_joint_stops_acting()
    {
        var app = NewApp(out var rec);
        var a = app.Box(Vector2.Zero);
        var b = app.Box(new Vector2(0, -50));
        b.Get<RigidBody2D>().Type = BodyType2D.Static;
        var joint = app.World.CreateEntity(Joint2D.Distance(b, Vector2.Zero, Vector2.Zero, 50) with { BodyA = a });
        app.Step();
        Assert.True(app.Physics().HasJoint(joint));

        b.Delete();
        app.Step(30);

        var broken = Assert.Single(rec.Broken);
        Assert.Equal(joint, broken.Joint);
        Assert.Equal(JointBreakReason2D.BodyRemoved, broken.Reason);
        Assert.Equal(0f, broken.Magnitude);
        Assert.False(app.Physics().HasJoint(joint));
        Assert.False(joint.Get<Joint2D>().Broken); // BodyRemoved doesn't set Broken
        Assert.True(a.Pos().Y > 100, "with its anchor gone the body falls freely");
    }

    [Fact]
    public void Removing_a_body_component_reports_once_and_re_adding_it_restores_the_joint_silently()
    {
        var app = NewApp(out var rec);
        var body = app.Box(Vector2.Zero);
        body.Add(JointOf(JointType2D.Distance));
        app.Step();

        var collider = body.Get<Collider2D>();
        body.Remove<Collider2D>();
        app.Step(5);
        Assert.Equal(JointBreakReason2D.BodyRemoved, Assert.Single(rec.Broken).Reason);
        Assert.False(app.Physics().HasJoint(body));

        rec.Clear();
        body.Add(collider);
        app.Step(60);
        Assert.True(app.Physics().HasJoint(body));
        Assert.Empty(rec.Broken);
        Assert.Equal(50f, Vector2.Distance(body.Pos(), new Vector2(0, -50)), 1f);
    }

    [Fact]
    public void Deleting_the_joint_entity_with_its_body_is_silent()
    {
        var app = NewApp(out var rec);
        var body = app.Box(Vector2.Zero);
        body.Add(JointOf(JointType2D.Revolute));
        app.Step();
        body.Delete();
        app.Step(3);
        Assert.Empty(rec.Broken);
        Assert.Equal(0, app.Physics().JointCount);
    }

    [Fact]
    public void Changing_a_body_shape_or_settings_keeps_the_joint_without_events()
    {
        var app = NewApp(out var rec);
        var body = app.Box(Vector2.Zero);
        body.Add(JointOf(JointType2D.Distance));
        app.Step(30);

        body.Get<Collider2D>() = Collider2D.Circle(15) with { Density = 3 };
        app.Step();
        Assert.True(app.Physics().HasJoint(body));
        body.Get<RigidBody2D>().LinearDamping = 0.5f;
        body.Get<Collider2D>().Friction = 0.1f;
        app.Step(60);

        Assert.True(app.Physics().HasJoint(body));
        Assert.Empty(rec.Broken);
        Assert.Equal(50f, Vector2.Distance(body.Pos(), new Vector2(0, -50)), 1f);
    }

    [Fact]
    public void Joints_are_rebuilt_after_a_world_snapshot_restore()
    {
        var app = NewApp(out var rec);
        var anchor = app.Body(new Vector2(0, -50), RigidBody2D.Static, Collider2D.Box(new Vector2(4, 4)));
        var body = app.Box(new Vector2(50, -50)); // starts sideways: it swings
        body.Add(Joint2D.Revolute(anchor, new Vector2(-50, 0), Vector2.Zero));
        app.Step(10);

        var scenes = app.Resources.Get<Scenes.Scenes>();
        using var stream = new MemoryStream();
        scenes.Save(app.World, stream);
        anchor.Delete();
        body.Delete();
        stream.Position = 0;
        var scene = scenes.Load(stream);
        Span<Entity> roots = new Entity[4];
        var n = scenes.SpawnAll(scene, app.World, roots);
        Assert.Equal(2, n);
        app.NotifyWorldRestored(); // bodies and joints are synced at once, without a step

        var restored = roots[..n].ToArray().Single(e => e.Has<Joint2D>());
        var restoredAnchor = restored.Get<Joint2D>().BodyB;
        Assert.True(restoredAnchor.IsAlive);
        Assert.True(app.Physics().HasJoint(restored));
        Assert.Equal(1, app.Physics().JointCount);

        app.Step(90);
        Assert.Empty(rec.Broken); // the old joint's loss isn't reported: its entity went with the restore
        Assert.Equal(50f, Vector2.Distance(restored.Pos(), restoredAnchor.Pos()), 1f);
    }

    [Fact]
    public void WorldRestored_without_changes_keeps_joints_acting()
    {
        var app = NewApp(out var rec);
        var body = app.Box(Vector2.Zero);
        body.Add(JointOf(JointType2D.Distance));
        app.Step(5);
        app.NotifyWorldRestored();
        Assert.True(app.Physics().HasJoint(body));
        app.Step(30);
        Assert.Empty(rec.Broken);
        Assert.Equal(50f, Vector2.Distance(body.Pos(), new Vector2(0, -50)), 1f);
    }

    [Fact]
    public void Break_force_breaks_once_sets_Broken_and_clearing_it_restores_the_joint()
    {
        var app = NewApp(out var rec);
        var body = app.Box(Vector2.Zero);
        body.Add(JointOf(JointType2D.Distance) with { BreakForce = 1f }); // far below the body's weight
        app.Step(30);

        var e = Assert.Single(rec.Broken);
        Assert.Equal(JointBreakReason2D.Force, e.Reason);
        Assert.True(e.Magnitude > 1f);
        Assert.True(body.Get<Joint2D>().Broken);
        Assert.False(app.Physics().HasJoint(body));
        Assert.Equal(0, app.Physics().JointCount);

        // Restore it: no break threshold, held again.
        body.Get<Transform2D>().Position = Vector2.Zero;
        app.Physics().SetVelocity(body, Vector2.Zero);
        ref var j = ref body.Get<Joint2D>();
        j.BreakForce = 0;
        j.Broken = false;
        rec.Clear();
        app.Step(90);
        Assert.True(app.Physics().HasJoint(body));
        Assert.Empty(rec.Broken);
        Assert.Equal(50f, Vector2.Distance(body.Pos(), new Vector2(0, -50)), 1f);
    }

    [Fact]
    public void Break_torque_breaks_a_weld_carrying_an_offset_weight()
    {
        var app = NewApp(out var rec);
        var body = app.Box(new Vector2(60, 0));
        // Welded to the world 60 px to its left: gravity on the body twists the weld.
        body.Add(Joint2D.Weld(default, new Vector2(-60, 0), Vector2.Zero) with { BreakTorque = 1f });
        app.Step(10);
        var e = Assert.Single(rec.Broken);
        Assert.Equal(JointBreakReason2D.Torque, e.Reason);
        Assert.True(body.Get<Joint2D>().Broken);
        app.Step(10);
        Assert.Single(rec.Broken); // reported once
    }

    [Fact]
    public void Joint_force_and_torque_are_reported_while_acting()
    {
        var app = NewApp();
        var body = app.Box(Vector2.Zero);
        body.Add(JointOf(JointType2D.Distance));
        app.Step(120);
        var force = app.Physics().GetJointForce(body);
        // Holding the body still: the rod carries its weight (mass = density 1 x (20/32 m)^2, g = 980 px/s^2).
        var weight = (20f / 32) * (20f / 32) * 980f;
        Assert.Equal(weight, force.Length(), weight * 0.05f);
        Assert.Equal(50f, app.Physics().GetJointTranslation(body), 1f); // a distance joint's current length
    }

    [Fact]
    public void Runtime_motor_changes_take_effect_and_motors_turn_A_relative_to_B()
    {
        var app = NewApp();
        var wheel = app.Body(Vector2.Zero, Floating, Collider2D.Circle(10));
        wheel.Add(Joint2D.Revolute(default, Vector2.Zero, Vector2.Zero) with { EnableMotor = true, MotorSpeed = 2f, MaxMotorForce = 1e9f });
        app.Step(30);
        Assert.Equal(2f, app.Physics().GetAngularVelocity(wheel), 0.05f);
        // Hinged to the world, the joint angle is the body's own rotation (A relative to B), increasing with the motor.
        Assert.Equal(Wrap(wheel.Rot()), Wrap(app.Physics().GetJointAngle(wheel)), 0.02f);
        Assert.True(app.Physics().GetJointAngle(wheel) > 0.5f);

        wheel.Get<Joint2D>().MotorSpeed = -3f;
        app.Step(10);
        Assert.Equal(-3f, app.Physics().GetAngularVelocity(wheel), 0.05f);

        wheel.Get<Joint2D>().EnableMotor = false;
        app.Physics().SetAngularVelocity(wheel, 0);
        app.Step(10);
        Assert.Equal(0f, app.Physics().GetAngularVelocity(wheel), 0.05f);
    }

    [Fact]
    public void Runtime_limit_changes_take_effect()
    {
        var app = NewApp();
        var arm = app.Body(Vector2.Zero, Floating, Collider2D.Box(new Vector2(40, 6)));
        arm.Add(Joint2D.Revolute(default, Vector2.Zero, Vector2.Zero) with
        {
            EnableMotor = true,
            MotorSpeed = 3f,
            MaxMotorForce = 200f,
            EnableLimit = true,
            Lower = -0.5f,
            Upper = 0.5f,
        });
        app.Step(60);
        Assert.Equal(0.5f, app.Physics().GetJointAngle(arm), 0.05f);

        arm.Get<Joint2D>().Upper = 0.2f;
        app.Step(60);
        Assert.Equal(0.2f, app.Physics().GetJointAngle(arm), 0.05f);

        ref var j = ref arm.Get<Joint2D>();
        j.MotorSpeed = -3f;
        j.Lower = -0.3f;
        app.Step(60);
        Assert.Equal(-0.3f, app.Physics().GetJointAngle(arm), 0.05f);
    }

    [Fact]
    public void Joint_angle_is_body_A_relative_to_body_B()
    {
        var app = NewApp();
        var b = app.Body(new Vector2(-30, 0), RigidBody2D.Kinematic, Collider2D.Circle(5));
        var a = app.Body(Vector2.Zero, Floating, Collider2D.Circle(5));
        a.Get<Transform2D>().Rotation = 0.4f;
        b.Get<Transform2D>().Rotation = 0.1f;
        // ReferenceAngle 0.3: the start pose is joint angle 0.
        a.Add(Joint2D.Revolute(b, Vector2.Zero, new Vector2(30, 0)) with { ReferenceAngle = 0.3f });
        app.Step();
        Assert.Equal(0f, app.Physics().GetJointAngle(a), 0.01f);

        a.Get<Transform2D>().Rotation = 0.9f; // A turns +0.5 relative to B
        app.Step();
        Assert.Equal(0.5f, app.Physics().GetJointAngle(a), 0.05f);
    }

    [Fact]
    public void Prismatic_translation_is_body_A_relative_to_body_B_along_the_axis()
    {
        var app = NewApp();
        var b = app.Body(Vector2.Zero, RigidBody2D.Static, Collider2D.Box(new Vector2(4, 4)));
        var a = app.Body(new Vector2(40, 0), Floating, Collider2D.Box(new Vector2(4, 4)));
        a.Add(Joint2D.Prismatic(b, Vector2.Zero, Vector2.Zero, Vector2.UnitX) with { CollideConnected = true });
        app.Step();
        Assert.Equal(40f, app.Physics().GetJointTranslation(a), 0.1f); // A is 40 px along +X from B

        // A positive motor speed moves A in +axis relative to B.
        a.Get<Joint2D>() = a.Get<Joint2D>() with { EnableMotor = true, MotorSpeed = 60f, MaxMotorForce = 1e9f };
        app.Step(60);
        Assert.Equal(100f, a.Pos().X, 2f);
        Assert.Equal(100f, app.Physics().GetJointTranslation(a), 2f);
        Assert.Equal(0f, a.Pos().Y, 0.1f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollideConnected_controls_contacts_between_jointed_bodies(bool collide)
    {
        var app = NewApp(out var rec);
        var ground = app.Ground();
        var box = app.Box(new Vector2(0, 85)); // pinned 5 px into the ground
        box.Add(Joint2D.Revolute(ground, Vector2.Zero, new Vector2(0, -15)) with { CollideConnected = collide });
        app.Step(60);
        Assert.Equal(collide, rec.Touched(box, ground));

        // Without the joint they collide again.
        if (!collide)
        {
            box.Remove<Joint2D>();
            box.Get<Transform2D>().Position = new Vector2(0, 40);
            rec.Clear();
            app.Step(60);
            Assert.True(rec.Touched(box, ground));
        }
    }

    [Fact]
    public void Recycled_joint_entity_ids_get_a_fresh_joint()
    {
        var app = NewApp(out var rec);
        var a = app.Box(Vector2.Zero);
        var j1 = app.World.CreateEntity(JointOf(JointType2D.Distance) with { BodyA = a });
        app.Step();
        j1.Delete();
        var j2 = app.World.CreateEntity(JointOf(JointType2D.Revolute) with { BodyA = a });
        app.Step(30);
        Assert.Equal(1, app.Physics().JointCount);
        Assert.True(app.Physics().HasJoint(j2));
        Assert.False(app.Physics().HasJoint(j1));
        Assert.Empty(rec.Broken);
    }
}

/// <summary>Compares vectors per component within a tolerance.</summary>
internal sealed class Vec2Tolerance(float tolerance) : IEqualityComparer<Vector2>
{
    public bool Equals(Vector2 x, Vector2 y) => Vector2.Distance(x, y) <= tolerance;
    public int GetHashCode(Vector2 obj) => 0;
}
