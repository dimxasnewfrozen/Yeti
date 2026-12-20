using Microsoft.Extensions.Logging;
using Raylib_cs;
using Rl = Raylib_cs.Raylib;

namespace Yeti.Backend.Raylib;

/// <summary>
/// The raylib (GLFW) window. Remembers what it last applied, so <see cref="Apply"/> touches raylib only for settings
/// that changed: fullscreen is left before a mode or monitor change, and the windowed size is kept while fullscreen.
/// </summary>
internal sealed class RaylibWindowSurface : IWindowSurface
{
    private bool _scaleWithDpi;
    private bool _startMaximized;
    private (int W, int H) _windowedSize;
    private WindowMode _applied = WindowMode.Windowed;
    private bool _appliedVSync;
    private int _appliedFps = -1;
    private int _capMonitor = -1;   // monitor whose refresh rate is the VSync fallback cap
    private int _capRefresh;

    /// <summary>The window's multisample count: 4 with <see cref="WindowOptions.MsaaSamples"/> above 0, else 0.</summary>
    internal int MsaaSamples { get; private set; }

    /// <inheritdoc />
    public void Create(in WindowOptions options, ILogger log)
    {
        var flags = ConfigFlags.HiddenWindow; // shown by Show once it has its monitor and display-scaled size
        if (options.Resizable) flags |= ConfigFlags.ResizableWindow;
        if (options.VSync) flags |= ConfigFlags.VSyncHint;
        // No Msaa4xHint (M20): with MSAA the GL device draws into its own 4x back buffer and resolves it itself, the way
        // Vulkan does (GlDevice.WindowSamples); the GLFW window stays single-sampled.
        MsaaSamples = options.MsaaSamples > 0 ? 4 : 0; // raylib's desktop backend only ever used 4 samples
        Rl.SetConfigFlags(flags);
        Rl.SetTraceLogLevel(TraceLogLevel.Warning);

        Rl.InitWindow(options.Width, options.Height, options.Title);
        RaylibImporters.CaptureDefaultFont(options.MsaaSamples > 0); // the shapes rectangle follows raylib's MSAA hint
        if (options.MsaaSamples is > 0 and not 4)
            log.LogWarning("WindowConfig.MsaaSamples is {Samples}, but the raylib backend only supports 4x MSAA; using 4.", options.MsaaSamples);
        if (!options.ExitOnEscape) Rl.SetExitKey(KeyboardKey.Null);
        _appliedVSync = options.VSync; // set as a window hint above
        _windowedSize = (options.Width, options.Height);
        _scaleWithDpi = options.ScaleWithDpi;
        _startMaximized = options.Maximized;
    }

    /// <inheritdoc />
    public float Show(int? monitor)
    {
        if (monitor is { } m && m < Rl.GetMonitorCount() && m != Rl.GetCurrentMonitor()) Rl.SetWindowMonitor(m);
        var scale = DisplayScale.Read();
        if (_scaleWithDpi && MathF.Abs(scale - 1f) > 0.01f) SizeForScale(scale);
        _windowedSize = (Rl.GetScreenWidth(), Rl.GetScreenHeight());
        Rl.ClearWindowState(ConfigFlags.HiddenWindow);
        if (_startMaximized) Rl.MaximizeWindow();
        return scale;
    }

    /// <summary>Multiplies the window's logical size by <paramref name="scale"/>, clamped to the work area, and centres it there.</summary>
    private void SizeForScale(float scale)
    {
        var (x, y, w, h) = DisplayScale.WorkArea();
        // Leave room for the title bar and borders, which aren't part of the drawable size.
        var frame = (int)MathF.Ceiling(32 * scale);
        var width = Math.Clamp((int)MathF.Round(_windowedSize.W * scale), 1, Math.Max(1, w - frame / 2));
        var height = Math.Clamp((int)MathF.Round(_windowedSize.H * scale), 1, Math.Max(1, h - frame));
        Rl.SetWindowSize(width, height);
        Rl.SetWindowPosition(x + (w - width) / 2, y + Math.Max(frame, (h - height + frame) / 2));
    }

    /// <inheritdoc />
    public bool ShouldClose() => Rl.WindowShouldClose();

    /// <inheritdoc />
    public void Apply(in WindowRequest request)
    {
        var wantMode = request.Mode;
        var monitor = request.Monitor;
        if (monitor is { } m && (m >= Rl.GetMonitorCount() || m == Rl.GetCurrentMonitor())) monitor = null;

        // Leave fullscreen first if it must end or change (mode or monitor).
        if (_applied != WindowMode.Windowed && (wantMode != _applied || monitor != null))
        {
            if (_applied == WindowMode.Borderless) Rl.ToggleBorderlessWindowed();
            else Rl.ToggleFullscreen();
            _applied = WindowMode.Windowed;
            Rl.SetWindowSize(_windowedSize.W, _windowedSize.H);
        }
        if (monitor is { } target) Rl.SetWindowMonitor(target);
        if (request.Size is { } size)
        {
            _windowedSize = size;
            if (_applied == WindowMode.Windowed) Rl.SetWindowSize(size.Width, size.Height);
        }
        if (wantMode != WindowMode.Windowed && _applied == WindowMode.Windowed)
        {
            _windowedSize = (Rl.GetScreenWidth(), Rl.GetScreenHeight());
            if (wantMode == WindowMode.Borderless) Rl.ToggleBorderlessWindowed();
            else
            {
                var on = Rl.GetCurrentMonitor();
                Rl.SetWindowSize(Rl.GetMonitorWidth(on), Rl.GetMonitorHeight(on));
                Rl.ToggleFullscreen();
            }
            _applied = wantMode;
        }
        if (request.VSync != _appliedVSync)
        {
            if (request.VSync) Rl.SetWindowState(ConfigFlags.VSyncHint);
            else Rl.ClearWindowState(ConfigFlags.VSyncHint);
            _appliedVSync = request.VSync;
        }
        var fps = request.TargetFps;
        if (fps == 0 && request.VSync) fps = MonitorRefreshCap();
        if (fps != _appliedFps)
        {
            Rl.SetTargetFPS(fps);
            _appliedFps = fps;
        }
    }

    /// <summary>The current monitor's refresh rate (60 when the system reports 0), re-read only when the monitor changes.</summary>
    private int MonitorRefreshCap()
    {
        var monitor = Rl.GetCurrentMonitor();
        if (monitor != _capMonitor)
        {
            _capMonitor = monitor;
            var hz = Rl.GetMonitorRefreshRate(monitor);
            _capRefresh = hz > 0 ? hz : 60;
        }
        return _capRefresh;
    }

    /// <inheritdoc />
    public WindowSample Sample()
    {
        var width = Rl.GetScreenWidth();
        var height = Rl.GetScreenHeight();
        var focused = Rl.IsWindowFocused();
        var scale = DisplayScale.Read();
        return new WindowSample(width, height, focused, scale, Rl.GetCurrentMonitor(), Rl.GetRenderWidth(), Rl.GetRenderHeight());
    }

    /// <inheritdoc />
    public void SetTitle(string title) => Rl.SetWindowTitle(title);

    /// <inheritdoc />
    /// <remarks>raylib's <c>BeginDrawing</c>: frame timing and its (CPU) matrix stack; no GL call.</remarks>
    public void BeginFrame() => Rl.BeginDrawing();

    /// <inheritdoc />
    /// <remarks>
    /// raylib's <c>EndDrawing</c>: its batch is empty (nothing draws through it), so it only swaps the buffers, waits for
    /// the frame cap and polls input.
    /// </remarks>
    public void Present() => Rl.EndDrawing();

    /// <inheritdoc />
    public int MonitorCount => Rl.GetMonitorCount();

    /// <inheritdoc />
    public PlatformMonitor GetMonitor(int index) =>
        new(MonitorName(index), Rl.GetMonitorWidth(index), Rl.GetMonitorHeight(index), Rl.GetMonitorRefreshRate(index));

    private static unsafe string MonitorName(int index) =>
        System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)Rl.GetMonitorName(index)) ?? "";

    /// <inheritdoc />
    public void Close()
    {
        RaylibImporters.ForgetDefaultFont();
        Rl.CloseWindow();
    }
}
