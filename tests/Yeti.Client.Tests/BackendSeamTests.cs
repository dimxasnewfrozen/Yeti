using Yeti.Backend;
using Yeti.Backend.Raylib;
using Yeti.Client.Input;
using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S1 (D-073): backend selection through <see cref="WindowConfig.Backend"/>, and the platform seam: the null
/// backend runs a real <see cref="ClientPlugin"/> app headlessly through <see cref="ClientRunner"/>.
/// </summary>
public class BackendSeamTests
{
    [Fact]
    public void No_backend_means_the_default_backend_with_the_input_plugin()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin()); // building opens no window and starts no SDL

        // M23b B0a (D-077 Q4): native Vulkan, else SDL3, else raylib, as this machine allows (never native on macOS).
        var platform = app.Resources.Get<IPlatform>();
        Assert.Contains(platform.Name, new[] { "vulkan", "sdl3", "raylib" });
        if (OperatingSystem.IsMacOS()) Assert.NotEqual("vulkan", platform.Name);
        Assert.Equal(Yeti.Graphics.ClientBackends.Default, platform.Name);
        Assert.Same(platform, Assert.IsType<ClientRunner>(app.Runner).Platform);
        Assert.True(app.HasPlugin<InputBackendPlugin>());
    }

    [Fact]
    public void RaylibBackend_Create_picks_raylib_on_request()
    {
        var backend = RaylibBackend.Create();
        Assert.Equal("raylib", backend.Name);
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = backend }));
        Assert.IsType<RaylibPlatform>(app.Resources.Get<IPlatform>());
        Assert.True(app.HasPlugin<InputBackendPlugin>());
    }

    [Fact]
    public void Another_backend_gets_the_same_input_plugin()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = new NullBackend() }));
        Assert.True(app.HasPlugin<InputBackendPlugin>());
        Assert.IsType<NullPlatform>(app.Resources.Get<IPlatform>());
    }

    [Fact]
    public void A_device_that_cannot_be_created_closes_the_window_and_shuts_the_platform_down()
    {
        var backend = new NullBackend(new NullPlatformOptions { FailDevice = true });
        var app = new App(new AppConfig { Name = "NoDevice" });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = backend }));
        Assert.Throws<InvalidOperationException>(app.Run);
        Assert.True(backend.Platform!.Surface.Closed);
        Assert.True(backend.Platform.Disposed);
    }

    [Fact]
    public void Null_backend_runs_a_client_app_headlessly()
    {
        var backend = new NullBackend(new NullPlatformOptions { Size = (800, 600), FrameStep = 0.02 });
        var app = new App(new AppConfig { Name = "Seam" });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 640, Height = 360, VSync = false, TargetFps = 30, Backend = backend }));
        var platform = backend.Platform!;
        var window = app.Resources.Get<Window>();
        var jump = app.Resources.Get<InputActions>().Button("jump").Bind(Key.Space);

        // Scripted input: Space goes down on frame 3 and stays down.
        var frame = 0;
        platform.ScriptedInput.Script = devices => devices.SetKey(Key.Space, frame >= 3);
        var pressedOn = new List<int>();
        var sizes = new List<(int, int)>();
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            if (jump.WasPressed) pressedOn.Add(frame);
            sizes.Add((window.Width, window.Height));
            if (frame == 4) window.Fullscreen = true;     // applied at the start of the next frame
            if (frame == 6) window.Screenshot("never.png"); // no GPU: skipped, logged
            if (frame == 9) app.RequestExit();
        }));
        app.AddSystem(Phase.First, new Yeti.Systems.ActionSystem(() => frame++), SystemOrder.Engine - 10); // before the input poll

        app.Run();

        // The runner opened, drove and closed the null window.
        var surface = platform.Surface;
        Assert.Equal(new WindowOptions("Seam", 640, 360, true, false, 4, false, true, false), surface.Created);
        Assert.True(surface.Shown);
        Assert.True(surface.Closed);
        Assert.True(platform.Disposed);
        Assert.False(window.IsOpen); // no GPU, and closed

        // Nine frames: begun and ended, input polled each frame, Window sampled from the surface.
        Assert.Equal(9, app.Time.Frame);
        Assert.Equal(9, platform.FramesBegun);
        Assert.Equal(9, platform.FramesEnded);
        Assert.Equal(9, platform.ScriptedInput.Polls);
        Assert.All(sizes, s => Assert.Equal((800, 600), s));
        Assert.Equal([3], pressedOn);

        // Time comes from the platform clock: the first frame's delta is 0, then one FrameStep per frame.
        Assert.Equal(8 * 0.02, app.Time.RealElapsed, 9);

        // Window settings reach the surface as requests (one when shown, then one per frame).
        Assert.Equal(10, surface.Requests);
        Assert.Equal(WindowMode.Borderless, surface.LastRequest.Mode);
        Assert.False(surface.LastRequest.VSync);
        Assert.Equal(30, surface.LastRequest.TargetFps);
        Assert.False(File.Exists("never.png"));
    }

    [Fact]
    public void Null_backend_close_button_asks_the_handlers_and_closes()
    {
        var backend = new NullBackend();
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = backend }));
        var window = app.Resources.Get<Window>();
        var asked = 0;
        window.CloseRequested += request =>
        {
            asked++;
            request.Cancel = asked == 1; // keep the first, accept the second
        };
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            if (app.Time.Frame is 2 or 5) backend.Platform!.Surface.CloseClicked = true; // seen at the start of the next frame
            if (app.Time.Frame > 20) app.RequestExit(); // safety net
        }));

        app.Run();

        Assert.Equal(2, asked);
        Assert.Equal(5, app.Time.Frame); // closed before frame 6 ran
    }

    [Fact]
    public void Null_backend_window_reports_its_monitors_title_and_clipboard()
    {
        var backend = new NullBackend(new NullPlatformOptions
        {
            Monitors = [new("A", 1920, 1080, 60), new("B", 2560, 1440, 144)],
            ContentScale = 1.5f,
        });
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = backend, Monitor = 1 }));
        var window = app.Resources.Get<Window>();
        IReadOnlyList<MonitorInfo>? monitors = null;
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            monitors = window.Monitors;
            window.Title = "Renamed";
            app.Resources.Get<IPlatform>().SetClipboard("copied");
            app.RequestExit();
        }));

        app.Run();

        Assert.NotNull(monitors);
        Assert.Equal([new MonitorInfo(0, "A", 1920, 1080, 60), new MonitorInfo(1, "B", 2560, 1440, 144)], monitors);
        Assert.Equal(1, window.MonitorIndex); // the configured monitor, passed to Show
        Assert.Equal(1.5f, window.ContentScale);
        Assert.Equal("Renamed", backend.Platform!.Surface.Title);
        Assert.Equal("copied", backend.Platform.GetClipboard());
    }
}
