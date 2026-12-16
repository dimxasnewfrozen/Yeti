namespace Yeti.Net.Tests;

public class ConnectionTests
{
    [Fact]
    public void Client_connects_and_both_sides_report_it()
    {
        using var net = new NetHarness();
        EventLog? serverLog = null, clientLog = null;
        var server = net.Server(app => serverLog = EventLog.Attach(app));
        var clientApp = net.Client(server, app => clientLog = EventLog.Attach(app));
        var client = clientApp.Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();

        Assert.Equal(NetClientState.Connecting, client.State);
        net.WaitFor(() => client.State == NetClientState.Connected && serverLog!.Connected.Count == 1 && clientLog!.Connected.Count == 1, "connect");

        Assert.True(client.ConnectionId.IsClient);
        Assert.Equal(client.ConnectionId, serverLog!.Connected[0].Connection);
        Assert.Equal(client.ConnectionId, clientLog!.Connected[0].Connection);
        Assert.Equal(1, s.ConnectionCount);
        Assert.Equal(client.ConnectionId, s.Connections[0]);
        Assert.Equal(DisconnectCause.None, client.DisconnectCause);
        Assert.Null(client.DisconnectReason);
    }

    public static TheoryData<string> Mismatches => ["game", "protocol", "fixedhz", "messages", "full"];

    [Theory]
    [MemberData(nameof(Mismatches))]
    public void Handshake_mismatch_is_rejected_with_a_reason(string mismatch)
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build, c => c with { ProtocolVersion = 3, MaxClients = 1 });
        if (mismatch == "full") net.ConnectedClient(server, Proto.Build, c => c with { ProtocolVersion = 3 });

        var app = new App(new AppConfig { Name = "c", FixedHz = mismatch == "fixedhz" ? 30 : 60, ConfigureLogging = NetHarness.Quiet });
        app.AddPlugin(new NetClientPlugin(new NetClientConfig
        {
            GameId = mismatch == "game" ? "other.game" : NetHarness.GameId,
            ProtocolVersion = mismatch == "protocol" ? 2 : 3,
            Address = "127.0.0.1",
            Port = server.Resources.Get<NetServer>().Port,
        }));
        Proto.Build(app);
        if (mismatch == "messages") app.Resources.Get<NetClient>().RegisterMessage<Extra>();
        var log = EventLog.Attach(app);
        app.Startup();
        try
        {
            var client = app.Resources.Get<NetClient>();
            // Step this client alongside the harness apps.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (client.State != NetClientState.Disconnected && DateTime.UtcNow < deadline)
            {
                net.Frame();
                app.Update(NetHarness.Dt);
            }
            app.Update(NetHarness.Dt);

            Assert.Equal(NetClientState.Disconnected, client.State);
            Assert.Equal(DisconnectCause.Rejected, client.DisconnectCause);
            var expected = mismatch switch
            {
                "game" => "Wrong game",
                "protocol" => "Protocol version mismatch: server 3, client 2",
                "fixedhz" => "Tick rate mismatch",
                "messages" => "Registered types differ",
                _ => "Server is full",
            };
            Assert.Contains(expected, client.DisconnectReason);
            Assert.Contains(log.Disconnected, e => e.Cause == DisconnectCause.Rejected && e.Reason == client.DisconnectReason);
            Assert.Empty(log.Connected);
            Assert.Equal(mismatch == "full" ? 1 : 0, server.Resources.Get<NetServer>().ConnectionCount);
        }
        finally
        {
            app.Shutdown();
        }
    }

    public struct Extra
    {
        public int X;
    }

    public struct Later : IComponent
    {
        public int X;
    }

    [Fact]
    public void ConnectionIds_are_never_reused()
    {
        using var net = new NetHarness();
        var server = net.Server();
        var s = server.Resources.Get<NetServer>();
        var seen = new HashSet<int>();

        // Same client app reconnecting, and fresh client apps.
        var appA = net.ConnectedClient(server);
        var a = appA.Resources.Get<NetClient>();
        Assert.True(seen.Add(a.ConnectionId.Value));
        for (var i = 0; i < 3; i++)
        {
            a.Disconnect();
            net.WaitFor(() => s.ConnectionCount == 0, "server sees the disconnect");
            a.Connect("127.0.0.1", s.Port);
            net.WaitFor(() => a.State == NetClientState.Connected, "reconnect");
            Assert.True(seen.Add(a.ConnectionId.Value), $"id {a.ConnectionId} reused");
        }
        var appB = net.ConnectedClient(server);
        Assert.True(seen.Add(appB.Resources.Get<NetClient>().ConnectionId.Value));
        Assert.Equal(2, s.ConnectionCount);
    }

    [Fact]
    public void Kick_reason_reaches_the_client()
    {
        using var net = new NetHarness();
        EventLog? serverLog = null, clientLog = null;
        var server = net.Server(app => serverLog = EventLog.Attach(app));
        var clientApp = net.ConnectedClient(server, app => clientLog = EventLog.Attach(app));
        var client = clientApp.Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();
        var id = client.ConnectionId;

        s.Disconnect(id, "Go away, please.");
        Assert.False(s.IsConnected(id)); // gone at once on the server
        Assert.Equal(0, s.ConnectionCount);

        net.WaitFor(() => client.State == NetClientState.Disconnected, "client sees the kick");
        Assert.Equal(DisconnectCause.Remote, client.DisconnectCause);
        Assert.Equal("Go away, please.", client.DisconnectReason);
        Assert.Contains(clientLog!.Disconnected, e => e.Reason == "Go away, please." && e.Connection == id);
        net.Frame();
        var serverEvent = Assert.Single(serverLog!.Disconnected);
        Assert.Equal(DisconnectCause.Local, serverEvent.Cause);
        Assert.Equal(id, serverEvent.Connection);
    }

    [Fact]
    public void Client_disconnect_is_reported_on_the_server_at_once()
    {
        using var net = new NetHarness();
        EventLog? serverLog = null;
        var server = net.Server(app => serverLog = EventLog.Attach(app));
        var client = net.ConnectedClient(server).Resources.Get<NetClient>();
        var id = client.ConnectionId;

        client.Disconnect();
        Assert.Equal(NetClientState.Disconnected, client.State);
        Assert.Equal(DisconnectCause.Local, client.DisconnectCause);
        net.WaitFor(() => serverLog!.Disconnected.Count == 1, "server disconnect event", timeoutSeconds: 2);
        Assert.Equal(DisconnectCause.Remote, serverLog!.Disconnected[0].Cause);
        Assert.Equal(id, serverLog.Disconnected[0].Connection);
    }

    [Fact]
    public void Server_shutdown_notifies_clients()
    {
        using var net = new NetHarness();
        var server = net.Server();
        var c1 = net.ConnectedClient(server).Resources.Get<NetClient>();
        var c2 = net.ConnectedClient(server).Resources.Get<NetClient>();

        server.Shutdown();
        net.Forget(server);
        net.WaitFor(() => c1.State == NetClientState.Disconnected && c2.State == NetClientState.Disconnected, "clients notified", 3);
        Assert.Equal(DisconnectCause.Remote, c1.DisconnectCause);
        Assert.Equal("The server shut down.", c1.DisconnectReason);
        Assert.Equal("The server shut down.", c2.DisconnectReason);
    }
}
