using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M23b B3b (D-077): the probe volume's quality and cost settings and their pure math, mirrored by rt_gi_probes.comp,
/// rt_gi_trace.comp and rt_gi_blend.comp: the settings' defaults and ranges; the fixed rays (how many, their own steady
/// directions); the subsets of <see cref="RayTracedGlobalIllumination.UpdatePeriod"/>; relocation (out of geometry, away
/// from a close surface, back to the grid point, never past the limit); classification (off inside geometry or with
/// nothing in its cell); the emission's half-float packing in the ray-tracing records. M23b B7a: what a missed ray sees
/// (the sky's prefiltered radiance) and the back of a surface without normals (a terrain).
/// </summary>
public class RayTracedGiProbeTests
{
    [Fact]
    public void The_new_settings_have_documented_defaults_and_check_their_ranges()
    {
        var gi = new RayTracing().GlobalIllumination;
        Assert.True(gi.ProbeRelocation);
        Assert.True(gi.ProbeClassification);
        Assert.True(gi.Emission);
        Assert.Equal(0.45f, gi.MaxProbeOffset);
        Assert.Equal(0.25f, gi.ProbeClearance);
        Assert.Equal(0.25f, gi.BackfaceThreshold);
        Assert.Equal(1, gi.UpdatePeriod);

        Assert.Throws<ArgumentOutOfRangeException>(() => gi.MaxProbeOffset = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.MaxProbeOffset = 0.51f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.ProbeClearance = 0.6f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.BackfaceThreshold = 1.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.UpdatePeriod = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.UpdatePeriod = 9);
        gi.MaxProbeOffset = 0.5f;
        gi.BackfaceThreshold = 1f;
        gi.UpdatePeriod = 8;
        Assert.Equal(8, gi.UpdatePeriod);
    }

    [Theory]
    [InlineData(64, true, 16)]
    [InlineData(8, true, 4)]
    [InlineData(12, true, 4)]
    [InlineData(256, true, 32)]
    [InlineData(64, false, 0)]
    public void A_quarter_of_the_rays_are_fixed_when_relocation_or_classification_is_on(int rays, bool on, int expected) =>
        Assert.Equal(expected, ProbeVolume.FixedRays(rays, on));

    [Fact]
    public void Fixed_rays_keep_their_directions_while_the_others_turn_every_frame()
    {
        Quaternion a = ProbeVolume.RayRotation(3), b = ProbeVolume.RayRotation(4);
        for (var i = 0; i < 16; i++)
        {
            Assert.Equal(ProbeVolume.SphericalFibonacci(i, 16), ProbeVolume.RayDirection(i, 64, 16, a));
            Assert.Equal(ProbeVolume.RayDirection(i, 64, 16, a), ProbeVolume.RayDirection(i, 64, 16, b));
        }
        Assert.NotEqual(ProbeVolume.RayDirection(16, 64, 16, a), ProbeVolume.RayDirection(16, 64, 16, b));
        Assert.Equal(Vector3.Transform(ProbeVolume.SphericalFibonacci(0, 48), a), ProbeVolume.RayDirection(16, 64, 16, a));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    public void Each_probe_updates_once_per_period_and_the_subsets_cover_the_volume(int period)
    {
        const int probes = 101;
        var updates = new int[probes];
        for (long frame = 40; frame < 40 + period; frame++)
        {
            var subset = (int)(frame % period);
            var n = 0;
            for (var linear = 0; linear < probes; linear++)
                if (ProbeVolume.InSubset(linear, frame, period))
                {
                    updates[linear]++;
                    n++;
                }
            Assert.Equal(n, ProbeVolume.SubsetCount(probes, period, subset));
        }
        Assert.All(updates, u => Assert.Equal(1, u));
        // Neighbours along x update on different frames (interleaved, not in blocks).
        Assert.True(ProbeVolume.InSubset(10, 10, period));
        Assert.Equal(period == 1, ProbeVolume.InSubset(11, 10, period));
    }

    // Six axis rays: +x, -x, +y, -y, +z, -z.
    private static readonly Vector3[] Axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];

    [Fact]
    public void A_probe_inside_geometry_moves_past_the_nearest_back_face()
    {
        // Back faces all round (stored as -0.2 times the distance is the kernels' encoding; Relocate takes the real one,
        // negated); the nearest is 0.3 m along +x.
        float[] d = [-0.3f, -1.5f, -1.2f, -0.9f, -1.4f, -1.6f];
        var moved = ProbeVolume.Relocate(Vector3.Zero, Axes, d, clearance: 0.5f, maxOffset: 0.9f, backfaceThreshold: 0.25f);
        Assert.Equal(new Vector3(0.3f + 0.25f, 0, 0), moved);
        // Too far to escape within the limit: it stays.
        Assert.Equal(Vector3.Zero, ProbeVolume.Relocate(Vector3.Zero, Axes, d, 0.5f, maxOffset: 0.4f, 0.25f));
        // Classification turns a probe still inside off.
        Assert.False(ProbeVolume.Classify(Axes, d, spacing: 2f, backfaceThreshold: 0.25f));
    }

    [Fact]
    public void A_probe_too_close_to_a_surface_moves_away_and_eases_back_when_clear()
    {
        // A floor 0.2 m below (-y), open elsewhere (misses: far front faces); the farthest is +y.
        float[] d = [50f, 50f, 1e4f, 0.2f, 50f, 50f];
        var moved = ProbeVolume.Relocate(Vector3.Zero, Axes, d, clearance: 0.5f, maxOffset: 0.9f, backfaceThreshold: 0.25f);
        Assert.Equal(0.3f, moved.Y, 5);
        Assert.Equal(0f, moved.X);
        // Now 0.5 m above the floor: clear by exactly the clearance, so it stays.
        float[] after = [50f, 50f, 1e4f, 0.5f, 50f, 50f];
        Assert.Equal(moved, ProbeVolume.Relocate(moved, Axes, after, 0.5f, 0.9f, 0.25f));
        // The floor goes away: it eases back to its grid point.
        float[] open = [50f, 50f, 1e4f, 50f, 50f, 50f];
        Assert.True(ProbeVolume.Relocate(moved, Axes, open, 0.5f, 0.9f, 0.25f).Length() < 1e-5f);
    }

    [Fact]
    public void A_probe_stays_on_only_with_a_front_face_within_its_cell()
    {
        float[] floor = [1e4f, 1e4f, 1e4f, 1.9f, 1e4f, 1e4f];
        Assert.True(ProbeVolume.Classify(Axes, floor, spacing: 2f, backfaceThreshold: 0.25f));
        float[] sky = [1e4f, 1e4f, 1e4f, 2.5f, 1e4f, 1e4f];
        Assert.False(ProbeVolume.Classify(Axes, sky, 2f, 0.25f));
        // One back face of six is under the threshold: not inside, and the floor keeps it on.
        float[] oneBack = [-3f, 1e4f, 1e4f, 1.9f, 1e4f, 1e4f];
        Assert.True(ProbeVolume.Classify(Axes, oneBack, 2f, 0.25f));
    }

    [Fact]
    public void Emission_is_packed_as_glsl_packs_half_floats()
    {
        var packed = RayTracingScene.Half2(1f, -2f);
        Assert.Equal(0x3C00u, packed & 0xFFFF); // 1.0 in the low half
        Assert.Equal(0xC000u, packed >> 16); // -2.0 in the high half
        Assert.Equal(0u, RayTracingScene.Half2(0f, 0f));
        var surface = RayTracingScene.SurfaceOf(new Material(Color.White) { EmissiveColor = new Color(255, 0, 0), EmissiveIntensity = 3f }, null!);
        Assert.Equal(new Vector3(3f, 0f, 0f), surface.Emission);
        Assert.Equal(Vector3.Zero, RayTracingScene.SurfaceOf(new Material(Color.White), null!).Emission);
    }

    [Fact]
    public void Missed_rays_take_the_skys_prefiltered_radiance_and_ground_without_normals_has_a_back()
    {
        // M23b B7a: the sky's radiance (IBL row 0, roughness 0.25: level 1, 64 px right of level 0), not the irradiance
        // tile, whose cosine blur the probes would apply a second time. The kernel's constants mirror IblAtlas.
        Assert.Equal(new Yeti.Backend.RectI(128, 0, 64, 64), IblAtlas.Level(0, 1));
        Assert.Equal(0.25f, IblAtlas.Roughness(1));
        var trace = LitShader.ReadResourceRaw(RayTracedFrame.GiTraceKernel);
        Assert.Contains("vec2(128.0, 0.0) + clamp(yetiOctEncode(dir) * 64.0, vec2(0.5), vec2(63.5))", trace, StringComparison.Ordinal);
        Assert.Contains("if (iblOn(p)) return iblRadiance(p, dir) * scale;", trace, StringComparison.Ordinal);
        // A terrain's height grid has no normals: its winding still tells a probe under the ground that it is inside.
        Assert.Contains("(smoothNormal || r.normals == uvec2(0u)) && (r.flags & 8u) == 0u && dot(n, dir) > 0.0", trace, StringComparison.Ordinal);
        Assert.Equal(8u, RayTracingRecord.TwoSided);
    }
}
