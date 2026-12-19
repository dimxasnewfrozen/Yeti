using System.Collections;
using System.Globalization;
using System.Text;

namespace Yeti.Net.Tests;

/// <summary>
/// Connect-token sessions over <see cref="LoopbackNetwork"/>, a transport that doesn't secure sessions, so the engine
/// seals every message (<see cref="MessageSeal"/>, D-035).
/// </summary>
public class SealedLoopbackTests
{
    private const int Port = 4000;
    private const string Address = "sim.test:4000";

    private sealed class Rig : IDisposable
    {
        public readonly SimNet Net;
        public readonly NetSecurityKey Key = NetSecurityKey.Generate();
        public readonly App Server;
        public readonly NetServer S;
        public readonly List<NetMessage<Chat>> ServerChats = new();

        public Rig(double latencyMs = 0, double jitterMs = 0, Func<NetServerConfig, NetServerConfig>? config = null)
        {
            Net = new SimNet(3) { LatencyMs = latencyMs, JitterMs = jitterMs };
            Server = Net.Server(app =>
            {
                Proto.Build(app);
                var s = app.Resources.Get<NetServer>();
                app.AddSystem(Phase.PreUpdate, new Yeti.Systems.ActionSystem(() =>
                {
                    foreach (var m in s.Received<Chat>()) ServerChats.Add(m);
                }));
            }, c => (config ?? (x => x))(c with { Port = Port, Security = NetSecurity.Tokens(Key, Address) }));
            S = Server.Resources.Get<NetServer>();
        }

        public ConnectToken Token(ulong user = 42) =>
            new ConnectTokenIssuer(Key).Create(user, "hi"u8, [Address], TimeSpan.FromSeconds(30), NetHarness.GameId, 1);

        public (App App, NetClient C, List<NetMessage<Chat>> Chats) Connect(ConnectToken? token = null)
        {
            var chats = new List<NetMessage<Chat>>();
            var app = Net.Client(null, a =>
            {
                Proto.Build(a);
                var c = a.Resources.Get<NetClient>();
                a.AddSystem(Phase.PreUpdate, new Yeti.Systems.ActionSystem(() =>
                {
                    foreach (var m in c.Received<Chat>()) chats.Add(m);
                }));
            });
            var client = app.Resources.Get<NetClient>();
            client.Connect(token ?? Token());
            Net.WaitFor(() => client.State == NetClientState.Connected && S.IsConnected(client.ConnectionId), "connected");
            return (app, client, chats);
        }

        public MessageSeal ServerSeal(ConnectionId id) =>
            (MessageSeal)Internals.Field(((IDictionary)Internals.Field(S, "_clients")!)[id.Value]!, "Seal")!;

        public static TransportPeer PeerOf(NetClient c) => (TransportPeer)Internals.Field(c, "_peer")!;

        public void Dispose() => Net.Dispose();
    }

    [Fact]
    public void Every_message_is_sealed_and_the_session_works()
    {
        using var rig = new Rig(latencyMs: 20);
        var sent = new List<byte[]>();
        var (app, c, chats) = rig.Connect();
        rig.Net.TransportOf(app).OnSend = (in SimPacket p) => sent.Add(p.Data.ToArray());
        Assert.NotNull(rig.ServerSeal(c.ConnectionId));
        Assert.Equal(42u, rig.S.GetUser(c.ConnectionId).UserId);

        c.Send(new Chat { From = 1, Text = "secret words" }, Delivery.ReliableOrdered);
        rig.S.Send(c.ConnectionId, new Chat { From = 0, Text = "hello back" }, Delivery.Unreliable);
        var e = rig.Server.World.CreateEntity(new Health { Value = 7 });
        e.AddTag<Replicated>();
        rig.Net.WaitFor(() => rig.ServerChats.Count == 1 && chats.Count == 1 && Proto.TryGet<Health>(app, e, out var h) && h.Value == 7, "traffic");
        Assert.Equal("secret words", rig.ServerChats[0].Message.Text);
        Assert.Equal("hello back", chats[0].Message.Text);

        Assert.NotEmpty(sent);
        foreach (var packet in sent)
        {
            Assert.True(packet.Length >= MessageSeal.Overhead);
            Assert.True(packet[0] < 4, "stream byte");
            Assert.DoesNotContain("secret", Encoding.UTF8.GetString(packet));
        }
        Assert.Equal(0, rig.ServerSeal(c.ConnectionId).Dropped);
    }

    [Fact]
    public void Tampered_replayed_and_foreign_packets_are_dropped_and_the_session_survives()
    {
        using var rig = new Rig();
        var (app, c, _) = rig.Connect();
        byte[]? captured = null;
        var transport = rig.Net.TransportOf(app);
        transport.OnSend = (in SimPacket p) =>
        {
            if (p.Delivery == Delivery.ReliableOrdered) captured ??= p.Data.ToArray();
        };
        c.Send(new Chat { From = 1, Text = "once" }, Delivery.ReliableOrdered);
        rig.Net.WaitFor(() => rig.ServerChats.Count == 1, "original");
        Assert.NotNull(captured);
        var seal = rig.ServerSeal(c.ConnectionId);
        var peer = Rig.PeerOf(c);

        // Replay, then a flipped byte in each region: stream, sequence, ciphertext, tag. Then junk and a short packet.
        var variants = new List<byte[]> { captured! };
        foreach (var at in new[] { 0, 3, MessageSeal.HeaderSize + 1, captured!.Length - 1 })
        {
            var copy = (byte[])captured.Clone();
            copy[at] ^= at == 0 ? (byte)2 : (byte)0x40;
            variants.Add(copy);
        }
        var seqForward = (byte[])captured.Clone();
        seqForward[1] += 100; // a fresh-looking sequence number, but the tag no longer matches
        variants.Add(seqForward);
        variants.Add(new byte[40]);
        variants.Add([1, 2, 3]);
        variants.Add([9, .. new byte[30]]); // stream 9
        foreach (var v in variants) transport.Inject(peer, v, Delivery.ReliableOrdered);
        rig.Net.Frames(5);
        Assert.Equal(variants.Count, seal.Dropped);
        Assert.Single(rig.ServerChats);
        Assert.Equal(NetClientState.Connected, c.State);

        // The forward sequence that failed its tag didn't move the window: the next genuine message gets through.
        c.Send(new Chat { From = 1, Text = "twice" }, Delivery.ReliableOrdered);
        rig.Net.WaitFor(() => rig.ServerChats.Count == 2, "next genuine message");
    }

    [Fact]
    public void Reordered_messages_on_every_delivery_arrive_exactly_once()
    {
        using var rig = new Rig(latencyMs: 10, jitterMs: 80);
        var (_, c, _) = rig.Connect();
        var deliveries = new[] { Delivery.Unreliable, Delivery.UnreliableSequenced, Delivery.ReliableOrdered, Delivery.ReliableUnordered };
        var n = 0;
        for (var f = 0; f < 60; f++)
        {
            foreach (var d in deliveries) c.Send(new Chat { From = (int)d, Text = (n++).ToString(CultureInfo.InvariantCulture) }, d);
            rig.Net.Frame();
        }
        rig.Net.Frames(30);
        Assert.Equal(n, rig.ServerChats.Count);
        Assert.Equal(n, rig.ServerChats.Select(m => m.Message.Text).Distinct().Count());
        Assert.Equal(0, rig.ServerSeal(c.ConnectionId).Dropped);
        // Reliable ordered stays in order through the seal.
        var ordered = rig.ServerChats.Where(m => m.Message.From == (int)Delivery.ReliableOrdered).Select(m => int.Parse(m.Message.Text, CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(ordered.Order(), ordered);
        // The jitter did reorder something.
        var all = rig.ServerChats.Select(m => int.Parse(m.Message.Text, CultureInfo.InvariantCulture)).ToList();
        Assert.NotEqual(all.Order(), all);
    }

    [Fact]
    public void A_message_older_than_the_replay_window_is_dropped()
    {
        using var rig = new Rig();
        var (app, c, _) = rig.Connect();
        var transport = rig.Net.TransportOf(app);
        byte[]? early = null;
        var unreliableSent = 0;
        transport.OnSend = (in SimPacket p) =>
        {
            if (p.Delivery != Delivery.Unreliable) return;
            unreliableSent++;
            early ??= p.Data.ToArray();
        };
        rig.Net.WaitFor(() => unreliableSent > 1100, "over a window's worth of unreliable traffic", 60);
        var seal = rig.ServerSeal(c.ConnectionId);
        var dropped = seal.Dropped;
        transport.Inject(Rig.PeerOf(c), early!, Delivery.Unreliable);
        rig.Net.Frame();
        Assert.Equal(dropped + 1, seal.Dropped);
        Assert.Equal(NetClientState.Connected, c.State);
    }

    [Fact]
    public void Reconnecting_with_a_new_token_opens_a_new_session_the_old_packets_cannot_enter()
    {
        using var rig = new Rig(latencyMs: 15);
        var (app, c, _) = rig.Connect();
        var transport = rig.Net.TransportOf(app);
        byte[]? old = null;
        transport.OnSend = (in SimPacket p) =>
        {
            if (p.Delivery == Delivery.ReliableOrdered) old ??= p.Data.ToArray();
        };
        c.Disconnect();
        rig.Net.WaitFor(() => rig.S.ConnectionCount == 0, "server sees the disconnect");
        c.Connect(rig.Token(user: 7));
        rig.Net.WaitFor(() => c.State == NetClientState.Connected, "reconnected");
        Assert.Equal(7u, rig.S.GetUser(c.ConnectionId).UserId);
        c.Send(new Chat { Text = "new session" }, Delivery.ReliableOrdered);
        rig.Net.WaitFor(() => rig.ServerChats.Count == 1, "message on the new session");
        Assert.NotNull(old);

        var seal = rig.ServerSeal(c.ConnectionId);
        transport.Inject(Rig.PeerOf(c), old!, Delivery.ReliableOrdered); // sealed with the old session's keys
        rig.Net.Frames(3);
        Assert.Equal(1, seal.Dropped);
        Assert.Single(rig.ServerChats);
    }

    [Fact]
    public void A_token_cannot_reconnect_after_it_was_used()
    {
        using var rig = new Rig();
        var token = rig.Token();
        var (_, c, _) = rig.Connect(token);
        c.Disconnect();
        Assert.Throws<InvalidOperationException>(() => c.Connect(token));
    }

    [Fact]
    public void Kick_while_traffic_is_in_flight_is_clean_on_both_sides()
    {
        using var rig = new Rig(latencyMs: 50, jitterMs: 20);
        var (_, c, chats) = rig.Connect();
        var id = c.ConnectionId;
        for (var f = 0; f < 10; f++)
        {
            c.Send(new Chat { Text = "to server " + f }, Delivery.ReliableOrdered);
            c.Send(new Chat { Text = "unreliable " + f }, Delivery.Unreliable);
            rig.S.Send(id, new Chat { Text = "to client " + f }, Delivery.ReliableOrdered);
            rig.Net.Frame();
        }
        var received = rig.ServerChats.Count;
        rig.S.Disconnect(id, "Kicked mid-stream.");
        Assert.False(rig.S.Send(id, new Chat { Text = "too late" }, Delivery.ReliableOrdered));
        rig.Net.WaitFor(() => c.State == NetClientState.Disconnected, "client sees the kick");
        Assert.Equal("Kicked mid-stream.", c.DisconnectReason);
        rig.Net.Frames(20); // the rest of the in-flight packets land on a closed session
        Assert.Equal(received, rig.ServerChats.Count);
        Assert.DoesNotContain(chats, m => m.Message.Text == "too late");

        // A new token gets a new session at once.
        c.Connect(rig.Token(user: 43));
        rig.Net.WaitFor(() => c.State == NetClientState.Connected, "reconnected");
        Assert.NotEqual(id, c.ConnectionId);
        c.Send(new Chat { Text = "back" }, Delivery.ReliableOrdered);
        rig.Net.WaitFor(() => rig.ServerChats.Any(m => m.Message.Text == "back"), "new session works");
        Assert.Equal(0, rig.ServerSeal(c.ConnectionId).Dropped);
    }

    [Fact]
    public void An_invalid_Delivery_throws_before_anything_is_sealed_or_sent()
    {
        using var rig = new Rig();
        var (app, c, _) = rig.Connect();
        var sends = 0;
        rig.Net.TransportOf(app).OnSend = (in SimPacket _) => sends++;
        Assert.Throws<ArgumentOutOfRangeException>(() => c.Send(new Chat { Text = "x" }, (Delivery)4));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.S.Send(c.ConnectionId, new Chat { Text = "x" }, (Delivery)200));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.S.Broadcast(new Chat { Text = "x" }, (Delivery)4));
        Assert.Equal(0, sends);
        c.Send(new Chat { Text = "fine" }, Delivery.ReliableOrdered); // the sequence numbers weren't disturbed
        rig.Net.WaitFor(() => rig.ServerChats.Count == 1, "valid message");
        Assert.Equal(0, rig.ServerSeal(c.ConnectionId).Dropped);
    }
}

/// <summary><see cref="MessageSeal"/> on its own: windows per stream, gaps, out-of-order arrival.</summary>
public class MessageSealTests
{
    private static (MessageSeal Client, MessageSeal Server) Pair()
    {
        var keys = new NetSessionKeys(NetSecurityKey.Generate().Bytes.ToArray(), NetSecurityKey.Generate().Bytes.ToArray());
        return (new MessageSeal(keys, isServer: false), new MessageSeal(keys, isServer: true));
    }

    private static List<byte[]> SealMany(MessageSeal seal, Delivery delivery, int count)
    {
        var list = new List<byte[]>(count);
        var buffer = new ByteBuffer();
        for (var i = 0; i < count; i++)
        {
            seal.Seal(BitConverter.GetBytes(i), delivery, buffer);
            list.Add(buffer.Span.ToArray());
        }
        return list;
    }

    private static bool Open(MessageSeal seal, byte[] packet, out int value)
    {
        var buffer = new ByteBuffer();
        var ok = seal.TryOpen(packet, buffer);
        value = ok ? BitConverter.ToInt32(buffer.Span) : -1;
        return ok;
    }

    [Theory]
    [InlineData(Delivery.Unreliable, 1024)]
    [InlineData(Delivery.UnreliableSequenced, 1024)]
    [InlineData(Delivery.ReliableOrdered, 1024)]
    [InlineData(Delivery.ReliableUnordered, 65536)]
    public void Each_stream_accepts_exactly_its_window(Delivery delivery, int window)
    {
        var (client, server) = Pair();
        var packets = SealMany(client, delivery, window + 2);
        Assert.True(Open(server, packets[window], out var v) && v == window);
        Assert.False(Open(server, packets[0], out _), "window behind the newest: too old");
        Assert.True(Open(server, packets[1], out v) && v == 1, "just inside the window");
        Assert.False(Open(server, packets[1], out _), "replay inside the window");
        Assert.True(Open(server, packets[window + 1], out _));
        Assert.False(Open(server, packets[1], out _));
        Assert.Equal(3, server.Dropped);
    }

    [Fact]
    public void Streams_are_independent_and_a_wrong_direction_is_rejected()
    {
        var (client, server) = Pair();
        var a = SealMany(client, Delivery.Unreliable, 3);
        var b = SealMany(client, Delivery.ReliableUnordered, 3);
        Assert.True(Open(server, b[2], out _));
        Assert.True(Open(server, a[0], out _)); // seq 0 of another stream: not a replay
        Assert.True(Open(server, b[0], out _));
        Assert.False(Open(client, SealMany(client, Delivery.Unreliable, 1)[0], out _), "a client's own packet reflected back");
    }

    [Fact]
    public void Shuffled_arrival_within_the_window_opens_everything_once()
    {
        var (client, server) = Pair();
        var packets = SealMany(client, Delivery.ReliableUnordered, 5000);
        var rng = new Random(4);
        var order = Enumerable.Range(0, packets.Count).OrderBy(_ => rng.Next()).ToList();
        var seen = new HashSet<int>();
        foreach (var i in order)
        {
            Assert.True(Open(server, packets[i], out var v));
            Assert.True(seen.Add(v));
        }
        foreach (var i in order.Take(100)) Assert.False(Open(server, packets[i], out _));
    }

    [Fact]
    public void A_jump_past_the_window_forgets_old_sequences_but_keeps_rejecting_them()
    {
        var (client, server) = Pair();
        var packets = SealMany(client, Delivery.Unreliable, 3000);
        Assert.True(Open(server, packets[5], out _));
        Assert.True(Open(server, packets[2999], out _));  // jump of 2994 > 1024: the bitmap is cleared
        Assert.False(Open(server, packets[5], out _));    // too old now
        Assert.True(Open(server, packets[2999 - 1023], out _)); // oldest still inside
        Assert.True(Open(server, packets[2998], out _));
        Assert.False(Open(server, packets[2998], out _));
    }

    [Fact]
    public void Invalid_delivery_is_refused_by_the_seal()
    {
        var (client, _) = Pair();
        Assert.Throws<ArgumentOutOfRangeException>(() => client.Seal([1, 2, 3], (Delivery)4, new ByteBuffer()));
    }
}

/// <summary>Engine-level checks for transports that don't secure sessions themselves.</summary>
public class TransportGuardTests
{
    [Fact]
    public void Connect_requests_are_rate_limited_per_address_by_the_engine()
    {
        using var net = new SimNet();
        var server = net.Server(config: c => c with { ConnectRateLimit = new NetConnectRateLimit { PerSecond = 1, Burst = 2 } });
        var s = server.Resources.Get<NetServer>();
        net.TransportOf(server).RemoteAddress = _ => "one.address";
        var apps = Enumerable.Range(0, 3).Select(_ => net.Client(server)).ToList();
        var clients = apps.Select(a => a.Resources.Get<NetClient>()).ToList();
        net.WaitFor(() => clients.All(c => c.State != NetClientState.Connecting), "attempts settle");
        Assert.Equal(2, clients.Count(c => c.State == NetClientState.Connected));
        var limited = Assert.Single(clients, c => c.State == NetClientState.Disconnected);
        Assert.Equal(DisconnectCause.Rejected, limited.DisconnectCause);
        Assert.Contains("Too many connection attempts", limited.DisconnectReason);

        // Another address isn't affected; the same one is let in again after the bucket refills.
        net.TransportOf(server).RemoteAddress = _ => "other.address";
        var other = net.Client(server).Resources.Get<NetClient>();
        net.WaitFor(() => other.State == NetClientState.Connected, "other address");
        net.TransportOf(server).RemoteAddress = _ => "one.address";
        limited.Connect("loopback", s.Port);
        net.WaitFor(() => limited.State != NetClientState.Connecting, "retry");
        Assert.Equal(NetClientState.Disconnected, limited.State);
        net.Frames(60); // one second: one more request allowed
        limited.Connect("loopback", s.Port);
        net.WaitFor(() => limited.State == NetClientState.Connected, "after the refill");
    }

    [Fact]
    public void A_null_rate_limit_turns_the_engine_limit_off()
    {
        using var net = new SimNet();
        var server = net.Server(config: c => c with { ConnectRateLimit = null });
        net.TransportOf(server).RemoteAddress = _ => "one.address";
        var clients = Enumerable.Range(0, 12).Select(_ => net.Client(server).Resources.Get<NetClient>()).ToList();
        net.WaitFor(() => clients.All(c => c.State == NetClientState.Connected), "all connect");
    }

    [Fact]
    public void A_connect_request_reusing_a_live_peer_id_is_rejected()
    {
        using var net = new SimNet();
        var server = net.Server();
        var s = server.Resources.Get<NetServer>();
        var first = net.ConnectedClient(server).Resources.Get<NetClient>();
        var transport = net.TransportOf(server);
        transport.RequestPeer = _ => new TransportPeer(1); // the transport hands out the first client's id again
        var second = net.Client(server).Resources.Get<NetClient>();
        net.WaitFor(() => second.State == NetClientState.Disconnected, "rejected");
        Assert.Equal(DisconnectCause.Rejected, second.DisconnectCause);
        Assert.Equal("Duplicate connection.", second.DisconnectReason);
        Assert.True(s.IsConnected(first.ConnectionId));
        Assert.Equal(1, s.ConnectionCount);

        transport.RequestPeer = null;
        second.Connect("loopback", s.Port);
        net.WaitFor(() => second.State == NetClientState.Connected, "a fresh id is fine");
        Assert.Equal(2, s.ConnectionCount);
        net.Frames(10);
        Assert.Equal(NetClientState.Connected, first.State);
    }
}
