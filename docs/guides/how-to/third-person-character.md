# A third-person character

**You'll have:** a character who walks, runs and jumps on the ground, slides along walls and climbs small steps, with a camera behind it that you can turn and zoom.

You need a 3D project called `MyGame` ([how to make one](index.md#how-they-fit-together)).

## Without code

1. In YetiEditor, open your scene in a 3D view and choose **Create > Player**.
2. The first time, the editor asks to add **Gameplay** and **3D physics**. Choose **Add and Create**: it builds, reloads and makes the player.
3. Press **Play**. WASD or the left stick walks, Shift runs, Space jumps, right-drag turns the camera and the wheel zooms.

The scene's camera got a **Follow Camera**, and the ground under the player became solid if it wasn't.

Then make it yours in the Inspector:

| To change | Look at |
|---|---|
| Speeds, jump height, how it feels in the air | **Character Mover 3D** on the player |
| Running all the time, walking with Shift | its **Runs**: Not Held |
| The body's size | **Character Controller 3D** |
| Distance, angle, first person, top-down | **Follow Camera** on the camera |
| Keys and buttons | **Window > Input** |
| The look | Delete the player's **Body** and **Visor**, and drag a model onto the player in the Hierarchy |

To replace just one part in code, such as the jump, see [Make it your own](../gameplay.md#make-it-your-own).

## With your own code

The rest of this guide writes the same character from the ground up, on Yeti's character controller and camera rig. Take this way when you want to own every line. Start from a level without the player above: the two don't mix.

## 1. Add physics

In YetiEditor, open **Packages** and add **3D physics** ([Packages](../editor.md#packages)).

Without the editor, add this to `MyGame.Shared/MyGame.Shared.csproj`, next to the other reference:

```xml
<YetiReference Include="Yeti.Physics3D" />
```

## 2. The movement

Create `MyGame.Shared/Player.cs`:

```csharp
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
```

In `MyGamePlugin.Build`, add:

```csharp
app.AddPlugin<PlayerPlugin>();
```

## 3. The camera

Create `MyGame.Client/PlayerCamera.cs`:

```csharp
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;

namespace MyGame;

/// <summary>Puts the main camera behind the player: right-drag looks around, the wheel zooms. Add it in Program.cs.</summary>
public sealed class PlayerCameraPlugin : IPlugin
{
    public void Build(App app)
    {
        // The camera pulls in when a wall is behind it. It ignores characters, or the player would push it away.
        var physics = app.Resources.Get<PhysicsWorld3D>();
        app.Resources.Get<CameraRigs>().Cast = (Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out float hit) =>
        {
            var found = physics.SphereCast(origin, direction, distance, radius, mask & ~PlayerControls.CharacterCategory, out var info);
            hit = info.Distance;
            return found;
        };
        app.AddSystem(Phase.Update, new PlayerCameraSystem(app.Resources.Get<PlayerControls>(), app.Resources.Get<InputDevices>()));
    }
}

public sealed class PlayerCameraSystem(PlayerControls controls, InputDevices devices) : GameSystem
{
    private Query<Camera3D> _cameras = null!;
    private Query<Player> _players = null!;

    protected override void OnAttach() => (_cameras, _players) = (World.Query<Camera3D>(), World.Query<Player>());

    protected override void OnUpdate()
    {
        if (App.Time.Paused || !TryFirst(_players, out var player) || !TryFirst(_cameras, out var camera)) return;
        if (!camera.Has<CameraRig>()) camera.Add(CameraRig.ThirdPerson(player) with { Yaw = 180f }); // behind a player who faces +Z
        ref var rig = ref camera.Get<CameraRig>();
        rig.Target = player;
        if (!devices.MouseCapturedByUI)
        {
            if (devices.IsMouseDown(MouseButton.Right))
            {
                rig.Yaw -= devices.Mouse.Delta.X * 0.25f;
                rig.Pitch = Math.Clamp(rig.Pitch + devices.Mouse.Delta.Y * 0.2f, -5f, 60f);
            }
            rig.Distance = Math.Clamp(rig.Distance * MathF.Pow(0.9f, devices.Mouse.Wheel), 2f, 12f);
        }
        controls.CameraYaw = rig.Yaw * MathF.PI / 180f;
    }

    private static bool TryFirst<T>(Query<T> query, out Entity entity) where T : struct, IComponent
    {
        entity = default;
        foreach (var chunk in query.Chunks)
            if (chunk.Length > 0) entity = chunk.Entities[0];
        return entity.IsAlive;
    }
}
```

In `MyGame.Client/Program.cs`, after `.AddPlugin<MyGamePlugin>()`:

```csharp
.AddPlugin<PlayerCameraPlugin>()
```

## 4. The player prefab

Create `assets/player.prefab.json`: a controller, a capsule to look at, and a white box that shows which way it faces. The entity's origin is at its feet.

```json
{
  "version": 1,
  "entities": [
    {
      "id": 1,
      "parent": 0,
      "components": {
        "MyGame.Player": { "WalkSpeed": 1.8, "RunSpeed": 4.5, "JumpSpeed": 7, "Gravity": 20 },
        "Yeti.Name": { "Value": "Player" },
        "Yeti.Physics3D.CharacterController3D": { "Shape": "Capsule", "Radius": 0.4, "Height": 1.8, "Offset": [0, 0.9, 0], "Category": 2 },
        "Yeti.Physics3D.JumpAssist3D": {},
        "Yeti.Transforms.PreviousTransform3D": {},
        "Yeti.Transforms.Transform3D": { "Position": [0, 0, 0] }
      }
    },
    {
      "id": 2,
      "parent": 1,
      "components": {
        "Yeti.Graphics.MeshRenderer": { "Mesh": "yeti:mesh/capsule?radius=0.4&height=1.8", "Material": { "Albedo": "#4DA6FFFF" } },
        "Yeti.Name": { "Value": "Body" },
        "Yeti.Transforms.Transform3D": { "Position": [0, 0.9, 0] }
      }
    },
    {
      "id": 3,
      "parent": 1,
      "components": {
        "Yeti.Graphics.MeshRenderer": { "Mesh": "yeti:mesh/cube?size=0.2", "Material": { "Albedo": "#FFFFFFFF" } },
        "Yeti.Name": { "Value": "Nose" },
        "Yeti.Transforms.Transform3D": { "Position": [0, 1.4, 0.4] }
      }
    }
  ]
}
```

## 5. The level

Press **Ctrl+R** in YetiEditor, then in `main.scene.json`:

1. Select **Ground** and add a `RigidBody3D` (Type `Static`) and a `Collider3D` (Shape `Box`, Size 20 × 1 × 20, Offset 0, -0.5, 0, so its top is at the ground).
2. Delete the **Cube**, or give it a static body and a box collider to walk around.
3. Drag `player.prefab.json` from Assets into the view, a little above the ground.
4. Tick `CastShadows` on **Sun**, and save.

Click **Build & Run**. WASD or the left stick moves, Shift walks, Space jumps, right-drag turns the camera and the wheel zooms.

## Common mistakes

- **The player falls through the ground.** The ground needs both a body and a collider. A mesh alone is only a picture.
- **The camera sits inside the player.** The controller's `Category` must be 2: the camera's cast skips that category.
- **Nothing moves in the editor's Play mode when you turn the view.** Play runs shared code only, so there's no `PlayerCamera` there and W always walks towards -Z.
- **It stutters.** The prefab needs `PreviousTransform3D`, which smooths fixed-step movement.

## Next

- [Import a model with animations](animated-model.md) to replace the capsule.
- Reference: [Character controllers](../physics.md#character-controllers), [Cameras](../cameras.md) (top-down view, objects that fade, shake) and [the fixed timestep](../ecs-basics.md#the-fixed-timestep).
