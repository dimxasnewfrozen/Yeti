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
/// <see cref="Window"/> settings, sample it → <see cref="App.Update"/> → begin the window's frame, clear it on the GPU
/// device → <see cref="App.Render"/> (cameras, then UI and overlays) → read back any queued screenshot (saved at the
/// device's end of frame) → present → clear the <see cref="Draw"/> buffers. On a platform without a GPU (the null
/// backend) the render and screenshot steps are skipped.
/// <para>
/// The GPU device (<see cref="IGpuDevice"/>, M19 S3) is created right after the window and inserted into
/// <see cref="App.Resources"/>; each rendered frame is bracketed by its <c>BeginFrame</c>/<c>EndFrame</c>, and it is
/// disposed after the shutdown callbacks, before the window closes. Since S4 the client's GPU resources are created and
/// uploaded on it (<see cref="GpuInterop"/>); 2D (S6), 3D cameras, shadows, skinning and the world (S7) draw in render
/// passes on it, and so do post-processing and render-target clears (S8). Screenshots are read back from it
/// (<see cref="ICommandList.Readback"/>) and encoded as PNG here; pass timings use its timestamps (S9). Since S11 the
/// window is cleared as the frame's first device pass and presented by the window (<see cref="IWindowSurface.Present"/>).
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
        // M19 S3 (D-073): the GPU device, on the window's context. If it can't be made (no Vulkan driver on SDL3), the
        // window closes and the platform shuts down (SDL quits) before the error propagates.
        IGpuDevice? device;
        try
        {
            device = platform.CreateDevice(DeviceOptionsFor(_config, app.Config.Name));
        }
        catch
        {
            surface.Close();
            platform.Dispose();
            throw;
        }
        if (device != null)
        {
            app.Resources.Insert(device);
            device.Warning = message => app.Log.LogWarning("GPU device: {Message}", message);
        }
        // S4: GPU resources (textures, targets, meshes, buffers) live on the device, and everything draws on it (S11).
        FrameRecorder? recorder = null;
        var reportFrame = int.TryParse(Environment.GetEnvironmentVariable(FrameGraphReportVariable), out var n) ? n : -1;
        var passTimes = GpuPassTimes.FromEnvironment();
        if (device != null && platform.HasGpu)
        {
            GpuInterop.Attach(device);
            // M23 A6 (D-077): each frame's device work is recorded and runs as one render graph.
            if (Environment.GetEnvironmentVariable(NoFrameGraphVariable) != "1")
            {
                // Pass labels and timings on GL/SDL3 only for the report: the default frame issues the renderer's commands alone.
                recorder = new FrameRecorder(GpuDevice2.For(device)) { PortableMarkers = reportFrame >= 0 };
                GpuInterop.Recorder = recorder;
            }
        }
        else if (platform.HasGpu) app.Log.LogWarning("The {Backend} backend could not create a GPU device; rendering continues on the backend's own path.", platform.Name);
        // YETI_DEBUG_NO_AUDIO=1 skips the device, to test the no-audio-device path on a machine that has one.
        // SilentAudio (the null backend) has no device by design, so it isn't warned about.
        var audio = (_config.Features & ClientFeatures.Audio) != 0;
        if (audio) platform.Audio.Start(openDevice: Environment.GetEnvironmentVariable("YETI_DEBUG_NO_AUDIO") != "1");
        if (audio && !platform.Audio.Ready && platform.Audio.HasDevice)
            app.Log.LogWarning("No audio device could be opened; the game runs silent (sounds and music load, but play nothing).");
        _window.Opened(surface, platform.HasGpu); // applies fullscreen, monitor and frame cap from the config
        AddCrashContext(app, platform.Name, device?.Description);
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
            var recordedFrames = 0;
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

                surface.BeginFrame();
                if (platform.HasGpu)
                {
                    var commands = device?.BeginFrame(_window.RenderWidth, _window.RenderHeight);
                    var frame = commands;
                    if (commands != null && recorder != null)
                    {
                        recorder.Begin(commands);
                        frame = recorder;
                    }
                    if (frame != null) ClearWindow(frame, _window.SceneClearColor ?? _config.ClearColor);
                    app.Render();
                    if (_window.TakeScreenshotRequest() is { } path)
                    {
                        // M19 S8: read back from the device (delivered at EndFrame), encoded here.
                        if (frame != null) frame.Readback(default, image => SaveScreenshot(app, path, image));
                        else app.Log.LogWarning("Screenshot {Path} skipped: there is no GPU device frame.", path);
                    }
                    if (frame != null && recorder != null)
                    {
                        recorder.Execute(); // the frame's render graph: compiled and run on the device
                        if (passTimes is { Done: false })
                        {
                            passTimes.Collect(recorder.Graph, recorder.Device);
                            if (passTimes.Done) app.Log.LogInformation("GPU pass times on {Device}: {Report}", device!.Name, passTimes.Report());
                        }
                        if (++recordedFrames == reportFrame)
                        {
                            app.Log.LogInformation("Frame graph at frame {Frame} on {Device}: {Report}", recordedFrames, device!.Name, recorder.Report());
                            // M23 A7: the frame's meshlet counters (culled counts with YETI_DEBUG_MESHLET_STATS=1, the CPU reference).
                            if (app.Resources.TryGet<RenderStats>(out var stats) && stats.MeshletDraws > 0)
                                app.Log.LogInformation("Meshlets at frame {Frame}: {Draws} draws, {Submitted} submitted, {Frustum} frustum-culled, {Cone} cone-culled (CPU reference)",
                                    recordedFrames, stats.MeshletDraws, stats.MeshletsSubmitted, stats.MeshletsFrustumCulled, stats.MeshletsConeCulled);
                        }
                    }
                    FinishDeviceFrame(device, commands);
                    // M23b B0: the GPU's meshlet counters of the reported frame (YETI_DEBUG_MESHLET_STATS=1), read once it has run.
                    if (recordedFrames == reportFrame && recorder != null && app.Resources.TryGet<RenderStats>(out var counted)
                        && counted.ReadMeshletCounters?.Invoke() is { } c)
                        app.Log.LogInformation("Meshlets at frame {Frame} (GPU): {Early} drawn early, {Late} drawn late, {Occluded} occluded, {Frustum} frustum-culled, {Cone} cone-culled; {Passes} occlusion passes",
                            recordedFrames, c[0], c[1], c[2], c[3], c[4], counted.MeshletOcclusionPasses);
                }
                else if (_window.TakeScreenshotRequest() is { } path)
                {
                    app.Log.LogWarning("Screenshot {Path} skipped: the {Backend} backend has no GPU.", path, platform.Name);
                }
                surface.Present();
                _draw.EndFrame();
            }
        }
        finally
        {
            app.Shutdown(); // Audio stops its voices and frees sounds and music here, before the device closes
            _window.Closed();
            if (device != null) GpuInterop.Detach(device);
            device?.Dispose(); // after the shutdown callbacks (which may still destroy GPU objects), while the context exists
            if (audio) platform.Audio.Shutdown();
            surface.Close();
            platform.Dispose();
        }
    }

    /// <summary>
    /// Client details for crash reports (D-075): the backend and device names are cached now, because a crash handler
    /// must not call into the GPU; the window values are plain fields read when a report is written.
    /// </summary>
    private void AddCrashContext(App app, string backend, string? device)
    {
        if (!app.Resources.TryGet<Diagnostics.CrashReports>(out var crashes)) return;
        var gpu = device ?? "none";
        var window = _window;
        crashes.AddContext("client.backend", () => backend);
        crashes.AddContext("client.device", () => gpu);
        crashes.AddContext("client.window", () => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{window.Width}x{window.Height} scale {window.ContentScale} monitor {window.MonitorIndex}{(window.Fullscreen ? " fullscreen" : "")}"));
    }

    /// <summary>
    /// The debug switch <c>YETI_DEBUG_NO_FRAME_GRAPH=1</c>: no frame recorder; the renderer records straight into the
    /// device's command list, as before M23 A6 (for A/B comparisons of the frame graph). Not a game setting.
    /// </summary>
    internal const string NoFrameGraphVariable = "YETI_DEBUG_NO_FRAME_GRAPH";

    /// <summary>
    /// The debug switch <c>YETI_DEBUG_FRAME_GRAPH=N</c>: at the N-th rendered frame, log the frame's render graph (passes,
    /// declarations, barriers) and the GPU time of each pass of the latest completed frame (M23 A6). On GL and SDL3 it
    /// also turns on the graph's pass labels and timestamps (<see cref="FrameRecorder.PortableMarkers"/>), which the
    /// default frame doesn't issue. Not a game setting.
    /// </summary>
    internal const string FrameGraphReportVariable = "YETI_DEBUG_FRAME_GRAPH";

    /// <summary>
    /// The GPU device's options from <paramref name="config"/>: the shader cache, the timestamp capacity and the native
    /// backend's bindless heap sizes (M23 A6, D-077 A5: settings, rule 10).
    /// </summary>
    internal static DeviceOptions DeviceOptionsFor(WindowConfig config, string? appName) =>
        new(Debug: DebugBuild, AppName: appName, ShaderCacheDirectory: config.ShaderCacheDirectory, TimestampsPerFrame: config.GpuTimestampsPerFrame,
            HeapTextures: config.GpuHeapTextures, HeapBuffers: config.GpuHeapBuffers, HeapSamplers: config.GpuHeapSamplers);

#if DEBUG
    private const bool DebugBuild = true;
#else
    private const bool DebugBuild = false;
#endif

    /// <summary>
    /// Ends the device's frame, or, when there was none (minimized: <see cref="IGpuDevice.BeginFrame"/> returned null),
    /// lets it free what was destroyed meanwhile (<see cref="IGpuDevice.CollectIdle"/>).
    /// </summary>
    internal static void FinishDeviceFrame(IGpuDevice? device, ICommandList? commands)
    {
        if (device == null) return;
        if (commands != null) device.EndFrame(commands);
        else device.CollectIdle();
    }

    /// <summary>
    /// The debug switch <c>YETI_DEBUG_DEVICE_SELFTEST=1</c>: after startup, run <see cref="DeviceSelfTest"/> on the GPU
    /// device, log PASS or FAIL with one line per check, set the process exit code to 1 on failure, and exit. For
    /// checking a device on a machine (Sandbox3D's <c>--device-selftest</c> sets it); not a game setting.
    /// </summary>
    internal const string DeviceSelfTestVariable = DeviceSelfTest.Variable;

    private static bool DeviceSelfTestRequested() => DeviceSelfTest.Requested;

    private void RunDeviceSelfTest(App app, IGpuDevice device)
    {
        var result = DeviceSelfTest.Run(device, _window.Width, _window.Height);
        app.Log.LogInformation("Device self-test on {Device} ({Caps}): {Verdict}\n{Report}",
            device.Name, device.Caps, result.Passed ? "PASS" : "FAIL", result.Report);
        if (!result.Passed) Environment.ExitCode = 1;
        // M23 A4 (D-077): contract v2 and the render graph, natively at the full tier or through the portable adapter.
        var v2 = GpuDevice2.For(device);
        var graph = GraphSelfTest.Execute(v2, _window.Width, _window.Height);
        app.Log.LogInformation("Render graph self-test on {Device} ({Tier} tier, {Features}): {Verdict}\n{Report}",
            device.Name, v2.Caps2.Tier, v2.Caps2.Features, graph.Passed ? "PASS" : "FAIL", graph.Report);
        if (!graph.Passed) Environment.ExitCode = 1;
        // M23 A5 (D-077): the bindless heap and shader interface v2, on the same v2 device (the portable adapter keeps its programs).
        var bindless = BindlessSelfTest.Execute(v2, _window.Width, _window.Height);
        app.Log.LogInformation("Bindless heap and shader interface v2 self-test on {Device} ({Tier} tier, {HeapTextures} heap textures): {Verdict}\n{Report}",
            device.Name, v2.Caps2.Tier, v2.Caps2.HeapTextures, bindless.Passed ? "PASS" : "FAIL", bindless.Report);
        if (!bindless.Passed) Environment.ExitCode = 1;
        // M23 A7 (D-077): the GPU-driven meshlet paths: task and mesh shaders, draw counts from buffers (full tier).
        var meshlets = MeshletSelfTest.Execute(v2, _window.Width, _window.Height);
        app.Log.LogInformation("Meshlet self-test on {Device} ({Tier} tier, {Features}): {Verdict}\n{Report}",
            device.Name, v2.Caps2.Tier, v2.Caps2.Features, meshlets.Passed ? "PASS" : "FAIL", meshlets.Report);
        if (!meshlets.Passed) Environment.ExitCode = 1;
        // M23b B1 (D-077): acceleration structures and ray queries (devices with GpuFeatures2.RayQuery; skipped elsewhere).
        var rays = RayQuerySelfTest.Execute(v2, _window.Width, _window.Height);
        app.Log.LogInformation("Ray query self-test on {Device} ({Tier} tier, {Features}): {Verdict}\n{Report}",
            device.Name, v2.Caps2.Tier, v2.Caps2.Features, rays.Passed ? "PASS" : "FAIL", rays.Report);
        if (!rays.Passed) Environment.ExitCode = 1;
        // M23b B4 (D-077): variable-rate shading (devices with GpuFeatures2.VariableRateShading; skipped elsewhere).
        var vrs = ShadingRateSelfTest.Execute(v2, _window.Width, _window.Height);
        app.Log.LogInformation("Variable-rate shading self-test on {Device} ({Tier} tier, {Features}): {Verdict}\n{Report}",
            device.Name, v2.Caps2.Tier, v2.Caps2.Features, vrs.Passed ? "PASS" : "FAIL", vrs.Report);
        if (!vrs.Passed) Environment.ExitCode = 1;
    }

    /// <summary>
    /// Clears the window (colour and depth 1) as the frame's first device pass, as raylib's <c>ClearBackground</c> did
    /// at <c>BeginDrawing</c>: every later pass on the window loads what is there.
    /// </summary>
    internal static void ClearWindow(ICommandList commands, Color color)
    {
        commands.BeginRenderPass(RenderPassDesc.Swapchain(LoadOp.Clear, color) with { Name = "window clear" });
        commands.EndRenderPass();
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
