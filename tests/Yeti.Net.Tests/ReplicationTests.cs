using System.Numerics;
using Yeti.Assets;
using Yeti.Transforms;

namespace Yeti.Net.Tests;

public class ServerTickTests
{
    [Fact]
    public void ServerTick_converges_and_never_goes_backwards()
    {
        using var net = new NetHarness();
        var server = net.Server();
        var c = net.ConnectedClient(server).Resources.Get<NetClient>();
        Assert.False(c.IsServerTickSynced && c.ServerTick == 0);
        net.WaitFor(() => c.IsServerTickSynced, "tick sync");

        // A busy machine (CI) can stall this real-time loop; the server then drops time and the client's estimate
        // legitimately holds until it re-syncs. Measure only windows of on-time frames, retrying a few times.
        var last = c.ServerTick;
        double? worst = null;
        for (var window = 0; window < 5 && worst == null; window++)
        {
            var w = 0.0;
            var hitched = false;
            for (var i = 0; i < 90; i++)
            {
                net.Frame();
                Assert.True(c.ServerTick >= last, $"ServerTick went back from {last} to {c.ServerTick}");
                last = c.ServerTick;
                hitched |= net.LastFrameHitched;
                if (i > 30)
                    w = Math.Max(w, Math.Abs(c.ServerTick - (server.Time.FixedTick + server.Time.FixedAlpha)));
            }
            if (!hitched) worst = w;
        }
        if (worst == null) Assert.Skip("The machine was too busy for 90 on-time frames in a row; tick sync wasn't measured.");
        Assert.True(worst < 2.5, $"ServerTick was up to {worst:0.00} ticks off the server's");
        Assert.True(c.Rtt is > 0 and < 0.25, $"RTT {c.Rtt}");
        Assert.True(server.Resources.Get<NetServer>().GetRtt(c.ConnectionId) is > 0 and < 0.25);
    }

    /// <summary>
    /// After a server stall, pongs say the server is far behind the estimate. The estimate holds until the server
    /// catches up instead of snapping back (the internal TickEstimator, driven directly with a synthetic clock).
    /// </summary>
    [Fact]
    public void ServerTick_holds_instead_of_going_back_after_a_server_stall()
    {
        var type = typeof(NetClient).Assembly.GetType("Yeti.Net.TickEstimator")!;
        var estimator = Activator.CreateInstance(type, 60.0)!;
        var add = type.GetMethod("AddSample")!;
        var update = type.GetMethod("Update")!;
        const double rtt = 0.05;
        double Server(double clock, double stall) => (clock - stall) * 60; // the server's tick at a time

        var last = double.NegativeInfinity;
        var stall = 0.0;
        for (var frame = 0; frame < 60 * 12; frame++)
        {
            var clock = frame / 60.0;
            if (frame == 60 * 2) stall = 1.0; // the server froze for a second; every later pong is 60 ticks lower
            if (frame % 6 == 0) add.Invoke(estimator, [clock, Server(clock - rtt / 2, stall), rtt]);
            var tick = (double)update.Invoke(estimator, [clock])!;
            Assert.True(tick >= last, $"frame {frame}: ServerTick went back from {last} to {tick}");
            last = tick;
        }
        // Long after the stall the estimate tracks the (now later) server again.
        Assert.True(Math.Abs(last - Server(11.98, stall)) < 2, $"estimate {last}, server {Server(11.98, stall)}");
    }
}

public class ReplicationTests
{
    private static (NetHarness Net, App Server, App Client, NetClient C) Setup(Action<App>? serverBuild = null)
    {
        var net = new NetHarness();
        var server = net.Server(app => { Proto.Build(app); serverBuild?.Invoke(app); });
        var clientApp = net.ConnectedClient(server, Proto.Build);
        return (net, server, clientApp, clientApp.Resources.Get<NetClient>());
    }

    private static Entity Replicated(App server, Health health)
    {
        var e = server.World.CreateEntity(health);
        e.AddTag<Replicated>();
        return e;
    }

    [Fact]
    public void Spawn_update_and_despawn()
    {
        var (net, server, client, c) = Setup();
        using var _ = net;
        var e = Replicated(server, new Health { Value = 5 });

        net.WaitFor(() => Proto.Mirror(client, e).IsAlive, "spawn");
        var mirror = Proto.Mirror(client, e);
        Assert.Equal(5, mirror.Get<Health>().Value);
        Assert.Equal(e.Get<NetId>().Value, mirror.Get<NetId>().Value);
        Assert.NotEqual(0u, e.Get<NetId>().Value);
        Assert.Single(Proto.All<Health>(client.World));

        e.Get<Health>().Value = 6;
        net.WaitFor(() => mirror.Get<Health>().Value == 6, "update");

        e.Delete();
        net.WaitFor(() => !mirror.IsAlive, "despawn");
        Assert.Empty(Proto.All<Health>(client.World));
        Assert.False(c.TryGetEntity(new NetId { Value = 1 }, out var _));
    }

    [Fact]
    public void Removing_the_Replicated_tag_despawns_and_NetIds_are_not_reused()
    {
        var (net, server, client, _) = Setup();
        using var __ = net;
        var a = Replicated(server, new Health { Value = 1 });
        net.WaitFor(() => Proto.Mirror(client, a).IsAlive, "spawn");
        var mirror = Proto.Mirror(client, a);
        var firstId = a.Get<NetId>().Value;

        a.RemoveTag<Replicated>();
        net.WaitFor(() => !mirror.IsAlive, "despawn on untag");
        a.Delete();
        var b = Replicated(server, new Health { Value = 2 });
        net.WaitFor(() => Proto.Mirror(client, b).IsAlive, "new spawn");
        Assert.True(b.Get<NetId>().Value > firstId);
    }

    [Fact]
    public void Component_removal_replicates()
    {
        var (net, server, client, _) = Setup();
        using var __ = net;
        var e = Replicated(server, new Health { Value = 5 });
        e.Add(new Transform2D(new Vector2(3, 4)));
        net.WaitFor(() => Proto.Mirror(client, e).IsAlive, "spawn");
        var mirror = Proto.Mirror(client, e);
        net.WaitFor(() => mirror.Has<Transform2D>(), "transform arrives");

        e.Remove<Health>();
        net.WaitFor(() => !mirror.Has<Health>(), "removed component");
        Assert.True(mirror.IsAlive);
        Assert.True(mirror.Has<Transform2D>());
        e.Remove<Transform2D>();
        net.WaitFor(() => !mirror.Has<Transform2D>(), "removed transform");
    }

    [Fact]
    public void Parent_link_replicates()
    {
        var (net, server, client, _) = Setup();
        using var __ = net;
        var parent = Replicated(server, new Health { Value = 1 });
        var child = Replicated(server, new Health { Value = 2 });
        parent.AddChild(child);

        net.WaitFor(() => Proto.Mirror(client, child).IsAlive && Proto.Mirror(client, child).Parent.IsAlive, "child with parent");
        Assert.Equal(Proto.Mirror(client, parent), Proto.Mirror(client, child).Parent);

        parent.RemoveChild(child);
        net.WaitFor(() => !Proto.Mirror(client, child).Parent.IsAlive, "unparented");

        // A child whose parent isn't replicated has no parent link.
        var local = server.World.CreateEntity(new Health());
        local.AddChild(child);
        net.Frames(10);
        Assert.False(Proto.Mirror(client, child).Parent.IsAlive);
    }

    [Fact]
    public void Entity_fields_are_remapped_through_NetIds()
    {
        var (net, server, client, _) = Setup();
        using var __ = net;
        var target = Replicated(server, new Health { Value = 1 });
        var notReplicated = server.World.CreateEntity(new Health { Value = 2 });
        var pointer = Replicated(server, new Health { Value = 3 });
        pointer.Add(new Target { Value = target });

        net.WaitFor(() => Proto.TryGet<Target>(client, pointer, out var t) && t.Value.IsAlive, "entity reference");
        Assert.Equal(Proto.Mirror(client, target), Proto.Mirror(client, pointer).Get<Target>().Value);

        pointer.Get<Target>().Value = notReplicated;
        net.WaitFor(() => !Proto.Mirror(client, pointer).Get<Target>().Value.IsAlive, "reference to an unreplicated entity is null");
        Assert.Equal(default, Proto.Mirror(client, pointer).Get<Target>().Value);
    }

    [Fact]
    public void Entity_field_referencing_a_later_spawn_resolves()
    {
        var (net, server, client, _) = Setup();
        using var __ = net;
        // Higher NetId referenced from a lower one, across snapshot parts: resolved on a later snapshot at the latest.
        var pointer = Replicated(server, new Health { Value = 1 });
        net.WaitFor(() => Proto.Mirror(client, pointer).IsAlive, "pointer");
        var target = Replicated(server, new Health { Value = 2 });
        pointer.Add(new Target { Value = target });
        net.WaitFor(() => Proto.TryGet<Target>(client, pointer, out var t) && t.Value == Proto.Mirror(client, target)
            && t.Value.IsAlive, "late reference");
    }

    [Fact]
    public void String_fields_replicate()
    {
        var (net, server, client, _) = Setup();
        using var __ = net;
        var e = Replicated(server, new Health { Value = 1, Name = "Bob" });
        net.WaitFor(() => Proto.Mirror(client, e).IsAlive, "spawn");
        var mirror = Proto.Mirror(client, e);
        Assert.Equal("Bob", mirror.Get<Health>().Name);
        e.Get<Health>().Name = "Ålice ✓";
        net.WaitFor(() => mirror.Get<Health>().Name == "Ålice ✓", "string update");
        e.Get<Health>().Name = null;
        net.WaitFor(() => string.IsNullOrEmpty(mirror.Get<Health>().Name), "null string"); // null travels as empty
    }

    [Fact]
    public void Asset_handles_travel_as_paths_through_the_string_table()
    {
        var (net, server, client, _) = Setup();
        using var __ = net;
        var serverAssets = server.Resources.Get<AssetServer>();
        var red = new SkinHandle(serverAssets.LoadNow<SkinAsset>("yeti:skin/red"));
        var blue = new SkinHandle(serverAssets.LoadNow<SkinAsset>("yeti:skin/blue"));
        var a = Replicated(server, new Health());
        a.Add(new Skin { Handle = red });
        var b = Replicated(server, new Health());
        b.Add(new Skin { Handle = red });
        var none = Replicated(server, new Health());
        none.Add(new Skin());

        var clientAssets = client.Resources.Get<AssetServer>();
        net.WaitFor(() => Proto.TryGet<Skin>(client, a, out var s) && s.Handle.AssetId > 0
            && Proto.TryGet<Skin>(client, b, out var t) && t.Handle.AssetId > 0
            && Proto.TryGet<Skin>(client, none, out _), "asset handles");
        var ma = Proto.Mirror(client, a).Get<Skin>().Handle.AssetId;
        Assert.Equal("yeti:skin/red", clientAssets.GetPath(ma));
        Assert.Equal(ma, Proto.Mirror(client, b).Get<Skin>().Handle.AssetId);
        Assert.Equal(0, Proto.Mirror(client, none).Get<Skin>().Handle.AssetId);

        b.Get<Skin>().Handle = blue;
        net.WaitFor(() => clientAssets.GetPath(Proto.Mirror(client, b).Get<Skin>().Handle.AssetId) == "yeti:skin/blue", "changed handle");
    }

    [Fact]
    public void Client_releases_asset_references_when_the_last_user_goes()
    {
        var (net, server, client, c) = Setup();
        using var __ = net;
        var serverAssets = server.Resources.Get<AssetServer>();
        var red = new SkinHandle(serverAssets.LoadNow<SkinAsset>("yeti:skin/red"));
        var blue = new SkinHandle(serverAssets.LoadNow<SkinAsset>("yeti:skin/blue"));
        var a = Replicated(server, new Health());
        a.Add(new Skin { Handle = red });
        var b = Replicated(server, new Health());
        b.Add(new Skin { Handle = red });

        var clientAssets = client.Resources.Get<AssetServer>();
        net.WaitFor(() => Proto.TryGet<Skin>(client, a, out var s) && s.Handle.AssetId > 0
            && Proto.TryGet<Skin>(client, b, out var t) && t.Handle.AssetId > 0, "asset handles");
        var redId = Proto.Mirror(client, a).Get<Skin>().Handle.AssetId;
        Assert.Equal(1, clientAssets.GetRefCount(redId)); // two users share the client's one reference

        b.Get<Skin>().Handle = blue;
        net.WaitFor(() => clientAssets.GetPath(Proto.Mirror(client, b).Get<Skin>().Handle.AssetId) == "yeti:skin/blue", "changed handle");
        var blueId = Proto.Mirror(client, b).Get<Skin>().Handle.AssetId;
        Assert.Equal(1, clientAssets.GetRefCount(redId));
        Assert.Equal(1, clientAssets.GetRefCount(blueId));

        a.Delete();
        net.WaitFor(() => clientAssets.GetRefCount(redId) == 0, "red released on despawn");
        Assert.Equal(1, clientAssets.GetRefCount(blueId));

        b.Remove<Skin>();
        net.WaitFor(() => clientAssets.GetRefCount(blueId) == 0, "blue released when the slot goes");

        b.Add(new Skin { Handle = blue });
        net.WaitFor(() => clientAssets.GetRefCount(blueId) == 1, "blue referenced again");
        c.Disconnect();
        net.Frame();
        Assert.Equal(0, clientAssets.GetRefCount(blueId));
    }

    [Fact]
    public void LocallyOwned_is_only_on_the_owners_client()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var app1 = net.ConnectedClient(server, Proto.Build);
        var app2 = net.ConnectedClient(server, Proto.Build);
        var c1 = app1.Resources.Get<NetClient>();
        var c2 = app2.Resources.Get<NetClient>();

        var e = server.World.CreateEntity(new Health(), new NetOwner(c1.ConnectionId));
        e.AddTag<Replicated>();
        net.WaitFor(() => Proto.Mirror(app1, e).IsAlive && Proto.Mirror(app2, e).IsAlive, "spawn on both");
        var m1 = Proto.Mirror(app1, e);
        var m2 = Proto.Mirror(app2, e);
        Assert.True(m1.HasTag<LocallyOwned>());
        Assert.True(c1.IsOwned(m1));
        Assert.False(m2.HasTag<LocallyOwned>());
        Assert.Equal(c1.ConnectionId, m2.Get<NetOwner>().Owner);

        e.Get<NetOwner>().Owner = c2.ConnectionId; // ownership moves
        net.WaitFor(() => m2.HasTag<LocallyOwned>() && !m1.HasTag<LocallyOwned>(), "ownership moved");

        e.Remove<NetOwner>();
        net.WaitFor(() => !m2.HasTag<LocallyOwned>() && !m2.Has<NetOwner>(), "ownership removed");
    }

    [Fact]
    public void Late_joiner_gets_the_full_state()
    {
        var (net, server, client1, _) = Setup();
        using var __ = net;
        var entities = new List<Entity>();
        for (var i = 0; i < 40; i++) entities.Add(Replicated(server, new Health { Value = i, Name = "e" + i }));
        net.WaitFor(() => Proto.All<Health>(client1.World).Count == 40, "first client");
        for (var i = 0; i < 40; i += 2) entities[i].Get<Health>().Value += 1000;
        entities[39].Delete();
        net.Frames(10);

        var late = net.ConnectedClient(server, Proto.Build);
        net.WaitFor(() => Proto.All<Health>(late.World).Count == 39, "late joiner has everything");
        net.Frames(3);
        for (var i = 0; i < 39; i++)
        {
            var m = Proto.Mirror(late, entities[i]);
            Assert.Equal(entities[i].Get<Health>().Value, m.Get<Health>().Value);
            Assert.Equal("e" + i, m.Get<Health>().Name);
        }
    }

    [Fact]
    public void Disconnect_deletes_the_mirrors_and_reconnect_rebuilds_them_once()
    {
        var (net, server, client, c) = Setup();
        using var __ = net;
        for (var i = 0; i < 10; i++) Replicated(server, new Health { Value = i });
        net.WaitFor(() => Proto.All<Health>(client.World).Count == 10, "mirrors");
        var mirrors = Proto.All<Health>(client.World);
        var gameAdded = client.World.CreateEntity(new Health { Value = -1 }); // not a mirror: must survive

        c.Disconnect();
        Assert.All(mirrors, m => Assert.False(m.IsAlive));
        Assert.Single(Proto.All<Health>(client.World));
        Assert.True(gameAdded.IsAlive);

        c.Connect("127.0.0.1", server.Resources.Get<NetServer>().Port);
        net.WaitFor(() => Proto.All<NetId>(client.World).Count == 10, "rebuilt");
        net.Frames(10);
        Assert.Equal(10, Proto.All<NetId>(client.World).Count);
        Assert.Equal(11, Proto.All<Health>(client.World).Count);
    }

    [Fact]
    public void Server_kick_deletes_the_mirrors()
    {
        var (net, server, client, c) = Setup();
        using var __ = net;
        for (var i = 0; i < 5; i++) Replicated(server, new Health { Value = i });
        net.WaitFor(() => Proto.All<Health>(client.World).Count == 5, "mirrors");
        server.Resources.Get<NetServer>().Disconnect(c.ConnectionId, "bye");
        net.WaitFor(() => c.State == NetClientState.Disconnected, "kicked");
        Assert.Empty(Proto.All<Health>(client.World));
    }

    [Fact]
    public void Big_world_splits_into_parts_and_everything_arrives()
    {
        var (net, server, client, _) = Setup();
        using var __ = net;
        var s = server.Resources.Get<NetServer>();
        var entities = new List<Entity>();
        for (var i = 0; i < 500; i++)
        {
            var e = Replicated(server, new Health { Value = i, Name = "entity number " + i });
            e.Add(new Transform2D(new Vector2(i, -i)));
            entities.Add(e);
        }
        var largest = 0;
        net.WaitFor(() =>
        {
            largest = Math.Max(largest, s.Stats.LastSnapshotBytes);
            return Proto.All<Health>(client.World).Count == 500;
        }, "500 mirrors");
        Assert.True(largest > 3 * 1200, $"largest snapshot {largest} B: expected several MTU-sized parts");

        // Every value, then a change to every entity, arrives.
        foreach (var e in entities) e.Get<Health>().Value += 1;
        net.WaitFor(() => entities.All(e => Proto.Mirror(client, e).Get<Health>().Value == e.Get<Health>().Value), "all updates");
    }

    [Fact]
    public void Client_that_stalls_past_the_history_window_recovers()
    {
        var (net, server, client, c) = Setup();
        using var __ = net;
        var entities = new List<Entity>();
        for (var i = 0; i < 50; i++) entities.Add(Replicated(server, new Health { Value = i }));
        net.WaitFor(() => Proto.All<Health>(client.World).Count == 50, "mirrors");

        // The client stops polling for ~2.5 s (> 32 snapshots at 20 Hz): its acked baseline falls out of the
        // server's history, and its queued snapshots are all stale when it wakes up.
        net.Forget(client);
        for (var f = 0; f < 150; f++)
        {
            entities[f % 50].Get<Health>().Value += 100;
            if (f == 20) { entities[0].Delete(); entities.RemoveAt(0); }
            if (f == 40) entities.Add(Replicated(server, new Health { Value = -1 }));
            net.Frame();
        }
        net.Resume(client);
        net.WaitFor(() => Proto.All<NetId>(client.World).Count == entities.Count
            && entities.All(e => Proto.TryGet<Health>(client, e, out var h) && h.Value == e.Get<Health>().Value), "recovered");
        Assert.Equal(NetClientState.Connected, c.State);
    }

    [Fact]
    public void State_converges_under_simulated_loss_and_latency()
    {
        using var net = new NetHarness();
        var rng = new Random(7);
        var server = net.Server(Proto.Build, c => c with { SimulatePacketLoss = 0.1, SimulateLatencyMs = 30 });
        var client = net.ConnectedClient(server, Proto.Build, c => c with { SimulatePacketLoss = 0.1, SimulateLatencyMs = 30 });
        var entities = new List<Entity>();
        for (var i = 0; i < 300; i++) entities.Add(Replicated(server, new Health { Value = i, Name = "n" + i }));

        // Two seconds of churn: values change, entities spawn and despawn, components come and go.
        for (var f = 0; f < 120; f++)
        {
            for (var k = 0; k < 10; k++)
            {
                var e = entities[rng.Next(entities.Count)];
                e.Get<Health>().Value = rng.Next();
            }
            if (f % 10 == 0)
            {
                var gone = rng.Next(entities.Count);
                entities[gone].Delete();
                entities.RemoveAt(gone);
                entities.Add(Replicated(server, new Health { Value = -f }));
                var t = entities[rng.Next(entities.Count)];
                if (t.Has<Target>()) t.Remove<Target>();
                else t.Add(new Target { Value = entities[rng.Next(entities.Count)] });
            }
            net.Frame();
        }

        bool Converged()
        {
            if (Proto.All<NetId>(client.World).Count != entities.Count) return false;
            foreach (var e in entities)
            {
                var m = Proto.Mirror(client, e);
                if (!m.IsAlive || m.Get<Health>().Value != e.Get<Health>().Value || m.Has<Target>() != e.Has<Target>()) return false;
                if (e.TryGet<Target>(out var t) && m.Get<Target>().Value != (t.Value.IsAlive ? Proto.Mirror(client, t.Value) : default)) return false;
            }
            return true;
        }
        net.WaitFor(Converged, "convergence under 10% loss", timeoutSeconds: 10);
    }
}
