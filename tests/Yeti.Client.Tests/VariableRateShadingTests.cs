using System.Numerics;
using Yeti.Backend;
using Yeti.Client.Tests.Graph;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M23b B4 (D-077): variable-rate shading. The settings and their ranges, the A/B switch, the quality tiers' Auto, the
/// one-line fallback; the rate image's heuristics (ShadingRateMath, which vrs_rate.comp mirrors); the game's tile hook; and
/// on a recording full-tier device with VRS: the rate pass before the camera (its image a storage write, its inputs
/// sampled reads), the camera's sections attaching the image, the sky and particles at their own rates, the 3D debug
/// draws at full rate, and nothing at all without VRS.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class VariableRateShadingTests
{
    [Fact]
    public void The_settings_default_to_off_and_check_their_ranges()
    {
        var s = new VariableRateShading();
        Assert.Equal(VariableRateShadingMode.Off, s.Mode);
        Assert.Equal(0.5f, s.Aggressiveness);
        Assert.Equal(ShadingRateLevel.Rate2x2, s.MaxRate);
        Assert.True(s.Contrast && s.Motion && s.Fog);
        Assert.False(s.ScreenEdges);
        Assert.Equal(0.7f, s.EdgeStart);
        Assert.Equal(ShadingRateLevel.Rate2x2, s.SkyRate);
        Assert.Equal(ShadingRateLevel.Rate2x2, s.ParticleRate);
        Assert.Null(s.Source);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Aggressiveness = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Aggressiveness = 1.5f);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Aggressiveness = float.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.EdgeStart = 2f);
        s.Aggressiveness = 1f;
        s.EdgeStart = 0f;
        Assert.Equal((1f, 0f), (s.Aggressiveness, s.EdgeStart));
    }

    [Theory]
    [InlineData("1", VariableRateShadingMode.On)]
    [InlineData("0", VariableRateShadingMode.Off)]
    [InlineData(null, VariableRateShadingMode.Auto)]
    [InlineData("yes", VariableRateShadingMode.Auto)]
    public void The_ab_switch_sets_the_mode(string? value, VariableRateShadingMode expected)
    {
        var s = new VariableRateShading { Mode = VariableRateShadingMode.Auto };
        s.ApplySwitch(value);
        Assert.Equal(expected, s.Mode);
    }

    [Fact]
    public void Auto_runs_at_low_and_medium_and_on_runs_wherever_the_device_can_with_one_line_elsewhere()
    {
        var tiers = QualityTiers.Defaults.ToDictionary(t => t.Name, t => t.VariableRateShading);
        Assert.Equal([true, true, false, false], [tiers["Low"], tiers["Medium"], tiers["High"], tiers["Ultra"]]);
        var quality = new RenderQuality();
        Assert.True(quality.VariableRateShading);
        quality.Apply(QualityTiers.Defaults.Single(t => t.Name == "Ultra"));
        Assert.False(quality.VariableRateShading);
        quality.Reset();
        Assert.True(quality.VariableRateShading);

        var warned = false;
        var lines = new List<string>();
        Assert.False(ShadingRateImages.Decide(VariableRateShadingMode.Off, true, true, ref warned, lines.Add, "no"));
        Assert.False(ShadingRateImages.Decide(VariableRateShadingMode.Auto, false, true, ref warned, lines.Add, "no"));
        Assert.True(ShadingRateImages.Decide(VariableRateShadingMode.Auto, true, true, ref warned, lines.Add, "no"));
        Assert.True(ShadingRateImages.Decide(VariableRateShadingMode.On, false, true, ref warned, lines.Add, "no"));
        Assert.False(ShadingRateImages.Decide(VariableRateShadingMode.On, false, false, ref warned, lines.Add, "no"));
        Assert.False(ShadingRateImages.Decide(VariableRateShadingMode.On, false, false, ref warned, lines.Add, "no"));
        Assert.Equal(["no"], lines); // once
        Assert.False(ShadingRateImages.Decide(VariableRateShadingMode.Auto, false, false, ref warned, null, "")); // not wanted: no line either
    }

    [Fact]
    public void Only_the_native_full_tier_with_vrs_supports_it()
    {
        var v1 = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps };
        Assert.False(ShadingRateImages.DeviceSupports(v1)); // the portable tier
        Assert.False(ShadingRateImages.Supports(GraphTestKit.Full));
        Assert.True(ShadingRateImages.Supports(GraphTestKit.FullVrs));
        Assert.False(ShadingRateImages.Supports(GraphTestKit.FullVrs with { ShadingRateTexelSize = 4 }));
        Assert.False(ShadingRateImages.Supports(GraphTestKit.FullVrs with { Tier = GpuTier.Portable }));
        Assert.False(ShadingRateImages.DeviceSupports(null));
    }

    // ------------------------------------------------------------------ the heuristics

    [Fact]
    public void Aggressiveness_scales_the_thresholds()
    {
        Assert.Equal(0.002f, ShadingRateMath.ContrastThreshold(0f), 5);
        Assert.Equal(0.02f, ShadingRateMath.ContrastThreshold(1f), 5);
        Assert.Equal(24f, ShadingRateMath.MotionPixels(0f));
        Assert.Equal(6f, ShadingRateMath.MotionPixels(1f));
        Assert.Equal(0.15f, ShadingRateMath.FogTransmittance(0f), 5);
        Assert.Equal(0.45f, ShadingRateMath.FogTransmittance(1f), 5);
        Assert.Equal(ShadingRateMath.ContrastThreshold(1f), ShadingRateMath.ContrastThreshold(7f)); // clamped
    }

    [Fact]
    public void Contrast_coarsens_flat_tiles_and_keeps_detailed_ones_relative_to_their_brightness()
    {
        const float t = 0.011f; // the default threshold
        Assert.Equal(2, ShadingRateMath.ContrastLevel(0f, 0.5f, t, 1f)); // flat
        Assert.Equal(0, ShadingRateMath.ContrastLevel(0.05f, 0.5f, t, 1f)); // grass-like steps
        // Half rate passes, quarter doesn't: 0.5 g < t (l + 0.05) <= 1.065 g.
        var g = 0.009f;
        Assert.Equal(1, ShadingRateMath.ContrastLevel(g, 0.5f, t, 1f));
        // The same steps on a dark tile are more visible (Weber): full rate.
        Assert.Equal(0, ShadingRateMath.ContrastLevel(g, 0.05f, t, 1f));
        // Motion relaxes the test.
        Assert.Equal(2, ShadingRateMath.ContrastLevel(g, 0.5f, t, ShadingRateMath.MotionScale(48f, 12f)));
        Assert.Equal(1f, ShadingRateMath.MotionScale(-3f, 12f));
        Assert.Equal(0, ShadingRateMath.ContrastLevel(float.NaN, 0.5f, t, 1f));
        // One sharp edge in a smooth tile keeps it fine.
        Assert.Equal(0, ShadingRateMath.ContrastLevel(ShadingRateMath.TileGradient(0.002f, 0.2f), 0.5f, t, 1f));
        Assert.Equal(0.002f, ShadingRateMath.TileGradient(0.002f, 0.004f));
    }

    [Fact]
    public void Motion_fog_and_edges_have_their_levels()
    {
        Assert.Equal([0, 1, 1, 2], new[] { 5f, 12f, 47f, 48f }.Select(s => ShadingRateMath.MotionLevel(s, 12f)));
        Assert.Equal([0, 1, 2], new[] { 0.9f, 0.2f, 0.1f }.Select(tr => ShadingRateMath.FogLevel(tr, 0.3f)));
        Assert.Equal(0, ShadingRateMath.FogLevel(0.05f, 0.3f, sharpEdge: true)); // an edge shows through the fog
        Assert.True(ShadingRateMath.SharpEdge(0.3f, 0.5f, 0.011f));
        Assert.False(ShadingRateMath.SharpEdge(0.01f, 0.5f, 0.011f));
        Assert.Equal(0, ShadingRateMath.EdgeLevel(0.5f, 0.5f, 0.7f)); // the centre
        Assert.Equal(2, ShadingRateMath.EdgeLevel(0f, 0f, 0.7f)); // a corner
        Assert.Equal(0, ShadingRateMath.EdgeLevel(0.5f, 0f, 0.75f)); // mid-edge: 0.707 of the way to a corner
        Assert.Equal(1, ShadingRateMath.EdgeLevel(0.5f, 0f, 0.6f));
    }

    [Fact]
    public void Levels_combine_per_axis_with_the_bias_the_maximum_and_no_4x1()
    {
        Assert.Equal(ShadingRate.Rate1x1, ShadingRateMath.Combine(0, 0, 0, 2));
        Assert.Equal(ShadingRate.Rate2x1, ShadingRateMath.Combine(1, 0, 0, 2));
        Assert.Equal(ShadingRate.Rate2x1, ShadingRateMath.Combine(2, 0, 0, 2)); // 4x1 becomes 2x1 (the finer)
        Assert.Equal(ShadingRate.Rate4x2, ShadingRateMath.Combine(2, 1, 0, 2));
        Assert.Equal(ShadingRate.Rate2x2, ShadingRateMath.Combine(2, 2, 0, 1)); // MaxRate 2x2
        Assert.Equal(ShadingRate.Rate4x4, ShadingRateMath.Combine(0, 0, 2, 2)); // the game's bias
        Assert.Equal(ShadingRate.Rate1x1, ShadingRateMath.Combine(2, 2, -2, 2));
        Assert.Equal(ShadingRate.Rate1x1, ShadingRateMath.Combine(1, 1, 0, 0)); // MaxRate 1x1: nothing coarse
        Assert.Equal([0, 1, 2], new[] { ShadingRateLevel.Rate1x1, ShadingRateLevel.Rate2x2, ShadingRateLevel.Rate4x4 }.Select(ShadingRateMath.LevelOf));
        Assert.Equal(ShadingRate.Rate4x4, VariableRateShading.RateOf(ShadingRateLevel.Rate4x4));
    }

    [Fact]
    public void Luma_is_perceptual_and_tone_maps_hdr()
    {
        Assert.Equal(1f, ShadingRateMath.Luma(1f, 1f, 1f, hdr: false), 4);
        Assert.Equal(MathF.Pow(0.5f, 1f / 2.2f), ShadingRateMath.Luma(1f, 1f, 1f, hdr: true), 4);
        Assert.True(ShadingRateMath.Luma(100f, 100f, 100f, hdr: true) < 1f);
        Assert.Equal(0f, ShadingRateMath.Luma(-1f, 0f, 0f, hdr: true));
    }

    [Fact]
    public void Debug_colours_tell_rates_apart_and_leave_full_rate_clear()
    {
        Assert.Equal(0, ShadingRateMath.DebugColor(ShadingRate.Rate1x1).A);
        var colours = new[] { ShadingRate.Rate2x1, ShadingRate.Rate2x2, ShadingRate.Rate4x2, ShadingRate.Rate4x4 }.Select(ShadingRateMath.DebugColor).ToHashSet();
        Assert.Equal(4, colours.Count);
    }

    // ------------------------------------------------------------------ the game's hook

    [Fact]
    public void Tiles_take_biases_by_tile_and_by_pixel_rectangle_clamped()
    {
        var bias = new sbyte[4 * 3];
        var tiles = new ShadingRateTiles(bias, 4, 3, 16, default, 0, 0, 64, 48);
        tiles[1, 2] = 5;
        Assert.Equal(2, tiles[1, 2]);
        tiles.SetPixels(30, 0, 20, 10, -1); // columns 1..3 of row 0
        Assert.Equal(new sbyte[] { 0, -1, -1, -1 }, bias[..4]);
        tiles.SetPixels(-100, -100, 10, 10, 1); // off the grid: nothing
        Assert.Equal(0, tiles[0, 0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => { var t = new ShadingRateTiles(bias, 4, 3, 16, default, 0, 0, 64, 48); t[4, 0] = 1; });
        tiles.Fill(-7);
        Assert.All(bias, b => Assert.Equal(-2, b));
        Assert.Equal((4, 3, 16, 64, 48), (tiles.Columns, tiles.Rows, tiles.TileSize, tiles.ViewportWidth, tiles.ViewportHeight));
    }

    private sealed class Corner : ShadingRateSource
    {
        public int Calls;

        public override void Write(ShadingRateTiles tiles)
        {
            Calls++;
            tiles[0, 0] = 2;
        }
    }

    private sealed class ScopeVignette : ShadingRateSource
    {
        public bool Aiming;

        public override void Write(ShadingRateTiles tiles)
        {
            if (!Aiming) return;
            tiles.Fill(1); // everything outside the scope one step coarser...
            var r = tiles.ViewportHeight / 3;
            tiles.SetPixels(tiles.ViewportX + tiles.ViewportWidth / 2 - r, tiles.ViewportY + tiles.ViewportHeight / 2 - r, 2 * r, 2 * r, -2); // ...the scope at full rate
        }
    }

    [Fact]
    public void The_rendering_guides_vrs_examples_run()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        // rendering-and-shadows.md: variable-rate shading.
        app.Resources.Insert(new VariableRateShading
        {
            Mode = VariableRateShadingMode.On, // Auto: only at the Low and Medium tiers
            Aggressiveness = 0.5f,             // 0..1: how readily tiles go coarse
            MaxRate = ShadingRateLevel.Rate2x2, // 4×4 shows blocks on edges
            ScreenEdges = true,                 // a vignette from EdgeStart outwards (off by default)
        });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 320, Height = 180, Backend = new NullBackend() }));
        var vrs = app.Resources.Get<VariableRateShading>();
        Assert.False(vrs.Supported); // the null backend
        Assert.Equal(VariableRateShadingMode.On, vrs.Mode);
        var scope = new ScopeVignette { Aiming = true };
        vrs.Source = scope;
        var bias = new sbyte[10 * 6];
        scope.Write(new ShadingRateTiles(bias, 10, 6, 16, default, 0, 0, 160, 96));
        Assert.Equal(1, bias[0]);
        Assert.Equal(-2, bias[3 * 10 + 5]); // the centre
    }

    // ------------------------------------------------------------------ recording

    [Fact]
    public void A_camera_builds_its_rate_image_first_then_draws_with_it_the_sky_and_particles_at_their_rates()
    {
        var device = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps, Conventions = GpuConventions.Native };
        var v2 = new RecordingDevice2(device) { Caps2 = GraphTestKit.FullVrs };
        var color = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var depth = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene depth"));
        var velocity = device.CreateTexture(new TextureDesc(320, 240, TextureFormat.Rg16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "velocity"));
        var corner = new Corner();
        var settings = new VariableRateShading { Mode = VariableRateShadingMode.On, Source = corner };
        var images = new ShadingRateImages(settings) { DebugView = true };
        var recorder = new FrameRecorder(v2);
        var draws = new MeshDraw();
        var target = new RectI(0, 0, 320, 240);
        var view = ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(3, 4, 9), Vector3.Zero, Vector3.UnitY),
            Matrix4x4.CreatePerspectiveFieldOfView(1f, 4f / 3f, 0.1f, 500f), offscreen: true, device.Conventions, target, null);
        var camera = new CameraView { ViewportWidth = 320, ViewportHeight = 240 };
        var inputs = new ShadingRateImages.Inputs(color, velocity, depth, default, default);
        GpuInterop.Recorder = recorder;
        try
        {
            for (var frame = 0; frame < 2; frame++)
            {
                var f = device.BeginFrame(320, 240)!;
                recorder.Begin(f);
                images.BeginForTests(v2, frame);
                var rates = images.Build(recorder, camera, 320, 240, target, inputs, Matrix4x4.Identity);
                Assert.False(rates.IsNull);
                Assert.Equal((20, 15), (device.Describe(rates).Width, device.Describe(rates).Height)); // 16-pixel tiles
                Assert.Equal(TextureFormat.R8Uint, device.Describe(rates).Format);
                draws.SetNextCameraShadingRate(rates, true);
                Assert.True(draws.BeginCamera(device, color, depth, target, view, fullTarget: true, clearColor: null, targetClear: new Color(0, 0, 0, 255)));
                Assert.True(draws.VariableRate);
                draws.SetDrawShadingRate(ShadingRate.Rate2x2); // the sky
                draws.ResetDrawShadingRate();
                draws.EndSection();
                draws.EnsureSection(); // a later section of the same camera attaches it again
                draws.SetDrawShadingRate(ShadingRate.Rate1x1, ShadingRateCombiner.Keep); // 3D debug and text
                draws.EndCamera();
                Assert.False(draws.VariableRate);
                recorder.Execute();
                device.EndFrame(f);
                Assert.True(recorder.LastFrameUsedGraph, string.Join("; ", recorder.Graph.Errors));

                var graph = recorder.Graph;
                var described = Enumerable.Range(0, graph.PassCount).Select(graph.DescribePass).ToList();
                var pass = Assert.Single(described, d => d.StartsWith("Compute " + ShadingRateImages.PassName, StringComparison.Ordinal));
                Assert.Equal(2, pass.Split("StorageWrite:").Length - 1); // the rate image and the debug view
                // Last frame's colour and motion vectors are read only once the camera drew them (the second frame).
                Assert.Equal(frame == 1, pass.Contains("Sampled:", StringComparison.Ordinal));
                var cameras = described.Where(d => d.StartsWith("Render camera", StringComparison.Ordinal)).ToList();
                Assert.Equal(2, cameras.Count);
                Assert.All(cameras, c => Assert.Contains("ShadingRateAttachment:", c, StringComparison.Ordinal));
                Assert.True(described.IndexOf(pass) < described.IndexOf(cameras[0]));
                Assert.Contains(graph.AllBarriers.ToArray(), b => b.To == GraphLayout.ShadingRateAttachment && (b.SrcAccess & GraphAccess.ShaderStorageWrite) != 0);
            }
            Assert.Equal(2, corner.Calls);
            Assert.Contains("shading rate 2x2 Max", v2.Log);
            Assert.Contains("shading rate 1x1 Keep", v2.Log);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
    }

    [Fact]
    public void Without_vrs_a_camera_records_no_rates_and_no_image()
    {
        var device = new RecordingDevice { Caps = GraphTestKit.Sdl3Caps, Conventions = GpuConventions.Native };
        var v2 = new RecordingDevice2(device) { Caps2 = GraphTestKit.Full };
        var color = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
        var recorder = new FrameRecorder(v2);
        var draws = new MeshDraw();
        var target = new RectI(0, 0, 64, 64);
        var view = ViewState.Create(Matrix4x4.Identity, Matrix4x4.Identity, offscreen: true, device.Conventions, target, null);
        GpuInterop.Recorder = recorder;
        try
        {
            var f = device.BeginFrame(64, 64)!;
            recorder.Begin(f);
            draws.SetNextCameraShadingRate(default, false);
            Assert.True(draws.BeginCamera(device, color, default, target, view, fullTarget: true, clearColor: null));
            Assert.False(draws.VariableRate);
            draws.SetDrawShadingRate(ShadingRate.Rate2x2);
            draws.EndCamera();
            recorder.Execute();
            device.EndFrame(f);
            Assert.DoesNotContain(v2.Log, l => l.StartsWith("shading rate", StringComparison.Ordinal));
            Assert.DoesNotContain("ShadingRateAttachment", string.Join("\n", Enumerable.Range(0, recorder.Graph.PassCount).Select(recorder.Graph.DescribePass)),
                StringComparison.Ordinal);
        }
        finally
        {
            GpuInterop.Recorder = null;
        }
    }
}
