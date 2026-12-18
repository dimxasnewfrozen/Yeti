using System.Numerics;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Testing;

namespace Yeti.Tests.Streaming;

public class DayCycleTests
{
    [Fact]
    public void The_sun_rises_east_peaks_at_noon_and_sets_west()
    {
        var profile = new DayCycleProfile { SunriseHour = 6, SunsetHour = 18, SunriseAzimuth = 0, NoonElevation = 90 };
        AssertClose(Vector3.UnitX, DayCycle.TowardsSun(6, profile));     // rising at +X
        AssertClose(Vector3.UnitY, DayCycle.TowardsSun(12, profile));    // overhead
        AssertClose(-Vector3.UnitX, DayCycle.TowardsSun(18, profile));   // setting opposite
        AssertClose(-Vector3.UnitY, DayCycle.TowardsSun(0, profile));    // under the ground at midnight
        AssertClose(-Vector3.UnitY, DayCycle.TowardsSun(24, profile));   // wraps

        // The light travels away from the sun, and the elevation follows.
        var noon = DayCycle.Evaluate(profile, 12);
        AssertClose(-Vector3.UnitY, noon.SunDirection);
        Assert.Equal(90f, noon.SunElevation, 2);
        Assert.Equal(-90f, DayCycle.Evaluate(profile, 0).SunElevation, 2);
    }

    [Fact]
    public void Noon_elevation_azimuth_and_an_uneven_day()
    {
        var profile = new DayCycleProfile { SunriseHour = 5, SunsetHour = 21, SunriseAzimuth = 90, NoonElevation = 30 };
        // Azimuth 90°: rises at -Z.
        AssertClose(-Vector3.UnitZ, DayCycle.TowardsSun(5, profile));
        var noon = DayCycle.TowardsSun(13, profile); // halfway through a 16-hour day
        Assert.Equal(MathF.Sin(30 * MathF.PI / 180), noon.Y, 4);
        Assert.Equal(90f, DayCycle.SunAngle(13, 5, 21), 3);
        Assert.Equal(270f, DayCycle.SunAngle(1, 5, 21), 3); // halfway through the 8-hour night
        Assert.Equal(0f, DayCycle.SunAngle(5, 5, 21), 3);
    }

    [Fact]
    public void Gradients_interpolate_and_wrap_around_midnight()
    {
        var g = new DayCycleGradient(new ColorKey(22, new Color(0, 0, 0)), new ColorKey(2, new Color(200, 100, 40)), new ColorKey(12, new Color(255, 255, 255)));
        Assert.Equal(new Color(100, 50, 20), g.Evaluate(0)); // halfway from 22:00 to 02:00
        Assert.Equal(new Color(100, 50, 20), g.Evaluate(24));
        Assert.Equal(new Color(200, 100, 40), g.Evaluate(2));
        Assert.Equal(new Color(228, 178, 148), g.Evaluate(7)); // halfway from 02:00 to 12:00 (rounded)
        Assert.Equal(Color.White, new DayCycleGradient().Evaluate(5));

        var f = new DayCycleCurve(new FloatKey(6, 0), new FloatKey(12, 1), new FloatKey(18, 0));
        Assert.Equal(0.5f, f.Evaluate(9), 5);
        Assert.Equal(0f, f.Evaluate(3), 5); // 18 → 6 wraps over midnight, both 0
        Assert.Equal(1f, new DayCycleCurve(new FloatKey(4, 1)).Evaluate(20));
    }

    [Fact]
    public void Evaluate_reads_every_curve_and_allocates_nothing()
    {
        var profile = DayCycleProfile.CreateDefault();
        var noon = DayCycle.Evaluate(profile, 12);
        Assert.True(noon.SunIntensity > 0.9f);
        Assert.Equal(noon.SkyHorizon, noon.FogColor);
        Assert.Equal(0f, DayCycle.HorizonFade(-2f));
        Assert.Equal(1f, DayCycle.HorizonFade(10f));
        Assert.InRange(DayCycle.HorizonFade(0.5f), 0.1f, 0.9f);
        var flat = new DayCycleProfile { SunIntensity = new DayCycleCurve(new FloatKey(0, 1f)) }; // a curve that forgets the night
        Assert.Equal(0f, DayCycle.Evaluate(flat, 0).SunIntensity); // still no light from under the ground
        var night = DayCycle.Evaluate(profile, 0);
        Assert.Equal(0f, night.SunIntensity);
        Assert.True(night.SkyZenith.B < noon.SkyZenith.B);
        profile.FogFromHorizon = false;
        Assert.Null(DayCycle.Evaluate(profile, 12).FogColor);

        var hour = 0f;
        var sink = 0f;
        Action run = () =>
        {
            for (var i = 0; i < 100; i++) sink += DayCycle.Evaluate(profile, hour += 0.37f).SunIntensity;
        };
        run();
        var before = GC.GetAllocatedBytesForCurrentThread();
        run();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void LookRotation_points_local_minus_z_along_the_direction()
    {
        foreach (var d in new[] { new Vector3(1, -1, 0.3f), -Vector3.UnitY, Vector3.UnitY, new Vector3(0, 0, 1) })
        {
            var q = DayCycle.LookRotation(d);
            AssertClose(Vector3.Normalize(d), Vector3.Transform(-Vector3.UnitZ, q));
        }
    }

    [Fact]
    public void A_profile_round_trips_as_a_data_asset()
    {
        using var test = TestApp.Create();
        var data = test.Get<DataAssets>();
        using var stream = new MemoryStream();
        var original = DayCycleProfile.CreateDefault();
        original.NoonElevation = 42;
        data.Write(stream, typeof(DayCycleProfile), original);
        test.Files.Write("day.data.json", stream.ToArray());
        var loaded = data.Get(data.LoadNow<DayCycleProfile>("day.data.json"));
        Assert.Equal(42f, loaded.NoonElevation);
        Assert.Equal(original.SkyHorizon.Keys!.Length, loaded.SkyHorizon.Keys!.Length);
        Assert.Equal(DayCycle.Evaluate(original, 7.5f).SkyHorizon, DayCycle.Evaluate(loaded, 7.5f).SkyHorizon);
    }

    private static void AssertClose(Vector3 expected, Vector3 actual)
    {
        Assert.True(Vector3.Distance(expected, actual) < 1e-4f, $"expected {expected}, got {actual}");
    }
}
