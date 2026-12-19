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
/// (cameras, then UI and overlays) → read back any queued screenshot (saved at the device's end of frame) → present → clear the <see cref="Draw"/>
/// buffers. On a platform without a GPU (the null backend) the render and screenshot steps are skipped.
/// <para>
/// The GPU device (<see cref="IGpuDevice"/>, M19 S3) is created right after the window and inserted into
/// <see cref="App.Resources"/>; each rendered frame is bracketed by its <c>BeginFrame</c>/<c>EndFrame</c>, and it is
/// disposed after the shutdown callbacks, before the window closes. Since S4 the client's GPU resources are created and
/// uploaded on it (<see cref="GpuInterop"/>); 2D (S6), 3D cameras, shadows, skinning and the world (S7) draw in render
/// passes on it, and so do post-processing and render-target clears (S8). Screenshots are read back from it
/// (<see cref="ICommandList.Readback"/>) and encoded as PNG here; pass timings use its timestamps (S9). On GL the window
/// is still cleared and presented by the platform (raylib's <c>BeginDrawing</c>/<c>EndDrawing</c>) until S11.
/// </para>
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
        // M19 S3 (D-073): the GPU device, on the window's context. Creating it, and frames in which it isn't used, issue no
        // GL calls that change state.
        var device = platform.CreateDevice(new DeviceOptions(Debug: DebugBuild));
        if (device != null) app.Resources.Insert(device);
        // S4: GPU resources (textures, targets, meshes, buffers) live on the device; raylib still draws them.
        if (device != null && platform.HasGpu) GpuInterop.Attach(device);
        else if (platform.HasGpu) app.Log.LogWarning("The {Backend} backend could not create a GPU device; rendering continues on the backend's own path.", platform.Name);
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
            if (device != null && DeviceSelfTestRequested())
            {
                RunDeviceSelfTest(app, device);
                app.RequestExit();
            }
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
                    var commands = device?.BeginFrame(_window.RenderWidth, _window.RenderHeight);
                    app.Render();
                    if (_window.TakeScreenshotRequest() is { } path)
                    {
                        // M19 S8: read back from the device (delivered at EndFrame), encoded here.
                        if (commands != null) commands.Readback(default, image => SaveScreenshot(app, path, image));
                        else app.Log.LogWarning("Screenshot {Path} skipped: there is no GPU device frame.", path);
                    }
                    if (commands != null) device!.EndFrame(commands);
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
            if (device is Yeti.Backend.Raylib.GlDevice { DeclarationMismatches: > 0 } checkedGl) // Debug devices check them (S7a)
                app.Log.LogWarning("The GL state declared for raylib disagreed with GL {Count} times; first: {First}",
                    checkedGl.DeclarationMismatches, checkedGl.FirstDeclarationMismatch);
            app.Shutdown(); // Audio stops its voices and frees sounds and music here, before the device closes
            _window.Closed();
            if (device != null) GpuInterop.Detach(device);
            device?.Dispose(); // after the shutdown callbacks (which may still destroy GPU objects), while the context exists
            if (audio) platform.Audio.Shutdown();
            surface.Close();
            platform.Dispose();
        }
    }

#if DEBUG
    private const bool DebugBuild = true;
#else
    private const bool DebugBuild = false;
#endif

    /// <summary>
    /// The debug switch <c>YETI_DEBUG_DEVICE_SELFTEST=1</c>: after startup, run <see cref="DeviceSelfTest"/> on the GPU
    /// device, log PASS or FAIL with one line per check, set the process exit code to 1 on failure, and exit. For
    /// checking a device on a machine (Sandbox3D's <c>--device-selftest</c> sets it); not a game setting.
    /// </summary>
    internal const string DeviceSelfTestVariable = "YETI_DEBUG_DEVICE_SELFTEST";

    private static bool DeviceSelfTestRequested() => Environment.GetEnvironmentVariable(DeviceSelfTestVariable) == "1";

    private void RunDeviceSelfTest(App app, IGpuDevice device)
    {
        // On GL during the transition, also check uniforms raylib changes behind the device's back (M19 S5).
        var behind = device is Yeti.Backend.Raylib.GlDevice gl ? gl.SetUniformAsRaylib : (Action<GpuShader, string, System.Numerics.Vector4>?)null;
        var result = DeviceSelfTest.Run(device, _window.Width, _window.Height, behind);
        var passed = result.Passed;
        var report = result.Report;
        if (device is Yeti.Backend.Raylib.GlDevice meshDevice)
        {
            // S7a: MeshDraw's uniforms are bit-identical to those raylib's DrawMesh uploads.
            var matrices = MeshDrawSelfTest.Run(meshDevice);
            passed &= matrices == null;
            report += (matrices == null ? "  PASS " : "  FAIL ") + "mesh draw matrices and colour match raylib's DrawMesh bit for bit"
                + (matrices == null ? "" : ": " + matrices) + "\n";
            // S7c: CPU skinning (the fallback) matches raylib's UpdateModelAnimation bit for bit.
            var skinning = CpuSkinningSelfTest.Run(meshDevice);
            passed &= skinning == null;
            report += (skinning == null ? "  PASS " : "  FAIL ") + "CPU skinning matches raylib's UpdateModelAnimation bit for bit"
                + (skinning == null ? "" : ": " + skinning) + "\n";
        }
        if (device is Yeti.Backend.Raylib.GlDevice glDevice)
        {
            // The transitional raylib view of a device program must carry raylib's own location table (S5).
            var vertex = LitShader.InjectDefines(LitShader.ReadResource("lit.vert"), LitShader.SkinningDefine);
            var difference = GpuProgram.CompareWithRaylib(glDevice, vertex, LitShader.ReadResource("lit.frag"));
            passed &= difference == null;
            report += (difference == null ? "  PASS " : "  FAIL ") + "the raylib view of a device program has raylib's location table"
                + (difference == null ? "" : ": " + difference) + "\n";
            // M19 S6: the 2D batch and text renderer against raylib's immediate mode, pixel for pixel.
            if (app.Resources.TryGet<Fonts>(out var fonts))
            {
                var lines = new System.Text.StringBuilder();
                passed &= Batch2DSelfTest.Run(glDevice, fonts, lines);
                report += lines.ToString();
            }
        }
        app.Log.LogInformation("Device self-test on {Device} ({Caps}): {Verdict}\n{Report}",
            device.Name, device.Caps, passed ? "PASS" : "FAIL", report);
        if (!passed) Environment.ExitCode = 1;
    }

    /// <summary>
    /// Writes a read-back window image as a PNG. Alpha is forced opaque, as raylib's <c>LoadImageFromScreen</c> did:
    /// the window's alpha channel is whatever blending left there, not transparency.
    /// </summary>
    internal static void SaveScreenshot(App app, string path, ImageData image)
    {
        var full = Path.GetFullPath(path);
        try
        {
            if (image.Format != TextureFormat.Rgba8) throw new NotSupportedException($"A {image.Format} window can't be saved as a PNG.");
            var pixels = image.Pixels;
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(full, PngEncoder.Encode(image.Width, image.Height, pixels));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            app.Log.LogWarning("Could not save screenshot to {Path}: {Error}", full, e.Message);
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
