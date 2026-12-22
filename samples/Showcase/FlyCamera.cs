using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Showcase;

/// <summary>The camera's state: where it is, where it looks, and whether it walks.</summary>
internal sealed class CameraState
{
    public Entity Camera;
    public Vector3 Position;
    public float Yaw, Pitch; // radians; yaw 0 looks down -Z
    public bool Walking;
    public float Pan; // radians per second of game time (--pan)
}

/// <summary>
/// The showcase camera: free flight (hold the right mouse button to look, WASD, Q/E down and up, Shift faster) or a walk
/// on the ground (Tab; the walking camera is a foliage interactor), with the procedural sky, fog and the M22 post stack
/// (<see cref="Post"/>).
/// </summary>
internal static class FlyCamera
{
    /// <summary>
    /// The camera's post stack (M22 S3): GTAO, auto-exposure, energy-conserving bloom and AgX, with depth of field ready
    /// (off; the panel turns it on). The exposure follows the night-to-dawn light: at night it opens up by at most
    /// 2.5 EV over the darkest reading it follows (EV -2.5), so the night stays a night, and it closes down slowly at
    /// sunrise; the meter favours the centre, so the bright sky doesn't darken the valley. M22 S4: temporal
    /// anti-aliasing (it calms the grass's shimmer) and screen-space reflections (the stream and the spheres), with
    /// their default settings, on unless the flags turn them off; the quality tier still caps them (TAA from Medium,
    /// reflections from High).
    /// </summary>
    public static PostProcess Post(ShowcaseOptions options) => new()
    {
        TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = options.Taa },
        ScreenSpaceReflections = new ScreenSpaceReflections { Enabled = options.Ssr },
        AmbientOcclusion = new AmbientOcclusion { Enabled = true, Radius = 0.8f, Intensity = 1.1f },
        AutoExposure = new AutoExposure
        {
            Enabled = true, MinEv = -2.5f, MaxEv = 4f, Compensation = 0f, SpeedUp = 1.5f, SpeedDown = 0.8f, Metering = MeteringMode.CentreWeighted,
        },
        // M24 (the human: "blurry"): energy-conserving bloom from threshold 0 blends the whole frame towards its blur, so it
        // stays faint and tight (0.04 and 1.1 before); depth of field, when switched on, keeps a few metres around the focus
        // sharp and blurs little (aperture 0.25, range 0.5 m and the default 0.012 cap before).
        Bloom = new Bloom { Enabled = true, EnergyConserving = true, Threshold = 0f, Intensity = 0.02f, Radius = 0.75f },
        ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },
        DepthOfField = new DepthOfField { AutoFocus = true, Aperture = 0.08f, FocusRange = 3f, MaxBlur = 0.006f },
    };

    public static void Add(App app, ShowcaseOptions options)
    {
        var state = app.Resources.Insert(new CameraState());
        var actions = app.Resources.Get<InputActions>();
        var walk = actions.Button("showcase.walk").Bind(Key.Tab);
        app.OnStartup(a =>
        {
            (state.Position, state.Yaw, state.Pitch) = options.View switch
            {
                "valley" => (new Vector3(-40f, 48f, 120f), -0.35f, -0.28f),
                "meadow" => (new Vector3(44f, 30f, 46f), 0.58f, -0.12f), // walking in the grass east of the village
                "sunrise" => (new Vector3(-24f, Valley.Height(-24f, 8f) + 3f, 8f), -1.45f, 0.06f), // east into the low sun (M22 S8: the mist's god rays)
                "spheres" => (new Vector3(8f, Valley.Height(8f, 30f) + 3f, 30f), 0.3f, -0.2f), // the spheres, the stream beside them
                _ => (new Vector3(1f, 13.5f, 36f), -0.55f, -0.16f),
            };
            state.Camera = a.World.CreateEntity(new Transform3D(state.Position), new Camera3D { Far = 1200f, FieldOfView = 60f },
                new Sky { SunSize = 2.2f, SunGlow = 0.6f },
                Post(options),
                new Name("Camera"));
            if (options.View == "meadow")
            {
                state.Walking = true;
                state.Camera.Add(new FoliageInteractor { Radius = 1.1f, Strength = 0.45f });
            }
        });
        state.Pan = options.Pan;
        app.AddSystem(Phase.Update, new FlyCameraSystem(state, walk, app.Resources.Get<InputDevices>(), app.Resources.Get<TerrainQueries>()), SystemOrder.Late);
    }
}

/// <summary>Moves the camera from the keyboard and mouse each frame (real time, so it flies while the clock is paused).</summary>
internal sealed class FlyCameraSystem(CameraState state, InputAction walk, InputDevices devices, TerrainQueries terrain) : GameSystem
{
    protected override void OnUpdate()
    {
        if (!state.Camera.IsAlive) return;
        if (walk.WasPressed)
        {
            state.Walking = !state.Walking;
            // Walking, the camera is the player: the grass bends away from it (M22 S7) and springs back behind it.
            if (state.Walking) state.Camera.Add(new FoliageInteractor { Radius = 1.1f, Strength = 0.45f });
            else state.Camera.Remove<FoliageInteractor>();
        }
        var dt = (float)App.Time.RealDelta;
        state.Yaw += state.Pan * (float)App.Time.Delta; // --pan: a steady turn on the game clock (fixed in --smoke-frames)
        if (devices.IsMouseDown(MouseButton.Right))
        {
            state.Yaw -= devices.Mouse.Delta.X * 0.004f;
            state.Pitch = Math.Clamp(state.Pitch - devices.Mouse.Delta.Y * 0.004f, -1.5f, 1.5f);
        }
        var rotation = Quaternion.CreateFromYawPitchRoll(state.Yaw, state.Pitch, 0f);
        var forward = Vector3.Transform(-Vector3.UnitZ, rotation);
        var right = Vector3.Transform(Vector3.UnitX, rotation);
        if (state.Walking)
        {
            forward = Vector3.Normalize(forward with { Y = 0f } + new Vector3(0, 1e-5f, 0));
            right = Vector3.Normalize(right with { Y = 0f } + new Vector3(0, 1e-5f, 0));
        }
        var move = Vector3.Zero;
        if (devices.IsKeyDown(Key.W)) move += forward;
        if (devices.IsKeyDown(Key.S)) move -= forward;
        if (devices.IsKeyDown(Key.D)) move += right;
        if (devices.IsKeyDown(Key.A)) move -= right;
        if (!state.Walking && devices.IsKeyDown(Key.E)) move += Vector3.UnitY;
        if (!state.Walking && devices.IsKeyDown(Key.Q)) move -= Vector3.UnitY;
        var speed = state.Walking ? 4f : 14f;
        if (devices.IsKeyDown(Key.LeftShift)) speed *= 3f;
        if (move.LengthSquared() > 0f) state.Position += Vector3.Normalize(move) * speed * dt;
        if (terrain.SampleHeight(state.Position, out var ground))
        {
            if (state.Walking) state.Position.Y = ground + 1.7f;
            else state.Position.Y = MathF.Max(state.Position.Y, ground + 0.5f);
        }
        ref var t = ref state.Camera.Get<Transform3D>();
        t.Position = state.Position;
        t.Rotation = rotation;
    }
}
