using System.Numerics;
using Yeti;
using Yeti.Net;
using Yeti.Transforms;

namespace Bounce;

/// <summary>One fixed tick of a player's input, sent client → server (D-023 input commands).</summary>
public struct BounceInput
{
    /// <summary>Bit in <see cref="Buttons"/>: brake the player ball.</summary>
    public const byte Brake = 1;

    /// <summary>The push direction, length 0–1.</summary>
    public Vector2 Push;

    /// <summary>Button bits, e.g. <see cref="Brake"/>.</summary>
    public byte Buttons;
}

/// <summary>The network contract shared by Bounce.Server and the networked Bounce.Client.</summary>
public static class BounceNet
{
    /// <summary>Handshake game name; client and server must match.</summary>
    public const string GameId = "yeti.bounce";

    /// <summary>Bump when the replicated components or <see cref="BounceInput"/> change.</summary>
    public const int ProtocolVersion = 2;

    /// <summary>
    /// Positions to 1/100 pixel, scales to 1/1000, rotations in 12 bits (about 0.09°): plenty for a 1280×720 arena
    /// drawn in pixels. Quantized values travel as small deltas against what the client already has.
    /// </summary>
    public static readonly NetPrecision TransformPrecision = new() { Step = 0.01f, ScaleStep = 0.001f, AngleBits = 12 };

    /// <summary>Velocities (pixels per second) to 1/100: the client needs them to predict its own ball.</summary>
    public static readonly NetPrecision VelocityPrecision = new() { Step = 0.01f };

    /// <summary>The default UDP port.</summary>
    public const int DefaultPort = 7777;

    /// <summary>Registers what Bounce replicates and its input command. Both sides call this, so the order matches.</summary>
    public static void Configure(NetEndpoint net)
    {
        net.Replicate<Transform2D>(TransformPrecision);
        net.Replicate<Ball>(); // set once at spawn: exact
        net.Replicate<Velocity2D>(VelocityPrecision);
        net.RegisterInput<BounceInput>();
    }

    /// <summary>
    /// Client-side prediction of the player's own ball (D-033): the client tags its ball <c>Predicted</c>
    /// (<see cref="NetClientConfig.PredictOwned"/>) and simulates it with the same steering and movement the server
    /// runs, so it responds at once instead of a round trip later. Only that ball is re-simulated on a correction;
    /// the other balls stay interpolated. Call on the client after <see cref="Configure"/>.
    /// </summary>
    public static void AddPrediction(App app, NetClient client)
    {
        var arena = app.Resources.GetOrInsert(() => new Arena(1280, 720)); // the server's arena
        client.AddPredictedSystem(new PlayerControlSystem(client), SystemOrder.BeforePhysics + 10); // after the input is written
        client.AddPredictedSystem(new MovementSystem(arena));
    }
}

/// <summary>
/// Server gameplay on top of <see cref="BouncePlugin"/>: replicates every ball, gives each connected client a player
/// ball it steers with <see cref="BounceInput"/>, and removes it when the client leaves. Add after <c>NetServerPlugin</c>.
/// Works the same on a dedicated server and on a host that plays (<c>NetServerConfig.LocalPlayer</c>): the host's
/// own player is just another connection.
/// </summary>
/// <param name="relevanceRadius">Interest management demo: when above 0, each client is sent only the balls within
/// this many pixels of its player ball (plus every player ball). 0 sends everything.</param>
public sealed class BounceServerPlugin(float relevanceRadius) : IPlugin
{
    /// <summary>A server that sends every ball to every client (no interest management).</summary>
    public BounceServerPlugin() : this(0) { }

    /// <inheritdoc/>
    public void Build(App app)
    {
        var server = app.Resources.Get<NetServer>();
        BounceNet.Configure(server);
        var arena = app.Resources.GetOrInsert(() => new Arena(1280, 720));
        var players = app.Resources.GetOrInsert(() => new BouncePlayers());
        if (relevanceRadius > 0) server.Relevance = new NearPlayerRelevance(players, relevanceRadius);
        app.AddSystem(Phase.PreUpdate, new PlayerLifecycleSystem(server.Events, arena, players));
        server.AddPredictedSystem(new PlayerControlSystem(server), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.PostUpdate, new ReplicateBallsSystem());
    }
}

/// <summary>Each connection's player ball, by <see cref="ConnectionId.Value"/>. A server resource.</summary>
public sealed class BouncePlayers
{
    /// <summary>Player balls by connection id.</summary>
    public readonly Dictionary<int, Entity> ByConnection = new();
}

/// <summary>
/// A sample <see cref="IRelevanceFilter"/>: a client sees every player ball, and other balls only within
/// <paramref name="radius"/> pixels of its own player ball (moons go with their planet). Balls leaving the circle
/// despawn on that client and come back with their full state when they re-enter.
/// </summary>
public sealed class NearPlayerRelevance(BouncePlayers players, float radius) : IRelevanceFilter
{
    private readonly float _radiusSquared = radius * radius;
    private Vector2 _center;
    private bool _hasPlayer;

    /// <inheritdoc/>
    public void BeginConnection(ConnectionId connection)
    {
        _hasPlayer = players.ByConnection.TryGetValue(connection.Value, out var player) && player.IsAlive;
        if (_hasPlayer) _center = player.Get<Transform2D>().Position;
    }

    /// <inheritdoc/>
    public bool IsRelevant(ConnectionId connection, Entity entity)
    {
        if (!_hasPlayer || entity.Has<NetOwner>()) return true; // no player yet: everything; players: always
        var root = entity.Parent.IsAlive ? entity.Parent : entity;
        return !root.TryGet<Transform2D>(out var t) || Vector2.DistanceSquared(t.Position, _center) <= _radiusSquared;
    }
}

/// <summary>Spawns a player ball when a client connects and deletes it (with its children) when it disconnects.</summary>
public sealed class PlayerLifecycleSystem(NetEvents events, Arena arena, BouncePlayers players) : GameSystem
{
    /// <summary>A player ball's radius, in pixels.</summary>
    public const float Radius = 22f;
    private static readonly Color[] Colors = [Color.Red, Color.SkyBlue, Color.Lime, Color.Orange, Color.Purple, Color.Pink, Color.Yellow, Color.Beige];
    private readonly Dictionary<int, Entity> _players = players.ByConnection;

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        foreach (var e in events.Connected)
        {
            var id = e.Connection;
            var angle = id.Value * 2.4f; // spread spawn points around the centre so players don't overlap
            var spawn = new Vector2(arena.Width / 2, arena.Height / 2) + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * 160f;
            var ball = World.CreateEntity(
                new Transform2D(spawn),
                new Velocity2D(),
                new Ball { Radius = Radius, Color = Colors[(id.Value - 1) % Colors.Length] },
                new NetOwner(id));
            ball.EnableInterpolation();
            ball.AddTag<Replicated>();
            _players[id.Value] = ball;
        }
        foreach (var e in events.Disconnected)
            if (_players.Remove(e.Connection.Value, out var ball) && ball.IsAlive)
                ball.DeleteTree();
    }
}

/// <summary>
/// Steers each player ball with its owner's input command for this tick; player balls have drag. Shared: the server
/// runs it for every player ball, a predicting client for its own (via <see cref="NetEndpoint.AddPredictedSystem"/>,
/// which also re-runs it when replaying ticks).
/// </summary>
public sealed class PlayerControlSystem(NetEndpoint net) : QuerySystem<Velocity2D, NetOwner>
{
    /// <summary>Velocity damping per second: normally, and while the brake button is held.</summary>
    public const float Drag = 0.8f, BrakeDrag = 5f;

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        var dt = Delta;
        foreach (var chunk in Query.Chunks)
        {
            var vs = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < vs.Length; i++)
            {
                ref var vel = ref vs[i].Value;
                net.TryGetCommand<BounceInput>(entities[i], out var cmd); // default (no push) until the first command arrives
                var push = cmd.Push.LengthSquared() > 1 ? Vector2.Normalize(cmd.Push) : cmd.Push;
                vel += push * (PushSystem.Accel * dt);
                vel *= MathF.Max(0, 1 - ((cmd.Buttons & BounceInput.Brake) != 0 ? BrakeDrag : Drag) * dt);
                if (vel.LengthSquared() > PushSystem.MaxSpeed * PushSystem.MaxSpeed)
                    vel = Vector2.Normalize(vel) * PushSystem.MaxSpeed;
            }
        }
    }
}

/// <summary>Tags every ball (moons included, so the parent link replicates) for replication, including clicked-in ones.</summary>
public sealed class ReplicateBallsSystem : QuerySystem<Ball>
{
    private CommandBuffer _commands = null!;

    /// <inheritdoc/>
    protected override void OnAttach()
    {
        Query.WithoutTag<Replicated>();
        _commands = World.CreateCommandBuffer();
    }

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            foreach (var id in chunk.Entities.Ids)
                _commands.AddTag<Replicated>(id);
        _commands.Playback();
    }
}
