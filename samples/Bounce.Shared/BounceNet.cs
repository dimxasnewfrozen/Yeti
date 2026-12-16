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
    public const int ProtocolVersion = 1;

    /// <summary>The default UDP port.</summary>
    public const int DefaultPort = 7777;

    /// <summary>Registers what Bounce replicates and its input command. Both sides call this, so the order matches.</summary>
    public static void Configure(NetEndpoint net)
    {
        net.Replicate<Transform2D>();
        net.Replicate<Ball>();
        net.RegisterInput<BounceInput>();
    }
}

/// <summary>
/// Server gameplay on top of <see cref="BouncePlugin"/>: replicates every ball, gives each connected client a player
/// ball it steers with <see cref="BounceInput"/>, and removes it when the client leaves. Add after <c>NetServerPlugin</c>.
/// </summary>
public sealed class BounceServerPlugin : IPlugin
{
    public void Build(App app)
    {
        var server = app.Resources.Get<NetServer>();
        BounceNet.Configure(server);
        var arena = app.Resources.GetOrInsert(() => new Arena(1280, 720));
        app.AddSystem(Phase.PreUpdate, new PlayerLifecycleSystem(server.Events, arena));
        app.AddSystem(Phase.FixedUpdate, new PlayerInputSystem(app.Resources.Get<ServerInputs<BounceInput>>()), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.PostUpdate, new ReplicateBallsSystem());
    }
}

/// <summary>Spawns a player ball when a client connects and deletes it (with its children) when it disconnects.</summary>
public sealed class PlayerLifecycleSystem(NetEvents events, Arena arena) : GameSystem
{
    public const float Radius = 22f;
    private static readonly Color[] Colors = [Color.Red, Color.SkyBlue, Color.Lime, Color.Orange, Color.Purple, Color.Pink, Color.Yellow, Color.Beige];
    private readonly Dictionary<int, Entity> _players = new();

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

/// <summary>Steers each player ball with its owner's input command for this tick; player balls have drag.</summary>
public sealed class PlayerInputSystem(ServerInputs<BounceInput> inputs) : QuerySystem<Velocity2D, NetOwner>
{
    public const float Drag = 0.8f, BrakeDrag = 5f;

    protected override void OnUpdate()
    {
        var dt = Delta;
        foreach (var chunk in Query.Chunks)
        {
            var vs = chunk.Span1; var os = chunk.Span2;
            for (var i = 0; i < vs.Length; i++)
            {
                ref var vel = ref vs[i].Value;
                inputs.TryGet(os[i].Owner, out var cmd); // default (no push) until the first command arrives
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

    protected override void OnAttach()
    {
        Query.WithoutTag<Replicated>();
        _commands = World.CreateCommandBuffer();
    }

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            foreach (var id in chunk.Entities.Ids)
                _commands.AddTag<Replicated>(id);
        _commands.Playback();
    }
}
