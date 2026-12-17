using System.Numerics;
using Yeti;
using Yeti.Net;
using Yeti.Transforms;

namespace YetiGame;

/// <summary>Names the client, the server and the editor share.</summary>
public static class GameInfo
{
    /// <summary>The first scene, relative to the assets folder ("startupScene" in yeti.project.json too).</summary>
    public const string StartupScene = "main.scene.json";
}

/// <summary>A round, coloured thing in the arena. Replicated; clients draw it as a circle.</summary>
public struct Ball : IComponent
{
    /// <summary>Radius in pixels.</summary>
    public float Radius;

    /// <summary>Its colour.</summary>
    public Color Color;

    /// <summary>A 20-pixel sky-blue ball.</summary>
    public Ball()
    {
        Radius = 20;
        Color = Color.SkyBlue;
    }
}

/// <summary>Linear velocity in pixels per second. Server-side only: clients receive positions.</summary>
public struct Velocity2D : IComponent
{
    /// <summary>The velocity.</summary>
    public Vector2 Value;
}

/// <summary>One fixed tick of a player's input, sent from the client to the server.</summary>
public struct PlayerInput
{
    /// <summary>The direction to accelerate in, length 0 to 1.</summary>
    public Vector2 Move;
}

/// <summary>The playfield: balls bounce off its edges. A resource; the arena is centred on the origin.</summary>
public sealed class Arena
{
    /// <summary>Half the arena's width and height, in pixels.</summary>
    public Vector2 HalfSize { get; set; } = new(600, 320);
}

/// <summary>The network contract. The client and the server both call <see cref="Configure"/>, so the order matches.</summary>
public static class GameNet
{
    /// <summary>Handshake game name; the client and the server must match.</summary>
    public const string GameId = "yetigame";

    /// <summary>Bump when the replicated components or <see cref="PlayerInput"/> change.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>The default UDP port.</summary>
    public const int DefaultPort = 7777;

    /// <summary>Registers what is replicated and the input command.</summary>
    public static void Configure(NetEndpoint net)
    {
        net.Replicate<Transform2D>();
        net.Replicate<Ball>();
        net.RegisterInput<PlayerInput>();
    }
}

/// <summary>The simulation: moves balls and bounces them off the arena. The server and the editor add it.</summary>
public sealed class YetiGamePlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var arena = app.Resources.GetOrInsert(() => new Arena());
        app.AddSystem(Phase.FixedUpdate, new MovementSystem(arena));
    }
}

/// <summary>
/// The server's side of the game: a player ball for each client that connects (removed when it leaves), steered by
/// that client's <see cref="PlayerInput"/>, and every ball replicated. Add after <c>NetServerPlugin</c>.
/// </summary>
public sealed class GameServerPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var server = app.Resources.Get<NetServer>();
        GameNet.Configure(server);
        app.AddSystem(Phase.PreUpdate, new PlayerLifecycleSystem(server.Events));
        app.AddSystem(Phase.FixedUpdate, new PlayerControlSystem(server), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.PostUpdate, new ReplicateBallsSystem());
    }
}

/// <summary>Moves every ball with a velocity and bounces it off the arena's edges.</summary>
public sealed class MovementSystem(Arena arena) : QuerySystem<Transform2D, Velocity2D, Ball>
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var dt = Delta;
        var half = arena.HalfSize;
        foreach (var chunk in Query.Chunks)
        {
            var ts = chunk.Span1;
            var vs = chunk.Span2;
            var bs = chunk.Span3;
            for (var i = 0; i < ts.Length; i++)
            {
                ref var pos = ref ts[i].Position;
                ref var vel = ref vs[i].Value;
                var r = bs[i].Radius;
                pos += vel * dt;
                if (MathF.Abs(pos.X) > half.X - r) { vel.X = -vel.X; pos.X = Math.Clamp(pos.X, -half.X + r, half.X - r); }
                if (MathF.Abs(pos.Y) > half.Y - r) { vel.Y = -vel.Y; pos.Y = Math.Clamp(pos.Y, -half.Y + r, half.Y - r); }
            }
        }
    }
}

/// <summary>Spawns a player ball when a client connects and deletes it when the client leaves.</summary>
public sealed class PlayerLifecycleSystem(NetEvents events) : GameSystem
{
    private static readonly Color[] Colors = [Color.Red, Color.Lime, Color.Orange, Color.Purple, Color.Pink, Color.Yellow];
    private readonly Dictionary<int, Entity> _players = new();

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        foreach (var e in events.Connected)
        {
            var id = e.Connection.Value;
            var angle = id * 2.4f; // spread spawn points so players don't overlap
            var ball = World.CreateEntity(
                new Transform2D(new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * 150f),
                new Velocity2D(),
                new Ball { Radius = 24, Color = Colors[(id - 1) % Colors.Length] },
                new NetOwner(e.Connection));
            ball.EnableInterpolation();
            _players[id] = ball;
        }
        foreach (var e in events.Disconnected)
            if (_players.Remove(e.Connection.Value, out var ball) && ball.IsAlive)
                ball.DeleteTree();
    }
}

/// <summary>Accelerates each player ball with its owner's input for this tick; player balls have drag.</summary>
public sealed class PlayerControlSystem(NetEndpoint net) : QuerySystem<Velocity2D, NetOwner>
{
    /// <summary>Acceleration in pixels per second squared, and drag per second.</summary>
    public const float Accel = 1200f, Drag = 2f;

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var dt = Delta;
        foreach (var chunk in Query.Chunks)
        {
            var vs = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < vs.Length; i++)
            {
                net.TryGetCommand<PlayerInput>(entities[i], out var input); // no input yet: default (no move)
                var move = input.Move.LengthSquared() > 1 ? Vector2.Normalize(input.Move) : input.Move;
                ref var vel = ref vs[i].Value;
                vel += move * (Accel * dt);
                vel *= MathF.Max(0, 1 - Drag * dt);
            }
        }
    }
}

/// <summary>Tags every ball for replication, including the ones loaded from the scene.</summary>
public sealed class ReplicateBallsSystem : QuerySystem<Ball>
{
    private CommandBuffer _commands = null!;

    /// <inheritdoc />
    protected override void OnAttach()
    {
        Query.WithoutTag<Replicated>();
        _commands = World.CreateCommandBuffer();
    }

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            foreach (var id in chunk.Entities.Ids)
                _commands.AddTag<Replicated>(id);
        _commands.Playback();
    }
}
