using System.Numerics;
using Bounce;
using Yeti.Systems;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Net.Tests;

public class BounceSampleTests
{
    [Fact]
    public void Networked_Bounce_server_and_client_in_process()
    {
        using var net = new NetHarness();
        var server = net.Server(app =>
        {
            app.AddPlugin(new BouncePlugin(40));
            app.AddPlugin<BounceServerPlugin>();
        }, c => c with { GameId = BounceNet.GameId, ProtocolVersion = BounceNet.ProtocolVersion });
        var clientApp = net.ConnectedClient(server, app =>
        {
            BounceNet.Configure(app.Resources.Get<NetClient>());
            var input = app.Resources.Get<NetInput<BounceInput>>();
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() => input.Current.Push = new Vector2(1, 0)), SystemOrder.BeforePhysics);
        }, c => c with { GameId = BounceNet.GameId, ProtocolVersion = BounceNet.ProtocolVersion });

        var serverBalls = () => Proto.All<Ball>(server.World).Count;
        net.WaitFor(() => serverBalls() > 40 && Proto.All<Ball>(clientApp.World).Count == serverBalls(), "every ball mirrored");

        var player = Proto.All<NetOwner>(server.World).Single();
        Assert.Equal(clientApp.Resources.Get<NetClient>().ConnectionId, player.Get<NetOwner>().Owner);
        net.WaitFor(() => player.Get<Velocity2D>().Value.X > 50, "push input moves the player ball");

        var mine = Proto.Mirror(clientApp, player);
        Assert.True(mine.HasTag<LocallyOwned>());
        Assert.Equal(PlayerLifecycleSystem.Radius, mine.Get<Ball>().Radius);
        // Moons keep their parent link on the client.
        Assert.Contains(Proto.All<Ball>(clientApp.World), b => b.Parent.IsAlive && b.Parent.Has<Ball>());
        net.WaitFor(() => Vector2.Distance(mine.Get<Transform2D>().Position, player.Get<Transform2D>().Position) < 60, "mirror follows");

        clientApp.Resources.Get<NetClient>().Disconnect();
        net.WaitFor(() => !player.IsAlive && Proto.All<NetOwner>(server.World).Count == 0, "player ball removed");
    }
}

public class AllocationTests(ITestOutputHelper output)
{
    private static (NetHarness Net, App Server, App Client) World(int entities, Func<NetServerConfig, NetServerConfig>? sc = null,
        Func<NetClientConfig, NetClientConfig>? cc = null)
    {
        var net = new NetHarness();
        var server = net.Server(Proto.Build, sc);
        for (var i = 0; i < entities; i++)
        {
            var e = server.World.CreateEntity(new Transform2D(new Vector2(i, i)), new Health { Value = i, Name = "static " + i });
            e.AddTag<Replicated>();
            if (i % 10 == 1) e.Add(new Target { Value = server.World.CreateEntity() });
        }
        var client = net.ConnectedClient(server, Proto.Build, cc);
        var c = client.Resources.Get<NetClient>();
        net.WaitFor(() => c.IsServerTickSynced && Proto.All<Health>(client.World).Count == entities, "mirrors", 10);
        return (net, server, client);
    }

    [Fact]
    public void Steady_state_allocates_nothing_on_either_side()
    {
        var (net, _, _) = World(300);
        using var __ = net;
        for (var i = 0; i < 150; i++) net.MeasuredFrame(); // warm-up: pings slow down, stats, pools fill

        // A frame that runs late steps several fixed ticks and receives more at once, which can still raise a
        // high-water mark (a pooled buffer, a list); steady state means frames on time, so a window with a hitch
        // is measured again. A per-frame allocation shows in every window; a rare one-off (LiteNetLib's packet pool
        // missing once, ~1.5 KB on the client) shows in one, so any clean on-time window passes, and one dirty window alone proves nothing.
        var failures = new List<string>();
        for (var window = 0; window < 5; window++)
        {
            long server = 0, client = 0;
            var hitched = false;
            var frames = new List<string>();
            for (var i = 0; i < 120; i++)
            {
                var bytes = net.MeasuredFrame();
                server += bytes[0];
                client += bytes[1];
                if (bytes[0] + bytes[1] > 0) frames.Add($"#{window * 120 + i}: {bytes[0]}/{bytes[1]} B");
                hitched |= net.LastFrameHitched;
            }
            if (hitched) continue;
            if (server == 0 && client == 0) return;
            failures.Add($"allocated over 120 on-time frames: server {server} B, client {client} B ({string.Join(", ", frames)})");
        }
        Assert.True(failures.Count < 2, string.Join("; ", failures));
        Assert.Skip("The machine was too busy for two on-time windows of 120 frames; steady state wasn't measured.");
    }

    /// <summary>The same without sockets: Yeti's own code, on the simulated clock, so it is measured on every machine.</summary>
    [Fact]
    public void Steady_state_allocates_nothing_on_the_simulated_clock()
    {
        using var net = new SimNet();
        var server = net.Server(Proto.Build);
        for (var i = 0; i < 300; i++)
            server.World.CreateEntity(new Transform2D(new Vector2(i, i)), new Health { Value = i, Name = "static " + i }).AddTag<Replicated>();
        var client = net.ConnectedClient(server, Proto.Build);
        net.WaitFor(() => client.Resources.Get<NetClient>().IsServerTickSynced && Proto.All<Health>(client.World).Count == 300, "mirrors");
        net.Frames(300); // warm-up: pings slow down, stats, pools fill

        // The best of a few windows: the runtime itself may allocate once on this thread, a leak shows in all of them.
        var least = long.MaxValue;
        for (var window = 0; window < 3; window++)
        {
            long total = 0;
            for (var i = 0; i < 120; i++) total += net.MeasuredFrame().Sum();
            least = Math.Min(least, total);
        }
        Assert.Equal(0, least);
    }

    /// <summary>
    /// With simulated latency and loss, a loss burst needs many snapshot builders at once. ClientReplicator used to
    /// pop never-used pooled SnapshotStates then and grow them to world size mid-session (tens of KB in one frame).
    /// It now pre-sizes every state (history, pool, builders) when a complete snapshot outgrows them, so after the
    /// first snapshot of a static world no state grows and no client frame allocates a burst.
    /// </summary>
    /// <remarks>
    /// Runs on <see cref="SimNet"/>: the loss comes from a seeded generator on a simulated clock, so every run sees the
    /// same bursts (the UDP version measured one 300-frame window of unseeded loss and real timing, and flaked). It
    /// measures several windows: capacity must stop growing (no change in the second half), and the client's largest
    /// frame must stay small in at least one window (the cleanest, <c>Allocations</c>-style), so one-off runtime work
    /// on the test thread can't fail it.
    /// </remarks>
    [Fact]
    public void Latency_and_loss_bursts_do_not_grow_pooled_snapshot_states()
    {
        using var net = new SimNet(seed: 18) { LatencyMs = 40, Loss = 0.1 };
        var server = net.Server(Proto.Build);
        for (var i = 0; i < 300; i++)
        {
            var e = server.World.CreateEntity(new Transform2D(new Vector2(i, i)), new Health { Value = i, Name = "static " + i });
            e.AddTag<Replicated>();
            if (i % 10 == 1) e.Add(new Target { Value = server.World.CreateEntity() });
        }
        var client = net.ConnectedClient(server, Proto.Build);
        var c = client.Resources.Get<NetClient>();
        net.WaitFor(() => c.IsServerTickSynced && Proto.All<Health>(client.World).Count == 300, "mirrors");
        var replicator = Internals.Field(c, "_replicator")!;
        for (var i = 0; i < 150; i++) net.MeasuredFrame(); // warm-up: pings slow down, stats, pools fill

        const int windows = 4, framesPerWindow = 150;
        var capacityAfter = new long[windows];
        var clientMax = new long[windows];
        long server0 = 0;
        var capacity = StateCapacity(replicator);
        // Besides the random loss, every window has a burst: a quarter second in which every snapshot is lost.
        var burst = false;
        var transport = net.TransportOf(client);
        transport.Drop = (in SimPacket p) => burst && p.IsSnapshot;
        var dropped = transport.Dropped;
        for (var w = 0; w < windows; w++)
        {
            for (var i = 0; i < framesPerWindow; i++)
            {
                burst = i is >= 60 and < 75;
                var bytes = net.MeasuredFrame();
                server0 = Math.Max(server0, bytes[0]);
                clientMax[w] = Math.Max(clientMax[w], bytes[1]);
                var now = StateCapacity(replicator);
                if (now != capacity) output.WriteLine($"window {w} frame {i}: snapshot-state capacity {capacity} -> {now}");
                capacity = now;
            }
            capacityAfter[w] = capacity;
            output.WriteLine($"window {w}: capacity {capacity}, client max {clientMax[w]} B/frame");
        }
        output.WriteLine($"dropped {transport.Dropped - dropped} packets to the client");
        Assert.True(transport.Dropped - dropped > 40, "the loss didn't happen; the test proves nothing");
        // Capacity stops growing: nothing changes over the second half.
        Assert.Equal(capacityAfter[windows / 2 - 1], capacityAfter[^1]);
        Assert.True(capacityAfter.Distinct().Count() == 1, "snapshot-state capacity grew after warm-up: " + string.Join(" -> ", capacityAfter));
        Assert.True(clientMax.Min() <= 4096, "the client allocated a burst in every window: " + string.Join(", ", clientMax));
        Assert.True(server0 <= 4096, $"server allocated {server0} B in one frame");
    }

    /// <summary>Total array capacity of every SnapshotState the client replicator owns (history, pool, builders).</summary>
    private static long StateCapacity(object replicator)
    {
        long total = 0;
        void Add(object state)
        {
            total += ((Array)Internals.Field(state, "Records")!).Length * 24L;
            total += ((byte[])Internals.Field(Internals.Field(state, "Data")!, "Data")!).Length;
        }
        foreach (var s in (Array)Internals.Field(replicator, "_history")!) Add(s!);
        foreach (var s in (System.Collections.IEnumerable)Internals.Field(replicator, "_pool")!) Add(s);
        foreach (var b in (System.Collections.IEnumerable)Internals.Field(replicator, "_builders")!) Add(Internals.Field(b, "State")!);
        return total;
    }
}

public class SdkBoundaryTests
{
    [Fact]
    public void Net_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(NetServer).Assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Net's public API:\n" + string.Join("\n", violations));
    }
}
