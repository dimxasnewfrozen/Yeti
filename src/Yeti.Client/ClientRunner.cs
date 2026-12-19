using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client;

/// <summary>
/// Runs one simulation update and one render per displayed frame, on the client's backend (<see cref="IPlatform"/>).
/// The window exists before <see cref="App.Startup"/>, so startup callbacks can load GPU resources.
/// </summary>
/// <remarks>
/// Frame order: events → a close the player asked for (see <see cref="Window.CloseRequested"/>) → apply pending
/// <see cref="Window"/> settings, sample it → <see cref="App.Update"/> → begin drawing, clear → <see cref="App.Render"/>
/// (cameras, then UI and overlays) → flush and take any queued screenshot → present → clear the <see cref="Draw"/>
/// buffers. On a platform without a GPU (the null backend) the render and screenshot steps are skipped.
/// </remarks>
internal sealed class ClientRunner : IAppRunner
{
    private readonly WindowConfig _config;
    private readonly Window _window;
    private readonly Draw _draw;
    private CloseEdge _closeEdge;

    /// <summary>Created while the app is built; hands the config's initial window settings to <see cref="Window"/>.</summary>
    public ClientRunner(WindowConfig config, Window window, Draw draw, IPlatform platform)
    {
        _config = config;
        _window = window;
        _draw = draw;
        Platform = platform;
        window.Configure(config);
    }

    /// <summary>The platform the runner drives.</summary>
    public IPlatform Platform { get; }

    /// <inheritdoc />
    public void Run(App app)
    {
        var platform = Platform;
        var surface = platform.Window;
        surface.Create(new WindowOptions(_window.Title, _config.Width, _config.Height, _config.Resizable, _config.VSync,
            _config.MsaaSamples, _config.ExitOnEscape, _config.ScaleWithDpi, _config.Maximized), app.Log);
        // YETI_DEBUG_NO_AUDIO=1 skips the device, to test the no-audio-device path on a machine that has one.
        // SilentAudio (the null backend) has no device by design, so it isn't warned about.
        var audio = (_config.Features & ClientFeatures.Audio) != 0;
        if (audio) platform.Audio.Start(openDevice: Environment.GetEnvironmentVariable("YETI_DEBUG_NO_AUDIO") != "1");
        if (audio && !platform.Audio.Ready && platform.Audio.HasDevice)
            app.Log.LogWarning("No audio device could be opened; the game runs silent (sounds and music load, but play nothing).");
        _window.Opened(surface, platform.HasGpu); // applies fullscreen, monitor and frame cap from the config
        var fixedDelta = FixedDelta.FromEnvironment();
        if (fixedDelta > 0)
            app.Log.LogInformation("YETI_DEBUG_FIXED_DELTA: every frame advances {Delta} s, whatever the real frame time.", fixedDelta);

        try
        {
            app.Startup();
            var last = double.NaN; // the first frame's delta is 0, as raylib's GetFrameTime was before its first frame
            while (app.IsRunning)
            {
                platform.PumpEvents();
                // The close button, Alt+F4, the exit key or Window.RequestClose: CloseRequested handlers may cancel.
                // Asked when the backend's flag turns on (see CloseEdge), so a backend that latches it doesn't ask every frame.
                var asked = _closeEdge.Rose(surface.ShouldClose()) | _window.TakeCloseRequest();
                if (asked && _window.ConfirmClose(app.Log)) break;
                _window.ApplyPending(); // size, fullscreen, vsync, fps and monitor changes, between frames
                _window.Refresh();
                var now = platform.Now;
                var delta = double.IsNaN(last) ? 0 : now - last;
                last = now;
                app.Update(fixedDelta > 0 ? fixedDelta : delta);

                platform.BeginFrame(_window.SceneClearColor ?? _config.ClearColor);
                if (platform.HasGpu)
                {
                    app.Render();
                    if (_window.TakeScreenshotRequest() is { } path)
                        SaveScreenshot(app, platform, path);
                }
                else if (_window.TakeScreenshotRequest() is { } path)
                {
                    app.Log.LogWarning("Screenshot {Path} skipped: the {Backend} backend has no GPU.", path, platform.Name);
                }
                platform.EndFrame();
                _draw.EndFrame();
            }
        }
        finally
        {
            app.Shutdown(); // Audio stops its voices and frees sounds and music here, before the device closes
            _window.Closed();
            if (audio) platform.Audio.Shutdown();
            surface.Close();
            platform.Dispose();
        }
    }

    private static void SaveScreenshot(App app, IPlatform platform, string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (!platform.SaveScreenshot(full))
            app.Log.LogWarning("Could not save screenshot to {Path}", full);
    }
}

/// <summary>
/// The debug switch <c>YETI_DEBUG_FIXED_DELTA</c> (seconds, e.g. <c>0.0166667</c>): when set to a positive number, the
/// runner passes it to <see cref="App.Update"/> instead of the measured frame time, so frame N shows the same simulation
/// and animation state on every run. For golden screenshots (<c>--smoke-frames</c> in the samples); not a game setting.
/// </summary>
internal static class FixedDelta
{
    /// <summary>The environment variable's name.</summary>
    public const string Variable = "YETI_DEBUG_FIXED_DELTA";

    /// <summary>The fixed delta from the environment, or 0 when it is unset or not a positive finite number.</summary>
    public static double FromEnvironment() => Parse(Environment.GetEnvironmentVariable(Variable));

    /// <summary>Parses a value of the variable (invariant culture); 0 when it is missing or not a positive finite number.</summary>
    public static double Parse(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
        && double.IsFinite(d) && d > 0 ? d : 0;
}

/// <summary>
/// Turns the backend's should-close flag into close requests: one when it turns on. raylib 6.0's GLFW backend (what
/// Raylib-cs 8.1.0 ships) clears the flag every frame, so every click is a rise; the SDL and RGFW backends latch it with
/// no call to clear it, and a latched flag must not re-run the <see cref="Window.CloseRequested"/> handlers every frame
/// after one cancelled.
/// </summary>
internal struct CloseEdge
{
    private bool _last;

    /// <summary>Whether <paramref name="flag"/> (this frame's <c>WindowShouldClose</c>) is a new request.</summary>
    public bool Rose(bool flag)
    {
        var rose = flag && !_last;
        _last = flag;
        return rose;
    }
}
