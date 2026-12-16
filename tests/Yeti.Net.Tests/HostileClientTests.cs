using System.Buffers.Binary;
using System.Net;
using System.Text;
using LiteNetLib;
using Yeti.Assets;
using Yeti.Systems;

namespace Yeti.Net.Tests;

/// <summary>A server must never crash, hang or grow without bound because of what a client sends.</summary>
public class HostileClientTests
{
    /// <summary>A bare LiteNetLib client that sends whatever bytes it is given.</summary>
    private sealed class RawClient : ILiteNetEventListener, IDisposable
    {
        public readonly LiteNetManager Manager;
        public DisconnectInfo? Disconnect;
        public bool Connected;

        public RawClient()
        {
            Manager = new LiteNetManager(this) { AutoRecycle = true, MaxConnectAttempts = 3, ReconnectDelay = 100 };
            Manager.StartInManualMode(0);
        }

        public void Pump()
        {
            Manager.PollEvents();
            Manager.ManualUpdate(16);
        }

        public void OnPeerConnected(LiteNetPeer peer) => Connected = true;
        public void OnPeerDisconnected(LiteNetPeer peer, DisconnectInfo info) => Disconnect = info;
        public void OnNetworkReceive(LiteNetPeer peer, NetPacketReader reader, DeliveryMethod deliveryMethod) { }
        public void OnConnectionRequest(LiteConnectionRequest request) => request.Reject();
        public void Dispose() => Manager.Stop();
    }

    private static byte[] Handshake(string gameId, int protocol, double fixedHz, uint hash, int count, int? stringLength = null)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(0x49544559u);
        w.Write((ushort)2);
        var bytes = Encoding.UTF8.GetBytes(gameId);
        w.Write((ushort)(stringLength ?? bytes.Length));
        w.Write(bytes);
        w.Write(protocol);
        w.Write(fixedHz);
        w.Write(hash);
        w.Write(count);
        return ms.ToArray();
    }

    [Fact]
    public void Handshake_spam_is_rejected_and_real_clients_still_connect()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build, c => c with { MaxClients = 2 });
        var s = server.Resources.Get<NetServer>();
        var endPoint = new IPEndPoint(IPAddress.Loopback, s.Port);
        var rng = new Random(3);
        byte[][] junk =
        [
            [],
            [1, 2, 3],
            Handshake("x", 1, 60, 0, 0, stringLength: 65535),       // length past the end
            Handshake(new string('g', 5000), 1, 60, 0, 0),           // huge GameId
            Handshake(new string('g', 1000), 1, 60, 0, 0),           // long GameId echoed in the rejection
            Handshake(new string('g', 1300), 1, 60, 0, 0),
            Handshake(new string('é', 650), 1, 60, 0, 0),
            Handshake(NetHarness.GameId, 1, double.NaN, 0, 0),        // NaN tick rate
            Handshake(NetHarness.GameId, 1, 60, 0xDEADBEEF, 99),     // wrong hash
            Enumerable.Range(0, 300).Select(_ => (byte)rng.Next()).ToArray(),
        ];
        var raws = new List<RawClient>();
        try
        {
            for (var i = 0; i < 40; i++)
            {
                var raw = new RawClient();
                raws.Add(raw);
                raw.Manager.Connect(endPoint, junk[i % junk.Length]);
            }
            net.WaitFor(() =>
            {
                foreach (var r in raws) r.Pump();
                return raws.All(r => r.Disconnect != null);
            }, "every junk handshake rejected", 10);
            Assert.All(raws, r => Assert.False(r.Connected));
            Assert.Equal(0, s.ConnectionCount);

            // The slot count wasn't consumed by the rejected attempts.
            net.ConnectedClient(server, Proto.Build);
            net.ConnectedClient(server, Proto.Build);
            Assert.Equal(2, s.ConnectionCount);
        }
        finally
        {
            foreach (var r in raws) r.Dispose();
        }
    }

    [Fact]
    public void Input_flood_is_bounded_and_does_not_disconnect()
    {
        using var net = new NetHarness();
        ServerInputs<Cmd>? inputs = null;
        var server = net.Server(app => { Proto.Build(app); inputs = app.Resources.Get<ServerInputs<Cmd>>(); });
        var c = net.ConnectedClient(server, Proto.Build).Resources.Get<NetClient>();

        // 255 commands per packet (the most the count byte allows), 1000 packets, wildly varying ticks.
        var packet = new byte[2 + 1 + 4 + 1 + 255 * 8];
        packet[0] = 5;
        packet[7] = 255;
        var rng = new Random(1);
        for (var i = 0; i < 1000; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(3), (uint)rng.Next(256, int.MaxValue));
            Internals.SendRaw(c, packet, DeliveryMethod.ReliableUnordered);
        }
        net.Frames(30);
        Assert.Equal(NetClientState.Connected, c.State);
        var queue = Internals.Field(inputs!, "_queues") as System.Collections.IDictionary;
        var q = queue![c.ConnectionId.Value]!;
        Assert.True((int)Internals.Field(q, "_count")! <= 64);
    }

    [Fact]
    public void Bogus_acks_are_harmless()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var clientApp = net.ConnectedClient(server, Proto.Build);
        var c = clientApp.Resources.Get<NetClient>();
        var e = server.World.CreateEntity(new Health { Value = 1 });
        e.AddTag<Replicated>();
        foreach (var seq in new uint[] { uint.MaxValue, 0, 1, 12345678 })
        {
            var ack = new byte[6];
            ack[0] = 4;
            BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(2), seq);
            Internals.SendRaw(c, ack, DeliveryMethod.Unreliable);
        }
        net.WaitFor(() => Proto.Mirror(clientApp, e).IsAlive, "replication still works");
        e.Get<Health>().Value = 2;
        net.WaitFor(() => Proto.Mirror(clientApp, e).Get<Health>().Value == 2, "deltas still work");
        Assert.Equal(NetClientState.Connected, c.State);
    }

    [Fact(Skip = "BUG: ServerReplicator.WriteStringDefinitions (ServerReplicator.cs:443) appends (seq, index) to ClientReplication.PendingStrings for every unconfirmed string on every snapshot, and only an ack trims it (ServerReplicator.cs:220-227). A client that never acks grows server memory without bound: 5 asset paths gave 100 entries after 1 s, 200 after 2 s.")]
    public void Client_that_never_acks_cannot_grow_server_memory()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var clientApp = net.ConnectedClient(server, app =>
        {
            Proto.Build(app);
            // Hostile: suppress every ack by pretending the newest one was already sent.
            var client = app.Resources.Get<NetClient>();
            var replicator = Internals.Field(client, "_replicator")!;
            var newest = replicator.GetType().GetProperty("NewestComplete")!;
            var lastAck = typeof(NetClient).GetField("_lastAckSent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            app.AddSystem(Phase.PostUpdate, new ActionSystem(() => lastAck.SetValue(client, newest.GetValue(replicator))), SystemOrder.Final - 1);
        });
        var c = clientApp.Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();
        var assets = server.Resources.Get<AssetServer>();
        for (var i = 0; i < 5; i++)
        {
            var e = server.World.CreateEntity(new Health(), new Skin { Handle = new SkinHandle(assets.LoadNow<SkinAsset>("yeti:skin/" + i)) });
            e.AddTag<Replicated>();
        }
        net.Frames(60);
        var afterOneSecond = Internals.PendingStrings(s, c.ConnectionId);
        net.Frames(60);
        var afterTwoSeconds = Internals.PendingStrings(s, c.ConnectionId);
        Assert.True(afterTwoSeconds <= Math.Max(afterOneSecond, 5),
            $"PendingStrings grew from {afterOneSecond} to {afterTwoSeconds} entries in a second");
    }

    /// <summary>Guards against a flood stalling a frame: LiteNetLib's manual receive must stop after a bounded number of packets.</summary>
    [Fact]
    public void Server_caps_packets_read_per_frame()
    {
        using var net = new NetHarness();
        var server = net.Server();
        var max = Internals.Manager(server.Resources.Get<NetServer>()).MaxPacketPerManualReceive;
        Assert.True(max is > 0 and <= 10000, $"MaxPacketPerManualReceive is {max}");
    }

    [Fact(Skip = "BUG: Transport.Start (Transport.cs:35-41) leaves LiteNetLib's MaxFragmentsCount at 65535, so a client may announce reliable messages of up to ~65535 x MTU (~90 MB) and the server buffers their fragments until complete. Set a cap sized to the largest legitimate message.")]
    public void Server_bounds_reliable_message_size()
    {
        using var net = new NetHarness();
        var server = net.Server();
        var manager = Internals.Manager(server.Resources.Get<NetServer>());
        Assert.True(manager.MaxFragmentsCount <= 1024, $"MaxFragmentsCount is {manager.MaxFragmentsCount}");
    }

    [Fact]
    public void Message_flood_is_survived()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var c = net.ConnectedClient(server, Proto.Build).Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();
        for (var i = 0; i < 20000; i++) c.Send(new Bump { A = i }, Delivery.ReliableOrdered);
        var got = 0;
        net.WaitFor(() => (got += s.Received<Bump>().Length) == 20000, "all reliable messages", 10);
        Assert.Equal(NetClientState.Connected, c.State);
    }
}
