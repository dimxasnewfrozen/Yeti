using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Backend;
using Yeti.Diagnostics;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S8/S9 (D-073): post-processing, render-target clears, screenshots and GPU timers on the device, checked on the
/// <see cref="RecordingDevice"/>. The post chain must be a sequence of explicit render passes in which nothing is
/// uploaded, every texture sampled was written earlier in the frame (or uploaded at load time), and no target is
/// sampled while attached; the first pass on a target clears it by its load operation.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class PostChainDeviceTests
{
    private const int W = 64, H = 32;

    private static CameraView View3D() => new()
    {
        Is3D = true,
        LayerMask = uint.MaxValue,
        ViewportWidth = W,
        ViewportHeight = H,
        FullWindow = true,
        View = Matrix4x4.CreateLookAt(new Vector3(0, 2, 5), Vector3.Zero, Vector3.UnitY),
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, W / (float)H, 0.1f, 100f),
    };

    /// <summary>Runs one camera's post chain (scene buffer, then the passes) into an off-screen output on a recording device.</summary>
    private static (RecordingDevice Device, GpuTexture Output, int FrameStart) RunChain(PostProcess settings, Color? outputClear)
    {
        var device = new RecordingDevice();
        GpuInterop.Attach(device);
        var batch = new Batch2D(device);
        var post = new PostProcessor(null!, null!, null!, batch);
        post.Load(NullLogger.Instance);
        var outputColor = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "output"));
        var outputDepth = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "output depth"));
        var output = RenderSurface.Target(outputColor, outputDepth, W, H, W, H);

        var frameStart = device.Commands.Count;
        var cmd = device.BeginFrame(W, H)!;
        post.BeginFrame();
        Assert.True(post.Begin(output, new Color(1, 2, 3, 255), out var scene));
        // The camera's drawing: its first pass clears the scene buffer (the surface's load operation).
        var pass = scene.Pass(clear: true);
        Assert.Equal(LoadOp.Clear, pass.Color0.Load);
        Assert.Equal(new Color(1, 2, 3, 255), pass.Color0.ClearColor);
        Assert.Equal(LoadOp.Clear, pass.Depth.Load);
        cmd.BeginRenderPass(pass);
        cmd.EndRenderPass();
        post.End(settings, output.WithClear(outputClear), View3D());
        device.EndFrame(cmd);
        return (device, outputColor, frameStart); // not unloaded: Validate checks the pipelines are live
    }

#pragma warning disable CS0618 // testing the deprecated field
    private static PostProcess Everything() => new()
    {
        Ssao = new Ssao { Enabled = true },
        Bloom = new Bloom { Enabled = true },
        ToneMapping = new ToneMapping { Mode = ToneMapper.Aces },
        ColorGrading = new ColorGrading { Enabled = true, Vignette = 0.3f },
    };
#pragma warning restore CS0618

    [Fact]
    public void The_post_chain_is_explicit_passes_with_no_uploads_inside_and_nothing_sampled_before_it_is_written()
    {
        var (device, output, start) = RunChain(Everything(), outputClear: null);
        try
        {
            Assert.Empty(device.Validate()); // no upload in a pass, no target sampled while attached, legal handles

            // Textures with contents: load-time uploads before the frame, then what each pass with a draw rendered.
            var written = new HashSet<uint>();
            for (var i = 0; i < start; i++)
                if (device.Commands[i].Kind is RecordedKind.UploadTexture) written.Add(device.Commands[i].Handle);
            RenderPassDesc? pass = null;
            var passes = 0;
            var attachments = new HashSet<uint>();
            foreach (var c in device.Commands.Skip(start))
            {
                switch (c.Kind)
                {
                    case RecordedKind.UpdateTexture or RecordedKind.UpdateBuffer or RecordedKind.GenerateMipmaps or RecordedKind.CopyTexture:
                        Assert.Null(pass); // uploads only outside passes
                        break;
                    case RecordedKind.BeginPass:
                        pass = c.Pass;
                        passes++;
                        attachments.Clear();
                        if (c.Pass.ColorCount > 0 && !c.Pass.Color0.Texture.IsNull) attachments.Add(c.Pass.Color0.Texture.Value);
                        if (!c.Pass.Depth.Texture.IsNull) attachments.Add(c.Pass.Depth.Texture.Value);
                        if (c.Pass.Color0.Load == LoadOp.Clear || c.Pass.Depth.Load == LoadOp.Clear) written.UnionWith(attachments);
                        break;
                    case RecordedKind.BindTextures:
                        foreach (var t in c.Textures)
                        {
                            if (t.Texture.IsNull || t.Texture == device.White) continue;
                            Assert.DoesNotContain(t.Texture.Value, attachments); // not sampled while attached
                            Assert.Contains(t.Texture.Value, written); // written before it is read
                        }
                        break;
                    case RecordedKind.Draw or RecordedKind.DrawIndexed:
                        written.UnionWith(attachments);
                        break;
                    case RecordedKind.EndPass:
                        pass = null;
                        break;
                }
            }
            Assert.Null(pass);
            // Scene clear + SSAO (occlusion, blur both ways) + bloom (3 down, 2 up at 64x32: mips while both sides are 4 px
            // or more) + composite.
            Assert.Equal(1 + 3 + 3 + 2 + 1, passes);
            Assert.Contains(output.Value, written);
        }
        finally
        {
            GpuInterop.Detach(device);
            device.Dispose();
        }
    }

    [Fact]
    public void The_composite_clears_a_target_on_its_first_use_and_loads_it_otherwise()
    {
        foreach (var clear in new Color?[] { new Color(9, 8, 7, 255), null })
        {
            var (device, output, start) = RunChain(new PostProcess { ColorGrading = new ColorGrading { Enabled = true } }, clear);
            try
            {
                Assert.Empty(device.Validate());
                var last = device.Commands.Skip(start).Last(c => c.Kind == RecordedKind.BeginPass).Pass;
                Assert.Equal(output, last.Color0.Texture);
                Assert.Equal(clear.HasValue ? LoadOp.Clear : LoadOp.Load, last.Color0.Load);
                if (clear is { } c) Assert.Equal(c, last.Color0.ClearColor);
                // Scene clear + composite only: grading needs no other pass.
                Assert.Equal(2, device.Commands.Skip(start).Count(c => c.Kind == RecordedKind.BeginPass));
            }
            finally
            {
                GpuInterop.Detach(device);
                device.Dispose();
            }
        }
    }

    [Fact]
    public void A_2D_section_on_a_surface_with_a_clear_clears_once_even_when_it_draws_nothing()
    {
        using var device = new RecordingDevice();
        var color = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var depth = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget));
        var surface = RenderSurface.Target(color, depth, W, H, W, H).WithClear(new Color(4, 5, 6, 255));
        var batch = new Batch2D(device);
        var cmd = device.BeginFrame(W, H)!;
        var target = new Batch2DTarget(surface.Pass(clear: true), new RectI(0, 0, W, H), RlMatrix.Identity, RlMatrix.Identity, CullMode.None, DepthState.None);
        batch.Begin(target);
        batch.End(); // nothing drawn: the pass still opens to clear
        batch.Begin(target with { Pass = surface.Pass(clear: true) });
        Shapes2D.Rectangle(batch, 0, 0, 4, 4, Color.White);
        batch.Flush();
        Shapes2D.Rectangle(batch, 4, 4, 4, 4, Color.White);
        batch.End(); // one pass for both flushes, cleared once
        device.EndFrame(cmd);

        Assert.Empty(device.Validate());
        var passes = device.Commands.Where(c => c.Kind == RecordedKind.BeginPass).Select(c => c.Pass).ToList();
        Assert.Equal(2, passes.Count);
        Assert.All(passes, p => Assert.Equal(LoadOp.Clear, p.Color0.Load));
        Assert.Equal(new Color(4, 5, 6, 255), passes[0].Color0.ClearColor);
        Assert.Equal(LoadOp.Load, surface.WithClear(null).Pass(clear: true).Color0.Load);
    }

    // ------------------------------------------------------------------ screenshots (Readback)

    [Fact]
    public void A_screenshot_reads_the_window_back_and_saves_an_opaque_png()
    {
        using var test = TestApp.Create();
        using var device = new RecordingDevice();
        var path = Path.Combine(Path.GetTempPath(), "yeti-s8-" + Guid.NewGuid().ToString("N"), "shot.png");
        try
        {
            var cmd = device.BeginFrame(5, 3)!;
            cmd.Readback(default, image => ClientRunner.SaveScreenshot(test.App, path, image));
            Assert.False(File.Exists(path)); // asynchronous: delivered at the end of the frame
            device.EndFrame(cmd);
            Assert.Contains(device.Commands, c => c.Kind == RecordedKind.Readback && c.Handle == 0);
            Assert.Empty(device.Validate());

            var (width, height, pixels) = DecodePng(File.ReadAllBytes(path));
            Assert.Equal((5, 3), (width, height));
            for (var i = 0; i < pixels.Length; i += 4)
            {
                Assert.Equal(0, pixels[i]); // the recording device reads back zeros
                Assert.Equal(255, pixels[i + 3]); // alpha forced opaque, as raylib's LoadImageFromScreen did
            }
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void The_png_encoder_round_trips_rgba_pixels()
    {
        var pixels = new byte[3 * 2 * 4];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 11);
        var (width, height, decoded) = DecodePng(PngEncoder.Encode(3, 2, pixels));
        Assert.Equal((3, 2), (width, height));
        Assert.Equal(pixels, decoded);
    }

    /// <summary>Decodes what <see cref="PngEncoder"/> writes (8-bit RGBA, filter 0), checking chunk CRCs are present.</summary>
    private static (int Width, int Height, byte[] Pixels) DecodePng(byte[] file)
    {
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, file[..8]);
        int width = 0, height = 0;
        using var idat = new MemoryStream();
        for (var at = 8; at < file.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
            var type = System.Text.Encoding.ASCII.GetString(file, at + 4, 4);
            var data = file.AsSpan(at + 8, length);
            if (type == "IHDR")
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                Assert.Equal(8, data[8]);
                Assert.Equal(6, data[9]);
            }
            else if (type == "IDAT") idat.Write(data);
            at += 12 + length;
        }
        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        var bytes = raw.ToArray();
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(0, bytes[y * (width * 4 + 1)]);
            Array.Copy(bytes, y * (width * 4 + 1) + 1, pixels, y * width * 4, width * 4);
        }
        return (width, height, pixels);
    }

    // ------------------------------------------------------------------ GPU timers (Timestamp, S9)

    [Fact]
    public void Pass_timings_go_through_device_timestamps_and_are_reported_once_per_completed_frame()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var frames = new FrameProfiler { Enabled = true, GpuTimings = true };
            var timings = new RenderProfiler(frames);
            Assert.True(timings.GpuAvailable);

            frames.FrameBoundary();
            var cmd = device.BeginFrame(8, 8)!;
            timings.BeginFrame();
            timings.Begin(RenderPassTiming.Shadows);
            cmd.PushDebugGroup("work"); // the recording device's timestamps count commands: 2 between the marks
            cmd.PopDebugGroup();
            timings.End(RenderPassTiming.Shadows);
            timings.Begin(RenderPassTiming.Post);
            timings.End(RenderPassTiming.Post);
            timings.EndFrame();
            device.EndFrame(cmd);

            var stamps = device.Commands.Where(c => c.Kind == RecordedKind.Timestamp).Select(c => c.Offset).ToArray();
            Assert.Equal(new[]
            {
                RenderProfiler.Query(RenderPassTiming.Shadows, true), RenderProfiler.Query(RenderPassTiming.Shadows, false),
                RenderProfiler.Query(RenderPassTiming.Post, true), RenderProfiler.Query(RenderPassTiming.Post, false),
            }, stamps);

            // The next frame reads the completed timestamps: GPU.Shadows = 3 command ticks (ns), reported once.
            frames.FrameBoundary();
            var next = device.BeginFrame(8, 8)!;
            timings.BeginFrame();
            timings.Collect(device.CompletedTimestamps); // the same frame again: ignored
            timings.EndFrame();
            device.EndFrame(next);
            frames.FrameBoundary();

            var shadows = Marker(frames, "GPU.Shadows");
            Assert.Equal(3 / 1_000_000.0, frames.GetStats(shadows).Last, 12);
            Assert.Equal(0.0, frames.GetStats(Marker(frames, "GPU.Scene")).Last);
            Assert.True(Marker(frames, "Render.Shadows") >= 0);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void Without_timestamp_queries_only_cpu_times_are_taken()
    {
        using var device = new RecordingDevice { Caps = new GpuCaps(4096, 1, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 1, DebugGroups: false) };
        GpuInterop.Attach(device);
        try
        {
            var frames = new FrameProfiler { Enabled = true };
            var timings = new RenderProfiler(frames);
            Assert.False(timings.GpuAvailable);
            frames.FrameBoundary();
            var cmd = device.BeginFrame(8, 8)!;
            timings.BeginFrame();
            timings.Begin(RenderPassTiming.Scene);
            timings.End(RenderPassTiming.Scene);
            timings.EndFrame();
            device.EndFrame(cmd);
            Assert.DoesNotContain(device.Commands, c => c.Kind == RecordedKind.Timestamp);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    private static int Marker(FrameProfiler profiler, string name)
    {
        for (var i = 0; i < profiler.MarkerCount; i++)
            if (profiler.GetName(i) == name) return i;
        return -1;
    }
}
