using Yeti.Systems;

namespace Yeti.Net.Tests;

/// <summary>A component the field codec can't encode (an array).</summary>
public struct Bag : IComponent
{
    public int[]? Items;
    public float Weight;

    public static void Write(ref NetWriter w, in Bag b)
    {
        var items = b.Items ?? [];
        w.Write((ushort)items.Length);
        foreach (var i in items) w.Write(i);
        w.Write(b.Weight);
    }

    public static void Read(ref NetReader r, out Bag b)
    {
        var items = new int[r.ReadUInt16()];
        for (var i = 0; i < items.Length; i++) items[i] = r.ReadInt32();
        b = new Bag { Items = items, Weight = r.ReadSingle() };
    }
}

/// <summary>A predicted component with a game codec that quantizes X to tenths.</summary>
public struct Packed : IComponent
{
    public float X;
    public int Count;

    public static void Write(ref NetWriter w, in Packed p)
    {
        w.Write((int)MathF.Round(p.X * 10));
        w.Write(p.Count);
    }

    public static void Read(ref NetReader r, out Packed p) => p = new Packed { X = r.ReadInt32() / 10f, Count = r.ReadInt32() };
}

public sealed class PackedMove(NetEndpoint net) : QuerySystem<Packed>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var span = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < span.Length; i++)
                if (net.TryGetCommand<Cmd>(entities[i], out var c))
                {
                    span[i].X += c.X;
                    span[i].Count++;
                }
        }
    }
}

/// <summary>Custom component codecs (D-035): whole values, canonical bytes, byte comparison for prediction.</summary>
public class CustomCodecTests
{
    [Fact]
    public void Field_codec_refuses_arrays_and_names_the_custom_overload()
    {
        var app = new App(new AppConfig { Name = "x", ConfigureLogging = NetHarness.Quiet });
        app.AddPlugin(new NetClientPlugin(new NetClientConfig { GameId = NetHarness.GameId }));
        var e = app.Resources.Get<NetEndpoint>();
        var ex = Assert.Throws<NotSupportedException>(() => e.Replicate<Bag>());
        Assert.Contains("Replicate<T>(writer, reader)", ex.Message);
        e.Replicate<Bag>(Bag.Write, Bag.Read);
        Assert.Throws<InvalidOperationException>(() => e.Replicate<Bag>(Bag.Write, Bag.Read));
    }

    [Fact]
    public void Custom_coded_components_round_trip_spawn_update_and_removal()
    {
        using var net = new SimNet(seed: 2) { LatencyMs = 20, JitterMs = 20, Loss = 0.2 };
        static void Build(App app) => app.Resources.Get<NetEndpoint>().Replicate<Bag>(Bag.Write, Bag.Read);
        var server = net.Server(Build);
        var client = net.ConnectedClient(server, Build);
        var e = server.World.CreateEntity(new Bag { Items = [1, 2, 3], Weight = 1.5f });
        e.AddTag<Replicated>();
        net.WaitFor(() => Proto.TryGet<Bag>(client, e, out var b) && b.Items!.SequenceEqual([1, 2, 3]) && b.Weight == 1.5f, "spawn");

        for (var i = 0; i < 50; i++)
        {
            e.Get<Bag>() = new Bag { Items = Enumerable.Range(0, i % 7).ToArray(), Weight = i };
            net.Frame();
        }
        net.WaitFor(() => Proto.TryGet<Bag>(client, e, out var b) && b.Weight == 49 && b.Items!.SequenceEqual(Enumerable.Range(0, 0)), "updates");
        e.Remove<Bag>();
        net.WaitFor(() => !Proto.Mirror(client, e).Has<Bag>(), "removal");
        e.Add(new Bag { Items = [9] });
        net.WaitFor(() => Proto.TryGet<Bag>(client, e, out var b) && b.Items is [9], "added back");
    }

    [Fact]
    public void A_reader_that_leaves_bytes_unread_drops_the_snapshot_not_the_connection()
    {
        using var net = new SimNet();
        var server = net.Server(app => app.Resources.Get<NetEndpoint>().Replicate<Bag>(Bag.Write, Bag.Read));
        var client = net.ConnectedClient(server, app => app.Resources.Get<NetEndpoint>().Replicate<Bag>(Bag.Write,
            (ref NetReader r, out Bag b) => b = new Bag { Items = [], Weight = r.ReadSingle() })); // a mismatched reader
        var e = server.World.CreateEntity(new Bag { Items = [5] });
        e.AddTag<Replicated>();
        net.Frames(30);
        Assert.Equal(NetClientState.Connected, client.Resources.Get<NetClient>().State);
        Assert.False(Proto.TryGet<Bag>(client, e, out _));
    }

    private static void BuildPacked(App app)
    {
        var net = app.Resources.Get<NetEndpoint>();
        net.RegisterInput<Cmd>();
        net.Replicate<Packed>(Packed.Write, Packed.Read);
        net.AddPredictedSystem(new PackedMove(net));
    }

    [Fact]
    public void Prediction_compares_custom_coded_values_by_their_bytes()
    {
        using var net = new SimNet { LatencyMs = 30 };
        var server = net.Server(BuildPacked);
        var clientApp = net.ConnectedClient(server, app =>
        {
            BuildPacked(app);
            var input = app.Resources.Get<NetInput<Cmd>>();
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(() => input.Current.X = 0.5f), SystemOrder.BeforePhysics);
        }, c => c with { PredictOwned = true, PredictionTolerance = 5 }); // the tolerance doesn't apply to custom codecs
        var c = clientApp.Resources.Get<NetClient>();
        var e = server.World.CreateEntity(new Packed(), new NetOwner(c.ConnectionId));
        e.AddTag<Replicated>();
        net.WaitFor(() => Proto.Mirror(clientApp, e) is { IsAlive: true } m && m.HasTag<Predicted>() && c.AcknowledgedInputTick > 0, "predicted");
        net.Frames(60);
        var corrections = PredictRig.CorrectionCount(c);
        net.Frames(120);
        Assert.Equal(corrections, PredictRig.CorrectionCount(c)); // same bytes every tick
        var mirror = Proto.Mirror(clientApp, e);
        Assert.True(mirror.Get<Packed>().Count > e.Get<Packed>().Count, "the client runs ahead");

        e.Get<Packed>().X += 0.01f; // under the codec's resolution: the same bytes, no correction
        net.Frames(60);
        Assert.Equal(corrections, PredictRig.CorrectionCount(c));

        e.Get<Packed>().X += 1; // far within the tolerance of 5, but the bytes differ
        net.WaitFor(() => PredictRig.CorrectionCount(c) > corrections, "byte difference corrects");
        corrections = PredictRig.CorrectionCount(c);
        e.Get<Packed>().Count += 1; // an int: only bytes can tell
        net.WaitFor(() => PredictRig.CorrectionCount(c) > corrections, "count corrects");
        corrections = PredictRig.CorrectionCount(c);
        net.Frames(120);
        Assert.Equal(corrections, PredictRig.CorrectionCount(c));
    }
}
