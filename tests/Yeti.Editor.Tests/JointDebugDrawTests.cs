using System.Numerics;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Physics2D;
using Yeti.Transforms;

namespace Yeti.Editor.Tests;

/// <summary>View &gt; Physics &gt; Joints: the runtime bridge to the physics worlds and the shapes it records.</summary>
public class JointDebugDrawTests
{
    private static App NewApp(bool physics)
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        if (physics) app.AddPlugin(new Physics2DPlugin(new Physics2DConfig { Gravity = Vector2.Zero }));
        app.Startup();
        return app;
    }

    /// <summary>A Draw from a client app that is built but never started (starting it needs a GPU).</summary>
    private static Draw NewDraw()
    {
        var client = new App();
        client.AddPlugin(new ClientPlugin());
        return client.Resources.Get<Draw>();
    }

    [Fact]
    public void Without_physics_there_is_nothing_to_draw()
    {
        Assert.Null(JointDebugDraw.TryCreate(NewApp(physics: false).Resources));
    }

    [Fact]
    public void The_bridge_reads_the_2D_world_s_joints_and_records_them()
    {
        var app = NewApp(physics: true);
        var box = app.World.CreateEntity(new Transform2D(new Vector2(100, 50)), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(20, 20)));
        box.Add(Joint2D.Revolute(default, new Vector2(-10, 0), new Vector2(90, 50)) with { EnableLimit = true, Lower = -0.5f, Upper = 0.25f });
        var target = app.Time.FixedTick + 1;
        while (app.Time.FixedTick < target) app.Update(1.0 / 60);

        var joints = JointDebugDraw.TryCreate(app.Resources);
        Assert.NotNull(joints);
        var draw = NewDraw();
        Assert.Equal(1, joints.Record(draw, Color.White));
        // The line and two anchor marks, a 16-segment limit arc and the angle tick.
        Assert.Equal(3 + 16 + 1, draw.Count);

        for (var i = 0; i < 60; i++) joints.Record(draw, Color.White); // grows Draw's buffer to 2048 commands (never cleared here)
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10; i++) joints.Record(draw, Color.White); // no reflection or boxing per frame
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Three_d_shapes_draw_their_axes_limits_and_swing_cone()
    {
        var draw = NewDraw();
        var hinge = new JointLines3D
        {
            Kind = JointKind.SwingTwist, AxisA = Vector3.UnitY, AxisB = Vector3.UnitY, ZeroDirection = Vector3.UnitX,
            LimitEnabled = true, Lower = -1, Upper = 1, MaxSwingAngle = 0.5f,
        };
        JointDebugDraw.Draw3D(draw, hinge, Color.White);
        // Line, two anchor spheres, two axes, the 16-segment twist arc, the tick, then the cone's 8 edges and 8 ring lines.
        Assert.Equal(3 + 2 + 16 + 1 + 16, draw.Count3D);

        // Angles turn ZeroDirection right-handed about AxisB: a quarter turn about +Y takes +X to -Z.
        var quarter = JointDebugDraw.Around(hinge, MathF.PI / 2);
        Assert.True(Vector3.Distance(-Vector3.UnitZ, quarter) < 1e-5f, quarter.ToString());
    }

    /// <summary>
    /// The compiled binder copies fields by name and skips any it can't find, so a renamed physics field would silently
    /// draw zeros. Every field the editor reads must exist on the physics shape with the same type, and every
    /// <see cref="JointKind"/> the drawer handles must be a joint type name of one of the physics enums.
    /// </summary>
    [Theory]
    [InlineData(typeof(JointLines2D), typeof(JointDebugShape2D))]
    [InlineData(typeof(JointLines3D), typeof(Yeti.Physics3D.JointDebugShape3D))]
    public void Every_field_the_binder_reads_exists_on_the_physics_shape(Type lines, Type shape)
    {
        var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
        var read = lines.GetFields(flags);
        Assert.True(read.Length > 5);
        foreach (var field in read)
        {
            if (field.Name == nameof(JointLines2D.Kind))
            {
                Assert.True(shape.GetField("Type", flags) is { FieldType.IsEnum: true }, $"{shape.Name}.Type (the joint type enum) is missing");
                continue;
            }
            var source = shape.GetField(field.Name, flags);
            Assert.True(source != null, $"{shape.Name}.{field.Name} is missing: the editor reads it");
            Assert.Equal(field.FieldType, source!.FieldType);
        }
    }

    [Fact]
    public void Every_joint_kind_the_drawer_handles_is_a_physics_joint_type()
    {
        var names = Enum.GetNames<JointType2D>().Concat(Enum.GetNames<Yeti.Physics3D.JointType3D>()).ToHashSet();
        foreach (var kind in Enum.GetValues<JointKind>())
            if (kind != JointKind.Other) Assert.True(names.Contains(kind.ToString()), $"No physics joint type is named {kind}");
    }
}
