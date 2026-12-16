using System.Numerics;
using Friflo.Engine.ECS;
using Friflo.Engine.ECS.Systems;
using Yeti;
using Yeti.Input;
using Yeti.Transforms;

namespace Bounce;

/// <summary>
/// Spawns balls (some with orbiting moons) and simulates them at the fixed rate. Identical on client
/// and server. The "push" action steers every ball; on a server nothing drives it, so it stays neutral.
/// </summary>
public sealed class BouncePlugin(int ballCount = 500) : IPlugin
{
    public BouncePlugin() : this(500) { }

    public void Build(App app)
    {
        var arena = app.Resources.GetOrInsert(() => new Arena(1280, 720));
        var push = app.Resources.Get<InputActions>().Vector2("push")
            .BindKeys(Key.A, Key.D, Key.W, Key.S)
            .BindKeys(Key.Left, Key.Right, Key.Up, Key.Down)
            .BindStick(GamepadStick.Left);

        app.AddSystem(Phase.FixedUpdate, new PushSystem(push));
        app.AddSystem(Phase.FixedUpdate, new MovementSystem(arena));
        app.AddSystem(Phase.FixedUpdate, new SpinSystem());
        app.OnStartup(a => Spawn(a.World, arena, ballCount));
    }

    private static void Spawn(EntityStore world, Arena arena, int count)
    {
        var rng = new Random(1234); // deterministic: client and server spawn the same world
        for (var i = 0; i < count; i++)
        {
            var pos = new Vector2(16 + rng.NextSingle() * (arena.Width - 32), 16 + rng.NextSingle() * (arena.Height - 32));
            SpawnBall(world, pos, rng, moons: i % 16 == 0 ? 1 + rng.Next(2) : 0); // ~1 in 16 has moons
        }
    }

    /// <summary>
    /// Creates a bouncing ball with a random size, colour and velocity. With <paramref name="moons"/> &gt; 0
    /// it also spins and gets that many small children at fixed local offsets, so they orbit purely
    /// through transform propagation.
    /// </summary>
    public static Entity SpawnBall(EntityStore world, Vector2 position, Random rng, int moons = 0)
    {
        var radius = moons > 0 ? 10f + rng.NextSingle() * 6f : 4f + rng.NextSingle() * 12f;
        var angle = rng.NextSingle() * MathF.Tau;
        var speed = 80f + rng.NextSingle() * 220f;
        var rgba = 0xFF000000u | (uint)rng.Next(0x404040, 0xFFFFFF);

        var ball = world.CreateEntity(
            new Transform2D(position),
            new Velocity2D { Value = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * speed },
            new Ball { Radius = radius, Rgba = rgba });
        ball.EnableInterpolation();
        if (moons == 0) return ball;

        ball.AddComponent(new Spin { Value = (rng.Next(2) == 0 ? -1 : 1) * (1f + rng.NextSingle() * 2f) });
        for (var m = 0; m < moons; m++)
        {
            var offset = new Vector2(radius + 8f + m * 10f, 0f) * (m % 2 == 0 ? 1 : -1);
            var moon = world.CreateEntity(
                new Transform2D(offset),
                new Ball { Radius = 4f + m, Rgba = 0xFFF0F0F0u });
            ball.AddChild(moon);
        }
        return ball;
    }
}

/// <summary>Adds the "push" action to every ball's velocity, capped at <see cref="MaxSpeed"/>.</summary>
public sealed class PushSystem(InputAction push) : QuerySystem<Velocity2D>
{
    public const float Accel = 900f, MaxSpeed = 600f;

    protected override void OnUpdate()
    {
        var dv = push.Vector * (Accel * Tick.deltaTime);
        if (dv == Vector2.Zero) return;
        foreach (var (velocities, _) in Query.Chunks)
            foreach (ref var vel in velocities.Span)
            {
                vel.Value += dv;
                if (vel.Value.LengthSquared() > MaxSpeed * MaxSpeed)
                    vel.Value = Vector2.Normalize(vel.Value) * MaxSpeed;
            }
    }
}

/// <summary>Moves free balls and bounces them off the arena edges. Moons have no velocity, so they're skipped.</summary>
public sealed class MovementSystem(Arena arena) : QuerySystem<Transform2D, Velocity2D, Ball>
{
    protected override void OnUpdate()
    {
        var dt = Tick.deltaTime;
        foreach (var (transforms, velocities, balls, _) in Query.Chunks)
        {
            var ts = transforms.Span; var vs = velocities.Span; var bs = balls.Span;
            for (var i = 0; i < ts.Length; i++)
            {
                ref var pos = ref ts[i].Position;
                ref var vel = ref vs[i].Value;
                var r = bs[i].Radius;
                pos += vel * dt;
                if (pos.X < r || pos.X > arena.Width - r) { vel.X = -vel.X; pos.X = Math.Clamp(pos.X, r, arena.Width - r); }
                if (pos.Y < r || pos.Y > arena.Height - r) { vel.Y = -vel.Y; pos.Y = Math.Clamp(pos.Y, r, arena.Height - r); }
            }
        }
    }
}

/// <summary>Rotates spinning entities. Their children orbit because propagation applies the parent's rotation.</summary>
public sealed class SpinSystem : QuerySystem<Transform2D, Spin>
{
    protected override void OnUpdate()
    {
        var dt = Tick.deltaTime;
        foreach (var (transforms, spins, _) in Query.Chunks)
        {
            var ts = transforms.Span; var ss = spins.Span;
            for (var i = 0; i < ts.Length; i++)
                ts[i].Rotation = (ts[i].Rotation + ss[i].Value * dt) % MathF.Tau;
        }
    }
}
