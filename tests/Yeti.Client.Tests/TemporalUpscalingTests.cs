using System.Numerics;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Persistence;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// M24 temporal upscaling (TAAU, D-078): the render-scale settings and their defaults (native unless chosen), the
/// render size and the viewport's mapping onto it, the longer jitter sequence, the mip bias, and on a
/// <see cref="RecordingDevice"/> the passes' order and sizes: the scene at the render size, TAA's history and output and
/// everything after them at the output size; GL-like caps (no TAA) render at the output size.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class TemporalUpscalingTests
{
    private const int W = 64, H = 32;

    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private static readonly GpuCaps GlLike = new(8192, 4, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);

    // ------------------------------------------------------------------ settings

    [Fact]
    public void The_render_scale_defaults_to_native_everywhere()
    {
        Assert.Equal(0f, new TemporalAntiAliasing().RenderScale); // follows the quality
        Assert.Equal(0f, new PostProcess().TemporalAntiAliasing.RenderScale);
        Assert.Equal((0.77f, 0.67f, 0.5f, 0.25f),
            (TemporalAntiAliasing.QualityScale, TemporalAntiAliasing.BalancedScale, TemporalAntiAliasing.PerformanceScale, TemporalAntiAliasing.MinRenderScale));
        Assert.Equal(1f, new RenderQuality().RenderScale);
        Assert.Equal(1f, new QualityTier("Custom").RenderScale);
        var quality = new RenderQuality();
        foreach (var tier in QualityTiers.Defaults)
        {
            quality.Apply(tier);
            Assert.Equal(1f, quality.RenderScale);
        }
        Assert.Null(new GraphicsSettings().RenderScale);
    }

    [Fact]
    public void A_tier_writes_its_render_scale_and_the_players_wins_over_it()
    {
        var quality = new RenderQuality();
        var tiers = new QualityTiers([new QualityTier("Fast") { RenderScale = 0.5f }, new QualityTier("Sharp")]);
        tiers.Attach(null!, quality);
        tiers.Set("Fast");
        Assert.Equal(0.5f, quality.RenderScale);
        tiers.Set("Sharp");
        Assert.Equal(1f, quality.RenderScale);
        tiers.RenderScaleOverride = TemporalAntiAliasing.BalancedScale; // GraphicsSettings.RenderScale
        tiers.Set("Fast");
        Assert.Equal(0.67f, quality.RenderScale);
        quality.Reset();
        Assert.Equal(1f, quality.RenderScale);
    }

    [Theory]
    [InlineData(0f, 1f, 1f)] // the camera follows the quality: native
    [InlineData(0f, 0.67f, 0.67f)]
    [InlineData(0.5f, 0.77f, 0.5f)] // the camera's own wins
    [InlineData(1f, 0.5f, 1f)] // a camera can insist on native
    [InlineData(0.1f, 1f, 0.25f)] // clamped to MinRenderScale
    [InlineData(2f, 1f, 1f)] // and to 1 (no supersampling)
    [InlineData(float.NaN, float.NaN, 1f)]
    [InlineData(-1f, 0f, 1f)]
    public void The_render_scale_comes_from_the_camera_else_the_quality_and_is_clamped(float camera, float quality, float expected) =>
        Assert.Equal(expected, TemporalMath.RenderScale(camera, quality));

    [Fact]
    public void The_guide_example_works()
    {
        // docs/guides/rendering-and-shadows.md, "Temporal upscaling".
        var app = new App(new AppConfig { Name = "Upscaled", SaveStorage = new MemorySaveStorage() });
        var tiers = new QualityTiers();
        app.AddPlugin(new GraphicsSettingsPlugin { Tiers = tiers })
            .AddPlugin(new ClientPlugin(new WindowConfig { Width = 320, Height = 180, Backend = new NullBackend() }));
        app.Startup();
        var post = new PostProcess();

        post.TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true, RenderScale = TemporalAntiAliasing.BalancedScale };
        tiers.Tiers[0] = tiers.Tiers[0] with { RenderScale = TemporalAntiAliasing.PerformanceScale };
        var graphics = app.Resources.Get<Settings<GraphicsSettings>>();
        graphics.Value.RenderScale = 0.77f;
        graphics.Save();

        app.Update(1 / 60.0);
        Assert.Equal(0.67f, post.TemporalAntiAliasing.RenderScale);
        Assert.Equal(0.5f, tiers.Tiers[0].RenderScale);
        Assert.Equal(0.77f, app.Resources.Get<RenderQuality>().RenderScale);
        app.Shutdown();
    }

    // ------------------------------------------------------------------ sizes

    [Theory]
    [InlineData(1600, 900, 1f, 1600, 900)]
    [InlineData(1600, 900, 0.77f, 1232, 693)]
    [InlineData(1600, 900, 0.67f, 1072, 603)]
    [InlineData(1920, 1080, 0.5f, 960, 540)]
    [InlineData(1920, 1080, 0.999f, 1918, 1079)]
    [InlineData(1920, 1080, 0.9999f, 1920, 1080)] // rounds back to the output: native
    [InlineData(3, 2, 0.25f, 1, 1)]
    public void The_render_size_scales_each_side(int width, int height, float scale, int expectedWidth, int expectedHeight) =>
        Assert.Equal((expectedWidth, expectedHeight), TemporalMath.RenderSize(width, height, scale));

    [Theory]
    [InlineData(1600, 900, 0.67f)]
    [InlineData(1600, 900, 0.77f)]
    [InlineData(1920, 1080, 0.67f)]
    [InlineData(1280, 720, 0.5f)]
    [InlineData(2560, 1440, 0.77f)]
    public void A_full_viewport_covers_the_whole_render_buffer(int width, int height, float scale)
    {
        var (rw, rh) = TemporalMath.RenderSize(width, height, scale);
        var surface = RenderSurface.Scaled(default, default, rw, rh, width, height);
        var rect = surface.GlRect(0, 0, width, height);
        Assert.Equal((0, 0, rw, rh), (rect.X, rect.Y, rect.Width, rect.Height));
    }

    [Theory]
    [InlineData(8, 1920, 1920, 8)] // native: unchanged
    [InlineData(8, 1478, 1920, 14)] // 0.77
    [InlineData(8, 1286, 1920, 18)] // 0.67
    [InlineData(8, 960, 1920, 32)] // 0.5
    [InlineData(40, 960, 1920, 64)] // capped
    [InlineData(0, 960, 1920, 4)] // at least 1 before scaling
    public void The_jitter_sequence_grows_with_the_square_of_the_upscale_ratio(int samples, int render, int output, int expected) =>
        Assert.Equal(expected, TemporalMath.JitterSamples(samples, render, output));

    // ------------------------------------------------------------------ the post stack

    private static (RecordingDevice Device, PostProcessor Post, MotionVectors Motion, RenderSurface Output) Make(GpuCaps caps)
    {
        var device = new RecordingDevice { Caps = caps };
        GpuInterop.Attach(device);
        var motion = new MotionVectors();
        var post = new PostProcessor(null!, null!, null!, new Batch2D(device)) { Quality = new RenderQuality(), Motion = motion };
        post.Load(NullLogger.Instance);
        var color = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "output"));
        return (device, post, motion, RenderSurface.Target(color, default, W, H, W, H));
    }

    private static void Free(RecordingDevice device, PostProcessor post)
    {
        post.Unload();
        GpuInterop.Detach(device);
        device.Dispose();
    }

    private static CameraView View3D() => new()
    {
        Is3D = true,
        LayerMask = uint.MaxValue,
        ViewportWidth = W,
        ViewportHeight = H,
        FullWindow = true,
        Near = 0.1f,
        Far = 100f,
        Position = new Vector3(0, 1, 5),
        Forward = -Vector3.UnitZ,
        View = Matrix4x4.CreateLookAt(new Vector3(0, 1, 5), new Vector3(0, 1, 4), Vector3.UnitY),
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, W / (float)H, 0.1f, 100f),
    };

    /// <summary>One frame of the camera as the render system runs it; returns its first command and the scene surface it drew on.</summary>
    private static (int Start, RenderSurface Scene) Frame(RecordingDevice device, PostProcessor post, MotionVectors motion, RenderSurface output, PostProcess settings)
    {
        var start = device.Commands.Count;
        var cmd = device.BeginFrame(output.PixelWidth, output.PixelHeight)!;
        post.BeginFrame();
        var view = View3D();
        var wants = post.WantsMotion(settings);
        motion.BeginFrame(wants);
        if (wants) post.PrepareTemporal(settings, view);
        motion.Upload(cmd, device);
        var drawn = view;
        Assert.True(post.Begin(output, new Color(1, 2, 3, 255), settings, ref drawn, out var scene, out _));
        cmd.BeginRenderPass(scene.Pass(clear: true));
        cmd.EndRenderPass();
        post.End(settings, output.WithClear(null), drawn);
        device.EndFrame(cmd);
        return (start, scene);
    }

    private static List<(string Name, int Width, int Height)> Passes(RecordingDevice device, int start) =>
        [.. device.Commands.Skip(start).Where(c => c.Kind == RecordedKind.BeginPass && !c.Pass.Color0.Texture.IsNull)
            .Select(c => device.Describe(c.Pass.Color0.Texture)).Select(d => (d.Name ?? "?", d.Width, d.Height))];

    private static PostProcess Upscaled(float scale) => new()
    {
        TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true, RenderScale = scale },
        Bloom = new Bloom { Enabled = true, Intensity = 0.05f },
        AmbientOcclusion = new AmbientOcclusion { Enabled = true },
    };

    [Fact]
    public void Upscaling_draws_the_scene_small_and_resolves_taa_and_the_rest_at_the_output_size()
    {
        var (device, post, motion, output) = Make(Sdl3Like);
        try
        {
            var (start, scene) = Frame(device, post, motion, output, Upscaled(0.5f));
            Assert.Equal((W / 2, H / 2, W, H), (scene.PixelWidth, scene.PixelHeight, scene.Width, scene.Height)); // logical size kept
            var passes = Passes(device, start);
            Assert.Equal(("post scene", W / 2, H / 2), passes[0]); // the camera, at the render size
            var history = passes.FindIndex(p => p.Name.StartsWith("taa history", StringComparison.Ordinal));
            Assert.True(history > 0);
            Assert.Equal((W, H), (passes[history].Width, passes[history].Height)); // the resolve writes the output-size history
            Assert.Equal(("post scene", W, H), passes[history + 1]); // the sharpening: the output-size set's scene colour
            var ao = passes.FindIndex(p => p.Name == "ssao");
            Assert.InRange(ao, 1, history - 1); // from the render-size depth, before the resolve, which reads it (M24 A6b)
            Assert.Equal((W / 2 / 2, H / 2 / 2), (passes[ao].Width, passes[ao].Height)); // half of the render size
            var bloom = passes.FindIndex(p => p.Name == "bloom");
            Assert.True(bloom > history);
            Assert.Equal((W / 2, H / 2), (passes[bloom].Width, passes[bloom].Height)); // half of the output size
            Assert.Equal("output", passes[^1].Name);
            Assert.DoesNotContain(passes, p => p.Name == "taa output"); // no render-size TAA output while upscaling
            // Textures sample the output size's mips: -1 + log2(0.5).
            Assert.Equal(-2f, GpuInterop.TemporalMipBias, 4);
            Assert.Empty(device.Validate());

            // The next frame blends the history; the same sizes.
            var (next, _) = Frame(device, post, motion, output, Upscaled(0.5f));
            Assert.Equal(passes.Select(p => (p.Width, p.Height)), Passes(device, next).Select(p => (p.Width, p.Height)));
            Assert.Empty(device.Validate());
        }
        finally
        {
            Free(device, post);
        }
    }

    [Fact]
    public void A_scaled_size_a_rounding_error_below_a_whole_pixel_is_that_pixel()
    {
        Assert.Equal(603, RenderSurface.WholePixels(602.99997f));
        Assert.Equal(602, RenderSurface.WholePixels(602.9f));
        Assert.Equal(new RectI(10, 0, 1072, 603), RenderSurface.WholePixels(new Rect(9.99999f, 0f, 1072f, 602.99997f)));
        Assert.Equal(new RectI(0, 0, 1, 1), RenderSurface.WholePixels(new Rect(0f, 0f, 0.2f, 0f)));
    }

    [Fact]
    public void At_scale_one_the_stack_is_plain_taa()
    {
        var (device, post, motion, output) = Make(Sdl3Like);
        try
        {
            var (start, scene) = Frame(device, post, motion, output, Upscaled(1f));
            Assert.Equal((W, H), (scene.PixelWidth, scene.PixelHeight));
            var passes = Passes(device, start);
            Assert.All(passes.Where(p => p.Name is "post scene" or "taa output" || p.Name.StartsWith("taa history", StringComparison.Ordinal)),
                p => Assert.Equal((W, H), (p.Width, p.Height)));
            Assert.Contains(passes, p => p.Name == "taa output");
            Assert.Equal(-1f, GpuInterop.TemporalMipBias, 4);
            Assert.Empty(device.Validate());
        }
        finally
        {
            Free(device, post);
        }
    }

    [Fact]
    public void Without_taa_a_render_scale_draws_at_the_output_size()
    {
        // GL-like caps: no TAA, so the scale is ignored (no plain bilinear upscale either).
        var (device, post, motion, output) = Make(GlLike);
        try
        {
            var (_, scene) = Frame(device, post, motion, output, Upscaled(0.5f));
            Assert.Equal((W, H), (scene.PixelWidth, scene.PixelHeight));
        }
        finally
        {
            Free(device, post);
        }
        // SDL3-like caps with TAA off: likewise.
        (device, post, motion, output) = Make(Sdl3Like);
        try
        {
            var settings = Upscaled(0.5f);
            settings.TemporalAntiAliasing.Enabled = false;
            var (_, scene) = Frame(device, post, motion, output, settings);
            Assert.Equal((W, H), (scene.PixelWidth, scene.PixelHeight));
        }
        finally
        {
            Free(device, post);
        }
    }

    [Fact]
    public void The_resolve_shader_compiles_with_its_upscaling_inputs()
    {
        var device = new RecordingDevice { Caps = Sdl3Like };
        GpuInterop.Attach(device);
        try
        {
            var program = GpuProgram.Compile(LitShader.ReadResource("post.vert"), LitShader.ReadResource("taa_resolve.frag"), "", "taa_resolve.frag", out var log);
            Assert.True(program != null, log);
            foreach (var name in (string[])["outRect", "outTexel", "upscale", "texel", "viewRect", "jitter"]) Assert.True(program!.Find(name) >= 0, name);
            program!.Release();
        }
        finally
        {
            GpuInterop.Detach(device);
            device.Dispose();
        }
    }
}
