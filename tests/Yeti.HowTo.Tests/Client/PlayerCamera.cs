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
