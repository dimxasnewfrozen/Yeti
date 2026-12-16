using System.Numerics;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Physics2D.Tests;

/// <summary>Yeti.Physics2D on a headless <see cref="App"/>, one fixed step per <see cref="App.Update"/>.</summary>
public class Physics2DTests
{
    private const double Dt = 1.0 / 60;

    /// <summary>Copies every step's events; added after the plugin, so it sees that step's events.</summary>
    private sealed class Recorder(CollisionEvents2D events) : GameSystem
    {
        public readonly List<ContactEvent2D> Begin = [], End = [];
        public readonly List<TriggerEvent2D> Enter = [], Exit = [];

        protected override void OnUpdate()
        {
            foreach (var e in events.Begin) Begin.Add(e);
            foreach (var e in events.End) End.Add(e);
            foreach (var e in events.TriggerEnter) Enter.Add(e);
            foreach (var e in events.TriggerExit) Exit.Add(e);
        }
    }

    private static App NewApp(out Recorder recorder, Physics2DConfig? config = null)
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new Physics2DPlugin(config));
        recorder = new Recorder(app.Resources.Get<CollisionEvents2D>());
        app.AddSystem(Phase.FixedUpdate, recorder);
        app.Startup();
        return app;
    }

    private static App NewApp(Physics2DConfig? config = null) => NewApp(out _, config);

    private static PhysicsWorld2D Physics(App app) => app.Resources.Get<PhysicsWorld2D>();

    /// <summary>Runs exactly <paramref name="steps"/> fixed steps.</summary>
    private static void Step(App app, int steps = 1)
    {
        var target = app.Time.FixedTick + steps;
        while (app.Time.FixedTick < target) app.Update(Dt);
    }

    private static Entity Body(App app, Vector2 position, RigidBody2D body, Collider2D collider) =>
        app.World.CreateEntity(new Transform2D(position), body, collider);

    private static Entity Ground(App app) =>
        Body(app, new Vector2(0, 100), RigidBody2D.Static, Collider2D.Box(new Vector2(400, 20))); // top at y = 90

    [Fact]
    public void Dynamic_box_lands_on_static_box_and_rests()
    {
        var app = NewApp();
        Ground(app);
        var box = Body(app, new Vector2(0, 0), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(20, 20)));
        Step(app, 180);

        var t = box.Get<Transform2D>();
        Assert.InRange(t.Position.Y, 79f, 80.5f); // resting on y = 90 with a half-height of 10
        Assert.InRange(t.Position.X, -0.5f, 0.5f);
        Assert.InRange(Physics(app).GetVelocity(box).Length(), 0f, 1f);
        Assert.Equal(2, Physics(app).BodyCount);
    }

    [Fact]
    public void Trigger_enter_and_exit_fire_exactly_once()
    {
        var app = NewApp(out var rec);
        var trigger = Body(app, new Vector2(0, 100), RigidBody2D.Static, Collider2D.Box(new Vector2(40, 40)) with { IsTrigger = true });
        var mover = Body(app, new Vector2(0, 0), new RigidBody2D { GravityScale = 0 }, Collider2D.Box(new Vector2(10, 10)));
        Physics(app).SetVelocity(mover, new Vector2(0, 300));
        Step(app, 90); // travels 450 px: through the trigger and out

        Assert.True(mover.Get<Transform2D>().Position.Y > 200);
        var enter = Assert.Single(rec.Enter);
        var exit = Assert.Single(rec.Exit);
        Assert.Equal((trigger, mover), (enter.Trigger, enter.Other));
        Assert.Equal((trigger, mover), (exit.Trigger, exit.Other));
        Assert.Empty(rec.Begin); // triggers don't collide
    }

    [Fact]
    public void Contact_begin_normal_points_from_a_to_b()
    {
        var app = NewApp(out var rec);
        var ground = Ground(app);
        var box = Body(app, new Vector2(0, 50), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(20, 20)));
        Step(app, 60);

        var begin = Assert.Single(rec.Begin);
        Assert.True((begin.A == box && begin.B == ground) || (begin.A == ground && begin.B == box));
        // +Y is down: from the box (above) to the ground the normal is (0, 1).
        var expected = begin.A == box ? new Vector2(0, 1) : new Vector2(0, -1);
        Assert.Equal(expected.X, begin.Normal.X, 1e-3f);
        Assert.Equal(expected.Y, begin.Normal.Y, 1e-3f);
    }

    [Fact]
    public void Deleting_an_entity_removes_its_body_and_reports_end()
    {
        var app = NewApp(out var rec);
        var ground = Ground(app);
        var box = Body(app, new Vector2(0, 75), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(20, 20)));
        Step(app, 30);
        Assert.Single(rec.Begin);
        Assert.True(Physics(app).HasBody(box));

        var deleted = box;
        box.Delete();
        Step(app, 2);

        Assert.Equal(1, Physics(app).BodyCount);
        Assert.False(Physics(app).HasBody(deleted));
        var end = Assert.Single(rec.End);
        Assert.True((end.A == deleted && end.B == ground) || (end.A == ground && end.B == deleted));
        Assert.False(deleted.IsAlive);
    }

    [Fact]
    public void Removing_a_component_destroys_the_body()
    {
        var app = NewApp();
        var box = Body(app, Vector2.Zero, RigidBody2D.Static, Collider2D.Box(new Vector2(20, 20)));
        Step(app);
        Assert.True(Physics(app).HasBody(box));
        box.Remove<Collider2D>();
        Step(app);
        Assert.False(Physics(app).HasBody(box));
        Assert.Equal(0, Physics(app).BodyCount);
    }

    [Fact]
    public void Raycast_hits_the_closest_solid_and_skips_triggers()
    {
        var app = NewApp();
        var solid = Body(app, new Vector2(0, 100), RigidBody2D.Static, Collider2D.Box(new Vector2(20, 20)));
        Body(app, new Vector2(0, 50), RigidBody2D.Static, Collider2D.Box(new Vector2(20, 20)) with { IsTrigger = true });
        Step(app);
        var physics = Physics(app);

        Assert.True(physics.Raycast(Vector2.Zero, new Vector2(0, 5), 200, out var hit));
        Assert.Equal(solid, hit.Entity);
        Assert.Equal(90f, hit.Point.Y, 0.05f);
        Assert.Equal(0f, hit.Point.X, 0.05f);
        Assert.Equal(-1f, hit.Normal.Y, 1e-3f);
        Assert.Equal(90f / 200f, hit.Fraction, 1e-3f);

        Assert.False(physics.Raycast(Vector2.Zero, Vector2.UnitY, 80, out _)); // too short
        Assert.False(physics.Raycast(Vector2.Zero, -Vector2.UnitY, 500, out _)); // wrong way
        Assert.False(physics.Raycast(Vector2.Zero, Vector2.UnitY, 200, mask: 2, out _)); // category 1 filtered out
        Assert.False(physics.Raycast(Vector2.Zero, Vector2.Zero, 200, out _)); // degenerate direction
    }

    [Fact]
    public void Overlap_queries_find_their_targets()
    {
        var app = NewApp();
        var solid = Body(app, new Vector2(0, 100), RigidBody2D.Static, Collider2D.Box(new Vector2(20, 20)));
        var trigger = Body(app, new Vector2(0, 50), RigidBody2D.Static, Collider2D.Circle(10) with { IsTrigger = true });
        var other = Body(app, new Vector2(200, 0), RigidBody2D.Static, Collider2D.Box(new Vector2(20, 20)) with { Category = 4 });
        Step(app);
        var physics = Physics(app);

        var list = new List<Entity>();
        Assert.Equal(1, physics.OverlapBox(new Vector2(0, 105), new Vector2(4, 4), list));
        Assert.Equal(solid, list[0]);

        Assert.Equal(1, physics.OverlapCircle(new Vector2(0, 45), 2, list)); // triggers are included
        Assert.Equal(trigger, list[0]);

        // A tall box covering both; the span overload writes up to its length.
        Assert.Equal(2, physics.OverlapBox(new Vector2(0, 75), new Vector2(10, 60), list));
        Assert.Contains(solid, list);
        Assert.Contains(trigger, list);
        Span<Entity> one = new Entity[1];
        Assert.Equal(1, physics.OverlapBox(new Vector2(0, 75), new Vector2(10, 60), one));

        Assert.Equal(0, physics.OverlapCircle(new Vector2(-300, -300), 10, list));
        Assert.Equal(0, physics.OverlapCircle(new Vector2(200, 0), 5, list, mask: 1));
        Assert.Equal(1, physics.OverlapCircle(new Vector2(200, 0), 5, list, mask: 4));
        Assert.Equal(other, list[0]);
    }

    [Fact]
    public void Kinematic_body_moves_by_velocity_and_ignores_gravity()
    {
        var app = NewApp();
        var platform = Body(app, Vector2.Zero, RigidBody2D.Kinematic, Collider2D.Box(new Vector2(40, 10)));
        Physics(app).SetVelocity(platform, new Vector2(60, 0)); // before the first step: the body is created on use
        Step(app, 60);

        var p = platform.Get<Transform2D>().Position;
        Assert.Equal(60f, p.X, 0.1f);
        Assert.Equal(0f, p.Y, 0.001f);
        Assert.Equal(new Vector2(60, 0), Physics(app).GetVelocity(platform));
    }

    [Fact]
    public void Writing_the_transform_teleports_the_body()
    {
        var app = NewApp();
        var box = Body(app, Vector2.Zero, RigidBody2D.Static, Collider2D.Box(new Vector2(20, 20)));
        Step(app);
        box.Get<Transform2D>().Position = new Vector2(300, 300);
        Step(app);
        var list = new List<Entity>();
        Assert.Equal(0, Physics(app).OverlapCircle(Vector2.Zero, 2, list));
        Assert.Equal(1, Physics(app).OverlapCircle(new Vector2(300, 300), 2, list));
    }

    [Fact]
    public void Static_child_follows_a_moving_kinematic_parent()
    {
        var app = NewApp();
        var parent = Body(app, Vector2.Zero, RigidBody2D.Kinematic, Collider2D.Circle(4));
        var child = Body(app, new Vector2(0, 50), RigidBody2D.Static, Collider2D.Box(new Vector2(20, 20)));
        parent.AddChild(child);
        Step(app);
        Physics(app).SetVelocity(parent, new Vector2(120, 0)); // 2 px per step
        Step(app, 60);

        var parentX = parent.Get<Transform2D>().Position.X;
        Assert.InRange(parentX, 115f, 125f);
        // The child is re-pushed from its parent's pose each step (it lags the parent by at most one step).
        var list = new List<Entity>();
        Assert.Equal(1, Physics(app).OverlapCircle(new Vector2(parentX, 50), 2, list));
        Assert.Equal(child, list[0]);
        Assert.Equal(0, Physics(app).OverlapCircle(new Vector2(0, 50), 2, list));
        Assert.Equal(new Vector2(0, 50), child.Get<Transform2D>().Position); // local transform untouched
    }

    [Fact]
    public void Child_body_of_an_offset_parent_is_placed_in_world_space()
    {
        var app = NewApp();
        var parent = app.World.CreateEntity(new Transform2D(new Vector2(100, 0)));
        var child = Body(app, Vector2.Zero, RigidBody2D.Static, Collider2D.Box(new Vector2(20, 20)));
        parent.AddChild(child);
        Step(app, 3);

        var list = new List<Entity>();
        Assert.Equal(1, Physics(app).OverlapCircle(new Vector2(100, 0), 2, list));
        Assert.Equal(0, Physics(app).OverlapCircle(Vector2.Zero, 2, list));
    }

    [Fact]
    public void Identical_runs_are_deterministic()
    {
        static List<(Vector2, float)> Run()
        {
            var app = NewApp();
            Ground(app);
            var boxes = new List<Entity>();
            for (var i = 0; i < 6; i++)
            {
                var e = Body(app, new Vector2(i * 7 - 20, -i * 25), RigidBody2D.Dynamic,
                    (i % 2 == 0 ? Collider2D.Box(new Vector2(16, 12)) : Collider2D.Circle(7)) with { Restitution = 0.3f });
                e.Get<Transform2D>().Rotation = i * 0.3f;
                boxes.Add(e);
            }
            Step(app, 240);
            return boxes.Select(b => (b.Get<Transform2D>().Position, b.Get<Transform2D>().Rotation)).ToList();
        }

        var a = Run();
        var b = Run();
        Assert.Equal(a, b); // bit-for-bit
    }

    [Fact]
    public void Pixels_per_meter_conversion_round_trips()
    {
        var app = NewApp(new Physics2DConfig { PixelsPerMeter = 50, Gravity = new Vector2(0, 640) });
        var physics = Physics(app);
        Assert.Equal(50f, physics.PixelsPerMeter);
        Assert.Equal(640f, physics.Gravity.Y, 1e-3f);

        var wall = Body(app, new Vector2(250, 400), RigidBody2D.Static, Collider2D.Box(new Vector2(100, 50)));
        var ball = Body(app, new Vector2(-500, -500), new RigidBody2D { GravityScale = 0 }, Collider2D.Circle(5));
        physics.SetVelocity(ball, new Vector2(123.5f, -77f));
        var v = physics.GetVelocity(ball);
        Assert.Equal(123.5f, v.X, 1e-3f);
        Assert.Equal(-77f, v.Y, 1e-3f);

        Step(app);
        Assert.True(physics.Raycast(new Vector2(250, 0), Vector2.UnitY, 1000, out var hit));
        Assert.Equal(wall, hit.Entity);
        Assert.Equal(375f, hit.Point.Y, 0.05f); // top edge: 400 - 25 px, unaffected by the 50 px/m scale

        // One step at a constant 123.5 px/s moves 123.5 / 60 px.
        Assert.Equal(-500f + 123.5f / 60f, ball.Get<Transform2D>().Position.X, 1e-2f);
    }

    [Fact]
    public void Plugin_rejects_bad_config()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics2DPlugin(new Physics2DConfig { PixelsPerMeter = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics2DPlugin(new Physics2DConfig { SubSteps = 0 }));
    }

    [Fact]
    public void Physics2D_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(PhysicsWorld2D).Assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Physics2D's public API:\n" + string.Join("\n", violations));
    }
}
