namespace Yeti.Net.Tests;

public class MessageTests
{
    [Fact]
    public void Unmanaged_and_custom_messages_travel_both_ways()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var clientApp = net.ConnectedClient(server, Proto.Build);
        var s = server.Resources.Get<NetServer>();
        var c = clientApp.Resources.Get<NetClient>();

        Assert.True(c.Send(new Bump { A = 7, B = 1.5f }, Delivery.ReliableOrdered));
        Assert.True(c.Send(new Chat { From = 1, Text = "hello server ✓" }, Delivery.ReliableUnordered));
        Bump bump = default;
        Chat chat = default;
        ConnectionId bumpSender = default;
        net.WaitFor(() =>
        {
            foreach (var m in s.Received<Bump>()) { bump = m.Message; bumpSender = m.Sender; }
            foreach (var m in s.Received<Chat>()) chat = m.Message;
            return chat.Text != null && bump.A != 0;
        }, "client → server");
        Assert.Equal(7, bump.A);
        Assert.Equal(1.5f, bump.B);
        Assert.Equal(c.ConnectionId, bumpSender);
        Assert.Equal("hello server ✓", chat.Text);

        Assert.True(s.Send(c.ConnectionId, new Chat { From = -1, Text = "hi client" }, Delivery.ReliableOrdered));
        Assert.True(s.Send(c.ConnectionId, new Bump { A = 9 }, Delivery.Unreliable));
        chat = default;
        bump = default;
        ConnectionId chatSender = default;
        net.WaitFor(() =>
        {
            foreach (var m in c.Received<Chat>()) { chat = m.Message; chatSender = m.Sender; }
            foreach (var m in c.Received<Bump>()) bump = m.Message;
            return chat.Text != null && bump.A != 0;
        }, "server → client");
        Assert.Equal("hi client", chat.Text);
        Assert.Equal(ConnectionId.Server, chatSender);
        Assert.Equal(9, bump.A);
    }

    [Fact]
    public void Broadcast_skips_the_excepted_client()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var clients = Enumerable.Range(0, 3).Select(_ => net.ConnectedClient(server, Proto.Build).Resources.Get<NetClient>()).ToArray();
        var s = server.Resources.Get<NetServer>();

        Assert.Equal(2, s.Broadcast(new Bump { A = 42 }, Delivery.ReliableOrdered, except: clients[1].ConnectionId));
        var got = new int[3];
        net.WaitFor(() =>
        {
            for (var i = 0; i < 3; i++) got[i] += clients[i].Received<Bump>().Length;
            return got[0] == 1 && got[2] == 1;
        }, "broadcast");
        net.Frames(10); // the excepted client must still have nothing
        for (var i = 0; i < 3; i++) got[i] += clients[i].Received<Bump>().Length;
        Assert.Equal([1, 0, 1], got);

        Assert.Equal(3, s.Broadcast(new Bump { A = 1 }, Delivery.ReliableOrdered));
    }

    [Fact]
    public void Sending_to_a_disconnected_client_returns_false()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var s = server.Resources.Get<NetServer>();
        Assert.False(s.Send(new ConnectionId(99), new Bump(), Delivery.ReliableOrdered));
        var c = net.Client(null, Proto.Build).Resources.Get<NetClient>();
        Assert.False(c.Send(new Bump(), Delivery.ReliableOrdered)); // not connected
    }

    [Fact]
    public void Registration_is_locked_once_the_network_starts()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        Assert.Throws<InvalidOperationException>(() => server.Resources.Get<NetServer>().RegisterMessage<ConnectionTests.Extra>());
        Assert.Throws<InvalidOperationException>(() => server.Resources.Get<NetServer>().Replicate<ConnectionTests.Later>());
        Assert.Throws<InvalidOperationException>(() => server.Resources.Get<NetServer>().RegisterInput<ConnectionTests.Extra>());
    }

    [Fact]
    public void NetReader_overrun_throws_InvalidDataException_and_the_server_kicks_the_sender()
    {
        Exception? thrown = null;
        void Overread(ref NetReader r, out Chat m)
        {
            m = default;
            try
            {
                m.From = r.ReadInt32();
                m.Text = r.ReadString();
                r.ReadInt64(); // past the end
            }
            catch (Exception e)
            {
                thrown = e;
                throw;
            }
        }

        using var net = new NetHarness();
        EventLog? serverLog = null;
        var server = net.Server(app =>
        {
            app.Resources.Get<NetEndpoint>().RegisterMessage<Chat>(Chat.Write, Overread);
            serverLog = EventLog.Attach(app);
        });
        var clientApp = net.ConnectedClient(server, app => app.Resources.Get<NetEndpoint>().RegisterMessage<Chat>(Chat.Write, Chat.Read));
        var c = clientApp.Resources.Get<NetClient>();
        c.Send(new Chat { From = 1, Text = "x" }, Delivery.ReliableOrdered);

        net.WaitFor(() => c.State == NetClientState.Disconnected, "malformed sender kicked");
        Assert.IsType<InvalidDataException>(thrown);
        Assert.Equal("Malformed message.", c.DisconnectReason);
        net.Frame();
        Assert.Contains(serverLog!.Disconnected, e => e.Cause == DisconnectCause.Error);
        Assert.True(server.Resources.Get<NetServer>().IsRunning);
    }

    public static TheoryData<string> MalformedPackets => ["empty", "one-byte", "unknown-id", "trailing", "short-blittable", "string-overrun", "input-count-overrun", "bad-input-type", "short-ack", "short-ping"];

    [Theory]
    [MemberData(nameof(MalformedPackets))]
    public void Malformed_packet_disconnects_only_that_client(string kind)
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var bad = net.ConnectedClient(server, Proto.Build).Resources.Get<NetClient>();
        var good = net.ConnectedClient(server, Proto.Build).Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();
        const ushort bump = 32, chat = 33; // registration order in Proto.Configure

        byte[] packet = kind switch
        {
            "empty" => [],
            "one-byte" => [0x20],
            "unknown-id" => [0x34, 0x12],
            "trailing" => [(byte)bump, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0xEE],
            "short-blittable" => [(byte)bump, 0, 1, 0],
            "string-overrun" => [(byte)chat, 0, 1, 0, 0, 0, 0xFF, 0xFF, (byte)'a'],
            "input-count-overrun" => [5, 0, 0, 10, 0, 0, 0, 255, 1, 2, 3],
            "bad-input-type" => [5, 0, 9, 10, 0, 0, 0, 0],
            "short-ack" => [4, 0, 1],
            _ => [1, 0, 1, 2, 3],
        };
        Internals.SendRaw(bad, packet);

        if (kind == "empty")
        {
            // LiteNetLib may not even deliver an empty payload; either way nothing may break.
            net.Frames(10);
            Assert.True(good.State == NetClientState.Connected);
            return;
        }
        net.WaitFor(() => bad.State == NetClientState.Disconnected, "malformed sender kicked");
        Assert.Equal("Malformed message.", bad.DisconnectReason);
        net.Frames(5);
        Assert.Equal(NetClientState.Connected, good.State);
        Assert.Equal(1, s.ConnectionCount);
    }

    [Fact]
    public void Network_callbacks_run_on_the_game_thread()
    {
        // LiteNetLib runs in manual mode: no background thread may call into Yeti code.
        var threads = new HashSet<int>();
        void Read(ref NetReader r, out Chat m)
        {
            lock (threads) threads.Add(Environment.CurrentManagedThreadId);
            Chat.Read(ref r, out m);
        }
        void Configure(App app) => app.Resources.Get<NetEndpoint>().RegisterMessage<Chat>(Chat.Write, Read);

        using var net = new NetHarness();
        var server = net.Server(Configure, c => c with { SimulateLatencyMs = 20 });
        var c = net.ConnectedClient(server, Configure, cfg => cfg with { SimulateLatencyMs = 20 }).Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();
        var count = 0;
        for (var i = 0; i < 20; i++)
        {
            c.Send(new Chat { Text = "a" }, Delivery.ReliableOrdered);
            s.Broadcast(new Chat { Text = "b" }, Delivery.Unreliable);
            net.Frame();
            count += c.Received<Chat>().Length + s.Received<Chat>().Length;
        }
        net.WaitFor(() => (count += c.Received<Chat>().Length + s.Received<Chat>().Length) >= 30, "messages");
        Assert.Equal([Environment.CurrentManagedThreadId], threads);
    }

    [Fact]
    public void Unreliable_message_too_large_for_a_packet_throws_and_reliable_fragments()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var c = net.ConnectedClient(server, Proto.Build).Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();
        var big = new string('x', 5000);
        Assert.Throws<InvalidOperationException>(() => c.Send(new Chat { Text = big }, Delivery.Unreliable));
        Assert.True(c.Send(new Chat { Text = big }, Delivery.ReliableOrdered));
        string? got = null;
        net.WaitFor(() =>
        {
            foreach (var m in s.Received<Chat>()) got = m.Message.Text;
            return got != null;
        }, "fragmented reliable message");
        Assert.Equal(big, got);
    }
}
