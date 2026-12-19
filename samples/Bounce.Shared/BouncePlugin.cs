using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Transforms;

namespace Bounce;

/// <summary>
/// Spawns balls (some with orbiting moons) and simulates them at the fixed rate. Identical on client
/// and server. The "push" action steers every ball; on a server nothing drives it, so it stays neutral. A host that
/// plays passes <paramref name="globalPush"/> false: its keys steer its own player ball only.
/// </summary>
public sealed class BouncePlugin(int ballCount = 500, bool globalPush = true) : IPlugin
{
    /// <summary>500 balls, steered together by the "push" action.</summary>
    public BouncePlugin() : this(500) { }

    /// <inheritdoc/>
    public void Build(App app)
    {
        var arena = app.Resources.GetOrInsert(() => new Arena(1280, 720));

        if (globalPush) app.AddSystem(Phase.FixedUpdate, new PushSystem(BounceControls.Push(app.Resources.Get<InputActions>())));
        app.AddSystem(Phase.FixedUpdate, new MovementSystem(arena));
        app.AddSystem(Phase.FixedUpdate, new SpinSystem());
        app.OnStartup(a => Spawn(a.World, arena, ballCount));
    }

    private static void Spawn(World world, Arena arena, int count)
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
    public static Entity SpawnBall(World world, Vector2 position, Random rng, int moons = 0)
    {
        var radius = moons > 0 ? 10f + rng.NextSingle() * 6f : 4f + rng.NextSingle() * 12f;
        var angle = rng.NextSingle() * MathF.Tau;
        var speed = 80f + rng.NextSingle() * 220f;
        var rgb = rng.Next(0x404040, 0xFFFFFF);
        var color = new Color((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        var ball = world.CreateEntity(
            new Transform2D(position),
            new Velocity2D { Value = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * speed },
            new Ball { Radius = radius, Color = color });
        ball.EnableInterpolation();
        if (moons == 0) return ball;

        ball.Add(new Spin { Value = (rng.Next(2) == 0 ? -1 : 1) * (1f + rng.NextSingle() * 2f) });
        for (var m = 0; m < moons; m++)
        {
            var offset = new Vector2(radius + 8f + m * 10f, 0f) * (m % 2 == 0 ? 1 : -1);
            var moon = world.CreateEntity(
                new Transform2D(offset),
                new Ball { Radius = 4f + m, Color = new Color(240, 240, 240) });
            ball.AddChild(moon);
        }
        return ball;
    }
}

/// <summary>The input actions shared by the offline and the networked client (the server defines them too, unbound to anything).</summary>
public static class BounceControls
{
    /// <summary>Defines the "push" action: WASD, arrows or the left stick.</summary>
    public static InputAction Push(InputActions actions) => actions.Vector2("push")
        .BindKeys(Key.A, Key.D, Key.W, Key.S)
        .BindKeys(Key.Left, Key.Right, Key.Up, Key.Down)
        .BindStick(GamepadStick.Left);

    /// <summary>Defines the "brake" action (networked player ball only): Space or the bottom face button.</summary>
    public static InputAction Brake(InputActions actions) => actions.Button("brake").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
}

/// <summary>Adds the "push" action to every ball's velocity, capped at <see cref="MaxSpeed"/>.</summary>
public sealed class PushSystem(InputAction push) : QuerySystem<Velocity2D>
{
    /// <summary>Push acceleration and the speed cap, in pixels per second (squared).</summary>
    public const float Accel = 900f, MaxSpeed = 600f;

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        var dv = push.Vector * (Accel * Delta);
        if (dv == Vector2.Zero) return;
        foreach (var chunk in Query.Chunks)
            foreach (ref var vel in chunk.Span1)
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
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        var dt = Delta;
        foreach (var chunk in Query.Chunks)
        {
            var ts = chunk.Span1; var vs = chunk.Span2; var bs = chunk.Span3;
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
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        var dt = Delta;
        foreach (var chunk in Query.Chunks)
        {
            var ts = chunk.Span1; var ss = chunk.Span2;
            for (var i = 0; i < ts.Length; i++)
                ts[i].Rotation = (ts[i].Rotation + ss[i].Value * dt) % MathF.Tau;
        }
    }
}
