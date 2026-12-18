using System.Numerics;
using Yeti.Systems;
using Yeti.Transforms;

namespace Yeti.Net.Tests;

/// <summary>A predicted position: X moves by the owner's <see cref="Cmd"/>.X, Y by its <see cref="Steer"/>.Y.</summary>
public struct Pos : IComponent
{
    public float X;
    public float Y;
}

/// <summary>A second input type.</summary>
public struct Steer
{
    public float Y;
}

/// <summary>A component the fillers change every tick, so snapshots split into several parts.</summary>
public struct Noise : IComponent
{
    public int Value;
}

/// <summary>One replayed tick of one entity, as the predicted system saw it.</summary>
public readonly record struct ReplayStep(long FixedTick, long ReplayTick, uint NetId, float XBefore);

/// <summary>The shared predicted gameplay: moves <see cref="Pos"/> by the owner's commands.</summary>
public sealed class MoveSystem(NetEndpoint net, bool steer, List<ReplayStep>? replays) : QuerySystem<Pos>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var span = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < span.Length; i++)
            {
                var e = entities[i];
                ref var p = ref span[i];
                if (net.IsReplaying) replays?.Add(new ReplayStep(App.Time.FixedTick, net.ReplayTick, e.Get<NetId>().Value, p.X));
                if (net.TryGetCommand<Cmd>(e, out var c)) p.X += c.X;
                if (steer && net.TryGetCommand<Steer>(e, out var s)) p.Y += s.Y;
            }
        }
    }
}

/// <summary>
/// A server and one predicting client on a <see cref="SimNet"/>. Logs, per entity, the server's state after it applied
/// each client input tick, and the client's prediction of each tick as first simulated, so a test can check that
/// every tick predicted after the last correction matches the server exactly.
/// </summary>
internal sealed class PredictRig : IDisposable
{
    public readonly SimNet Net;
    public readonly App Server, Client;
    public readonly NetServer S;
    public readonly NetClient C;
    public readonly Dictionary<(uint Id, uint Tick), Vector2> ServerLog = new();
    public readonly Dictionary<(uint Id, uint Tick), Vector2> ClientLog = new();
    public readonly List<ReplayStep> Replays = new();
    public readonly List<(bool Replaying, long ReplayTick)> OutsideReplay = new();
    public readonly List<uint> SnapshotInputTicks = new();
    public readonly List<(uint Header, uint Min)> InputTickChecks = new();
    public long CorrectedAt = -1;
    public int Corrections;
    public float CmdX = 1, SteerY;
    private int _lastCorrections;
    private readonly bool _steer;

    public PredictRig(int seed = 1, double latencyMs = 30, double jitterMs = 0, bool steer = false, NetPrecision? precision = null,
        int history = 128, int maxUnreliable = 1200, Func<NetClientConfig, NetClientConfig>? client = null)
    {
        _steer = steer;
        Net = new SimNet(seed, maxUnreliable) { LatencyMs = latencyMs, JitterMs = jitterMs };
        Server = Net.Server(app =>
        {
            Configure(app, precision);
            var s = app.Resources.Get<NetServer>();
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
            {
                app.World.Query<Pos, NetOwner>().ForEach((ref Pos p, ref NetOwner o, Entity e) =>
                {
                    var tick = AppliedTick(app, o.Owner);
                    if (tick != 0 && e.TryGet<NetId>(out var id)) ServerLog[(id.Value, tick)] = new Vector2(p.X, p.Y);
                });
                app.World.Query<Noise>().ForEach((ref Noise n, Entity _) => n.Value++);
            }), SystemOrder.Late);
        });
        S = Server.Resources.Get<NetServer>();
        Net.TransportOf(Server).OnSend = (in SimPacket p) =>
        {
            if (!p.IsSnapshot || p.Snapshot.Part != 0) return;
            var h = p.Snapshot;
            SnapshotInputTicks.Add(h.InputTick);
            if (S.Connections.Length > 0) InputTickChecks.Add((h.InputTick, AppliedTick(Server, S.Connections[0])));
        };
        Client = Net.ConnectedClient(Server, app =>
        {
            Configure(app, precision);
            var net = app.Resources.Get<NetEndpoint>();
            var cmd = app.Resources.Get<NetInput<Cmd>>();
            var steerInput = steer ? app.Resources.Get<NetInput<Steer>>() : null;
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
            {
                cmd.Current = new Cmd { Seq = (int)app.Time.FixedTick, X = CmdX };
                if (steerInput != null) steerInput.Current = new Steer { Y = SteerY };
            }), SystemOrder.BeforePhysics);
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
            {
                OutsideReplay.Add((net.IsReplaying, net.ReplayTick));
                app.World.Query<Pos, NetId>().ForEach((ref Pos p, ref NetId id, Entity e) =>
                {
                    if (e.HasTag<Predicted>()) ClientLog.TryAdd((id.Value, (uint)app.Time.FixedTick), new Vector2(p.X, p.Y));
                });
            }), SystemOrder.Late);
            app.AddSystem(Phase.PreUpdate, new ActionSystem(() =>
            {
                var n = CorrectionCount(app.Resources.Get<NetClient>());
                if (n == _lastCorrections) return;
                Corrections += n - _lastCorrections;
                _lastCorrections = n;
                CorrectedAt = app.Time.FixedTick;
            }));
        }, c => (client ?? (x => x))(c with { PredictOwned = true, PredictionHistory = history }));
        C = Client.Resources.Get<NetClient>();
    }

    private void Configure(App app, NetPrecision? precision)
    {
        var net = app.Resources.Get<NetEndpoint>();
        net.RegisterInput<Cmd>();
        if (_steer) net.RegisterInput<Steer>();
        net.Replicate<Pos>(precision);
        net.Replicate<Noise>();
        net.AddPredictedSystem(new MoveSystem(net, _steer, net.IsServer ? null : Replays));
    }

    /// <summary>The server's applied input tick for a connection, as a snapshot reports it (the oldest over the types).</summary>
    public static uint AppliedTick(App server, ConnectionId id)
    {
        var tick = server.Resources.Get<ServerInputs<Cmd>>().AppliedTick(id);
        if (server.Resources.TryGet<ServerInputs<Steer>>(out var steer) && steer.AppliedTick(id) is var s and not 0)
            tick = tick == 0 ? s : Math.Min(tick, s);
        return tick;
    }

    public static int CorrectionCount(NetClient c) => (int)Internals.Field(Internals.Field(c, "_replicator")!, "PredictionCorrections")!;

    /// <summary>A server entity owned by the client.</summary>
    public Entity Spawn(float x = 0, ConnectionId? owner = null)
    {
        var e = Server.World.CreateEntity(new Pos { X = x }, new NetOwner(owner ?? C.ConnectionId));
        e.AddTag<Replicated>();
        return e;
    }

    /// <summary>An unowned server entity whose <see cref="Noise"/> changes every tick.</summary>
    public Entity Filler()
    {
        var e = Server.World.CreateEntity(new Noise());
        e.AddTag<Replicated>();
        return e;
    }

    public Entity Mirror(Entity serverEntity) => Proto.Mirror(Client, serverEntity);

    /// <summary>Waits until the server assigned NetIds (in order of these calls, so later entities get higher ids).</summary>
    public void Numbered(params Entity[] entities) => Net.WaitFor(() => entities.All(e => e.Has<NetId>()), "NetIds");

    /// <summary>A low NetId entity, <paramref name="fillers"/> changing fillers, then a high one: in different snapshot parts.</summary>
    public (Entity Low, Entity High) SpreadPair(int fillers = 80, ConnectionId? highOwner = null)
    {
        var low = Spawn();
        Numbered(low);
        var f = new Entity[fillers];
        for (var i = 0; i < fillers; i++) f[i] = Filler();
        Numbered(f);
        var high = Spawn(owner: highOwner);
        Numbered(high);
        return (low, high);
    }

    public void WaitPredicted(params Entity[] entities) =>
        Net.WaitFor(() => entities.All(e => Mirror(e) is { IsAlive: true } m && m.HasTag<Predicted>()) && C.AcknowledgedInputTick > 0, "predicted mirrors");

    /// <summary>Runs until no correction happened for <paramref name="quietFrames"/> frames.</summary>
    public void Settle(int quietFrames = 60, double seconds = 10)
    {
        var quiet = 0;
        var last = Corrections;
        Net.WaitFor(() =>
        {
            quiet = Corrections == last ? quiet + 1 : 0;
            last = Corrections;
            return quiet >= quietFrames;
        }, "prediction settles", seconds);
    }

    /// <summary>
    /// Every tick the client predicted after the last correction (and the server has applied since) matches the
    /// server's state exactly. Returns how many ticks were compared.
    /// </summary>
    public int AssertPredictionsMatch(Entity serverEntity, int atLeast = 20)
    {
        var id = serverEntity.Get<NetId>().Value;
        var compared = 0;
        foreach (var ((eid, tick), predicted) in ClientLog)
        {
            if (eid != id || tick <= CorrectedAt || !ServerLog.TryGetValue((eid, tick), out var actual)) continue;
            Assert.True(predicted == actual, $"entity {id} tick {tick}: predicted {predicted}, server {actual} (last correction at {CorrectedAt})");
            compared++;
        }
        Assert.True(compared >= atLeast, $"only {compared} ticks of entity {id} compared");
        return compared;
    }

    public void Dispose() => Net.Dispose();
}

public class PredictionTests
{
    [Fact]
    public void Steady_input_predicts_exactly_with_no_corrections_after_activation()
    {
        using var rig = new PredictRig();
        var e = rig.Spawn();
        rig.WaitPredicted(e);
        rig.Settle();
        var before = rig.Corrections;
        rig.Net.Frames(120);
        Assert.Equal(before, rig.Corrections);
        rig.AssertPredictionsMatch(e, atLeast: 100);
        Assert.All(rig.OutsideReplay, o => Assert.Equal((false, 0L), o));
        // Prediction runs ahead of the server by about the round trip.
        Assert.InRange(rig.Client.Time.FixedTick - rig.C.AcknowledgedInputTick, 2, 10);
    }

    [Fact]
    public void A_server_change_is_corrected_once_and_replayed_tick_by_tick()
    {
        using var rig = new PredictRig();
        var e = rig.Spawn();
        rig.WaitPredicted(e);
        rig.Settle();
        var corrections = rig.Corrections;
        rig.Replays.Clear();
        e.Get<Pos>().X += 100;
        rig.Net.WaitFor(() => rig.Corrections > corrections, "correction");
        var fixedTick = rig.Client.Time.FixedTick;
        rig.Settle();
        Assert.Equal(corrections + 1, rig.Corrections);
        rig.AssertPredictionsMatch(e);
        Assert.True(MathF.Abs(rig.Mirror(e).Get<Pos>().X - e.Get<Pos>().X) < 15, "the prediction runs a round trip ahead, not 100 off");

        // The replay re-ran consecutive ticks up to the present, in one frame, without moving FixedTick.
        var steps = rig.Replays.Where(r => r.FixedTick == rig.Replays[0].FixedTick).ToList();
        Assert.NotEmpty(steps);
        for (var i = 1; i < steps.Count; i++) Assert.Equal(steps[i - 1].ReplayTick + 1, steps[i].ReplayTick);
        Assert.True(steps[^1].ReplayTick <= fixedTick);
        Assert.All(rig.OutsideReplay, o => Assert.Equal((false, 0L), o));
        Assert.False(rig.C.IsReplaying);
        Assert.Equal(0, rig.C.ReplayTick);
    }

    /// <summary>
    /// Two entities in different snapshot parts get server states of different input ticks in one frame (the newest
    /// part of one of them is lost while delivery stalls). Whichever diverged, one correction fixes both.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mixed_acked_ticks_in_one_frame_are_corrected_in_one_go(bool newerDiverges)
    {
        using var rig = new PredictRig(maxUnreliable: 256);
        var (low, high) = rig.SpreadPair();
        rig.WaitPredicted(low, high);
        rig.Settle();
        var lowId = low.Get<NetId>().Value;
        var highId = high.Get<NetId>().Value;
        var corrections = rig.Corrections;

        // Stall delivery to the client; lose the low entity's parts of every snapshot but the first sent meanwhile.
        var client = rig.Net.TransportOf(rig.Client);
        uint firstSeq = 0;
        client.Hold = true;
        client.Drop = (in SimPacket p) =>
        {
            if (!p.IsSnapshot) return false;
            var h = p.Snapshot;
            if (firstSeq == 0) firstSeq = h.Seq;
            Assert.False(h.Covers(lowId) && h.Covers(highId), "the test needs the entities in different parts");
            return h.Seq > firstSeq && h.Covers(lowId);
        };
        (newerDiverges ? high : low).Get<Pos>().X += 100;
        rig.Net.Frames(12); // four snapshots
        client.Hold = false;
        rig.Net.Frame();
        client.Drop = null;
        Assert.Equal(corrections + 1, rig.Corrections);
        rig.Settle();
        Assert.Equal(corrections + 1, rig.Corrections);
        rig.AssertPredictionsMatch(low);
        rig.AssertPredictionsMatch(high);
    }

    /// <summary>
    /// An entity that starts being predicted (its ownership moves to the client) has no record of the ticks before.
    /// When the next correction starts earlier, it holds its server state until the replay reaches that state's tick.
    /// </summary>
    [Fact]
    public void Entity_activated_partway_through_the_history_holds_its_server_state_during_the_replay()
    {
        using var rig = new PredictRig(maxUnreliable: 256);
        var (old, late) = rig.SpreadPair(highOwner: new ConnectionId(999)); // the late one is someone else's at first
        rig.WaitPredicted(old);
        rig.Net.WaitFor(() => rig.Mirror(late).IsAlive, "late mirror");
        rig.Settle();
        var oldId = old.Get<NetId>().Value;
        var lateId = late.Get<NetId>().Value;
        Assert.False(rig.Mirror(late).HasTag<Predicted>());
        late.Get<NetOwner>().Owner = rig.C.ConnectionId;
        late.Get<Pos>().X = 500;
        rig.Net.WaitFor(() => rig.Mirror(late).HasTag<Predicted>(), "late entity predicted");
        var corrections = rig.Corrections;

        // Next correction: the old entity's newest state is a snapshot older than the late one's.
        var client = rig.Net.TransportOf(rig.Client);
        uint firstSeq = 0;
        client.Hold = true;
        client.Drop = (in SimPacket p) =>
        {
            if (!p.IsSnapshot) return false;
            var h = p.Snapshot;
            if (firstSeq == 0) firstSeq = h.Seq;
            return h.Seq > firstSeq && h.Covers(oldId);
        };
        rig.Replays.Clear();
        rig.Net.Frames(12);
        client.Hold = false;
        rig.Net.Frame();
        client.Drop = null;
        Assert.Equal(corrections + 1, rig.Corrections);

        var steps = rig.Replays.Where(r => r.NetId == lateId).ToList();
        Assert.NotEmpty(steps);
        var held = steps.TakeWhile(s => s.XBefore == steps[0].XBefore).Count();
        Assert.True(held >= 2, $"the late entity should hold its server state for several replayed ticks; saw {string.Join(",", steps.Select(s => s.XBefore))}");
        for (var i = held; i < steps.Count; i++) Assert.Equal(steps[i - 1].XBefore + 1, steps[i].XBefore);
        rig.Settle();
        rig.AssertPredictionsMatch(old);
        rig.AssertPredictionsMatch(late);
    }

    [Fact]
    public void Ownership_moving_away_stops_prediction_and_takes_server_values()
    {
        using var rig = new PredictRig();
        var e = rig.Spawn();
        rig.WaitPredicted(e);
        rig.Settle();
        var mirror = rig.Mirror(e);
        e.Get<NetOwner>().Owner = new ConnectionId(999);
        rig.Net.WaitFor(() => !mirror.HasTag<Predicted>() && !mirror.HasTag<LocallyOwned>(), "prediction off");
        var corrections = rig.Corrections;
        rig.Net.Frames(30); // no commands drive it on the server any more
        Assert.Equal(e.Get<Pos>().X, mirror.Get<Pos>().X);
        e.Get<Pos>().X = 1234;
        rig.Net.WaitFor(() => mirror.Get<Pos>().X == 1234, "server values arrive");
        Assert.Equal(corrections, rig.Corrections);

        // And back: it is predicted again from the server's state.
        e.Get<NetOwner>().Owner = rig.C.ConnectionId;
        rig.Net.WaitFor(() => mirror.HasTag<Predicted>(), "predicted again");
        rig.Settle();
        Assert.True(mirror.Get<Pos>().X > 1234);
        rig.AssertPredictionsMatch(e);
    }

    [Fact]
    public void PredictionHistory_wraps_many_times_without_corrections()
    {
        using var rig = new PredictRig(history: 16, latencyMs: 30);
        var e = rig.Spawn();
        rig.WaitPredicted(e);
        rig.Settle();
        var corrections = rig.Corrections;
        rig.Net.Frames(16 * 20);
        Assert.Equal(corrections, rig.Corrections);
        rig.AssertPredictionsMatch(e, atLeast: 300);
        // A correction still replays across the wrap.
        e.Get<Pos>().X += 50;
        rig.Replays.Clear();
        rig.Settle();
        Assert.Equal(corrections + 1, rig.Corrections);
        Assert.NotEmpty(rig.Replays);
        rig.AssertPredictionsMatch(e);
    }

    [Fact]
    public void A_round_trip_longer_than_the_history_takes_the_server_state_without_replaying()
    {
        using var rig = new PredictRig(history: 16, latencyMs: 200); // ~24 ticks behind
        var e = rig.Spawn();
        rig.WaitPredicted(e);
        var corrections = rig.Corrections;
        rig.Replays.Clear();
        rig.Net.Frames(120);
        Assert.True(rig.Corrections - corrections >= 10, "every snapshot is too old to compare");
        Assert.Empty(rig.Replays);
        // Right after a correction the mirror holds the server's state of the acknowledged tick.
        var mirror = rig.Mirror(e);
        var acked = (uint)rig.C.AcknowledgedInputTick;
        var at = rig.Corrections;
        rig.Net.WaitFor(() => rig.Corrections > at, "next correction");
        acked = (uint)rig.C.AcknowledgedInputTick;
        var x = mirror.Get<Pos>().X;
        var ticksSince = rig.Client.Time.FixedTick - rig.CorrectedAt; // simulated after the correction, this frame
        Assert.Equal(rig.ServerLog[(e.Get<NetId>().Value, acked)].X + ticksSince, x);
    }

    [Fact]
    public void Before_the_server_applies_any_command_the_server_state_is_taken_as_is()
    {
        using var rig = new PredictRig();
        var server = rig.Net.TransportOf(rig.Server);
        server.Drop = (in SimPacket p) => p.WireId == 5; // no input reaches the server: every snapshot says tick 0
        var e = rig.Spawn(x: 7);
        rig.Net.WaitFor(() => rig.Mirror(e) is { IsAlive: true } m && m.HasTag<Predicted>(), "predicted");
        var corrections = rig.Corrections;
        rig.Net.Frames(60);
        Assert.True(rig.Corrections - corrections >= 10);
        Assert.Empty(rig.Replays);
        Assert.Equal(0, rig.C.AcknowledgedInputTick);
        Assert.All(rig.SnapshotInputTicks, t => Assert.Equal(0u, t));
        var mirror = rig.Mirror(e);
        var at = rig.Corrections;
        rig.Net.WaitFor(() => rig.Corrections > at, "next correction");
        Assert.Equal(7 + (rig.Client.Time.FixedTick - rig.CorrectedAt), mirror.Get<Pos>().X);

        server.Drop = null;
        rig.Settle();
        rig.AssertPredictionsMatch(e);
    }

    [Fact]
    public void Several_input_types_acknowledge_the_oldest_applied_tick()
    {
        using var rig = new PredictRig(steer: true);
        var server = rig.Net.TransportOf(rig.Server);
        server.Drop = (in SimPacket p) => p.WireId == 5 && p.Data[2] == 1; // no Steer yet: only Cmd counts
        var e = rig.Spawn();
        rig.WaitPredicted(e);
        rig.Settle();
        Assert.Equal(0u, rig.Server.Resources.Get<ServerInputs<Steer>>().AppliedTick(rig.C.ConnectionId));
        Assert.True(rig.C.AcknowledgedInputTick > 0);

        server.Drop = null;
        rig.Net.WaitFor(() => rig.Server.Resources.Get<ServerInputs<Steer>>().AppliedTick(rig.C.ConnectionId) > 0, "steer arrives");
        rig.Settle();

        // Steer stops arriving: its applied tick sticks, and so does the acknowledged one.
        server.Drop = (in SimPacket p) => p.WireId == 5 && p.Data[2] == 1;
        rig.Net.Frames(30);
        var stuck = rig.C.AcknowledgedInputTick;
        rig.Net.Frames(30);
        Assert.Equal(stuck, rig.C.AcknowledgedInputTick);
        Assert.True(rig.Server.Resources.Get<ServerInputs<Cmd>>().AppliedTick(rig.C.ConnectionId) > stuck + 20);

        server.Drop = null;
        rig.SteerY = 0.5f;
        rig.Settle();
        Assert.True(rig.C.AcknowledgedInputTick > stuck + 20);
        Assert.All(rig.InputTickChecks, c => Assert.Equal(c.Min, c.Header));
        rig.AssertPredictionsMatch(e);
        Assert.True(e.Get<Pos>().Y > 0);
    }

    [Fact]
    public void Per_field_tolerance_decides_what_corrects()
    {
        var precision = new NetPrecision
        {
            Tolerance = 2f,
            Fields = new Dictionary<string, NetPrecision> { ["Y"] = new() { Tolerance = 0.5f } },
        };
        using var rig = new PredictRig(precision: precision);
        var e = rig.Spawn();
        rig.WaitPredicted(e);
        rig.Settle();
        var corrections = rig.Corrections;

        e.Get<Pos>().X += 1.5f; // within the component's 2
        e.Get<Pos>().Y += 0.4f; // within the field's 0.5
        rig.Net.Frames(60);
        Assert.Equal(corrections, rig.Corrections);

        e.Get<Pos>().Y += 0.2f; // now 0.6 off: over the field's tolerance
        rig.Net.WaitFor(() => rig.Corrections > corrections, "Y corrects");
        rig.Settle();
        corrections = rig.Corrections;
        e.Get<Pos>().X += 2.5f; // over the component's
        rig.Net.WaitFor(() => rig.Corrections > corrections, "X corrects");
        rig.Settle();
        rig.AssertPredictionsMatch(e);
    }

    [Fact]
    public void Global_tolerance_applies_without_a_component_one()
    {
        using var rig = new PredictRig(client: c => c with { PredictionTolerance = 1 });
        var e = rig.Spawn();
        rig.WaitPredicted(e);
        rig.Settle();
        var corrections = rig.Corrections;
        e.Get<Pos>().X += 0.9f;
        rig.Net.Frames(60);
        Assert.Equal(corrections, rig.Corrections);
        e.Get<Pos>().X += 0.2f;
        rig.Net.WaitFor(() => rig.Corrections > corrections, "corrects past the tolerance");
    }
}

/// <summary>Moves owned Transform2D entities along local X by the command.</summary>
public sealed class SlideSystem(NetEndpoint net) : QuerySystem<Transform2D>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var span = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < span.Length; i++)
                if (net.TryGetCommand<Cmd>(entities[i], out var c))
                    span[i].Position.X += c.X;
        }
    }
}

public class PredictionSmoothingTests
{
    [Fact]
    public void Smoothing_offset_of_a_parented_entity_is_in_world_space()
    {
        using var net = new SimNet { LatencyMs = 30 };
        static void Build(App app)
        {
            var e = app.Resources.Get<NetEndpoint>();
            e.RegisterInput<Cmd>();
            e.Replicate<Transform2D>();
            e.AddPredictedSystem(new SlideSystem(e));
        }
        var server = net.Server(Build);
        var clientApp = net.ConnectedClient(server, app =>
        {
            Build(app);
            var input = app.Resources.Get<NetInput<Cmd>>();
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() => input.Current.X = 1), SystemOrder.BeforePhysics);
        }, c => c with { PredictOwned = true, PredictionSmoothing = 0.1 });
        var c = clientApp.Resources.Get<NetClient>();

        // A parent turned a quarter turn and scaled 2x: the child's local +X is world +Y, doubled.
        var parent = server.World.CreateEntity(new Transform2D(new Vector2(100, 100), MathF.PI / 2, new Vector2(2, 2)));
        parent.AddTag<Replicated>();
        var child = server.World.CreateEntity(new Transform2D(), new NetOwner(c.ConnectionId));
        child.AddTag<Replicated>();
        parent.AddChild(child);
        net.WaitFor(() => Proto.Mirror(clientApp, child) is { IsAlive: true } m && m.HasTag<Predicted>() && m.Parent.IsAlive
            && c.AcknowledgedInputTick > 0, "predicted child");
        var mirror = Proto.Mirror(clientApp, child);
        net.Frames(120); // settled, parent interpolated to rest
        // Render lags the simulation by the fixed-step interpolation; measure the correction on top of that.
        var baseline = mirror.Get<RenderMatrix>().Value.Translation - mirror.Get<WorldMatrix>().Value.Translation;

        var corrections = PredictRig.CorrectionCount(c);
        child.Get<Transform2D>().Position.X += 10; // the server moves it 10 local units: 20 world units along +Y
        net.WaitFor(() => PredictRig.CorrectionCount(c) > corrections, "correction");
        var render = mirror.Get<RenderMatrix>().Value.Translation;
        var world = mirror.Get<WorldMatrix>().Value.Translation;
        var offset = render - world - baseline;
        Assert.True(MathF.Abs(offset.X) < 1f && MathF.Abs(offset.Y + 20) < 3f, $"offset {offset}: expected about (0, -20) in world space");

        net.Frames(60); // about six time constants
        offset = mirror.Get<RenderMatrix>().Value.Translation - mirror.Get<WorldMatrix>().Value.Translation - baseline;
        Assert.True(offset.Length() < 0.5f, $"offset {offset} should have faded");
    }
}
