using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M23b B2 (D-077): the ray-traced effects' pure parts. Which effects run (the scene's mode, each effect's mode, the tier,
/// the device) and the one-line fallback; the tiers' rows; the settings' defaults and ranges and the A/B switch; the
/// denoisers' history weight and their resets on cuts; the blue noise (a deterministic permutation, evenly spread, its
/// four channels, its R2 steps); the sun's cone; the index buffers padded to whole words.
/// </summary>
public class RayTracedEffectsTests
{
    [Fact]
    public void An_effect_runs_only_with_the_scene_on_its_mode_the_tier_and_a_device_that_traces()
    {
        var warned = false;
        var log = new List<string>();
        bool Decide(bool scene, RayTracedEffectMode mode, bool tier, bool supported) =>
            RayTracedEffectPolicy.Decide(scene, mode, tier, supported, ref warned, log.Add, "falls back");
        Assert.False(Decide(scene: false, RayTracedEffectMode.On, tier: true, supported: true)); // the scene is off (the default)
        Assert.False(Decide(true, RayTracedEffectMode.Off, true, true));
        Assert.True(Decide(true, RayTracedEffectMode.Auto, true, true));
        Assert.False(Decide(true, RayTracedEffectMode.Auto, false, true)); // the tier caps Auto
        Assert.True(Decide(true, RayTracedEffectMode.On, false, true)); // On ignores the tier
        Assert.Empty(log);
        Assert.False(Decide(true, RayTracedEffectMode.On, true, supported: false));
        Assert.False(Decide(true, RayTracedEffectMode.Auto, true, supported: false));
        Assert.Equal(["falls back"], log); // one line, however many frames ask
        Assert.False(Decide(false, RayTracedEffectMode.On, true, false));
        Assert.Single(log);
    }

    [Fact]
    public void The_tiers_trace_shadows_and_occlusion_from_high_and_reflections_at_ultra()
    {
        var tiers = QualityTiers.Defaults.ToDictionary(t => t.Name);
        foreach (var name in (string[])["Low", "Medium"])
            Assert.False(tiers[name].RayTracedShadows || tiers[name].RayTracedAmbientOcclusion || tiers[name].RayTracedReflections, name);
        Assert.True(tiers["High"].RayTracedShadows && tiers["High"].RayTracedAmbientOcclusion);
        Assert.False(tiers["High"].RayTracedReflections);
        Assert.False(tiers["High"].RayTracingFullResolution);
        Assert.True(tiers["Ultra"].RayTracedShadows && tiers["Ultra"].RayTracedAmbientOcclusion && tiers["Ultra"].RayTracedReflections);
        Assert.True(tiers["Ultra"].RayTracingFullResolution);

        var quality = new RenderQuality();
        Assert.True(quality.RayTracedShadows && quality.RayTracedAmbientOcclusion && quality.RayTracedReflections); // no tier: no cap
        quality.Apply(tiers["High"]);
        Assert.False(quality.RayTracedReflections);
        quality.Apply(tiers["Low"]);
        Assert.False(quality.RayTracedShadows);
        quality.Reset();
        Assert.True(quality.RayTracedShadows && quality.RayTracedReflections);
        Assert.False(quality.RayTracingFullResolution);

        Assert.True(RayTracedEffectPolicy.FullResolution(RayTracingResolution.Auto, tierFull: true));
        Assert.False(RayTracedEffectPolicy.FullResolution(RayTracingResolution.Auto, tierFull: false));
        Assert.True(RayTracedEffectPolicy.FullResolution(RayTracingResolution.Full, false));
        Assert.False(RayTracedEffectPolicy.FullResolution(RayTracingResolution.Half, true));
    }

    [Fact]
    public void The_effects_default_to_auto_behind_a_scene_that_is_off_and_check_their_ranges()
    {
        var rt = new RayTracing();
        Assert.Equal(RayTracingMode.Off, rt.Mode);
        Assert.Equal(RayTracedEffectMode.Auto, rt.Shadows.Mode);
        Assert.Equal(RayTracedEffectMode.Auto, rt.AmbientOcclusion.Mode);
        Assert.Equal(RayTracedEffectMode.Auto, rt.Reflections.Mode);
        Assert.Equal(0.53f, rt.Shadows.SunAngularDiameter);
        Assert.Equal(0.05f, rt.Shadows.LightRadius);
        Assert.Equal(1, rt.Shadows.RaysPerPixel);
        Assert.Equal(1f, rt.Shadows.SpatialFilter);
        Assert.True(rt.Shadows.LocalLights);
        Assert.Equal(2, rt.AmbientOcclusion.RaysPerPixel);
        Assert.Equal(16, rt.AmbientOcclusion.TemporalFrames);
        Assert.Equal(60f, rt.AmbientOcclusion.MaxDistance);
        Assert.Equal(0f, rt.AmbientOcclusion.Radius); // the camera's
        Assert.Equal(0.6f, rt.Reflections.MaxRoughness);
        Assert.Equal(8, rt.Reflections.TemporalFrames);
        Assert.True(rt.Reflections.Shadowed);
        Assert.False(rt.Supported);
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.Shadows.RaysPerPixel = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.Shadows.SunAngularDiameter = 31);
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.Shadows.SpatialFilter = 1.5f);
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.Shadows.MaxDistance = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.AmbientOcclusion.TemporalFrames = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.AmbientOcclusion.Radius = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.Reflections.MaxRoughness = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.Reflections.RaysPerPixel = 9);
    }

    [Theory]
    [InlineData("all", true, true, true)]
    [InlineData("shadows", true, false, false)]
    [InlineData("ao,reflections", false, true, true)]
    [InlineData("none", false, false, false)]
    public void The_ab_switch_turns_the_scene_on_and_picks_the_effects(string value, bool shadows, bool ao, bool reflections)
    {
        var rt = new RayTracing();
        rt.ApplyEffectsSwitch(value);
        Assert.Equal(RayTracingMode.Auto, rt.Mode);
        Assert.Equal(shadows ? RayTracedEffectMode.On : RayTracedEffectMode.Off, rt.Shadows.Mode);
        Assert.Equal(ao ? RayTracedEffectMode.On : RayTracedEffectMode.Off, rt.AmbientOcclusion.Mode);
        Assert.Equal(reflections ? RayTracedEffectMode.On : RayTracedEffectMode.Off, rt.Reflections.Mode);
        var untouched = new RayTracing();
        untouched.ApplyEffectsSwitch(null);
        Assert.Equal(RayTracingMode.Off, untouched.Mode);
    }

    [Fact]
    public void The_history_weight_is_a_running_mean_capped_at_the_history_length()
    {
        Assert.Equal(0f, RayTracedEffectPolicy.HistoryWeight(0, 16)); // the first frame keeps nothing
        Assert.Equal(0.5f, RayTracedEffectPolicy.HistoryWeight(1, 16));
        Assert.Equal(1f - 1f / 16, RayTracedEffectPolicy.HistoryWeight(15, 16));
        Assert.Equal(1f - 1f / 16, RayTracedEffectPolicy.HistoryWeight(500, 16)); // capped: an exponential average of ~16 frames
        Assert.Equal(0f, RayTracedEffectPolicy.HistoryWeight(10, 1)); // 1: no history
        // Accumulating a constant converges to it exactly, and a running mean of 0/1 samples is their average.
        float mean = 0, frames = 0;
        float[] samples = [1, 0, 1, 1, 0, 1, 0, 0];
        foreach (var s in samples)
        {
            var w = RayTracedEffectPolicy.HistoryWeight(frames, 64);
            mean = mean * w + s * (1 - w);
            frames++;
        }
        Assert.Equal(0.5f, mean, 5);
    }

    [Fact]
    public void A_history_starts_again_without_one_after_a_resize_a_reset_or_a_cut()
    {
        var p = new Vector3(1, 2, 3);
        var f = -Vector3.UnitZ;
        Assert.False(RayTracedEffectPolicy.ResetHistory(true, false, false, p, f, p + new Vector3(0.5f, 0, 0), f, 0, 0));
        Assert.True(RayTracedEffectPolicy.ResetHistory(false, false, false, p, f, p, f, 0, 0));
        Assert.True(RayTracedEffectPolicy.ResetHistory(true, true, false, p, f, p, f, 0, 0));
        Assert.True(RayTracedEffectPolicy.ResetHistory(true, false, true, p, f, p, f, 0, 0));
        Assert.True(RayTracedEffectPolicy.ResetHistory(true, false, false, p, f, p + new Vector3(11, 0, 0), f, 0, 0)); // 10 m by default
        Assert.False(RayTracedEffectPolicy.ResetHistory(true, false, false, p, f, p + new Vector3(11, 0, 0), f, 20, 0)); // the camera's own distance
        Assert.True(RayTracedEffectPolicy.ResetHistory(true, false, false, p, f, p, Vector3.UnitX, 0, 0)); // turned 90 degrees (45 by default)
    }

    [Fact]
    public void The_blue_noise_is_a_deterministic_permutation_spread_evenly()
    {
        var a = BlueNoise.Ranks(32, 7);
        var b = BlueNoise.Ranks(32, 7);
        Assert.Equal(a, b);
        Assert.Equal(Enumerable.Range(0, 32 * 32), a.Order());
        Assert.NotEqual(a, BlueNoise.Ranks(32, 8)); // the seed matters

        // Blue: the first sixteenth of the ranks are spread out (no two closer than 2 pixels on the torus), where a
        // random pick of as many pixels clumps.
        int MinDistance(IEnumerable<int> pixels)
        {
            var list = pixels.ToList();
            var best = int.MaxValue;
            for (var i = 0; i < list.Count; i++)
                for (var j = i + 1; j < list.Count; j++)
                {
                    int dx = Math.Abs(list[i] % 32 - list[j] % 32), dy = Math.Abs(list[i] / 32 - list[j] / 32);
                    dx = Math.Min(dx, 32 - dx);
                    dy = Math.Min(dy, 32 - dy);
                    best = Math.Min(best, dx * dx + dy * dy);
                }
            return best;
        }
        var first = Enumerable.Range(0, a.Length).Where(i => a[i] < 64);
        Assert.True(MinDistance(first) >= 4, $"closest pair {MinDistance(first)} (squared)");
        var random = new Random(3);
        Assert.True(MinDistance(Enumerable.Range(0, 64).Select(_ => random.Next(1024)).Distinct()) < 4);
    }

    [Fact]
    public void The_texture_has_every_level_equally_often_in_each_channel_and_steps_by_r2()
    {
        var texels = BlueNoise.Texels();
        Assert.Equal(BlueNoise.Size * BlueNoise.Size * 4, texels.Length);
        for (var c = 0; c < 4; c++)
        {
            var counts = new int[256];
            for (var i = c; i < texels.Length; i += 4) counts[texels[i]]++;
            Assert.All(counts, n => Assert.Equal(16, n)); // 4096 ranks into 256 levels
        }
        Assert.Equal(texels, BlueNoise.Texels()); // deterministic
        Assert.Equal(0.25f, BlueNoise.Sample(0.25f, 0, BlueNoise.R2X));
        Assert.Equal(0.25f + BlueNoise.R2X - 1f, BlueNoise.Sample(0.25f, 1, BlueNoise.R2X), 5);
        Assert.InRange(BlueNoise.Sample(0.9f, 123_456_789, BlueNoise.R2Y), 0f, 1f);
    }

    [Fact]
    public void The_suns_constants_are_its_cones_tangent_rays_distance_and_filter()
    {
        var s = new RayTracedShadows { SunAngularDiameter = 2f, RaysPerPixel = 4, MaxDistance = 300, SpatialFilter = 0.5f, LightRadius = 0.2f, LocalRaysPerPixel = 2 };
        var sun = RayTracedFrame.SunConstants(s);
        Assert.Equal(MathF.Tan(MathF.PI / 180f), sun.X, 6);
        Assert.Equal(new Vector3(4, 300, 0.5f), new Vector3(sun.Y, sun.Z, sun.W));
        Assert.Equal(new Vector4(0.2f, 2, 0.75f, 0), RayTracedFrame.LocalConstants(s, 0.75f));
        Assert.Equal(1f, RayTracedFrame.LocalConstants(s, float.NaN).Z);
        Assert.Equal(0f, RayTracedFrame.SunConstants(new RayTracedShadows { SunAngularDiameter = 0 }).X); // hard shadows
    }

    [Theory]
    [InlineData(3, 2, 8)]  // 6 bytes of 16-bit indices: a whole word more, so a two-per-word fetch stays inside
    [InlineData(6, 2, 12)]
    [InlineData(1, 2, 4)]
    [InlineData(5, 4, 20)]
    [InlineData(0, 2, 0)]
    public void Index_buffers_are_padded_to_whole_words(int count, int size, int bytes) =>
        Assert.Equal(bytes, GpuInterop.IndexBufferBytes(count, size));

    [Fact]
    public void Shadow_rays_see_only_casters_and_surface_rays_every_solid_surface()
    {
        Assert.Equal(RayTracingMask.CastsShadows, RayTracingMask.ShadowRays);
        Assert.Equal(0, RayTracingMask.SurfaceRays & RayTracingMask.Transparent);
        Assert.NotEqual(0, RayTracingMask.SurfaceRays & RayTracingMask.AlphaTested);
        Assert.NotEqual(0, RayTracingMask.SurfaceRays & RayTracingMask.Terrain);
    }
}
