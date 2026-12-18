using System.Numerics;
using Yeti.Scripting;
using Yeti.Testing;
using Yeti.Transforms;
using static Yeti.Physics3D.Tests.Kit3D;

namespace Yeti.Physics3D.Tests;

/// <summary>Kinematic character controllers (M17): movement, slopes, steps, platforms, pushing, prediction.</summary>
public class CharacterController3DTests
{
    private const float G = 9.81f;
    private const float Dtf = (float)Dt;

    /// <summary>Game-side gravity and walking, the way a game's fixed system would drive a controller.</summary>
    private sealed class Driver(App app, Entity entity)
    {
        public Vector3 Velocity;
        public CollisionFlags3D Flags;

        public CharacterControllerState3D State =>
            entity.TryGet<CharacterControllerState3D>(out var s) ? s : default;

        /// <summary>One fixed step: physics, then the move (as a system at the default order would).</summary>
        public void Tick(Vector3 walk, bool sideEffects = true)
        {
            app.Step();
            MoveOnly(walk, sideEffects);
        }

        public void MoveOnly(Vector3 walk, bool sideEffects = true)
        {
            var grounded = State.IsGrounded;
            Velocity.X = walk.X;
            Velocity.Z = walk.Z;
            Velocity.Y = grounded && walk.Y <= 0 ? -1f : Velocity.Y - G * Dtf;
            if (walk.Y > 0) Velocity.Y = walk.Y;
            Flags = app.Physics().Move(entity, Velocity * Dtf, sideEffects);
            if ((Flags & CollisionFlags3D.Above) != 0 && Velocity.Y > 0) Velocity.Y = 0;
        }

        public void Run(Vector3 walk, int ticks)
        {
            for (var i = 0; i < ticks; i++) Tick(walk);
        }
    }

    private static Entity Controller(App app, Vector3 position, CharacterController3D? controller = null) =>
        app.World.CreateEntity(new Transform3D(position), controller ?? new CharacterController3D());

    private static Entity StaticBox(App app, Vector3 center, Vector3 size, Quaternion? rotation = null) =>
        app.World.CreateEntity(new Transform3D(center) { Rotation = rotation ?? Quaternion.Identity }, RigidBody3D.Static, Collider3D.Box(size));

    private static (App App, Entity Player, Driver Driver) Scene(Vector3 start, CharacterController3D? controller = null)
    {
        var app = NewApp();
        app.Ground();
        var player = Controller(app, start, controller);
        app.Step();
        return (app, player, new Driver(app, player));
    }

    [Fact]
    public void Falls_lands_and_walks_on_flat_ground()
    {
        var (app, player, d) = Scene(new Vector3(0, 3, 0));
        var landed = 0;
        for (var i = 0; i < 120; i++)
        {
            d.Tick(Vector3.Zero);
            if (d.State.JustLanded) landed++;
        }
        Assert.Equal(1, landed);
        Assert.True(d.State.IsGrounded);
        Assert.InRange(player.Pos().Y, 1.0f, 1.03f); // capsule center: half the height above the ground, plus the skin
        Near(Vector3.UnitY, d.State.GroundNormal, 1e-3f);
        Assert.True(d.State.GroundEntity.IsAlive);
        Assert.Equal(CollisionFlags3D.Below, d.Flags);

        var y = player.Pos().Y;
        d.Run(new Vector3(3, 0, 0), 60);
        Assert.InRange(player.Pos().X, 2.9f, 3.1f);
        Assert.Equal(y, player.Pos().Y, 3);
        Assert.InRange(d.State.Velocity.X, 2.9f, 3.1f);
        app.Shutdown();
    }

    [Fact]
    public void Walks_up_a_slope_under_the_limit()
    {
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0));
        // A 30-degree ramp rising towards +X, starting at x = 2.
        var angle = 30f * MathF.PI / 180f;
        StaticBox(app, new Vector3(2 + 5 * MathF.Cos(angle), 5 * MathF.Sin(angle) - 0.5f / MathF.Cos(angle), 0), new Vector3(10, 1, 4),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angle));
        d.Run(Vector3.Zero, 10);
        d.Run(new Vector3(3, 0, 0), 120);
        Assert.True(player.Pos().X > 5f, $"x {player.Pos().X}");
        Assert.True(player.Pos().Y > 2f, $"y {player.Pos().Y}");
        Assert.True(d.State.IsGrounded);
        Assert.InRange(Vector3.Dot(d.State.GroundNormal, Vector3.UnitY), MathF.Cos(angle) - 0.01f, MathF.Cos(angle) + 0.01f);
        app.Shutdown();
    }

    [Fact]
    public void Stops_at_a_slope_over_the_limit_and_slides_down_it()
    {
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0));
        var angle = 60f * MathF.PI / 180f;
        StaticBox(app, new Vector3(2 + 5 * MathF.Cos(angle), 5 * MathF.Sin(angle) - 0.5f / MathF.Cos(angle), 0), new Vector3(10, 1, 4),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, angle));
        d.Run(Vector3.Zero, 10);
        d.Run(new Vector3(3, 0, 0), 120);
        Assert.True(player.Pos().Y < 1.6f, $"climbed a 60-degree slope to y {player.Pos().Y}");
        Assert.True(player.Pos().X < 2.5f);

        // Dropped onto the steep slope, it slides down (towards -X) instead of standing on it.
        player.Get<Transform3D>().Position = new Vector3(4.5f, 6f, 0);
        var maxY = float.MinValue;
        for (var i = 0; i < 120; i++)
        {
            d.Tick(Vector3.Zero);
            maxY = MathF.Max(maxY, player.Pos().Y);
        }
        Assert.True(player.Pos().X < 2.5f, $"x {player.Pos().X}");
        Assert.True(player.Pos().Y < 1.1f);
        Assert.True(d.State.IsGrounded); // back on the flat ground
        app.Shutdown();
    }

    [Theory]
    [InlineData(ControllerShape3D.Capsule)]
    [InlineData(ControllerShape3D.Box)]
    public void Steps_up_a_ledge_under_the_step_height_but_not_over(ControllerShape3D shape)
    {
        var controller = new CharacterController3D { Shape = shape };
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0), controller);
        StaticBox(app, new Vector3(3, 0.1f, 0), new Vector3(2, 0.2f, 4)); // 0.2 m step at x 2..4
        d.Run(Vector3.Zero, 5);
        d.Run(new Vector3(3, 0, 0), 60);
        Assert.True(player.Pos().X > 2.5f, $"x {player.Pos().X}");
        Assert.InRange(player.Pos().Y, 1.19f, 1.25f);
        Assert.True(d.State.IsGrounded);

        var (app2, player2, d2) = Scene(new Vector3(0, 1.02f, 0), controller);
        StaticBox(app2, new Vector3(3, 0.3f, 0), new Vector3(2, 0.6f, 4)); // 0.6 m: twice the default 0.3
        d2.Run(Vector3.Zero, 5);
        d2.Run(new Vector3(3, 0, 0), 60);
        Assert.True(player2.Pos().X < 1.55f, $"x {player2.Pos().X}");
        Assert.True(player2.Pos().Y < 1.1f);
        Assert.True((d2.Flags & CollisionFlags3D.Sides) != 0);
        app.Shutdown();
        app2.Shutdown();
    }

    [Fact]
    public void Stops_under_a_ceiling()
    {
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0));
        StaticBox(app, new Vector3(0, 3, 0), new Vector3(4, 1, 4)); // underside at y = 2.5
        d.Run(Vector3.Zero, 5);
        var flags = app.Physics().Move(player, new Vector3(0, 2, 0));
        Assert.True((flags & CollisionFlags3D.Above) != 0);
        Assert.InRange(player.Pos().Y + 1f, 2.45f, 2.5f); // the capsule's top stops just under the ceiling
        app.Shutdown();
    }

    [Fact]
    public void Corners_stop_without_sticking_and_gaps_narrower_than_the_shape_block()
    {
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0));
        StaticBox(app, new Vector3(3, 1, 0), new Vector3(1, 2, 6)); // wall at x 2.5
        StaticBox(app, new Vector3(0, 1, 3), new Vector3(6, 2, 1)); // wall at z 2.5
        d.Run(Vector3.Zero, 5);
        d.Run(new Vector3(3, 0, 3), 90);
        var p = player.Pos();
        Assert.InRange(p.X, 1.9f, 2.0f);
        Assert.InRange(p.Z, 1.9f, 2.0f);
        Assert.True(float.IsFinite(p.Y) && p.Y < 1.1f);
        // Not stuck: walking back out works at full speed.
        d.Run(new Vector3(-3, 0, 0), 30);
        Assert.InRange(player.Pos().X, 0.4f, 0.6f);

        // A 0.8 m gap (narrower than the 1 m capsule) blocks; a 1.2 m one lets it through.
        foreach (var (gap, passes) in new[] { (0.8f, false), (1.2f, true) })
        {
            var (a, pl, dr) = Scene(new Vector3(0, 1.02f, 0));
            StaticBox(a, new Vector3(3, 1, -(gap / 2 + 1)), new Vector3(1, 2, 2));
            StaticBox(a, new Vector3(3, 1, gap / 2 + 1), new Vector3(1, 2, 2));
            dr.Run(Vector3.Zero, 5);
            dr.Run(new Vector3(3, 0, 0), 90);
            Assert.Equal(passes, pl.Pos().X > 4f);
            a.Shutdown();
        }
        app.Shutdown();
    }

    [Fact]
    public void Rides_a_moving_platform()
    {
        var app = NewApp();
        var platform = app.Body(new Vector3(0, -0.5f, 0), RigidBody3D.Kinematic, Collider3D.Box(new Vector3(4, 1, 4)));
        var player = Controller(app, new Vector3(0, 1.02f, 0));
        app.Step();
        var d = new Driver(app, player);
        d.Run(Vector3.Zero, 5);
        Assert.Equal(platform, d.State.GroundEntity);

        app.Physics().SetVelocity(platform, new Vector3(2, 0.5f, 0));
        d.Run(Vector3.Zero, 60);
        var offset = player.Pos() - platform.Pos();
        Assert.InRange(offset.X, -0.02f, 0.02f);
        Assert.InRange(offset.Y, 1.5f, 1.53f);
        Assert.True(d.State.IsGrounded);
        Near(new Vector3(2, 0.5f, 0), d.State.PlatformVelocity, 0.05f);

        // Moving down: it stays on, not falling behind.
        app.Physics().SetVelocity(platform, new Vector3(0, -3f, 0));
        for (var i = 0; i < 30; i++)
        {
            d.Tick(Vector3.Zero);
            Assert.True(d.State.IsGrounded);
        }
        app.Shutdown();
    }

    [Fact]
    public void Rides_a_rotating_platform_and_turns_with_it()
    {
        var app = NewApp();
        var platform = app.Body(new Vector3(0, -0.5f, 0), RigidBody3D.Kinematic, Collider3D.Box(new Vector3(10, 1, 10)));
        var player = Controller(app, new Vector3(3, 1.02f, 0));
        app.Step();
        var d = new Driver(app, player);
        d.Run(Vector3.Zero, 5);

        app.Physics().SetAngularVelocity(platform, new Vector3(0, MathF.PI / 2, 0)); // a quarter turn per second
        d.Run(Vector3.Zero, 60);
        var p = player.Pos();
        // +X turned a quarter about +Y lands on -Z.
        Assert.InRange(p.X, -0.15f, 0.15f);
        Assert.InRange(p.Z, -3.1f, -2.9f);
        Assert.InRange(MathF.Abs(Yaw(player.Rot()) - Yaw(platform.Rot())), 0f, 0.05f);
        app.Shutdown();
    }

    /// <summary>A kinematic platform at x = 0 with a 0.2 m thin wall standing on it at x = 2.5 and the player beside the wall.</summary>
    private static (App App, Entity Platform, Entity Player, Driver Driver) PlatformBesideWall()
    {
        var app = NewApp();
        var platform = app.Body(new Vector3(0, -0.5f, 0), RigidBody3D.Kinematic, Collider3D.Box(new Vector3(20, 1, 4)));
        StaticBox(app, new Vector3(2.5f, 1.5f, 0), new Vector3(0.2f, 2f, 4)); // floats just above the platform: it passes under
        var player = Controller(app, new Vector3(0, 1.02f, 0));
        app.Step();
        var d = new Driver(app, player);
        d.Run(Vector3.Zero, 5);
        Assert.Equal(platform, d.State.GroundEntity);
        return (app, platform, player, d);
    }

    [Fact]
    public void A_fast_platform_carries_the_controller_into_a_wall_not_through_it()
    {
        var (app, platform, player, d) = PlatformBesideWall();
        app.Physics().SetVelocity(platform, new Vector3(54, 0, 0)); // 0.9 m a step: past the wall's middle in one step
        for (var i = 0; i < 8; i++)
        {
            d.Tick(Vector3.Zero);
            Assert.True(player.Pos().X <= 2.4f - 0.5f + 0.02f, $"tick {i}: at {player.Pos()}");
        }
        Assert.True(d.State.IsGrounded); // the platform slides along under it
        app.Shutdown();
    }

    [Fact]
    public void A_teleported_platform_is_let_go_of_instead_of_flinging_the_controller()
    {
        var (app, platform, player, d) = PlatformBesideWall();
        var before = player.Pos();
        platform.Get<Transform3D>().Position = new Vector3(12, -0.5f, 0); // past the wall in one step
        d.Tick(Vector3.Zero);
        Assert.True(player.Pos().X < 1.9f, $"carried to {player.Pos()}");
        Assert.InRange(Vector3.Distance(before, player.Pos()), 0f, 0.1f); // not launched
        Assert.Equal(Vector3.Zero, d.State.PlatformVelocity);
        Assert.False(d.State.IsGrounded);
        Assert.True(d.State.JustLeftGround);
        Assert.InRange(d.State.Velocity.Length(), 0f, 2f);

        // The limit is a setting: infinity never lets go.
        var (app2, platform2, player2, d2) = PlatformBesideWall();
        player2.Get<CharacterController3D>().MaxPlatformCarry = float.PositiveInfinity;
        platform2.Get<Transform3D>().Position = new Vector3(0, -0.5f, 3);
        d2.Tick(Vector3.Zero);
        Near(new Vector3(0, 1.02f, 3), player2.Pos(), 0.05f);
        Assert.True(d2.State.IsGrounded);
        app.Shutdown();
        app2.Shutdown();
    }

    [Fact]
    public void A_deleted_platform_drops_the_ground_cleanly()
    {
        var (app, platform, player, d) = PlatformBesideWall();
        app.Physics().SetVelocity(platform, new Vector3(1, 0, 0));
        d.Run(Vector3.Zero, 5);
        var before = player.Pos();
        platform.Delete();
        d.Tick(Vector3.Zero);
        Assert.False(d.State.IsGrounded);
        Assert.True(d.State.JustLeftGround);
        Assert.Equal(Vector3.Zero, d.State.PlatformVelocity);
        Assert.Equal(default, d.State.GroundEntity);
        Assert.InRange(MathF.Abs(player.Pos().X - before.X), 0f, 0.01f); // no carry from a dead platform
        d.Run(Vector3.Zero, 30);
        Assert.True(player.Pos().Y < before.Y - 0.5f); // falls
        app.Shutdown();
    }

    [Fact]
    public void Pushes_a_dynamic_box()
    {
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0));
        var box = app.Cube(new Vector3(2, 0.5f, 0));
        d.Run(Vector3.Zero, 30);
        d.Run(new Vector3(2, 0, 0), 120);
        Assert.True(box.Pos().X > 4f, $"box at {box.Pos().X}");
        Assert.True(player.Pos().X < box.Pos().X - 0.9f); // behind it, never inside

        var (app2, player2, d2) = Scene(new Vector3(0, 1.02f, 0), new CharacterController3D { PushDynamicBodies = false });
        var box2 = app2.Cube(new Vector3(2, 0.5f, 0));
        d2.Run(Vector3.Zero, 30);
        d2.Run(new Vector3(2, 0, 0), 120);
        Assert.True(box2.Pos().X < 2.1f, $"box at {box2.Pos().X}");
        app.Shutdown();
        app2.Shutdown();
    }

    [Fact]
    public void Snaps_down_small_drops_only_when_enabled()
    {
        foreach (var snap in new[] { 0.3f, 0f })
        {
            var (app, player, d) = Scene(new Vector3(0, 1.22f, 0), new CharacterController3D { SnapToGround = snap });
            StaticBox(app, new Vector3(0, 0.1f, 0), new Vector3(4, 0.2f, 4)); // a 0.2 m shelf ending at x = 2
            d.Run(Vector3.Zero, 10);
            Assert.True(d.State.IsGrounded);
            var airborne = 0;
            for (var i = 0; i < 60; i++)
            {
                d.Tick(new Vector3(4, 0, 0));
                if (!d.State.IsGrounded) airborne++;
            }
            Assert.True(player.Pos().X > 3f);
            if (snap > 0) Assert.Equal(0, airborne);
            else Assert.True(airborne > 0);
            app.Shutdown();
        }
    }

    [Fact]
    public void Depenetrates_when_spawned_overlapping()
    {
        var (app, player, d) = Scene(new Vector3(0, 0.4f, 0)); // half buried in the ground
        StaticBox(app, new Vector3(0.9f, 1, 0), new Vector3(1, 2, 2)); // and overlapping a wall at x 0.4
        app.Step();
        app.Physics().Move(player, Vector3.Zero);
        var p = player.Pos();
        Assert.True(p.Y >= 1f, $"y {p.Y}");
        Assert.True(p.X <= -0.1f, $"x {p.X}");
        d.Run(Vector3.Zero, 10);
        Assert.True(d.State.IsGrounded);
        app.Shutdown();
    }

    [Fact]
    public void Does_not_tunnel_at_high_speed()
    {
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0));
        StaticBox(app, new Vector3(5, 1, 0), new Vector3(0.05f, 2, 4)); // 5 cm thin wall
        d.Run(Vector3.Zero, 5);
        app.Physics().Move(player, new Vector3(500, 0, 0)); // 500 m in one step
        Assert.InRange(player.Pos().X, 4f, 4.5f);
        app.Physics().Move(player, new Vector3(0, -500, 0));
        Assert.True(player.Pos().Y > 0.9f);
        app.Shutdown();
    }

    private static List<Vector3> Course(bool sideEffects)
    {
        var (app, player, d) = Scene(new Vector3(0, 2, 0));
        StaticBox(app, new Vector3(3, 0.1f, 0), new Vector3(2, 0.2f, 4));
        StaticBox(app, new Vector3(6, 1, 1), new Vector3(1, 2, 1));
        var trail = new List<Vector3>();
        for (var i = 0; i < 240; i++)
        {
            var walk = new Vector3(MathF.Sin(i * 0.05f) * 4, i % 50 == 0 ? 5 : 0, MathF.Cos(i * 0.03f) * 2);
            app.Step();
            d.MoveOnly(walk, sideEffects);
            trail.Add(player.Pos());
        }
        app.Shutdown();
        return trail;
    }

    [Fact]
    public void Same_inputs_give_the_same_result()
    {
        var a = Course(true);
        var b = Course(true);
        Assert.Equal(a, b); // bitwise: Vector3 equality is exact
    }

    [Fact]
    public void Prediction_replay_reproduces_the_moves_from_position_and_state()
    {
        var (app, player, d) = Scene(new Vector3(0, 2, 0));
        StaticBox(app, new Vector3(3, 0.1f, 0), new Vector3(2, 0.2f, 4));
        StaticBox(app, new Vector3(1, 0.5f, 2), new Vector3(1, 1, 1), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f));
        static Vector3 Input(int tick) => new(MathF.Sin(tick * 0.07f) * 4, tick % 40 == 0 ? 5 : 0, MathF.Cos(tick * 0.05f) * 3);

        for (var i = 0; i < 60; i++)
        {
            app.Step();
            d.MoveOnly(Input(i));
        }
        // What a predicted entity rewinds to: the transform, the controller state, and the game's own velocity.
        var savedTransform = player.Get<Transform3D>();
        var savedState = player.Get<CharacterControllerState3D>();
        var savedVelocity = d.Velocity;
        var expected = new List<(Vector3, CharacterControllerState3D)>();
        for (var i = 60; i < 120; i++)
        {
            d.MoveOnly(Input(i));
            expected.Add((player.Pos(), player.Get<CharacterControllerState3D>()));
        }

        // Replay in one frame, the way NetClient re-runs predicted systems (no physics steps in between).
        player.Get<Transform3D>() = savedTransform;
        player.Get<CharacterControllerState3D>() = savedState;
        d.Velocity = savedVelocity;
        for (var i = 60; i < 120; i++)
        {
            d.MoveOnly(Input(i), sideEffects: false);
            Assert.Equal(expected[i - 60].Item1, player.Pos());
            Assert.Equal(expected[i - 60].Item2, player.Get<CharacterControllerState3D>());
        }
        app.Shutdown();
    }

    [Fact]
    public void A_controller_under_a_link_root_moves_in_world_space_and_keeps_its_local_transform()
    {
        var app = NewApp();
        app.Ground();
        StaticBox(app, new Vector3(13, 1, 0), new Vector3(1, 2, 20)); // a wall at world x = 12.5
        // A placed prefab instance: a link root moved, turned a quarter about Y and scaled, with the character inside.
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var root = app.World.CreateEntity(new Transform3D(new Vector3(5, 0, 3)) { Rotation = turn, Scale = new Vector3(2) });
        var player = app.World.CreateEntity(new Transform3D(new Vector3(0, 0.6f, 0)), new CharacterController3D());
        root.AddChild(player);
        app.Step();
        var d = new Driver(app, player);
        d.Run(Vector3.Zero, 30);
        Assert.True(d.State.IsGrounded);
        Near(new Vector3(5, 1, 3), player.WorldPosition(), 0.05f); // standing on the ground in world space
        Near(new Vector3(0, 0.5f, 0), player.Pos(), 0.03f);       // written back relative to the root (scale 2)

        // Walking +X in world space runs into the wall at x = 12.5 (the capsule's radius is 0.5).
        d.Run(new Vector3(4, 0, 0), 120);
        Assert.InRange(player.WorldPosition().X, 11.8f, 12.01f);
        Assert.Equal(3f, player.WorldPosition().Z, 2);
        Assert.True((d.Flags & CollisionFlags3D.Sides) != 0);
        // The world move maps to the root's space: +X world is the root's local +Z (turned a quarter), halved by scale.
        var local = player.Pos();
        Assert.InRange(local.Z, 3.4f, 3.51f);
        Assert.Equal((player.WorldPosition().X - 5) / 2, local.Z, 3);
        Assert.Equal(0f, local.X, 2);

        // The root moves (a teleport, as when a scene link is re-placed): the controller goes with it, unswept, and
        // keeps standing on the ground at its new place.
        root.Get<Transform3D>().Position = new Vector3(-5, 0, -3);
        d.Run(Vector3.Zero, 10);
        Near(new Vector3(-5 + (local.Z * 2), 1, -3), player.WorldPosition(), 0.05f);
        Assert.True(d.State.IsGrounded);
        app.Shutdown();
    }

    [Fact]
    public void Prediction_replay_of_a_child_controller_reproduces_its_moves()
    {
        var app = NewApp();
        app.Ground();
        StaticBox(app, new Vector3(3, 0.1f, 0), new Vector3(2, 0.2f, 4));
        var root = app.World.CreateEntity(new Transform3D(new Vector3(1, 0, -1)) { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.7f) });
        var player = app.World.CreateEntity(new Transform3D(new Vector3(0, 2, 0)), new CharacterController3D());
        root.AddChild(player);
        app.Step();
        var d = new Driver(app, player);
        static Vector3 Input(int tick) => new(MathF.Sin(tick * 0.07f) * 4, tick % 40 == 0 ? 5 : 0, MathF.Cos(tick * 0.05f) * 3);
        for (var i = 0; i < 60; i++) d.Tick(Input(i));
        var savedTransform = player.Get<Transform3D>();
        var savedState = player.Get<CharacterControllerState3D>();
        var savedVelocity = d.Velocity;
        var expected = new List<(Vector3, CharacterControllerState3D)>();
        for (var i = 60; i < 120; i++)
        {
            d.MoveOnly(Input(i));
            expected.Add((player.Pos(), player.Get<CharacterControllerState3D>()));
        }
        player.Get<Transform3D>() = savedTransform;
        player.Get<CharacterControllerState3D>() = savedState;
        d.Velocity = savedVelocity;
        for (var i = 60; i < 120; i++)
        {
            d.MoveOnly(Input(i), sideEffects: false);
            Assert.Equal(expected[i - 60].Item1, player.Pos());
            Assert.Equal(expected[i - 60].Item2, player.Get<CharacterControllerState3D>());
        }
        app.Shutdown();
    }

    [Fact]
    public void Moves_allocate_nothing_in_steady_state()
    {
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0));
        StaticBox(app, new Vector3(3, 1, 0), new Vector3(1, 2, 6));
        app.Cube(new Vector3(-2, 0.5f, 0));
        var physics = app.Physics();
        for (var i = 0; i < 50; i++) d.MoveOnly(new Vector3(i % 20 < 10 ? 4 : -4, 0, 1));
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
        {
            physics.Move(player, new Vector3(i % 20 < 10 ? 0.07f : -0.07f, -0.02f, 0.02f));
            _ = physics.ControllerHits.Length;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        app.Shutdown();
    }

    public sealed class HitListener : Script, IScriptHandler<ControllerHit3D>
    {
        public readonly List<ControllerHit3D> Hits = [];

        public void OnEvent(in ControllerHit3D e)
        {
            Assert.Equal(Entity, e.Self);
            Hits.Add(e);
        }
    }

    [Fact]
    public void Hits_reach_scripts_on_both_entities_and_the_hit_list()
    {
        var (app, player, d) = Scene(new Vector3(0, 1.02f, 0));
        var wall = StaticBox(app, new Vector3(2, 1, 0), new Vector3(1, 2, 4));
        app.Step();
        app.Scripts().Running = true;
        var onPlayer = app.Scripts().Add<HitListener>(player);
        var onWall = app.Scripts().Add<HitListener>(wall);
        app.Step(); // scripts start on the next update
        var flags = app.Physics().Move(player, new Vector3(2, 0, 0));
        Assert.True((flags & CollisionFlags3D.Sides) != 0);
        Assert.Contains(app.Physics().ControllerHits.ToArray(), h => h.Other == wall && h.Self == player);
        var hit = Assert.Single(onWall.Hits);
        Assert.False(hit.SelfIsController);
        Assert.Equal(player, hit.Other);
        Near(-Vector3.UnitX, hit.Normal, 1e-3f);
        Assert.Contains(onPlayer.Hits, h => h.Other == wall && h.SelfIsController);

        // A replayed move raises nothing.
        onWall.Hits.Clear();
        app.Physics().Move(player, new Vector3(2, 0, 0), sideEffects: false);
        Assert.Empty(onWall.Hits);
        app.Shutdown();
    }

    /// <summary>Records every hit, and on the first one moves another controller (a re-entrant Move).</summary>
    public sealed class MovingListener : Script, IScriptHandler<ControllerHit3D>
    {
        public readonly List<ControllerHit3D> Hits = [];
        public Action? OnFirst;

        public void OnEvent(in ControllerHit3D e)
        {
            Hits.Add(e);
            var first = OnFirst;
            OnFirst = null;
            first?.Invoke();
        }
    }

    public sealed class RecordingListener : Script, IScriptHandler<ControllerHit3D>
    {
        public readonly List<ControllerHit3D> Hits = [];

        public void OnEvent(in ControllerHit3D e) => Hits.Add(e);
    }

    [Fact]
    public void A_hit_handler_that_moves_another_controller_leaves_both_moves_hits_intact()
    {
        var (app, player, _) = Scene(new Vector3(0, 1.02f, 0));
        var wall = StaticBox(app, new Vector3(2, 1, 0), new Vector3(1, 2, 2));
        var other = Controller(app, new Vector3(0, 1.02f, 10));
        var otherWall = StaticBox(app, new Vector3(2, 1, 10), new Vector3(1, 2, 2));
        app.Step();
        app.Scripts().Running = true;
        var onPlayer = app.Scripts().Add<MovingListener>(player);
        var onWall = app.Scripts().Add<RecordingListener>(wall);
        var onOther = app.Scripts().Add<RecordingListener>(other);
        var onOtherWall = app.Scripts().Add<RecordingListener>(otherWall);
        app.Step();
        // The nested move touches two things (its wall, and the floor as it presses down), more than the outer one.
        onPlayer.OnFirst = () => app.Physics().Move(other, new Vector3(2, -0.05f, 0));
        app.Physics().Move(player, new Vector3(2, 0, 0));

        Assert.All(onPlayer.Hits, h => Assert.Equal(player, h.Self));
        Assert.All(onWall.Hits, h => Assert.Equal(wall, h.Self));
        Assert.All(onOther.Hits, h => Assert.Equal(other, h.Self));
        Assert.All(onOtherWall.Hits, h => Assert.Equal(otherWall, h.Self));
        Assert.Equal(wall, Assert.Single(onPlayer.Hits).Other); // once each
        Assert.Equal(player, Assert.Single(onWall.Hits).Other);
        Assert.Equal(other, Assert.Single(onOtherWall.Hits).Other);
        Assert.Equal(2, onOther.Hits.Count);
        Assert.Single(onOther.Hits, h => h.Other == otherWall);
        app.Shutdown();
    }

    [Fact]
    public void Its_body_is_seen_by_raycasts_triggers_and_masks()
    {
        var app = NewApp(out var recorder);
        app.Ground();
        var player = Controller(app, new Vector3(0, 1.02f, 0));
        var zone = app.Body(new Vector3(3, 1, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 2, 2)) with { IsTrigger = true });
        app.Step();
        Assert.True(app.Physics().Raycast(new Vector3(-5, 1, 0), Vector3.UnitX, 10, out var hit));
        Assert.Equal(player, hit.Entity);

        var d = new Driver(app, player);
        d.Run(new Vector3(3, 0, 0), 90); // walks through the trigger, which doesn't block it
        Assert.True(player.Pos().X > 3.5f);
        Assert.Contains(recorder.Enter, e => e.Trigger == zone && e.Other == player);

        // A mask without the wall's category walks through it.
        var ghost = Controller(app, new Vector3(0, 1.02f, 5), new CharacterController3D { Mask = ~2u });
        app.Body(new Vector3(2, 1, 5), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 2, 2)) with { Category = 2 });
        app.Step();
        app.Physics().Move(ghost, new Vector3(4, 0, 0));
        Assert.True(ghost.Pos().X > 3.9f);
        app.Shutdown();
    }

    [Fact]
    public void Up_can_point_elsewhere()
    {
        // Gravity along -X: walls of the default world become floors.
        var app = NewApp();
        StaticBox(app, new Vector3(-0.5f, 0, 0), new Vector3(1, 40, 40));
        var player = Controller(app, new Vector3(1.5f, 0, 0), new CharacterController3D { Up = Vector3.UnitX });
        app.Step();
        for (var i = 0; i < 60; i++) app.Physics().Move(player, new Vector3(-0.1f, 0.05f, 0));
        var state = player.Get<CharacterControllerState3D>();
        Assert.True(state.IsGrounded);
        Near(Vector3.UnitX, state.GroundNormal, 1e-3f);
        Assert.InRange(player.Pos().X, 1.0f, 1.03f);
        app.Shutdown();
    }

    [Fact]
    public void Walks_on_a_mesh_floor_and_saves_its_settings_but_not_its_state_in_scenes()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new Physics3DPlugin()));
        // A 20 x 20 floor at y = 0, counter-clockwise seen from above.
        t.Files.Write("floor.obj", """
            v -10 0 -10
            v 10 0 -10
            v 10 0 10
            v -10 0 10
            f 1 4 3
            f 1 3 2
            """);
        t.World.CreateEntity(new Transform3D(), RigidBody3D.Static, Collider3D.TriangleMesh(CollisionMesh.LoadNow(t.Assets, "floor.obj")));
        var player = t.World.CreateEntity(new Transform3D(new Vector3(0, 2, 0)), new CharacterController3D { StepHeight = 0.25f });
        t.StepFixed(1);
        var physics = t.Get<PhysicsWorld3D>();
        for (var i = 0; i < 60; i++)
        {
            physics.Move(player, new Vector3(0.05f, -0.1f, 0));
            t.StepFixed(1);
        }
        var state = player.Get<CharacterControllerState3D>();
        Assert.True(state.IsGrounded, $"pos {player.Pos()} flags {state.CollisionFlags} n {state.GroundNormal}");
        Assert.InRange(player.Pos().Y, 1f, 1.03f);
        Assert.InRange(player.Pos().X, 2.9f, 3.1f);

        // Creeping into a mesh wall a millimeter per step never enters it.
        t.Files.Write("wall.obj", """
            v 4 0 -5
            v 4 0 5
            v 4 3 5
            v 4 3 -5
            f 1 2 3
            f 1 3 4
            """);
        t.World.CreateEntity(new Transform3D(), RigidBody3D.Static, Collider3D.TriangleMesh(CollisionMesh.LoadNow(t.Assets, "wall.obj")));
        t.StepFixed(1);
        for (var i = 0; i < 1200; i++) physics.Move(player, new Vector3(0.001f, -0.001f, 0));
        Assert.InRange(player.Pos().X, 3.45f, 3.5f);
        Assert.True(player.Get<CharacterControllerState3D>().IsGrounded);

        var json = t.SceneJson(null, player);
        Assert.Contains("StepHeight", json);
        Assert.DoesNotContain("CharacterControllerState3D", json);
        var copy = t.SpawnScene(json);
        Assert.Equal(0.25f, copy.Get<CharacterController3D>().StepHeight);
        Assert.Equal(Vector3.UnitY, copy.Get<CharacterController3D>().Up);
    }

    [Fact]
    public void Move_rejects_entities_that_are_not_controllers()
    {
        var app = NewApp();
        var plain = app.Cube(Vector3.Zero);
        Assert.Throws<InvalidOperationException>(() => app.Physics().Move(plain, Vector3.UnitX));
        var both = app.World.CreateEntity(new Transform3D(), new CharacterController3D(), RigidBody3D.Dynamic, Collider3D.Box(Vector3.One));
        Assert.Throws<InvalidOperationException>(() => app.Physics().Move(both, Vector3.UnitX));
        app.Shutdown();
    }

    [Fact]
    public void Jump_assist_gives_coyote_time_and_buffers_presses()
    {
        var a = new JumpAssist3D();
        Assert.True(a.Update(grounded: true, pressed: true, 0.02f));
        Assert.False(a.Update(grounded: false, pressed: true, 0.02f)); // no double jump: the jump used the coyote window

        a = new JumpAssist3D();
        a.Update(true, false, 0.02f);
        Assert.False(a.Update(false, false, 0.05f)); // walked off a ledge
        Assert.True(a.Update(false, true, 0.02f));   // still inside the 0.1 s window
        a = new JumpAssist3D();
        a.Update(true, false, 0.02f);
        for (var i = 0; i < 10; i++) a.Update(false, false, 0.02f);
        Assert.False(a.Update(false, true, 0.02f));  // too late, but buffered...
        Assert.True(a.Update(true, false, 0.02f));   // ...so landing jumps
        Assert.False(a.Update(true, false, 0.02f));
    }
}
