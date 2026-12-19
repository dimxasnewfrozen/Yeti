using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Graphics;

namespace Yeti.Client;

/// <summary>
/// Runs one simulation update and one render per displayed frame. The window exists before
/// <see cref="App.Startup"/>, so startup callbacks can load GPU resources.
/// </summary>
/// <remarks>
/// Frame order: a close the player asked for (see <see cref="Window.CloseRequested"/>) → apply pending <see cref="Window"/> settings, sample it → <see cref="App.Update"/> → begin drawing, clear →
/// <see cref="App.Render"/> (cameras, then UI and overlays) → flush and take any queued screenshot → present →
/// clear the <see cref="Draw"/> buffers.
/// </remarks>
internal sealed class RaylibRunner : IAppRunner
{
    private readonly WindowConfig _config;
    private readonly Window _window;
    private readonly Draw _draw;
    private CloseEdge _closeEdge;

    /// <summary>Created while the app is built; hands the config's initial window settings to <see cref="Window"/>.</summary>
    public RaylibRunner(WindowConfig config, Window window, Draw draw)
    {
        _config = config;
        _window = window;
        _draw = draw;
        window.Configure(config);
    }

    /// <inheritdoc />
    public void Run(App app)
    {
        var flags = ConfigFlags.HiddenWindow; // shown by Window.Opened once it has its monitor and display-scaled size
        if (_config.Resizable) flags |= ConfigFlags.ResizableWindow;
        if (_config.VSync) flags |= ConfigFlags.VSyncHint;
        if (_config.MsaaSamples > 0) flags |= ConfigFlags.Msaa4xHint; // raylib's desktop backend only requests 4 samples
        Raylib.SetConfigFlags(flags);
        Raylib.SetTraceLogLevel(TraceLogLevel.Warning);

        Raylib.InitWindow(_config.Width, _config.Height, _window.Title);
        if (_config.MsaaSamples is > 0 and not 4)
            app.Log.LogWarning("WindowConfig.MsaaSamples is {Samples}, but the raylib backend only supports 4x MSAA; using 4.", _config.MsaaSamples);
        if (!_config.ExitOnEscape) Raylib.SetExitKey(KeyboardKey.Null);
        // YETI_DEBUG_NO_AUDIO=1 skips the device, to test the no-audio-device path on a machine that has one.
        var audio = (_config.Features & ClientFeatures.Audio) != 0;
        if (audio && Environment.GetEnvironmentVariable("YETI_DEBUG_NO_AUDIO") != "1") Raylib.InitAudioDevice();
        if (audio && !Raylib.IsAudioDeviceReady())
            app.Log.LogWarning("No audio device could be opened; the game runs silent (sounds and music load, but play nothing).");
        _window.Opened(); // applies fullscreen, monitor and frame cap from the config
        var fixedDelta = FixedDelta.FromEnvironment();
        if (fixedDelta > 0)
            app.Log.LogInformation("YETI_DEBUG_FIXED_DELTA: every frame advances {Delta} s, whatever the real frame time.", fixedDelta);

        try
        {
            app.Startup();
            while (app.IsRunning)
            {
                // The close button, Alt+F4, the exit key or Window.RequestClose: CloseRequested handlers may cancel.
                // Asked when raylib's flag turns on (see CloseEdge), so a backend that latches it doesn't ask every frame.
                var asked = _closeEdge.Rose(Raylib.WindowShouldClose()) | _window.TakeCloseRequest();
                if (asked && _window.ConfirmClose(app.Log)) break;
                _window.ApplyPending(); // size, fullscreen, vsync, fps and monitor changes, between frames
                _window.Refresh();
                app.Update(fixedDelta > 0 ? fixedDelta : Raylib.GetFrameTime());

                Raylib.BeginDrawing();
                Raylib.ClearBackground((_window.SceneClearColor ?? _config.ClearColor).ToRaylib());
                app.Render();
                if (_window.TakeScreenshotRequest() is { } path)
                    SaveScreenshot(app, path);
                Raylib.EndDrawing();
                _draw.EndFrame();
            }
        }
        finally
        {
            app.Shutdown(); // Audio stops its voices and frees sounds and music here, before the device closes
            _window.Closed();
            if (Raylib.IsAudioDeviceReady()) Raylib.CloseAudioDevice();
            Raylib.CloseWindow();
        }
    }

    private static void SaveScreenshot(App app, string path)
    {
        Rlgl.DrawRenderBatchActive(); // flush batched draws so the capture includes everything drawn this frame
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var image = Raylib.LoadImageFromScreen();
        try
        {
            if (!Raylib.ExportImage(image, full))
                app.Log.LogWarning("Could not save screenshot to {Path}", full);
        }
        finally
        {
            Raylib.UnloadImage(image);
        }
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
/// Turns raylib's should-close flag into close requests: one when it turns on. raylib 6.0's GLFW backend (what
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
