using System.Numerics;
using Microsoft.Extensions.Logging;
using Sandbox3D;
using Yeti;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Physics3D;
using Yeti.Surfaces;
using Yeti.Transforms;

/// <summary>
/// M18 phase B in the 3D sandbox, each behind a flag so the default scene stays as it was.
/// <list type="bullet">
/// <item><c>--cam-rig</c>: the main camera becomes a <see cref="CameraRig"/> on the hero, who starts inside a small hut.
/// The hut's walls fade (<see cref="CameraOccluder"/>) when they come between the camera and the hero, and its roof is
/// cut away while the hero is inside (<see cref="OccluderVolume"/>, group 1). B switches third person / top-down
/// (<c>--top-down</c> starts there), right-drag orbits, the wheel zooms, J shakes the camera. Collision uses physics'
/// sphere cast, skipping the characters and the hut (whose walls fade instead).</item>
/// <item><c>--trails</c>: a blade trail on the walking robot's right hand (<see cref="Trail.Blade"/> on a bone), and a
/// camera-facing streak on the goal fountain's emitter.</item>
/// <item><c>--ambience</c>: a forest ambience over the whole ground (a wind loop and bird sprinkles), a quieter room
/// inside the hut that covers it (higher priority), and a small-room reverb there; the sounds are generated at startup.
/// The zones' gains show above the help bar.</item>
/// <item><c>--profiler</c>: turns the frame profiler on (the F1 overlay lists the costliest systems), and saves a Chrome
/// trace of 120 frames to <c>sandbox3d-profile.json</c>.</item>
/// </list>
/// </summary>
internal static class CamFx
{
    public const uint HutCategory = 1u << 4;
    public static readonly Vector3 HutCenter = new(-9f, 0f, -7f);
    public static readonly Vector3 HutSize = new(5f, 2.8f, 5f);
    private static readonly SurfaceMaterial Wood = new(3);

    public static void Add(App app, string[] args)
    {
        var rig = args.Contains("--cam-rig");
        var ambience = args.Contains("--ambience");
        if (rig || ambience) app.OnStartup(a => Hut(a));
        if (rig)
        {
            var physics = app.Resources.Get<PhysicsWorld3D>();
            // Camera collision through physics: Yeti.Client doesn't reference it, the game wires the cast.
            app.Resources.Get<CameraRigs>().Cast = (Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out float hit) =>
            {
                var found = physics.SphereCast(origin, direction, distance, radius, mask & ~(SandboxPlugin.CharacterCategory | HutCategory), out var info);
                hit = info.Distance;
                return found;
            };
            var toggle = app.Resources.Get<InputActions>().Button("camfx.topdown").Bind(Key.B);
            var shake = app.Resources.Get<InputActions>().Button("camfx.shake").Bind(Key.J);
            app.AddSystem(Phase.Update, new RigSetupSystem(app.Resources.Get<CharacterView>(), args.Contains("--top-down")));
            app.AddSystem(Phase.Update, new RigControlSystem(toggle, shake), SystemOrder.Late + 20); // after the orbit camera eased its angles
        }
        if (args.Contains("--trails")) app.AddSystem(Phase.Update, new TrailSetupSystem());
        if (ambience) app.OnStartup(a => Ambience(a));
        if (args.Contains("--profiler"))
        {
            app.Profiler.StartCapture(120); // turns profiling on
            app.AddSystem(Phase.Update, new ProfilerSaveSystem());
        }
    }

    /// <summary>A 5 × 5 m hut of thin static boxes, open on +X, with a roof in cutaway group 1.</summary>
    private static void Hut(App app)
    {
        var meshes = app.Resources.Get<Meshes>();
        var cube = meshes.Cube(1f);
        var wall = new Material(new Color(176, 134, 92));
        var roof = new Material(new Color(150, 60, 50));
        const float t = 0.2f;
        var (w, h, d) = (HutSize.X, HutSize.Y, HutSize.Z);
        Box(app, cube, wall, HutCenter + new Vector3(0, h / 2, -d / 2), new Vector3(w, h, t));
        Box(app, cube, wall, HutCenter + new Vector3(0, h / 2, d / 2), new Vector3(w, h, t));
        Box(app, cube, wall, HutCenter + new Vector3(-w / 2, h / 2, 0), new Vector3(t, h, d));
        Box(app, cube, wall, HutCenter + new Vector3(w / 2, h / 2, -1.6f), new Vector3(t, h, 1.8f)); // a doorway in the middle of +X
        Box(app, cube, wall, HutCenter + new Vector3(w / 2, h / 2, 1.6f), new Vector3(t, h, 1.8f));
        var top = Box(app, cube, roof, HutCenter + new Vector3(0, h + t / 2, 0), new Vector3(w + 0.6f, t, d + 0.6f));
        // A wooden floor, 4 cm thick (footsteps sound like wood in here), never faded.
        var floor = Box(app, cube, new Material(new Color(120, 90, 60)), HutCenter + new Vector3(0, 0.02f, 0), new Vector3(w, 0.04f, d));
        floor.Remove<CameraOccluder>();
        top.Get<CameraOccluder>() = new CameraOccluder { FadeWhenBlocking = false, Group = 1, BoundsSize = Vector3.One };
        // While a rig's target stands inside, group 1 (the roof) is cut away.
        app.World.CreateEntity(new Transform3D(HutCenter + new Vector3(0, h / 2, 0), Quaternion.Identity, HutSize), new OccluderVolume(1));
    }

    private static Entity Box(App app, Mesh cube, Material material, Vector3 at, Vector3 size)
    {
        var e = app.World.CreateEntity(new Transform3D(at, Quaternion.Identity, size), new MeshRenderer(cube, material),
            new CameraOccluder { BoundsSize = Vector3.One }, RigidBody3D.Static, Collider3D.Box(size) with { Category = HutCategory });
        e.Add(new ColliderSurface(Wood));
        e.AddTag<HasVisuals>(); // already drawn: keep AttachVisualsSystem's palette off it
        return e;
    }

    // ---------------------------------------------------------------- ambience

    private static void Ambience(App app)
    {
        var sounds = app.Resources.Get<Sounds>();
        Sound wind, birdA, birdB, room, stepWood, stepGround;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "yeti-sandbox3d-ambience");
            Directory.CreateDirectory(dir);
            wind = sounds.Load(GeneratedSounds.Write(Path.Combine(dir, "wind.wav"), GeneratedSounds.Wind(4f)));
            birdA = sounds.Load(GeneratedSounds.Write(Path.Combine(dir, "bird-a.wav"), GeneratedSounds.Chirp(2600f, 3400f, 0.18f)));
            birdB = sounds.Load(GeneratedSounds.Write(Path.Combine(dir, "bird-b.wav"), GeneratedSounds.Chirp(3800f, 2900f, 0.12f)));
            room = sounds.Load(GeneratedSounds.Write(Path.Combine(dir, "room.wav"), GeneratedSounds.Hum(2f)));
            stepWood = sounds.Load(GeneratedSounds.Write(Path.Combine(dir, "step-wood.wav"), GeneratedSounds.Knock(420f)));
            stepGround = sounds.Load(GeneratedSounds.Write(Path.Combine(dir, "step-ground.wav"), GeneratedSounds.Knock(140f)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            app.Log.LogWarning("--ambience: no generated sounds ({Message}); the zones still run silently", e.Message);
            wind = birdA = birdB = room = stepWood = stepGround = default;
        }
        var world = app.World;
        world.CreateEntity(new Transform3D(new Vector3(0, 5, 0)), new AmbienceZone
        {
            Size = new Vector3(30f, 20f, 30f),
            BlendDistance = 10f,
            Loop = wind,
            Volume = 0.5f,
            Sprinkles = AmbienceSounds.Of(birdA, birdB),
            SprinkleMinInterval = 1.5f,
            SprinkleMaxInterval = 4f,
            Seed = 42,
        });
        var inside = HutCenter + new Vector3(0, HutSize.Y / 2, 0);
        world.CreateEntity(new Transform3D(inside), new AmbienceZone
        {
            Size = HutSize,
            BlendDistance = 2f,
            Priority = 1, // covers the forest inside the hut
            Loop = room,
            Volume = 0.3f,
        });
        world.CreateEntity(new Transform3D(inside), new ReverbZone
        {
            Size = HutSize,
            BlendDistance = 2f,
            Settings = new ReverbSettings { RoomSize = 0.35f, Damping = 0.6f, Wet = 0.35f },
        });
        app.AddSystem(Phase.Update, new AmbienceHudSystem(), SystemOrder.Late + 30);
        // Footsteps by surface: the hero's footstep events, the material under the foot, a sound set per material.
        var steps = new SurfaceMap<Sound[]>(fallback: [stepGround]) { [Wood] = [stepWood] };
        app.AddSystem(Phase.Update, new FootstepSoundSystem(steps, app.Resources.Get<PhysicsWorld3D>()), SystemOrder.Late + 30);
        // The listener: the main (orbit or rig) camera, not the overhead minimap camera, which has the same order.
        var main = default(Entity);
        foreach (var chunk in world.Query<Camera3D, OrbitCamera>().Chunks)
            if (chunk.Length > 0) main = chunk.Entities[0];
        if (main.IsAlive) main.AddTag<AudioListener>(); // outside the query loop: a structural change
    }
}

/// <summary>--cam-rig: once the hero exists, moves it into the hut and turns the main camera into a rig on it.</summary>
internal sealed class RigSetupSystem(CharacterView view, bool topDown) : QuerySystem<Camera3D, OrbitCamera>
{
    private bool _done;

    protected override void OnUpdate()
    {
        if (_done || !view.Hero.IsAlive) return;
        _done = true;
        view.Hero.Teleport(view.Hero.Get<Transform3D>() with { Position = CamFx.HutCenter + new Vector3(0.5f, 0, 0.5f) });
        view.Follow = true; // WASD moves the hero
        var camera = default(Entity);
        foreach (var chunk in Query.Chunks)
            if (chunk.Length > 0)
            {
                camera = chunk.Entities[0];
                break;
            }
        if (!camera.IsAlive) return;
        var rig = topDown ? CameraRig.TopDown(view.Hero) : CameraRig.ThirdPerson(view.Hero);
        rig.Yaw = 35f; // from the open side, so the wall and the doorway both show
        rig.LookAhead = topDown ? rig.LookAhead : 0.15f;
        camera.Add(rig); // outside the query loop: adding a component is a structural change
        camera.Add(new CameraShake { Seed = 7 });
    }
}

/// <summary>--cam-rig: B swaps the preset (the rig's state carries over, so the move is smooth), J shakes; right-drag and the wheel (the orbit camera's) steer it.</summary>
internal sealed class RigControlSystem(InputAction toggle, InputAction shake) : QuerySystem<CameraRig, OrbitCamera>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var rig = ref chunk.Span1[i];
                ref readonly var orbit = ref chunk.Span2[i];
                var topDown = rig.Pitch >= 45f;
                if (toggle.WasPressed)
                {
                    var target = rig.Target;
                    var yaw = rig.Yaw;
                    rig = topDown ? CameraRig.ThirdPerson(target) : CameraRig.TopDown(target);
                    rig.Yaw = yaw;
                    topDown = !topDown;
                }
                // The orbit camera still reads the mouse: its yaw (and, in third person, pitch and distance) steer the rig.
                if (orbit.GoalYaw != orbit.Yaw || App.Resources.Get<InputDevices>().IsMouseDown(MouseButton.Right))
                    rig.Yaw = orbit.Yaw * (180f / MathF.PI);
                if (!topDown && App.Resources.Get<InputDevices>().Mouse.Wheel != 0) rig.Distance = Math.Clamp(orbit.GoalDistance, 2f, 12f);
                if (shake.WasPressed && chunk.Entities[i].Has<CameraShake>()) chunk.Entities[i].Get<CameraShake>().AddTrauma(0.6f);
            }
    }
}

/// <summary>--trails: a blade trail on the robot's right palm once it is posed, and a streak behind the fountain's emitter.</summary>
internal sealed class TrailSetupSystem : QuerySystem<Animator, ModelRenderer>
{
    private bool _done;

    protected override void OnUpdate()
    {
        if (_done) return;
        var robot = default(Entity);
        foreach (var chunk in Query.Chunks)
            foreach (var e in chunk.Entities)
                if (e.TryGet<Transform3D>(out var t) && Vector3.DistanceSquared(t.Position, Effects3D.RobotPosition) < 0.01f) robot = e;
        if (!robot.IsAlive) return;
        // Wait until the robot is posed: the blade is given in the bone's own space, which carries the model's scale.
        var animators = Resources.Get<Animators>();
        if (!animators.TryGetBoneLocalMatrix(robot, "Palm2.R", out var bone)) return;
        var boneScale = MathF.Max(new Vector3(bone.M21, bone.M22, bone.M23).Length(), 1e-4f);
        _done = true;
        // Entities are created outside the query loop (a structural change).
        // From the palm along the fingers (the bone's +Y); the offset is in bone space, which carries the model's scale.
        World.CreateEntity(Trail.Blade(robot, "Palm2.R", Vector3.Zero, new Vector3(0, 2f / boneScale, 0)) with
        {
            Lifetime = 0.45f,
            Blend = ParticleBlend.Alpha,
            ColorOverLength = ColorGradient.Linear(new Color(90, 190, 255, 230), new Color(30, 70, 220, 0)),
            WidthOverLength = ParticleCurve.Linear(1f, 0.3f),
        });
        // A camera-facing streak orbiting the goal.
        var orbiter = World.CreateEntity(new Transform3D(SandboxPlugin.GoalCenter + new Vector3(2f, 1.5f, 0)),
            new Trail
            {
                Width = 0.3f, Lifetime = 0.8f, Blend = ParticleBlend.Alpha, WidthOverLength = ParticleCurve.Linear(1f, 0f),
                ColorOverLength = ColorGradient.Linear(new Color(255, 150, 30, 255), new Color(220, 40, 10, 0)), Lighting = ParticleLighting.Fog
            });
        App.AddSystem(Phase.Update, new OrbitSystem(orbiter));
    }

    private sealed class OrbitSystem(Entity orbiter) : GameSystem
    {
        protected override void OnUpdate()
        {
            if (!orbiter.IsAlive) return;
            var t = (float)App.Time.Elapsed * 2f;
            orbiter.Get<Transform3D>().Position = SandboxPlugin.GoalCenter + new Vector3(MathF.Cos(t) * 2.5f, 1.5f + MathF.Sin(t * 2f) * 0.5f, MathF.Sin(t) * 2.5f);
        }
    }
}

/// <summary>--ambience: the zones' current gains and the reverb's wet level, above the help bar; the zones as wire boxes.</summary>
internal sealed class AmbienceHudSystem : QuerySystem<AmbienceZone, Transform3D>
{
    private string _text = "";
    private int _shown = -1;

    protected override void OnUpdate()
    {
        var ambience = Resources.Get<Ambience>();
        var reverb = Resources.Get<AudioReverb>();
        var draw = Resources.Get<Draw>();
        var window = Resources.Get<Window>();
        float forest = 0, room = 0;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var z = ref chunk.Span1[i];
                var gain = ambience.GainOf(chunk.Entities[i]);
                if (z.Priority == 0) forest = gain;
                else room = gain;
                draw.BoxWire(chunk.Span2[i].Position, z.Size, z.Priority == 0 ? new Color(80, 200, 120, 90) : new Color(255, 180, 60));
            }
        var key = (int)(forest * 100) * 1000 + (int)(room * 100) + (int)(reverb.Current.Wet * 100) * 1_000_000;
        if (key != _shown)
        {
            _shown = key;
            _text = $"Ambience: forest {forest:0.00}  hut {room:0.00}   Reverb wet {reverb.Current.Wet:0.00}{(reverb.Active ? "" : " (off)")}";
        }
        var k = window.ContentScale;
        draw.Screen.Text(_text, new Vector2(10 * k, window.Height - HudSystem.HelpBarHeight(window) - 78 * k), 20 * k, Color.OffWhite);
    }
}

/// <summary>
/// --ambience: a footstep sound for each of the hero's <c>footstep</c> animation events, chosen by the surface material
/// under the foot (the hut's floor is wood: <see cref="ColliderSurface"/>). Which sound and how loud is game code; the
/// engine only answers "what's under this point".
/// </summary>
internal sealed class FootstepSoundSystem(SurfaceMap<Sound[]> steps, PhysicsWorld3D physics) : GameSystem
{
    private uint _rng = 1;

    protected override void OnUpdate()
    {
        var animators = Resources.Get<Animators>();
        var audio = Resources.Get<AudioPlayer>();
        foreach (ref readonly var e in animators.Events)
        {
            if (e.Name != "footstep" || !e.Entity.IsAlive || !e.Entity.Has<Hero>()) continue;
            var foot = e.Entity.Get<Transform3D>().Position;
            var set = steps[physics.SurfaceAt(foot, probe: 0.5f, mask: ~SandboxPlugin.CharacterCategory)];
            _rng = _rng * 1664525u + 1013904223u;
            if (set.Length > 0) audio.Play(set[(int)(_rng >> 16) % set.Length], volume: 0.5f);
        }
    }
}

/// <summary>--profiler: saves the capture once its 120 frames are in.</summary>
internal sealed class ProfilerSaveSystem : GameSystem
{
    private bool _saved;

    protected override void OnUpdate()
    {
        var profiler = App.Profiler;
        if (_saved || profiler.IsCapturing || profiler.CapturedFrames == 0) return;
        _saved = true;
        profiler.SaveChromeTrace("sandbox3d-profile.json");
        App.Log.LogInformation("--profiler: saved {Frames} frames ({Events} events) to {Path}", profiler.CapturedFrames, profiler.CapturedEvents,
            Path.GetFullPath("sandbox3d-profile.json"));
    }
}

/// <summary>Small generated sounds for --ambience (16-bit mono WAV), so the sample needs no audio files.</summary>
internal static class GeneratedSounds
{
    private const int Rate = 22050;

    public static string Write(string path, short[] samples)
    {
        using var file = File.Create(path);
        using var w = new BinaryWriter(file);
        w.Write("RIFF"u8);
        w.Write(36 + samples.Length * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1); // PCM
        w.Write((short)1); // mono
        w.Write(Rate);
        w.Write(Rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples.Length * 2);
        foreach (var s in samples) w.Write(s);
        return path;
    }

    /// <summary>Soft brown-ish noise with a slow swell; the ends match, so it loops.</summary>
    public static short[] Wind(float seconds)
    {
        var n = (int)(seconds * Rate);
        var samples = new short[n];
        var rng = new Random(5);
        var low = 0f;
        for (var i = 0; i < n; i++)
        {
            low += ((float)rng.NextDouble() * 2f - 1f - low) * 0.02f;
            var swell = 0.6f + 0.4f * MathF.Sin(i * MathF.Tau / n);
            var fade = MathF.Min(1f, MathF.Min(i, n - i) / (Rate * 0.05f));
            samples[i] = (short)(low * swell * fade * 9000f);
        }
        return samples;
    }

    /// <summary>A short pitch sweep with a soft envelope: a bird.</summary>
    public static short[] Chirp(float from, float to, float seconds)
    {
        var n = (int)(seconds * Rate);
        var samples = new short[n];
        var phase = 0f;
        for (var i = 0; i < n; i++)
        {
            var t = i / (float)n;
            phase += MathF.Tau * (from + (to - from) * t) / Rate;
            samples[i] = (short)(MathF.Sin(phase) * MathF.Sin(MathF.PI * t) * 7000f);
        }
        return samples;
    }

    /// <summary>A short damped knock: a footstep.</summary>
    public static short[] Knock(float pitch)
    {
        var n = (int)(0.09f * Rate);
        var samples = new short[n];
        var rng = new Random(9);
        for (var i = 0; i < n; i++)
        {
            var t = i / (float)Rate;
            var envelope = MathF.Exp(-t * 60f);
            samples[i] = (short)((MathF.Sin(MathF.Tau * pitch * t) * 0.7f + ((float)rng.NextDouble() * 2f - 1f) * 0.3f) * envelope * 9000f);
        }
        return samples;
    }

    /// <summary>A low hum, for the inside of the hut.</summary>
    public static short[] Hum(float seconds)
    {
        var n = (int)(seconds * Rate);
        var samples = new short[n];
        for (var i = 0; i < n; i++)
        {
            var t = i / (float)Rate;
            samples[i] = (short)((MathF.Sin(MathF.Tau * 110f * t) * 0.6f + MathF.Sin(MathF.Tau * 220f * t) * 0.2f) * 2500f);
        }
        return samples;
    }
}
