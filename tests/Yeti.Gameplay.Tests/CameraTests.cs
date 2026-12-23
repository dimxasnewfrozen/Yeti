using System.Numerics;
using Xunit;
using Yeti.Animation;
using Yeti.Backend;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Transforms;

namespace Yeti.Gameplay.Tests;

public class CameraTests
{
    private static World3D WithClient() => new(also: static app =>
    {
        app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 640, Height = 360, Backend = new NullBackend() }));
        app.AddPlugin(new GameplayClientPlugin());
    });

    [Fact]
    public void It_finds_the_player_goes_behind_them_and_up_on_the_stick_is_away_from_it()
    {
        using var w = WithClient();
        var player = w.Player(Vector3.Zero);
        Facing.Turn(player, Vector3.UnitX);
        var camera = w.World.CreateEntity(new Transform3D(), new Camera3D(), new FollowCamera { Smoothing = 0f });
        w.Run(0.3);
        var at = camera.WorldPosition();
        Assert.True(at.X < -5f && MathF.Abs(at.Z) < 0.1f && at.Y > 2f, at.ToString()); // behind somebody who looks towards +X
        w.App.Input.Press(Key.W);
        w.Run(1);
        Assert.InRange(player.WorldPosition().X, 1.8f, 2.05f);
        Assert.True(MathF.Abs(camera.WorldPosition().X - (player.WorldPosition().X + at.X)) < 0.1f); // it came along
    }

    [Fact]
    public void The_right_button_turns_it_the_wheel_zooms_and_limits_hold()
    {
        using var w = WithClient();
        w.Player(Vector3.Zero);
        var camera = w.World.CreateEntity(new Transform3D(), new Camera3D(), new FollowCamera { Nearest = 3, Farthest = 8 });
        w.Run(0.1);
        ref var rig = ref camera.Get<CameraRig>();
        var yaw = rig.Yaw;
        w.App.Input.MoveMouse(new Vector2(100, 100));
        w.App.Step();
        w.App.Input.MoveMouse(new Vector2(200, 100)); // without the button: nothing
        w.App.Step();
        Assert.Equal(yaw, camera.Get<CameraRig>().Yaw);
        w.App.Input.Press(MouseButton.Right).MoveMouse(new Vector2(300, 1100));
        w.App.Step();
        Assert.Equal(-20f, CameraRigMath.DeltaAngle(yaw, camera.Get<CameraRig>().Yaw), 2); // 100 px at 0.2 degrees
        Assert.Equal(70f, camera.Get<CameraRig>().Pitch);
        w.App.Input.Release(MouseButton.Right).SetAxis("zoom", 1);
        w.Run(3);
        Assert.Equal(8f, camera.Get<CameraRig>().Distance);
    }

    [Fact]
    public void Walls_push_it_in_and_characters_do_not()
    {
        using var w = WithClient();
        w.Player(Vector3.Zero);
        w.Person(new Vector3(0, 0, -2));
        w.Box(new Vector3(0, 2, -4), new Vector3(6, 6, 0.5f));
        var camera = w.World.CreateEntity(new Transform3D(), new Camera3D(), new FollowCamera { Smoothing = 0f });
        w.Run(0.3); // the player looks towards +Z, so it is on the wall's side
        Assert.InRange(camera.WorldPosition().Z, -3.75f, -3f);
    }

    [Fact]
    public void A_wall_that_fades_does_not_push_it_in()
    {
        using var w = WithClient();
        w.Player(Vector3.Zero);
        w.Box(new Vector3(0, 2, -4), new Vector3(6, 6, 0.5f)).Add(new CameraOccluder());
        var camera = w.World.CreateEntity(new Transform3D(), new Camera3D(), new FollowCamera { Smoothing = 0f });
        w.Run(0.3);
        Assert.True(camera.WorldPosition().Z < -5f, camera.WorldPosition().ToString());
    }

    [Fact]
    public void An_animation_graph_under_a_character_gets_the_parameters_its_mover_sets()
    {
        using var w = WithClient();
        var player = w.Player(Vector3.Zero);
        var model = w.World.CreateEntity(new Transform3D(), new AnimationGraphPlayer());
        player.AddChild(model);
        var statue = w.World.CreateEntity(new Transform3D(), new AnimationGraphPlayer());
        w.App.Input.Press(Key.W);
        w.Run(1);
        Assert.Equal(2f, model.Get<AnimationParameters>().GetFloat("speed"), 1);
        Assert.True(model.Get<AnimationParameters>().GetBool("grounded"));
        Assert.False(statue.Has<AnimationParameters>());
    }

    [Fact]
    public void Scattered_trees_are_no_walls()
    {
        using var w = WithClient();
        w.Player(Vector3.Zero);
        var camera = w.World.CreateEntity(new Transform3D(), new Camera3D(), new FollowCamera { Smoothing = 0f });
        w.Run(0.3);
        var free = camera.WorldPosition().Z;
        var tree = w.Box(new Vector3(0, 2, -4), new Vector3(1, 6, 1));
        tree.Add(new ScatterCollider());
        w.Run(0.3);
        Assert.Equal(free, camera.WorldPosition().Z, 0.05f);
        tree.Remove<ScatterCollider>(); // the same thing as a wall
        w.Run(0.3);
        Assert.True(camera.WorldPosition().Z > free + 1f);
    }

    [Fact]
    public void First_person_captures_the_mouse_until_escape_and_hides_the_body()
    {
        using var w = WithClient();
        var player = w.Player(Vector3.Zero);
        var body = w.World.CreateEntity(new Transform3D(), new MeshRenderer());
        player.AddChild(body);
        var camera = w.World.CreateEntity(new Transform3D(), new Camera3D(), new FollowCamera { View = FollowView.FirstPerson, Height = 1.7f, Mouse = MouseLook.Always });
        w.App.Step(3);
        var window = w.App.Get<Window>();
        Assert.True(window.MouseCaptured);
        Assert.Equal(0u, camera.Get<Camera3D>().LayerMask & (1u << body.Get<DrawOrder>().Layer));
        Assert.True(Vector3.Distance(camera.WorldPosition(), new Vector3(0, 1.7f, 0)) < 0.05f);
        w.App.Input.Tap(Key.Escape);
        w.App.Step(2);
        Assert.False(window.MouseCaptured);
        camera.Get<FollowCamera>().View = FollowView.ThirdPerson;
        w.App.Step(2);
        Assert.False(body.Has<DrawOrder>());
    }

    [Fact]
    public void In_2d_it_moves_the_camera_and_projectiles_get_a_look()
    {
        using var w = WithClient();
        var thing = w.World.CreateEntity(new Transform2D(new Vector2(300, 40)));
        var camera = w.World.CreateEntity(new Transform2D(), new Camera2D(), new FollowCamera { Target = thing, Height = 40 });
        w.App.Step(2);
        Assert.Equal(new Vector2(300, 0), camera.Get<Transform2D>().Position);
        var shot = w.World.CreateEntity(new Transform2D(), new Projectile { Velocity = Vector3.UnitX });
        w.App.Step();
        Assert.True(shot.Has<CircleShape>());
    }
}
