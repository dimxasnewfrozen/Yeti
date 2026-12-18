using System.Numerics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// The particle simulation (D-031) on a headless app: the <see cref="Particles"/> resource and its system, without
/// rendering. Frames are a fixed 0.05 s.
/// </summary>
public class ParticleTests
{
    private const double Dt = 0.05;

    private static App NewApp(out Particles particles)
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        particles = app.Resources.Insert(new Particles());
        app.AddSystem(Phase.PostUpdate, new ParticleSystem(particles), SystemOrder.Late);
        app.Startup();
        return app;
    }

    private static void Frames(App app, int n)
    {
        for (var i = 0; i < n; i++) app.Update(Dt);
    }

    /// <summary>An emitter with long-lived, motionless point particles and nothing emitted unless set.</summary>
    private static ParticleEmitter Still(float rate = 0, bool loop = false, float duration = 1) => new()
    {
        Rate = rate,
        Loop = loop,
        Duration = duration,
        Lifetime = new ParticleRange(100),
        Speed = new ParticleRange(0),
        Shape = ParticleShape.Point,
    };

    private static Entity Emitter(App app, in ParticleEmitter emitter, Vector2 position = default) =>
        app.World.CreateEntity(new Transform2D(position), emitter);

    private static ParticlePool Pool(Particles particles, Entity e) => particles.Pools.Single(p => p.Owner == e);

    // ---------------------------------------------------------------- emission schedule

    [Fact]
    public void Rate_emits_that_many_particles_per_second()
    {
        var app = NewApp(out var particles);
        var e = Emitter(app, Still(rate: 10, loop: true));
        Frames(app, 20); // 1 s
        Assert.Equal(10, particles.Count(e));
        Frames(app, 20);
        Assert.Equal(20, particles.Count(e));
        Assert.True(particles.IsPlaying(e));
    }

    [Fact]
    public void A_one_shot_emitter_stops_after_its_duration()
    {
        var app = NewApp(out var particles);
        var e = Emitter(app, Still(rate: 10, loop: false, duration: 0.5f));
        Frames(app, 40);
        Assert.Equal(5, particles.Count(e));
        Assert.False(particles.IsPlaying(e));
    }

    [Fact]
    public void Bursts_fire_at_their_time_and_repeat_for_their_cycles()
    {
        var app = NewApp(out var particles);
        var config = Still(duration: 2);
        config.Bursts = new ParticleBursts
        {
            Count = 2,
            Burst0 = new ParticleBurst(0.5f, 5),                         // once at 0.5 s
            Burst1 = new ParticleBurst(1.0f, 3, cycles: 3, interval: 0.2f), // at 1.0, 1.2 and 1.4 s
        };
        var e = Emitter(app, config);
        var counts = new List<int>();
        for (var i = 0; i < 45; i++)
        {
            app.Update(Dt);
            counts.Add(particles.Count(e));
        }
        // Frame i ends at (i + 1) * 0.05 s. Burst times on a frame boundary may land a frame late (the clock is a
        // float sum), so check a frame before and a frame after each.
        Assert.Equal(0, counts[8]);   // 0.45 s
        Assert.Equal(5, counts[10]);  // 0.55 s
        Assert.Equal(5, counts[18]);  // 0.95 s
        Assert.Equal(8, counts[20]);  // 1.05 s
        Assert.Equal(8, counts[22]);  // 1.15 s
        Assert.Equal(11, counts[24]); // 1.25 s
        Assert.Equal(11, counts[26]); // 1.35 s
        Assert.Equal(14, counts[28]); // 1.45 s
        Assert.Equal(14, counts[44]); // no more
        Assert.False(particles.IsPlaying(e));
    }

    [Fact]
    public void Looping_bursts_fire_again_every_cycle()
    {
        var app = NewApp(out var particles);
        var config = Still(loop: true, duration: 0.5f);
        config.Bursts = ParticleBursts.One(new ParticleBurst(0, 4));
        var e = Emitter(app, config);
        Frames(app, 1);
        Assert.Equal(4, particles.Count(e));
        Frames(app, 20); // 1 s more: two more cycles
        Assert.Equal(12, particles.Count(e));
    }

    [Fact]
    public void Prewarm_fills_a_looping_emitter_as_if_it_had_run_a_full_cycle()
    {
        var app = NewApp(out var particles);
        var config = Still(rate: 20, loop: true, duration: 1);
        config.Prewarm = true;
        var e = Emitter(app, config);
        Frames(app, 1);
        Assert.InRange(particles.Count(e), 20, 22); // one second of particles plus this frame's

        var plain = Emitter(app, Still(rate: 20, loop: true, duration: 1));
        Frames(app, 1);
        Assert.Equal(1, particles.Count(plain));
    }

    [Fact]
    public void Particles_die_after_their_lifetime()
    {
        var app = NewApp(out var particles);
        var config = Still(duration: 1);
        config.Lifetime = new ParticleRange(0.3f);
        config.Bursts = ParticleBursts.One(new ParticleBurst(0, 10));
        var e = Emitter(app, config);
        Frames(app, 5);
        Assert.Equal(10, particles.Count(e));
        Frames(app, 2);
        Assert.Equal(0, particles.Count(e));
    }

    [Fact]
    public void Particle_limits_cap_the_count()
    {
        var app = NewApp(out var particles);
        var config = Still(rate: 1000, loop: true);
        config.MaxParticles = 30;
        var e = Emitter(app, config);
        Frames(app, 5);
        Assert.Equal(30, particles.Count(e));

        particles.MaxParticlesPerEmitter = 10;
        particles.Clear(e);
        Frames(app, 5);
        Assert.Equal(10, particles.Count(e));
        Assert.Throws<ArgumentOutOfRangeException>(() => particles.MaxParticlesPerEmitter = -1);
        Assert.Equal(10, particles.TotalCount);
    }

    [Fact]
    public void Play_stop_and_emit_control_an_emitter()
    {
        var app = NewApp(out var particles);
        var config = Still(rate: 10, loop: true);
        config.PlayOnStart = false;
        var e = Emitter(app, config);
        Frames(app, 10);
        Assert.Equal(0, particles.Count(e));
        Assert.False(particles.IsPlaying(e));

        particles.Emit(e, 3);
        Assert.Equal(3, particles.Count(e));
        particles.Play(e);
        Frames(app, 10);
        Assert.Equal(8, particles.Count(e));
        particles.Stop(e);
        Frames(app, 10);
        Assert.Equal(8, particles.Count(e));
        particles.Stop(e, clear: true);
        Assert.Equal(0, particles.Count(e));
    }

    [Fact]
    public void Same_seed_gives_the_same_particles()
    {
        static Vector3[] Run()
        {
            var app = NewApp(out var particles);
            var config = new ParticleEmitter { Rate = 50, Seed = 42, Shape = ParticleShape.Cone, Radius = 2, Lifetime = new ParticleRange(10) };
            var e = Emitter(app, config);
            Frames(app, 10);
            var pool = Pool(particles, e);
            return pool.Items.Take(pool.Count).Select(p => p.Position).ToArray();
        }
        Assert.Equal(Run(), Run());
    }

    // ---------------------------------------------------------------- curves and gradients

    [Fact]
    public void Curves_interpolate_between_keys_and_clamp_outside()
    {
        var linear = ParticleCurve.Linear(2, 4);
        Assert.Equal(2f, linear.Evaluate(-1));
        Assert.Equal(2f, linear.Evaluate(0));
        Assert.Equal(3f, linear.Evaluate(0.5f));
        Assert.Equal(4f, linear.Evaluate(1));
        Assert.Equal(4f, linear.Evaluate(2));

        var peak = ParticleCurve.Peak(0, 1, 0.25f, 0.5f);
        Assert.Equal(0.5f, peak.Evaluate(0.125f), 1e-6f);
        Assert.Equal(1f, peak.Evaluate(0.25f));
        Assert.Equal(0.75f, peak.Evaluate(0.625f), 1e-6f);

        Assert.Equal(1f, default(ParticleCurve).Evaluate(0.3f)); // no keys: no change
        Assert.Equal(7f, new ParticleCurve { Count = 1, Key0 = new CurveKey(0.5f, 7) }.Evaluate(0.9f));
        // Two keys at the same time: a step.
        var step = new ParticleCurve { Count = 3, Key0 = new CurveKey(0, 0), Key1 = new CurveKey(0.5f, 0), Key2 = new CurveKey(0.5f, 1) };
        Assert.Equal(0f, step.Evaluate(0.25f));
        Assert.Equal(1f, step.Evaluate(0.75f));
        // A count above MaxKeys uses the four keys.
        var four = new ParticleCurve { Count = 9, Key0 = new(0, 0), Key1 = new(0.25f, 1), Key2 = new(0.5f, 2), Key3 = new(1, 3) };
        Assert.Equal(2.5f, four.Evaluate(0.75f), 1e-6f);
    }

    [Fact]
    public void Gradients_interpolate_colors_channel_by_channel()
    {
        var g = ColorGradient.Linear(new Color(0, 0, 0, 255), new Color(255, 255, 255, 0));
        Assert.Equal(new Vector4(0, 0, 0, 1), g.Evaluate(0));
        Assert.Equal(new Vector4(0.5f, 0.5f, 0.5f, 0.5f), g.Evaluate(0.5f));
        Assert.Equal(new Vector4(1, 1, 1, 0), g.Evaluate(1.5f));

        var three = ColorGradient.Three(Color.Red, Color.Green, 0.25f, Color.Blue);
        var red = new Vector4(Color.Red.R, Color.Red.G, Color.Red.B, Color.Red.A) / 255f;
        var green = new Vector4(Color.Green.R, Color.Green.G, Color.Green.B, Color.Green.A) / 255f;
        var blue = new Vector4(Color.Blue.R, Color.Blue.G, Color.Blue.B, Color.Blue.A) / 255f;
        Near(Vector4.Lerp(red, green, 0.5f), three.Evaluate(0.125f));
        Near(green, three.Evaluate(0.25f));
        Near(Vector4.Lerp(green, blue, 0.5f), three.Evaluate(0.625f));
        Assert.Equal(Vector4.One, default(ColorGradient).Evaluate(0.5f));
    }

    [Fact]
    public void Ranges_lerp_from_min_to_max()
    {
        var r = new ParticleRange(2, 6);
        Assert.Equal(2f, r.Lerp(0));
        Assert.Equal(4f, r.Lerp(0.5f));
        Assert.Equal(6f, r.Lerp(1));
        Assert.Equal(3f, new ParticleRange(3).Lerp(0.7f));
    }

    // ---------------------------------------------------------------- pools and lifetime

    [Fact]
    public void Pools_are_keyed_by_the_full_entity_so_recycled_ids_start_fresh()
    {
        var app = NewApp(out var particles);
        var config = Still(rate: 10, loop: true);
        var first = Emitter(app, config);
        Frames(app, 20);
        Assert.Equal(10, particles.Count(first));
        var id = first.Id;
        first.Delete();

        // Create entities until the id comes back.
        var spare = new List<Entity>();
        Entity second = default;
        for (var i = 0; i < 1000 && second == default; i++)
        {
            var e = app.World.CreateEntity(new Transform2D(), Still(loop: true) with { PlayOnStart = false });
            if (e.Id == id) second = e;
            else spare.Add(e);
        }
        Assert.True(second != default, "Friflo didn't recycle the deleted entity's id");
        Assert.NotEqual(first, second);
        Assert.False(first.IsAlive);
        Assert.Equal(0, particles.Count(first));
        Assert.Equal(0, particles.Count(second)); // no inherited particles
        Assert.False(particles.IsPlaying(second)); // nor its playing state

        Frames(app, 1);
        Assert.Equal(0, particles.Count(second));
        Assert.Equal(spare.Count + 1, particles.Pools.Count);
    }

    [Fact]
    public void Pools_are_recycled_when_the_entity_or_its_emitter_goes_away()
    {
        var app = NewApp(out var particles);
        var a = Emitter(app, Still(rate: 10, loop: true));
        var b = Emitter(app, Still(rate: 10, loop: true));
        Frames(app, 5);
        Assert.Equal(2, particles.Pools.Count);
        a.Delete();
        b.Remove<ParticleEmitter>();
        Frames(app, 1);
        Assert.Empty(particles.Pools);
        Assert.Equal(0, particles.TotalCount);
    }

    [Fact]
    public void DestroyWhenDone_deletes_the_entity_once_its_particles_are_gone()
    {
        var app = NewApp(out var particles);
        var config = Still(duration: 0.1f);
        config.Lifetime = new ParticleRange(0.3f);
        config.Bursts = ParticleBursts.One(new ParticleBurst(0, 3));
        config.DestroyWhenDone = true;
        var e = Emitter(app, config);
        var keep = Emitter(app, config with { DestroyWhenDone = false });
        Frames(app, 4);
        Assert.True(e.IsAlive, "still has live particles");
        Frames(app, 6);
        Assert.False(e.IsAlive);
        Assert.True(keep.IsAlive);

        // An emitter that never played isn't "done".
        var idle = Emitter(app, config with { PlayOnStart = false });
        Frames(app, 10);
        Assert.True(idle.IsAlive);
    }

    [Fact]
    public void Emit_before_the_first_frame_uses_the_entity_transform()
    {
        var app = NewApp(out var particles);
        var parent = app.World.CreateEntity(new Transform2D(new Vector2(100, 50)));
        var child = Emitter(app, Still() with { PlayOnStart = false }, new Vector2(5, 0));
        parent.AddChild(child);
        var root = Emitter(app, Still() with { PlayOnStart = false }, new Vector2(-30, 7));

        // No RenderMatrix or WorldMatrix yet: they only exist after PostUpdate.
        Assert.False(child.Has<RenderMatrix>());
        particles.Emit(child, 2);
        particles.Emit(root, 1);
        Assert.All(Positions(particles, child), p => Assert.Equal(new Vector3(105, 50, 0), p));
        Assert.Equal(new Vector3(-30, 7, 0), Assert.Single(Positions(particles, root)));

        // Prewarm also runs for a pool created by Emit.
        var warm = Emitter(app, Still(rate: 20, loop: true) with { Prewarm = true });
        particles.Emit(warm, 1);
        Assert.InRange(particles.Count(warm), 20, 22);
    }

    [Fact]
    public void Emit_at_a_point_and_local_space_emitters()
    {
        var app = NewApp(out var particles);
        var world = Emitter(app, Still() with { PlayOnStart = false }, new Vector2(10, 10));
        var local = Emitter(app, Still() with { PlayOnStart = false, Space = ParticleSpace.Local }, new Vector2(10, 10));
        Frames(app, 1);
        particles.Emit(world, 1, new Vector3(3, 4, 0));
        particles.Emit(local, 1, new Vector3(3, 4, 0));
        Assert.Equal(new Vector3(3, 4, 0), Assert.Single(Positions(particles, world)));
        Assert.Equal(new Vector3(-7, -6, 0), Assert.Single(Positions(particles, local))); // stored in the emitter's space

        // A world-space emitter spawns at its current position; moving it doesn't move live particles.
        particles.Emit(world, 1);
        world.Get<Transform2D>().Position = new Vector2(500, 0);
        Frames(app, 1);
        Assert.Contains(new Vector3(10, 10, 0), Positions(particles, world));
    }

    private static void Near(Vector4 expected, Vector4 actual) =>
        Assert.True(Vector4.Distance(expected, actual) < 1e-5f, $"expected {expected}, got {actual}");

    private static Vector3[] Positions(Particles particles, Entity e)
    {
        var pool = Pool(particles, e);
        return pool.Items.Take(pool.Count).Select(p => p.Position).ToArray();
    }
}
