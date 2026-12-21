using System.Text;
using Yeti.Audio;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Persistence;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>M21 SR3: graphics and audio settings applied on the null backend, restart reporting and the backend guard.</summary>
public class SettingsApplyTests
{
    private static App NewApp(MemorySaveStorage storage, GraphicsSettingsPlugin? graphics = null, WindowConfig? config = null, NullBackend? backend = null)
    {
        var app = new App(new AppConfig { Name = "SettingsTest", SaveStorage = storage });
        app.AddPlugin(graphics ?? new GraphicsSettingsPlugin())
            .AddPlugin(new AudioSettingsPlugin())
            .AddPlugin(new ClientPlugin((config ?? new WindowConfig()) with { Backend = backend ?? new NullBackend() }));
        return app;
    }

    private static void RunFrames(App app, int frames, Action<int>? each = null)
    {
        var frame = 0;
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            frame++;
            each?.Invoke(frame);
            if (frame >= frames) app.RequestExit();
        }));
        app.Run();
    }

    private static void Save(MemorySaveStorage storage, string key, string json) => storage.Write(key, Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Defaults_change_nothing_and_save_nothing()
    {
        var storage = new MemorySaveStorage();
        var backend = new NullBackend();
        var app = NewApp(storage, backend: backend);
        RunFrames(app, 2);
        Assert.Equal(new WindowOptions("SettingsTest", 1280, 720, true, true, 4, false, true, false), backend.Platform!.Surface.Created);
        Assert.Equal("High", app.Resources.Get<QualityTiers>().Current.Name);
        Assert.Empty(app.Resources.Get<GraphicsSettingsState>().PendingRestart());
        app.Resources.Get<Settings<GraphicsSettings>>().Save();
        Assert.Equal("{}", Encoding.UTF8.GetString(storage.TryRead(GraphicsSettings.DefaultKey, out var b) ? b : []).Replace(" ", "").Replace("\n", "").Replace("\r", ""));
    }

    [Fact]
    public void Saved_settings_shape_the_window_before_it_opens()
    {
        var storage = new MemorySaveStorage();
        Save(storage, GraphicsSettings.DefaultKey, """{ "Width": 1600, "Height": 900, "Mode": "Borderless", "VSync": false, "TargetFps": 90, "MsaaSamples": 0, "Quality": "Low" }""");
        var backend = new NullBackend();
        var app = NewApp(storage, backend: backend);
        RunFrames(app, 3);

        var surface = backend.Platform!.Surface;
        Assert.Equal(new WindowOptions("SettingsTest", 1600, 900, true, false, 0, false, false, false), surface.Created);
        Assert.Equal(WindowMode.Borderless, surface.LastRequest.Mode);
        Assert.Equal(90, surface.LastRequest.TargetFps);
        Assert.False(surface.LastRequest.VSync);
        Assert.Equal("Low", app.Resources.Get<QualityTiers>().Current.Name);
        var quality = app.Resources.Get<RenderQuality>();
        Assert.False(quality.Ssao);
        Assert.Equal(1024, quality.MaxShadowResolution);
        Assert.Empty(app.Resources.Get<GraphicsSettingsState>().PendingRestart());
    }

    [Fact]
    public void Changes_apply_live_and_msaa_and_backend_report_a_restart()
    {
        var storage = new MemorySaveStorage();
        var backend = new NullBackend();
        var app = NewApp(storage, backend: backend);
        var settings = app.Resources.Get<Settings<GraphicsSettings>>();
        var state = app.Resources.Get<GraphicsSettingsState>();
        IReadOnlyList<string>? pending = null;
        RunFrames(app, 5, frame =>
        {
            if (frame != 2) return;
            settings.Value.VSync = false;
            settings.Value.Mode = WindowDisplayMode.Exclusive;
            settings.Value.Width = 1024;
            settings.Value.Height = 768;
            settings.Value.Quality = "Ultra";
            settings.Value.MsaaSamples = 8;
            settings.Value.Backend = "raylib";
            settings.NotifyChanged(); // a preview: applied, not saved
            pending = state.PendingRestart();
        });

        var surface = backend.Platform!.Surface;
        Assert.False(surface.LastRequest.VSync);
        Assert.Equal(WindowMode.Exclusive, surface.LastRequest.Mode);
        Assert.Equal("Ultra", app.Resources.Get<QualityTiers>().Current.Name);
        Assert.Equal(["MsaaSamples", "Backend"], pending);
        Assert.Equal(4, state.LaunchedMsaaSamples);
        Assert.Equal("null", state.LaunchedBackend);
        Assert.False(storage.Exists(GraphicsSettings.DefaultKey));
    }

    [Fact]
    public void The_settings_pick_a_registered_backend_and_clear_the_guard_after_a_frame()
    {
        var storage = new MemorySaveStorage();
        Save(storage, GraphicsSettings.DefaultKey, """{ "Backend": "null" }""");
        var backend = new NullBackend();
        var plugin = new GraphicsSettingsPlugin { Backends = { ["null"] = () => backend } };
        var app = new App(new AppConfig { Name = "SettingsTest", SaveStorage = storage });
        app.AddPlugin(plugin).AddPlugin(new ClientPlugin()); // the game's own default is raylib
        Assert.IsType<NullPlatform>(app.Resources.Get<IPlatform>());
        Assert.True(storage.Exists(GraphicsSettingsPlugin.PendingMarkerKey)); // written before the window opens

        var seen = new List<bool>();
        RunFrames(app, 3, _ => seen.Add(storage.Exists(GraphicsSettingsPlugin.PendingMarkerKey)));
        Assert.Equal([true, false, false], seen); // gone once the first frame was presented
        Assert.Empty(app.Resources.Get<GraphicsSettingsState>().PendingRestart());
    }

    [Fact]
    public void A_backend_that_never_presented_falls_back_to_the_default_and_clears_the_setting()
    {
        var storage = new MemorySaveStorage();
        Save(storage, GraphicsSettings.DefaultKey, """{ "Backend": "null", "VSync": false }""");
        Save(storage, GraphicsSettingsPlugin.PendingMarkerKey, "null"); // the last launch crashed before its first frame
        var plugin = new GraphicsSettingsPlugin { Backends = { ["null"] = () => new NullBackend() } };
        var app = new App(new AppConfig { Name = "SettingsTest", SaveStorage = storage });
        app.AddPlugin(plugin).AddPlugin(new ClientPlugin()); // building opens no window

        Assert.Equal(Yeti.Graphics.ClientBackends.Default, app.Resources.Get<IPlatform>().Name); // the game's default (M23b: native Vulkan)
        var state = app.Resources.Get<GraphicsSettingsState>();
        Assert.Equal("null", state.BackendFallback);
        Assert.Null(state.Settings.Value.Backend);
        Assert.False(state.Settings.Value.VSync); // the rest of the player's settings stay
        Assert.False(storage.Exists(GraphicsSettingsPlugin.PendingMarkerKey));
        Assert.DoesNotContain("Backend", Encoding.UTF8.GetString(storage.TryRead(GraphicsSettings.DefaultKey, out var b) ? b : []));
    }

    [Fact]
    public void An_unknown_backend_name_is_ignored()
    {
        var storage = new MemorySaveStorage();
        Save(storage, GraphicsSettings.DefaultKey, """{ "Backend": "vulkan9000" }""");
        var app = NewApp(storage);
        Assert.IsType<NullPlatform>(app.Resources.Get<IPlatform>());
        Assert.False(storage.Exists(GraphicsSettingsPlugin.PendingMarkerKey));
    }

    [Fact]
    public void Plugin_added_after_the_client_still_applies_live_settings()
    {
        var storage = new MemorySaveStorage();
        Save(storage, GraphicsSettings.DefaultKey, """{ "VSync": false, "MsaaSamples": 2 }""");
        var backend = new NullBackend();
        var app = new App(new AppConfig { Name = "SettingsTest", SaveStorage = storage });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = backend })).AddPlugin(new GraphicsSettingsPlugin());
        RunFrames(app, 2);
        Assert.Equal(4, backend.Platform!.Surface.Created!.Value.MsaaSamples); // too late for MSAA
        Assert.False(backend.Platform.Surface.LastRequest.VSync);
        Assert.Equal(["MsaaSamples"], app.Resources.Get<GraphicsSettingsState>().PendingRestart());
    }

    [Fact]
    public void Quality_caps_shadows_and_thin_scatter_without_touching_the_game_settings()
    {
        var quality = new RenderQuality();
        var shadows = new ShadowSettings { Resolution = 4096, LocalResolution = 2048, Cascades = 4, Distance = 100 };
        Assert.Equal(shadows, quality.Cap(shadows));
        quality.Apply(QualityTiers.Defaults[0]); // Low
        var capped = quality.Cap(shadows);
        Assert.Equal((1024, 1024, 2, 50f), (capped.Resolution, capped.LocalResolution, capped.Cascades, capped.Distance));
        Assert.Equal(4096, shadows.Resolution);

        var kept = Enumerable.Range(0, 10_000).Count(i => RenderQuality.KeepInstance(i, 0.5f));
        Assert.InRange(kept, 4_800, 5_200);
        Assert.True(RenderQuality.KeepInstance(7, 1f));
        Assert.False(RenderQuality.KeepInstance(7, 0f));

        var tiers = new QualityTiers();
        Assert.False(tiers.Set("Nope")); // unknown: the default tier
        Assert.Equal("High", tiers.Current.Name);
    }

    [Fact]
    public void Audio_settings_apply_at_the_first_frame_and_live()
    {
        var storage = new MemorySaveStorage();
        Save(storage, AudioSettings.DefaultKey, """{ "Volume": { "Music": 0.25, "Voice": 0.5 }, "Muted": { "Sfx": true } }""");
        var app = NewApp(storage);
        app.OnStartup(a => a.Resources.Get<AudioPlayer>().CreateBus("Voice"));
        var settings = app.Resources.Get<Settings<AudioSettings>>();
        Assert.Equal(1f, settings.Value.GetVolume("Master")); // kept from the defaults
        RunFrames(app, 3, frame =>
        {
            if (frame != 2) return;
            settings.Value.Volume["Master"] = 0.5f;
            settings.NotifyChanged();
        });
        var audio = app.Resources.Get<AudioPlayer>();
        Assert.True(audio.TryGetBus("Voice", out var voice));
        Assert.Equal(0.25f, audio.GetBusVolume(AudioBus.Music));
        Assert.Equal(0.5f, audio.GetBusVolume(voice));
        Assert.True(audio.IsBusMuted(AudioBus.Sfx));
        Assert.Equal(0.5f, audio.GetBusVolume(AudioBus.Master));
    }

    [Fact]
    public void WindowConfig_With_lays_the_settings_over_the_config()
    {
        var config = new WindowConfig { Width = 800, Height = 600, VSync = true, MsaaSamples = 4 };
        Assert.Same(config, config.With(null));
        var with = config.With(new GraphicsSettings { Mode = WindowDisplayMode.Exclusive, MsaaSamples = 8, Monitor = 1 });
        Assert.Equal((800, 600, true), (with.Width, with.Height, with.ScaleWithDpi));
        Assert.True(with.Fullscreen);
        Assert.Equal(FullscreenMode.Exclusive, with.FullscreenMode);
        Assert.Equal(8, with.MsaaSamples);
        Assert.Equal(1, with.Monitor);
        var sized = config.With(new GraphicsSettings { Width = 1920, Height = 1080 });
        Assert.Equal((1920, 1080, false), (sized.Width, sized.Height, sized.ScaleWithDpi));
        Assert.Equal([(1280, 720), (1280, 800), (1366, 768), (1440, 900), (1600, 900), (1680, 1050), (1920, 1080)],
            GraphicsSettings.CommonResolutions(1920, 1080));
    }
}
