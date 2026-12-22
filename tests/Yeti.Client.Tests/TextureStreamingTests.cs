using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M21 CT4 (docs/design/shipping-essentials.md 3.6): the streaming budget logic (<see cref="StreamingPlanner"/>) and
/// <see cref="TextureStreaming"/> end to end on the recording device: start small, promote, demote, swap under the
/// same handle, and validate.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public sealed class TextureStreamingTests : IDisposable
{
    // A 64×64 texture's mips in bytes (BC7): 4096, 1024, 256, 64, 16, 16, 16.
    private static readonly long[] Bc7Chain = [4096, 1024, 256, 64, 16, 16, 16];

    private readonly string _root = Directory.CreateTempSubdirectory("yeti-streaming-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static List<StreamingPlanner.Change> Plan(StreamingPlanner planner, double now, long budget = long.MaxValue, long upload = long.MaxValue,
        int hysteresis = 1, double cooldown = 0)
    {
        var changes = new List<StreamingPlanner.Change>();
        planner.Plan(now, new StreamingPlanner.Limits(budget, upload, hysteresis, cooldown), changes);
        return changes;
    }

    private static void CompleteAll(StreamingPlanner planner, List<StreamingPlanner.Change> changes, double now)
    {
        foreach (var c in changes) planner.Complete(c.Index, c.Top, now);
    }

    [Fact]
    public void A_texture_no_renderer_reports_is_promoted_to_full_detail()
    {
        var planner = new StreamingPlanner();
        var i = planner.Add(Bc7Chain, 4, 0);
        Assert.Equal(48, planner.ResidentBytes);
        var changes = Plan(planner, 1);
        Assert.Equal([new StreamingPlanner.Change(i, 0, 5488)], changes);
        Assert.Equal(5488, planner.ResidentBytes); // in flight: the larger size is counted
        Assert.Equal(1, planner.PendingCount);
        Assert.Empty(Plan(planner, 2)); // nothing new while it is in flight
        planner.Complete(i, 0, 2);
        Assert.Equal(0, planner.Top(i));
        Assert.Equal(0, planner.PendingCount);
    }

    [Fact]
    public void Reports_pick_the_most_detailed_mip_asked_and_out_of_view_falls_back_to_the_floor()
    {
        var planner = new StreamingPlanner();
        var i = planner.Add(Bc7Chain, 4, 0);
        planner.Report(i, 2.7f);
        planner.Report(i, 1.2f); // a second camera, closer
        Assert.Equal(1, planner.Wanted(i)); // rounded down: never blurrier than asked
        CompleteAll(planner, Plan(planner, 1), 1);
        Assert.Equal(1, planner.Top(i));
        Assert.Equal(4, planner.Wanted(i)); // reported before, not since: out of view
        planner.Report(i, -3f);
        Assert.Equal(0, planner.Wanted(i));
        planner.Report(i, 50f);
        Assert.Equal(0, planner.Wanted(i)); // the closest report of the frame wins
    }

    [Fact]
    public void Hysteresis_keeps_one_spare_mip_and_cooldown_spaces_changes()
    {
        var planner = new StreamingPlanner();
        var i = planner.Add(Bc7Chain, 4, 0);
        planner.Report(i, 0);
        CompleteAll(planner, Plan(planner, 10, cooldown: 1), 10);
        Assert.Equal(0, planner.Top(i));

        planner.Report(i, 1.5f); // wants 1: one spare mip is kept
        Assert.Empty(Plan(planner, 20, cooldown: 1));
        planner.Report(i, 2.5f); // wants 2: demote
        planner.Report(i, 2.5f);
        Assert.Empty(Plan(planner, 10.5, cooldown: 1)); // within the cooldown of the last change
        planner.Report(i, 2.5f);
        var changes = Plan(planner, 11.5, cooldown: 1);
        Assert.Equal([new StreamingPlanner.Change(i, 2, 368)], changes);
    }

    [Fact]
    public void Promotions_stop_at_the_memory_budget()
    {
        var planner = new StreamingPlanner();
        var i = planner.Add(Bc7Chain, 4, 0);
        planner.Report(i, 0);
        var changes = Plan(planner, 1, budget: 1500);
        Assert.Equal([new StreamingPlanner.Change(i, 1, 1392)], changes); // mip 0 would need 5488
        planner.Complete(i, 1, 1);
        Assert.True(planner.ResidentBytes <= 1500);
    }

    [Fact]
    public void The_upload_budget_spreads_promotions_over_frames_but_never_starves_a_large_one()
    {
        var planner = new StreamingPlanner();
        var a = planner.Add(Bc7Chain, 4, 0);
        var b = planner.Add(Bc7Chain, 4, 0);
        planner.Report(a, 0);
        planner.Report(b, 3);
        var first = Plan(planner, 1, upload: 1000);
        Assert.Equal([new StreamingPlanner.Change(a, 0, 5488)], first); // over the cap, but the first change of the frame
        CompleteAll(planner, first, 1);
        planner.Report(a, 0); // still in view
        planner.Report(b, 3);
        Assert.Equal([new StreamingPlanner.Change(b, 3, 112)], Plan(planner, 2, upload: 1000));
    }

    [Fact]
    public void Over_budget_textures_shed_mips_most_surplus_first_ignoring_the_cooldown()
    {
        var planner = new StreamingPlanner();
        var near = planner.Add(Bc7Chain, 4, 0);
        var far = planner.Add(Bc7Chain, 4, 0);
        planner.Report(near, 0);
        planner.Report(far, 0);
        CompleteAll(planner, Plan(planner, 1), 1);
        Assert.Equal(2 * 5488, planner.ResidentBytes);

        // The budget drops; "far" now wants mip 1 (within the hysteresis, so no ordinary demotion).
        planner.Report(near, 0);
        planner.Report(far, 1);
        var changes = Plan(planner, 1.1, budget: 9000, cooldown: 60);
        Assert.Equal([new StreamingPlanner.Change(far, 1, 1392)], changes); // one mip from the texture with detail to spare
        CompleteAll(planner, changes, 1.1);
        Assert.True(planner.ResidentBytes <= 9000);
        Assert.Equal(0, planner.Top(near));
    }

    [Fact]
    public void Floors_are_never_crossed_and_removal_releases_memory()
    {
        var planner = new StreamingPlanner();
        var i = planner.Add(Bc7Chain, 4, 0);
        planner.Report(i, 99);
        Assert.Empty(Plan(planner, 1, budget: 1)); // already at its floor, even over budget
        Assert.Equal(4, planner.Floor(i));
        planner.Remove(i);
        Assert.Equal(0, planner.ResidentBytes);
        Assert.Equal(0, planner.Count);
        Assert.Equal(i, planner.Add(Bc7Chain, 6, 0)); // the slot is reused
    }

    [Fact]
    public void A_streamed_texture_loads_small_then_streams_in_and_out_under_the_same_handle()
    {
        File.WriteAllBytes(Path.Combine(_root, "rock.ktx2"), Ktx2Tests.Write(Ktx2Header.VkBc7Unorm, TextureFormat.Bc7, 64, 64, 7));
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            using var assets = new AssetServer(new AssetConfig { Root = _root });
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var textures = new Textures(window, assets);
            var streaming = new TextureStreaming(assets, NullLogger.Instance) { Enabled = true, StartResidentBytes = 64, CooldownSeconds = 0, EvictAfterSeconds = 0, LingerSeconds = 0, GraceSeconds = 0, ReadInline = true };
            textures.Streaming = streaming;

            var rock = textures.Load("rock.ktx2");
            Assert.Equal(new System.Numerics.Vector2(64, 64), textures.Size(rock)); // the file's size, not the resident mip's
            var first = textures.Handle(rock.Id);
            Assert.Equal((4, 4, 3), (device.Describe(first).Width, device.Describe(first).Height, device.Describe(first).MipLevels)); // mips 4..6

            streaming.Update(1); // tracked; never reported, so it is read whole
            Assert.Equal(4, streaming.ResidentMip(rock));
            Assert.Equal(1, streaming.PendingCount);
            streaming.Update(2); // swapped in
            var full = textures.Handle(rock.Id);
            Assert.NotEqual(first, full);
            Assert.False(device.IsValid(first)); // the old texture is destroyed
            Assert.Equal((64, 7), (device.Describe(full).Width, device.Describe(full).MipLevels));
            Assert.Equal(0, streaming.ResidentMip(rock));
            Assert.Equal(5488, streaming.ResidentBytes);

            streaming.Report(rock, 2f); // far away: log2(64 / 2) = 5, clamped to the floor (4)
            streaming.Update(3);
            streaming.Update(4);
            Assert.Equal(4, streaming.ResidentMip(rock));
            Assert.Equal(4, device.Describe(textures.Handle(rock.Id)).Width);
            Assert.Equal(48, streaming.ResidentBytes);

            textures.Unload(rock);
            streaming.Update(5);
            Assert.Equal(0, streaming.StreamedCount);
            Assert.Empty(device.Validate());
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void Disabled_streaming_loads_textures_whole_and_tracks_nothing()
    {
        File.WriteAllBytes(Path.Combine(_root, "rock.ktx2"), Ktx2Tests.Write(Ktx2Header.VkBc5Unorm, TextureFormat.Bc5, 16, 16, 5));
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            using var assets = new AssetServer(new AssetConfig { Root = _root });
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var textures = new Textures(window, assets) { Streaming = new TextureStreaming(assets, NullLogger.Instance) };
            var rock = textures.Load("rock.ktx2");
            Assert.Equal(5, device.Describe(textures.Handle(rock.Id)).MipLevels);
            textures.Streaming.Update(1);
            Assert.Equal(0, textures.Streaming.StreamedCount);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    private const int HeaderBytes = Ktx2Header.FixedBytes + 7 * Ktx2Header.LevelEntryBytes; // a 64×64 chain: 7 levels

    /// <summary>Streams rock.ktx2 in whole and back out to its floor with <paramref name="config"/>; returns the bytes read for each change.</summary>
    private static (long In, long Out) StreamInAndOut(AssetConfig config)
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            using var assets = new AssetServer(config);
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var streaming = new TextureStreaming(assets, NullLogger.Instance) { Enabled = true, StartResidentBytes = 64, CooldownSeconds = 0, EvictAfterSeconds = 0, LingerSeconds = 0, GraceSeconds = 0, ReadInline = true };
            var textures = new Textures(window, assets) { Streaming = streaming };
            var rock = textures.Load("rock.ktx2");
            streaming.Update(1);
            streaming.Update(2);
            Assert.Equal(0, streaming.ResidentMip(rock));
            var promoted = streaming.BytesRead;
            streaming.Report(rock, 2f);
            streaming.Update(3);
            streaming.Update(4);
            Assert.Equal(4, streaming.ResidentMip(rock));
            Assert.Equal(4, device.Describe(textures.Handle(rock.Id)).Width);
            Assert.Empty(device.Validate());
            return (promoted, streaming.BytesRead - promoted);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void Streaming_reads_only_the_header_and_the_levels_it_needs_from_a_loose_file()
    {
        File.WriteAllBytes(Path.Combine(_root, "rock.ktx2"), Ktx2Tests.Write(Ktx2Header.VkBc7Unorm, TextureFormat.Bc7, 64, 64, 7));
        var (promoted, demoted) = StreamInAndOut(new AssetConfig { Root = _root });
        Assert.Equal(HeaderBytes + 5488, promoted); // every level, no DFD or padding
        Assert.Equal(HeaderBytes + 48, demoted); // mips 4..6 only
    }

    [Fact]
    public void Streaming_reads_ranges_from_a_pack_entry_stored_uncompressed()
    {
        var file = Ktx2Tests.Write(Ktx2Header.VkBc7Unorm, TextureFormat.Bc7, 64, 64, 7);
        var zip = Path.Combine(_root, "assets.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var entry = archive.CreateEntry("rock.ktx2", System.IO.Compression.CompressionLevel.NoCompression).Open();
            entry.Write(file);
        }
        var mount = Path.Combine(_root, "packed");
        using (var probe = new ZipFileProvider(zip, mount))
        using (var stream = probe.OpenRead(Path.Combine(mount, "rock.ktx2")))
        {
            Assert.True(stream.CanSeek);
            stream.Seek(12, SeekOrigin.Begin);
            Assert.Equal(file[12], (byte)stream.ReadByte());
        }
        var (promoted, demoted) = StreamInAndOut(new AssetConfig { Root = mount, Files = new ZipFileProvider(zip, mount) });
        Assert.Equal(HeaderBytes + 5488, promoted);
        Assert.Equal(HeaderBytes + 48, demoted);
    }

    /// <summary>The disk, but its streams can't seek (a provider over a network stream, say).</summary>
    private sealed class UnseekableFiles : IFileProvider
    {
        public bool Exists(string path) => File.Exists(path);

        public Stream OpenRead(string path) => new Forward(File.OpenRead(path));

        public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true) => [];

        private sealed class Forward(Stream inner) : Stream
        {
            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void Flush()
            {
            }

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    [Fact]
    public void A_stream_that_cannot_seek_is_read_whole()
    {
        var file = Ktx2Tests.Write(Ktx2Header.VkBc7Unorm, TextureFormat.Bc7, 64, 64, 7);
        var path = Path.Combine(_root, "rock.ktx2");
        File.WriteAllBytes(path, file);
        using var assets = new AssetServer(new AssetConfig { Root = _root });
        var streaming = new TextureStreaming(assets, NullLogger.Instance);
        var (header, levels) = streaming.ReadLevels(new UnseekableFiles(), path, 4);
        Assert.Equal(7, header.Levels.Count);
        Assert.Equal([16, 16, 16], levels.Select(l => l.Length));
        Assert.Equal(header.LevelData(file, 5).ToArray(), levels[1]);
        Assert.Equal(file.Length, streaming.BytesRead);
    }

    [Fact]
    public void Projected_diameter_shrinks_with_distance()
    {
        var view = new CameraView
        {
            Projection = System.Numerics.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1, 0.1f, 100f),
            ViewportHeight = 1000, Near = 0.1f, Position = default,
        };
        var near = Renderer3D.ProjectedDiameter(view, new System.Numerics.Vector3(0, 0, -11), 1);
        var far = Renderer3D.ProjectedDiameter(view, new System.Numerics.Vector3(0, 0, -21), 1);
        Assert.Equal(100f, near, 0.01f); // 2 units at distance 10 with a 90° fov over 1000 px
        Assert.Equal(near / 2, far, 0.01f);
    }
}
