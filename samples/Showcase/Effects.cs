using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Showcase;

/// <summary>The weather the panel controls: rain on or off, and the rain emitter that follows the camera.</summary>
internal sealed class Weather
{
    /// <summary>Rain particles per second while it rains.</summary>
    public const float RainRate = 7000f;

    public bool Rain;
    public Entity RainEmitter;
}

/// <summary>
/// The showcase's GPU particles (M22 S6; on the CPU where there is no compute, e.g. OpenGL): the campfire's flames,
/// rising embers and smoke, and rain, a box of streaks above the camera that dies on the depth buffer (it splashes out
/// where it meets the ground, the roofs or the trees).
/// </summary>
internal static class Effects
{
    public static void Add(App app, ShowcaseOptions options)
    {
        var weather = app.Resources.Insert(new Weather { Rain = options.Rain });
        app.OnStartup(a =>
        {
            var world = a.World;
            var fire = new Vector3(Valley.Village.X - 6f, 0, Valley.Village.Z + 4f);
            fire.Y = Valley.Height(fire.X, fire.Z);
            world.CreateEntity(new Transform3D(fire + new Vector3(0, 0.15f, 0)), new ParticleEmitter
            {
                Simulation = ParticleSimulation.Auto, Rate = 70f, MaxParticles = 200, Shape = ParticleShape.Cone, Radius = 0.3f, ConeAngle = 12f,
                Lifetime = new ParticleRange(0.5f, 0.9f), Speed = new ParticleRange(0.8f, 1.6f), Size = new ParticleRange(0.35f, 0.6f),
                SizeOverLifetime = ParticleCurve.Linear(1f, 0.1f), Blend = ParticleBlend.Additive, Turbulence = 2f, TurbulenceFrequency = 1.5f,
                ColorOverLifetime = ColorGradient.Three(new Color(255, 230, 140), new Color(255, 120, 30), 0.45f, new Color(120, 20, 0, 0)), Seed = 7,
            }, new Name("Flames"));
            world.CreateEntity(new Transform3D(fire + new Vector3(0, 0.3f, 0)), new ParticleEmitter
            {
                Simulation = ParticleSimulation.Auto, Rate = 30f, MaxParticles = 200, Shape = ParticleShape.Cone, Radius = 0.35f, ConeAngle = 20f,
                Lifetime = new ParticleRange(2f, 3.5f), Speed = new ParticleRange(1f, 2.4f), Size = new ParticleRange(0.03f, 0.06f), Drag = 0.4f,
                Gravity = new Vector3(0, 0.3f, 0), Turbulence = 3f, TurbulenceFrequency = 0.8f, Blend = ParticleBlend.Additive,
                ColorOverLifetime = ColorGradient.Three(new Color(255, 220, 120), new Color(255, 110, 20), 0.5f, new Color(200, 40, 0, 0)), Seed = 8,
            }, new Name("Embers"));
            world.CreateEntity(new Transform3D(fire + new Vector3(0, 1f, 0)), new ParticleEmitter
            {
                Simulation = ParticleSimulation.Auto, Rate = 8f, MaxParticles = 60, Shape = ParticleShape.Cone, Radius = 0.2f, ConeAngle = 10f,
                Lifetime = new ParticleRange(4f, 6f), Speed = new ParticleRange(0.5f, 0.9f), Size = new ParticleRange(0.5f, 0.8f),
                SizeOverLifetime = ParticleCurve.Linear(1f, 4f), AlphaOverLifetime = ParticleCurve.Peak(0f, 0.35f, 0.2f, 0f), Turbulence = 0.6f,
                Tint = new Color(120, 118, 115), Lighting = ParticleLighting.Lit | ParticleLighting.Fog, Seed = 9,
            }, new Name("Smoke"));

            // Rain: a thin streak down the middle of camera-facing cards (a 16x64 texture), falling at about 15 m/s.
            var textures = a.Resources.Get<Textures>();
            var streak = new Color[16 * 64];
            for (var y = 0; y < 64; y++)
                for (var x = 0; x < 16; x++)
                {
                    var across = MathF.Max(0f, 1f - MathF.Abs(x - 7.5f) / 1.5f); // about 2 texels wide
                    var along = MathF.Sin(MathF.PI * y / 63f); // fades in and out along the streak
                    streak[y * 16 + x] = new Color(255, 255, 255, (byte)(255 * across * along));
                }
            var texture = textures.Create(16, 64, streak);
            textures.SetFilter(texture, TextureFilter.Bilinear);
            weather.RainEmitter = world.CreateEntity(new Transform3D(), new ParticleEmitter
            {
                Simulation = ParticleSimulation.Auto, Rate = weather.Rain ? Weather.RainRate : 0f, MaxParticles = 16_000, Shape = ParticleShape.Box,
                BoxSize = new Vector3(44f, 1f, 44f), Direction = -Vector3.UnitY, ConeAngle = 0f, Lifetime = new ParticleRange(1.6f),
                Speed = new ParticleRange(13f, 16f), Size = new ParticleRange(0.4f, 0.6f), Texture = texture, Tint = new Color(200, 210, 225, 120),
                Collision = ParticleCollision.Kill, Lighting = ParticleLighting.Fog, Prewarm = weather.Rain, Seed = 10,
            }, new Name("Rain"));
        });
        app.AddSystem(Phase.Update, new WeatherSystem(weather, app.Resources.Get<CameraState>()), SystemOrder.Late + 5);
    }
}

/// <summary>Keeps the rain above the camera and turns it on and off.</summary>
internal sealed class WeatherSystem(Weather weather, CameraState camera) : GameSystem
{
    private bool? _applied;

    protected override void OnUpdate()
    {
        if (!weather.RainEmitter.IsAlive) return;
        weather.RainEmitter.Get<Transform3D>().Position = camera.Position + new Vector3(0, 14f, 0);
        if (_applied == weather.Rain) return;
        _applied = weather.Rain;
        weather.RainEmitter.Get<ParticleEmitter>().Rate = weather.Rain ? Weather.RainRate : 0f;
        // Rain also thickens the distance fog (the valley's clear-weather fog starts at 90 m).
        App.Resources.Get<Lighting>().Fog = weather.Rain ? new Fog(Color.White, 30f, 200f) : new Fog(Color.White, 90f, 320f);
    }
}
