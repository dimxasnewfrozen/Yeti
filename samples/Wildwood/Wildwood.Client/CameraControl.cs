using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Transforms;

namespace Wildwood.Client;

/// <summary>Client-only state the modules share.</summary>
internal sealed class ClientState
{
    /// <summary>The level's camera (found by its <see cref="HuntCamera"/>).</summary>
    public Entity Camera;

    /// <summary>The autopilot drives the hunter (the smoke flow): the keys don't, and the camera follows its aim.</summary>
    public bool Scripted;

    /// <summary>Where the camera looks (world yaw and pitch in radians, the <see cref="Placement.Direction"/> convention).</summary>
    public float LookYaw, LookPitch = StartPitch;

    /// <summary>The pitch a hunt starts with (radians): a little down.</summary>
    public const float StartPitch = -0.12f;

    /// <summary><c>--view hunter|stag|aim</c>: a close look at the hunter, the stag, or the hunter drawing the bow, from the front (screenshots, checks).</summary>
    public string? View;

    /// <summary><c>--view-distance D</c>: the close look's distance (m).</summary>
    public float ViewDistance;

    /// <summary>Developer A/B switches (<c>--no-woods</c>, <c>--no-undergrowth</c>): leave a part of the look out.</summary>
    public bool NoWoods, NoUndergrowth;

    /// <summary>The golden shot's camera (<c>--golden</c>): the level's camera stands there and the HUD is hidden.</summary>
    public Entity Shot;
}

/// <summary>
/// The camera: the level's camera entity (<see cref="HuntCamera"/>, <see cref="Camera3D"/>, sky, post) gets a
/// <see cref="CameraRig"/> on the hunter. The mouse (right button held, or always while aiming) and the right stick look
/// around; raising the bow pulls the camera in over the right shoulder and narrows the view as the draw tightens. Once
/// the creature is down, the rig moves to it and slowly orbits. It collides with the terrain and rocks through physics,
/// skipping characters and trees.
/// </summary>
internal static class CameraControl
{
    public static void Add(App app, ClientState state)
    {
        var physics = app.Resources.Get<PhysicsWorld3D>();
        const uint skip = HuntPlugin.CharacterCategory | HuntPlugin.TreeCategory;
        app.Resources.Get<CameraRigs>().Cast = (Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out float hit) =>
        {
            var found = physics.SphereCast(origin, direction, distance, radius, mask & ~skip, out var info);
            hit = info.Distance;
            return found;
        };
        var look = app.Resources.Get<InputActions>().Vector2("wildwood.look").BindStick(GamepadStick.Right);
        app.AddSystem(Phase.Update, new HuntCameraSystem(app.Resources.Get<HuntState>(), state, app.Resources.Get<DevState>(), look), SystemOrder.Late + 30);
    }
}

/// <summary>Points the rig at the hunter (or the fallen creature), looks around, and frames the aim.</summary>
internal sealed class HuntCameraSystem(HuntState hunt, ClientState state, DevState dev, InputAction look) : GameSystem
{
    private float _endYaw;
    private int _generation;

    protected override void OnUpdate()
    {
        if (_generation != hunt.Generation) (_generation, state.LookYaw, state.LookPitch) = (hunt.Generation, 0f, ClientState.StartPitch); // a new hunt
        var camera = state.Camera;
        if (!camera.IsAlive || !camera.Has<HuntCamera>())
        {
            state.Camera = camera = default;
            foreach (var chunk in World.Query<HuntCamera>().Chunks)
                if (chunk.Length > 0) state.Camera = camera = chunk.Entities[0];
            if (!camera.IsAlive) return;
        }
        var pan = dev.Options.Pan * (float)App.Time.Delta; // --pan: a steady turn on the game clock
        if (state.Shot.IsAlive)
        {
            // A golden shot: the camera stands where the shot's data says.
            ref var place = ref state.Shot.Get<Transform3D>();
            if (pan != 0f) place.Rotation = Quaternion.Normalize(Quaternion.Concatenate(place.Rotation, Quaternion.CreateFromYawPitchRoll(pan, 0f, 0f)));
            ref var at = ref camera.Get<Transform3D>();
            (at.Position, at.Rotation) = (place.Position, place.Rotation);
            camera.Get<Camera3D>().FieldOfView = state.Shot.Get<GoldenShot>().FieldOfView;
            return;
        }
        var hunter = hunt.Hunter;
        if (!hunter.IsAlive) return;
        var tune = camera.Get<HuntCamera>();
        var dt = (float)App.Time.RealDelta;
        var aiming = hunter.TryGet<Hunter>(out var h) && h.Aiming;

        // Looking around: the mouse (right button, or while aiming) and the right stick; the autopilot follows its aim.
        if (state.Scripted)
        {
            if (aiming) (state.LookYaw, state.LookPitch) = (h.AimYaw, h.AimPitch);
            else if (hunter.TryGet<HunterInput>(out var input) && input.Move.LengthSquared() > 0.01f)
                state.LookYaw = Turn(state.LookYaw, MathF.Atan2(input.Move.X, input.Move.Y), 2.5f * dt);
        }
        else
        {
            var devices = Resources.Get<InputDevices>();
            if (!dev.Open && !devices.MouseCapturedByUI && devices.IsMouseDown(MouseButton.Right))
            {
                state.LookYaw -= devices.Mouse.Delta.X * tune.MouseSensitivity * (MathF.PI / 180f);
                state.LookPitch -= devices.Mouse.Delta.Y * tune.MouseSensitivity * (MathF.PI / 180f);
            }
            var stick = look.Vector;
            state.LookYaw -= stick.X * 2.4f * dt;
            state.LookPitch -= stick.Y * 1.6f * dt;
        }
        state.LookYaw += pan;
        state.LookPitch = Math.Clamp(state.LookPitch, -tune.LookDown * (MathF.PI / 180f), tune.LookUp * (MathF.PI / 180f));

        var fallen = hunt.Phase >= HuntPhase.Fallen && hunt.Creature.IsAlive;
        var target = fallen || state.View == "stag" ? hunt.Creature : hunter;
        var close = state.View is "hunter" or "stag" or "aim";
        if (!target.IsAlive) return;
        if (!camera.Has<CameraRig>() || camera.Get<CameraRig>().Target != target)
        {
            var fresh = CameraRig.ThirdPerson(target);
            fresh.PositionSmoothing = fallen ? 0.6f : fresh.PositionSmoothing;
            if (camera.Has<CameraRig>()) camera.Get<CameraRig>() = fresh;
            else camera.Add(fresh);
            _endYaw = state.LookYaw;
        }
        ref var rig = ref camera.Get<CameraRig>();
        ref var cam = ref camera.Get<Camera3D>();
        if (close)
        {
            // From the front, a little to the side: the camera looks back along the target's facing.
            rig.Yaw = Placement.WorldYaw(target) * (180f / MathF.PI) + 25f;
            rig.Pitch = 8f;
            rig.Distance = state.ViewDistance > 0f ? state.ViewDistance : state.View == "stag" ? 5f : 3.2f;
            rig.TargetOffset = new Vector3(0, state.View == "stag" ? 1f : 1.1f, 0);
            return;
        }
        if (fallen)
        {
            // The end shot: low and close on the creature, slowly circling.
            _endYaw += tune.EndOrbitSpeed * (MathF.PI / 180f) * dt;
            rig.Yaw = (_endYaw - MathF.PI) * (180f / MathF.PI);
            rig.Pitch = 12f;
            rig.Distance = tune.EndDistance;
            rig.TargetOffset = new Vector3(0, 0.6f, 0);
            cam.FieldOfView = tune.FieldOfView;
            return;
        }
        // CameraRig's yaw looks down -Z at 0 (degrees); its pitch is the height above the horizon.
        rig.Yaw = (state.LookYaw - MathF.PI) * (180f / MathF.PI);
        rig.Pitch = -state.LookPitch * (180f / MathF.PI);
        var right = new Vector3(MathF.Cos(state.LookYaw), 0, -MathF.Sin(state.LookYaw)) * -1f;
        var blend = aiming ? 1f : 0f;
        rig.Distance = Lerp(tune.Distance, tune.AimDistance, blend);
        rig.TargetOffset = new Vector3(0, Lerp(tune.TargetHeight, tune.AimTargetHeight, blend), 0) + right * Lerp(tune.Shoulder, tune.AimShoulder, blend);
        var fov = aiming ? Lerp(tune.FieldOfView, tune.AimFieldOfView, h.Draw) : tune.FieldOfView;
        cam.FieldOfView += (fov - cam.FieldOfView) * (1f - MathF.Exp(-10f * dt));
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static float Turn(float from, float to, float max)
    {
        var d = MathF.IEEERemainder(to - from, MathF.Tau);
        return from + Math.Clamp(d, -max, max);
    }
}

/// <summary>The keys and gamepad, turned into the hunter's <see cref="HunterInput"/> each fixed step, relative to the camera.</summary>
internal static class Controls
{
    public static void Add(App app, ClientState state)
    {
        var actions = app.Resources.Get<InputActions>();
        var keys = new HunterKeys(
            actions.Vector2("wildwood.move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left).BindKeys(Key.Left, Key.Right, Key.Up, Key.Down),
            actions.Button("wildwood.walk").Bind(Key.LeftShift).Bind(GamepadButton.LeftThumb),
            actions.Button("wildwood.aim").Bind(MouseButton.Right).Bind(GamepadButton.LeftTrigger2),
            actions.Button("wildwood.draw").Bind(MouseButton.Left).Bind(GamepadButton.RightTrigger2),
            actions.Button("wildwood.restart").Bind(Key.R).Bind(GamepadButton.MiddleRight));
        app.AddSystem(Phase.FixedUpdate, new HunterControlSystem(app.Resources.Get<HuntState>(), state, app.Resources.Get<DevState>(), keys), SystemOrder.BeforePhysics - 60);
    }
}

/// <summary>The hunter's input actions.</summary>
internal sealed record HunterKeys(InputAction Move, InputAction Walk, InputAction Aim, InputAction Draw, InputAction Restart);

/// <summary>Writes the hunter's input from the keys, in camera space (W is away from the camera); R restarts at the end.</summary>
internal sealed class HunterControlSystem(HuntState hunt, ClientState state, DevState dev, HunterKeys keys) : GameSystem
{
    protected override void OnUpdate()
    {
        if (hunt.Phase == HuntPhase.End && keys.Restart.WasPressedFixed) hunt.RestartRequested = true;
        if (!hunt.Hunter.IsAlive || !hunt.Hunter.Has<HunterInput>()) return;
        ref var input = ref hunt.Hunter.Get<HunterInput>();
        if (state.View == "aim")
        {
            // --view aim: the bow raised and drawn where the hunter faces (a check of the bow in the hand).
            (input.Aim, input.Draw, input.AimYaw, input.AimPitch) = (true, hunt.Hunter.Get<Hunter>().Draw < 0.9f, Placement.WorldYaw(hunt.Hunter), 0f);
            return;
        }
        if (state.Scripted) return;
        var yaw = state.LookYaw;
        var forward = new Vector2(MathF.Sin(yaw), MathF.Cos(yaw));
        var right = new Vector2(-MathF.Cos(yaw), MathF.Sin(yaw));
        var stick = keys.Move.Vector;
        input.Move = right * stick.X - forward * stick.Y;
        input.Walk = keys.Walk.IsDown;
        input.Aim = keys.Aim.IsDown && !dev.Open; // the open developer panel has the mouse: the bow comes down without loosing
        input.Draw = keys.Draw.IsDown && !dev.Open && !Resources.Get<InputDevices>().MouseCapturedByUI;
        // Aim where the camera looks: from the bow at the point the camera's centre ray meets (or 120 m out).
        var aimDirection = Placement.Direction(state.LookYaw, state.LookPitch);
        if (state.Camera.IsAlive)
        {
            var eye = state.Camera.WorldPosition();
            var physics = Resources.Get<PhysicsWorld3D>();
            var point = physics.Raycast(eye, aimDirection, 120f, ~HuntPlugin.CharacterCategory, out var hit) ? hit.Point : eye + aimDirection * 120f;
            var origin = hunt.Hunter.WorldPosition() + Vector3.Transform(hunt.Tuning.ArrowOrigin, Quaternion.CreateFromYawPitchRoll(state.LookYaw, 0, 0));
            var d = point - origin;
            if (d.LengthSquared() > 1f) aimDirection = Vector3.Normalize(d);
        }
        input.AimYaw = MathF.Atan2(aimDirection.X, aimDirection.Z);
        input.AimPitch = MathF.Asin(Math.Clamp(aimDirection.Y, -1f, 1f));
    }
}
