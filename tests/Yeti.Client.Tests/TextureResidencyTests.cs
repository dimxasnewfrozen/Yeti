using System.Numerics;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Client.Tests.Graph;
using Yeti.Graphics;
using Limits = Yeti.Graphics.StreamingPlanner.Limits;

namespace Yeti.Client.Tests;

/// <summary>
/// M24 A7 (docs/design/texture-streaming.md): the planner's budget bias, pressure, holding and claims, and
/// <see cref="TextureStreaming"/> on a recorded full-tier device: PNGs and model maps start small and gain mips under the
/// same handle, uploads split at the frame's cap, demotions copied on the GPU, fades, and changes to a texture while it streams.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public sealed class TextureResidencyTests : IDisposable
{
    // A 64×64 BC7 chain: 5488 bytes from mip 0, 1392 from 1, 368 from 2, 112 from 3, 48 from 4.
    private static readonly long[] Chain = [4096, 1024, 256, 64, 16, 16, 16];

    private readonly string _root = Directory.CreateTempSubdirectory("yeti-residency-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---------------------------------------------------------------- the planner

    private static StreamingPlanner Full(int textures)
    {
        var planner = new StreamingPlanner();
        for (var i = 0; i < textures; i++)
        {
            planner.Add(Chain, 0, 0, floor: 4);
            planner.Claim(i);
        }
        return planner;
    }

    private static List<StreamingPlanner.Change> Plan(StreamingPlanner planner, double now, in Limits limits, params float[] wants)
    {
        for (var i = 0; i < wants.Length; i++)
            if (float.IsFinite(wants[i])) planner.Report(i, wants[i]);
        var changes = new List<StreamingPlanner.Change>();
        planner.Plan(now, limits, changes);
        return changes;
    }

    private static void Settle(StreamingPlanner planner, ref double now, in Limits limits, params float[] wants)
    {
        for (var i = 0; i < 20; i++, now++)
            foreach (var c in Plan(planner, now, limits, wants)) planner.Complete(c.Index, c.Top, now);
    }

    [Fact]
    public void A_budget_too_small_takes_the_same_mips_from_every_texture_in_view()
    {
        var planner = Full(4);
        var now = 1.0;
        Settle(planner, ref now, new Limits(4 * 1392, long.MaxValue), 0.1f, 0.1f, 0.1f, 0.1f);
        Assert.Equal([1, 1, 1, 1], Enumerable.Range(0, 4).Select(planner.Top));
        Assert.Equal(4 * 5488, planner.WantedBytes);
        Assert.Equal(1f, planner.Bias);

        Settle(planner, ref now, new Limits(long.MaxValue, long.MaxValue), 0.1f, 0.1f, 0.1f, 0.1f);
        Assert.Equal([0, 0, 0, 0], Enumerable.Range(0, 4).Select(planner.Top)); // the budget is back
        Assert.Equal(0f, planner.Bias);
    }

    [Fact]
    public void What_the_bias_leaves_of_the_budget_is_used_and_the_choice_stays_put()
    {
        var planner = new StreamingPlanner();
        for (var i = 0; i < 4; i++) planner.Add(Chain, 4, 0);
        var limits = new Limits(2 * 5488 + 2 * 1392 + 100, long.MaxValue);
        var now = 1.0;
        Settle(planner, ref now, limits, -5f, -5f, -5f, -5f);
        Assert.Equal([0, 0, 1, 1], Enumerable.Range(0, 4).Select(planner.Top)); // not all four at mip 1
        Assert.True(planner.ResidentBytes <= limits.BudgetBytes);

        // The budget wavers around what is held: only what no longer fits changes, not every texture.
        Assert.Equal([new StreamingPlanner.Change(1, 1, 1392)], Plan(planner, now++, limits with { BudgetBytes = 2 * 5488 + 2 * 1392 - 1 }, -5f, -5f, -5f, -5f));
        planner.Complete(1, 1, now);
        Assert.Single(Plan(planner, now, limits, -5f, -5f, -5f, -5f));
    }

    [Fact]
    public void The_least_needed_mips_make_room_for_the_most_needed()
    {
        var planner = new StreamingPlanner();
        planner.Add(Chain, 4, 0); // comes into view
        planner.Add(Chain, 0, 0, floor: 4); // out of view, still cached
        planner.Add(Chain, 0, 0, floor: 4); // in view, far
        for (var i = 0; i < 3; i++) planner.Claim(i);
        var limits = new Limits(2 * 5488 + 48, long.MaxValue, HoldSeconds: 100);
        // Full: the one nothing wants gives way; the far one's surplus isn't needed, so it stays cached.
        Assert.Equal([new StreamingPlanner.Change(1, 4, 48)], Plan(planner, 1, limits, 0f, float.NaN, 2f));
        for (var i = 0; i < 5; i++) Assert.Empty(Plan(planner, 1.1, limits, 0f, float.NaN, 2f)); // it fades out: nothing more is shed, and nothing starts yet
        planner.Complete(1, 4, 1.2);
        Assert.Equal([new StreamingPlanner.Change(0, 0, 5488)], Plan(planner, 1.3, limits, 0f, float.NaN, 2f));
        planner.Complete(0, 0, 1.4);
        Assert.Equal(limits.BudgetBytes, planner.ResidentBytes);
    }

    [Fact]
    public void Demotions_in_flight_count_as_done_when_shedding()
    {
        var planner = Full(8);
        var limits = new Limits(8 * 1392 + 4 * 4096, long.MaxValue, CooldownSeconds: 1);
        var changes = Plan(planner, 1, limits, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f);
        Assert.Equal(4, changes.Count);
        for (var i = 1; i < 10; i++) Assert.Empty(Plan(planner, 1 + i * 0.01, limits, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f));
        foreach (var c in changes) planner.Complete(c.Index, c.Top, 1.1);
        for (var now = 2.0; now < 20; now++) Assert.Empty(Plan(planner, now, limits, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f));
        Assert.Equal(limits.BudgetBytes, planner.ResidentBytes);
    }

    [Fact]
    public void Surplus_mips_stay_for_the_hold_time_while_there_is_room()
    {
        var planner = Full(1);
        var limits = new Limits(long.MaxValue, long.MaxValue, HoldSeconds: 10);
        Assert.Empty(Plan(planner, 1, limits)); // out of view from here on
        Assert.Empty(Plan(planner, 10.9, limits));
        Assert.Equal([new StreamingPlanner.Change(0, 4, 48)], Plan(planner, 11, limits));

        planner = Full(1);
        Plan(planner, 1, limits);
        Plan(planner, 6, limits, 0f); // a look at it starts the hold again
        Plan(planner, 7, limits);
        Assert.Empty(Plan(planner, 16, limits));
        Assert.Single(Plan(planner, 17, limits));
    }

    [Fact]
    public void A_view_drawn_once_still_gets_its_mips()
    {
        var planner = new StreamingPlanner();
        for (var i = 0; i < 3; i++) planner.Add(Chain, 4, 0);
        var limits = new Limits(long.MaxValue, long.MaxValue, HoldSeconds: 10, MaxPromotions: 1, LingerSeconds: 1);
        for (var i = 0; i < 3; i++) planner.Claim(i);
        var changes = Plan(planner, 1, limits, 0f, 0f, 0f); // reported this once
        for (var now = 1.1; changes.Count > 0; now += 0.1)
        {
            planner.Complete(changes[0].Index, changes[0].Top, now);
            changes = Plan(planner, now, limits);
        }
        Assert.Equal([0, 0, 0], Enumerable.Range(0, 3).Select(planner.Top));
    }

    [Fact]
    public void An_impossible_budget_ends_at_the_floors_without_thrashing()
    {
        var planner = Full(3);
        var now = 1.0;
        var limits = new Limits(10, long.MaxValue);
        Settle(planner, ref now, limits, 0f, 0f, 0f);
        Assert.Equal([4, 4, 4], Enumerable.Range(0, 3).Select(planner.Top));
        for (var i = 0; i < 5; i++) Assert.Empty(Plan(planner, now++, limits, 0f, 0f, 0f));
    }

    [Fact]
    public void A_texture_nothing_claims_waits_for_the_grace_then_loads_whole_in_what_the_others_leave()
    {
        var planner = new StreamingPlanner();
        planner.Add(Chain, 4, 0);
        planner.Add(Chain, 0, 0, floor: 4);
        planner.Claim(1);
        var limits = new Limits(long.MaxValue, long.MaxValue, GraceSeconds: 0.5);
        Assert.Equal(1, planner.UnclaimedCount);
        Assert.Empty(Plan(planner, 0.4, limits, float.NaN, 0f)); // a 3D renderer may still claim it
        Assert.Equal([new StreamingPlanner.Change(0, 0, 5488)], Plan(planner, 0.5, limits, float.NaN, 0f));
        planner.Complete(0, 0, 0.5);

        var now = 2.0;
        Settle(planner, ref now, limits with { BudgetBytes = 5488 + 1392 }, float.NaN, 0f);
        Assert.Equal((1, 0), (planner.Top(0), planner.Top(1)));
        Assert.Equal(0f, planner.Bias);
    }

    [Fact]
    public void Unclaimed_textures_never_blur_the_ones_in_view()
    {
        var planner = new StreamingPlanner();
        for (var i = 0; i < 4; i++) planner.Add(Chain, 0, 0, floor: 4); // loaded whole; only the last is ever seen
        var now = 10.0;
        Settle(planner, ref now, new Limits(5488 + 3 * 48, long.MaxValue), float.NaN, float.NaN, float.NaN, 0f);
        Assert.Equal([4, 4, 4, 0], Enumerable.Range(0, 4).Select(planner.Top));
        Assert.Equal(0f, planner.Bias);
    }

    [Fact]
    public void Promotions_in_flight_are_limited_and_a_failed_one_waits()
    {
        var planner = new StreamingPlanner();
        for (var i = 0; i < 3; i++) planner.Add(Chain, 4, 0);
        var limits = new Limits(long.MaxValue, long.MaxValue, MaxPromotions: 2);
        Assert.Equal([0, 1], Plan(planner, 1, limits, 0f, 0f, 0f).Select(c => c.Index));
        Assert.Empty(Plan(planner, 2, limits, 0f, 0f, 0f));
        planner.Cancel(0, retryAt: 10);
        planner.Complete(1, 0, 2);
        Assert.Equal([2], Plan(planner, 3, limits, 0f, 0f, 0f).Select(c => c.Index));
        planner.Complete(2, 0, 3);
        Assert.Empty(Plan(planner, 9, limits, 0f, 0f, 0f));
        Assert.Equal([0], Plan(planner, 10, limits, 0f, 0f, 0f).Select(c => c.Index));
    }

    [Fact]
    public void A_steady_planner_allocates_nothing()
    {
        var planner = Full(64);
        var changes = new List<StreamingPlanner.Change>(64);
        var limits = new Limits(64 * 1400, long.MaxValue);
        void Frame(double now)
        {
            for (var i = 0; i < 64; i++) planner.Report(i, 0.3f);
            planner.Plan(now, limits, changes);
            foreach (var c in changes) planner.Complete(c.Index, c.Top, now);
        }
        for (var i = 0; i < 100; i++) Frame(i);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 100; i < 200; i++) Frame(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Planning_many_changes_at_once_allocates_nothing()
    {
        var planner = Full(64);
        var changes = new List<StreamingPlanner.Change>(64);
        var limits = new Limits(long.MaxValue, long.MaxValue);
        void Frame(int now)
        {
            for (var i = 0; i < 64; i++) planner.Report(i, (i + now) % 2 == 0 ? 0f : 4f);
            planner.Plan(now, limits, changes);
            foreach (var c in changes) planner.Complete(c.Index, c.Top, now);
        }
        for (var i = 0; i < 100; i++) Frame(i);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 100; i < 200; i++) Frame(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(64, changes.Count); // half promoted, half demoted: both are sorted
    }

    // ---------------------------------------------------------------- the device

    /// <summary>A recorded native device with the texture stack on it.</summary>
    private sealed class Rig : IDisposable
    {
        public readonly RecordingDevice Device = new();
        public readonly RecordingDevice2 Device2;
        public readonly AssetServer Assets;
        public readonly Textures Textures;
        public readonly TextureStreaming Streaming;
        public double Now = 1;

        public Rig(string root, IFileProvider? files = null)
        {
            Device2 = new RecordingDevice2(Device);
            GpuInterop.Attach(Device);
            TextureStreaming.CopierForTests = Device2;
            var config = new AssetConfig { Root = root };
            if (files != null) config = config with { Files = files };
            Assets = new AssetServer(config);
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            Streaming = new TextureStreaming(Assets, NullLogger.Instance)
            {
                Enabled = true, StartResidentBytes = 2000, CooldownSeconds = 0, EvictAfterSeconds = 0, LingerSeconds = 0, GraceSeconds = 3, FadeSeconds = 0, ReadInline = true,
            };
            Textures = new Textures(window, Assets) { Streaming = Streaming, DefaultFilter = TextureFilter.Trilinear };
        }

        /// <summary>Loads a texture and runs the frame that starts tracking it.</summary>
        public Texture Load(string name)
        {
            var texture = Textures.Load(name);
            Frame();
            return texture;
        }

        /// <summary>One frame: what is seen, then the streaming step.</summary>
        public void Frame(Texture seen = default, float pixels = 0)
        {
            if (pixels > 0) Streaming.Report(seen, pixels);
            Streaming.Update(Now++);
        }

        public TextureDesc Describe(Texture texture) => Device.Describe(Textures.Handle(texture.Id));

        public void Dispose()
        {
            TextureStreaming.CopierForTests = null;
            GpuInterop.Detach(Device);
            Assets.Dispose();
        }
    }

    private string Png(string name, int size, byte value = 100)
    {
        var pixels = new byte[size * size * 4];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = i % 4 == 3 ? (byte)255 : (byte)(value + i / 4 % 2 * 50);
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, PngEncoder.Encode(size, size, pixels));
        return path;
    }

    [Fact]
    public void A_png_starts_small_and_gains_and_loses_mips_with_gpu_copies_of_the_rest()
    {
        Png("rock.png", 64);
        using var rig = new Rig(_root);
        var rock = rig.Load("rock.png");
        Assert.Equal(new Vector2(64, 64), rig.Textures.Size(rock));
        Assert.Equal((16, 5), (rig.Describe(rock).Width, rig.Describe(rock).MipLevels)); // 16² + 8² + ... ≤ 2000 bytes

        rig.Frame(rock, 64f);
        rig.Frame(rock, 64f);
        Assert.Equal((64, 7), (rig.Describe(rock).Width, rig.Describe(rock).MipLevels));
        Assert.Contains("mips 0 to 2, 5 levels", rig.Device2.Log);
        Assert.Equal(64 * 64 * 4 + 32 * 32 * 4, rig.Streaming.Stats.BytesUploaded); // only the two new mips
        var read = rig.Streaming.BytesRead;

        rig.Frame(rock, 30f); // wants mip 1: within the hysteresis
        Assert.Equal(0, rig.Streaming.ResidentMip(rock));
        rig.Frame(rock, 2f);
        Assert.Equal(2, rig.Streaming.ResidentMip(rock));
        Assert.Contains("mips 2 to 0, 5 levels", rig.Device2.Log);
        Assert.Equal(read, rig.Streaming.BytesRead); // a demotion reads no file
        Assert.Empty(rig.Device.Validate());
    }

    [Fact]
    public void Uploads_are_split_at_the_frames_cap_and_the_old_texture_stays_until_they_end()
    {
        Png("rock.png", 64);
        using var rig = new Rig(_root);
        rig.Streaming.MaxUploadBytesPerFrame = 6000;
        var rock = rig.Load("rock.png");
        var first = rig.Textures.Handle(rock.Id);
        rig.Frame(rock, 64f); // read
        var frames = 0;
        long last = 0;
        while (rig.Streaming.ResidentMip(rock) != 0)
        {
            Assert.Equal(first, rig.Textures.Handle(rock.Id));
            Assert.True(rig.Device.IsValid(first));
            rig.Frame(rock, 64f);
            var uploaded = rig.Streaming.Stats.BytesUploaded;
            Assert.InRange(uploaded - last, 1, 6000);
            last = uploaded;
            Assert.True(++frames < 10);
        }
        Assert.Equal(4, frames); // 20,480 bytes
        Assert.Equal(0, rig.Streaming.Stats.UploadBytes);
        Assert.False(rig.Device.IsValid(first)); // destroyed through the device, which waits for the frames in flight
        Assert.Empty(rig.Device.Validate());
    }

    [Fact]
    public void New_mips_fade_in_through_the_samplers_min_lod_and_anisotropy_keeps_it()
    {
        Png("rock.png", 64);
        using var rig = new Rig(_root);
        rig.Streaming.FadeSeconds = 1;
        var rock = rig.Load("rock.png");
        rig.Now = 10;
        rig.Frame(rock, 64f);
        rig.Now = 10.1;
        rig.Frame(rock, 64f); // swapped in, showing what the old one did
        float MinLod() => rig.Device.TextureSampler(rig.Textures.Handle(rock.Id)).MinLod;
        Assert.InRange(MinLod(), 1.5f, 2f);
        GpuInterop.Anisotropy = 8;
        rig.Textures.ApplyAnisotropy();
        Assert.Equal(8, rig.Device.TextureSampler(rig.Textures.Handle(rock.Id)).MaxAnisotropy);
        rig.Now = 10.6;
        rig.Frame(rock, 64f);
        Assert.Equal(1f, MinLod(), 0.26f);
        Assert.False(rig.Streaming.Settled);
        rig.Now = 11.2;
        rig.Frame(rock, 64f);
        rig.Frame(rock, 64f);
        Assert.Equal(0f, MinLod());
        Assert.True(rig.Streaming.Settled);

        // A visible demotion fades out before the mips go.
        rig.Frame(rock, 2f);
        Assert.Equal(0, rig.Streaming.ResidentMip(rock));
        rig.Now += 5;
        rig.Frame(rock, 2f);
        Assert.Equal((2, 0f), (rig.Streaming.ResidentMip(rock), MinLod()));
    }

    /// <summary>The disk, holding reads back until the test lets them go.</summary>
    private sealed class GatedFiles : IFileProvider
    {
        public readonly ManualResetEventSlim Gate = new(true);

        public bool Exists(string path) => File.Exists(path);

        public Stream OpenRead(string path)
        {
            Gate.Wait();
            return File.OpenRead(path);
        }

        public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true) => [];
    }

    [Fact]
    public void Unloading_a_texture_while_it_is_read_or_uploaded_drops_the_change()
    {
        Png("rock.png", 64);
        var files = new GatedFiles();
        using var rig = new Rig(_root, files);
        var rock = rig.Load("rock.png");
        rig.Streaming.ReadInline = false;
        files.Gate.Reset();
        rig.Frame(rock, 64f);
        Assert.Equal(1, rig.Streaming.PendingCount);
        rig.Textures.Unload(rock);
        files.Gate.Set();
        rig.Streaming.Synchronous = true; // waits for the read
        rig.Frame();
        rig.Frame();
        Assert.Equal((0, 0, 0L), (rig.Streaming.StreamedCount, rig.Streaming.PendingCount, rig.Streaming.ResidentBytes));

        rig.Streaming.Synchronous = false;
        rig.Streaming.ReadInline = true;
        rig.Streaming.MaxUploadBytesPerFrame = 1000;
        rock = rig.Load("rock.png");
        rig.Frame(rock, 64f);
        rig.Frame(rock, 64f);
        Assert.True(rig.Streaming.Stats.UploadBytes > 0);
        var live = rig.Device.LiveTextures;
        rig.Textures.Unload(rock);
        rig.Frame();
        Assert.Equal(0, rig.Streaming.Stats.UploadBytes);
        Assert.Equal(live - 2, rig.Device.LiveTextures); // the drawn one and the half-uploaded one
        Assert.Empty(rig.Device.Validate());
    }

    [Fact]
    public void A_file_that_changes_while_streaming_keeps_the_old_mips_and_a_reload_starts_over()
    {
        Png("rock.png", 64);
        using var rig = new Rig(_root);
        var rock = rig.Load("rock.png");
        rig.Frame(rock, 2f);
        Png("rock.png", 128);
        rig.Frame(rock, 64f); // reads an image of another size
        rig.Frame(rock, 64f);
        Assert.Equal((2, 0), (rig.Streaming.ResidentMip(rock), rig.Streaming.PendingCount));

        rig.Assets.Reload(rock.Id);
        for (var i = 0; i < 500 && rig.Textures.Size(rock).X != 128; i++)
        {
            Thread.Sleep(1);
            rig.Assets.Update();
        }
        Assert.Equal(128, rig.Textures.Size(rock).X);
        for (var i = 0; i < 3; i++) rig.Frame(rock, 128f); // tracked, read, swapped in
        Assert.Equal((1, 0), (rig.Streaming.StreamedCount, rig.Streaming.ResidentMip(rock)));
        Assert.Equal(128, rig.Describe(rock).Width);
    }

    [Fact]
    public void Model_maps_stream_and_follow_their_model()
    {
        Png("bark.png", 64);
        using var rig = new Rig(_root);
        var model = new ModelAsset { Bounds = new BoundingSphere(default, 1f) };
        var small = GpuInterop.CreateTexture(16, 16, TextureFormat.Rgba8, default, SamplerDesc.TiledTrilinear, 5);
        model.Native.Materials = new MaterialData[1];
        model.Native.Materials[0].Maps[3].Texture = small;
        model.Native.Meshes = [Quad(1f, 2f)];
        model.Native.MeshMaterial = [0];
        model.Native.Streamed.Add(new StreamedMap(0, 3, new ImageSource(Path.Combine(_root, "bark.png"), 0, -1, ".png", ImageChannel.Green), 64, 64, 2));
        GpuInterop.DetailTextures.Add(small);
        rig.Streaming.Loaded(model, "tree.gltf");
        Assert.Equal(2f, model.UvDensity[0], 0.2f);

        // Two repeats a unit of 64 texels at 64 pixels a unit: two texels a pixel, mip 1 (just under: the density is a lower bound).
        for (var i = 0; i < 2; i++)
        {
            rig.Streaming.ReportModel(model, 0, 64f);
            rig.Frame();
        }
        var now = model.Native.Materials[0].Maps[3].Texture;
        Assert.InRange(rig.Device.Describe(now).Width, 32, 64);
        Assert.False(rig.Device.IsValid(small));
        Assert.True(GpuInterop.DetailTextures.Contains(now) && !GpuInterop.DetailTextures.Contains(small)); // anisotropy still finds it

        rig.Streaming.Unloaded(model);
        Assert.Equal(0, rig.Streaming.StreamedCount);
        Assert.True(rig.Device.IsValid(now)); // the model loader destroys it
    }

    [Fact]
    public void Synchronous_streaming_shows_the_same_mips_at_the_same_frame()
    {
        Png("rock.png", 64);
        List<int> Run()
        {
            using var rig = new Rig(_root);
            rig.Streaming.Synchronous = true;
            rig.Streaming.ReadInline = false;
            rig.Streaming.FadeSeconds = 1;
            rig.Streaming.MaxUploadBytesPerFrame = 100;
            var rock = rig.Load("rock.png");
            var tops = new List<int>();
            for (var i = 0; i < 4; i++)
            {
                rig.Frame(rock, 64f);
                tops.Add(rig.Streaming.ResidentMip(rock));
            }
            Assert.Equal(0f, rig.Device.TextureSampler(rig.Textures.Handle(rock.Id)).MinLod);
            return tops;
        }
        var first = Run();
        Assert.Equal([0, 0, 0, 0], first); // read, uploaded and swapped within the frame that asked
        Assert.Equal(first, Run());
    }

    [Fact]
    public void Turning_streaming_off_brings_every_mip_back_and_off_loads_whole()
    {
        Png("rock.png", 64);
        Png("moss.png", 64);
        using var rig = new Rig(_root);
        var rock = rig.Load("rock.png");
        rig.Frame(rock, 2f);
        Assert.Equal(2, rig.Streaming.ResidentMip(rock));
        rig.Streaming.Enabled = false;
        rig.Frame();
        rig.Frame();
        Assert.Equal(64, rig.Describe(rock).Width);
        var moss = rig.Load("moss.png");
        Assert.Equal((64, 7), (rig.Describe(moss).Width, rig.Describe(moss).MipLevels));
        rig.Frame();
        Assert.Equal(rig.Streaming.Stats.FullBytes, rig.Streaming.ResidentBytes);

        rig.Streaming.Enabled = true; // live: the loaded ones shrink
        rig.Frame(moss, 2f);
        Assert.Equal(2, rig.Streaming.ResidentMip(moss));
    }

    [Fact]
    public void Turned_on_live_with_a_tight_budget_what_is_out_of_view_is_claimed_and_gives_way()
    {
        Png("rock.png", 64);
        Png("moss.png", 64);
        using var rig = new Rig(_root);
        rig.Streaming.Enabled = false;
        var rock = rig.Load("rock.png");
        var moss = rig.Load("moss.png");
        rig.Now = 100; // long after they loaded
        rig.Frame();
        rig.Streaming.BudgetBytes = rig.Streaming.Stats.FullBytes / 2 + 2000;
        Assert.False(rig.Streaming.Unclaimed);

        rig.Streaming.Enabled = true;
        for (var i = 0; i < 3; i++)
        {
            rig.Frame(rock, 64f);
            if (rig.Streaming.Unclaimed) rig.Streaming.ReportTexture(moss, 0f); // what the renderers do for what is out of view
        }
        Assert.Equal((0, 2), (rig.Streaming.ResidentMip(rock), rig.Streaming.ResidentMip(moss)));
        Assert.Equal(0f, rig.Streaming.Stats.Bias);
        rig.Streaming.BudgetBytes = null;
        rig.Now = 200;
        for (var i = 0; i < 3; i++) rig.Frame(rock, 64f);
        Assert.Equal(2, rig.Streaming.ResidentMip(moss)); // claimed: room in the budget doesn't bring it back
    }

    [Fact]
    public void New_renderables_open_the_claims_again()
    {
        Png("rock.png", 64);
        using var rig = new Rig(_root);
        rig.Load("rock.png");
        var queue = new RenderQueue3D();
        void Draw(params ulong[] batches)
        {
            queue.Clear();
            foreach (var batch in batches) queue.Add(1, 0, 0, batch, false, default, 1f);
            rig.Streaming.Gathered(queue.Items);
        }
        Assert.True(rig.Streaming.Unclaimed);
        rig.Now = 100;
        rig.Frame();
        Draw(1, 2);
        rig.Now = 200;
        rig.Frame();
        Assert.False(rig.Streaming.Unclaimed);
        Draw(2, 1); // the same ones
        Assert.False(rig.Streaming.Unclaimed);
        Draw(1, 3); // as many, but one is new
        Assert.True(rig.Streaming.Unclaimed);
    }

    [Fact]
    public void A_texture_that_starts_with_one_level_gets_its_trilinear_filter_back()
    {
        File.WriteAllBytes(Path.Combine(_root, "rock.ktx2"), Ktx2Tests.Write(Ktx2Header.VkBc7Unorm, TextureFormat.Bc7, 64, 64, 7));
        using var rig = new Rig(_root);
        rig.Streaming.StartResidentBytes = 16;
        var rock = rig.Load("rock.ktx2");
        MipFilter Mips() => rig.Device.TextureSampler(rig.Textures.Handle(rock.Id)).MipFilter;
        Assert.Equal((1, MipFilter.None), (rig.Describe(rock).MipLevels, Mips()));
        for (var i = 0; i < 2; i++) rig.Frame(rock, 64f);
        Assert.Equal((7, MipFilter.Linear), (rig.Describe(rock).MipLevels, Mips()));
    }

    [Fact]
    public void Only_mipmapped_files_the_filter_allows_stream()
    {
        Png("rock.png", 64);
        Png("icon.png", 64);
        Png("lut.png", 64);
        using var rig = new Rig(_root);
        rig.Streaming.Filter = path => !path.EndsWith("lut.png", StringComparison.Ordinal);
        rig.Textures.DefaultFilter = TextureFilter.Bilinear;
        var icon = rig.Load("icon.png");
        rig.Textures.DefaultFilter = TextureFilter.Trilinear;
        var lut = rig.Load("lut.png");
        rig.Frame();
        Assert.Equal((64, 1), (rig.Describe(icon).Width, rig.Describe(icon).MipLevels));
        Assert.Equal((64, 7), (rig.Describe(lut).Width, rig.Describe(lut).MipLevels));
        Assert.Equal(0, rig.Streaming.StreamedCount);
        rig.Textures.SetFilter(icon, TextureFilter.Trilinear); // gets mips now, so it can stream from here on
        rig.Frame();
        Assert.Equal(1, rig.Streaming.StreamedCount);
    }

    [Fact]
    public void A_steady_frame_allocates_nothing()
    {
        for (var i = 0; i < 8; i++) Png($"rock{i}.png", 64);
        using var rig = new Rig(_root);
        var rocks = Enumerable.Range(0, 8).Select(i => rig.Load($"rock{i}.png")).ToArray();
        void Frame()
        {
            foreach (var rock in rocks) rig.Streaming.Report(rock, 64f);
            rig.Streaming.Update(rig.Now++);
        }
        for (var i = 0; i < 100; i++) Frame();
        Assert.True(rig.Streaming.Settled);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) Frame();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // ---------------------------------------------------------------- settings, mips and densities

    [Fact]
    public void The_player_wins_over_the_game_and_the_game_over_the_tier()
    {
        using var assets = new AssetServer(new AssetConfig { Root = _root });
        var quality = new RenderQuality();
        var streaming = new TextureStreaming(assets, NullLogger.Instance) { Quality = quality };
        Assert.False(streaming.Enabled);
        Assert.All(QualityTiers.Defaults, t => Assert.False(t.TextureStreaming));
        quality.Apply(new QualityTier("Streams") { TextureStreaming = true, TextureBudgetBytes = 100 });
        Assert.Equal((true, 100L), (streaming.Enabled, streaming.EffectiveBudgetBytes));
        streaming.Enabled = false;
        streaming.BudgetBytes = 200;
        Assert.Equal((false, 200L), (streaming.Enabled, streaming.EffectiveBudgetBytes));
        quality.PlayerTextureStreaming = true;
        quality.PlayerTextureBudgetBytes = 300;
        Assert.Equal((true, 300L), (streaming.Enabled, streaming.EffectiveBudgetBytes));
        streaming.ApplySwitch("off, 1, sync");
        Assert.Equal((false, 1L << 20, true), (streaming.Enabled, streaming.EffectiveBudgetBytes, streaming.Synchronous));
    }

    /// <summary>The snippets of the Streaming section in docs/guides/textures-and-import.md.</summary>
    [Fact]
    public void The_guides_settings_compile_and_read_back()
    {
        using var assets = new AssetServer(new AssetConfig { Root = _root });
        var streaming = new TextureStreaming(assets, NullLogger.Instance);
        streaming.Enabled = true;
        streaming.BudgetBytes = 256L << 20;
        streaming.Filter = path => !path.Contains("/data/");
        streaming.Synchronous = true;
        var stats = streaming.Stats;
        Assert.Equal((256L << 20, 0f, 0, true), (stats.BudgetBytes, stats.Bias, stats.Pending, streaming.Settled));

        var player = new GraphicsSettings { TextureStreaming = false, TextureBudgetMegabytes = 128 };
        Assert.Equal((false, 128), (player.Clone().TextureStreaming, player.Clone().TextureBudgetMegabytes));
    }

    [Fact]
    public void The_cpu_mip_chain_averages_and_splits_channels()
    {
        var image = new ImageData(4, 2, TextureFormat.Rgba8, [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 4))]);
        var levels = MipChain.Build(image, 0, 3);
        Assert.Same(image.Pixels, levels[0]);
        Assert.Equal((8, 4), (levels[1].Length, levels[2].Length));
        Assert.Equal((0 + 16 + 64 + 80 + 2) / 4, levels[1][0]);
        Assert.Equal((levels[1][0] + levels[1][4] + 1) / 2, levels[2][0]); // a 2×1 level averages two texels
        Assert.Equal([0, 0, 1, 2, 2], new long[] { 1 << 20, 1364, 340, 100, 84 }.Select(b => MipChain.StartLevel(16, 16, b)));

        var green = MipChain.Extract(new ImageData(1, 1, TextureFormat.Rgba8, [1, 2, 3, 4]), ImageChannel.Green);
        Assert.Equal([2, 2, 2, 255], green.Pixels);
    }

    [Fact]
    public void Uv_density_is_the_coarsest_direction_nearly_everywhere()
    {
        Assert.Equal(2f, UvDensity.Of(Quad(1f, 2f)), 0.2f); // twice across one unit
        Assert.Equal(0.25f, UvDensity.Of(Quad(4f, 1f)), 0.03f); // once across four
        var stretched = Quad(1f, 1f);
        for (var i = 1; i < stretched.TexCoords!.Length; i += 2) stretched.TexCoords[i] *= 8f;
        Assert.Equal(1f, UvDensity.Of(stretched), 0.1f);
        Assert.Equal(0f, UvDensity.Of(new MeshData { VertexCount = 3, TriangleCount = 1, Vertices = new float[9], TexCoords = new float[6] }));
    }

    /// <summary>A quad of <paramref name="size"/> units with UVs 0..<paramref name="repeats"/>.</summary>
    private static MeshData Quad(float size, float repeats) => new()
    {
        VertexCount = 4, TriangleCount = 2, Indices = [0, 1, 2, 0, 2, 3],
        Vertices = [0, 0, 0, size, 0, 0, size, size, 0, 0, size, 0],
        TexCoords = [0, 0, repeats, 0, repeats, repeats, 0, repeats],
    };
}
