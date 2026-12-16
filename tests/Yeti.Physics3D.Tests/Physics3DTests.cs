using System.Numerics;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Physics3D.Tests;

/// <summary>Yeti.Physics3D on a headless <see cref="App"/>, one fixed step per <see cref="App.Update"/>.</summary>
public class Physics3DTests
{
    private const double Dt = 1.0 / 60;

    /// <summary>Copies every step's events; added after the plugin, so it sees that step's events.</summary>
    private sealed class Recorder(CollisionEvents3D events) : GameSystem
    {
        public readonly List<ContactEvent3D> Begin = [], End = [];
        public readonly List<TriggerEvent3D> Enter = [], Exit = [];

        protected override void OnUpdate()
        {
            foreach (var e in events.Begin) Begin.Add(e);
            foreach (var e in events.End) End.Add(e);
            foreach (var e in events.TriggerEnter) Enter.Add(e);
            foreach (var e in events.TriggerExit) Exit.Add(e);
        }

        public void Clear()
        {
            Begin.Clear();
            End.Clear();
            Enter.Clear();
            Exit.Clear();
        }
    }

    private static App NewApp(out Recorder recorder, Physics3DConfig? config = null)
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new Physics3DPlugin(config));
        recorder = new Recorder(app.Resources.Get<CollisionEvents3D>());
        app.AddSystem(Phase.FixedUpdate, recorder);
        app.Startup();
        return app;
    }

    private static App NewApp(Physics3DConfig? config = null) => NewApp(out _, config);

    private static PhysicsWorld3D Physics(App app) => app.Resources.Get<PhysicsWorld3D>();

    /// <summary>Runs exactly <paramref name="steps"/> fixed steps.</summary>
    private static void Step(App app, int steps = 1)
    {
        var target = app.Time.FixedTick + steps;
        while (app.Time.FixedTick < target) app.Update(Dt);
    }

    private static Entity Body(App app, Vector3 position, RigidBody3D body, Collider3D collider, Quaternion? rotation = null) =>
        app.World.CreateEntity(new Transform3D(position, rotation), body, collider);

    /// <summary>A 40 x 1 x 40 static box whose top is at y = 0.</summary>
    private static Entity Ground(App app) =>
        Body(app, new Vector3(0, -0.5f, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(40, 1, 40)));

    private static Entity Cube(App app, Vector3 position) =>
        Body(app, position, RigidBody3D.Dynamic, Collider3D.Box(Vector3.One));

    private static bool IsPair(ContactEvent3D e, Entity a, Entity b) => (e.A == a && e.B == b) || (e.A == b && e.B == a);

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance)
    {
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual} (tolerance {tolerance})");
    }

    private static void AssertSameRotation(Quaternion expected, Quaternion actual, float tolerance = 1e-3f)
    {
        // q and -q are the same rotation.
        Assert.True(MathF.Abs(Quaternion.Dot(expected, actual)) >= 1f - tolerance, $"expected {expected}, got {actual}");
    }

    // ---------------------------------------------------------------- simulation

    [Fact]
    public void Dynamic_box_lands_on_the_ground_and_settles()
    {
        var app = NewApp();
        Ground(app);
        var box = Cube(app, new Vector3(0, 3, 0));
        Step(app, 180);

        var t = box.Get<Transform3D>();
        Assert.InRange(t.Position.Y, 0.47f, 0.52f); // half-height 0.5 on a top at y = 0
        Assert.InRange(MathF.Abs(t.Position.X) + MathF.Abs(t.Position.Z), 0f, 0.01f);
        AssertSameRotation(Quaternion.Identity, t.Rotation);
        Assert.InRange(Physics(app).GetVelocity(box).Length(), 0f, 0.05f);
        Assert.Equal(2, Physics(app).BodyCount);
    }

    [Fact]
    public void Resting_bodies_fall_asleep()
    {
        var app = NewApp();
        var ground = Ground(app);
        var box = Cube(app, new Vector3(0, 1, 0));
        Step(app);
        Assert.True(Physics(app).IsAwake(box));
        Assert.Equal(1, Physics(app).AwakeBodyCount);

        Step(app, 300);
        Assert.False(Physics(app).IsAwake(box));
        Assert.False(Physics(app).IsAwake(ground)); // statics never are
        Assert.Equal(0, Physics(app).AwakeBodyCount);

        Physics(app).ApplyImpulse(box, new Vector3(0, 1, 0));
        Assert.True(Physics(app).IsAwake(box));
    }

    [Fact]
    public void Kinematic_body_moves_by_velocity_and_ignores_gravity()
    {
        var app = NewApp();
        var platform = Body(app, Vector3.Zero, RigidBody3D.Kinematic, Collider3D.Box(new Vector3(2, 0.2f, 2)));
        Physics(app).SetVelocity(platform, new Vector3(2, 0, 0));
        Step(app, 60);

        AssertNear(new Vector3(2, 0, 0), platform.Get<Transform3D>().Position, 0.05f);
        AssertNear(new Vector3(2, 0, 0), Physics(app).GetVelocity(platform), 1e-3f);
        Physics(app).ApplyImpulse(platform, new Vector3(0, 100, 0)); // only affects dynamic bodies
        AssertNear(new Vector3(2, 0, 0), Physics(app).GetVelocity(platform), 1e-3f);
    }

    [Fact]
    public void Gravity_scale_scales_gravity()
    {
        var app = NewApp();
        var floating = Body(app, new Vector3(0, 10, 0), new RigidBody3D { GravityScale = 0 }, Collider3D.Sphere(0.25f));
        var normal = Body(app, new Vector3(5, 10, 0), RigidBody3D.Dynamic, Collider3D.Sphere(0.25f));
        var heavy = Body(app, new Vector3(10, 10, 0), new RigidBody3D { GravityScale = 2 }, Collider3D.Sphere(0.25f));
        Step(app, 30); // 0.5 s

        Assert.Equal(10f, floating.Get<Transform3D>().Position.Y, 1e-4f);
        Assert.Equal(0f, Physics(app).GetVelocity(floating).Y, 1e-4f);
        Assert.Equal(-9.81f * 0.5f, Physics(app).GetVelocity(normal).Y, 0.05f);
        Assert.Equal(-9.81f * 1.0f, Physics(app).GetVelocity(heavy).Y, 0.1f);
    }

    [Fact]
    public void Linear_and_angular_damping_slow_a_body()
    {
        var app = NewApp();
        var damped = Body(app, Vector3.Zero, new RigidBody3D { GravityScale = 0, LinearDamping = 1, AngularDamping = 1 }, Collider3D.Sphere(0.5f));
        var free = Body(app, new Vector3(0, 10, 0), new RigidBody3D { GravityScale = 0 }, Collider3D.Sphere(0.5f));
        foreach (var e in new[] { damped, free })
        {
            Physics(app).SetVelocity(e, new Vector3(10, 0, 0));
            Physics(app).SetAngularVelocity(e, new Vector3(0, 4, 0));
        }
        Step(app, 60); // 1 s: v / (1 + c dt) per step ~ v e^-1

        Assert.InRange(Physics(app).GetVelocity(damped).X, 3.3f, 4.1f);
        Assert.InRange(Physics(app).GetAngularVelocity(damped).Y, 1.3f, 1.65f);
        Assert.Equal(10f, Physics(app).GetVelocity(free).X, 1e-3f);
        Assert.Equal(4f, Physics(app).GetAngularVelocity(free).Y, 1e-3f);
    }

    [Fact]
    public void Rotation_lock_all_keeps_the_body_from_turning()
    {
        var app = NewApp();
        var box = Body(app, new Vector3(0, 5, 0), new RigidBody3D { GravityScale = 0, LockRotation = RotationLock3D.All }, Collider3D.Box(Vector3.One));
        Step(app);
        Physics(app).ApplyAngularImpulse(box, new Vector3(1, 2, 3));
        Physics(app).ApplyImpulse(box, new Vector3(0, 0, 1), new Vector3(0.5f, 5.5f, 0)); // off-center
        Step(app, 30);

        Assert.Equal(Vector3.Zero, Physics(app).GetAngularVelocity(box));
        AssertSameRotation(Quaternion.Identity, box.Get<Transform3D>().Rotation, 1e-6f);
        Assert.True(Physics(app).GetVelocity(box).Z > 0.5f); // the linear part still applies
    }

    [Fact]
    public void Rotation_lock_single_axis_blocks_only_that_axis()
    {
        var app = NewApp();
        var box = Body(app, new Vector3(0, 5, 0), new RigidBody3D { GravityScale = 0, LockRotation = RotationLock3D.Y }, Collider3D.Box(Vector3.One));
        Step(app);
        Physics(app).ApplyAngularImpulse(box, new Vector3(0, 1, 0));
        Assert.Equal(0f, Physics(app).GetAngularVelocity(box).Length(), 1e-6f);

        Physics(app).ApplyAngularImpulse(box, new Vector3(0.5f, 0, 0));
        var w = Physics(app).GetAngularVelocity(box);
        Assert.True(w.X > 0.1f, $"X spin expected, got {w}");
        Assert.Equal(0f, w.Y, 1e-6f);
    }

    [Fact]
    public void Collider_offset_and_rotation_round_trip_through_the_simulation()
    {
        var app = NewApp();
        var entityRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var colliderRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f);
        var body = Body(app, new Vector3(0, 5, 0), new RigidBody3D { GravityScale = 0 },
            Collider3D.Box(new Vector3(0.5f, 0.5f, 0.5f), offset: new Vector3(2, 0, 0)) with { Rotation = colliderRot }, entityRot);
        Physics(app).SetVelocity(body, new Vector3(0, 0, 1)); // keep it awake so every step writes back
        Step(app, 30);

        var t = body.Get<Transform3D>();
        AssertNear(new Vector3(0, 5, 0.5f), t.Position, 1e-3f);
        AssertSameRotation(entityRot, t.Rotation, 1e-5f);

        // The offset is in body space: +X turned 90 degrees about Y is world -Z.
        var shapeCenter = t.Position + new Vector3(0, 0, -2);
        Assert.True(Physics(app).Raycast(shapeCenter + new Vector3(0, 3, 0), -Vector3.UnitY, 10, out var hit));
        Assert.Equal(body, hit.Entity);
        Assert.False(Physics(app).Raycast(t.Position + new Vector3(0, 3, 0), -Vector3.UnitY, 10, out _));
    }

    [Fact]
    public void Static_child_follows_a_moving_kinematic_parent()
    {
        var app = NewApp();
        var parent = Body(app, Vector3.Zero, RigidBody3D.Kinematic, Collider3D.Box(Vector3.One));
        var child = Body(app, new Vector3(0, 3, 0), RigidBody3D.Static, Collider3D.Sphere(0.5f));
        parent.AddChild(child);
        Step(app);
        Physics(app).SetVelocity(parent, new Vector3(2, 0, 0));
        Step(app, 60);

        var parentX = parent.Get<Transform3D>().Position.X;
        Assert.InRange(parentX, 1.9f, 2.1f);
        AssertNear(new Vector3(0, 3, 0), child.Get<Transform3D>().Position, 1e-5f); // local pose untouched
        // The child is re-pushed from its parent's pose each step (at most one step behind).
        var found = new List<Entity>();
        Physics(app).OverlapSphere(new Vector3(parentX, 3, 0), 0.1f, found);
        Assert.Equal([child], found);
        Physics(app).OverlapSphere(new Vector3(0, 3, 0), 0.1f, found);
        Assert.Empty(found);
    }

    [Fact]
    public void Kinematic_child_follows_a_moving_kinematic_parent()
    {
        var app = NewApp();
        var parent = Body(app, Vector3.Zero, RigidBody3D.Kinematic, Collider3D.Box(Vector3.One));
        var child = Body(app, new Vector3(0, 3, 0), RigidBody3D.Kinematic, Collider3D.Sphere(0.5f));
        parent.AddChild(child);
        Step(app);
        Physics(app).SetVelocity(parent, new Vector3(2, 0, 0));
        Step(app, 60);

        var parentX = parent.Get<Transform3D>().Position.X;
        Assert.InRange(parentX, 1.9f, 2.1f);
        AssertNear(new Vector3(0, 3, 0), child.Get<Transform3D>().Position, 0.05f); // its local pose doesn't drift
        var found = new List<Entity>();
        Physics(app).OverlapSphere(new Vector3(parentX, 3, 0), 0.1f, found);
        Assert.Equal([child], found);
    }

    [Fact]
    public void Same_setup_gives_bit_identical_results_single_threaded()
    {
        static Vector3[] Run()
        {
            var app = NewApp(new Physics3DConfig { WorkerCount = 1 });
            Ground(app);
            var bodies = new List<Entity>();
            for (var i = 0; i < 6; i++)
                bodies.Add(Body(app, new Vector3(i * 0.3f, 1 + i * 1.1f, i * 0.2f), RigidBody3D.Dynamic,
                    i % 2 == 0 ? Collider3D.Box(Vector3.One) : Collider3D.Capsule(0.3f, 1.2f),
                    Quaternion.CreateFromYawPitchRoll(i * 0.4f, i * 0.3f, 0.1f)));
            Step(app, 120);
            return bodies.Select(b => b.Get<Transform3D>().Position).ToArray();
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Multithreaded_world_steps_and_reports_events()
    {
        var app = NewApp(out var rec, new Physics3DConfig { WorkerCount = 4 });
        var ground = Ground(app);
        var boxes = new List<Entity>();
        for (var i = 0; i < 40; i++)
            boxes.Add(Cube(app, new Vector3(i % 8 * 1.5f - 6, 1 + i / 8 * 1.2f, 0)));
        Step(app, 240);

        foreach (var b in boxes)
            Assert.InRange(b.Get<Transform3D>().Position.Y, 0.4f, 6f);
        // Every bottom-row box touches the ground exactly once (no lost or doubled pairs across worker threads).
        for (var i = 0; i < 8; i++)
            Assert.Single(rec.Begin, e => IsPair(e, boxes[i], ground));
        app.Shutdown();
    }

    // ---------------------------------------------------------------- events

    [Fact]
    public void Trigger_enter_and_exit_fire_exactly_once()
    {
        var app = NewApp(out var rec);
        var trigger = Body(app, new Vector3(0, 3, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(2, 2, 2)) with { IsTrigger = true });
        var mover = Body(app, Vector3.Zero, new RigidBody3D { GravityScale = 0 }, Collider3D.Sphere(0.25f));
        Physics(app).SetVelocity(mover, new Vector3(0, 6, 0));
        Step(app, 90); // 9 m: through the trigger and out

        Assert.True(mover.Get<Transform3D>().Position.Y > 6);
        var enter = Assert.Single(rec.Enter);
        var exit = Assert.Single(rec.Exit);
        Assert.Equal((trigger, mover), (enter.Trigger, enter.Other));
        Assert.Equal((trigger, mover), (exit.Trigger, exit.Other));
        Assert.Empty(rec.Begin); // triggers don't collide
        Assert.Equal(6f, Physics(app).GetVelocity(mover).Y, 1e-3f);
    }

    [Fact]
    public void Body_resting_in_a_trigger_stays_inside_while_asleep()
    {
        var app = NewApp(out var rec);
        Ground(app);
        Body(app, new Vector3(0, 1, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(4, 2, 4)) with { IsTrigger = true });
        var box = Cube(app, new Vector3(0, 0.5f, 0));
        Step(app, 400);

        Assert.False(Physics(app).IsAwake(box));
        Assert.Single(rec.Enter);
        Assert.Empty(rec.Exit);
    }

    [Fact]
    public void Contact_begin_once_and_no_flicker_while_resting_then_end_once()
    {
        var app = NewApp(out var rec);
        var ground = Ground(app);
        var box = Cube(app, new Vector3(0, 1.5f, 0));
        Step(app, 300); // lands, settles, sleeps

        var begin = Assert.Single(rec.Begin);
        Assert.True(IsPair(begin, box, ground));
        // Normal points from A to B: from the box down to the ground, or up.
        var expected = begin.A == box ? -Vector3.UnitY : Vector3.UnitY;
        AssertNear(expected, begin.Normal, 0.02f);
        Assert.Empty(rec.End);

        box.Get<Transform3D>().Position = new Vector3(0, 5, 0); // teleport away
        Step(app, 2);
        var end = Assert.Single(rec.End);
        Assert.True(IsPair(end, box, ground));
        Assert.Single(rec.Begin);
    }

    [Fact]
    public void Bouncy_sphere_resting_does_not_flicker()
    {
        // The sample's spheres: restitution 0.2 (no speculative margin, so no hysteresis margin either).
        var app = NewApp(out var rec);
        var ground = Ground(app);
        var ball = Body(app, new Vector3(0, 0.5f, 0), new RigidBody3D { AngularDamping = 3 }, Collider3D.Sphere(0.5f) with { Restitution = 0.2f });
        Step(app, 400);

        Assert.InRange(ball.Get<Transform3D>().Position.Y, 0.4f, 0.6f);
        Assert.Single(rec.Begin, e => IsPair(e, ball, ground));
        Assert.Empty(rec.End);
    }

    [Fact(Skip = "BUG: editing any Collider3D field (or RigidBody3D Type/LockRotation/Bullet) rebuilds the collidable under a new serial, reporting a spurious End + Begin (PhysicsWorld3D.SyncSettings)")]
    public void Changing_friction_of_a_resting_body_does_not_report_end_and_begin()
    {
        var app = NewApp(out var rec);
        Ground(app);
        var box = Cube(app, new Vector3(0, 0.5f, 0));
        Step(app, 60);
        Assert.Single(rec.Begin);
        rec.Clear();

        box.Get<Collider3D>().Friction = 0.1f; // rebuilds the collidable
        Step(app, 5);
        Assert.Empty(rec.End);
        Assert.Empty(rec.Begin);
    }

    [Fact]
    public void Deleting_an_entity_removes_its_body_and_reports_end_with_the_dead_entity()
    {
        var app = NewApp(out var rec);
        var ground = Ground(app);
        var box = Cube(app, new Vector3(0, 0.5f, 0));
        Step(app, 30);
        Assert.Single(rec.Begin);
        Assert.True(Physics(app).HasBody(box));

        var deleted = box;
        box.Delete();
        Step(app);

        Assert.Equal(1, Physics(app).BodyCount);
        Assert.False(Physics(app).HasBody(deleted));
        var end = Assert.Single(rec.End);
        Assert.True(IsPair(end, deleted, ground));
        Assert.False(deleted.IsAlive);
    }

    [Fact]
    public void Reused_backend_handle_maps_to_the_new_entity()
    {
        var app = NewApp(out var rec);
        var ground = Ground(app);
        var first = Cube(app, new Vector3(5, 0.5f, 0));
        Step(app, 30);
        first.Delete();
        var second = Cube(app, new Vector3(-5, 0.5f, 0)); // the backend reuses the freed body handle
        Step(app, 30);

        Assert.True(Physics(app).Raycast(new Vector3(-5, 5, 0), -Vector3.UnitY, 10, out var hit));
        Assert.Equal(second, hit.Entity);
        Assert.False(Physics(app).Raycast(new Vector3(5, 5, 0), -Vector3.UnitY, 4.6f, out _));
        Assert.Single(rec.End, e => IsPair(e, first, ground));
        Assert.Single(rec.Begin, e => IsPair(e, second, ground));
    }

    // ---------------------------------------------------------------- queries

    [Fact]
    public void Raycast_hits_the_closest_solid_skips_triggers_and_filters_by_mask()
    {
        var app = NewApp();
        var ground = Ground(app);
        var box = Body(app, new Vector3(0, 0.5f, 0), RigidBody3D.Static, Collider3D.Box(Vector3.One) with { Category = 2 });
        Body(app, new Vector3(0, 4, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(2, 2, 2)) with { IsTrigger = true });
        Step(app);
        var physics = Physics(app);

        Assert.True(physics.Raycast(new Vector3(0, 10, 0), new Vector3(0, -2, 0), 20, out var hit));
        Assert.Equal(box, hit.Entity);
        AssertNear(new Vector3(0, 1, 0), hit.Point, 1e-3f);
        AssertNear(Vector3.UnitY, hit.Normal, 1e-3f);
        Assert.Equal(9f, hit.Distance, 1e-3f);
        Assert.Equal(9f / 20f, hit.Fraction, 1e-4f);

        Assert.True(physics.Raycast(new Vector3(0, 10, 0), -Vector3.UnitY, 20, mask: 1, out hit));
        Assert.Equal(ground, hit.Entity);
        Assert.Equal(10f, hit.Distance, 1e-3f);

        Assert.False(physics.Raycast(new Vector3(0, 10, 0), -Vector3.UnitY, 8.5f, out _)); // too short
        Assert.False(physics.Raycast(new Vector3(0, 10, 0), Vector3.Zero, 20, out _));
    }

    [Fact]
    public void Raycast_starting_inside_a_collider_does_not_hit_it()
    {
        var app = NewApp();
        var ground = Ground(app);
        var box = Body(app, new Vector3(0, 2, 0), RigidBody3D.Static, Collider3D.Box(Vector3.One));
        Step(app);

        Assert.True(Physics(app).Raycast(new Vector3(0, 2, 0), -Vector3.UnitY, 10, out var hit));
        Assert.Equal(ground, hit.Entity);
        Assert.Equal(2f, hit.Distance, 1e-3f);
        Assert.False(Physics(app).Raycast(new Vector3(0, 2, 0), Vector3.UnitY, 10, out _));
        Assert.NotEqual(box, hit.Entity);
    }

    [Fact]
    public void Overlap_is_exact_not_bounding_box()
    {
        var app = NewApp();
        var ball = Body(app, Vector3.Zero, RigidBody3D.Static, Collider3D.Sphere(1));
        var trigger = Body(app, new Vector3(10, 0, 0), RigidBody3D.Static, Collider3D.Box(Vector3.One) with { IsTrigger = true, Category = 4 });
        Step(app);
        var physics = Physics(app);
        Span<Entity> results = new Entity[4];

        // Inside the sphere's bounding box (corner region) but outside the sphere.
        Assert.Equal(0, physics.OverlapBox(new Vector3(0.9f), new Vector3(0.2f), results));
        Assert.Equal(0, physics.OverlapSphere(new Vector3(0.85f), 0.1f, results));
        // A thin box tilted 45 degrees, tangent to the sphere 0.22 m out: its bounds reach into the sphere's, its shape doesn't.
        var tilted = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4);
        Assert.Equal(0, physics.OverlapBox(new Vector3(0.9f, 0.9f, 0), new Vector3(0.1f, 0.8f, 0.1f), results, tilted));
        Assert.Equal(1, physics.OverlapBox(new Vector3(0.65f, 0.65f, 0), new Vector3(0.1f, 0.8f, 0.1f), results, tilted));

        Assert.Equal(1, physics.OverlapBox(new Vector3(0.5f, 0, 0), new Vector3(0.2f), results));
        Assert.Equal(ball, results[0]);
        Assert.Equal(1, physics.OverlapSphere(new Vector3(0.7f, 0.7f, 0), 0.1f, results));

        // Triggers are included; masks filter.
        Assert.Equal(1, physics.OverlapSphere(new Vector3(10, 0, 0), 0.2f, results));
        Assert.Equal(trigger, results[0]);
        Assert.Equal(0, physics.OverlapSphere(new Vector3(10, 0, 0), 0.2f, results, mask: 1));
        Assert.Equal(0, physics.OverlapSphere(new Vector3(0.5f, 0, 0), 0.2f, Span<Entity>.Empty));
    }

    // ---------------------------------------------------------------- lifetime and API

    [Fact]
    public void Shutdown_disposes_the_world()
    {
        var app = NewApp();
        var box = Cube(app, new Vector3(0, 1, 0));
        Step(app);
        app.Shutdown();

        Assert.Equal(0, Physics(app).BodyCount);
        Assert.Equal(0, Physics(app).AwakeBodyCount);
        Assert.Throws<ObjectDisposedException>(() => Physics(app).GetVelocity(box));
        Assert.Throws<ObjectDisposedException>(() => Physics(app).Raycast(Vector3.Zero, Vector3.UnitY, 1, out _));
        Physics(app).Dispose(); // twice is harmless
    }

    [Fact]
    public void Plugin_rejects_bad_config()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics3DPlugin(new Physics3DConfig { SubSteps = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics3DPlugin(new Physics3DConfig { WorkerCount = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics3DPlugin(new Physics3DConfig { Gravity = new Vector3(float.NaN) }));
    }

    [Fact]
    public void Physics3D_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(PhysicsWorld3D).Assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Physics3D's public API:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Forbidden_list_covers_the_bepu_backend()
    {
        Assert.Contains("BepuPhysics", SdkBoundary.ForbiddenNamespaces);
        Assert.Contains("BepuUtilities", SdkBoundary.ForbiddenNamespaces);
    }
}
