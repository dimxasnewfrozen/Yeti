using System.Numerics;
using Friflo.Engine.ECS;
using Friflo.Engine.ECS.Systems;
using Yeti;

namespace Bounce;

/// <summary>Spawns balls and simulates them at the fixed rate. Identical on client and server.</summary>
public sealed class BouncePlugin(int ballCount = 500) : IPlugin
{
    public BouncePlugin() : this(500) { }

    public void Build(App app)
    {
        var arena = app.Resources.GetOrInsert(() => new Arena(1280, 720));
        app.AddSystem(Phase.FixedUpdate, new MovementSystem(arena));
        app.OnStartup(a => Spawn(a.World, arena, ballCount));
    }

    private static void Spawn(EntityStore world, Arena arena, int count)
    {
        var rng = new Random(1234); // deterministic: client and server spawn the same world
        for (var i = 0; i < count; i++)
        {
            var radius = 4f + rng.NextSingle() * 12f;
            var pos = new Vector2(
                radius + rng.NextSingle() * (arena.Width - 2 * radius),
                radius + rng.NextSingle() * (arena.Height - 2 * radius));
            var angle = rng.NextSingle() * MathF.Tau;
            var speed = 80f + rng.NextSingle() * 220f;
            var rgba = 0xFF000000u | (uint)rng.Next(0x404040, 0xFFFFFF);

            world.CreateEntity(
                new Position2D { Value = pos },
                new PreviousPosition2D { Value = pos },
                new Velocity2D { Value = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * speed },
                new Ball { Radius = radius, Rgba = rgba });
        }
    }
}

public sealed class MovementSystem(Arena arena) : QuerySystem<Position2D, PreviousPosition2D, Velocity2D, Ball>
{
    protected override void OnUpdate()
    {
        var dt = Tick.deltaTime;
        Query.ForEachEntity((ref Position2D pos, ref PreviousPosition2D prev, ref Velocity2D vel, ref Ball ball, Entity _) =>
        {
            prev.Value = pos.Value;
            pos.Value += vel.Value * dt;

            if (pos.Value.X < ball.Radius || pos.Value.X > arena.Width - ball.Radius)
            {
                vel.Value.X = -vel.Value.X;
                pos.Value.X = Math.Clamp(pos.Value.X, ball.Radius, arena.Width - ball.Radius);
            }
            if (pos.Value.Y < ball.Radius || pos.Value.Y > arena.Height - ball.Radius)
            {
                vel.Value.Y = -vel.Value.Y;
                pos.Value.Y = Math.Clamp(pos.Value.Y, ball.Radius, arena.Height - ball.Radius);
            }
        });
    }
}
