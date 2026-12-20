using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Transforms;

/// <summary>
/// M22 S6: <c>--gpu-particles [count]</c> adds an ember fountain of <c>count</c> GPU-simulated particles (default
/// 1,000,000) beside the pyramid: curl-noise turbulence, gravity, and bounces off the ground through the scene's depth
/// buffer. It needs the SDL3 backend (<c>--backend sdl3</c>); on raylib it runs on the CPU, capped at
/// <see cref="Particles.MaxParticlesPerEmitter"/>. P switches it between the GPU and the CPU; the stats go to the log.
/// </summary>
internal static class GpuParticlesDemo
{
    public static readonly Vector3 Position = new(-7f, 0f, -6f);

    public static void Add(App app, string[] args)
    {
        var at = Array.IndexOf(args, "--gpu-particles");
        if (at < 0) return;
        var count = at + 1 < args.Length && int.TryParse(args[at + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 1_000_000;
        var toggle = app.Resources.Get<InputActions>().Button("gpu-particles.toggle").Bind(Key.P);
        app.OnStartup(a =>
        {
            var particles = a.Resources.Get<Particles>();
            particles.Gpu.Capacity = Math.Clamp(count, 1, GpuParticleSettings.MaxCapacity);
            const float life = 3f; // one lifetime, so the live-count estimate is exact and the pool fills to count
            var fountain = a.World.CreateEntity(new Transform3D(Position), new ParticleEmitter
            {
                Simulation = ParticleSimulation.Gpu,
                Rate = count / life,
                MaxParticles = count,
                Duration = 4f,
                Prewarm = true, // starts full
                Shape = ParticleShape.Cone,
                Radius = 0.8f,
                ConeAngle = 38f,
                Speed = new ParticleRange(5f, 12f),
                Lifetime = new ParticleRange(life),
                Size = new ParticleRange(0.02f, 0.06f),
                Gravity = new Vector3(0, -6f, 0),
                Drag = 0.15f,
                Turbulence = 7f,
                TurbulenceFrequency = 0.35f,
                Collision = ParticleCollision.Bounce,
                Bounciness = 0.45f,
                Tint = new Color(255, 255, 255, 110), // a million of them add up: each one faint
                ColorOverLifetime = ColorGradient.Three(new Color(255, 245, 190), new Color(255, 140, 30), 0.3f, new Color(160, 30, 200, 0)),
                Look = ParticleLook.Soft,
                Blend = ParticleBlend.Additive,
            });
            a.AddSystem(Phase.Update, new GpuParticlesToggleSystem(fountain, toggle, particles));
            a.Log.LogInformation("GPU particles: {Count:N0} in an ember fountain at {Position}; P switches GPU/CPU.", count, Position);
        });
    }
}

/// <summary>P: the fountain's simulation between the GPU and the CPU; logs the GPU stats once a second.</summary>
internal sealed class GpuParticlesToggleSystem(Entity fountain, InputAction toggle, Particles particles) : GameSystem
{
    private float _elapsed;

    protected override void OnUpdate()
    {
        if (!fountain.IsAlive) return;
        if (toggle.WasPressed)
        {
            ref var emitter = ref fountain.Get<ParticleEmitter>();
            emitter.Simulation = emitter.Simulation == ParticleSimulation.Cpu ? ParticleSimulation.Gpu : ParticleSimulation.Cpu;
            App.Log.LogInformation("Ember fountain: simulated on the {Where}.", emitter.Simulation == ParticleSimulation.Cpu ? "CPU" : "GPU");
        }
        _elapsed += Delta;
        if (_elapsed < 1f) return;
        _elapsed = 0;
        var stats = particles.GpuStats;
        App.Log.LogInformation("GPU particles: {Alive:N0} alive (estimate) of {Capacity:N0}, {Spawned:N0} spawned, {Passes} compute passes; fountain holds {Count:N0}.",
            stats.EstimatedAlive, stats.Capacity, stats.Spawned, stats.ComputePasses, particles.Count(fountain));
    }
}
