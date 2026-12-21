using System.Numerics;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M22 S3 (D-076): the post stack. The exposure maths (EV and luminance, adaptation, metering, the histogram mean), the
/// tone-mapping curves at known inputs (reference values computed independently from the published fits), the circle of
/// confusion and the GTAO arc, the settings' documented defaults and the quality tiers, and the pass sequence on a
/// <see cref="RecordingDevice"/> with SDL3-like caps (the compute histogram) and GL caps (the fragment meter).
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class PostStackTests
{
    private const int W = 64, H = 32;

    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private static readonly GpuCaps GlLike = new(8192, 4, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);

    // ------------------------------------------------------------------ exposure maths

    [Fact]
    public void Ev100_and_luminance_convert_both_ways()
    {
        Assert.Equal(0f, ExposureMath.LuminanceToEv(0.125f), 5); // K = 12.5: L 0.125 reads EV 0
        Assert.Equal(1f, ExposureMath.LuminanceToEv(0.25f), 5);
        Assert.Equal(-3f, ExposureMath.LuminanceToEv(0.015625f), 5);
        Assert.Equal(-16f, ExposureMath.LuminanceToEv(0f)); // black reads the floor
        foreach (var ev in new[] { -10f, -2.5f, 0f, 3.25f, 14f })
            Assert.Equal(ev, ExposureMath.LuminanceToEv(ExposureMath.EvToLuminance(ev)), 4);
        // The exposure brings the reading to middle grey: L · exposure = 0.18, and compensation doubles per EV.
        Assert.Equal(0.18f, ExposureMath.EvToLuminance(2f) * ExposureMath.ExposureForEv(2f, 0f), 5);
        Assert.Equal(2f * ExposureMath.ExposureForEv(-1f, 0f), ExposureMath.ExposureForEv(-1f, 1f), 4);
        Assert.Equal(1.44f, ExposureMath.ExposureForEv(0f, 0f), 5);
    }

    [Fact]
    public void Adaptation_moves_exponentially_with_separate_rates_up_and_down()
    {
        // 1 - e^(-dt · speed) of the gap per step.
        Assert.Equal(1f * (1f - MathF.Exp(-0.5f * 3f)), ExposureMath.Adapt(0f, 1f, 0.5f, speedUp: 3f, speedDown: 1f), 5);
        Assert.Equal(-1f * (1f - MathF.Exp(-0.5f * 1f)), ExposureMath.Adapt(0f, -1f, 0.5f, speedUp: 3f, speedDown: 1f), 5);
        // Many small steps equal one big step (frame-rate independent).
        var stepped = 2f;
        for (var i = 0; i < 60; i++) stepped = ExposureMath.Adapt(stepped, 6f, 1f / 60f, 3f, 1f);
        Assert.Equal(ExposureMath.Adapt(2f, 6f, 1f, 3f, 1f), stepped, 4);
        // No time, no rate: it holds.
        Assert.Equal(2f, ExposureMath.Adapt(2f, 6f, 0f, 3f, 1f));
        Assert.Equal(2f, ExposureMath.Adapt(2f, 6f, 0.1f, 0f, 1f));
        Assert.Equal(5f, ExposureMath.Adapt(5f, 5f, 0.1f, 3f, 1f));
    }

    [Fact]
    public void Centre_weighted_metering_falls_from_the_centre_to_the_corners()
    {
        Assert.Equal(1f, ExposureMath.MeteringWeight(MeteringMode.Average, new Vector2(0f, 0f)));
        Assert.Equal(1f, ExposureMath.MeteringWeight(MeteringMode.CentreWeighted, new Vector2(0.5f, 0.5f)), 5);
        Assert.Equal(0f, ExposureMath.MeteringWeight(MeteringMode.CentreWeighted, new Vector2(0f, 1f)), 5);
        Assert.Equal(0.5f, ExposureMath.MeteringWeight(MeteringMode.CentreWeighted, new Vector2(0.5f + 0.25f, 0.5f + 0.25f)), 4);
    }

    [Fact]
    public void The_histogram_mean_leaves_out_the_darkest_and_brightest_parts()
    {
        var bins = new uint[4]; // EV -2..2: bin centres -1.5, -0.5, 0.5, 1.5
        Assert.Equal(7f, ExposureMath.HistogramMean(bins, -2f, 2f, 0f, 1f, fallback: 7f));
        bins[0] = 10;
        bins[3] = 10;
        Assert.Equal(0f, ExposureMath.HistogramMean(bins, -2f, 2f, 0f, 1f, 7f), 5);
        Assert.Equal(1.5f, ExposureMath.HistogramMean(bins, -2f, 2f, 0.5f, 1f, 7f), 5); // the dark half is left out
        Assert.Equal(-1.5f, ExposureMath.HistogramMean(bins, -2f, 2f, 0f, 0.5f, 7f), 5);
        // A partial bin counts in part: keep 25%..100% of 20 → 5 of bin 0 and all of bin 3.
        Assert.Equal((5 * -1.5f + 10 * 1.5f) / 15f, ExposureMath.HistogramMean(bins, -2f, 2f, 0.25f, 1f, 7f), 5);

        Assert.Equal(0, ExposureMath.Bin(-50f, -10f, 14f, 256));
        Assert.Equal(255, ExposureMath.Bin(50f, -10f, 14f, 256));
        Assert.Equal(128, ExposureMath.Bin(2f, -10f, 14f, 256));
    }

    // ------------------------------------------------------------------ tone mapping

    [Theory]
    [InlineData(0.18f, 0.266899f, 0.213105f, 0.214467f)]
    [InlineData(1f, 0.803797f, 0.763397f, 0.589977f)]
    [InlineData(4f, 0.973417f, 0.952237f, 0.860622f)]
    public void Tone_mappers_match_their_reference_values_on_grey(float input, float aces, float acesFitted, float agxRed)
    {
        var g = new Vector3(input);
        Assert.Equal(aces, ToneMapMath.Apply(ToneMapper.Aces, g).X, 4);
        Assert.Equal(acesFitted, ToneMapMath.Apply(ToneMapper.AcesFitted, g).X, 4);
        Assert.Equal(agxRed, ToneMapMath.Apply(ToneMapper.AgX, g).X, 4);
        Assert.Equal(input / (1f + input), ToneMapMath.Apply(ToneMapper.Reinhard, g).X, 5);
        Assert.Equal(input, ToneMapMath.Apply(ToneMapper.None, g).X);
    }

    [Fact]
    public void The_filmic_curves_are_monotonic_bounded_and_desaturate_bright_colour()
    {
        foreach (var mode in new[] { ToneMapper.Aces, ToneMapper.AcesFitted, ToneMapper.AgX })
        {
            var last = -1f;
            for (var x = 0.001f; x < 64f; x *= 1.25f)
            {
                var y = ToneMapMath.Apply(mode, new Vector3(x)).Y;
                Assert.InRange(y, 0f, 1f);
                Assert.True(y >= last - 1e-5f, $"{mode} at {x}");
                last = y;
            }
        }
        // A bright saturated red: AgX lifts the other channels (towards white) more than the single-curve ACES does.
        var red = new Vector3(4f, 0.2f, 0.1f);
        Assert.Equal(new Vector3(0.971009f, 0.332227f, 0.267173f).Y, ToneMapMath.AgX(red).Y, 4);
        Assert.Equal(new Vector3(1f, 0.513108f, 0.254901f).Y, ToneMapMath.AcesFitted(red).Y, 4);
        Assert.True(ToneMapMath.AgX(red).Y > ToneMapMath.AcesNarkowicz(red).Y);
    }

    // ------------------------------------------------------------------ lens and GTAO

    [Fact]
    public void The_circle_of_confusion_grows_away_from_the_focus_and_is_capped()
    {
        const float py = 1.7320508f; // fov 60°
        Assert.Equal(0f, PostLensMath.CocPixels(10f, 10f, 0f, 0.1f, py, 1080f, 100f));
        Assert.Equal(0f, PostLensMath.CocPixels(10.9f, 10f, 1f, 0.1f, py, 1080f, 100f)); // inside the sharp band
        // Behind: aperture · (1/focus - 1/z) · py · height / 4.
        Assert.Equal(0.1f * (0.1f - 0.05f) * py * 1080f * 0.25f, PostLensMath.CocPixels(20f, 10f, 0f, 0.1f, py, 1080f, 100f), 3);
        Assert.True(PostLensMath.CocPixels(2f, 10f, 0f, 0.1f, py, 1080f, 100f) < 0f); // in front: negative
        Assert.Equal(-8f, PostLensMath.CocPixels(0.1f, 10f, 0f, 0.1f, py, 1080f, 8f));
        Assert.True(PostLensMath.CocPixels(1000f, 10f, 0f, 0.1f, py, 1080f, 100f) > PostLensMath.CocPixels(30f, 10f, 0f, 0.1f, py, 1080f, 100f));
    }

    [Fact]
    public void A_gtao_slice_open_on_both_sides_sees_the_whole_sky_and_a_closed_one_none()
    {
        // Facing the viewer (n = 0): horizons at ±90° are open (1), at 0° closed (0).
        Assert.Equal(1f, PostLensMath.GtaoArc(-MathF.PI / 2, 0f) + PostLensMath.GtaoArc(MathF.PI / 2, 0f), 5);
        Assert.Equal(0f, PostLensMath.GtaoArc(0f, 0f) + PostLensMath.GtaoArc(0f, 0f), 5);
        Assert.Equal(0.5f, PostLensMath.GtaoArc(0f, 0f) + PostLensMath.GtaoArc(MathF.PI / 2, 0f), 5);
        // A normal tilted by n in the slice, open over its whole hemisphere (horizons at n ± 90°): cos n + n sin n, the
        // slice's share of the cosine lobe (which averages to 1 over the slices around the view vector).
        const float n = 0.6f;
        Assert.Equal(MathF.Cos(n) + n * MathF.Sin(n), PostLensMath.GtaoArc(n - MathF.PI / 2, n) + PostLensMath.GtaoArc(n + MathF.PI / 2, n), 5);
        // Clamped to the normal's hemisphere, a horizon at the tangent plane hides nothing more than an open one.
        Assert.True(PostLensMath.GtaoArc(n + 0.3f, n) < PostLensMath.GtaoArc(n + MathF.PI / 2, n));
        Assert.Equal(0.5f * MathF.PI, PostLensMath.GtaoSliceAngle(1, 2, 0f), 5);
        Assert.Equal(0.25f * MathF.PI, PostLensMath.GtaoSliceAngle(0, 2, 0.5f), 5);
    }

    // ------------------------------------------------------------------ settings and tiers

    [Fact]
    public void The_new_settings_have_their_documented_defaults_and_start_off()
    {
        var e = new AutoExposure();
        Assert.Equal((false, -2f, 6f, 3f, 1f, 0f, MeteringMode.Average, -10f, 14f, 0.4f, 0.95f),
            (e.Enabled, e.MinEv, e.MaxEv, e.SpeedUp, e.SpeedDown, e.Compensation, e.Metering, e.MeterMinEv, e.MeterMaxEv, e.LowPercent, e.HighPercent));
        var ao = new AmbientOcclusion();
        Assert.Equal((false, AmbientOcclusionMethod.Gtao, 0.6f, 1f, true, true, 40f), (ao.Enabled, ao.Method, ao.Radius, ao.Intensity, ao.HalfResolution, ao.Blur, ao.BlurSharpness));
        Assert.Equal((2, 4, 0.4f, 0.1f, 16, 0.025f, 8), (ao.Slices, ao.Steps, ao.FalloffStart, ao.MaxScreenRadius, ao.Samples, ao.Bias, ao.TemporalFrames));
        var dof = new DepthOfField();
        Assert.Equal((false, 10f, 1f, 0.1f, false, 0.012f), (dof.Enabled, dof.FocusDistance, dof.FocusRange, dof.Aperture, dof.AutoFocus, dof.MaxBlur));
        var bloom = new Bloom();
        Assert.Equal((false, false, 1f), (bloom.Enabled, bloom.EnergyConserving, bloom.LensDirtIntensity));
        var post = new PostProcess();
        Assert.False(post.AmbientOcclusion.Enabled || post.AutoExposure.Enabled || post.DepthOfField.Enabled);
        Assert.Equal(ToneMapper.None, post.ToneMapping.Mode); // the default curve is unchanged
    }

    [Fact]
    public void Quality_tiers_cap_gtao_the_histogram_and_depth_of_field_as_D6_says()
    {
        var quality = new RenderQuality();
        var expected = new Dictionary<string, (bool Gtao, bool Histogram, bool Dof)>
        {
            ["Low"] = (false, false, false),
            ["Medium"] = (true, false, false),
            ["High"] = (true, true, false),
            ["Ultra"] = (true, true, true),
        };
        foreach (var tier in QualityTiers.Defaults)
        {
            quality.Apply(tier);
            Assert.Equal(expected[tier.Name], (quality.Gtao, quality.ExposureHistogram, quality.DepthOfField));
        }
        quality.Reset();
        Assert.True(quality.Gtao && quality.ExposureHistogram && quality.DepthOfField);
        var custom = new QualityTier("Custom");
        Assert.True(custom.Gtao && custom.ExposureHistogram && custom.DepthOfField); // a tier caps nothing unless it says so
    }

    // ------------------------------------------------------------------ the pass sequence on the recording device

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

    private sealed class Chain : IDisposable
    {
        public required RecordingDevice Device { get; init; }
        public required PostProcessor Post { get; init; }
        public required RenderSurface Output { get; init; }

        public void Dispose()
        {
            GpuInterop.Detach(Device);
            Device.Dispose();
        }
    }

    private static Chain Make(GpuCaps caps, RenderQuality? quality = null)
    {
        var device = new RecordingDevice { Caps = caps };
        GpuInterop.Attach(device);
        var post = new PostProcessor(null!, null!, null!, new Batch2D(device)) { Quality = quality };
        post.Load(NullLogger.Instance);
        var color = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "output"));
        var depth = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "output depth"));
        return new Chain { Device = device, Post = post, Output = RenderSurface.Target(color, depth, W, H, W, H) };
    }

    /// <summary>One frame of the camera's chain; returns the index of its first command.</summary>
    private static int Frame(Chain c, PostProcess settings)
    {
        var start = c.Device.Commands.Count;
        var cmd = c.Device.BeginFrame(W, H)!;
        c.Post.BeginFrame();
        Assert.True(c.Post.Begin(c.Output, new Color(1, 2, 3, 255), out var scene));
        cmd.BeginRenderPass(scene.Pass(clear: true));
        cmd.EndRenderPass();
        c.Post.End(settings, c.Output.WithClear(null), View3D());
        c.Device.EndFrame(cmd);
        return start;
    }

    /// <summary>The name of each pass's colour attachment (or the compute pass's name), in order, from <paramref name="start"/>.</summary>
    private static List<string> Passes(RecordingDevice device, int start) =>
        [.. device.Commands.Skip(start).Where(c => c.Kind is RecordedKind.BeginPass or RecordedKind.BeginComputePass)
            .Select(c => c.Kind == RecordedKind.BeginComputePass ? "compute: " + c.Text
                : c.Pass.Color0.Texture.IsNull ? "?" : device.Describe(c.Pass.Color0.Texture).Name ?? "?")];

    private static PostProcess Full(AmbientOcclusionMethod method = AmbientOcclusionMethod.Gtao) => new()
    {
        AmbientOcclusion = new AmbientOcclusion { Enabled = true, Method = method },
        AutoExposure = new AutoExposure { Enabled = true, Metering = MeteringMode.CentreWeighted },
        DepthOfField = new DepthOfField { Enabled = true, AutoFocus = true },
        Bloom = new Bloom { Enabled = true, EnergyConserving = true, Threshold = 0f, Intensity = 0.05f },
        ToneMapping = new ToneMapping { Mode = ToneMapper.AgX },
    };

    [Fact]
    public void On_sdl3_caps_the_exposure_meters_with_the_compute_histogram()
    {
        using var c = Make(Sdl3Like);
        var start = Frame(c, Full());
        Assert.Empty(c.Device.Validate());
        Assert.Equal(
        [
            "post scene",                                    // the camera
            "ssao", "ssao blur", "ssao",                     // GTAO, then the bilateral blur both ways
            "compute: exposure histogram", "compute: exposure adapt",
            "dof prepare", "dof bokeh",
            "bloom", "bloom", "bloom", "bloom", "bloom",     // 3 down, 2 up at 64x32
            "output",                                        // the composite
        ], Passes(c.Device, start));
        Assert.Equal(2, c.Post.ComputePasses);
        // The adaptation writes the histogram (cleared) and the camera's next exposure state.
        var adapt = c.Device.Commands.Skip(start).First(x => x.Kind == RecordedKind.BeginComputePass && x.Text == "exposure adapt");
        Assert.Equal(2, adapt.Storage.Length);
        var state = adapt.Storage.Single(s => s.IsTexture).Texture;
        Assert.Equal("exposure state B", c.Device.Describe(state).Name);
        // ...which the composite (the last pass) samples.
        var commands = c.Device.Commands.Skip(start).ToList();
        var composite = commands.FindLastIndex(x => x.Kind == RecordedKind.BeginPass);
        Assert.Contains(commands.Skip(composite).Where(x => x.Kind == RecordedKind.BindTextures).SelectMany(x => x.Textures), t => t.Texture == state);
    }

    [Fact]
    public void On_gl_caps_and_below_the_high_tier_the_exposure_meters_with_fragment_passes()
    {
        foreach (var (caps, quality) in new[] { (GlLike, (RenderQuality?)null), (Sdl3Like, new RenderQuality { ExposureHistogram = false }) })
        {
            using var c = Make(caps, quality);
            var start = Frame(c, Full());
            Assert.Empty(c.Device.Validate());
            var passes = Passes(c.Device, start);
            Assert.DoesNotContain(passes, p => p.StartsWith("compute", StringComparison.Ordinal));
            // 64 → 16 → 4 → 1, then the adaptation into the state.
            Assert.Equal(["exposure meter", "exposure meter", "exposure meter", "exposure meter", "exposure state B"], passes.Skip(4).Take(5));
            Assert.Equal(0, c.Post.ComputePasses);
        }
    }

    [Fact]
    public void The_second_frame_adapts_from_the_first_frames_state_and_validates()
    {
        foreach (var caps in new[] { Sdl3Like, GlLike })
        {
            using var c = Make(caps);
            Frame(c, Full());
            var second = Frame(c, Full());
            Assert.Empty(c.Device.Validate());
            // Frame 1 wrote state B; frame 2 reads it as "previous" and writes state A.
            var names = c.Device.Commands.Skip(second).Where(x => x.Kind == RecordedKind.BindTextures)
                .SelectMany(x => x.Textures).Where(t => !t.Texture.IsNull && t.Texture != c.Device.White)
                .Select(t => c.Device.Describe(t.Texture).Name).ToList();
            Assert.Contains("exposure state B", names);
            Assert.Contains("exposure state A", names);
        }
    }

    [Fact]
    public void Ambient_occlusion_picks_gtao_or_ssao_and_the_legacy_field_still_runs_ssao()
    {
        using var c = Make(GlLike);
        static int Aos(List<string> p) => p.Count(x => x is "ssao" or "ssao blur");
        Assert.Equal(3, Aos(Passes(c.Device, Frame(c, new PostProcess { AmbientOcclusion = new AmbientOcclusion { Enabled = true } }))));
        Assert.Equal(3, Aos(Passes(c.Device, Frame(c, new PostProcess { AmbientOcclusion = new AmbientOcclusion { Enabled = true, Method = AmbientOcclusionMethod.Ssao } }))));
#pragma warning disable CS0618 // testing the deprecated field
        Assert.Equal(3, Aos(Passes(c.Device, Frame(c, new PostProcess { Ssao = new Ssao { Enabled = true } }))));
#pragma warning restore CS0618
        Assert.Equal(1, Aos(Passes(c.Device, Frame(c, new PostProcess { AmbientOcclusion = new AmbientOcclusion { Enabled = true, Blur = false } }))));
        Assert.Empty(c.Device.Validate());

        // The two programs differ: GTAO's has its slices and steps, SSAO's its kernel.
        var gtao = GpuProgram.Compile(c.Device, LitShader.ReadResource("post.vert"), LitShader.ReadResource("gtao.frag"), "", "gtao", out var log);
        Assert.True(gtao != null, log);
        Assert.True(gtao!.Find("slices", UniformType.Int) >= 0 && gtao.Find("steps", UniformType.Int) >= 0 && gtao.Find("falloffStart", UniformType.Float) >= 0);
    }

    [Fact]
    public void The_tier_caps_turn_off_gtao_and_depth_of_field_without_touching_the_component()
    {
        using var c = Make(GlLike, new RenderQuality { Gtao = false, DepthOfField = false });
        var settings = new PostProcess
        {
            AmbientOcclusion = new AmbientOcclusion { Enabled = true },
            DepthOfField = new DepthOfField { Enabled = true },
            ColorGrading = new ColorGrading { Enabled = true },
        };
        var passes = Passes(c.Device, Frame(c, settings));
        Assert.Equal(["post scene", "output"], passes);
        // Only GTAO, DoF and the histogram are capped: with nothing else on the camera costs nothing.
        Assert.False(c.Post.IsActive(new PostProcess { AmbientOcclusion = new AmbientOcclusion { Enabled = true } }, is3D: true));
        Assert.True(c.Post.IsActive(new PostProcess { AutoExposure = new AutoExposure { Enabled = true } }, is3D: false));
        Assert.False(c.Post.IsActive(new PostProcess { DepthOfField = new DepthOfField { Enabled = true } }, is3D: false)); // 3D only
    }
}
