using System.Net;

namespace Yeti.Net.Tests;

/// <summary>
/// The server salt in session keys (M15, D-024's known limit): a replayed connect request accepted by a restarted
/// server (empty replay cache) gets new keys, so no nonce is reused and the old session's packets don't open.
/// </summary>
public class ServerSaltTests
{
    private static object? FieldOrNull(object target, string name) =>
        target.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(target);

    private static object ClientRecord(App server, ConnectionId id) =>
        ((System.Collections.IDictionary)Internals.Field(server.Resources.Get<NetServer>(), "_clients")!)[id.Value]!;

    [Fact]
    public void A_replay_to_a_restarted_engine_sealed_server_gets_a_new_salt_and_old_packets_dont_open()
    {
        using var net = new SimNet();
        var key = NetSecurityKey.Generate();
        const string address = "game.test:7777";
        App StartServer() => net.Server(Proto.Build, c => c with { Port = 7777, Security = NetSecurity.Tokens(key, address) });

        var first = StartServer();
        var token = Sec.Token(key, address);
        var c1 = net.Client(null, Proto.Build).Resources.Get<NetClient>();
        c1.Connect(token);
        net.WaitFor(() => c1.State == NetClientState.Connected, "first session");
        var salt1 = (byte[])Internals.Field(ClientRecord(first, c1.ConnectionId), "Salt")!;
        Assert.Equal(SessionKeys.SaltSize, salt1.Length);

        // A message of the first session, as captured on the wire.
        var captured = new ByteBuffer();
        ((MessageSeal)Internals.Field(c1, "_seal")!).Seal([1, 2, 3], Delivery.ReliableOrdered, captured);

        // The server restarts: same key and address, empty replay cache. The captured request (here: the same token)
        // is accepted again.
        first.Shutdown();
        net.Forget(first);
        var restarted = StartServer();
        var c2 = net.Client(null, Proto.Build).Resources.Get<NetClient>();
        c2.Connect(ConnectToken.FromBytes(token.ToBytes()));
        net.WaitFor(() => c2.State == NetClientState.Connected, "replayed session on the restarted server");

        var record = ClientRecord(restarted, c2.ConnectionId);
        var salt2 = (byte[])Internals.Field(record, "Salt")!;
        Assert.NotEqual(salt1, salt2);
        var serverSeal = (MessageSeal)Internals.Field(record, "Seal")!;
        Assert.False(serverSeal.TryOpen(captured.Span, new ByteBuffer())); // new keys: the old sequence 0 doesn't open
        Assert.Equal(1, serverSeal.Dropped);
    }

    [Fact]
    public void An_engine_sealed_client_sends_nothing_and_opens_nothing_before_the_salt()
    {
        using var net = new SimNet();
        var key = NetSecurityKey.Generate();
        const string address = "game.test:7777";
        var server = net.Server(Proto.Build, c => c with { Port = 7777, Security = NetSecurity.Tokens(key, address) });
        var clientApp = net.Client(null, Proto.Build);
        var client = clientApp.Resources.Get<NetClient>();
        client.Connect(Sec.Token(key, address));
        net.Frame(); // the request goes out; the client has no seal yet
        Assert.Null(FieldOrNull(client, "_seal"));
        Assert.NotNull(FieldOrNull(client, "_handshake"));
        net.WaitFor(() => client.State == NetClientState.Connected, "connected after the salt");
        Assert.Null(FieldOrNull(client, "_handshake"));
        Assert.Equal(0, ((MessageSeal)Internals.Field(ClientRecord(server, client.ConnectionId), "Seal")!).Dropped); // no early pings
    }

    [Fact]
    public void Udp_layer_prefixes_the_salt_until_established_and_a_forged_salt_is_dropped()
    {
        var k1 = SessionKeys.NewSalt().Concat(SessionKeys.NewSalt()).ToArray(); // 32 random bytes
        var k2 = SessionKeys.NewSalt().Concat(SessionKeys.NewSalt()).ToArray();
        var salt = SessionKeys.NewSalt();
        var ep = new IPEndPoint(IPAddress.Loopback, 9);
        var server = new SecureLayer(isServer: true, 0);
        var client = new SecureLayer(isServer: false, 0);
        server.SetSession(ep, new NetSessionKeys(k1, k2).WithServerSalt(salt));
        client.SetSession(ep, new NetSessionKeys(k1, k2));

        // The client sends nothing sealed before it has the salt (a connect request goes out in the clear).
        var early = new byte[128];
        early[0] = 1; // Channeled
        int offset = 0, length = 8;
        var to = ep;
        client.ProcessOutBoundPacket(ref to, ref early, ref offset, ref length);
        Assert.Equal(0, length);
        Assert.False(client.HasSalt(ep));

        byte[] FromServer()
        {
            var packet = new byte[128];
            packet[0] = 1;
            packet[1] = 0x5A;
            int o = 0, n = 8;
            var e = ep;
            server.ProcessOutBoundPacket(ref e, ref packet, ref o, ref n);
            return packet[..n];
        }
        int Receive(SecureLayer layer, byte[] packet)
        {
            var copy = (byte[])packet.Clone();
            var e = ep;
            var n = copy.Length;
            layer.ProcessInboundPacket(ref e, ref copy, ref n);
            return n;
        }

        var prefixed = FromServer();
        Assert.Equal(8 + SecureLayer.Overhead + SecureLayer.SaltPrefix, prefixed.Length);
        Assert.Equal(Wire.SaltMarker, prefixed[0]);
        Assert.Equal(salt, prefixed[1..(1 + SessionKeys.SaltSize)]);
        Assert.Equal(SecureLayer.Marker, prefixed[SecureLayer.SaltPrefix]);

        var forged = (byte[])prefixed.Clone();
        forged[1] ^= 1;
        Assert.Equal(0, Receive(client, forged));
        Assert.False(client.HasSalt(ep)); // still waiting for the real one

        Assert.Equal(8, Receive(client, prefixed));
        Assert.True(client.HasSalt(ep));

        // The client's sealed packet establishes the server's session; after that, no prefix.
        var reply = new byte[128];
        reply[0] = 1;
        offset = 0;
        length = 8;
        to = ep;
        client.ProcessOutBoundPacket(ref to, ref reply, ref offset, ref length);
        Assert.Equal(8 + SecureLayer.Overhead, length);
        Assert.Equal(8, Receive(server, reply[..length]));
        var plain = FromServer();
        Assert.Equal(SecureLayer.Marker, plain[0]);
        Assert.Equal(8 + SecureLayer.Overhead, plain.Length);
        Assert.Equal(8, Receive(client, plain));

        // A prefixed packet from the server never opens on the server, and a client ignores a prefix once salted.
        Assert.Equal(0, Receive(server, prefixed));
        server.Clear();
        client.Clear();
    }

    // ---------------------------------------------------------------- engine seal: forged, overtaken, repeated salts

    /// <summary>
    /// An engine-sealed session over <see cref="SimNet"/> whose real salt the client's transport holds back
    /// (<see cref="Release"/> delivers it), so tests can inject forged salts first or let other messages overtake it.
    /// </summary>
    private sealed class HeldSalt : IDisposable
    {
        public readonly SimNet Net = new();
        public readonly App Server;
        public readonly NetServer S;
        public readonly App ClientApp;
        public readonly NetClient C;
        public readonly List<string> Chats = new();
        public byte[]? Salt;

        public HeldSalt(Func<NetClientConfig, NetClientConfig>? config = null)
        {
            var key = NetSecurityKey.Generate();
            const string address = "game.test:7777";
            Server = Net.Server(Proto.Build, c => c with { Port = 7777, Security = NetSecurity.Tokens(key, address) });
            S = Server.Resources.Get<NetServer>();
            ClientApp = Net.Client(null, a =>
            {
                Proto.Build(a);
                var c = a.Resources.Get<NetClient>();
                a.AddSystem(Phase.PreUpdate, new Yeti.Systems.ActionSystem(() =>
                {
                    foreach (var m in c.Received<Chat>()) Chats.Add(m.Message.Text);
                }));
            }, config);
            C = ClientApp.Resources.Get<NetClient>();
            Net.TransportOf(ClientApp).Drop = (in SimPacket p) =>
            {
                if (Salt != null || p.Data.Length != 1 + SessionKeys.SaltSize || p.Data[0] != Wire.SaltMarker) return false;
                Salt = p.Data.ToArray(); // the first salt from the server: held back
                return true;
            };
            C.Connect(Sec.Token(key, address));
            Net.WaitFor(() => Salt != null && Record != null, "the server accepted and sent its salt");
        }

        public object? Record
        {
            get
            {
                foreach (System.Collections.DictionaryEntry e in (System.Collections.IDictionary)Internals.Field(S, "_clients")!) return e.Value;
                return null;
            }
        }

        public ConnectionId Id => (ConnectionId)Internals.Field(Record!, "Id")!;

        public SaltHandshake? Handshake => (SaltHandshake?)FieldOrNull(C, "_handshake");

        /// <summary>Sends raw bytes from the server's side to the client, as anyone on the path could.</summary>
        public void Inject(byte[] data) =>
            Net.TransportOf(Server).Inject((TransportPeer)Internals.Field(Record!, "Peer")!, data, Delivery.ReliableOrdered);

        public void Release() => Inject(Salt!);

        public static byte[] ForgedSalt(byte fill)
        {
            var forged = new byte[1 + SessionKeys.SaltSize];
            forged[0] = Wire.SaltMarker;
            forged.AsSpan(1).Fill(fill);
            return forged;
        }

        public void Dispose() => Net.Dispose();
    }

    [Fact]
    public void Engine_seal_a_forged_salt_injected_first_is_never_committed_and_the_real_one_still_connects()
    {
        using var h = new HeldSalt();
        h.Net.Frames(3); // the welcome arrives before any salt: kept, not dropped
        Assert.True(h.Handshake!.EarlyCount >= 1);

        h.Inject(HeldSalt.ForgedSalt(7));
        h.Net.Frames(2);
        h.Inject(HeldSalt.ForgedSalt(7)); // the same forged salt again: no new derivation
        h.Net.Frames(2);
        Assert.Equal(NetClientState.Connecting, h.C.State);
        Assert.Null(FieldOrNull(h.C, "_seal")); // nothing committed: the forged salt opened nothing
        Assert.Equal(1, h.Handshake!.Derivations);

        h.Release();
        h.Net.WaitFor(() => h.C.State == NetClientState.Connected, "connected under the real salt");
        Assert.Equal(h.Id, h.C.ConnectionId);
        h.S.Send(h.Id, new Chat { Text = "after" }, Delivery.ReliableOrdered);
        h.Net.WaitFor(() => h.Chats.Contains("after"), "messages open under the committed salt");
    }

    [Fact]
    public void Engine_seal_a_reliable_message_on_another_stream_that_overtakes_the_salt_is_still_delivered()
    {
        using var h = new HeldSalt();
        h.S.Send(h.Id, new Chat { Text = "overtaker" }, Delivery.ReliableUnordered);
        h.S.Send(h.Id, new Chat { Text = "ordered" }, Delivery.ReliableOrdered);
        h.Net.Frames(3);
        Assert.True(h.Handshake!.EarlyCount >= 3); // the welcome and both chats, sealed, waiting for their salt
        Assert.Empty(h.Chats);

        h.Release();
        h.Net.WaitFor(() => h.C.State == NetClientState.Connected && h.Chats.Count == 2, "the held messages opened");
        Assert.Equal(["overtaker", "ordered"], h.Chats); // in arrival order
        Assert.Equal(0, ((MessageSeal)Internals.Field(h.Record!, "Seal")!).Dropped);
    }

    [Fact]
    public void Engine_seal_a_retransmitted_salt_changes_nothing_before_or_after_the_commit()
    {
        using var h = new HeldSalt();
        var forged = HeldSalt.ForgedSalt(1);
        h.Inject(forged);
        h.Release();
        h.Release(); // retransmitted before the commit is seen
        h.Net.WaitFor(() => h.C.State == NetClientState.Connected, "connected");
        var seal = (MessageSeal)Internals.Field(h.C, "_seal")!;
        var dropped = seal.Dropped;

        h.Release(); // and again after: dropped cheaply (not a sealed stream), no new keys
        h.Inject(forged);
        h.S.Send(h.Id, new Chat { Text = "still fine" }, Delivery.ReliableOrdered);
        h.Net.WaitFor(() => h.Chats.Contains("still fine"), "the session carries on");
        Assert.Same(seal, Internals.Field(h.C, "_seal"));
        Assert.Equal(dropped + 2, seal.Dropped);
        Assert.Equal(NetClientState.Connected, h.C.State);
    }

    [Fact]
    public void Engine_seal_early_messages_are_bounded_by_count_and_bytes()
    {
        using var h = new HeldSalt(c => c with { EarlySealedMessages = 2 });
        for (var i = 0; i < 5; i++) h.S.Send(h.Id, new Chat { Text = "early " + i }, Delivery.ReliableUnordered);
        h.Net.Frames(3);
        Assert.Equal(2, h.Handshake!.EarlyCount);
        Assert.True(h.Handshake.DroppedEarly >= 4);
        for (var i = 0; i < 10; i++) h.Inject(HeldSalt.ForgedSalt((byte)(i + 1))); // forged salts can't grow memory either
        h.Net.Frames(2);
        Assert.Equal(10, h.Handshake.Derivations);
        Assert.Equal(SaltHandshake.MaxCandidates, ((System.Collections.ICollection)Internals.Field(h.Handshake, "_candidates")!).Count);
        h.Release();
        h.Net.WaitFor(() => h.C.State == NetClientState.Connected, "the welcome was kept");

        using var bytes = new HeldSalt(c => c with { EarlySealedBytes = 1 });
        bytes.Net.Frames(3);
        Assert.Equal(0, bytes.Handshake!.EarlyCount);
        Assert.True(bytes.Handshake.DroppedEarly >= 1);
        using var invalid = new SimNet();
        Assert.ThrowsAny<ArgumentOutOfRangeException>(() => invalid.Client(null, null, c => c with { EarlySealedMessages = -1 }));
    }

    [Fact]
    public void Udp_layer_a_repeated_forged_salt_costs_no_new_derivation_and_a_real_salt_on_a_damaged_packet_recovers()
    {
        var k1 = SessionKeys.NewSalt().Concat(SessionKeys.NewSalt()).ToArray();
        var k2 = SessionKeys.NewSalt().Concat(SessionKeys.NewSalt()).ToArray();
        var ep = new IPEndPoint(IPAddress.Loopback, 9);
        var server = new SecureLayer(isServer: true, 0);
        var client = new SecureLayer(isServer: false, 0);
        server.SetSession(ep, new NetSessionKeys(k1, k2).WithServerSalt(SessionKeys.NewSalt()));
        client.SetSession(ep, new NetSessionKeys(k1, k2));
        byte[] FromServer()
        {
            var packet = new byte[128];
            packet[0] = 1;
            int o = 0, n = 8;
            var e = ep;
            server.ProcessOutBoundPacket(ref e, ref packet, ref o, ref n);
            return packet[..n];
        }
        int Receive(byte[] packet)
        {
            var copy = (byte[])packet.Clone();
            var e = ep;
            var n = copy.Length;
            client.ProcessInboundPacket(ref e, ref copy, ref n);
            return n;
        }

        var real = FromServer();
        var forged = (byte[])real.Clone();
        forged[1] ^= 1;
        for (var i = 0; i < 5; i++) Assert.Equal(0, Receive(forged));
        Assert.Equal(1, client.SaltDerivationsOf(ep));

        var damaged = (byte[])real.Clone();
        damaged[^1] ^= 1; // the real salt, a bad tag
        Assert.Equal(0, Receive(damaged));
        Assert.Equal(2, client.SaltDerivationsOf(ep));
        Assert.Equal(8, Receive(real)); // the real salt again: its kept keys open it, no new derivation
        Assert.Equal(2, client.SaltDerivationsOf(ep));
        Assert.True(client.HasSalt(ep));
        Assert.Equal(0, Receive(forged)); // salted: a forged prefix never derives again
        Assert.Equal(2, client.SaltDerivationsOf(ep));
        server.Clear();
        client.Clear();
    }

    [Fact]
    public void Udp_token_sessions_are_salted_end_to_end()
    {
        using var net = new NetHarness();
        var srv = Sec.Start(net);
        var (_, c) = Sec.Connect(net, Sec.Token(srv.Key, srv.Address));
        Sec.WaitConnected(net, srv.S, c);
        var serverEp = (IPEndPoint)Internals.Peer(c);
        var clientEp = (IPEndPoint)Internals.Peer(srv.S, c.ConnectionId);
        Assert.True(Sec.Layer(c).HasSalt(serverEp));
        Assert.Equal(SessionKeys.SaltSize, Sec.Layer(srv.S).SaltOf(clientEp)!.Length);
    }
}
