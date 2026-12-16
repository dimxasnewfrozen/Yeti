using System.Numerics;
using Yeti.Systems;
using Yeti.Transforms;

namespace Yeti.Net.Tests;

public class InputTests
{
    private sealed record Applied(int Seq, bool Repeated);

    private static (NetHarness Net, App Server, App Client, List<Applied> Log, ServerInputs<Cmd> Inputs) Setup()
    {
        var net = new NetHarness();
        var log = new List<Applied>();
        ServerInputs<Cmd>? inputs = null;
        var server = net.Server(app =>
        {
            Proto.Build(app);
            inputs = app.Resources.Get<ServerInputs<Cmd>>();
            var s = app.Resources.Get<NetServer>();
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
            {
                foreach (var id in s.Connections)
                    if (inputs.TryGet(id, out var cmd))
                        log.Add(new Applied(cmd.Seq, inputs.IsRepeated(id)));
            }));
        });
        var client = net.ConnectedClient(server, app =>
        {
            Proto.Build(app);
            var input = app.Resources.Get<NetInput<Cmd>>();
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() => input.Current.Seq = (int)app.Time.FixedTick));
        });
        return (net, server, client, log, inputs!);
    }

    [Fact]
    public void Commands_reach_ServerInputs_in_order_without_duplicates()
    {
        var (net, _, clientApp, log, inputs) = Setup();
        using var __ = net;
        var c = clientApp.Resources.Get<NetClient>();
        net.WaitFor(() => log.Count(a => !a.Repeated) > 60, "a second of commands");

        var fresh = log.Where(a => !a.Repeated).Select(a => a.Seq).ToList();
        for (var i = 1; i < fresh.Count; i++)
            Assert.True(fresh[i] > fresh[i - 1], $"command {fresh[i]} applied after {fresh[i - 1]}");
        Assert.Equal(fresh.Count, fresh.Distinct().Count());
        Assert.True(clientApp.Resources.Get<NetInput<Cmd>>().LastSentTick > 0);

        Assert.True(inputs.TryGet(c.ConnectionId, out _));
        Assert.False(inputs.TryGet(new ConnectionId(999), out var none));
        Assert.Equal(default, none);
    }

    [Fact]
    public void Last_command_repeats_while_none_arrive()
    {
        var (net, _, clientApp, log, inputs) = Setup();
        using var __ = net;
        var c = clientApp.Resources.Get<NetClient>();
        net.WaitFor(() => log.Count > 10, "commands flowing");

        clientApp.Time.Paused = true; // no fixed steps on the client: nothing is sent
        net.Frames(5);
        var start = log.Count;
        net.Frames(20);
        var paused = log.Skip(start).ToList();
        Assert.NotEmpty(paused);
        Assert.All(paused, a => Assert.True(a.Repeated));
        Assert.Single(paused.Select(a => a.Seq).Distinct());
        Assert.True(inputs.IsRepeated(c.ConnectionId));

        clientApp.Time.Paused = false;
        net.WaitFor(() => log[^1] is { Repeated: false } a && a.Seq > paused[0].Seq, "fresh commands again");
    }

    [Fact]
    public void MaxBuffered_rejects_negative_values()
    {
        var (net, _, _, _, inputs) = Setup();
        using var __ = net;
        Assert.Throws<ArgumentOutOfRangeException>(() => inputs.MaxBuffered = -1);
        inputs.MaxBuffered = 0;
        Assert.Equal(0, inputs.MaxBuffered);
    }

    [Fact]
    public void Commands_beyond_MaxBuffered_are_skipped()
    {
        var (net, server, clientApp, log, inputs) = Setup();
        using var __ = net;
        net.WaitFor(() => log.Count > 10, "commands flowing");
        Assert.Equal(2, inputs.MaxBuffered);

        // A client hitch: one frame runs 6 fixed steps, so 6 commands arrive at once.
        var start = log.Count;
        var before = clientApp.Time.FixedTick;
        clientApp.Update(6 * NetHarness.Dt);
        var burst = clientApp.Time.FixedTick - before;
        net.Frames(10);
        var seqs = log.Skip(start - 1).Where(a => !a.Repeated).Select(a => a.Seq).ToList();
        var maxGap = seqs.Zip(seqs.Skip(1), (a, b) => b - a).DefaultIfEmpty(0).Max();
        Assert.True(maxGap >= 3, $"expected skipped commands after a burst of {burst}; log {string.Join(",", log.Skip(start - 3).Select(a => a.Seq + (a.Repeated ? "r" : "")))}");
        net.WaitFor(() => server.Resources.Get<NetServer>().Stats.InputSkipsPerSecond > 0, "skip stat", 3);
    }
}

public class InterpolationTests
{
    /// <summary>Moves every <see cref="Health"/> entity's X by 2 units per server tick: X = 2 · tick.</summary>
    private static void Mover(App app)
    {
        Proto.Build(app);
        var q = app.World.Query<Transform2D, Health>();
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
        {
            var x = 2f * app.Time.FixedTick;
            q.ForEach((ref Transform2D t, ref Health h, Entity _) =>
            {
                if (h.Value == 0) t.Position = new Vector2(x, 0);
            });
        }));
    }

    [Fact]
    public void Steady_motion_is_monotonic_and_tracks_the_server_at_RenderTick()
    {
        using var net = new NetHarness();
        var server = net.Server(Mover);
        var clientApp = net.ConnectedClient(server, Proto.Build);
        var c = clientApp.Resources.Get<NetClient>();
        var e = server.World.CreateEntity(new Transform2D(), new Health());
        e.AddTag<Replicated>();
        net.WaitFor(() => c.IsServerTickSynced && Proto.Mirror(clientApp, e).IsAlive, "mirror");
        var mirror = Proto.Mirror(clientApp, e);
        net.Frames(30);

        var last = float.MinValue;
        var worst = 0.0;
        for (var i = 0; i < 120; i++)
        {
            net.Frame();
            var x = mirror.Get<Transform2D>().Position.X;
            Assert.True(x >= last, $"frame {i}: X went back from {last} to {x}");
            last = x;
            worst = Math.Max(worst, Math.Abs(x - 2 * c.RenderTick));
            Assert.True(c.RenderTick < c.ServerTick);
            if (mirror.Has<PreviousTransform2D>()) Assert.Equal(x, mirror.Get<PreviousTransform2D>().Value.Position.X); // like Teleport
        }
        Assert.True(worst < 1.0, $"client X up to {worst:0.00} units off 2·RenderTick");
        Assert.True(c.ServerTick - c.RenderTick > 0.1 * 60 * 0.9, "renders about InterpolationDelay behind");
    }

    [Fact]
    public void Jumps_longer_than_SnapDistance_snap()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var clientApp = net.ConnectedClient(server, Proto.Build, c => c with { SnapDistance = 50 });
        var c = clientApp.Resources.Get<NetClient>();
        var e = server.World.CreateEntity(new Transform2D(), new Health());
        e.AddTag<Replicated>();
        // Generous timeouts: under a full parallel test run frames can lag far behind the wall clock. The checks
        // are on values, never on how many frames something takes.
        net.WaitFor(() => c.IsServerTickSynced && Proto.Mirror(clientApp, e).IsAlive, "mirror", 15);
        var mirror = Proto.Mirror(clientApp, e);
        // Interpolating the resting entity (render time past its first sample), not a fixed frame count.
        var spawnTick = (double)server.Time.FixedTick;
        net.WaitFor(() => c.RenderTick > spawnTick, "render time past the spawn", 15);

        e.Get<Transform2D>().Position = new Vector2(1000, 0);
        var seen = new List<float>();
        net.WaitFor(() =>
        {
            Assert.True(mirror.IsAlive, "the mirror was recreated (did the client reconnect?)");
            seen.Add(mirror.Get<Transform2D>().Position.X);
            return MathF.Abs(seen[^1] - 1000) < 0.01f;
        }, "teleport arrives", 15);
        // Lerping between two equal samples can round to 999.99994: compare with a tolerance far below any slide.
        Assert.All(seen, x => Assert.True(MathF.Abs(x) < 0.01f || MathF.Abs(x - 1000) < 0.01f, $"slid through {x}; seen {string.Join(",", seen)}"));
    }

    [Fact]
    public void Without_SnapDistance_a_jump_slides()
    {
        using var net = new NetHarness();
        var server = net.Server(Proto.Build);
        var clientApp = net.ConnectedClient(server, Proto.Build);
        var c = clientApp.Resources.Get<NetClient>();
        var e = server.World.CreateEntity(new Transform2D(), new Health());
        e.AddTag<Replicated>();
        net.WaitFor(() => c.IsServerTickSynced && Proto.Mirror(clientApp, e).IsAlive, "mirror");
        var mirror = Proto.Mirror(clientApp, e);
        net.Frames(20);
        e.Get<Transform2D>().Position = new Vector2(1000, 0);
        var seen = new List<float>();
        net.WaitFor(() =>
        {
            seen.Add(mirror.Get<Transform2D>().Position.X);
            return seen[^1] == 1000;
        }, "jump arrives");
        Assert.Contains(seen, x => x is > 0 and < 1000);
    }

    [Fact]
    public void Extrapolation_is_capped_when_snapshots_stop()
    {
        using var net = new NetHarness();
        var server = net.Server(Mover);
        var clientApp = net.ConnectedClient(server, Proto.Build, c => c with { MaxExtrapolation = 0.1 });
        var c = clientApp.Resources.Get<NetClient>();
        var e = server.World.CreateEntity(new Transform2D(), new Health());
        e.AddTag<Replicated>();
        net.WaitFor(() => c.IsServerTickSynced && Proto.Mirror(clientApp, e).IsAlive, "mirror");
        var mirror = Proto.Mirror(clientApp, e);
        net.Frames(30);

        server.Time.Paused = true; // no fixed steps: no new ticks, so no new snapshots
        var lastServerX = e.Get<Transform2D>().Position.X;
        net.Frames(40);
        var x = mirror.Get<Transform2D>().Position.X;
        Assert.True(x <= lastServerX + 2 * 0.1 * 60 + 0.5, $"extrapolated to {x}, server stopped at {lastServerX}");
    }
}
