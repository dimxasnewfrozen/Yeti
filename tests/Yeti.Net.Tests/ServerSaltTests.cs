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
        Assert.NotNull(FieldOrNull(client, "_pendingKeys"));
        net.WaitFor(() => client.State == NetClientState.Connected, "connected after the salt");
        Assert.Null(FieldOrNull(client, "_pendingKeys"));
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
