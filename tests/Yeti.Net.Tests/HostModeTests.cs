using Yeti.Systems;

namespace Yeti.Net.Tests;

/// <summary>Host mode (D-035): the server's socketless local player.</summary>
public class HostModeTests
{
    private const string Address = "sim.test:4100";

    private static (SimNet Net, App Server, NetServer S, EventLog Log) Host(Func<NetServerConfig, NetServerConfig>? config = null, Action<App>? build = null)
    {
        var net = new SimNet();
        EventLog? log = null;
        var server = net.Server(app => { Proto.Build(app); log = EventLog.Attach(app); build?.Invoke(app); },
            c => (config ?? (x => x))(c with { LocalPlayer = true }));
        var s = server.Resources.Get<NetServer>();
        net.Frame();
        Assert.True(s.LocalConnection.IsClient);
        return (net, server, s, log!);
    }

    [Fact]
    public void Disconnecting_the_local_player_then_ConnectLocal_brings_it_back_with_a_new_id()
    {
        var (net, _, s, log) = Host();
        using var __ = net;
        var first = s.LocalConnection;
        Assert.True(s.IsLocal(first));
        Assert.Equal(first, Assert.Single(log.Connected).Connection);
        Assert.Throws<InvalidOperationException>(() => s.ConnectLocal());

        s.Disconnect(first, "bye");
        Assert.Equal(ConnectionId.None, s.LocalConnection);
        Assert.Equal(0, s.ConnectionCount);
        net.Frame();
        var gone = Assert.Single(log.Disconnected);
        Assert.Equal((first, DisconnectCause.Local, "bye"), (gone.Connection, gone.Cause, gone.Reason));

        s.ConnectLocal(new NetUser(77, "host"u8.ToArray()));
        Assert.Throws<InvalidOperationException>(() => s.ConnectLocal()); // already pending
        Assert.Equal(ConnectionId.None, s.LocalConnection); // connects in the next First
        net.Frame();
        var second = s.LocalConnection;
        Assert.True(second.IsClient);
        Assert.True(second.Value > first.Value);
        Assert.Equal(2, log.Connected.Count);
        Assert.Equal(77u, s.GetUser(second).UserId);
        Assert.Equal("host"u8.ToArray(), s.GetUser(second).UserData.ToArray());
        Assert.Equal(0, s.GetRtt(second));
    }

    [Fact]
    public void ConnectLocal_without_host_mode_throws()
    {
        using var net = new SimNet();
        var s = net.Server().Resources.Get<NetServer>();
        Assert.Throws<InvalidOperationException>(() => s.ConnectLocal());
        Assert.Equal(ConnectionId.None, s.LocalConnection);
    }

    [Fact]
    public void The_local_player_counts_toward_MaxClients()
    {
        var (net, server, s, _) = Host(c => c with { MaxClients = 2 });
        using var __ = net;
        var a = net.ConnectedClient(server, Proto.Build).Resources.Get<NetClient>();
        var b = net.Client(server, Proto.Build).Resources.Get<NetClient>();
        net.WaitFor(() => b.State == NetClientState.Disconnected, "full");
        Assert.Contains("Server is full", b.DisconnectReason);

        // The local player leaves: its slot is free for a remote client, and ConnectLocal is refused while full.
        s.Disconnect(s.LocalConnection);
        b.Connect("loopback", s.Port);
        net.WaitFor(() => b.State == NetClientState.Connected, "b takes the slot");
        Assert.Throws<InvalidOperationException>(() => s.ConnectLocal());

        // A remote leaves: ConnectLocal reserves the slot at once, so a remote client trying now is turned away.
        a.Disconnect();
        net.WaitFor(() => s.ConnectionCount == 1, "a gone");
        s.ConnectLocal();
        var c = net.Client(server, Proto.Build).Resources.Get<NetClient>();
        net.WaitFor(() => c.State == NetClientState.Disconnected, "slot reserved");
        Assert.Contains("Server is full", c.DisconnectReason);
        Assert.True(s.LocalConnection.IsClient);
        Assert.Equal(2, s.ConnectionCount);
    }

    private static ConnectToken Token(NetSecurityKey key, ulong user) =>
        new ConnectTokenIssuer(key).Create(user, default, [Address], TimeSpan.FromSeconds(30), NetHarness.GameId, 1);

    private static NetClient TokenClient(SimNet net, ConnectToken token)
    {
        var c = net.Client(null, Proto.Build).Resources.Get<NetClient>();
        c.Connect(token);
        return c;
    }

    [Fact]
    public void KickOld_covers_the_local_user_both_ways()
    {
        var key = NetSecurityKey.Generate();
        var (net, _, s, _) = Host(c => c with { Port = 4100, Security = NetSecurity.Tokens(key, Address) });
        using var __ = net;
        s.Disconnect(s.LocalConnection);
        var remote = TokenClient(net, Token(key, 5));
        net.WaitFor(() => remote.State == NetClientState.Connected, "remote user 5");

        s.ConnectLocal(new NetUser(5, default));
        net.WaitFor(() => remote.State == NetClientState.Disconnected, "remote replaced by the local player");
        Assert.Equal("Signed in from another connection.", remote.DisconnectReason);
        var local = s.LocalConnection;
        Assert.Equal(5u, s.GetUser(local).UserId);

        var again = TokenClient(net, Token(key, 5));
        net.WaitFor(() => again.State == NetClientState.Connected, "remote user 5 again");
        Assert.Equal(ConnectionId.None, s.LocalConnection);
        Assert.False(s.IsConnected(local));
        Assert.Equal(1, s.ConnectionCount);
    }

    [Fact]
    public void RejectNew_covers_the_local_user_both_ways()
    {
        var key = NetSecurityKey.Generate();
        var (net, _, s, _) = Host(c => c with
        {
            Port = 4100,
            Security = NetSecurity.Tokens(key, Address),
            DuplicateUserPolicy = DuplicateUserPolicy.RejectNew,
        });
        using var __ = net;
        s.Disconnect(s.LocalConnection);
        var remote = TokenClient(net, Token(key, 5));
        net.WaitFor(() => remote.State == NetClientState.Connected, "remote user 5");
        Assert.Throws<InvalidOperationException>(() => s.ConnectLocal(new NetUser(5, default)));
        Assert.Equal(ConnectionId.None, s.LocalConnection);

        s.ConnectLocal(new NetUser(6, default));
        net.Frame();
        var dup = TokenClient(net, Token(key, 6));
        net.WaitFor(() => dup.State == NetClientState.Disconnected, "duplicate of the local user rejected");
        Assert.Equal("This account is already connected.", dup.DisconnectReason);
        Assert.Equal(6u, s.GetUser(s.LocalConnection).UserId);
        Assert.Equal(2, s.ConnectionCount);
    }

    [Fact]
    public void Entities_spawned_in_a_fixed_step_are_tagged_LocallyOwned_for_the_next_step_of_the_same_frame()
    {
        Entity spawned = default;
        var tagSeenInLaterStep = new List<bool>();
        var (net, server, s, _) = Host(build: app =>
        {
            var server = app.Resources.Get<NetServer>();
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
            {
                if (spawned.IsAlive) tagSeenInLaterStep.Add(spawned.HasTag<LocallyOwned>());
                else if (server.LocalConnection.IsClient)
                    spawned = app.World.CreateEntity(new Health(), new NetOwner(server.LocalConnection));
            }));
        });
        using var __ = net;
        while (!spawned.IsAlive) server.Update(SimNet.Dt);
        tagSeenInLaterStep.Clear();
        server.Update(3 * SimNet.Dt); // several fixed steps in one frame
        Assert.NotEmpty(tagSeenInLaterStep);
        Assert.All(tagSeenInLaterStep, Assert.True);

        // Spawned and tagged within one multi-step frame.
        spawned.Delete();
        spawned = default;
        tagSeenInLaterStep.Clear();
        server.Update(3 * SimNet.Dt);
        Assert.True(spawned.IsAlive);
        Assert.Equal([true], tagSeenInLaterStep.Take(1));

        spawned.Get<NetOwner>().Owner = new ConnectionId(999);
        server.Update(SimNet.Dt);
        Assert.False(spawned.HasTag<LocallyOwned>());
        spawned.Get<NetOwner>().Owner = s.LocalConnection;
        server.Update(SimNet.Dt);
        Assert.True(spawned.HasTag<LocallyOwned>());
        spawned.Remove<NetOwner>();
        server.Update(SimNet.Dt);
        Assert.False(spawned.HasTag<LocallyOwned>());

        // When the local player leaves, its entities lose the tag.
        spawned.Add(new NetOwner(s.LocalConnection));
        server.Update(SimNet.Dt);
        Assert.True(spawned.HasTag<LocallyOwned>());
        s.Disconnect(s.LocalConnection);
        server.Update(SimNet.Dt);
        Assert.False(spawned.HasTag<LocallyOwned>());
    }

    [Fact]
    public void Local_messages_arrive_next_frame_in_order_both_ways()
    {
        var fromLocal = new List<(int Frame, NetMessage<Bump> M)>();
        var chatsFromLocal = new List<NetMessage<Chat>>();
        var toLocal = new List<(int Frame, NetMessage<Bump> M)>();
        var frame = 0;
        var (net, server, s, _) = Host(build: app =>
        {
            var server = app.Resources.Get<NetServer>();
            app.AddSystem(Phase.PreUpdate, new ActionSystem(() =>
            {
                frame++;
                foreach (var m in server.Received<Bump>()) fromLocal.Add((frame, m));
                foreach (var m in server.Received<Chat>()) chatsFromLocal.Add(m);
                foreach (var m in server.ReceivedByLocalPlayer<Bump>()) toLocal.Add((frame, m));
            }));
        });
        using var __ = net;
        var remote = net.ConnectedClient(server, Proto.Build).Resources.Get<NetClient>();
        var local = s.LocalConnection;
        net.Frame();
        fromLocal.Clear();
        toLocal.Clear();

        var sentAt = frame;
        for (var i = 0; i < 10; i++)
        {
            Assert.True(s.SendFromLocalPlayer(new Bump { A = i }));
            Assert.True(s.SendFromLocalPlayer(new Chat { From = i, Text = "c" + i }));
            Assert.True(s.Send(local, new Bump { A = 100 + i }, i % 2 == 0 ? Delivery.Unreliable : Delivery.ReliableOrdered));
        }
        Assert.Equal(2, s.Broadcast(new Bump { A = 999 }, Delivery.ReliableOrdered)); // remote and local
        Assert.Empty(fromLocal);
        net.Frame();
        Assert.Equal(Enumerable.Range(0, 10), fromLocal.Select(m => m.M.Message.A));
        Assert.All(fromLocal, m => Assert.Equal((sentAt + 1, local), (m.Frame, m.M.Sender)));
        Assert.Equal(Enumerable.Range(0, 10).Select(i => "c" + i), chatsFromLocal.Select(m => m.Message.Text));
        Assert.Equal(Enumerable.Range(100, 10).Append(999), toLocal.Select(m => m.M.Message.A));
        Assert.All(toLocal, m => Assert.Equal((sentAt + 1, ConnectionId.Server), (m.Frame, m.M.Sender)));
        net.Frame();
        Assert.Equal(10, fromLocal.Count); // delivered once
        Assert.Equal(11, toLocal.Count);
        Assert.Equal(NetClientState.Connected, remote.State);
    }

    [Fact]
    public void Messages_of_a_local_player_that_left_are_not_delivered_to_the_next_one()
    {
        var fromLocal = new List<NetMessage<Bump>>();
        var toLocal = new List<NetMessage<Bump>>();
        var (net, _, s, _) = Host(build: app =>
        {
            var server = app.Resources.Get<NetServer>();
            app.AddSystem(Phase.PreUpdate, new ActionSystem(() =>
            {
                foreach (var m in server.Received<Bump>()) fromLocal.Add(m);
                foreach (var m in server.ReceivedByLocalPlayer<Bump>()) toLocal.Add(m);
            }));
        });
        using var __ = net;
        var old = s.LocalConnection;
        s.SendFromLocalPlayer(new Bump { A = 1 });
        s.Send(old, new Bump { A = 2 }, Delivery.ReliableOrdered);
        s.Disconnect(old);
        s.ConnectLocal();
        Assert.False(s.SendFromLocalPlayer(new Bump { A = 3 })); // nobody local right now
        net.Frames(2);
        Assert.True(s.LocalConnection.IsClient);
        Assert.NotEqual(old, s.LocalConnection);
        Assert.Empty(fromLocal); // a remote client's in-flight messages die with its connection too
        Assert.Empty(toLocal);
    }

    [Fact]
    public void An_invalid_Delivery_to_the_local_player_throws_like_to_a_remote_one()
    {
        var (net, _, s, _) = Host();
        using var __ = net;
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Send(s.LocalConnection, new Bump(), (Delivery)7));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Broadcast(new Bump(), (Delivery)7));
    }
}
