using System.Numerics;
using Yeti.Scripting;
using Yeti.Testing;
using Yeti.Transforms;
using static Yeti.Physics2D.Tests.Kit2D;

namespace Yeti.Physics2D.Tests;

/// <summary>Kinematic character controllers (M17) in 2D: pixels, +Y down, up = (0, -1).</summary>
public class CharacterController2DTests
{
    private const float G = 980f;
    private const float Dtf = (float)Dt;
    private const float Stand = -32.5f; // a default capsule's center standing on y = 0: half its 64 px height plus the 0.5 px skin

    /// <summary>Game-side gravity and walking, the way a game's fixed system would drive a controller.</summary>
    private sealed class Driver(App app, Entity entity)
    {
        public Vector2 Velocity;
        public CollisionFlags2D Flags;

        public CharacterControllerState2D State =>
            entity.TryGet<CharacterControllerState2D>(out var s) ? s : default;

        public void Tick(Vector2 walk, bool sideEffects = true)
        {
            app.Step();
            MoveOnly(walk, sideEffects);
        }

        /// <summary>Walk sets X; a negative Y is a jump speed.</summary>
        public void MoveOnly(Vector2 walk, bool sideEffects = true)
        {
            var grounded = State.IsGrounded;
            Velocity.X = walk.X;
            Velocity.Y = grounded && walk.Y >= 0 ? 30f : Velocity.Y + G * Dtf;
            if (walk.Y < 0) Velocity.Y = walk.Y;
            Flags = app.Physics().Move(entity, Velocity * Dtf, sideEffects);
            if ((Flags & CollisionFlags2D.Above) != 0 && Velocity.Y < 0) Velocity.Y = 0;
        }

        public void Run(Vector2 walk, int ticks)
        {
            for (var i = 0; i < ticks; i++) Tick(walk);
        }
    }

    private static Entity Controller(App app, Vector2 position, CharacterController2D? controller = null) =>
        app.World.CreateEntity(new Transform2D(position), controller ?? new CharacterController2D());

    private static Entity StaticBox(App app, Vector2 center, Vector2 size, float rotation = 0) =>
        app.World.CreateEntity(new Transform2D(center) { Rotation = rotation }, RigidBody2D.Static, Collider2D.Box(size));

    /// <summary>A wide floor whose top is at y = 0.</summary>
    private static Entity Floor(App app) => StaticBox(app, new Vector2(0, 10), new Vector2(4000, 20));

    /// <summary>A 320 px ramp rising to the right at <paramref name="degrees"/>, starting at (x, 0).</summary>
    private static Entity Ramp(App app, float x, float degrees)
    {
        var a = degrees * MathF.PI / 180f;
        var center = new Vector2(x + 160 * MathF.Cos(a) + 16 * MathF.Sin(a), -160 * MathF.Sin(a) + 16 * MathF.Cos(a));
        return StaticBox(app, center, new Vector2(320, 32), -a);
    }

    private static (App App, Entity Player, Driver Driver) Scene(Vector2 start, CharacterController2D? controller = null)
    {
        var app = NewApp();
        Floor(app);
        var player = Controller(app, start, controller);
        app.Step();
        return (app, player, new Driver(app, player));
    }

    [Fact]
    public void Falls_lands_and_walks_on_flat_ground()
    {
        var (app, player, d) = Scene(new Vector2(0, -100));
        var landed = 0;
        for (var i = 0; i < 120; i++)
        {
            d.Tick(Vector2.Zero);
            if (d.State.JustLanded) landed++;
        }
        Assert.Equal(1, landed);
        Assert.True(d.State.IsGrounded);
        Assert.InRange(player.Pos().Y, Stand - 0.6f, Stand + 0.4f);
        Assert.Equal(0f, d.State.GroundNormal.X, 3);
        Assert.Equal(-1f, d.State.GroundNormal.Y, 3);
        Assert.Equal(CollisionFlags2D.Below, d.Flags);

        var y = player.Pos().Y;
        d.Run(new Vector2(96, 0), 60);
        Assert.InRange(player.Pos().X, 93f, 99f);
        Assert.Equal(y, player.Pos().Y, 2);
        Assert.InRange(d.State.Velocity.X, 93f, 99f);
        app.Shutdown();
    }

    [Fact]
    public void Walks_up_a_slope_under_the_limit_and_not_one_over_it()
    {
        var (app, player, d) = Scene(new Vector2(0, Stand));
        Ramp(app, 64, 30);
        d.Run(Vector2.Zero, 5);
        d.Run(new Vector2(96, 0), 150);
        Assert.True(player.Pos().X > 160f, $"x {player.Pos().X}");
        Assert.True(player.Pos().Y < Stand - 50f, $"y {player.Pos().Y}");
        Assert.True(d.State.IsGrounded);
        Assert.InRange(-d.State.GroundNormal.Y, MathF.Cos(MathF.PI / 6) - 0.01f, MathF.Cos(MathF.PI / 6) + 0.01f);

        var (app2, player2, d2) = Scene(new Vector2(0, Stand));
        Ramp(app2, 64, 60);
        d2.Run(Vector2.Zero, 5);
        d2.Run(new Vector2(96, 0), 150);
        Assert.True(player2.Pos().Y > Stand - 20f, $"climbed a 60-degree slope to y {player2.Pos().Y}");
        Assert.True(player2.Pos().X < 80f);
        // Dropped onto it, it slides back down to the floor.
        player2.Get<Transform2D>().Position = new Vector2(150, -250);
        d2.Run(Vector2.Zero, 150);
        Assert.True(player2.Pos().X < 80f, $"x {player2.Pos().X}");
        Assert.True(d2.State.IsGrounded);
        app.Shutdown();
        app2.Shutdown();
    }

    [Theory]
    [InlineData(ControllerShape2D.Capsule)]
    [InlineData(ControllerShape2D.Box)]
    public void Steps_up_a_ledge_under_the_step_height_but_not_over(ControllerShape2D shape)
    {
        var controller = new CharacterController2D { Shape = shape };
        var (app, player, d) = Scene(new Vector2(0, Stand), controller);
        StaticBox(app, new Vector2(128, -3), new Vector2(128, 6)); // 6 px step from x 64
        d.Run(Vector2.Zero, 5);
        d.Run(new Vector2(96, 0), 60);
        Assert.True(player.Pos().X > 80f, $"x {player.Pos().X}");
        Assert.InRange(player.Pos().Y, Stand - 7f, Stand - 5f);
        Assert.True(d.State.IsGrounded);

        var (app2, player2, d2) = Scene(new Vector2(0, Stand), controller);
        StaticBox(app2, new Vector2(128, -10), new Vector2(128, 20)); // 20 px: over the default 8
        d2.Run(Vector2.Zero, 5);
        d2.Run(new Vector2(96, 0), 60);
        Assert.True(player2.Pos().X < 64f, $"x {player2.Pos().X}");
        Assert.True(player2.Pos().Y > Stand - 1f);
        Assert.True((d2.Flags & CollisionFlags2D.Sides) != 0);
        app.Shutdown();
        app2.Shutdown();
    }

    [Fact]
    public void Stops_under_a_ceiling()
    {
        var (app, player, d) = Scene(new Vector2(0, Stand));
        StaticBox(app, new Vector2(0, -90), new Vector2(200, 20)); // underside at y = -80
        d.Run(Vector2.Zero, 5);
        var flags = app.Physics().Move(player, new Vector2(0, -100));
        Assert.True((flags & CollisionFlags2D.Above) != 0);
        Assert.InRange(player.Pos().Y - 32f, -80f, -79f); // the top stops just under the ceiling
        app.Shutdown();
    }

    [Fact]
    public void Corners_and_pits_do_not_trap_it_and_gaps_narrower_than_the_shape_hold_it()
    {
        // Into the corner of the floor and a wall, diagonally down: stops cleanly, then walks back out.
        var (app, player, d) = Scene(new Vector2(0, Stand));
        StaticBox(app, new Vector2(80, -50), new Vector2(32, 100)); // wall face at x = 64
        d.Run(Vector2.Zero, 5);
        for (var i = 0; i < 60; i++) app.Physics().Move(player, new Vector2(4, 4));
        Assert.InRange(player.Pos().X, 64 - 16 - 1f, 64 - 16f);
        Assert.InRange(player.Pos().Y, Stand - 0.6f, Stand + 0.4f);
        d.Run(new Vector2(-96, 0), 30);
        Assert.InRange(player.Pos().X, -2f, 2f);

        // A V-shaped pit of two walkable slopes: it settles at the bottom and walks out.
        var (app2, player2, d2) = Scene(new Vector2(0, -200));
        StaticBox(app2, new Vector2(-80, -40), new Vector2(200, 20), 0.6f);
        StaticBox(app2, new Vector2(80, -40), new Vector2(200, 20), -0.6f);
        d2.Run(Vector2.Zero, 120);
        Assert.True(float.IsFinite(player2.Pos().X) && MathF.Abs(player2.Pos().X) < 2f, $"x {player2.Pos().X}");
        Assert.True(d2.State.IsGrounded);
        d2.Run(new Vector2(96, 0), 60);
        Assert.True(player2.Pos().X > 40f, $"x {player2.Pos().X}");

        // A shaft narrower than the 32 px capsule holds it; a wider one lets it fall through.
        foreach (var (gap, falls) in new[] { (24f, false), (40f, true) })
        {
            var a = NewApp();
            StaticBox(a, new Vector2(-(gap / 2 + 100), 10), new Vector2(200, 20));
            StaticBox(a, new Vector2(gap / 2 + 100, 10), new Vector2(200, 20));
            var pl = Controller(a, new Vector2(0, -60));
            a.Step();
            var dr = new Driver(a, pl);
            dr.Run(Vector2.Zero, 60);
            Assert.Equal(falls, pl.Pos().Y > 40f);
            a.Shutdown();
        }
        app.Shutdown();
        app2.Shutdown();
    }

    /// <summary>A wide kinematic platform (top at y = 0), a thin wall floating just above it at x = 80, the player at x = 0.</summary>
    private static (App App, Entity Platform, Entity Player, Driver Driver) PlatformBesideWall()
    {
        var app = NewApp();
        var platform = app.Body(new Vector2(0, 10), RigidBody2D.Kinematic, Collider2D.Box(new Vector2(2000, 20)));
        StaticBox(app, new Vector2(80, -52), new Vector2(8, 100)); // bottom at y = -2: the platform passes under it
        var player = Controller(app, new Vector2(0, Stand));
        app.Step();
        var d = new Driver(app, player);
        d.Run(Vector2.Zero, 5);
        Assert.Equal(platform, d.State.GroundEntity);
        return (app, platform, player, d);
    }

    [Fact]
    public void A_fast_platform_carries_the_controller_into_a_wall_not_through_it()
    {
        var (app, platform, player, d) = PlatformBesideWall();
        app.Physics().SetVelocity(platform, new Vector2(3000, 0)); // 50 px a step: past the wall's middle in one step
        for (var i = 0; i < 8; i++)
        {
            d.Tick(Vector2.Zero);
            Assert.True(player.Pos().X <= 76f - 16f + 0.6f, $"tick {i}: at {player.Pos()}");
        }
        Assert.True(d.State.IsGrounded);
        app.Shutdown();
    }

    [Fact]
    public void A_teleported_platform_is_let_go_of_instead_of_flinging_the_controller()
    {
        var (app, platform, player, d) = PlatformBesideWall();
        var before = player.Pos();
        platform.Get<Transform2D>().Position = new Vector2(1500, 10); // past the wall in one step
        d.Tick(Vector2.Zero);
        Assert.True(player.Pos().X < 60f, $"carried to {player.Pos()}");
        Assert.InRange(Vector2.Distance(before, player.Pos()), 0f, 2f);
        Assert.Equal(Vector2.Zero, d.State.PlatformVelocity);
        Assert.False(d.State.IsGrounded);
        Assert.True(d.State.JustLeftGround);
        Assert.InRange(d.State.Velocity.Length(), 0f, 100f);

        // The limit is a setting: infinity never lets go.
        var (app2, platform2, player2, d2) = PlatformBesideWall();
        player2.Get<CharacterController2D>().MaxPlatformCarry = float.PositiveInfinity;
        platform2.Get<Transform2D>().Position = new Vector2(0, 110);
        d2.Tick(Vector2.Zero);
        Assert.InRange(player2.Pos().Y, Stand + 99f, Stand + 101f);
        app.Shutdown();
        app2.Shutdown();
    }

    [Fact]
    public void A_deleted_platform_drops_the_ground_cleanly()
    {
        var (app, platform, player, d) = PlatformBesideWall();
        app.Physics().SetVelocity(platform, new Vector2(60, 0));
        d.Run(Vector2.Zero, 5);
        var before = player.Pos();
        platform.Delete();
        d.Tick(Vector2.Zero);
        Assert.False(d.State.IsGrounded);
        Assert.True(d.State.JustLeftGround);
        Assert.Equal(Vector2.Zero, d.State.PlatformVelocity);
        Assert.InRange(MathF.Abs(player.Pos().X - before.X), 0f, 0.1f);
        d.Run(Vector2.Zero, 30);
        Assert.True(player.Pos().Y > before.Y + 50f); // falls (+Y is down)
        app.Shutdown();
    }

    [Fact]
    public void Rides_moving_and_rotating_platforms()
    {
        var app = NewApp();
        var platform = app.Body(new Vector2(0, 10), RigidBody2D.Kinematic, Collider2D.Box(new Vector2(128, 20)));
        var player = Controller(app, new Vector2(0, Stand));
        app.Step();
        var d = new Driver(app, player);
        d.Run(Vector2.Zero, 5);
        Assert.Equal(platform, d.State.GroundEntity);

        app.Physics().SetVelocity(platform, new Vector2(64, -16));
        d.Run(Vector2.Zero, 60);
        var offset = player.Pos() - platform.Pos();
        Assert.InRange(offset.X, -0.5f, 0.5f);
        Assert.InRange(offset.Y, Stand - 10.6f, Stand - 9.6f);
        Assert.InRange(d.State.PlatformVelocity.X, 63f, 65f);

        app.Physics().SetVelocity(platform, new Vector2(0, 100)); // dropping faster than it would fall on its own at first
        for (var i = 0; i < 20; i++)
        {
            d.Tick(Vector2.Zero);
            Assert.True(d.State.IsGrounded);
        }

        // A turning platform carries it around its center.
        var app2 = NewApp();
        var wheel = app2.Body(new Vector2(0, 10), RigidBody2D.Kinematic, Collider2D.Box(new Vector2(320, 20)));
        var rider = Controller(app2, new Vector2(96, Stand));
        app2.Step();
        var d2 = new Driver(app2, rider);
        d2.Run(Vector2.Zero, 5);
        app2.Physics().SetAngularVelocity(wheel, 0.5f);
        d2.Run(Vector2.Zero, 30); // a quarter radian
        var expected = Vector2.Transform(new Vector2(96, Stand - 10), Matrix3x2.CreateRotation(0.25f)) + new Vector2(0, 10);
        Assert.True(Vector2.Distance(expected, rider.Pos()) < 3f, $"expected {expected}, got {rider.Pos()}");
        app.Shutdown();
        app2.Shutdown();
    }

    [Fact]
    public void Pushes_a_dynamic_box()
    {
        var (app, player, d) = Scene(new Vector2(0, Stand));
        var box = app.Box(new Vector2(64, -16), 32);
        d.Run(Vector2.Zero, 30);
        d.Run(new Vector2(64, 0), 120);
        Assert.True(box.Pos().X > 128f, $"box at {box.Pos().X}");
        Assert.True(player.Pos().X < box.Pos().X - 31f);

        var (app2, _, d2) = Scene(new Vector2(0, Stand), new CharacterController2D { PushDynamicBodies = false });
        var box2 = app2.Box(new Vector2(64, -16), 32);
        d2.Run(Vector2.Zero, 30);
        d2.Run(new Vector2(64, 0), 120);
        Assert.True(box2.Pos().X < 66f, $"box at {box2.Pos().X}");
        app.Shutdown();
        app2.Shutdown();
    }

    [Fact]
    public void Snaps_down_small_drops_only_when_enabled()
    {
        foreach (var snap in new[] { 8f, 0f })
        {
            var (app, player, d) = Scene(new Vector2(0, Stand - 6), new CharacterController2D { SnapToGround = snap });
            StaticBox(app, new Vector2(0, -3), new Vector2(128, 6)); // a 6 px shelf ending at x = 64
            d.Run(Vector2.Zero, 10);
            Assert.True(d.State.IsGrounded);
            var airborne = 0;
            for (var i = 0; i < 60; i++)
            {
                d.Tick(new Vector2(128, 0));
                if (!d.State.IsGrounded) airborne++;
            }
            Assert.True(player.Pos().X > 100f);
            if (snap > 0) Assert.Equal(0, airborne);
            else Assert.True(airborne > 0);
            app.Shutdown();
        }
    }

    [Fact]
    public void Depenetrates_when_spawned_overlapping()
    {
        var (app, player, d) = Scene(new Vector2(0, -10)); // buried 22 px in the floor
        StaticBox(app, new Vector2(26, -40), new Vector2(32, 80)); // and overlapping a wall whose face is at x = 10
        app.Step();
        app.Physics().Move(player, Vector2.Zero);
        var p = player.Pos();
        Assert.True(p.Y <= Stand + 0.1f, $"y {p.Y}");
        Assert.True(p.X <= 10 - 16f + 0.1f, $"x {p.X}");
        d.Run(Vector2.Zero, 10);
        Assert.True(d.State.IsGrounded);
        app.Shutdown();
    }

    [Fact]
    public void Does_not_tunnel_at_high_speed()
    {
        var (app, player, d) = Scene(new Vector2(0, Stand));
        StaticBox(app, new Vector2(160, -40), new Vector2(2, 80)); // 2 px thin wall
        d.Run(Vector2.Zero, 5);
        app.Physics().Move(player, new Vector2(100000, 0));
        Assert.InRange(player.Pos().X, 140f, 144f);
        app.Physics().Move(player, new Vector2(0, 100000));
        Assert.True(player.Pos().Y < -30f);
        app.Shutdown();
    }

    private static Vector2 Input(int tick) => new(MathF.Sin(tick * 0.07f) * 128, tick % 40 == 0 ? -400 : 0);

    private static (App, Entity, Driver) Course()
    {
        var (app, player, d) = Scene(new Vector2(0, -80));
        StaticBox(app, new Vector2(100, -3), new Vector2(60, 6));
        Ramp(app, -200, 25);
        StaticBox(app, new Vector2(-60, -60), new Vector2(20, 20), 0.4f);
        return (app, player, d);
    }

    [Fact]
    public void Same_inputs_give_the_same_result()
    {
        List<Vector2> Run()
        {
            var (app, player, d) = Course();
            var trail = new List<Vector2>();
            for (var i = 0; i < 240; i++)
            {
                d.Tick(Input(i));
                trail.Add(player.Pos());
            }
            app.Shutdown();
            return trail;
        }
        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Prediction_replay_reproduces_the_moves_from_position_and_state()
    {
        var (app, player, d) = Course();
        for (var i = 0; i < 60; i++) d.Tick(Input(i));
        var savedTransform = player.Get<Transform2D>();
        var savedState = player.Get<CharacterControllerState2D>();
        var savedVelocity = d.Velocity;
        var expected = new List<(Vector2, CharacterControllerState2D)>();
        for (var i = 60; i < 120; i++)
        {
            d.MoveOnly(Input(i));
            expected.Add((player.Pos(), player.Get<CharacterControllerState2D>()));
        }

        player.Get<Transform2D>() = savedTransform;
        player.Get<CharacterControllerState2D>() = savedState;
        d.Velocity = savedVelocity;
        for (var i = 60; i < 120; i++)
        {
            d.MoveOnly(Input(i), sideEffects: false);
            Assert.Equal(expected[i - 60].Item1, player.Pos());
            Assert.Equal(expected[i - 60].Item2, player.Get<CharacterControllerState2D>());
        }
        app.Shutdown();
    }

    [Fact]
    public void A_controller_under_a_link_root_moves_in_world_space_and_keeps_its_local_transform()
    {
        var app = NewApp();
        Floor(app);
        StaticBox(app, new Vector2(416, -100), new Vector2(32, 200)); // a wall whose left face is at x = 400
        var root = app.World.CreateEntity(new Transform2D(new Vector2(100, -200)) { Scale = new Vector2(2) });
        var player = app.World.CreateEntity(new Transform2D(new Vector2(0, 0)), new CharacterController2D());
        root.AddChild(player);
        app.Step();
        var d = new Driver(app, player);
        d.Run(Vector2.Zero, 90);
        Assert.True(d.State.IsGrounded);
        var world = player.WorldPosition2D();
        Assert.InRange(world.Y, Stand - 0.5f, Stand + 0.5f);
        Assert.Equal((world.Y + 200) / 2, player.Pos().Y, 3); // relative to the root, through its scale

        d.Run(new Vector2(300, 0), 120);
        world = player.WorldPosition2D();
        Assert.InRange(world.X, 380f, 384.01f); // against the wall (the capsule's radius is 16)
        Assert.Equal((world.X - 100) / 2, player.Pos().X, 2);
        app.Shutdown();
    }

    [Fact]
    public void Prediction_replay_of_a_child_controller_reproduces_its_moves()
    {
        var (app, other, _) = Course();
        other.Delete(); // the course's own (root) player
        var root = app.World.CreateEntity(new Transform2D(new Vector2(-30, -50)));
        var player = app.World.CreateEntity(new Transform2D(new Vector2(0, -60)), new CharacterController2D());
        root.AddChild(player);
        app.Step();
        var d = new Driver(app, player);
        for (var i = 0; i < 60; i++) d.Tick(Input(i));
        var savedTransform = player.Get<Transform2D>();
        var savedState = player.Get<CharacterControllerState2D>();
        var savedVelocity = d.Velocity;
        var expected = new List<(Vector2, CharacterControllerState2D)>();
        for (var i = 60; i < 120; i++)
        {
            d.MoveOnly(Input(i));
            expected.Add((player.Pos(), player.Get<CharacterControllerState2D>()));
        }
        player.Get<Transform2D>() = savedTransform;
        player.Get<CharacterControllerState2D>() = savedState;
        d.Velocity = savedVelocity;
        for (var i = 60; i < 120; i++)
        {
            d.MoveOnly(Input(i), sideEffects: false);
            Assert.Equal(expected[i - 60].Item1, player.Pos());
            Assert.Equal(expected[i - 60].Item2, player.Get<CharacterControllerState2D>());
        }
        app.Shutdown();
    }

    [Fact]
    public void Moves_allocate_nothing_in_steady_state()
    {
        var (app, player, d) = Scene(new Vector2(0, Stand));
        StaticBox(app, new Vector2(80, -50), new Vector2(32, 100));
        app.Box(new Vector2(-64, -16), 32);
        var physics = app.Physics();
        for (var i = 0; i < 50; i++) d.MoveOnly(new Vector2(i % 20 < 10 ? 128 : -128, 0));
        // Several measured windows (tests/Shared/Allocations.cs): one-time runtime work (tiering) can land in one window on
        // a busy CI runner; a real per-move allocation shows in all of them.
        Action moves = () =>
        {
            for (var i = 0; i < 500; i++)
            {
                physics.Move(player, new Vector2(i % 20 < 10 ? 3f : -3f, 1f));
                _ = physics.ControllerHits.Length;
            }
        };
        Allocations.AssertNone(moves);
        app.Shutdown();
    }

    public sealed class HitListener : Script, IScriptHandler<ControllerHit2D>
    {
        public readonly List<ControllerHit2D> Hits = [];

        public void OnEvent(in ControllerHit2D e)
        {
            Assert.Equal(Entity, e.Self);
            Hits.Add(e);
        }
    }

    [Fact]
    public void Hits_reach_scripts_on_both_entities_and_the_hit_list()
    {
        var (app, player, d) = Scene(new Vector2(0, Stand));
        var wall = StaticBox(app, new Vector2(80, -50), new Vector2(32, 100));
        app.Scripts().Running = true;
        var onPlayer = app.Scripts().Add<HitListener>(player);
        var onWall = app.Scripts().Add<HitListener>(wall);
        app.Step();
        var flags = app.Physics().Move(player, new Vector2(64, 0));
        Assert.True((flags & CollisionFlags2D.Sides) != 0);
        Assert.Contains(app.Physics().ControllerHits.ToArray(), h => h.Other == wall && h.Self == player);
        var hit = Assert.Single(onWall.Hits);
        Assert.False(hit.SelfIsController);
        Assert.Equal(player, hit.Other);
        Assert.Equal(-1f, hit.Normal.X, 3);
        Assert.Contains(onPlayer.Hits, h => h.Other == wall && h.SelfIsController);

        onWall.Hits.Clear();
        app.Physics().Move(player, new Vector2(64, 0), sideEffects: false);
        Assert.Empty(onWall.Hits);
        app.Shutdown();
    }

    /// <summary>Records every hit, and on the first one moves another controller (a re-entrant Move).</summary>
    public sealed class MovingListener : Script, IScriptHandler<ControllerHit2D>
    {
        public readonly List<ControllerHit2D> Hits = [];
        public Action? OnFirst;

        public void OnEvent(in ControllerHit2D e)
        {
            Hits.Add(e);
            var first = OnFirst;
            OnFirst = null;
            first?.Invoke();
        }
    }

    public sealed class RecordingListener : Script, IScriptHandler<ControllerHit2D>
    {
        public readonly List<ControllerHit2D> Hits = [];

        public void OnEvent(in ControllerHit2D e) => Hits.Add(e);
    }

    [Fact]
    public void A_hit_handler_that_moves_another_controller_leaves_both_moves_hits_intact()
    {
        var (app, player, _) = Scene(new Vector2(0, Stand));
        var wall = StaticBox(app, new Vector2(80, -50), new Vector2(32, 100));
        var other = Controller(app, new Vector2(1000, Stand));
        var otherWall = StaticBox(app, new Vector2(1080, -50), new Vector2(32, 100));
        app.Step();
        app.Scripts().Running = true;
        var onPlayer = app.Scripts().Add<MovingListener>(player);
        var onWall = app.Scripts().Add<RecordingListener>(wall);
        var onOther = app.Scripts().Add<RecordingListener>(other);
        var onOtherWall = app.Scripts().Add<RecordingListener>(otherWall);
        app.Step();
        // The nested move touches two things (its wall, and the floor as it presses down), more than the outer one.
        onPlayer.OnFirst = () => app.Physics().Move(other, new Vector2(64, 2));
        app.Physics().Move(player, new Vector2(64, 0));

        Assert.All(onPlayer.Hits, h => Assert.Equal(player, h.Self));
        Assert.All(onWall.Hits, h => Assert.Equal(wall, h.Self));
        Assert.All(onOther.Hits, h => Assert.Equal(other, h.Self));
        Assert.All(onOtherWall.Hits, h => Assert.Equal(otherWall, h.Self));
        Assert.Equal(wall, Assert.Single(onPlayer.Hits).Other); // once each
        Assert.Equal(player, Assert.Single(onWall.Hits).Other);
        Assert.Equal(other, Assert.Single(onOtherWall.Hits).Other);
        Assert.Equal(2, onOther.Hits.Count);
        app.Shutdown();
    }

    [Fact]
    public void Its_body_is_seen_by_raycasts_triggers_and_masks()
    {
        var app = NewApp(out var recorder);
        Floor(app);
        var player = Controller(app, new Vector2(0, Stand));
        var zone = app.Body(new Vector2(96, -32), RigidBody2D.Static, Collider2D.Box(new Vector2(32, 64)) with { IsTrigger = true });
        app.Step();
        Assert.True(app.Physics().Raycast(new Vector2(-200, -32), Vector2.UnitX, 400, out var hit));
        Assert.Equal(player, hit.Entity);

        var d = new Driver(app, player);
        d.Run(new Vector2(96, 0), 90);
        Assert.True(player.Pos().X > 130f);
        Assert.Contains(recorder.Enter, e => e.Trigger == zone && e.Other == player);

        var ghost = Controller(app, new Vector2(0, Stand - 200), new CharacterController2D { Mask = ~2u });
        app.Body(new Vector2(64, Stand - 200), RigidBody2D.Static, Collider2D.Box(new Vector2(32, 64)) with { Category = 2 });
        app.Step();
        app.Physics().Move(ghost, new Vector2(128, 0));
        Assert.True(ghost.Pos().X > 127f);
        app.Shutdown();
    }

    [Fact]
    public void Up_can_point_down_for_flipped_gravity()
    {
        var app = NewApp();
        StaticBox(app, new Vector2(0, -10), new Vector2(400, 20)); // a ceiling whose underside is at y = 0
        var player = Controller(app, new Vector2(0, 40), new CharacterController2D { Up = new Vector2(0, 1) });
        app.Step();
        for (var i = 0; i < 60; i++) app.Physics().Move(player, new Vector2(1, -3));
        var state = player.Get<CharacterControllerState2D>();
        Assert.True(state.IsGrounded);
        Assert.Equal(1f, state.GroundNormal.Y, 3);
        Assert.InRange(player.Pos().Y, 32f, 33f);
        app.Shutdown();
    }

    [Fact]
    public void Move_rejects_entities_that_are_not_controllers()
    {
        var app = NewApp();
        var plain = app.Box(Vector2.Zero);
        Assert.Throws<InvalidOperationException>(() => app.Physics().Move(plain, Vector2.UnitX));
        var both = app.World.CreateEntity(new Transform2D(), new CharacterController2D(), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(8, 8)));
        Assert.Throws<InvalidOperationException>(() => app.Physics().Move(both, Vector2.UnitX));
        app.Shutdown();
    }

    [Fact]
    public void Jump_assist_gives_coyote_time_and_buffers_presses()
    {
        var a = new JumpAssist2D();
        Assert.True(a.Update(grounded: true, pressed: true, 0.02f));
        Assert.False(a.Update(grounded: false, pressed: true, 0.02f));
        a = new JumpAssist2D();
        a.Update(true, false, 0.02f);
        Assert.True(a.Update(false, true, 0.05f));
        a = new JumpAssist2D();
        a.Update(true, false, 0.02f);
        for (var i = 0; i < 10; i++) a.Update(false, false, 0.02f);
        Assert.False(a.Update(false, true, 0.02f));
        Assert.True(a.Update(true, false, 0.02f));
    }
}
