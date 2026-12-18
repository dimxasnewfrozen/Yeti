using System.Buffers.Binary;

namespace Yeti.Net.Tests;

/// <summary>Hides entities by NetId, or by a rule.</summary>
internal sealed class HideFilter : IRelevanceFilter
{
    public readonly HashSet<uint> Hidden = new();
    public Func<ConnectionId, Entity, bool>? Rule;
    public int Begins;

    public void BeginConnection(ConnectionId connection) => Begins++;

    public bool IsRelevant(ConnectionId connection, Entity entity) =>
        Rule?.Invoke(connection, entity) ?? !Hidden.Contains(entity.Get<NetId>().Value);
}

/// <summary>Interest management (D-035): per-client views, despawns on leaving, full spawns on re-entering.</summary>
public class RelevanceTests
{
    private static Entity Replicated(App server, int value)
    {
        var e = server.World.CreateEntity(new Health { Value = value, Name = "e" + value });
        e.AddTag<Replicated>();
        return e;
    }

    /// <summary>Whether the client has exactly the visible entities, with their current values.</summary>
    private static bool Matches(App client, IEnumerable<Entity> all, Func<Entity, bool> visible)
    {
        var expected = 0;
        foreach (var e in all)
        {
            var m = Proto.Mirror(client, e);
            if (!visible(e))
            {
                if (m.IsAlive) return false;
                continue;
            }
            expected++;
            if (!m.IsAlive || !m.Has<Health>() || m.Get<Health>().Value != e.Get<Health>().Value || m.Get<Health>().Name != e.Get<Health>().Name) return false;
        }
        return Proto.All<NetId>(client.World).Count == expected;
    }

    private static void Numbered(SimNet net, IEnumerable<Entity> entities) =>
        net.WaitFor(() => entities.All(e => e.Has<NetId>()), "NetIds");

    [Fact]
    public void Leaving_the_view_despawns_and_reentering_spawns_the_current_state()
    {
        using var net = new SimNet();
        var filter = new HideFilter();
        var server = net.Server(app => { Proto.Build(app); app.Resources.Get<NetServer>().Relevance = filter; });
        var client = net.ConnectedClient(server, Proto.Build);
        var a = Replicated(server, 1);
        var b = Replicated(server, 2);
        net.WaitFor(() => Proto.Mirror(client, a).IsAlive && Proto.Mirror(client, b).IsAlive, "both visible");
        var firstMirror = Proto.Mirror(client, a);

        filter.Hidden.Add(a.Get<NetId>().Value);
        net.WaitFor(() => !firstMirror.IsAlive, "a despawned on the client");
        Assert.True(Proto.Mirror(client, b).IsAlive);
        Assert.True(a.IsAlive);
        a.Get<Health>().Value = 100;
        a.Get<Health>().Name = "changed while away";
        net.Frames(20);
        Assert.False(Proto.Mirror(client, a).IsAlive);

        filter.Hidden.Clear();
        net.WaitFor(() => Proto.TryGet<Health>(client, a, out var h) && h.Value == 100, "a back with its current state");
        Assert.Equal("changed while away", Proto.Mirror(client, a).Get<Health>().Name);
        Assert.True(filter.Begins > 0);
    }

    /// <summary>Random views and changes under loss, jitter and reordering: the client always converges to its view.</summary>
    [Theory]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    public void Views_converge_under_loss_with_entities_leaving_and_reentering(int seed)
    {
        using var net = new SimNet(seed, maxUnreliableSize: 300) { LatencyMs = 30, JitterMs = 40, Loss = 0.25 };
        var filter = new HideFilter();
        var server = net.Server(app => { Proto.Build(app); app.Resources.Get<NetServer>().Relevance = filter; });
        var client = net.ConnectedClient(server, Proto.Build);
        var rng = new Random(seed);
        var entities = new List<Entity>();
        for (var i = 0; i < 80; i++) entities.Add(Replicated(server, i));
        Numbered(net, entities);

        for (var f = 0; f < 300; f++)
        {
            for (var k = 0; k < 5; k++)
            {
                if (!entities[rng.Next(entities.Count)].TryGet<NetId>(out var nid)) continue;
                var id = nid.Value;
                if (!filter.Hidden.Remove(id)) filter.Hidden.Add(id);
            }
            for (var k = 0; k < 5; k++) entities[rng.Next(entities.Count)].Get<Health>().Value = rng.Next();
            if (f % 20 == 0)
            {
                var gone = rng.Next(entities.Count);
                entities[gone].Delete();
                entities.RemoveAt(gone);
                entities.Add(Replicated(server, -f));
            }
            net.Frame();
        }
        net.WaitFor(() => Matches(client, entities, e => !e.Has<NetId>() || !filter.Hidden.Contains(e.Get<NetId>().Value)), "converged to the view");
    }

    [Fact]
    public void Snapshot_parts_that_contain_only_despawns_apply_even_when_some_are_lost()
    {
        using var net = new SimNet(5, maxUnreliableSize: 256);
        var filter = new HideFilter();
        var server = net.Server(app => { Proto.Build(app); app.Resources.Get<NetServer>().Relevance = filter; });
        var client = net.ConnectedClient(server, Proto.Build);
        var entities = new List<Entity>();
        for (var i = 0; i < 400; i++) entities.Add(Replicated(server, i));
        Numbered(net, entities);
        net.WaitFor(() => Proto.All<NetId>(client.World).Count == 400, "all visible");

        // Hide the upper 300, nothing else changes: the delta is 300 despawns, more than one part, and every part
        // carries nothing but despawns. Lose the first two parts once.
        var lost = 0;
        var parts = 0;
        net.TransportOf(client).Drop = (in SimPacket p) =>
        {
            if (!p.IsSnapshot) return false;
            parts = Math.Max(parts, p.Snapshot.Parts);
            return lost++ < 2;
        };
        foreach (var e in entities.Skip(100)) filter.Hidden.Add(e.Get<NetId>().Value);
        net.WaitFor(() => Matches(client, entities, e => !filter.Hidden.Contains(e.Get<NetId>().Value)), "upper part despawned");
        Assert.True(parts >= 2, $"the despawns took {parts} part(s)");

        // Deleting entities on the server: parts with only despawns again.
        foreach (var e in entities.Take(50)) e.Delete();
        var left = entities.Skip(50).Take(50).ToList();
        net.WaitFor(() => Matches(client, left, _ => true), "deleted ones despawned");
    }

    [Fact]
    public void Owned_entities_stay_relevant_unless_OwnerAlwaysRelevant_is_off()
    {
        using var net = new SimNet();
        var filter = new HideFilter { Rule = (_, _) => false }; // nothing is relevant
        var server = net.Server(app => { Proto.Build(app); app.Resources.Get<NetServer>().Relevance = filter; });
        var s = server.Resources.Get<NetServer>();
        var app1 = net.ConnectedClient(server, Proto.Build);
        var app2 = net.ConnectedClient(server, Proto.Build);
        var c1 = app1.Resources.Get<NetClient>();
        var mine = server.World.CreateEntity(new Health { Value = 1 }, new NetOwner(c1.ConnectionId));
        mine.AddTag<Replicated>();
        var other = Replicated(server, 2);
        net.WaitFor(() => Proto.Mirror(app1, mine).IsAlive, "own entity visible");
        net.Frames(20);
        Assert.False(Proto.Mirror(app1, other).IsAlive);
        Assert.False(Proto.Mirror(app2, mine).IsAlive);
        Assert.True(Proto.Mirror(app1, mine).HasTag<LocallyOwned>());

        s.OwnerAlwaysRelevant = false;
        net.WaitFor(() => !Proto.Mirror(app1, mine).IsAlive, "the filter decides for owned entities too");
        s.OwnerAlwaysRelevant = true;
        net.WaitFor(() => Proto.Mirror(app1, mine).IsAlive, "back");
    }

    [Fact]
    public void View_records_grow_with_the_world()
    {
        using var net = new SimNet(maxUnreliableSize: 1200);
        var filter = new HideFilter { Rule = (_, e) => e.Get<NetId>().Value % 2 == 0 };
        var server = net.Server(app => { Proto.Build(app); app.Resources.Get<NetServer>().Relevance = filter; });
        var client = net.ConnectedClient(server, Proto.Build);
        var entities = new List<Entity>();
        foreach (var target in new[] { 3, 64, 65, 129, 700 })
        {
            while (entities.Count < target) entities.Add(Replicated(server, entities.Count));
            Numbered(net, entities);
            net.WaitFor(() => Matches(client, entities, e => e.Has<NetId>() && e.Get<NetId>().Value % 2 == 0), $"{target} entities, even ones visible");
        }
        foreach (var e in entities.Where((_, i) => i % 3 == 0)) e.Delete();
        var alive = entities.Where(e => e.IsAlive).ToList();
        net.WaitFor(() => Matches(client, alive, e => e.Get<NetId>().Value % 2 == 0), "after deletions");
    }

    private static byte[] Ack(uint seq)
    {
        var b = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(b, 4); // Wire.Ack
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2), seq);
        return b;
    }

    private static bool IsAck(in SimPacket p, out uint seq)
    {
        seq = p.WireId == 4 && p.Data.Length == 6 ? BinaryPrimitives.ReadUInt32LittleEndian(p.Data[2..]) : 0;
        return p.WireId == 4;
    }

    /// <summary>
    /// A late joiner acknowledges a snapshot from before it joined (a forged or confused ack): the server has that
    /// snapshot, but not this client's view of it, so it must send a full state rather than a delta against a view
    /// that was never recorded.
    /// </summary>
    [Fact]
    public void An_ack_for_a_snapshot_whose_view_was_never_recorded_gets_a_full_state()
    {
        using var net = new SimNet();
        var filter = new HideFilter();
        var server = net.Server(app => { Proto.Build(app); app.Resources.Get<NetServer>().Relevance = filter; });
        var s = server.Resources.Get<NetServer>();
        var early = net.ConnectedClient(server, Proto.Build);
        var entities = new List<Entity>();
        for (var i = 0; i < 20; i++) entities.Add(Replicated(server, i));
        net.WaitFor(() => Proto.All<NetId>(early.World).Count == 20, "early client");
        net.Frames(60);

        // The late client's real acks are lost; only the forged one gets through.
        uint forged = 0;
        net.TransportOf(server).Drop = (in SimPacket p) => IsAck(p, out var seq) && seq != forged && p.Peer.Id == 2;
        var late = net.ConnectedClient(server, Proto.Build);
        var c = late.Resources.Get<NetClient>();
        net.Frames(10);
        var replicator = Internals.Field(s, "_replicator")!;
        var seqNow = (uint)replicator.GetType().GetProperty("Seq")!.GetValue(replicator)!;
        var first = (uint)Internals.Field(Internals.Replication(s, c.ConnectionId), "FirstSeq")!;
        Assert.True(first > 5);
        forged = first - 3; // still in the server's history, before this client existed
        var peer = (TransportPeer)Internals.Field(c, "_peer")!;
        net.TransportOf(late).Inject(peer, Ack(forged), Delivery.Unreliable);
        var fulls = 0;
        net.TransportOf(late).Drop = (in SimPacket p) =>
        {
            if (p.IsSnapshot && p.Snapshot.Seq > seqNow && p.Snapshot.BaseDistance == 0) fulls++;
            return false;
        };
        foreach (var e in entities.Take(5)) e.Get<Health>().Value += 1000;
        filter.Hidden.Add(entities[7].Get<NetId>().Value);
        net.Frames(30);
        Assert.Equal(NetClientState.Connected, c.State);
        Assert.Equal(forged, (uint)Internals.Field(Internals.Replication(s, c.ConnectionId), "AckedSeq")!);
        Assert.True(fulls > 0, "expected full snapshots after the forged ack");
        net.TransportOf(server).Drop = null;
        net.WaitFor(() => Matches(late, entities, e => e != entities[7]), "late client converged");
        Assert.True(Matches(early, entities, e => e != entities[7]));
    }

    /// <summary>Acks stop for longer than the history while views change; the old acked view is long overwritten.</summary>
    [Fact]
    public void A_client_whose_acked_view_was_overwritten_recovers()
    {
        using var net = new SimNet(seed: 8) { LatencyMs = 20, JitterMs = 20 };
        var filter = new HideFilter();
        var server = net.Server(app => { Proto.Build(app); app.Resources.Get<NetServer>().Relevance = filter; });
        var client = net.ConnectedClient(server, Proto.Build);
        var entities = new List<Entity>();
        for (var i = 0; i < 40; i++) entities.Add(Replicated(server, i));
        Numbered(net, entities);
        net.WaitFor(() => Proto.All<NetId>(client.World).Count == 40, "all visible");

        net.TransportOf(server).Drop = (in SimPacket p) => p.WireId == 4;
        var rng = new Random(1);
        for (var f = 0; f < 3 * 40; f++) // 40 snapshots: past the 32 kept
        {
            var id = entities[rng.Next(entities.Count)].Get<NetId>().Value;
            if (!filter.Hidden.Remove(id)) filter.Hidden.Add(id);
            entities[rng.Next(entities.Count)].Get<Health>().Value++;
            net.Frame();
        }
        net.TransportOf(server).Drop = null;
        net.WaitFor(() => Matches(client, entities, e => !filter.Hidden.Contains(e.Get<NetId>().Value)), "converged");
        Assert.Equal(NetClientState.Connected, client.Resources.Get<NetClient>().State);
    }
}
