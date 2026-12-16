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
        // is measured again.
        for (var window = 0; window < 5; window++)
        {
            long server = 0, client = 0;
            var hitched = false;
            for (var i = 0; i < 120; i++)
            {
                var bytes = net.MeasuredFrame();
                server += bytes[0];
                client += bytes[1];
                hitched |= net.LastFrameHitched;
            }
            if (hitched) continue;
            Assert.True(server == 0 && client == 0, $"allocated over 120 on-time frames: server {server} B, client {client} B");
            return;
        }
        Assert.Skip("The machine was too busy for 120 on-time frames in a row; steady state wasn't measured.");
    }

    /// <summary>
    /// With simulated latency and loss the client occasionally allocates a large burst (tens of KB with this world; the
    /// author saw ~3.8 KB with a smaller one). Source: ClientReplicator keeps 32 history + 7 pooled SnapshotStates
    /// and swaps them on every completed snapshot (ClientReplicator.Complete pushes the replaced history state into
    /// the LIFO pool). The 32 history states start empty, so a never-used state can sit deep in the pool until a loss
    /// burst needs many builders at once; GetBuilder pops it and SnapshotState.Add/AddCopy grow its Records and Data
    /// arrays to the world's size (Array.Resize). It is a one-off per state (39 in all), but it can happen minutes in.
    /// This test pins that down: every client allocation above 4 KB coincides with snapshot-state capacity growth,
    /// and the server never allocates more than a packet's worth in a frame (0 in every run seen). Rarer small client allocations (80–1456 B; 1456 B matches one MTU-sized
    /// LiteNetLib packet, so probably its packet pool missing under loss) are not characterized.
    /// </summary>
    [Fact]
    public void Latency_and_loss_bursts_come_from_cold_pooled_snapshot_states()
    {
        var (net, _, client) = World(300,
            s => s with { SimulateLatencyMs = 40, SimulatePacketLoss = 0.1 },
            c => c with { SimulateLatencyMs = 40, SimulatePacketLoss = 0.1 });
        using var __ = net;
        var replicator = Internals.Field(client.Resources.Get<NetClient>(), "_replicator")!;
        for (var i = 0; i < 150; i++) net.MeasuredFrame();

        long server = 0;
        var unexplained = new List<string>();
        var capacity = StateCapacity(replicator);
        for (var i = 0; i < 300; i++)
        {
            var bytes = net.MeasuredFrame();
            server = Math.Max(server, bytes[0]);
            var now = StateCapacity(replicator);
            if (bytes[1] > 0) output.WriteLine($"frame {i}: client {bytes[1]} B, snapshot-state capacity {capacity} -> {now}");
            if (bytes[1] > 4096 && now <= capacity) unexplained.Add($"frame {i}: {bytes[1]} B");
            capacity = now;
        }
        Assert.True(server <= 4096, $"server allocated {server} B in one frame");
        Assert.True(unexplained.Count == 0, "client bursts not explained by snapshot-state growth: " + string.Join(", ", unexplained));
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
