using System.Numerics;
using Xunit;

namespace Showcase.Tests;

/// <summary>M22 S9: the Showcase's guided tour and golden presets are fixed data and math, so the same input always gives the same shot.</summary>
public class ShowcaseTests
{
    [Fact]
    public void The_tour_runs_night_to_dawn_in_time_order()
    {
        var keys = TourPath.Keys;
        for (var i = 1; i < keys.Length; i++)
        {
            Assert.True(keys[i].Time > keys[i - 1].Time, $"key {i} is out of order");
            Assert.True(keys[i].Day >= keys[i - 1].Day, $"key {i} turns the clock back");
        }
        Assert.Equal(0f, keys[0].Time);
        Assert.InRange(TourPath.Sample(0f).Day, 0f, 0.15f);   // starts at night (21:00..22:48)
        Assert.InRange(TourPath.Sample(TourPath.Duration).Day, 0.8f, 0.9f); // ends after sunrise
        Assert.Contains(keys, k => k.Walk); // the meadow walk bends the grass
    }

    [Fact]
    public void The_tour_passes_through_its_keys_and_is_deterministic()
    {
        foreach (var key in TourPath.Keys)
        {
            var at = TourPath.Sample(key.Time);
            Assert.True(Vector3.Distance(key.Eye, at.Eye) < 1e-3f, $"eye at {key.Time}s");
            Assert.True(Vector3.Distance(key.Target, at.Target) < 1e-3f, $"target at {key.Time}s");
            Assert.Equal(key.Day, at.Day, 5);
        }
        for (var t = 0f; t <= TourPath.Duration; t += 0.37f)
            Assert.Equal(TourPath.Sample(t), TourPath.Sample(t));
        Assert.Equal(TourPath.Sample(TourPath.Duration), TourPath.Sample(TourPath.Duration + 10f)); // clamped at the end
        Assert.Equal(TourPath.Sample(0f).Eye, TourPath.Sample(-1f).Eye);
    }

    [Fact]
    public void The_tour_moves_smoothly()
    {
        // No jumps: 1/60 s apart, the camera moves less than a meter and the slider barely at all.
        var previous = TourPath.Sample(0f);
        for (var frame = 1; frame <= TourPath.Duration * 60; frame++)
        {
            var now = TourPath.Sample(frame / 60f);
            Assert.True(Vector3.Distance(previous.Eye, now.Eye) < 1f, $"eye jumps at frame {frame}");
            Assert.True(MathF.Abs(previous.Day - now.Day) < 0.01f, $"time of day jumps at frame {frame}");
            previous = now;
        }
    }

    [Fact]
    public void Look_turns_yaw_and_pitch_like_the_fly_camera()
    {
        // Yaw 0 looks down -Z; positive yaw turns left, towards -X (Quaternion.CreateFromYawPitchRoll).
        var (yaw, pitch) = TourPath.Look(Vector3.Zero, new Vector3(0, 0, -5));
        Assert.Equal(0f, yaw, 5);
        Assert.Equal(0f, pitch, 5);
        (yaw, pitch) = TourPath.Look(Vector3.Zero, new Vector3(-3, 3, 0));
        var forward = Vector3.Transform(-Vector3.UnitZ, Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0f));
        Assert.True(Vector3.Distance(Vector3.Normalize(new Vector3(-3, 3, 0)), forward) < 1e-4f);
        Assert.Equal((0f, 0f), TourPath.Look(Vector3.One, Vector3.One));
    }

    [Fact]
    public void Golden_presets_are_the_three_fixed_shots()
    {
        Assert.Equal(["night", "dawn", "rain"], GoldenPreset.All.Select(p => p.Name));
        var night = GoldenPreset.Parse("night");
        Assert.Equal(new GoldenPreset("night", 23f, "huts", false, 600, 120), night);
        Assert.Equal("showcase-night.png", night.Screenshot);
        Assert.Same(GoldenPreset.Parse("DAWN"), GoldenPreset.Parse("dawn"));
        Assert.True(GoldenPreset.Parse("rain").Rain);
        Assert.False(GoldenPreset.Parse("dawn").Rain);
        Assert.Equal(GoldenPreset.All.Length, GoldenPreset.All.Select(p => (p.Hour, p.View, p.Rain)).Distinct().Count());
        Assert.Throws<ArgumentException>(() => GoldenPreset.Parse("noon"));
    }
}
