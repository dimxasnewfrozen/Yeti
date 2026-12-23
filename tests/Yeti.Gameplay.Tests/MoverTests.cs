using System.Numerics;
using Xunit;
using Yeti.Animation;
using Yeti.Input;
using Yeti.Physics2D;
using Yeti.Physics3D;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Gameplay.Tests;

public class MoverTests
{
    [Fact]
    public void A_player_walks_with_the_standard_keys_and_runs_with_shift()
    {
        using var w = new World3D();
        var player = w.Player(Vector3.Zero);
        w.App.Input.Press(Key.W);
        w.Run(1);
        Assert.InRange(-player.WorldPosition().Z, 1.8f, 2.05f); // 2 m/s, away from a camera that looks towards -Z
        Assert.InRange(player.Get<CharacterSpeed>().Value, 1.99f, 2.01f);
        w.App.Input.Press(Key.LeftShift);
        w.Run(0.5);
        Assert.InRange(player.Get<CharacterSpeed>().Value, 4.99f, 5.01f);
        w.App.Input.Release(Key.W);
        w.Run(0.5);
        Assert.Equal(0f, player.Get<CharacterSpeed>().Value, 2);
        Assert.InRange(Facing.Of(player).Z, -1.001f, -0.999f); // it turned to where it went
    }

    [Fact]
    public void Movement_follows_the_camera_and_can_be_kept_to_left_and_right()
    {
        using var w = new World3D();
        var player = w.Player(Vector3.Zero);
        w.Run(0.1);
        player.Get<CharacterInput>().ViewYaw = 90f; // the camera looks towards -X
        w.App.Input.Press(Key.W);
        w.Run(1);
        var at = player.WorldPosition();
        Assert.True(at.X < -1.7f && MathF.Abs(at.Z) < 0.05f, at.ToString());

        player.Get<PlayerControl>().Directions = MoveDirections.LeftRight;
        w.Run(0.5);
        at = player.WorldPosition();
        w.Run(0.5);
        Assert.Equal(at.X, player.WorldPosition().X, 3);
    }

    [Fact]
    public void It_jumps_as_high_as_it_says_and_announces_the_jump_and_the_landing()
    {
        using var w = new World3D();
        var player = w.Player(Vector3.Zero);
        w.Run(0.2);
        w.App.Input.Tap(Key.Space);
        var top = 0f;
        var jumps = 0;
        var landings = new List<Landed>();
        for (var i = 0; i < 90; i++)
        {
            w.App.StepFixed(1);
            top = MathF.Max(top, player.WorldPosition().Y);
            jumps += w.Events.Step<Jumped>().Length;
            landings.AddRange(w.Events.Step<Landed>());
        }
        Assert.InRange(top, 1.1f, 1.3f);
        Assert.Equal(1, jumps);
        Assert.Equal(player, Assert.Single(landings).Subject);
        Assert.InRange(landings[0].Speed, 5f, 8f);
    }

    [Fact]
    public void A_jump_counts_just_after_leaving_a_ledge_and_just_before_landing()
    {
        using var w = new World3D();
        w.Box(new Vector3(0, 2.5f, 0), new Vector3(2, 1, 2)); // a ledge at 3
        var late = w.Person(new Vector3(0, 3, 0));
        w.Run(0.2);
        late.Get<CharacterInput>().Move = new Vector2(1, 0);
        while (late.Get<CharacterControllerState3D>().IsGrounded) w.App.StepFixed(1);
        w.App.StepFixed(3); // 0.05 s in the air
        late.Get<CharacterInput>().Jump = true;
        w.App.StepFixed(1);
        Assert.True(late.Get<CharacterMotion3D>().Velocity.Y > 6f);

        var early = w.Person(new Vector3(10, 1, 0));
        while (early.WorldPosition().Y > 0.4f) w.App.StepFixed(1);
        early.Get<CharacterInput>().Jump = true; // not on the ground yet
        Assert.Single(w.Run<Jumped>(0.3), e => e.Subject == early);

        late.Get<CharacterMover3D>().LateJump = 0f;
        early.Get<CharacterMover3D>().JumpHeight = 0f; // can't jump at all
        early.Get<CharacterInput>().Jump = true;
        Assert.DoesNotContain(w.Run<Jumped>(1), e => e.Subject == early);
    }

    [Fact]
    public void It_walks_up_slopes_and_steps_and_not_up_walls()
    {
        using var w = new World3D();
        w.World.CreateEntity(new Transform3D(new Vector3(6, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 9)), RigidBody3D.Static, Collider3D.Box(new Vector3(8, 0.4f, 4))); // 20 degrees
        w.Box(new Vector3(0, 0.1f, 14), new Vector3(4, 0.2f, 20));
        w.Box(new Vector3(-6, 2, 0), new Vector3(1, 4, 4));
        var slope = w.Person(Vector3.Zero);
        var step = w.Person(new Vector3(0, 0, 2));
        var wall = w.Person(new Vector3(-2, 0, 0));
        w.Run(0.1);
        slope.Get<CharacterInput>().Move = new Vector2(1, 0);
        step.Get<CharacterInput>().Move = new Vector2(0, 1);
        wall.Get<CharacterInput>().Move = new Vector2(-1, 0);
        w.Run(4.5);
        Assert.True(slope.WorldPosition().Y > 0.8f, $"{slope.WorldPosition()}");
        Assert.InRange(step.WorldPosition().Y, 0.15f, 0.25f);
        Assert.InRange(wall.WorldPosition().X, -5.2f, -5f);
    }

    [Fact]
    public void It_sets_the_animation_parameters_on_itself_or_on_the_model_under_it()
    {
        using var w = new World3D();
        var person = w.Person(Vector3.Zero);
        var model = w.World.CreateEntity(new Transform3D(), new AnimationParameters());
        person.AddChild(model);
        w.Run(0.2);
        person.Get<CharacterInput>().Move = new Vector2(1, 0);
        w.Run(0.5);
        ref var parameters = ref model.Get<AnimationParameters>();
        Assert.Equal(2f, parameters.GetFloat("speed"), 2);
        Assert.True(parameters.GetBool("grounded"));
        person.Get<CharacterInput>().Jump = true;
        w.App.StepFixed(2);
        Assert.False(model.Get<AnimationParameters>().GetBool("grounded"));
        Assert.Equal(1, model.Get<AnimationParameters>().GetInt("jump"));
    }

    // ---------------------------------------------------------------- made your own

    private sealed class DoubleJump : MoveRules3D
    {
        public override bool Jumps(in MoveStep3D step, ref CharacterMotion3D motion) =>
            base.Jumps(step, ref motion) || (step.Input.Jump && !step.Ground.IsGrounded && motion.Jumps < 2);
    }

    [Fact]
    public void A_game_can_replace_the_jump_turn_one_character_off_or_leave_movement_out()
    {
        using var w = new World3D(also: static app => app.Resources.Insert<MoveRules3D>(new DoubleJump()));
        var person = w.Person(Vector3.Zero);
        var off = w.Person(new Vector3(5, 0, 0), new CharacterMover3D { Enabled = false });
        w.Run(0.2);
        person.Get<CharacterInput>().Jump = true;
        w.Run(0.3);
        person.Get<CharacterInput>().Jump = true;
        w.App.StepFixed(1);
        Assert.Equal(2, person.Get<CharacterMotion3D>().Jumps);
        Assert.True(person.Get<CharacterMotion3D>().Velocity.Y > 6f);
        person.Get<CharacterInput>().Jump = true; // no third
        w.App.StepFixed(5);
        Assert.Equal(2, person.Get<CharacterMotion3D>().Jumps);

        var before = off.WorldPosition();
        off.Get<CharacterInput>().Move = new Vector2(1, 0);
        w.Run(0.5);
        Assert.Equal(before, off.WorldPosition());

        using var none = new World3D(new GameplayConfig { Movement = false });
        var still = none.Player(Vector3.Zero);
        none.App.Input.Press(Key.W);
        none.Run(0.5);
        Assert.Equal(new Vector2(0, -1), still.Get<CharacterInput>().Move); // the input is there for a system of your own
        Assert.Equal(0f, still.WorldPosition().Z);
    }

    // ---------------------------------------------------------------- 2D

    private static TestApp Flat(out Entity floor)
    {
        var app = TestApp.Create(static a =>
        {
            a.AddPlugin(new Physics2DPlugin());
            a.AddPlugin(new GameplayPlugin(new GameplayConfig()));
            a.AddPlugin(new GameplayPhysics2DPlugin());
        });
        floor = app.World.CreateEntity(new Transform2D(new Vector2(0, 50)), RigidBody2D.Static, Collider2D.Box(new Vector2(4000, 100))); // its top is at 0
        app.StepFixed(1);
        return app;
    }

    [Fact]
    public void In_2d_a_platformer_character_runs_jumps_and_turns_around()
    {
        using var app = Flat(out _);
        var player = app.World.CreateEntity(new Transform2D(new Vector2(0, -33)), new CharacterMover2D(), new PlayerControl());
        app.StepFixed(10);
        app.Input.Press(Key.A);
        app.StepFixed(60);
        Assert.InRange(player.WorldPosition2D().X, -265f, -230f);
        Assert.Equal(-1f, player.Get<Transform2D>().Scale.X);
        app.Input.Release(Key.A).Tap(Key.Space);
        var top = 0f;
        for (var i = 0; i < 60; i++)
        {
            app.StepFixed(1);
            top = MathF.Min(top, player.WorldPosition2D().Y);
        }
        Assert.InRange(-top - 33f, 90f, 105f);
    }

    [Fact]
    public void In_2d_from_above_there_is_no_gravity()
    {
        using var app = Flat(out _);
        var player = app.World.CreateEntity(new Transform2D(new Vector2(0, -500)), new CharacterMover2D { Style = MoveStyle2D.TopDown, Faces = MoverFacing2D.Rotate }, new PlayerControl());
        app.StepFixed(30);
        Assert.Equal(-500f, player.WorldPosition2D().Y);
        app.Input.Press(Key.S);
        app.StepFixed(30);
        Assert.InRange(player.WorldPosition2D().Y, -400f, -370f);
        Assert.Equal(MathF.PI / 2, player.Get<Transform2D>().Rotation, 3);
    }
}
