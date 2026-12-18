namespace Yeti.Net.Tests;

/// <summary>
/// <see cref="NetClientConfig.ConnectTimeout"/> (M15): over a transport that accepts at once (loopback), a session
/// that never completes doesn't leave the client in Connecting forever.
/// </summary>
public class ConnectTimeoutTests
{
    private const string Address = "game.test:7777";

    [Fact]
    public void A_client_whose_keys_dont_match_times_out_and_the_server_frees_the_slot()
    {
        using var net = new SimNet();
        var key = NetSecurityKey.Generate();
        var serverApp = net.Server(Proto.Build, c => c with { Port = 7777, Security = NetSecurity.Tokens(key, Address) });
        var server = serverApp.Resources.Get<NetServer>();
        var token = Sec.Token(key, Address);
        token.ServerToClientKey[0] ^= 1; // the client's copy of the keys is wrong: it can't open the welcome
        var clientApp = net.Client(null, Proto.Build, c => c with { ConnectTimeout = 2 });
        var client = clientApp.Resources.Get<NetClient>();
        var disconnects = new List<NetDisconnectedEvent>();
        clientApp.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            foreach (var e in client.Events.Disconnected) disconnects.Add(e);
        }));
        client.Connect(token);

        net.WaitFor(() => server.ConnectionCount == 1, "the server accepts at the transport level");
        net.Frames((int)(1.5 / SimNet.Dt));
        Assert.Equal(NetClientState.Connecting, client.State); // still within the timeout

        net.WaitFor(() => client.State == NetClientState.Disconnected, "timed out", seconds: 2);
        Assert.Equal(DisconnectCause.Timeout, client.DisconnectCause);
        Assert.Contains("Timed out", client.DisconnectReason);
        net.Frames(2);
        Assert.Single(disconnects, e => e.Cause == DisconnectCause.Timeout);
        net.WaitFor(() => server.ConnectionCount == 0, "the server forgets the half-open session");
    }

    [Fact]
    public void A_server_that_never_answers_times_out_by_the_default()
    {
        using var net = new SimNet();
        var serverApp = net.Server(Proto.Build);
        net.Forget(serverApp); // a stalled server: it never polls the request
        var clientApp = net.Client(serverApp, Proto.Build);
        var client = clientApp.Resources.Get<NetClient>();
        Assert.Equal(10, new NetClientConfig { GameId = "g" }.ConnectTimeout);
        net.Frames((int)(9.5 / SimNet.Dt));
        Assert.Equal(NetClientState.Connecting, client.State);
        net.WaitFor(() => client.State == NetClientState.Disconnected, "default timeout", seconds: 1);
        Assert.Equal(DisconnectCause.Timeout, client.DisconnectCause);
    }

    [Fact]
    public void A_healthy_connection_is_unaffected_and_the_timeout_is_validated()
    {
        using var net = new SimNet();
        var server = net.Server(Proto.Build);
        var client = net.ConnectedClient(server, Proto.Build, c => c with { ConnectTimeout = 0.5 }).Resources.Get<NetClient>();
        net.Frames((int)(2 / SimNet.Dt));
        Assert.Equal(NetClientState.Connected, client.State);

        foreach (var bad in new[] { 0, -1, double.NaN })
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                net.Client(server, Proto.Build, c => c with { ConnectTimeout = bad }));
        net.Client(server, Proto.Build, c => c with { ConnectTimeout = double.PositiveInfinity }); // waits forever: allowed
    }
}
