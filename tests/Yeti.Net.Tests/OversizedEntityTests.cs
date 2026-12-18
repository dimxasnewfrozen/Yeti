namespace Yeti.Net.Tests;

/// <summary>An entity too large for one message is logged once and left out of snapshots, never thrown (M15).</summary>
public class OversizedEntityTests
{
    private static (SimNet Net, App Server, App Client, LogCapture Log) Setup(int maxReliable = 4096)
    {
        var log = new LogCapture();
        var net = new SimNet();
        var server = net.Server(Proto.Build, c => c with { MaxReliableMessageBytes = maxReliable }, logging: log.Configure);
        var client = net.ConnectedClient(server, Proto.Build, c => c with { MaxReliableMessageBytes = maxReliable });
        return (net, server, client, log);
    }

    private static Entity Replicated(App server, Health health)
    {
        var e = server.World.CreateEntity(health);
        e.AddTag<Replicated>();
        return e;
    }

    private static int Warnings(LogCapture log) => log.Lines.Count(l => l.StartsWith("Warning:", StringComparison.Ordinal) && l.Contains("isn't replicated until it shrinks", StringComparison.Ordinal));

    [Fact]
    public void An_oversized_entity_is_skipped_with_one_warning_and_the_rest_still_replicate()
    {
        var (net, server, client, log) = Setup();
        using var _ = net;
        var small = Replicated(server, new Health { Value = 1, Name = "ok" });
        var huge = Replicated(server, new Health { Value = 2, Name = new string('x', 8000) });
        var after = Replicated(server, new Health { Value = 3 });

        net.WaitFor(() => Proto.Mirror(client, small).IsAlive && Proto.Mirror(client, after).IsAlive, "the others spawn");
        net.Frames(30); // many snapshots: still one warning
        Assert.False(Proto.Mirror(client, huge).IsAlive);
        Assert.Equal(1, Warnings(log));
        Assert.Equal(2, Proto.All<Health>(client.World).Count);

        // Shrinking it brings it in as an ordinary spawn.
        huge.Get<Health>().Name = "small now";
        net.WaitFor(() => Proto.Mirror(client, huge).IsAlive, "spawn after shrinking");
        Assert.Equal("small now", Proto.Mirror(client, huge).Get<Health>().Name);

        // Growing again despawns it on the client and warns again.
        huge.Get<Health>().Name = new string('y', 8000);
        net.WaitFor(() => !Proto.Mirror(client, huge).IsAlive, "despawn after growing");
        Assert.Equal(2, Warnings(log));
        Assert.True(Proto.Mirror(client, small).IsAlive);
    }

    [Fact]
    public void A_component_over_64_KiB_is_skipped_too()
    {
        var (net, server, client, log) = Setup(maxReliable: 1024 * 1024);
        using var _ = net;
        var huge = Replicated(server, new Health { Value = 2, Name = new string('z', 70_000) });
        var small = Replicated(server, new Health { Value = 1 });
        net.WaitFor(() => Proto.Mirror(client, small).IsAlive, "the other spawns");
        Assert.False(Proto.Mirror(client, huge).IsAlive);
        Assert.Equal(1, Warnings(log));
    }

    [Fact]
    public void An_entity_just_under_the_limit_is_sent_reliably_in_one_part()
    {
        var (net, server, client, log) = Setup();
        using var _ = net;
        var big = Replicated(server, new Health { Value = 9, Name = new string('b', 2900) }); // > one packet, < 4096 - 1024
        net.WaitFor(() => Proto.Mirror(client, big).IsAlive, "reliable spawn");
        Assert.Equal(2900, Proto.Mirror(client, big).Get<Health>().Name!.Length);
        Assert.Equal(0, Warnings(log));
    }
}
