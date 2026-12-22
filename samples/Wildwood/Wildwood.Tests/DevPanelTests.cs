using Wildwood.Client;
using Xunit;
using Yeti;
using Yeti.Atmosphere;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Testing;

namespace Wildwood.Tests;

/// <summary>
/// The developer panel's command line, its overrides on the level's look and Reset, and the golden shots' data. The
/// client's pure files are linked in: no window, no GPU.
/// </summary>
public class DevPanelTests
{
    [Fact]
    public void WithoutFlagsNothingIsAskedFor()
    {
        var options = DevOptions.Parse(["--smoke-flow", "--window", "1280x720"]);
        Assert.Null(options.Hour);
        Assert.Null(options.Golden);
        Assert.Null(options.Measure);
        Assert.False(options.Panel);
        Assert.False(options.BuildMeshlets);
        var look = new DevLook();
        look.Apply(options);
        Assert.False(look.Changed);
    }

    [Fact]
    public void TheFlagsAreRead()
    {
        var options = DevOptions.Parse(["--hour", "17.5", "--vrs", "on", "--meshlets", "off", "--pan", "-0.5", "--frame-times", "300", "--measure", "rt-ao", "--golden", "Night"]);
        Assert.Equal(17.5f, options.Hour);
        Assert.True(options.Vrs);
        Assert.False(options.Meshlets);
        Assert.True(options.BuildMeshlets);
        Assert.Equal(-0.5f, options.Pan);
        Assert.Equal(300, options.FrameTimes);
        Assert.Equal(Feature.RtOcclusion, options.Measure);
        Assert.Equal("night", options.Golden);
    }

    [Theory]
    [InlineData("on", true, true, true, true)]
    [InlineData("off", false, false, false, false)]
    [InlineData("shadows", true, false, false, false)]
    [InlineData("ao,reflections", false, true, true, false)]
    [InlineData("gi", false, false, false, true)]
    public void RayTracingTakesOnOffOrAList(string value, bool shadows, bool ao, bool reflections, bool gi)
    {
        var options = DevOptions.Parse(["--rt", value]);
        Assert.Equal((shadows, ao, reflections, gi), (options.RtShadows, options.RtOcclusion, options.RtReflections, options.RtGi));
    }

    [Theory]
    [InlineData("--golden", "dawn")]
    [InlineData("--measure", "magic")]
    [InlineData("--rt", "shadows,water")]
    [InlineData("--vrs", "maybe")]
    [InlineData("--frame-times", "0")]
    [InlineData("--hour", "noon")]
    public void AValueAFlagDoesNotTakeIsAnError(string flag, string value) => Assert.Throws<ArgumentException>(() => DevOptions.Parse([flag, value]));

    [Fact]
    public void AFlagWithoutItsValueIsAnError() => Assert.Throws<ArgumentException>(() => DevOptions.Parse(["--measure"]));

    [Fact]
    public void EveryFeatureHasItsRowInOrderAndItsOwnMeasureName()
    {
        Assert.Equal(Enum.GetValues<Feature>(), Features.Rows.Select(r => r.Feature));
        Assert.All(Features.Rows, r => Assert.Equal(r.Feature, Features.Find(r.Id)));
        Assert.All(Features.Rows, r => Assert.NotEmpty(r.ProbePasses));
    }

    [Fact]
    public void ACellShowsTheActiveSideMeasuredAndTheOtherSidesLastTime()
    {
        var row = Features.Rows[(int)Feature.RtOcclusion];
        Assert.Equal("0.800 | GTAO 0.500", Features.Cell(row, on: true, 0.8, double.NaN, 0.5));
        Assert.Equal("- | GTAO 0.500", Features.Cell(row, on: false, 0.5, double.NaN, double.NaN));
        Assert.Equal("off (0.300)", Features.Cell(Features.Rows[(int)Feature.Taa], on: false, double.NaN, 0.3, double.NaN));
        Assert.Equal("in camera pass", Features.Cell(Features.Rows[(int)Feature.Haze], on: true, double.NaN, double.NaN, double.NaN));
    }

    /// <summary>Switching everything and pressing Reset gives back the level's own look, field for field.</summary>
    [Fact]
    public void ResetReturnsToTheLevelsAuthoredLook()
    {
        using var t = Level();
        var look = Authored(t);
        var (post, air) = (look.Authored.Post, look.Authored.Look);
        Assert.Equal(ToneMapper.AcesFitted, post.ToneMapping.Mode); // the real level, not a default
        Assert.Equal(post, look.Post());
        Assert.Equal(air, look.Air(air));

        var before = Enum.GetValues<Feature>().Select(f => look[f]).ToArray();
        foreach (var feature in Enum.GetValues<Feature>()) look[feature] = !look[feature];
        (look.Curve, look.Anisotropy, look.Tier, look.Hour) = (ToneMapper.AgX, 1, "Low", 22f);
        Assert.True(look.Changed);
        Assert.NotEqual(post, look.Post());
        Assert.NotEqual(air, look.Air(air));
        Assert.Equal(before.Select(on => !on), Enum.GetValues<Feature>().Select(f => look[f]));

        look.Reset();
        Assert.False(look.Changed);
        Assert.Equal(post, look.Post());
        Assert.Equal(air, look.Air(air));
        Assert.Equal(before, Enum.GetValues<Feature>().Select(f => look[f]));
    }

    [Fact]
    public void AnOverrideChangesOnlyItsFeature()
    {
        using var t = Level();
        var look = Authored(t);
        var expected = look.Authored.Post;
        expected.Bloom.Enabled = !expected.Bloom.Enabled;
        look[Feature.Bloom] = expected.Bloom.Enabled;
        Assert.Equal(expected, look.Post());
        Assert.False(look.ChangesRayTracing);
        look[Feature.RtGi] = true;
        Assert.True(look.ChangesRayTracing);

        // Traced reflections stand in for the screen-space ones, which this level has off.
        Assert.False(look.Post().ScreenSpaceReflections.Enabled);
        look[Feature.RtReflections] = true;
        Assert.True(look.Post().ScreenSpaceReflections.Enabled);
        Assert.False(look[Feature.Ssr]);
    }

    [Fact]
    public void EveryGoldenShotHasOneCameraInItsData()
    {
        using var t = Level();
        foreach (var name in DevOptions.Goldens)
        {
            var scenes = t.Get<Scenes>();
            var scene = scenes.Load(DevOptions.GoldenPath(name));
            var roots = new Entity[scenes.Get(scene).RootCount];
            scenes.SpawnAll(scene, t.World, roots);
            var shot = Assert.Single(t.All<GoldenShot>());
            Assert.InRange(shot.Get<GoldenShot>().FieldOfView, 20f, 90f);
            foreach (var root in roots) root.DeleteTree();
        }
    }

    /// <summary>The running system: overrides reach the camera, the clock and the engine's resources, and Reset puts every one back.</summary>
    [Fact]
    public void ResetPutsTheLevelsComponentsAndTheEnginesResourcesBack()
    {
        using var t = Level();
        var look = new DevLook();
        var (rt, vrs, meshlets) = (t.App.Resources.Insert(new RayTracing()), t.App.Resources.Insert(new VariableRateShading()), t.App.Resources.Insert(new MeshletRendering()));
        var (wind, foliage) = (t.App.Resources.Insert(new Wind { Strength = 0.7f }), t.App.Resources.Insert(new FoliageSettings { WindStrength = 0.3f }));
        var (lighting, quality) = (t.App.Resources.Insert(new Lighting()), t.App.Resources.Insert(new RenderQuality { Anisotropy = 6 }));
        t.App.AddSystem(Phase.Update, new DevLookSystem(look));
        PostProcess Post() => Assert.Single(t.All<PostProcess>()).Get<PostProcess>();
        float Hours() => Assert.Single(t.All<TimeOfDay>()).Get<TimeOfDay>().Hours;
        object State() => (Post(), Hours(), (rt.Mode, rt.Shadows.Mode, rt.AmbientOcclusion.Mode, rt.Reflections.Mode, rt.GlobalIllumination.Mode), vrs.Mode, meshlets.Mode,
            (wind.Strength, foliage.WindStrength, foliage.GustStrength, foliage.HiZCulling), (lighting.Ibl.Enabled, lighting.Model, quality.Anisotropy));

        var level = State();
        t.Step();
        Assert.Equal(level, State()); // nothing overridden, nothing written

        foreach (var feature in Enum.GetValues<Feature>()) look[feature] = !look[feature];
        (look.Curve, look.Anisotropy, look.Hour) = (ToneMapper.AgX, 1, 22f);
        t.Step();
        Assert.Equal((22f, ToneMapper.AgX, 1), (Hours(), Post().ToneMapping.Mode, quality.Anisotropy));
        Assert.Equal((RayTracingMode.Auto, RayTracedEffectMode.On), (rt.Mode, rt.GlobalIllumination.Mode));
        Assert.Equal((0f, 0f, false, LightingModel.Classic), (wind.Strength, foliage.WindStrength, foliage.HiZCulling, lighting.Model));

        look.Reset();
        t.Step();
        Assert.Equal(level, State());
    }

    private static TestApp Level()
    {
        var t = TestApp.Create(new TestAppOptions { AssetDirectory = WildwoodTests.Assets, HotReload = false }, app => app.AddPlugin(new HuntPlugin()));
        t.StepFixed(1);
        return t;
    }

    /// <summary>The panel's overrides over the real level's camera, look and clock.</summary>
    private static DevLook Authored(TestApp t)
    {
        var look = new DevLook();
        look.Authored.Post = Assert.Single(t.All<PostProcess>()).Get<PostProcess>();
        look.Authored.Look = Assert.Single(t.All<ForestLook>()).Get<ForestLook>();
        look.Authored.Hours = Assert.Single(t.All<TimeOfDay>()).Get<TimeOfDay>().Hours;
        (look.Authored.Ibl, look.Authored.Model, look.Authored.HiZ, look.Authored.Wind) = (true, LightingModel.Pbr, true, 1f);
        return look;
    }
}
