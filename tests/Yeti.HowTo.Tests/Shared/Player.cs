using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Transforms;

namespace MyGame;

/// <summary>Marks the player and holds its tuning. Edit the values in the Inspector.</summary>
public struct Player : IComponent
{
    public float WalkSpeed, RunSpeed, JumpSpeed, Gravity;
    [Transient] public Vector3 Velocity; // runtime state, not saved in the scene

    public Player() => (WalkSpeed, RunSpeed, JumpSpeed, Gravity) = (1.8f, 4.5f, 7f, 20f);
}

/// <summary>What the player presses, and where the camera looks. A resource the client's camera writes to.</summary>
public sealed class PlayerControls(InputActions actions)
{
    public const uint CharacterCategory = 2; // a collision category of their own, so rays can skip characters

    public InputAction Move { get; } = actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left);
    public InputAction Jump { get; } = actions.Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
    public InputAction Walk { get; } = actions.Button("walk").Bind(Key.LeftShift);
    public float CameraYaw { get; set; } // radians
}

/// <summary>Moves the player relative to the camera, once per fixed step.</summary>
public sealed class PlayerMoveSystem(PlayerControls controls, PhysicsWorld3D physics) : QuerySystem<Transform3D, Player, JumpAssist3D>
{
    protected override void OnUpdate()
    {
        var forward = new Vector3(-MathF.Sin(controls.CameraYaw), 0, -MathF.Cos(controls.CameraYaw));
        var right = new Vector3(-forward.Z, 0, forward.X);
        var stick = controls.Move.Vector; // y points down: W gives -1
        var direction = right * stick.X - forward * stick.Y;
        if (direction.LengthSquared() > 1f) direction = Vector3.Normalize(direction);

        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref var player = ref chunk.Span2[i];
                entity.TryGet<CharacterControllerState3D>(out var state); // what the last move found

                var walk = direction * (controls.Walk.IsDown ? player.WalkSpeed : player.RunSpeed);
                var fall = state.IsGrounded ? 0f : player.Velocity.Y - player.Gravity * Delta;
                if (chunk.Span3[i].Update(state.IsGrounded, controls.Jump.WasPressedFixed, Delta)) fall = player.JumpSpeed;
                player.Velocity = walk with { Y = fall };

                var touched = physics.Move(entity, player.Velocity * Delta);
                if ((touched & CollisionFlags3D.Above) != 0 && fall > 0) player.Velocity.Y = 0; // bumped a ceiling

                if (walk.LengthSquared() < 0.01f) continue;
                var facing = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(walk.X, walk.Z), 0, 0);
                ref var rotation = ref chunk.Span1[i].Rotation;
                rotation = Quaternion.Slerp(rotation, facing, 1f - MathF.Exp(-12f * Delta)); // turn smoothly
            }
    }
}

/// <summary>Add it in MyGamePlugin.Build.</summary>
public sealed class PlayerPlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddPlugin<Physics3DPlugin>();
        var controls = app.Resources.GetOrInsert(() => new PlayerControls(app.Resources.Get<InputActions>()));
        // The default order is after the physics step, so moving platforms carry the player without lag.
        app.AddSystem(Phase.FixedUpdate, new PlayerMoveSystem(controls, app.Resources.Get<PhysicsWorld3D>()));
    }
}
