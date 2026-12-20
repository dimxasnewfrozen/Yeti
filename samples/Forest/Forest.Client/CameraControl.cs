using System.Numerics;
using Forest;
using Yeti;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>
/// The main camera: a <see cref="CameraRig"/> on the player, third person by default (C switches to top-down and back,
/// right-drag orbits, the wheel zooms). It collides with the terrain and rocks through physics' sphere cast, skipping
/// characters, the hut and trees: those fade instead (<see cref="CameraOccluder"/>), and the hut's roof is cut away
/// while the player is inside it. It draws the procedural sky (following the time of day), fog, SSAO, bloom and tone
/// mapping, shakes when the player is hit, and is the audio listener.
/// </summary>
internal static class CameraControl
{
    public static void Add(App app, ClientState state)
    {
        var physics = app.Resources.Get<PhysicsWorld3D>();
        const uint skip = ForestPlugin.CharacterCategory | ForestPlugin.HutCategory | ForestPlugin.TreeCategory;
        app.Resources.Get<CameraRigs>().Cast = (Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out float hit) =>
        {
            var found = physics.SphereCast(origin, direction, distance, radius, mask & ~skip, out var info);
            hit = info.Distance;
            return found;
        };
        app.OnStartup(a =>
        {
            state.Camera = a.World.CreateEntity(new Transform3D(new Vector3(0, 6, 16)), new Camera3D { Far = 900f, ClearColor = new Color(150, 180, 210) },
                new Sky { SunSize = 2.2f, SunGlow = 0.6f, FollowTimeOfDay = true },
                new PostProcess
                {
                    AmbientOcclusion = new AmbientOcclusion { Enabled = true, Radius = 0.7f, Intensity = 1.1f }, // GTAO (M22)
                    Bloom = new Bloom { Enabled = true, Threshold = 0.95f, Intensity = 0.45f, Radius = 1.1f },
                    ToneMapping = new ToneMapping { Mode = ToneMapper.Aces, Exposure = 1.05f },
                    ColorGrading = new ColorGrading { Enabled = true, Saturation = 1.08f, Vignette = 0.22f },
                },
                new CameraShake { Seed = 7 });
            state.Camera.AddTag<Yeti.Scenes.Persistent>();
            state.Camera.AddTag<AudioListener>();
        });
        var toggle = app.Resources.Get<InputActions>().Button("forest.camera").Bind(Key.C).Bind(GamepadButton.RightFaceRight);
        app.AddSystem(Phase.Update, new CameraControlSystem(app.Resources.Get<ForestGame>(), state, toggle, app.Resources.Get<CombatFeed>()), SystemOrder.Late + 30);
    }
}

/// <summary>Points the rig at the player (again after a reload), switches presets, orbits and zooms, shakes on hits, and handles the --view presets.</summary>
internal sealed class CameraControlSystem(ForestGame game, ClientState state, InputAction toggle, CombatFeed feed) : GameSystem
{
    private Entity _target;
    private long _seen;

    protected override void OnUpdate()
    {
        var camera = state.Camera;
        if (!camera.IsAlive) return;
        if (state.Options.View == "overview")
        {
            // A fixed view high over the clearing, looking north-east across the forest to the mountains.
            camera.Get<Transform3D>() = new Transform3D(new Vector3(-70, 75, 110), Quaternion.CreateFromYawPitchRoll(-0.6f, -0.32f, 0));
            return;
        }
        var player = game.Player;
        if (!player.IsAlive) return;
        if (player != _target || !camera.Has<CameraRig>())
        {
            _target = player;
            var rig = state.TopDown ? TopDown(player) : ThirdPerson(player);
            rig.Yaw = camera.Has<CameraRig>() ? camera.Get<CameraRig>().Yaw : 20f; // behind the player, who starts facing -Z
            if (camera.Has<CameraRig>()) camera.Get<CameraRig>() = rig;
            else camera.Add(rig);
        }
        ref var r = ref camera.Get<CameraRig>();
        if (toggle.WasPressed && !state.MenuOpen) state.TopDown = !state.TopDown;
        if (state.TopDown != r.Pitch >= 45f) // the flag changed (the key, or the smoke flow): switch presets, keep the yaw
        {
            var yaw = r.Yaw;
            r = state.TopDown ? TopDown(player) : ThirdPerson(player);
            r.Yaw = yaw;
        }
        var devices = Resources.Get<InputDevices>();
        if (!state.MenuOpen && !devices.MouseCapturedByUI)
        {
            if (devices.IsMouseDown(MouseButton.Right))
            {
                r.Yaw -= devices.Mouse.Delta.X * 0.25f;
                if (!state.TopDown) r.Pitch = Math.Clamp(r.Pitch + devices.Mouse.Delta.Y * 0.2f, -5f, 40f);
            }
            if (devices.Mouse.Wheel != 0)
                r.Distance = state.TopDown ? Math.Clamp(r.Distance * MathF.Pow(0.9f, devices.Mouse.Wheel), 8f, 30f)
                    : Math.Clamp(r.Distance * MathF.Pow(0.9f, devices.Mouse.Wheel), 2.5f, 12f);
        }
        // A shake when the player is hit.
        for (; _seen < feed.Count; _seen++)
            if (feed.TryGet(_seen, out var hit) && hit.Victim == player && camera.Has<CameraShake>()) camera.Get<CameraShake>().AddTrauma(hit.Killed ? 0.8f : 0.45f);
    }

    public static CameraRig ThirdPerson(Entity player)
    {
        var rig = CameraRig.ThirdPerson(player);
        rig.Distance = 5.5f;
        rig.Pitch = 14f;
        rig.TargetOffset = new Vector3(0, 1.5f, 0);
        rig.LookAhead = 0.1f;
        return rig;
    }

    public static CameraRig TopDown(Entity player)
    {
        var rig = CameraRig.TopDown(player);
        rig.Distance = 16f;
        rig.Pitch = 58f;
        return rig;
    }
}

/// <summary>
/// The keys and gamepad, turned into the player's <see cref="PlayerInput"/> each fixed step, relative to where the
/// camera looks. Off while a menu is open or the smoke flow drives the player.
/// </summary>
internal static class Controls
{
    public static void Add(App app, ClientState state)
    {
        var actions = app.Resources.Get<InputActions>();
        var controls = new PlayerControls(
            // The stick is the second binding, so the settings screen's second column is the gamepad's for every action.
            actions.Vector2("forest.move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left).BindKeys(Key.Left, Key.Right, Key.Up, Key.Down),
            actions.Button("forest.jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown),
            actions.Button("forest.walk").Bind(Key.LeftShift),
            actions.Button("forest.attack").Bind(MouseButton.Left).Bind(GamepadButton.RightFaceLeft),
            actions.Button("forest.interact").Bind(Key.E).Bind(GamepadButton.RightFaceUp),
            actions.Button("forest.fast-time").Bind(Key.T));
        app.Resources.Insert(controls);
        app.AddSystem(Phase.FixedUpdate, new PlayerControlSystem(app.Resources.Get<ForestGame>(), state, controls), SystemOrder.BeforePhysics - 60);
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() => app.Resources.Get<DayClock>().Fast = controls.FastTime.IsDown));
    }
}

/// <summary>The player's input actions.</summary>
internal sealed record PlayerControls(InputAction Move, InputAction Jump, InputAction Walk, InputAction Attack, InputAction Interact, InputAction FastTime);

/// <summary>Writes the player's input from the controls, in camera space (W is away from the camera).</summary>
internal sealed class PlayerControlSystem(ForestGame game, ClientState state, PlayerControls controls) : GameSystem
{
    protected override void OnUpdate()
    {
        if (state.Scripted || !game.Player.IsAlive) return;
        ref var input = ref game.Player.Get<PlayerInput>();
        if (state.MenuOpen || state.InventoryOpen)
        {
            input = default;
            return;
        }
        var yaw = state.Camera.IsAlive && state.Camera.Has<CameraRig>() ? state.Camera.Get<CameraRig>().Yaw * (MathF.PI / 180f) : 0f;
        var forward = new Vector2(-MathF.Sin(yaw), -MathF.Cos(yaw));
        var right = new Vector2(MathF.Cos(yaw), -MathF.Sin(yaw));
        var stick = controls.Move.Vector;
        input.Move = right * stick.X - forward * stick.Y;
        input.Walk = controls.Walk.IsDown;
        input.Jump |= controls.Jump.WasPressedFixed;
        input.Attack |= controls.Attack.WasPressedFixed && !Resources.Get<InputDevices>().MouseCapturedByUI;
        input.Interact |= controls.Interact.WasPressedFixed;
    }
}
