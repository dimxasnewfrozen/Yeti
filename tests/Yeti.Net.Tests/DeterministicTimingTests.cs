using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Net.Tests;

/// <summary>Timing-sensitive tests on the deterministic <see cref="SimNet"/>: simulated clock, latency and jitter.</summary>
public class DeterministicTimingTests
{
    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(2, 30, 10)]
    [InlineData(3, 80, 40)]
    public void ServerTick_converges_and_never_goes_backwards(int seed, double latencyMs, double jitterMs)
    {
        using var net = new SimNet(seed) { LatencyMs = latencyMs, JitterMs = jitterMs };
        var server = net.Server();
        var c = net.ConnectedClient(server).Resources.Get<NetClient>();
        Assert.False(c.IsServerTickSynced && c.ServerTick == 0);
        net.WaitFor(() => c.IsServerTickSynced, "tick sync");

        var last = c.ServerTick;
        var worst = 0.0;
        for (var i = 0; i < 600; i++)
        {
            net.Frame();
            Assert.True(c.ServerTick >= last, $"frame {i}: ServerTick went back from {last} to {c.ServerTick}");
            last = c.ServerTick;
            if (i > 120) worst = Math.Max(worst, Math.Abs(c.ServerTick - (server.Time.FixedTick + server.Time.FixedAlpha)));
        }
        Assert.True(worst < 2.5, $"ServerTick was up to {worst:0.00} ticks off the server's");
        // Both ways: latency plus up to the jitter, plus up to a frame of polling delay on each side.
        var low = 2 * latencyMs / 1000;
        var high = 2 * (latencyMs + jitterMs) / 1000 + 3 * SimNet.Dt;
        Assert.InRange(c.Rtt, low, high);
        Assert.InRange(server.Resources.Get<NetServer>().GetRtt(c.ConnectionId), low, high);
    }

    [Fact]
    public void Same_seed_same_run()
    {
        static List<double> Run()
        {
            using var net = new SimNet(9) { LatencyMs = 40, JitterMs = 30, Loss = 0.2 };
            var server = net.Server(Proto.Build);
            var app = net.ConnectedClient(server, Proto.Build);
            var c = app.Resources.Get<NetClient>();
            var e = server.World.CreateEntity(new Transform2D(), new Health());
            e.AddTag<Replicated>();
            var seen = new List<double>();
            for (var i = 0; i < 240; i++)
            {
                e.Get<Transform2D>().Position = new Vector2(i, 0);
                net.Frame();
                var m = Proto.Mirror(app, e);
                seen.Add(c.ServerTick);
                seen.Add(m.IsAlive ? m.Get<Transform2D>().Position.X : -1);
            }
            return seen;
        }
        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Without_SnapDistance_a_jump_slides()
    {
        using var net = new SimNet(4) { LatencyMs = 20, JitterMs = 10 };
        var server = net.Server(Proto.Build);
        var clientApp = net.ConnectedClient(server, Proto.Build);
        var c = clientApp.Resources.Get<NetClient>();
        var e = server.World.CreateEntity(new Transform2D(), new Health());
        e.AddTag<Replicated>();
        net.WaitFor(() => c.IsServerTickSynced && Proto.Mirror(clientApp, e).IsAlive, "mirror");
        var mirror = Proto.Mirror(clientApp, e);
        var spawnTick = (double)server.Time.FixedTick;
        net.WaitFor(() => c.RenderTick > spawnTick + 3, "render time past the spawn");

        e.Get<Transform2D>().Position = new Vector2(1000, 0);
        var seen = new List<float>();
        net.WaitFor(() =>
        {
            seen.Add(mirror.Get<Transform2D>().Position.X);
            return seen[^1] == 1000;
        }, "jump arrives");
        Assert.Contains(seen, x => x is > 0 and < 1000);
        for (var i = 1; i < seen.Count; i++) Assert.True(seen[i] >= seen[i - 1], "the slide went backwards");
    }

    [Fact]
    public void Jumps_longer_than_SnapDistance_snap_under_jitter()
    {
        using var net = new SimNet(5) { LatencyMs = 20, JitterMs = 20 };
        var server = net.Server(Proto.Build);
        var clientApp = net.ConnectedClient(server, Proto.Build, c => c with { SnapDistance = 50 });
        var c = clientApp.Resources.Get<NetClient>();
        var e = server.World.CreateEntity(new Transform2D(), new Health());
        e.AddTag<Replicated>();
        net.WaitFor(() => c.IsServerTickSynced && Proto.Mirror(clientApp, e).IsAlive, "mirror");
        var mirror = Proto.Mirror(clientApp, e);
        var spawnTick = (double)server.Time.FixedTick;
        net.WaitFor(() => c.RenderTick > spawnTick + 3, "render time past the spawn");

        e.Get<Transform2D>().Position = new Vector2(1000, 0);
        var seen = new List<float>();
        net.WaitFor(() =>
        {
            seen.Add(mirror.Get<Transform2D>().Position.X);
            return MathF.Abs(seen[^1] - 1000) < 0.01f;
        }, "teleport arrives");
        Assert.All(seen, x => Assert.True(MathF.Abs(x) < 0.01f || MathF.Abs(x - 1000) < 0.01f, $"slid through {x}"));
    }
}
