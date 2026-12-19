using System.Globalization;
using System.Numerics;
using Yeti.Assets;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>M18 phase B: trail sampling and pooling, mesh-particle instances, ambience zones, sprinkles and reverb blending.</summary>
public class VfxAudioZoneTests
{
    private const float Dt = 0.1f;

    // ---------------------------------------------------------------- trails

    [Fact]
    public void A_trail_adds_points_every_min_distance_and_keeps_the_head_live()
    {
        var buffer = new TrailBuffer();
        buffer.Reset(default);
        var config = new Trail { MinVertexDistance = 0.5f, Lifetime = 100f };
        for (var i = 0; i <= 10; i++) buffer.Sample(new Vector3(i * 0.1f, 0, 0), default, true, Dt, config);
        // Points at x = 0, 0.5 and 1.0 (0.1 m steps); the head is at 1.0 too, on the newest point.
        Assert.Equal(3, buffer.Count);
        Assert.Equal(1.0f, buffer[2].Position.X, 4);
        Assert.Equal(3, buffer.VertexCount);
        buffer.Sample(new Vector3(1.2f, 0, 0), default, true, Dt, config);
        Assert.Equal(3, buffer.Count);       // not far enough for a point
        Assert.Equal(4, buffer.VertexCount); // but the head is drawn where the source is
        buffer.Vertex(3, out var head, out _, out var age);
        Assert.Equal(1.2f, head.X, 4);
        Assert.Equal(0f, age);
    }

    [Fact]
    public void Points_older_than_the_lifetime_are_trimmed_and_the_ring_caps_at_max_points()
    {
        var buffer = new TrailBuffer();
        buffer.Reset(default);
        var config = new Trail { MinVertexDistance = 0f, Lifetime = 0.55f, MaxPoints = 4 };
        for (var i = 0; i < 3; i++) buffer.Sample(new Vector3(i, 0, 0), default, true, Dt, config);
        Assert.Equal(3, buffer.Count);
        for (var i = 3; i < 10; i++) buffer.Sample(new Vector3(i, 0, 0), default, true, Dt, config);
        Assert.Equal(4, buffer.Count); // capped; the oldest dropped
        Assert.Equal(6f, buffer[0].Position.X);
        // Stops emitting: the points die out after the lifetime.
        buffer.Sample(default, default, false, Dt, config);
        Assert.Equal(4, buffer.Count);
        Assert.Equal(4, buffer.VertexCount); // no head while not emitting
        for (var i = 0; i < 6; i++) buffer.Sample(default, default, false, Dt, config);
        Assert.Equal(0, buffer.Count);
        Assert.Equal(0, buffer.VertexCount);
    }

    [Fact]
    public void Trail_buffers_are_pooled_and_sampling_allocates_nothing()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var trails = new Trails();
        app.Resources.Insert(trails);
        app.AddSystem(Phase.PostUpdate, new TrailSystem(trails), SystemOrder.Late + 10);
        app.Startup();
        var mover = app.World.CreateEntity(new Transform3D(), new Trail { MinVertexDistance = 0.01f, MaxPoints = 64 });
        for (var i = 0; i < 100; i++)
        {
            mover.Get<Transform3D>().Position = new Vector3(i * 0.05f, 0, 0);
            app.Update(Dt);
        }
        Assert.Equal(1, trails.ActiveCount);
        Assert.InRange(trails.PointCount(mover), 2, 64);
        var buffer = trails.Buffers[0];

        var step = 100;
        Action frames = () =>
        {
            for (var i = 0; i < 50; i++)
            {
                mover.Get<Transform3D>().Position = new Vector3(step++ * 0.05f, 0, 0);
                app.Update(Dt);
            }
        };
        Allocations.AssertNone(frames);

        // The entity goes away: its buffer is recycled for the next trail.
        mover.Delete();
        app.Update(Dt);
        Assert.Equal(0, trails.ActiveCount);
        var next = app.World.CreateEntity(new Transform3D(), new Trail());
        app.Update(Dt);
        Assert.Same(buffer, trails.Buffers[0]);
        Assert.Equal(1, trails.PointCount(next)); // starts empty: one point, the head on it
    }

    [Fact]
    public void Trail_corners_face_the_camera_or_span_the_blade()
    {
        var buffer = new TrailBuffer();
        buffer.Reset(default);
        var view = new Trail { MinVertexDistance = 0f, Width = 2f, Lifetime = 10f };
        buffer.Sample(new Vector3(0, 0, 0), default, true, Dt, view);
        buffer.Sample(new Vector3(1, 0, 0), default, true, Dt, view);
        TrailMath.Corners(buffer, 0, new Vector3(0, 0, 10), out var left, out var right, out _);
        // Along +X seen from +Z: the ribbon spreads along Y, 2 m wide, facing the eye.
        Assert.Equal(2f, Vector3.Distance(left, right), 3);
        Assert.Equal(0f, left.Z, 3);
        Assert.Equal(0f, left.X, 3);

        var blade = Trail.Blade(default, "hand", Vector3.Zero, new Vector3(0, 1, 0)) with { MinVertexDistance = 0f, Lifetime = 10f };
        buffer.Reset(default);
        buffer.Sample(new Vector3(0, 0, 0), new Vector3(0, 1, 0), true, Dt, blade);
        buffer.Sample(new Vector3(1, 0, 0), new Vector3(1, 1, 0), true, Dt, blade);
        TrailMath.Corners(buffer, 1, new Vector3(0, 0, 10), out left, out right, out _);
        Assert.Equal(new Vector3(1, 0, 0), left);
        Assert.Equal(new Vector3(1, 1, 0), right);
    }

    // ---------------------------------------------------------------- mesh particles

    [Fact]
    public void Mesh_particles_become_one_instance_each_with_size_spin_and_tint()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var particles = new Particles();
        app.Resources.Insert(particles);
        app.AddSystem(Phase.PostUpdate, new ParticleSystem(particles), SystemOrder.Late);
        app.Startup();
        var emitter = app.World.CreateEntity(new Transform3D(new Vector3(5, 0, 0)), new ParticleEmitter
        {
            Rate = 0,
            Loop = false,
            Bursts = ParticleBursts.One(new ParticleBurst(0f, 37)),
            Lifetime = new ParticleRange(10f),
            Speed = new ParticleRange(0f),
            Size = new ParticleRange(0.5f),
            AngularVelocity = new ParticleRange(90f),
            Mesh = new Mesh(1),
            MeshMaterial = new Material(new Color(255, 128, 0)),
            Tint = new Color(255, 255, 255),
        });
        app.Update(Dt);
        app.Update(Dt);
        var pool = particles.Pools.Single(p => p.Owner == emitter);
        Assert.Equal(37, pool.Count);
        var instances = new InstanceData[64];
        Assert.Equal(37, MeshParticleKind3D.BuildInstances(pool, instances));
        Assert.Equal(16, MeshParticleKind3D.BuildInstances(pool, instances.AsSpan(0, 16))); // never past the span

        var m = instances[0].World;
        Assert.Equal(new Vector3(5, 0, 0), m.Translation);
        Assert.Equal(0.5f, new Vector3(m.M11, m.M12, m.M13).Length(), 3); // the size
        Assert.NotEqual(Matrix4x4.CreateScale(0.5f) with { Translation = m.Translation }, m); // spun
        Assert.Equal(InstanceData.Pack(new Color(255, 128, 0)), instances[0].Color);
        // Each spins around its own axis.
        Assert.NotEqual(pool.Items[0].Axis, pool.Items[1].Axis);
        Assert.Equal(1f, pool.Items[0].Axis.Length(), 3);
    }

    // ---------------------------------------------------------------- audio zones

    [Fact]
    public void Zone_weights_fall_off_over_the_blend_distance()
    {
        var at = Matrix4x4.CreateTranslation(10, 0, 0);
        Assert.Equal(0f, AudioZoneMath.Distance(AudioZoneShape.Box, new Vector3(4), 0, at, new Vector3(11, 1, -1)));
        Assert.Equal(3f, AudioZoneMath.Distance(AudioZoneShape.Box, new Vector3(4), 0, at, new Vector3(15, 0, 0)), 4);
        Assert.Equal(2f, AudioZoneMath.Distance(AudioZoneShape.Sphere, default, 3f, at, new Vector3(10, 5, 0)), 4);
        var scaled = Matrix4x4.CreateScale(2f) * at;
        Assert.Equal(0f, AudioZoneMath.Distance(AudioZoneShape.Box, new Vector3(4), 0, scaled, new Vector3(13.9f, 0, 0)));
        Assert.Equal(1f, AudioZoneMath.Weight(0f, 5f));
        Assert.Equal(0.4f, AudioZoneMath.Weight(3f, 5f), 4);
        Assert.Equal(0f, AudioZoneMath.Weight(6f, 5f));
        Assert.Equal(0f, AudioZoneMath.Weight(0.1f, 0f));
    }

    [Fact]
    public void Higher_priority_zones_cover_lower_ones()
    {
        Span<float> gains = stackalloc float[3];
        // Forest (0) all around, a cave (1) fully entered, a stream (0) half heard.
        AudioZoneMath.Resolve([1f, 1f, 0.5f], [0, 1, 0], gains);
        Assert.Equal(0f, gains[0]);
        Assert.Equal(1f, gains[1]);
        Assert.Equal(0f, gains[2]);
        // Halfway into the cave's blend: the forest keeps what the cave leaves.
        AudioZoneMath.Resolve([1f, 0.25f, 0.5f], [0, 1, 0], gains);
        Assert.Equal(0.75f, gains[0], 4);
        Assert.Equal(0.25f, gains[1], 4);
        Assert.Equal(0.375f, gains[2], 4);
    }

    [Fact]
    public void Ambience_crossfades_as_the_listener_moves_and_sprinkles_on_a_seeded_schedule()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var audio = new AudioPlayer(app.World, app.Time, app.Resources.Get<AssetServer>());
        var ambience = new Ambience { CrossfadeTime = 1f };
        app.AddSystem(Phase.PostUpdate, new AmbienceSystem(audio, ambience), SystemOrder.Final);
        app.Startup();
        var listener = app.World.CreateEntity(new Transform3D(new Vector3(0, 0, 0)));
        listener.AddTag<AudioListener>();
        var forest = app.World.CreateEntity(new Transform3D(), new AmbienceZone { Size = new Vector3(100), BlendDistance = 0f });
        var cave = app.World.CreateEntity(new Transform3D(new Vector3(30, 0, 0)), new AmbienceZone { Size = new Vector3(10), BlendDistance = 4f, Priority = 1 });
        for (var i = 0; i < 15; i++) app.Update(Dt); // 1.5 s
        Assert.Equal(1f, ambience.GainOf(forest), 3);
        Assert.Equal(0f, ambience.GainOf(cave), 3);

        // Into the cave: the forest fades out and the cave in, over the 1 s crossfade.
        listener.Get<Transform3D>().Position = new Vector3(30, 0, 0);
        app.Update(Dt);
        app.Update(Dt);
        Assert.InRange(ambience.GainOf(cave), 0.05f, 0.35f);
        Assert.InRange(ambience.GainOf(forest), 0.65f, 0.95f);
        for (var i = 0; i < 12; i++) app.Update(Dt);
        Assert.Equal(1f, ambience.GainOf(cave), 3);
        Assert.Equal(0f, ambience.GainOf(forest), 3);

        // Sprinkles: the same seed gives the same sounds at the same times.
        var zone = new AmbienceZone
        {
            Sprinkles = AmbienceSounds.Of(new Sound(1), new Sound(2), new Sound(3)),
            SprinkleMinInterval = 0.5f,
            SprinkleMaxInterval = 2f,
        };
        string Schedule(int seed)
        {
            var s = new SprinkleScheduler(seed);
            var log = new System.Text.StringBuilder();
            for (var i = 0; i < 300; i++)
                if (s.Advance(zone, 0.05f, out var sprinkle))
                {
                    Assert.InRange(sprinkle.Index, 0, 2);
                    Assert.InRange(sprinkle.Volume, zone.SprinkleMinVolume, zone.SprinkleMaxVolume);
                    Assert.InRange(sprinkle.Pitch, 0.9f, 1.1f);
                    Assert.InRange(sprinkle.Pan, -0.8f, 0.8f);
                    log.Append(CultureInfo.InvariantCulture, $"{i}:{sprinkle.Index}:{sprinkle.Pan:F3};");
                }
            return log.ToString();
        }
        var a = Schedule(42);
        Assert.Equal(a, Schedule(42));
        Assert.NotEqual(a, Schedule(43));
        var fired = a.Split(';', StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.InRange(fired, 15 / 2, 15 / 0.5); // 15 s at one every 0.5..2 s
    }

    [Fact]
    public void Reverb_settings_blend_by_weight_and_fade_with_distance()
    {
        var hall = new ReverbSettings { RoomSize = 0.9f, Damping = 0.2f, Wet = 0.6f, Width = 1f };
        var closet = new ReverbSettings { RoomSize = 0.1f, Damping = 0.8f, Wet = 0.2f, Width = 0.5f };
        var inside = AudioZoneMath.Blend([1f], [hall]);
        Assert.Equal(0.6f, inside.Wet, 4);
        Assert.Equal(0.9f, inside.RoomSize, 4);
        var edge = AudioZoneMath.Blend([0.5f], [hall]); // halfway out of its blend distance
        Assert.Equal(0.3f, edge.Wet, 4);
        Assert.Equal(0.9f, edge.RoomSize, 4); // the room keeps its size; only the level fades
        var both = AudioZoneMath.Blend([1f, 1f], [hall, closet]);
        Assert.Equal(0.4f, both.Wet, 4);
        Assert.Equal(0.5f, both.RoomSize, 4);
        Assert.Equal(0.5f, both.Damping, 4);
        Assert.Equal(0f, AudioZoneMath.Blend([0f], [hall]).Wet);
        Assert.Equal(0f, AudioZoneMath.Blend([], []).Wet);
    }

    [Fact]
    public void The_reverb_adds_a_decaying_tail_and_does_nothing_dry()
    {
        var reverb = new ReverbProcessor.Reverb();
        reverb.SetParameters(new ReverbSettings { RoomSize = 0.7f, Wet = 0.5f });
        var block = new float[2 * 4096];
        block[0] = block[1] = 1f; // an impulse
        reverb.Process(block);
        var tail = 0f;
        for (var i = 2 * 2000; i < block.Length; i++) tail += MathF.Abs(block[i]);
        Assert.True(tail > 1e-3f, "the impulse should ring on");
        var silence = new float[2 * 4096];
        var energies = new List<float>();
        for (var k = 0; k < 40; k++)
        {
            Array.Clear(silence);
            reverb.Process(silence);
            energies.Add(reverb.TailEnergy);
        }
        Assert.True(energies[^1] < energies[0] * 0.01f, "the tail should die away");

        var dry = new ReverbProcessor.Reverb();
        dry.SetParameters(new ReverbSettings { Wet = 0f });
        var signal = new float[256];
        for (var i = 0; i < signal.Length; i++) signal[i] = MathF.Sin(i * 0.3f);
        var copy = (float[])signal.Clone();
        dry.Process(signal);
        Assert.Equal(copy, signal);
    }
}
