using System.Numerics;
using Yeti.Scatter;

namespace Yeti.Tests;

/// <summary>M18 scatter data: chunking, editing, the .scatter format, and placement rules (density, spacing, slope, height, seeds).</summary>
public class ScatterTests
{
    private static ScatterInstance At(float x, float z, int prototype = 0, float scale = 1f) =>
        new(new Vector3(x, 1, z), Quaternion.CreateFromYawPitchRoll(x * 0.1f, 0.2f, 0), scale, prototype);

    /// <summary>A flat floor at y = 0 everywhere.</summary>
    private static bool Flat(Vector2 xz, out Vector3 point, out Vector3 normal)
    {
        point = new Vector3(xz.X, 0, xz.Y);
        normal = Vector3.UnitY;
        return true;
    }

    // ---------------------------------------------------------------- data

    [Fact]
    public void Instances_land_in_their_chunks()
    {
        var data = new ScatterData(10f);
        data.Add(At(1, 1));
        data.Add(At(9.9f, 0.5f));
        data.Add(At(-0.1f, 3));
        data.Add(At(25, -12, 2));
        Assert.Equal(4, data.Count);
        Assert.Equal(2, data.GetChunk(0, 0)!.Count);
        Assert.Equal(1, data.GetChunk(-1, 0)!.Count);
        Assert.Equal(1, data.GetChunk(2, -2)!.Count);
        Assert.Null(data.GetChunk(5, 5));
        var chunk = data.GetChunk(0, 0)!;
        Assert.Equal(new Vector3(1, 1, 0.5f), chunk.Min);
        Assert.Equal(new Vector3(9.9f, 1, 1), chunk.Max);
        Assert.Throws<ArgumentException>(() => data.Add(new ScatterInstance(new Vector3(float.NaN, 0, 0), Quaternion.Identity, 1, 0)));
        Assert.Throws<ArgumentException>(() => data.Add(new ScatterInstance(Vector3.Zero, Quaternion.Identity, 1, 70000)));
    }

    [Fact]
    public void The_matrix_is_scale_then_rotation_then_translation()
    {
        var item = new ScatterInstance(new Vector3(3, 4, 5), Quaternion.CreateFromYawPitchRoll(0.7f, -0.3f, 0.2f), 1.5f, 0);
        var expected = Matrix4x4.CreateScale(1.5f) * Matrix4x4.CreateFromQuaternion(item.Rotation) * Matrix4x4.CreateTranslation(item.Position);
        var m = item.ToMatrix();
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
                Assert.Equal(expected[r, c], m[r, c], 1e-5f);
        Assert.Equal(Matrix4x4.CreateTranslation(1, 2, 3), new ScatterInstance(new Vector3(1, 2, 3), default, 0, 0).ToMatrix());
    }

    [Fact]
    public void Remove_in_radius_honours_the_prototype_filter_and_reports_what_went()
    {
        var data = new ScatterData(4f);
        for (var x = 0; x < 10; x++) data.Add(At(x, 0, x % 2));
        var removed = new List<ScatterInstance>();
        Assert.Equal(3, data.RemoveInRadius(new Vector3(4, 50, 0), 2.5f, p => p == 0, removed)); // 2, 4, 6 (any height)
        Assert.All(removed, r => Assert.Equal(0, r.Prototype));
        Assert.Equal(7, data.Count);
        Assert.Equal(2, data.CountInRadius(new Vector3(4, 0, 0), 2.5f)); // 3 and 5 are left
        Assert.Equal(0, data.CountInRadius(new Vector3(4, 0, 0), 2.5f, p => p == 0));
        Assert.True(data.Remove(At(3, 0, 1)));
        Assert.False(data.Remove(At(3, 0, 1)));
        Assert.Equal(6, data.Count);
        Assert.True(data.AnyWithin(new Vector3(5.5f, 0, 0), 0.6f));
        Assert.False(data.AnyWithin(new Vector3(4, 0, 0), 0.9f));
    }

    [Fact]
    public void Files_round_trip_compactly()
    {
        var data = new ScatterData(16f);
        var random = new ScatterRandom(5);
        for (var i = 0; i < 300; i++)
            data.Add(new ScatterInstance(new Vector3(random.Range(-100, 100), random.Range(-5, 5), random.Range(-100, 100)),
                Quaternion.Normalize(new Quaternion(random.Range(-1, 1), random.Range(-1, 1), random.Range(-1, 1), random.Range(-1, 1))),
                random.Range(0.5f, 2f), i % 7));
        var bytes = data.ToBytes();
        Assert.Equal(16 + data.Chunks.Count(c => c.Count > 0) * 12 + 300 * 24, bytes.Length);
        var back = ScatterData.Read(bytes);
        Assert.Equal(16f, back.ChunkSize);
        Assert.Equal(300, back.Count);
        var original = data.Chunks.SelectMany(c => c.Instances.ToArray()).OrderBy(i => i.Position.X).ToList();
        var loaded = back.Chunks.SelectMany(c => c.Instances.ToArray()).OrderBy(i => i.Position.X).ToList();
        for (var i = 0; i < original.Count; i++)
        {
            Assert.Equal(original[i].Position, loaded[i].Position);
            Assert.Equal(original[i].Prototype, loaded[i].Prototype);
            Assert.Equal(original[i].Scale, loaded[i].Scale, 2e-3f); // half float
            Assert.True(MathF.Abs(Quaternion.Dot(original[i].Rotation, loaded[i].Rotation)) > 0.99999f); // 16-bit components
        }
        // Saved again, the bytes are stable.
        Assert.Equal(back.ToBytes(), ScatterData.Read(back.ToBytes()).ToBytes());
    }

    [Fact]
    public void Bad_files_are_refused_before_allocating()
    {
        var good = new ScatterData();
        good.Add(At(1, 1));
        var bytes = good.ToBytes();
        Assert.Throws<InvalidDataException>(() => ScatterData.Read(bytes.AsSpan(0, 10)));
        var badMagic = (byte[])bytes.Clone();
        badMagic[0] = 0;
        Assert.Throws<InvalidDataException>(() => ScatterData.Read(badMagic));
        var huge = (byte[])bytes.Clone();
        BitConverter.TryWriteBytes(huge.AsSpan(12), uint.MaxValue); // chunk count
        Assert.Throws<InvalidDataException>(() => ScatterData.Read(huge));
        var count = (byte[])bytes.Clone();
        BitConverter.TryWriteBytes(count.AsSpan(24), 1_000_000u); // instances in the chunk
        Assert.Throws<InvalidDataException>(() => ScatterData.Read(count));
        Assert.Throws<InvalidDataException>(() => ScatterData.Read([.. bytes, 0]));
        var version = (byte[])bytes.Clone();
        version[4] = 9;
        Assert.Throws<InvalidDataException>(() => ScatterData.Read(version));
    }

    [Fact]
    public void Any_corruption_is_an_InvalidDataException_and_the_largest_prototype_loads()
    {
        var good = new ScatterData(4f);
        for (var i = 0; i < 6; i++) good.Add(new ScatterInstance(new Vector3(i * 3, 0, i), Quaternion.Identity, 1f, i == 5 ? ScatterData.MaxPrototype : i));
        var bytes = good.ToBytes();
        Assert.Equal(ScatterData.MaxPrototype, ScatterData.Read(bytes).Chunks.ToArray().SelectMany(c => c.Instances.ToArray()).Max(x => x.Prototype));

        // Seeded random corruption: a file either loads or is refused with InvalidDataException, never anything else.
        var random = new Random(1234);
        for (var round = 0; round < 2000; round++)
        {
            var bad = (byte[])bytes.Clone();
            for (var k = random.Next(1, 4); k > 0; k--) bad[random.Next(bad.Length)] = (byte)random.Next(256);
            try { ScatterData.Read(bad); }
            catch (InvalidDataException) { }
        }
    }

    // ---------------------------------------------------------------- placement

    [Fact]
    public void A_dab_fills_to_the_density_and_not_beyond()
    {
        var settings = new ScatterBrushSettings { Radius = 10f, Density = 0.1f, Spacing = 0f };
        var data = new ScatterData();
        var random = new ScatterRandom(1);
        var placed = new List<ScatterInstance>();
        var n = ScatterPlacement.Place(Vector3.Zero, settings, [new ScatterChoice(0, 1)], ref random, Flat, data, placed);
        Assert.Equal((int)MathF.Round(0.1f * MathF.PI * 100), n); // 31
        Assert.All(placed, p => Assert.True(new Vector2(p.Position.X, p.Position.Z).Length() <= 10.0001f));
        data.AddRange(placed.ToArray());
        placed.Clear();
        Assert.Equal(0, ScatterPlacement.Place(Vector3.Zero, settings, [new ScatterChoice(0, 1)], ref random, Flat, data, placed)); // already full
        // Another prototype doesn't count against this one's density.
        Assert.Equal(31, ScatterPlacement.Place(Vector3.Zero, settings, [new ScatterChoice(1, 1)], ref random, Flat, data, placed));
    }

    [Fact]
    public void Spacing_keeps_instances_apart()
    {
        var settings = new ScatterBrushSettings { Radius = 8f, Density = 1f, Spacing = 2f };
        var random = new ScatterRandom(2);
        var placed = new List<ScatterInstance>();
        ScatterPlacement.Place(Vector3.Zero, settings, [new ScatterChoice(0, 1)], ref random, Flat, null, placed);
        Assert.NotEmpty(placed);
        for (var i = 0; i < placed.Count; i++)
            for (var j = i + 1; j < placed.Count; j++)
            {
                var d = placed[i].Position - placed[j].Position;
                Assert.True(d.X * d.X + d.Z * d.Z >= 4f - 1e-4f);
            }
    }

    [Fact]
    public void Slope_and_height_limits_filter_the_surface()
    {
        // A ramp: x < 0 is flat at y = 0, x >= 0 is a 45° slope going up.
        static bool Ramp(Vector2 xz, out Vector3 point, out Vector3 normal)
        {
            var slope = xz.X >= 0;
            point = new Vector3(xz.X, slope ? xz.X : 0, xz.Y);
            normal = slope ? Vector3.Normalize(new Vector3(-1, 1, 0)) : Vector3.UnitY;
            return true;
        }
        var random = new ScatterRandom(3);
        var placed = new List<ScatterInstance>();
        var flatOnly = new ScatterBrushSettings { Radius = 10, Density = 0.5f, Spacing = 0, SlopeMax = 30 };
        ScatterPlacement.Place(Vector3.Zero, flatOnly, [new ScatterChoice(0, 1)], ref random, Ramp, null, placed);
        Assert.NotEmpty(placed);
        Assert.All(placed, p => Assert.True(p.Position.X < 0));
        placed.Clear();
        var steepOnly = new ScatterBrushSettings { Radius = 10, Density = 0.5f, Spacing = 0, SlopeMin = 40, SlopeMax = 50 };
        ScatterPlacement.Place(Vector3.Zero, steepOnly, [new ScatterChoice(0, 1)], ref random, Ramp, null, placed);
        Assert.NotEmpty(placed);
        Assert.All(placed, p => Assert.True(p.Position.X >= 0));
        placed.Clear();
        var low = new ScatterBrushSettings { Radius = 10, Density = 0.5f, Spacing = 0, SlopeMax = 90, HeightMax = 3 };
        ScatterPlacement.Place(Vector3.Zero, low, [new ScatterChoice(0, 1)], ref random, Ramp, null, placed);
        Assert.All(placed, p => Assert.True(p.Position.Y <= 3));
        Assert.Equal(45f, ScatterPlacement.SlopeDegrees(new Vector3(-1, 1, 0)), 1e-3f);
    }

    [Fact]
    public void Placement_is_deterministic_for_a_seed_and_follows_the_rules()
    {
        var settings = new ScatterBrushSettings { Radius = 6, Density = 0.4f, ScaleMin = 0.5f, ScaleMax = 0.75f, RandomYaw = 0, AlignToNormal = 1, Offset = -0.1f };
        static bool Tilted(Vector2 xz, out Vector3 point, out Vector3 normal)
        {
            point = new Vector3(xz.X, 2, xz.Y);
            normal = Vector3.Normalize(new Vector3(0.3f, 1, 0));
            return true;
        }
        List<ScatterInstance> Run(ulong seed)
        {
            var random = new ScatterRandom(seed);
            var list = new List<ScatterInstance>();
            ScatterPlacement.Place(new Vector3(5, 0, 5), settings, [new ScatterChoice(3, 1), new ScatterChoice(4, 3)], ref random, Tilted, null, list);
            return list;
        }
        var a = Run(42);
        Assert.Equal(a, Run(42));
        Assert.NotEqual(a, Run(43));
        var up = Vector3.Normalize(new Vector3(0.3f, 1, 0));
        foreach (var item in a)
        {
            Assert.InRange(item.Scale, 0.5f, 0.75f);
            Assert.Contains(item.Prototype, new[] { 3, 4 });
            Assert.Equal(1f, Vector3.Dot(Vector3.Transform(Vector3.UnitY, item.Rotation), up), 1e-4f); // aligned to the normal
            Assert.Equal(2f - 0.1f * item.Scale * up.Y, item.Position.Y, 1e-4f); // sunk along its up axis
        }
        Assert.True(a.Count(i => i.Prototype == 4) > a.Count(i => i.Prototype == 3)); // weight 3 vs 1
        // The probe missing everywhere places nothing; no choices place nothing.
        var r = new ScatterRandom(1);
        var none = new List<ScatterInstance>();
        Assert.Equal(0, ScatterPlacement.Place(Vector3.Zero, settings, [new ScatterChoice(0, 1)], ref r, (Vector2 _, out Vector3 p, out Vector3 n) => { p = n = default; return false; }, null, none));
        Assert.Equal(0, ScatterPlacement.Place(Vector3.Zero, settings, [], ref r, Flat, null, none));
    }

    [Fact]
    public void The_random_sequence_is_fixed_across_platforms()
    {
        var r = new ScatterRandom(0);
        Assert.Equal(0xE220A8397B1DCDAFUL, r.NextUInt64()); // SplitMix64's published first output for seed 0
        var f = new ScatterRandom(9);
        for (var i = 0; i < 1000; i++) Assert.InRange(f.NextFloat(), 0f, 0.99999994f);
    }
}
