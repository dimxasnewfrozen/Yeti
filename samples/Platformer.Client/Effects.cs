using System.Numerics;
using Platformer;
using Yeti;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Transforms;

/// <summary>
/// Particle effects (client only): dust puffs at the player's feet on jump and landing, and a sparkle burst when a coin
/// is collected. The dust comes from one persistent world-space emitter that only emits on request; each coin burst is
/// a one-shot emitter entity that deletes itself when its last particle dies.
/// </summary>
sealed class Effects
{
    private static readonly Vector2 Feet = new(0, 8); // the player box is 16 px tall

    public Effects(App app)
    {
        var world = app.World;
        var particles = app.Resources.Get<Particles>();
        var level = app.Resources.Get<Level>();
        var events = app.Resources.Get<GameEvents>();

        var dust = world.CreateEntity(new Transform2D(), new ParticleEmitter
        {
            PlayOnStart = false,
            Loop = false,
            Rate = 0,
            MaxParticles = 64,
            Shape = ParticleShape.Cone,
            Direction = new Vector3(0, -1, 0), // up (2D is y-down)
            ConeAngle = 80,
            Radius = 4,
            Speed = new ParticleRange(12, 36),
            Lifetime = new ParticleRange(0.3f, 0.55f),
            Size = new ParticleRange(3, 5),
            Drag = 4,
            Gravity = new Vector3(0, -10, 0),
            Tint = new Color(225, 210, 185),
            SizeOverLifetime = ParticleCurve.Linear(0.8f, 1.8f),
            AlphaOverLifetime = ParticleCurve.Linear(0.85f, 0),
            Look = ParticleLook.Soft,
        }, new DrawOrder(1, 0.5f)); // with the player, in front of it
        dust.AddTag<Persistent>(); // survives level switches, like the camera

        void Puff(int count)
        {
            if (!level.Player.IsAlive) return;
            var at = level.Player.Get<Transform2D>().Position + Feet;
            particles.Emit(dust, count, new Vector3(at, 0));
        }
        events.Jumped += () => Puff(6);
        events.Landed += () => Puff(10);

        events.CoinCollected += at => world.CreateEntity(new Transform2D(at), new ParticleEmitter
        {
            Loop = false,
            Duration = 0.1f,
            Rate = 0,
            Bursts = ParticleBursts.One(new ParticleBurst(0, 18)),
            Shape = ParticleShape.Sphere,
            Radius = 3,
            Speed = new ParticleRange(40, 90),
            Lifetime = new ParticleRange(0.35f, 0.6f),
            Size = new ParticleRange(2, 3.5f),
            Gravity = new Vector3(0, 160, 0),
            Drag = 1.5f,
            ColorOverLifetime = ColorGradient.Three(new Color(255, 255, 210), Color.Gold, 0.4f, new Color(255, 140, 40, 0)),
            Look = ParticleLook.Circle,
            Blend = ParticleBlend.Additive,
            DestroyWhenDone = true,
        }, new DrawOrder(3));
    }
}
