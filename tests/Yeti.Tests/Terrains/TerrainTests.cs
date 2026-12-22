using System.Numerics;
using Yeti.Assets;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Yeti.Tests.Terrains;

/// <summary>M18 terrain data: sampling, raycasts, the .terrain format, heightmap PNGs, brushes and world queries.</summary>
public class TerrainTests
{
    /// <summary>A 64 m square terrain of 65 x 65 samples (1 m cells, 16-cell chunks) with heights from <paramref name="height"/>.</summary>
    private static TerrainData Make(Func<float, float, float> height, float heightScale = 100f)
    {
        var data = new TerrainData(65, 65, new Vector2(64), heightScale, chunkSize: 16);
        for (var z = 0; z < 65; z++)
            for (var x = 0; x < 65; x++)
                data.SetHeight(x, z, height(x, z));
        data.MarkHeightsChanged();
        return data;
    }

    [Fact]
    public void Sampling_a_plane_is_exact_anywhere()
    {
        // h = 10 + 0.5 x + 0.25 z: every triangle lies in the plane, so any point on it samples exactly.
        var data = Make((x, z) => 10 + 0.5f * x + 0.25f * z);
        foreach (var (x, z) in new[] { (0f, 0f), (3.3f, 7.9f), (12.5f, 12.5f), (63.99f, 0.01f), (40.2f, 63f) })
            Assert.Equal(10 + 0.5f * x + 0.25f * z, data.SampleHeight(x, z), 3);
        var expected = Vector3.Normalize(new Vector3(-0.5f, 1, -0.25f));
        var n = data.SampleNormal(20.4f, 31.7f);
        Assert.True(Vector3.Distance(expected, n) < 1e-4f, $"normal {n}, expected {expected}");
        // Outside, clamped to the edge.
        Assert.Equal(data.SampleHeight(64, 10), data.SampleHeight(80, 10), 4);
    }

    [Fact]
    public void Sampling_follows_the_triangles_not_bilinear()
    {
        // One raised corner (1, 1): along the cell's diagonal the triangles interpolate linearly from 0 to 1.
        var data = Make((x, z) => x == 1 && z == 1 ? 1f : 0f);
        Assert.Equal(0.5f, data.SampleHeight(0.5f, 0.5f), 4);   // on the diagonal: halfway
        Assert.Equal(0.25f, data.SampleHeight(0.25f, 0.25f), 4);
        Assert.Equal(0f, data.SampleHeight(1f, 0f), 4);        // the corner (1, 0) stays low
        Assert.Equal(0.25f, data.SampleHeight(0.75f, 0.25f), 4); // triangle (00, 11, 10): fz = 0.25
    }

    [Fact]
    public void Raycasts_hit_the_surface_from_above_and_at_an_angle()
    {
        var data = Make((x, z) => 5 + MathF.Sin(x * 0.2f) * 2 + z * 0.1f);
        Assert.True(data.Raycast(new Vector3(20.3f, 50, 30.7f), -Vector3.UnitY, 100, out var down));
        Assert.Equal(data.SampleHeight(20.3f, 30.7f), down.Point.Y, 3);
        Assert.Equal(50 - down.Point.Y, down.Distance, 3);
        Assert.True(down.Normal.Y > 0.5f);

        var origin = new Vector3(-10, 30, 10);
        var dir = Vector3.Normalize(new Vector3(1, -0.5f, 0.3f));
        Assert.True(data.Raycast(origin, dir, 500, out var slanted));
        Assert.Equal(data.SampleHeight(slanted.Point.X, slanted.Point.Z), slanted.Point.Y, 2);
        // Nothing before the hit: march the ray and check it stays above the ground until there.
        for (var t = 0f; t < slanted.Distance - 0.05f; t += 0.05f)
        {
            var p = origin + dir * t;
            if (p.X < 0 || p.Z < 0 || p.X > 64 || p.Z > 64) continue;
            Assert.True(p.Y >= data.SampleHeight(p.X, p.Z) - 1e-3f, $"the ray went under the ground at t = {t}");
        }
        Assert.False(data.Raycast(origin, dir, slanted.Distance * 0.5f, out _)); // too short
        Assert.False(data.Raycast(new Vector3(20, 50, 20), Vector3.UnitY, 100, out _)); // pointing away
    }

    [Fact]
    public void A_terrain_file_round_trips_compactly()
    {
        var data = Make((x, z) => 3 + x * 0.3f + MathF.Cos(z * 0.4f));
        data.Layers = [new TerrainLayer("grass.png", 3f), new TerrainLayer("rock.png") { Triplanar = true, Tint = new Color(200, 180, 160), NormalMap = "rock_n.png", AntiTiling = 0.25f }];
        data.BlendSharpness = 0.35f;
        TerrainBrushes.Paint(data, new Vector2(30, 30), new TerrainBrush(8), 1, 0.7f);
        using var stream = new MemoryStream();
        TerrainFile.Write(data, stream);
        Assert.True(stream.Length < 65 * 65 * 2 + 65 * 65 * 4, $"{stream.Length} bytes: not compressed");
        stream.Position = 0;
        var back = TerrainFile.Read(stream);

        Assert.Equal((data.SamplesX, data.SamplesZ, data.ChunkSize, data.Size, data.HeightScale), (back.SamplesX, back.SamplesZ, back.ChunkSize, back.Size, back.HeightScale));
        Assert.Equal(0.35f, back.BlendSharpness);
        Assert.Equal(2, back.Layers.Length);
        Assert.Equal("rock.png", back.Layers[1].Texture);
        Assert.Equal("rock_n.png", back.Layers[1].NormalMap);
        Assert.True(back.Layers[1].Triplanar);
        Assert.Equal(new Color(200, 180, 160), back.Layers[1].Tint);
        Assert.Equal(3f, back.Layers[0].Tiling);
        Assert.Equal((TerrainLayer.DefaultAntiTiling, 0.25f), (back.Layers[0].AntiTiling, back.Layers[1].AntiTiling));
        var step = data.HeightScale / 65535f;
        for (var i = 0; i < data.Heights.Length; i++)
            Assert.True(MathF.Abs(data.Heights[i] - back.Heights[i]) <= step, $"height {i}: {data.Heights[i]} vs {back.Heights[i]}");
        Assert.True(data.Splat[..(65 * 65 * 4)].SequenceEqual(back.Splat[..(65 * 65 * 4)]));

        // Float precision is exact.
        data.Precision = TerrainPrecision.Float32;
        stream.SetLength(0);
        TerrainFile.Write(data, stream);
        stream.Position = 0;
        Assert.True(data.Heights.SequenceEqual(TerrainFile.Read(stream).Heights));
    }

    [Fact]
    public void A_version_2_file_loads_its_layers_with_the_default_anti_tiling()
    {
        var data = Make((x, z) => 1f);
        data.Layers = [new TerrainLayer("grass.png", 3f) { AntiTiling = 0f, Surface = new Yeti.Surfaces.SurfaceMaterial(7) }];
        using var stream = new MemoryStream();
        TerrainFile.Write(data, stream);
        // Version 2: the same bytes without the layer's trailing anti-tiling float, and version 2 in the header.
        var v3 = stream.ToArray();
        // Header: magic, version, flags (8), five i32 (20), four f32 (16), layer count (1); the layer: "grass.png" (2 + 9),
        // no normal map (2), tiling (4), tint (4), flags (1), surface (2). The anti-tiling float follows.
        const int at = 8 + 20 + 16 + 1 + (2 + 9) + 2 + 4 + 4 + 1 + 2;
        var v2 = v3[..at].Concat(v3[(at + 4)..]).ToArray();
        BitConverter.GetBytes((ushort)2).CopyTo(v2, 4);
        Assert.Equal(0f, BitConverter.ToSingle(v3, at)); // what the newer writer stored there

        var back = TerrainFile.Read(new MemoryStream(v2));
        Assert.Equal((3f, 7, TerrainLayer.DefaultAntiTiling), (back.Layers[0].Tiling, (int)back.Layers[0].Surface.Id, back.Layers[0].AntiTiling));
        Assert.Equal(data.Heights.Length, back.Heights.Length); // the payload still lines up after the layers
        foreach (var h in back.Heights) Assert.Equal(1f, h, 0.01f);
    }

    [Fact]
    public void Bad_terrain_files_are_refused_before_allocating()
    {
        Assert.Throws<InvalidDataException>(() => TerrainFile.Read(new MemoryStream("not a terrain"u8.ToArray())));
        var data = Make((_, _) => 1);
        using var stream = new MemoryStream();
        TerrainFile.Write(data, stream);
        var bytes = stream.ToArray();
        // A huge sample count in the header.
        var huge = (byte[])bytes.Clone();
        BitConverter.GetBytes(100_000).CopyTo(huge, 8);
        Assert.Throws<InvalidDataException>(() => TerrainFile.Read(new MemoryStream(huge)));
        // Truncated data.
        Assert.Throws<InvalidDataException>(() => TerrainFile.Read(new MemoryStream(bytes[..(bytes.Length / 2)])));
    }

    /// <summary>A bare header: <paramref name="samples"/> a side, the splat map the same, 8 layers (two splat planes).</summary>
    private static byte[] CraftedHeader(int samples, byte[]? payload = null)
    {
        var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write("YTER"u8);
            w.Write((ushort)TerrainFile.Version);
            w.Write((ushort)1); // float heights
            w.Write(samples); w.Write(samples); w.Write(32); w.Write(samples); w.Write(samples);
            w.Write(1000f); w.Write(1000f); w.Write(100f); w.Write(0.2f);
            w.Write((byte)8);
            for (var i = 0; i < 8; i++)
            {
                w.Write((ushort)0); w.Write((ushort)0); w.Write(4f);
                w.Write(0xFFFFFFFFu); w.Write((byte)0); w.Write((ushort)0); w.Write(1f); // version 3: anti-tiling
            }
            if (payload is not null) w.Write(payload);
        }
        return stream.ToArray();
    }

    /// <summary>A non-seekable view of a stream, the way some file providers hand out entries.</summary>
    private sealed class ForwardOnly(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void A_crafted_header_without_its_payload_fails_without_allocating_the_terrain()
    {
        // 8193 a side with float heights and two splat planes declares ~800 MB; the header alone is ~150 bytes.
        var header = CraftedHeader(TerrainData.MaxSamples);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => TerrainFile.Read(new MemoryStream(header), maxSamples: TerrainData.MaxSamples));
        Assert.Throws<InvalidDataException>(() => TerrainFile.Read(new ForwardOnly(new MemoryStream(header)), maxSamples: TerrainData.MaxSamples));
        // A few KB of junk payload is still far too short to decode to 800 MB.
        Assert.Throws<InvalidDataException>(() => TerrainFile.Read(new MemoryStream(CraftedHeader(TerrainData.MaxSamples, new byte[4096])), maxSamples: TerrainData.MaxSamples));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1_000_000, $"the reader allocated {allocated} B before checking the payload");

        // The default cap for loads (and the asset loader's, AssetConfig.MaxTerrainSamples) refuses it from the header alone.
        Assert.Throws<InvalidDataException>(() => TerrainFile.Read(new MemoryStream(header)));
        Assert.Equal(TerrainFile.DefaultMaxLoadSamples, new AssetConfig().MaxTerrainSamples);

        // A real file still round-trips through a non-seekable stream.
        var data = Make((x, z) => (x + z) * 0.5f);
        data.Precision = TerrainPrecision.Float32;
        using var good = new MemoryStream();
        TerrainFile.Write(data, good);
        good.Position = 0;
        Assert.True(data.Heights.SequenceEqual(TerrainFile.Read(new ForwardOnly(good)).Heights));
    }

    [Fact]
    public void The_asset_loads_through_the_asset_server_and_queries_answer_in_world_space()
    {
        var root = Directory.CreateTempSubdirectory("yeti-terrain-").FullName;
        App? app = null;
        try
        {
            TerrainFile.Save(Make((x, z) => 2 + x * 0.1f), Path.Combine(root, "hill.terrain"));
            app = new App(new AppConfig { Assets = new AssetConfig { Root = root, HotReload = false } });
            app.Startup();
            var assets = app.Resources.Get<AssetServer>();
            var handle = TerrainAsset.LoadNow(assets, "hill.terrain");
            Assert.True(handle.TryGet(assets, out var loaded));
            Assert.Equal(65, loaded.SamplesX);
            app.World.CreateEntity(new Transform3D(new Vector3(-32, 1, -32)), new Terrain(handle));

            var terrains = app.Resources.Get<Yeti.Terrains.TerrainQueries>();
            Assert.True(terrains.SampleHeight(new Vector3(0, 100, 0), out var h, out var entity));
            Assert.Equal(1 + 2 + 32 * 0.1f, h, 3); // world x 0 is local x 32
            Assert.True(entity.IsAlive);
            Assert.False(terrains.SampleHeight(new Vector3(40, 0, 0), out _)); // outside
            Assert.True(terrains.Raycast(new Vector3(10, 50, 10), -Vector3.UnitY, 100, out var hit));
            Assert.Equal(entity, hit.Entity);
            Assert.Equal(1 + 2 + 42 * 0.1f, hit.Point.Y, 3);

            // The virtual flat terrain.
            var flat = TerrainAsset.LoadNow(assets, "yeti:terrain/flat?samples=33&size=10&chunk=16&height=5");
            Assert.True(flat.TryGet(assets, out var f));
            Assert.Equal((33, 10f, 5f), (f.SamplesX, f.Size.X, f.HeightScale));
        }
        finally
        {
            app?.Shutdown();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void A_16_bit_heightmap_png_round_trips()
    {
        var data = Make((x, z) => x * 0.7f + z * 0.2f, heightScale: 64f);
        using var png = new MemoryStream();
        TerrainHeightmap.ExportPng(data, png);
        png.Position = 0;
        var back = new TerrainData(65, 65, new Vector2(64), 64f, 16);
        TerrainHeightmap.ImportPng(back, png);
        for (var i = 0; i < data.Heights.Length; i++)
            Assert.Equal(data.Heights[i], back.Heights[i], 2);

        // Resampled into a coarser terrain: the plane stays a plane.
        png.Position = 0;
        var coarse = new TerrainData(33, 33, new Vector2(64), 64f, 16);
        TerrainHeightmap.ImportPng(coarse, png);
        Assert.Equal(data.SampleHeight(31, 17), coarse.SampleHeight(31, 17), 1);
    }

    [Fact]
    public void Brush_weights_fall_off_smoothly_to_the_rim()
    {
        var brush = new TerrainBrush(10, 0.5f);
        Assert.Equal(1f, brush.Weight(0));
        Assert.Equal(1f, brush.Weight(5));
        Assert.Equal(0.5f, brush.Weight(7.5f), 4);
        Assert.Equal(0f, brush.Weight(10));
        Assert.True(brush.Weight(6) > brush.Weight(8));
        Assert.Equal(1f, new TerrainBrush(10, 0).Weight(9.9f)); // hard edge
    }

    [Fact]
    public void Sculpt_brushes_raise_lower_flatten_and_smooth_only_under_them()
    {
        var data = Make((_, _) => 10f);
        var before = data.GetChunkHeightRevision(3, 3);
        var changed = TerrainBrushes.Sculpt(data, new Vector2(20, 20), new TerrainBrush(4, 0), TerrainSculpt.Raise, 2f);
        Assert.False(changed.IsEmpty);
        Assert.Equal(12f, data.GetHeight(20, 20));
        Assert.Equal(12f, data.GetHeight(23, 20));
        Assert.Equal(10f, data.GetHeight(25, 20));    // outside the radius
        Assert.Equal(before, data.GetChunkHeightRevision(3, 3)); // a far chunk wasn't touched
        Assert.NotEqual(0, data.GetChunkHeightRevision(1, 1));

        TerrainBrushes.Sculpt(data, new Vector2(20, 20), new TerrainBrush(4, 0), TerrainSculpt.Lower, 5f);
        Assert.Equal(7f, data.GetHeight(20, 20));
        TerrainBrushes.Sculpt(data, new Vector2(20, 20), new TerrainBrush(4, 0), TerrainSculpt.SetHeight, 1f, target: 15f);
        Assert.Equal(15f, data.GetHeight(20, 20));
        TerrainBrushes.Sculpt(data, new Vector2(20, 20), new TerrainBrush(2, 0), TerrainSculpt.Flatten, 0.5f, target: 11f);
        Assert.Equal(13f, data.GetHeight(20, 20));

        // Smooth pulls a spike towards its neighbours.
        data.SetHeight(40, 40, 30f);
        data.MarkHeightsChanged(new TerrainRect(40, 40, 40, 40));
        TerrainBrushes.Sculpt(data, new Vector2(40, 40), new TerrainBrush(0.5f, 0), TerrainSculpt.Smooth, 1f);
        Assert.Equal(10f + 20f / 9f, data.GetHeight(40, 40), 3);

        // Heights stay within 0..HeightScale.
        TerrainBrushes.Sculpt(data, new Vector2(50, 50), new TerrainBrush(2, 0), TerrainSculpt.Raise, 500f);
        Assert.Equal(data.HeightScale, data.GetHeight(50, 50));
    }

    [Fact]
    public void Painting_keeps_weights_summing_to_255_and_respects_slope_limits()
    {
        var data = Make((x, _) => x < 32 ? 0f : (x - 32) * 2f); // flat on the left, a 63-degree slope on the right
        data.Layers = [new TerrainLayer(), new TerrainLayer(), new TerrainLayer()];
        TerrainBrushes.Paint(data, new Vector2(16, 32), new TerrainBrush(6, 0.5f), 2, 0.6f);
        for (var x = 8; x <= 24; x++)
        {
            var sum = 0;
            for (var l = 0; l < TerrainData.MaxLayers; l++) sum += data.GetWeight(x, 32, l);
            Assert.Equal(255, sum);
        }
        Assert.True(data.GetWeight(16, 32, 2) > 140);
        Assert.Equal(0, data.GetWeight(30, 32, 2));

        // Only slopes under 30 degrees: the steep side stays unpainted.
        TerrainBrushes.Paint(data, new Vector2(40, 32), new TerrainBrush(20, 0), 1, 1f, maxSlope: 30f);
        Assert.Equal(0, data.GetWeight(50, 32, 1));
        Assert.Equal(255, data.GetWeight(25, 32, 1));
    }

    [Fact]
    public void Chunk_ranges_and_triangles_match_the_samples()
    {
        var data = Make((x, z) => x + z * 0.5f);
        data.GetChunkHeightRange(1, 0, out var min, out var max);
        Assert.Equal((16f, 32f + 8f), (min, max));
        data.GetHeightRange(out min, out max);
        Assert.Equal((0f, 64f + 32f), (min, max));

        var vertices = new Vector3[17 * 17];
        var indices = new int[16 * 16 * 6];
        var (v, i) = data.GetTriangles(16, 16, 32, 32, vertices, indices);
        Assert.Equal((289, 1536), (v, i));
        for (var t = 0; t < i; t += 3)
        {
            var n = Vector3.Cross(vertices[indices[t + 1]] - vertices[indices[t]], vertices[indices[t + 2]] - vertices[indices[t]]);
            Assert.True(n.Y > 0, "counter-clockwise seen from above");
        }
    }
}
