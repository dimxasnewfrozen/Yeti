using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M23b B3a (D-077): ray-traced global illumination's pure parts. The settings' defaults and ranges and the A/B switch;
/// whether it runs (the scene, its mode, the Ultra tier, the device, one log line); the probe volume's math (centred on
/// the anchor in whole cells, toroidal slots, which probes start again when it scrolls, the atlases' layout and their
/// mirrored borders); the rays (spherical Fibonacci, evenly spread, rotated differently every frame).
/// </summary>
public class RayTracedGlobalIlluminationTests
{
    [Fact]
    public void The_settings_default_to_auto_behind_a_scene_that_is_off_and_check_their_ranges()
    {
        var rt = new RayTracing();
        var gi = rt.GlobalIllumination;
        Assert.Equal(RayTracingMode.Off, rt.Mode);
        Assert.Equal(RayTracedEffectMode.Auto, gi.Mode);
        Assert.Equal(2f, gi.ProbeSpacing);
        Assert.Equal((32, 8, 32), (gi.ProbeCountX, gi.ProbeCountY, gi.ProbeCountZ));
        Assert.Equal(32 * 8 * 32, gi.ProbeCount);
        Assert.Equal(64, gi.RaysPerProbe);
        Assert.Equal(0.97f, gi.Hysteresis);
        Assert.Equal(1f, gi.Intensity);
        Assert.Equal(1f, gi.MultiBounce);
        Assert.Equal(0.1f, gi.NormalBias);
        Assert.Equal(0.3f, gi.ViewBias);
        Assert.Equal(100f, gi.MaxDistance);
        Assert.Null(gi.Anchor);
        Assert.Equal(1f, gi.SpecularOcclusion); // M23b B7a

        Assert.Throws<ArgumentOutOfRangeException>(() => gi.ProbeSpacing = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.ProbeSpacing = 1001);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.ProbeCountX = 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.ProbeCountY = 65);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.ProbeCountZ = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.RaysPerProbe = 7);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.RaysPerProbe = 257);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.Hysteresis = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.Hysteresis = 1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.Intensity = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.Intensity = 17);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.MultiBounce = 1.5f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.NormalBias = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.ViewBias = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.MaxDistance = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.SpecularOcclusion = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => gi.SpecularOcclusion = 1.1f);
        // NaN slips past comparisons (and a positive-signed NaN past IsNegative): every float setting refuses it.
        foreach (var nan in new[] { float.NaN, BitConverter.Int32BitsToSingle(0x7FC00000) })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.ProbeSpacing = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.Hysteresis = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.Intensity = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.MultiBounce = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.NormalBias = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.ViewBias = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.MaxDistance = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.MaxProbeOffset = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.ProbeClearance = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.BackfaceThreshold = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => gi.SpecularOcclusion = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => new RayTracedShadows().SunAngularDiameter = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => new RayTracedAmbientOcclusion().Radius = nan);
            Assert.Throws<ArgumentOutOfRangeException>(() => new RayTracedReflections().MaxRoughness = nan);
        }

        gi.ProbeCountY = 64;
        gi.RaysPerProbe = 256;
        gi.Hysteresis = 0.999f;
        gi.SpecularOcclusion = 0f;
        Assert.Equal(0f, gi.SpecularOcclusion);
        Assert.Equal(32 * 64 * 32, gi.ProbeCount);
    }

    [Theory]
    [InlineData("gi", true, false)]
    [InlineData("shadows,gi", true, true)]
    [InlineData("all", true, true)]
    [InlineData("shadows", false, true)]
    [InlineData("global illumination", true, false)]
    [InlineData("none", false, false)]
    public void The_ab_switch_picks_global_illumination_by_name(string value, bool gi, bool shadows)
    {
        var rt = new RayTracing();
        rt.ApplyEffectsSwitch(value);
        Assert.Equal(RayTracingMode.Auto, rt.Mode);
        Assert.Equal(gi ? RayTracedEffectMode.On : RayTracedEffectMode.Off, rt.GlobalIllumination.Mode);
        Assert.Equal(shadows ? RayTracedEffectMode.On : RayTracedEffectMode.Off, rt.Shadows.Mode);
    }

    [Fact]
    public void It_runs_only_at_ultra_in_auto_with_the_scene_on_and_a_device_that_traces()
    {
        var tiers = QualityTiers.Defaults.ToDictionary(t => t.Name);
        foreach (var name in (string[])["Low", "Medium", "High"])
            Assert.False(tiers[name].RayTracedGlobalIllumination, name);
        Assert.True(tiers["Ultra"].RayTracedGlobalIllumination);
        var quality = new RenderQuality();
        Assert.True(quality.RayTracedGlobalIllumination); // no tier: no cap
        quality.Apply(tiers["High"]);
        Assert.False(quality.RayTracedGlobalIllumination);
        quality.Reset();
        Assert.True(quality.RayTracedGlobalIllumination);

        var warned = false;
        var log = new List<string>();
        bool Decide(bool scene, RayTracedEffectMode mode, bool tier, bool supported) =>
            RayTracedEffectPolicy.Decide(scene, mode, tier, supported, ref warned, log.Add, "keeps the image-based ambient");
        var auto = new RayTracedGlobalIllumination().Mode;
        Assert.False(Decide(scene: false, auto, tiers["Ultra"].RayTracedGlobalIllumination, true)); // the scene is off by default
        Assert.True(Decide(true, auto, tiers["Ultra"].RayTracedGlobalIllumination, true));
        Assert.False(Decide(true, auto, tiers["High"].RayTracedGlobalIllumination, true));
        Assert.True(Decide(true, RayTracedEffectMode.On, tiers["Low"].RayTracedGlobalIllumination, true));
        Assert.Empty(log);
        Assert.False(Decide(true, RayTracedEffectMode.On, true, supported: false)); // SDL3, raylib, no ray queries
        Assert.False(Decide(true, RayTracedEffectMode.On, true, supported: false));
        Assert.Equal(["keeps the image-based ambient"], log); // one line
    }

    [Fact]
    public void The_volume_is_centred_on_the_anchor_in_whole_cells()
    {
        var counts = new ProbeCell(8, 4, 8);
        Assert.Equal(new ProbeCell(-4, -2, -4), ProbeVolume.OriginCell(Vector3.Zero, 2f, counts));
        Assert.Equal(new ProbeCell(-4, -2, -4), ProbeVolume.OriginCell(new Vector3(1.9f, 1.9f, 0.1f), 2f, counts)); // same cell
        Assert.Equal(new ProbeCell(-3, -2, -5), ProbeVolume.OriginCell(new Vector3(2.1f, 0, -0.1f), 2f, counts)); // one cell over, floor of negatives
        // The anchor lies between the middle probes: probe counts/2 stands at its cell's corner.
        var anchor = new Vector3(13.3f, 5.2f, -7.7f);
        var origin = ProbeVolume.OriginCell(anchor, 2f, counts);
        var middle = (origin.ToVector() + new Vector3(counts.X / 2, counts.Y / 2, counts.Z / 2)) * 2f;
        Assert.InRange(anchor.X - middle.X, 0f, 2f);
        Assert.InRange(anchor.Y - middle.Y, 0f, 2f);
        Assert.InRange(anchor.Z - middle.Z, 0f, 2f);
    }

    [Fact]
    public void Slots_are_toroidal_and_only_the_probes_that_wrap_start_again()
    {
        var counts = new ProbeCell(8, 4, 6);
        var origin = new ProbeCell(-3, 5, 100);
        // Every slot holds one world cell of the volume, and the cell's slot is the slot.
        var seen = new HashSet<ProbeCell>();
        for (var z = 0; z < counts.Z; z++)
            for (var y = 0; y < counts.Y; y++)
                for (var x = 0; x < counts.X; x++)
                {
                    var slot = new ProbeCell(x, y, z);
                    var cell = ProbeVolume.CellOf(slot, origin, counts);
                    Assert.InRange(cell.X - origin.X, 0, counts.X - 1);
                    Assert.InRange(cell.Y - origin.Y, 0, counts.Y - 1);
                    Assert.InRange(cell.Z - origin.Z, 0, counts.Z - 1);
                    Assert.Equal(slot, new ProbeCell(ProbeVolume.Slot(cell.X, counts.X), ProbeVolume.Slot(cell.Y, counts.Y), ProbeVolume.Slot(cell.Z, counts.Z)));
                    Assert.True(seen.Add(cell));
                }
        Assert.Equal(0, ProbeVolume.ResetCount(origin, origin, counts)); // standing still: no resets
        // One cell along +X: the slab that left on -X comes back on +X.
        var moved = origin with { X = origin.X + 1 };
        Assert.Equal(counts.Y * counts.Z, ProbeVolume.ResetCount(origin, moved, counts));
        var wrapped = new ProbeCell(ProbeVolume.Slot(origin.X, counts.X), 0, 0); // the slot of the old first column
        Assert.True(ProbeVolume.NeedsReset(wrapped, origin, moved, counts));
        Assert.Equal(origin.X + counts.X, ProbeVolume.CellOf(wrapped, moved, counts).X);
        Assert.False(ProbeVolume.NeedsReset(wrapped with { X = ProbeVolume.Slot(origin.X + 1, counts.X) }, origin, moved, counts));
        // Two cells back on Y and one on Z: the union of the slabs.
        var diagonal = new ProbeCell(origin.X, origin.Y - 2, origin.Z + 1);
        var expected = counts.X * counts.Y * counts.Z - counts.X * (counts.Y - 2) * (counts.Z - 1);
        Assert.Equal(expected, ProbeVolume.ResetCount(origin, diagonal, counts));
        // A jump further than the volume: everything.
        Assert.Equal(counts.X * counts.Y * counts.Z, ProbeVolume.ResetCount(origin, origin with { Z = origin.Z + 50 }, counts));
        Assert.Equal(3, ProbeVolume.Mod(-5, 8));
    }

    [Fact]
    public void The_atlases_hold_every_probe_in_rows_of_tiles()
    {
        Assert.Equal((32 * 8, 8), ProbeVolume.AtlasSize(32, ProbeVolume.IrradianceTile));
        var probes = 32 * 8 * 32;
        Assert.Equal(256, ProbeVolume.TilesPerRow(probes));
        Assert.Equal((256 * 8, 32 * 8), ProbeVolume.AtlasSize(probes, ProbeVolume.IrradianceTile));
        Assert.Equal((256 * 16, 32 * 16), ProbeVolume.AtlasSize(probes, ProbeVolume.VisibilityTile));
        Assert.Equal((16 * 64, probes / 16), ProbeVolume.RayTextureSize(probes, 64));
        Assert.Equal((3 * 8, 1), ProbeVolume.RayTextureSize(3, 8));
        var (w, h) = ProbeVolume.AtlasSize(64 * 64 * 64, ProbeVolume.VisibilityTile); // the most probes stays within 16384
        Assert.True(w <= 16384 && h <= 16384, $"{w}x{h}");
        var counts = new ProbeCell(5, 3, 4);
        var linear = new HashSet<int>();
        for (var z = 0; z < 4; z++)
            for (var y = 0; y < 3; y++)
                for (var x = 0; x < 5; x++)
                    Assert.True(linear.Add(ProbeVolume.Linear(new ProbeCell(x, y, z), counts)));
        Assert.Equal(Enumerable.Range(0, 60), linear.Order());
        Assert.Equal(1.5f * MathF.Sqrt(3f) * 2f, RayTracedFrame.VisibilityDistance(2f), 5);
    }

    [Theory]
    [InlineData(ProbeVolume.IrradianceTile)]
    [InlineData(ProbeVolume.VisibilityTile)]
    public void A_tiles_border_mirrors_the_octahedron_across_each_edge(int tile)
    {
        var last = tile - 1;
        var inner = tile - 2;
        Vector3 DirectionOf(int x, int y) => BrdfMath.OctDecode(new Vector2((x - 1 + 0.5f) / inner, (y - 1 + 0.5f) / inner));
        for (var y = 0; y < tile; y++)
            for (var x = 0; x < tile; x++)
            {
                var (sx, sy) = ProbeVolume.BorderSource(x, y, tile);
                Assert.InRange(sx, 1, last - 1);
                Assert.InRange(sy, 1, last - 1);
                if (x is > 0 && x < last && y is > 0 && y < last) Assert.Equal((x, y), (sx, sy));
            }
        // A border texel continues the map across its edge: the direction it holds is next to its inner neighbour's
        // (the octahedral fold), closer than the far side of the tile.
        for (var x = 1; x < last; x++)
        {
            var (sx, sy) = ProbeVolume.BorderSource(x, 0, tile);
            var held = DirectionOf(sx, sy);
            var neighbour = DirectionOf(x, 1);
            Assert.True(Vector3.Dot(held, neighbour) > Vector3.Dot(DirectionOf(x, last - 1), neighbour) - 1e-4f, $"{x}");
            Assert.Equal(ProbeVolume.BorderSource(x, 0, tile), (last - x, 1));
        }
        Assert.Equal((last - 1, last - 1), ProbeVolume.BorderSource(0, 0, tile));
        Assert.Equal((1, 1), ProbeVolume.BorderSource(last, last, tile));
        Assert.Equal((1, last - 1), ProbeVolume.BorderSource(last, 0, tile));
        Assert.Equal((1, last - 3), ProbeVolume.BorderSource(0, 3, tile));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(64)]
    [InlineData(256)]
    public void The_rays_are_spherical_fibonacci_directions_spread_evenly(int n)
    {
        var sum = Vector3.Zero;
        var up = 0;
        var directions = new List<Vector3>();
        for (var i = 0; i < n; i++)
        {
            var d = ProbeVolume.SphericalFibonacci(i, n);
            Assert.Equal(1f, d.Length(), 4);
            sum += d;
            if (d.Z > 0) up++;
            directions.Add(d);
        }
        Assert.True((sum / n).Length() < 0.1f, $"mean {sum / n}"); // no direction favoured
        Assert.Equal(n / 2, up); // half each side
        // No two rays coincide: the closest pair is about as far apart as an even spread allows.
        var closest = float.MaxValue;
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
                closest = Math.Min(closest, Vector3.Distance(directions[i], directions[j]));
        Assert.True(closest > 1.5f / MathF.Sqrt(n), $"closest {closest}");
    }

    [Fact]
    public void Each_frames_rotation_is_a_deterministic_unit_rotation_that_changes()
    {
        var a = ProbeVolume.RayRotation(10);
        Assert.Equal(a, ProbeVolume.RayRotation(10));
        Assert.Equal(1f, a.Length(), 5);
        Assert.NotEqual(a, ProbeVolume.RayRotation(11));
        // Over many frames a ray turns all around: its mean direction tends to zero.
        var mean = Vector3.Zero;
        for (var f = 0; f < 512; f++) mean += Vector3.Transform(Vector3.UnitY, ProbeVolume.RayRotation(f));
        Assert.True((mean / 512).Length() < 0.1f, $"mean {mean / 512}");
    }
}
