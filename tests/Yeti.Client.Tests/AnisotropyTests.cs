using System.Text;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Persistence;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// Anisotropic texture filtering (M24): the quality tiers' levels, the player's override, which samplers get it, and
/// the level following the settings live.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class AnisotropyTests
{
    [Fact]
    public void The_default_tiers_filter_more_anisotropically_as_they_go_up()
    {
        var levels = QualityTiers.Defaults.ToDictionary(t => t.Name, t => t.Anisotropy);
        Assert.Equal(new Dictionary<string, int> { ["Low"] = 2, ["Medium"] = 4, ["High"] = 8, ["Ultra"] = 16 }, levels);
        Assert.Equal(8, new QualityTier("Custom").Anisotropy);
        Assert.Equal(8, RenderQuality.DefaultAnisotropy);

        var quality = new RenderQuality();
        Assert.Equal(8, quality.Anisotropy);
        quality.Apply(QualityTiers.Defaults[0]);
        Assert.Equal(2, quality.Anisotropy);
        quality.Reset();
        Assert.Equal(8, quality.Anisotropy);
        quality.Anisotropy = 64;
        Assert.Equal(16, quality.AnisotropyLevel);
        quality.Anisotropy = 0;
        Assert.Equal(1, quality.AnisotropyLevel);
    }

    [Fact]
    public void Only_mipmapped_linear_tiling_colour_lookups_are_filtered_anisotropically()
    {
        var previous = GpuInterop.Anisotropy;
        try
        {
            GpuInterop.Anisotropy = 8;
            Assert.Equal(8, GpuInterop.TiledTrilinear.MaxAnisotropy); // terrain layers
            Assert.Equal(8, GpuInterop.Anisotropic(new SamplerDesc(MipFilter: MipFilter.Nearest, WrapU: WrapMode.Mirror)).MaxAnisotropy);
            Assert.Equal(1, GpuInterop.Anisotropic(new SamplerDesc()).MaxAnisotropy); // no mipmaps: UI, fonts, post-processing
            Assert.Equal(1, GpuInterop.Anisotropic(new SamplerDesc(Filter.Nearest, Filter.Nearest, MipFilter.Nearest)).MaxAnisotropy); // point (pixel art)
            Assert.Equal(1, GpuInterop.Anisotropic(SamplerDesc.TiledTrilinear with { WrapV = WrapMode.Clamp }).MaxAnisotropy); // clamped lookups, LUTs, atlases
            Assert.Equal(1, GpuInterop.Anisotropic(SamplerDesc.TiledTrilinear with { Compare = CompareOp.LessEqual }).MaxAnisotropy); // shadow maps
            Assert.Equal(1, GpuInterop.Anisotropic(SamplerDesc.TiledTrilinear with { MaxAnisotropy = 4 } with { MipFilter = MipFilter.None }).MaxAnisotropy);
            GpuInterop.Anisotropy = 1;
            Assert.Equal(1, GpuInterop.TiledTrilinear.MaxAnisotropy);
        }
        finally
        {
            GpuInterop.Anisotropy = previous;
        }
    }

    [Fact]
    public void The_players_setting_overrides_the_tier_and_applies_live()
    {
        var storage = new MemorySaveStorage();
        storage.Write(GraphicsSettings.DefaultKey, Encoding.UTF8.GetBytes("""{ "Quality": "Ultra", "Anisotropy": 2 }"""));
        var app = new App(new AppConfig { Name = "AnisotropyTest", SaveStorage = storage });
        app.AddPlugin(new GraphicsSettingsPlugin()).AddPlugin(new ClientPlugin(new WindowConfig { Backend = new NullBackend() }));
        var settings = app.Resources.Get<Settings<GraphicsSettings>>();
        var quality = app.Resources.Get<RenderQuality>();
        var tiers = app.Resources.Get<QualityTiers>();
        var seen = new List<int>();
        var frame = 0;
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            frame++;
            seen.Add(quality.Anisotropy);
            if (frame == 1) { settings.Value.Anisotropy = null; settings.NotifyChanged(); } // back to the tier's (Ultra: 16)
            if (frame == 2) tiers.Set("Low"); // the game changing the tier: the tier's own level
            if (frame == 3) { settings.Value.Anisotropy = 4; settings.NotifyChanged(); } // the player's again, over Low
            if (frame == 4) tiers.Set("High"); // the player's value survives a tier change
            if (frame >= 5) app.RequestExit();
        }));
        app.Run();

        Assert.Equal([2, 16, 2, 4, 4], seen); // settings apply in PostUpdate: seen the next frame
    }

    [Fact]
    public void The_device_level_follows_render_quality_each_frame()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var quality = new RenderQuality { Anisotropy = 4 };
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            Assert.Equal(1, GpuInterop.Anisotropy); // a device starts with none
            using var app = TestApp.Create(a => a.AddSystem(Phase.First, new AnisotropySystem(quality, new Textures(window, a.Resources.Get<Yeti.Assets.AssetServer>()))));
            app.Step();
            Assert.Equal(4, GpuInterop.Anisotropy);
            quality.Anisotropy = 32;
            app.Step();
            Assert.Equal(16, GpuInterop.Anisotropy);
            Assert.Equal(16, GpuInterop.TiledTrilinear.MaxAnisotropy);
            quality.Anisotropy = 1;
            app.Step();
            Assert.Equal(1, GpuInterop.TiledTrilinear.MaxAnisotropy);
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }
}
