using System.Numerics;
using Yeti.Audio;
using Yeti.Diagnostics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// The examples from docs/guides/cameras.md, audio.md, rendering-and-shadows.md (trails, mesh particles) and editor.md
/// (profiler), compiled so the guides stay correct; the ones that need no window run too.
/// </summary>
public class CameraFxGuideExampleTests
{
    [Fact]
    public void Camera_guide_examples_compile_and_run_headless()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var player = app.World.CreateEntity(new Transform3D());
        var house = new Vector3(10, 0, 0);
        var meshes = default(Mesh);
        var roofMaterial = new Material();

        // cameras.md: a third-person rig on the player.
        var camera = app.World.CreateEntity(new Transform3D(), new Camera3D(), CameraRig.ThirdPerson(player));

        // cameras.md: switching to top-down keeps the rig's yaw and its moving state.
        ref var rig = ref camera.Get<CameraRig>();
        var yaw = rig.Yaw;
        rig = CameraRig.TopDown(rig.Target);
        rig.Yaw = yaw;

        // cameras.md: orbit input is the game's.
        rig.Yaw -= 0.3f * 2f;   // mouse delta × sensitivity, in degrees
        rig.Pitch = Math.Clamp(rig.Pitch + 1f, 5f, 80f);
        rig.Distance = Math.Clamp(rig.Distance * 0.9f, 2f, 20f);

        // cameras.md: occluders.
        app.World.CreateEntity(new Transform3D(house + new Vector3(0, 3, 0), Quaternion.Identity, new Vector3(6, 0.2f, 6)),
            new MeshRenderer(meshes, roofMaterial),
            new CameraOccluder { FadeWhenBlocking = false, Group = 1, BoundsSize = Vector3.One });
        app.World.CreateEntity(new Transform3D(house + new Vector3(0, 1.5f, 0), Quaternion.Identity, new Vector3(6, 3, 6)),
            new OccluderVolume(1));

        // cameras.md: shake.
        camera.Add(new CameraShake { Seed = 7 });
        camera.Get<CameraShake>().AddTrauma(0.5f);
        Assert.Equal(0.25f, camera.Get<CameraShake>().Strength, 4);
        Assert.Equal(61f, camera.Get<CameraRig>().Pitch); // TopDown's 60, + 1
    }

    [Fact]
    public void Rendering_guide_trail_and_mesh_particle_examples_compile()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var hero = app.World.CreateEntity(new Transform3D());
        var rock = default(Mesh);
        var stone = new Material(new Color(120, 110, 100));

        // rendering-and-shadows.md: a sword trail on a bone.
        app.World.CreateEntity(Trail.Blade(hero, "Hand.R", hilt: new Vector3(0, 0.1f, 0), blade: new Vector3(0, 0.9f, 0)) with
        {
            ColorOverLength = ColorGradient.Linear(new Color(200, 230, 255, 220), new Color(80, 140, 255, 0)),
        });

        // rendering-and-shadows.md: a camera-facing streak.
        app.World.CreateEntity(new Transform3D(), new Trail
        {
            Width = 0.15f,
            Lifetime = 0.3f,
            WidthOverLength = ParticleCurve.Linear(1f, 0f),
            Texture = default,
            TextureMode = TrailTextureMode.Tile,
            TileLength = 0.5f,
        });

        // rendering-and-shadows.md: rock debris as mesh particles.
        var debris = new ParticleEmitter
        {
            Rate = 0,
            Loop = false,
            Bursts = ParticleBursts.One(new ParticleBurst(0f, 24)),
            Shape = ParticleShape.Sphere,
            Radius = 0.3f,
            Speed = new ParticleRange(3f, 7f),
            Gravity = new Vector3(0, -9.8f, 0),
            Size = new ParticleRange(0.08f, 0.2f),
            AngularVelocity = new ParticleRange(-360f, 360f),
            Mesh = rock,
            MeshMaterial = stone,
            MeshCastShadows = true,
        };
        Assert.True(debris.MeshMaterial.Albedo.A == 255);
    }

    [Fact]
    public void Audio_guide_examples_compile()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var wind = default(Sound);
        var birds = AmbienceSounds.Of(default(Sound), default(Sound));
        var drip = default(Sound);

        // audio.md: a forest bed with birds, and a cave that covers it.
        app.World.CreateEntity(new Transform3D(), new AmbienceZone
        {
            Size = new Vector3(400, 60, 400),
            BlendDistance = 20f,
            Loop = wind,
            Volume = 0.6f,
            Sprinkles = birds,
            SprinkleMinInterval = 2f,
            SprinkleMaxInterval = 7f,
            Seed = 1234,
        });
        app.World.CreateEntity(new Transform3D(new Vector3(50, 0, 80)), new AmbienceZone
        {
            Shape = AudioZoneShape.Sphere,
            Radius = 12f,
            BlendDistance = 4f,
            Priority = 1,
            Sprinkles = AmbienceSounds.Of(drip),
        });

        // audio.md: the cave's reverb.
        app.World.CreateEntity(new Transform3D(new Vector3(50, 0, 80)), new ReverbZone
        {
            Shape = AudioZoneShape.Sphere,
            Radius = 12f,
            BlendDistance = 4f,
            Settings = new ReverbSettings { RoomSize = 0.8f, Damping = 0.3f, Wet = 0.4f },
        });
    }

    [Fact]
    public void Editor_guide_profiler_example_runs()
    {
        var app = new App(new AppConfig { FixedHz = 60, DefaultPlugins = DefaultPlugins.None });
        app.Startup();

        // editor.md: profiling from code.
        var profiler = app.Profiler;
        var pathfinding = profiler.Register("Game.Pathfinding");
        profiler.Enabled = true;
        app.Update(1.0 / 60);
        using (profiler.Scope(pathfinding))
        {
            // ... the work to measure
        }
        app.Update(1.0 / 60);
        var stats = profiler.GetStats(pathfinding);
        Assert.True(stats.Frames > 0);
        profiler.StartCapture(frames: 2);
        app.Update(1.0 / 60);
        app.Update(1.0 / 60);
        app.Update(1.0 / 60);
        using var trace = new MemoryStream();
        profiler.WriteChromeTrace(trace); // SaveChromeTrace("capture.json") writes a file
        Assert.True(trace.Length > 0);
        Assert.Equal(ProfilerCategory.Custom, profiler.GetCategory(pathfinding));
    }
}
