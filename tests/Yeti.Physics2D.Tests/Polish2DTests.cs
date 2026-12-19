using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Physics2D.Tests;

/// <summary>M15 polish: waking on gravity changes, children following their bodies, trigger raycasts, joint debug shapes, local anchors.</summary>
public class Polish2DTests
{
    // ---------------------------------------------------------------- gravity wakes sleepers

    [Fact]
    public void Changing_gravity_wakes_sleeping_bodies()
    {
        var app = Kit2D.NewApp();
        app.Ground();
        var box = app.Box(new Vector2(0, 70));
        app.Step(240); // settled and asleep (Box2D sleeps after half a second at rest)
        var rest = box.Pos();

        app.Physics().Gravity = new Vector2(0, -400); // up
        app.Step(30);

        Assert.True(box.Pos().Y < rest.Y - 20, $"a sleeping body should feel the new gravity: rest {rest}, now {box.Pos()}");
    }

    [Fact]
    public void Setting_the_same_gravity_is_a_no_op()
    {
        var app = Kit2D.NewApp();
        var g = app.Physics().Gravity;
        app.Physics().Gravity = g;
        Assert.Equal(g, app.Physics().Gravity);
    }

    // ---------------------------------------------------------------- children follow in the same step

    [Theory]
    [InlineData(BodyType2D.Static)]
    [InlineData(BodyType2D.Kinematic)]
    public void Static_and_kinematic_children_follow_a_moving_body_in_the_same_step(BodyType2D childType)
    {
        var app = Kit2D.NewApp(new Physics2DConfig { Gravity = Vector2.Zero });
        var parent = app.Box(new Vector2(0, 0));
        var child = app.World.CreateEntity(new Transform2D(new Vector2(60, 0)), new RigidBody2D(childType),
            Collider2D.Box(new Vector2(4, 4)) with { IsTrigger = true });
        parent.AddChild(child);
        app.Step();
        app.Physics().SetVelocity(parent, new Vector2(0, 600)); // 10 px per step

        var found = new List<Entity>();
        for (var step = 0; step < 10; step++)
        {
            app.Step();
            var expected = parent.Pos() + new Vector2(60, 0);
            app.Physics().OverlapCircle(expected, 0.5f, found);
            Assert.True(found.Contains(child), $"step {step}: the child's body should be at {expected}, with its parent");
        }
    }

    [Fact]
    public void A_kinematic_child_keeps_its_own_motion_under_a_moving_parent()
    {
        var app = Kit2D.NewApp(new Physics2DConfig { Gravity = Vector2.Zero });
        var parent = app.Box(new Vector2(0, 0));
        var child = app.World.CreateEntity(new Transform2D(new Vector2(60, 0)), RigidBody2D.Kinematic,
            Collider2D.Box(new Vector2(4, 4)) with { IsTrigger = true });
        parent.AddChild(child);
        app.Step();
        app.Physics().SetVelocity(parent, new Vector2(0, 600));
        app.Physics().SetVelocity(child, new Vector2(120, 0)); // 2 px per step, in world space
        app.Step(30);

        // The child's local position advanced by its own velocity only; the parent's motion is not double counted.
        Assert.InRange(child.Pos().X, 60 + 58f, 60 + 62f);
        Assert.InRange(child.Pos().Y, -1f, 1f);
    }

    // ---------------------------------------------------------------- raycasts and triggers

    [Fact]
    public void Raycasts_skip_triggers_by_default_and_can_include_them()
    {
        var app = Kit2D.NewApp();
        var trigger = app.Body(new Vector2(50, 0), RigidBody2D.Static, Collider2D.Box(new Vector2(10, 10)) with { IsTrigger = true });
        var wall = app.Body(new Vector2(100, 0), RigidBody2D.Static, Collider2D.Box(new Vector2(10, 40)));
        app.Step();

        Assert.True(app.Physics().Raycast(Vector2.Zero, Vector2.UnitX, 200, out var hit));
        Assert.Equal(wall, hit.Entity);
        Assert.True(app.Physics().Raycast(Vector2.Zero, Vector2.UnitX, 200, uint.MaxValue, includeTriggers: false, out hit));
        Assert.Equal(wall, hit.Entity);

        Assert.True(app.Physics().Raycast(Vector2.Zero, Vector2.UnitX, 200, uint.MaxValue, includeTriggers: true, out hit));
        Assert.Equal(trigger, hit.Entity);
        Assert.Equal(45f, hit.Point.X, 0.1f);
    }

    // ---------------------------------------------------------------- joint debug shapes

    [Fact]
    public void Joint_debug_shapes_give_world_anchors_axes_and_limits()
    {
        var app = Kit2D.NewApp(new Physics2DConfig { Gravity = Vector2.Zero });
        var hinge = app.Box(new Vector2(100, 50));
        hinge.Add(Joint2D.Revolute(default, new Vector2(-10, 0), new Vector2(90, 50)) with { EnableLimit = true, Lower = -0.5f, Upper = 0.25f });
        var slider = app.Box(new Vector2(300, 50));
        slider.Add(Joint2D.Prismatic(default, Vector2.Zero, new Vector2(300, 50), new Vector2(0, 2)) with { EnableLimit = true, Lower = -20, Upper = 30 });
        var unbuilt = app.World.CreateEntity(Joint2D.Revolute(app.World.CreateEntity(), Vector2.Zero, Vector2.Zero));
        app.Step();

        var shapes = new List<JointDebugShape2D>();
        Assert.Equal(2, app.Physics().GetJointDebugShapes(shapes));
        var h = shapes.Single(s => s.Joint == hinge);
        Assert.Equal(JointType2D.Revolute, h.Type);
        Assert.True(Vector2.Distance(new Vector2(90, 50), h.AnchorB) < 0.01f, $"{h.AnchorB}");
        Assert.True(Vector2.Distance(h.AnchorB, h.AnchorA) < 0.5f, $"hinge anchors should meet: {h.AnchorA} vs {h.AnchorB}");
        Assert.True(h.LimitEnabled);
        Assert.Equal(-0.5f, h.Lower, 1e-5f);
        Assert.Equal(0.25f, h.Upper, 1e-5f);
        Assert.Equal(0f, h.ZeroAngle, 1e-4f);

        var s = shapes.Single(x => x.Joint == slider);
        Assert.True(Vector2.Distance(Vector2.UnitY, s.Axis) < 1e-4f, $"axis {s.Axis}");
        Assert.Equal(30f, s.Upper, 1e-4f);
        Assert.DoesNotContain(shapes, x => x.Joint == unbuilt);

        // Reusing the list clears it.
        hinge.Get<Joint2D>().Broken = true;
        app.Step();
        Assert.Equal(1, app.Physics().GetJointDebugShapes(shapes));
    }

    // ---------------------------------------------------------------- anchors relative to the placement

    private static Joint2D Hinge(AnchorSpace2D space) =>
        Joint2D.Revolute(default, Vector2.Zero, Vector2.Zero) with { AnchorSpace = space };

    [Fact]
    public void A_local_world_anchor_hinges_at_the_entitys_placement()
    {
        var app = Kit2D.NewApp();
        var local = app.Box(new Vector2(300, 40));
        local.Add(Hinge(AnchorSpace2D.Local));
        var world = app.Box(new Vector2(-300, 40));
        world.Add(Hinge(AnchorSpace2D.World)); // hinged to the world origin: swings down from it
        app.Step(120);

        Assert.True(Vector2.Distance(new Vector2(300, 40), local.Pos()) < 0.5f, $"pinned at its placement, got {local.Pos()}");
        Assert.True(Vector2.Distance(new Vector2(-300, 40), world.Pos()) > 50f, $"world anchor at the origin, got {world.Pos()}");
    }

    [Fact]
    public void A_local_world_anchor_uses_the_parent_chain_and_rotation()
    {
        var app = Kit2D.NewApp();
        // A prefab instance: a placed root with the jointed body under it.
        var root = app.World.CreateEntity(new Transform2D(new Vector2(200, 100), MathF.PI / 2));
        var plank = app.Body(Vector2.Zero, RigidBody2D.Dynamic, Collider2D.Box(new Vector2(40, 8)));
        root.AddChild(plank);
        // Anchor 20 px along the entity's own +X, a slider along its own +X.
        plank.Add(Joint2D.Prismatic(default, new Vector2(20, 0), new Vector2(20, 0), Vector2.UnitX) with
        {
            AnchorSpace = AnchorSpace2D.Local,
            EnableLimit = true,
            Lower = -1,
            Upper = 1,
        });
        app.Step(60);

        var shapes = new List<JointDebugShape2D>();
        app.Physics().GetJointDebugShapes(shapes);
        var s = Assert.Single(shapes);
        // Rotated a quarter turn: the entity's +X is world +Y.
        Assert.True(Vector2.Distance(new Vector2(200, 120), s.AnchorB) < 0.01f, $"{s.AnchorB}");
        Assert.True(Vector2.Distance(Vector2.UnitY, s.Axis) < 1e-4f, $"{s.Axis}");
        // Held by the slider's limit against gravity (which pulls along the axis), within its 1 px travel.
        var world = Vector2.Transform(plank.Pos(), root.Get<Transform2D>().ToMatrix());
        Assert.True(Vector2.Distance(new Vector2(200, 100), world) < 2f, $"{world}");
    }

    [Fact]
    public void Moving_the_entity_outside_the_simulation_moves_a_local_anchor()
    {
        var app = Kit2D.NewApp();
        var plank = app.Box(new Vector2(0, 0));
        plank.Add(Hinge(AnchorSpace2D.Local));
        app.Step(30);
        Assert.True(Vector2.Distance(Vector2.Zero, plank.Pos()) < 0.5f);

        plank.Get<Transform2D>().Position = new Vector2(500, -50); // an edit or teleport
        app.Step(60);
        Assert.True(Vector2.Distance(new Vector2(500, -50), plank.Pos()) < 0.5f, $"re-anchored at its new placement, got {plank.Pos()}");
    }

    [Fact]
    public void A_linked_prefab_instance_hinges_where_it_is_placed_and_survives_a_save_and_load()
    {
        // The Platformer's plank: a prefab whose root is a dynamic board hinged to the world at its own origin, placed
        // in a level through a scene link (the placement is on the link root, the board sits at 0,0 under it).
        using var t = Yeti.Testing.TestApp.Create(app => app.AddPlugin(new Physics2DPlugin()));
        t.Files.Write("plank.prefab.json", """
            {
              "version": 1,
              "entities": [
                {
                  "id": 1, "parent": 0,
                  "components": {
                    "Yeti.Physics2D.Collider2D": { "Shape": "Box", "Size": [44, 8], "Density": 2, "Friction": 0.6, "Category": 1, "Mask": 4294967295 },
                    "Yeti.Physics2D.Joint2D": { "Type": "Revolute", "AnchorSpace": "Local", "Axis": [1, 0], "EnableLimit": true, "Lower": -0.35, "Upper": 0.35, "EnableSpring": true, "Frequency": 1.5, "DampingRatio": 0.4 },
                    "Yeti.Physics2D.RigidBody2D": { "Type": "Dynamic", "GravityScale": 1 },
                    "Yeti.Transforms.Transform2D": { "Position": [0, 0], "Rotation": 0, "Scale": [1, 1] }
                  }
                }
              ]
            }
            """);
        var level = t.SpawnScene("""
            {
              "version": 1,
              "entities": [
                { "id": 1, "parent": 0, "components": {
                    "Yeti.Transforms.Transform2D": { "Position": [312, 244], "Rotation": 0, "Scale": [1, 1] },
                    "yeti.scene-link": { "Scene": "plank.prefab.json" } } }
              ]
            }
            """, "level.scene.json");
        t.WaitForAssets().StepFixed(120);

        var plank = default(Entity);
        foreach (var chunk in t.World.Query<Joint2D>().Chunks)
            plank = chunk.Entities[0];
        Assert.Equal(level, plank.Parent);
        Assert.Equal(AnchorSpace2D.Local, plank.Get<Joint2D>().AnchorSpace);
        var shapes = new List<JointDebugShape2D>();
        t.Get<PhysicsWorld2D>().GetJointDebugShapes(shapes);
        Assert.True(Vector2.Distance(new Vector2(312, 244), shapes.Single().AnchorB) < 0.01f, $"{shapes.Single().AnchorB}");
        var world = Vector2.Transform(plank.Pos(), level.Get<Transform2D>().ToMatrix());
        Assert.True(Vector2.Distance(new Vector2(312, 244), world) < 0.5f, $"the plank should hang at its placement, got {world}");

        // Push one end down: it tips within its limit and springs back.
        t.Get<PhysicsWorld2D>().ApplyImpulse(plank, new Vector2(0, 200), new Vector2(330, 244));
        t.StepFixed(10);
        Assert.InRange(MathF.Abs(plank.Rot()), 0.02f, 0.37f);
        t.StepFixed(240);
        Assert.InRange(plank.Rot(), -0.05f, 0.05f);
    }

    [Fact]
    public void Anchor_space_is_ignored_for_joints_between_bodies()
    {
        var app = Kit2D.NewApp(new Physics2DConfig { Gravity = Vector2.Zero });
        var a = app.Box(new Vector2(0, 0));
        var b = app.Body(new Vector2(40, 0), RigidBody2D.Static, Collider2D.Box(new Vector2(4, 4)));
        a.Add(Joint2D.Revolute(b, new Vector2(20, 0), new Vector2(-20, 0)) with { AnchorSpace = AnchorSpace2D.Local });
        app.Step();

        var shapes = new List<JointDebugShape2D>();
        app.Physics().GetJointDebugShapes(shapes);
        Assert.True(Vector2.Distance(new Vector2(20, 0), shapes[0].AnchorB) < 0.01f, $"{shapes[0].AnchorB}");
    }
}
