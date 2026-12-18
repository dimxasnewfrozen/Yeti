using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Net.Tests;

public struct Inner
{
    public float A;
    public Vector2 B;
}

/// <summary>A nested struct, a quantized float and an exact int.</summary>
public struct Nested : IComponent
{
    public Inner In;
    public float Top;
    public int Count;
}

public struct Named : IComponent
{
    public string? Text;
    public float V;
}

public struct Turn : IComponent
{
    public Quaternion Q;
}

/// <summary>The field codec, quantization and per-field deltas (D-033), checked directly.</summary>
public class QuantizationTests
{
    private static byte[] Encode<T>(ComponentCodec<T> codec, T value) where T : struct
    {
        var buffer = new ByteBuffer();
        codec.Write(ref value, new FieldWriter(buffer, new StringTable(), null));
        return buffer.Span.ToArray();
    }

    private static T Decode<T>(ComponentCodec<T> codec, byte[] bytes) where T : struct
    {
        var reader = new FieldReader(_ => default, (_, _) => 0);
        reader.Reset(bytes, 0, bytes.Length);
        var value = new T();
        codec.Read(ref value, reader);
        Assert.True(reader.AtEnd);
        return value;
    }

    /// <summary>Delta-encodes <paramref name="now"/> against <paramref name="before"/>, rebuilds it, and returns the delta.</summary>
    private static byte[] RoundTripDelta(Atom[] atoms, byte[] before, byte[] now)
    {
        var delta = new ByteBuffer();
        AtomDelta.Write(atoms, before, now, delta);
        var rebuilt = new ByteBuffer();
        AtomDelta.Apply(atoms, before, delta.Span, rebuilt);
        Assert.Equal(now, rebuilt.Span.ToArray()); // byte-identical: the baseline histories stay equal
        return delta.Span.ToArray();
    }

    [Theory]
    [InlineData(3.1f, -3.1f)]
    [InlineData(-3.1f, 3.1f)]
    [InlineData(MathF.PI, -MathF.PI)]
    [InlineData(0.01f, -0.01f)]
    [InlineData(6.2f, 0.05f)]
    public void Angles_wrap_and_their_deltas_take_the_short_way(float from, float to)
    {
        var codec = ComponentCodec<Transform2D>.For(new NetPrecision { AngleBits = 12 });
        var before = Encode(codec, new Transform2D(Vector2.Zero, from));
        var now = Encode(codec, new Transform2D(Vector2.Zero, to));
        var delta = RoundTripDelta(codec.Atoms!, before, now);
        Assert.True(delta.Length <= 3, $"a small turn across ±π should cost a byte or two, not {delta.Length}");
        var decoded = Decode(codec, now).Rotation;
        Assert.InRange(decoded, -MathF.PI, MathF.PI - 1e-6f); // [−π, π)
        Assert.True(NearOps.Angle(decoded, to, 2 * MathF.PI / 4096 + 1e-5f), $"{to} came back as {decoded}");
    }

    [Fact]
    public void Angle_bits_cover_a_full_turn_without_seams()
    {
        for (var bits = 4; bits <= 24; bits += 4)
            for (var a = -10.0; a <= 10; a += 0.37)
            {
                var k = Quantize.AngleToBits((float)a, bits);
                Assert.True(k < 1UL << bits);
                var back = Quantize.BitsToAngle(k, bits);
                Assert.True(NearOps.Angle(back, (float)a, (float)(2 * Math.PI / (1L << bits)) + 1e-4f), $"{a} at {bits} bits -> {back}");
            }
        Assert.Equal(0UL, Quantize.AngleToBits(float.NaN, 12));
        Assert.Equal(0UL, Quantize.AngleToBits(float.PositiveInfinity, 12));
    }

    [Fact]
    public void Nested_structs_are_quantized_and_delta_coded_per_field()
    {
        var codec = ComponentCodec<Nested>.For(new NetPrecision { Step = 0.01f });
        // In.A, In.B.X, In.B.Y, Top: zigzag; Count: fixed.
        Assert.Equal([AtomKind.ZigZag, AtomKind.ZigZag, AtomKind.ZigZag, AtomKind.ZigZag, AtomKind.Fixed], codec.Atoms!.Select(a => a.Kind));
        var a = new Nested { In = new Inner { A = 1.234f, B = new Vector2(-5, 7.5f) }, Top = 100, Count = 3 };
        var b = a;
        b.In.B.Y += 0.02f;
        var ea = Encode(codec, a);
        var eb = Encode(codec, b);
        var delta = RoundTripDelta(codec.Atoms!, ea, eb);
        Assert.Equal(2, delta.Length); // mask + a difference of 2 steps
        var decoded = Decode(codec, eb);
        Assert.Equal(1.23f, decoded.In.A, 0.0001f);
        Assert.Equal(new Vector2(-5, 7.52f), decoded.In.B);
        Assert.Equal(3, decoded.Count);
        Assert.True(codec.Near(ref b, ref decoded, 0));
    }

    [Fact]
    public void Strings_are_sent_whole_only_when_they_change()
    {
        var codec = ComponentCodec<Named>.For(new NetPrecision { Step = 0.5f });
        var a = Encode(codec, new Named { Text = "Ålice ✓", V = 1 });
        var sameText = Encode(codec, new Named { Text = "Ålice ✓", V = 2 });
        var newText = Encode(codec, new Named { Text = "Bob", V = 2 });
        Assert.Equal(2, RoundTripDelta(codec.Atoms!, a, sameText).Length); // mask + V's difference
        var delta = RoundTripDelta(codec.Atoms!, a, newText);
        Assert.True(delta.Length >= 1 + 2 + 3, "the new string travels whole");
        Assert.Equal("Bob", Decode(codec, newText).Text);
        Assert.Equal("", Decode(codec, Encode(codec, new Named { Text = null })).Text); // null travels as empty
        RoundTripDelta(codec.Atoms!, newText, Encode(codec, new Named { Text = new string('x', 2000), V = -3 }));
    }

    [Fact]
    public void More_than_64_fields_fall_back_to_whole_values()
    {
        var codec = ComponentCodec<Wide>.For(NetPrecision.Exact);
        Assert.Null(codec.Atoms);
        var codec64 = ComponentCodec<Nested>.For(NetPrecision.Exact);
        Assert.NotNull(codec64.Atoms);
    }

    [Fact]
    public void Wide_components_replicate_end_to_end()
    {
        using var net = new SimNet();
        static void Build(App app) => app.Resources.Get<NetEndpoint>().Replicate<Wide>();
        var server = net.Server(Build);
        var client = net.ConnectedClient(server, Build);
        var e = server.World.CreateEntity(new Wide { F0 = 1, F64 = 2 });
        e.AddTag<Replicated>();
        net.WaitFor(() => Proto.TryGet<Wide>(client, e, out var w) && w.F64 == 2, "spawn");
        e.Get<Wide>().F63 = 9;
        e.Get<Wide>().F64 = 10;
        net.WaitFor(() => Proto.TryGet<Wide>(client, e, out var w) && w is { F63: 9, F64: 10, F0: 1 }, "update");
    }

    [Fact]
    public void Fixed_point_values_clamp_at_two_to_the_52nd_and_NaN_is_zero()
    {
        const long limit = 1L << 52;
        Assert.Equal(limit, Quantize.ToFixed(1e30, 0.01));
        Assert.Equal(-limit, Quantize.ToFixed(-1e30, 0.01));
        Assert.Equal(limit, Quantize.ToFixed(double.PositiveInfinity, 1));
        Assert.Equal(-limit, Quantize.ToFixed(float.NegativeInfinity, 1));
        Assert.Equal(0, Quantize.ToFixed(double.NaN, 0.01));

        // The largest possible jump, from one end to the other, still delta-codes and rebuilds exactly.
        var codec = ComponentCodec<Nested>.For(new NetPrecision { Step = 0.01f });
        var low = Encode(codec, new Nested { Top = -1e30f, In = new Inner { A = float.NaN } });
        var high = Encode(codec, new Nested { Top = 1e30f, In = new Inner { A = float.PositiveInfinity } });
        RoundTripDelta(codec.Atoms!, low, high);
        RoundTripDelta(codec.Atoms!, high, low);
        var decoded = Decode(codec, high);
        Assert.Equal((float)(limit * (double)0.01f), decoded.Top);
        Assert.Equal(0f, Decode(codec, low).In.A);
    }

    public static TheoryData<Quaternion> Rotations()
    {
        var data = new TheoryData<Quaternion>
        {
            Quaternion.Identity,
            new Quaternion(0, 0, 0, -1),                                             // −identity
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2),  // two components at 1/√2
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI),      // w = 0
            -Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, 2, 3)), 2.5f), // negative w
            new Quaternion(0.5f, 0.5f, 0.5f, 0.5f),                                  // four-way tie
            new Quaternion(-0.5f, 0.5f, -0.5f, -0.5f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2 + 1e-4f), // just past 90°
            new Quaternion(3, 0, 0, 4),                                              // not normalized
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(Rotations))]
    public void Smallest_three_keeps_the_rotation(Quaternion q)
    {
        foreach (var bits in new[] { 6, 12, 20 })
        {
            var back = Quantize.UnpackQuaternion(Quantize.PackQuaternion(q, bits), bits);
            Assert.Equal(1f, back.Length(), 1e-3f);
            var expected = Quaternion.Normalize(q);
            var angle = 2 * MathF.Acos(MathF.Min(1, MathF.Abs(Quaternion.Dot(expected, back))));
            var allowed = bits switch { 6 => 0.1f, 12 => 0.003f, _ => 1e-4f };
            Assert.True(angle <= allowed, $"{q} at {bits} bits came back as {back}: {angle} rad off");
            var largest = (int)(Quantize.PackQuaternion(q, bits) & 3);
            Assert.True(largest switch { 0 => back.X, 1 => back.Y, 2 => back.Z, _ => back.W } >= 0, "the largest component comes back positive");
            Assert.True(NearOps.Rotation(expected, back, 2f / ((1 << bits) - 1) + 1e-5f), $"{q} vs {back} at {bits} bits");
        }
        var codec = ComponentCodec<Turn>.For(new NetPrecision { QuaternionBits = 12 });
        var bytes = Encode(codec, new Turn { Q = q });
        Assert.Equal(Quantize.QuaternionBytes(12), bytes.Length);
        // Re-encoding a decoded value may pick another "largest" component at a tie (90° turns), but not another rotation.
        var again = Decode(codec, Encode(codec, new Turn { Q = Decode(codec, bytes).Q })).Q;
        Assert.True(NearOps.Rotation(Decode(codec, bytes).Q, again, 4f / 4095), $"{q}: {Decode(codec, bytes).Q} re-encoded as {again}");
    }

    [Fact]
    public void Zero_or_broken_quaternions_become_identity()
    {
        // Zero isn't a step of the odd 2^bits − 1 grid, so "identity" comes back within half a step (~0.01° at 12 bits).
        foreach (var q in new[] { default, new Quaternion(float.NaN, 0, 0, 1), new Quaternion(float.PositiveInfinity, 0, 0, 0) })
            Assert.True(NearOps.Rotation(Quaternion.Identity, Quantize.UnpackQuaternion(Quantize.PackQuaternion(q, 12), 12), 2e-4f), q.ToString());
    }

    [Fact]
    public void Precision_is_part_of_the_handshake_hash_and_tolerance_is_not()
    {
        uint Hash(NetPrecision? p)
        {
            var app = new App(new AppConfig { Name = "h", ConfigureLogging = NetHarness.Quiet });
            app.AddPlugin(new NetClientPlugin(new NetClientConfig { GameId = NetHarness.GameId }));
            var e = app.Resources.Get<NetEndpoint>();
            e.Replicate<Nested>(p);
            return Internals.ProtocolHash(e);
        }
        var exact = Hash(null);
        Assert.Equal(exact, Hash(NetPrecision.Exact));
        Assert.NotEqual(exact, Hash(new NetPrecision { Step = 0.01f }));
        Assert.NotEqual(Hash(new NetPrecision { Step = 0.01f }), Hash(new NetPrecision { Step = 0.02f }));
        Assert.NotEqual(Hash(new NetPrecision { Step = 0.01f }),
            Hash(new NetPrecision { Step = 0.01f, Fields = new Dictionary<string, NetPrecision> { ["Top"] = NetPrecision.Exact } }));
        Assert.Equal(Hash(new NetPrecision { Step = 0.01f }), Hash(new NetPrecision { Step = 0.01f, Tolerance = 3 }));
        Assert.Throws<ArgumentException>(() => Hash(new NetPrecision { Fields = new Dictionary<string, NetPrecision> { ["Nope"] = NetPrecision.Exact } }));
    }

    [Fact]
    public void A_client_with_another_precision_is_rejected()
    {
        using var net = new SimNet();
        var server = net.Server(app => app.Resources.Get<NetEndpoint>().Replicate<Nested>(new NetPrecision { Step = 0.01f }));
        var app = net.Client(server, a => a.Resources.Get<NetEndpoint>().Replicate<Nested>(new NetPrecision { Step = 0.001f }));
        var c = app.Resources.Get<NetClient>();
        net.WaitFor(() => c.State == NetClientState.Disconnected, "rejected");
        Assert.Equal(DisconnectCause.Rejected, c.DisconnectCause);
        Assert.Contains("Registered types differ", c.DisconnectReason);
    }

    /// <summary>
    /// Under loss, reordering and jitter, with quantized, nested, string and wide components changing every tick, the
    /// client's snapshot history is byte-for-byte the server's for every snapshot both have.
    /// </summary>
    [Fact]
    public void Baseline_history_is_byte_identical_on_both_sides()
    {
        using var net = new SimNet(seed: 11) { LatencyMs = 40, JitterMs = 40, Loss = 0.15 };
        static void Build(App app)
        {
            var e = app.Resources.Get<NetEndpoint>();
            e.Replicate<Transform2D>(NetPrecision.Transform);
            e.Replicate<Nested>(new NetPrecision { Step = 0.05f, Fields = new Dictionary<string, NetPrecision> { ["Top"] = new() { AngleBits = 10 } } });
            e.Replicate<Named>(new NetPrecision { Step = 0.1f });
            e.Replicate<Turn>(new NetPrecision { QuaternionBits = 9 });
            e.Replicate<Wide>();
        }
        var server = net.Server(Build);
        var client = net.ConnectedClient(server, Build);
        var rng = new Random(3);
        var entities = new List<Entity>();
        for (var i = 0; i < 60; i++)
        {
            var e = server.World.CreateEntity(new Transform2D(), new Nested(), new Named { Text = "n" }, new Turn { Q = Quaternion.Identity });
            if (i % 7 == 0) e.Add(new Wide());
            e.AddTag<Replicated>();
            entities.Add(e);
        }
        var compared = 0;
        for (var f = 0; f < 400; f++)
        {
            foreach (var e in entities)
            {
                if (rng.Next(3) != 0) continue;
                ref var t = ref e.Get<Transform2D>();
                t.Position += new Vector2((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() * 3);
                t.Rotation += (float)rng.NextDouble();
                ref var n = ref e.Get<Nested>();
                n.Top += 0.7f;
                n.In.B.X -= 0.123f;
                n.Count++;
                if (rng.Next(10) == 0) e.Get<Named>().Text = "name " + rng.Next(100);
                e.Get<Turn>().Q = Quaternion.CreateFromYawPitchRoll(f * 0.1f, -f * 0.05f, rng.Next(4));
                if (e.TryGet<Wide>(out _)) e.Get<Wide>().F33++;
            }
            net.Frame();
            compared += CompareHistories(server.Resources.Get<NetServer>(), client.Resources.Get<NetClient>());
        }
        Assert.True(compared > 50, $"only {compared} snapshots compared");
    }

    private static int CompareHistories(NetServer server, NetClient client)
    {
        var sh = (SnapshotState[])Internals.Field(Internals.Field(server, "_replicator")!, "_history")!;
        var ch = (SnapshotState[])Internals.Field(Internals.Field(client, "_replicator")!, "_history")!;
        var compared = 0;
        for (var i = 0; i < sh.Length; i++)
        {
            var s = sh[i];
            var c = ch[i];
            if (s.Seq == 0 || c.Seq != s.Seq) continue;
            Assert.Equal(s.Count, c.Count);
            for (var r = 0; r < s.Count; r++)
            {
                Assert.Equal(s.Records[r].NetId, c.Records[r].NetId);
                Assert.Equal(s.Records[r].Mask, c.Records[r].Mask);
                Assert.True(s.Block(s.Records[r]).SequenceEqual(c.Block(c.Records[r])), $"seq {s.Seq} entity {s.Records[r].NetId} differs");
            }
            compared++;
        }
        return compared;
    }
}
