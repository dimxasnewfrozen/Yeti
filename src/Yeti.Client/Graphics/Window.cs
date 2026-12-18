using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;

namespace Yeti.Graphics;

/// <summary>
/// The game window. A resource added by <see cref="Client.ClientPlugin"/>; get it with
/// <c>app.Resources.Get&lt;Window&gt;()</c>.
/// </summary>
/// <remarks>
/// <see cref="Width"/>, <see cref="Height"/> and <see cref="IsFocused"/> are sampled once at the start of each frame, so
/// every phase (including <see cref="Phase.FixedUpdate"/>) sees the same values and none of them touch the backend.
/// </remarks>
public sealed class Window
{
    private string _title;
    private bool _open;

    /// <summary>Whether the native window (and so the GPU context) exists.</summary>
    internal bool IsOpen => _open;
    private string? _pendingScreenshot;

    internal Window(string title, int width, int height)
    {
        _title = title;
        Width = width;
        Height = height;
    }

    /// <summary>Drawable width in pixels.</summary>
    public int Width { get; private set; }

    /// <summary>Drawable height in pixels.</summary>
    public int Height { get; private set; }

    /// <summary><see cref="Width"/> and <see cref="Height"/> as a vector.</summary>
    public Vector2 Size => new(Width, Height);

    /// <summary>The title bar text. Setting it updates the window immediately; call from the main thread.</summary>
    public string Title
    {
        get => _title;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _title = value;
            if (_open) Raylib.SetWindowTitle(value);
        }
    }

    /// <summary>
    /// The active scene's <see cref="Scenes.SceneSettings.ClearColor"/>, which replaces <c>WindowConfig.ClearColor</c>
    /// as the frame's background while set. Written by the scene settings system.
    /// </summary>
    internal Color? SceneClearColor { get; set; }

    /// <summary>Whether the window has keyboard focus.</summary>
    public bool IsFocused { get; private set; } = true;

    /// <summary>
    /// The operating system's content scale (display scaling) for the monitor the window is on: 1 at 100%, 1.5 at 150%.
    /// Sampled each frame with <see cref="Width"/>; it changes when the window moves to a monitor with another scale or
    /// the user changes the setting, and <see cref="ContentScaleVersion"/> then increases. 1 before the window opens.
    /// </summary>
    /// <remarks>
    /// Yeti works in physical pixels throughout (window size, mouse, rendering), so this is only a hint for sizing
    /// things meant to stay a constant physical size on screen, such as debug text, editor panels or a HUD drawn with
    /// fixed pixel sizes. Game UI on a <c>UiCanvas</c> in <c>ScaleWithScreen</c> mode follows the window size instead.
    /// </remarks>
    public float ContentScale { get; private set; } = 1f;

    /// <summary>Increases by one every time <see cref="ContentScale"/> changes; compare it with a stored value to react.</summary>
    public int ContentScaleVersion { get; private set; }

    /// <summary>
    /// Saves the current frame as a PNG at <paramref name="path"/> (relative paths are relative to the working
    /// directory). The capture happens at the end of the frame, after everything, UI and editor overlay included, has
    /// been drawn. Callable from any phase; if called several times in one frame, the last path wins.
    /// </summary>
    public void Screenshot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _pendingScreenshot = path;
    }

    // ---------------------------------------------------------------- settings
    // Setters record the wish; ApplyPending applies it at the start of the next frame (and once when the window opens).

    private bool _fullscreen;
    private bool _scaleWithDpi;
    private bool _startMaximized;
    private FullscreenMode _fullscreenMode;
    private bool _vsync = true;
    private int _targetFps;
    private int? _pendingMonitor;
    private (int W, int H)? _pendingSize;
    private (int W, int H) _windowedSize;
    private FullscreenMode? _appliedFullscreen; // null = windowed
    private bool _appliedVSync;
    private int _appliedFps = -1;
    private int _capMonitor = -1;   // monitor whose refresh rate is the VSync fallback cap
    private int _capRefresh;
    private int _monitorIndex;
    private long _frame;
    private long _monitorsFrame = -1;
    private readonly List<MonitorInfo> _monitors = [];

    /// <summary>Takes the initial settings from the config. Called while the app is being built.</summary>
    internal void Configure(Client.WindowConfig config)
    {
        _fullscreen = config.Fullscreen;
        _fullscreenMode = config.FullscreenMode;
        _vsync = config.VSync;
        _appliedVSync = config.VSync; // set as a window hint before the window is created
        _targetFps = config.TargetFps;
        _pendingMonitor = config.Monitor;
        _windowedSize = (config.Width, config.Height);
        _scaleWithDpi = config.ScaleWithDpi;
        _startMaximized = config.Maximized;
    }

    /// <summary>
    /// Resizes the window's drawable area, at the start of the next frame. In fullscreen, the size is kept and used
    /// when the window returns to windowed mode.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive.</exception>
    public void SetSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _pendingSize = (width, height);
    }

    /// <summary>
    /// Whether the window is fullscreen, in <see cref="FullscreenMode"/>. Setting it takes effect at the start of the
    /// next frame; the getter returns the requested state.
    /// </summary>
    public bool Fullscreen
    {
        get => _fullscreen;
        set => _fullscreen = value;
    }

    /// <summary>
    /// How <see cref="Fullscreen"/> fills the screen: a borderless window the size of the monitor (the default; fast
    /// to switch, friendly to alt-tab) or exclusive fullscreen at the monitor's resolution. Changing it while
    /// fullscreen switches mode at the start of the next frame.
    /// </summary>
    public FullscreenMode FullscreenMode
    {
        get => _fullscreenMode;
        set => _fullscreenMode = value;
    }

    /// <summary>
    /// Sync presentation to the display's refresh rate. Takes effect at the start of the next frame. While it is on and
    /// <see cref="TargetFps"/> is 0, the frame rate is also capped at the current monitor's refresh rate (60 if unknown),
    /// re-read when the window moves to another monitor: a guard against drivers that ignore vsync, which would
    /// otherwise spin the GPU at thousands of frames per second.
    /// </summary>
    public bool VSync
    {
        get => _vsync;
        set => _vsync = value;
    }

    /// <summary>
    /// Frame cap (mostly useful with <see cref="VSync"/> off); 0 = uncapped, or the monitor's refresh rate while
    /// <see cref="VSync"/> is on. Takes effect at the start of the next frame.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int TargetFps
    {
        get => _targetFps;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _targetFps = value;
        }
    }

    /// <summary>
    /// The monitor the window is on (an index into <see cref="Monitors"/>). Setting it moves the window there (centered
    /// when windowed) at the start of the next frame; the getter then returns the requested monitor.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The index is not a connected monitor (checked once the window is open).</exception>
    public int MonitorIndex
    {
        get => _pendingMonitor ?? _monitorIndex;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            if (_open && value >= Raylib.GetMonitorCount()) throw new ArgumentOutOfRangeException(nameof(value), value, "There is no monitor with that index.");
            _pendingMonitor = value;
        }
    }

    /// <summary>
    /// The connected monitors: name, size and refresh rate of each. Read from the system when first accessed in a
    /// frame (allocates then); empty before the window opens. Call from the main thread.
    /// </summary>
    public IReadOnlyList<MonitorInfo> Monitors
    {
        get
        {
            if (!_open || _monitorsFrame == _frame) return _monitors;
            _monitorsFrame = _frame;
            _monitors.Clear();
            var count = Raylib.GetMonitorCount();
            for (var i = 0; i < count; i++)
                _monitors.Add(new MonitorInfo(i, MonitorName(i), Raylib.GetMonitorWidth(i), Raylib.GetMonitorHeight(i), Raylib.GetMonitorRefreshRate(i)));
            return _monitors;
        }
    }

    private static unsafe string MonitorName(int index) =>
        System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)Raylib.GetMonitorName(index)) ?? "";

    /// <summary>Applies requested settings. Called by the runner at the start of each frame, before <see cref="Refresh"/>.</summary>
    internal void ApplyPending()
    {
        if (!_open) return;
        var wantMode = _fullscreen ? _fullscreenMode : (FullscreenMode?)null;
        var monitor = _pendingMonitor;
        _pendingMonitor = null;
        if (monitor is { } m && (m >= Raylib.GetMonitorCount() || m == Raylib.GetCurrentMonitor())) monitor = null;

        // Leave fullscreen first if it must end or change (mode or monitor).
        if (_appliedFullscreen is { } current && (wantMode != current || monitor != null))
        {
            if (current == FullscreenMode.Borderless) Raylib.ToggleBorderlessWindowed();
            else Raylib.ToggleFullscreen();
            _appliedFullscreen = null;
            Raylib.SetWindowSize(_windowedSize.W, _windowedSize.H);
        }
        if (monitor is { } target) Raylib.SetWindowMonitor(target);
        if (_pendingSize is { } size)
        {
            _pendingSize = null;
            _windowedSize = size;
            if (_appliedFullscreen == null) Raylib.SetWindowSize(size.W, size.H);
        }
        if (wantMode is { } mode && _appliedFullscreen == null)
        {
            _windowedSize = (Raylib.GetScreenWidth(), Raylib.GetScreenHeight());
            if (mode == FullscreenMode.Borderless) Raylib.ToggleBorderlessWindowed();
            else
            {
                var on = Raylib.GetCurrentMonitor();
                Raylib.SetWindowSize(Raylib.GetMonitorWidth(on), Raylib.GetMonitorHeight(on));
                Raylib.ToggleFullscreen();
            }
            _appliedFullscreen = mode;
        }
        if (_vsync != _appliedVSync)
        {
            if (_vsync) Raylib.SetWindowState(ConfigFlags.VSyncHint);
            else Raylib.ClearWindowState(ConfigFlags.VSyncHint);
            _appliedVSync = _vsync;
        }
        var fps = _targetFps;
        if (fps == 0 && _vsync) fps = MonitorRefreshCap();
        if (fps != _appliedFps)
        {
            Raylib.SetTargetFPS(fps);
            _appliedFps = fps;
        }
    }

    /// <summary>The current monitor's refresh rate (60 when the system reports 0), re-read only when the monitor changes.</summary>
    private int MonitorRefreshCap()
    {
        var monitor = Raylib.GetCurrentMonitor();
        if (monitor != _capMonitor)
        {
            _capMonitor = monitor;
            var hz = Raylib.GetMonitorRefreshRate(monitor);
            _capRefresh = hz > 0 ? hz : 60;
        }
        return _capRefresh;
    }

    /// <summary>
    /// Called by the runner once the native window exists (created hidden): moves it to the configured monitor, sizes it
    /// for the display scale, shows it, then applies fullscreen and the frame cap.
    /// </summary>
    internal void Opened()
    {
        _open = true;
        if (_pendingMonitor is { } m && m < Raylib.GetMonitorCount() && m != Raylib.GetCurrentMonitor()) Raylib.SetWindowMonitor(m);
        _pendingMonitor = null;
        ContentScale = DisplayScale.Read();
        if (_scaleWithDpi && MathF.Abs(ContentScale - 1f) > 0.01f) SizeForScale();
        _windowedSize = (Raylib.GetScreenWidth(), Raylib.GetScreenHeight());
        Raylib.ClearWindowState(ConfigFlags.HiddenWindow);
        if (_startMaximized) Raylib.MaximizeWindow();
        ApplyPending();
        Refresh();
    }

    /// <summary>Multiplies the window's logical size by <see cref="ContentScale"/>, clamped to the work area, and centres it there.</summary>
    private void SizeForScale()
    {
        var (x, y, w, h) = DisplayScale.WorkArea();
        // Leave room for the title bar and borders, which aren't part of the drawable size.
        var frame = (int)MathF.Ceiling(32 * ContentScale);
        var width = Math.Clamp((int)MathF.Round(_windowedSize.W * ContentScale), 1, Math.Max(1, w - frame / 2));
        var height = Math.Clamp((int)MathF.Round(_windowedSize.H * ContentScale), 1, Math.Max(1, h - frame));
        Raylib.SetWindowSize(width, height);
        Raylib.SetWindowPosition(x + (w - width) / 2, y + Math.Max(frame, (h - height + frame) / 2));
    }

    /// <summary>Called by the runner before closing the native window.</summary>
    internal void Closed() => _open = false;

    /// <summary>Samples size and focus. Called by the runner at the start of each frame.</summary>
    internal void Refresh()
    {
        Width = Raylib.GetScreenWidth();
        Height = Raylib.GetScreenHeight();
        IsFocused = Raylib.IsWindowFocused();
        var scale = DisplayScale.Read();
        if (MathF.Abs(scale - ContentScale) > 0.001f)
        {
            ContentScale = scale;
            ContentScaleVersion++;
        }
        _monitorIndex = Raylib.GetCurrentMonitor();
        _frame++;
    }

    /// <summary>Takes the queued screenshot path, if any.</summary>
    internal string? TakeScreenshotRequest()
    {
        var path = _pendingScreenshot;
        _pendingScreenshot = null;
        return path;
    }

    // ---------------------------------------------------------------- closing

    private readonly WindowCloseRequest _closeRequest = new();
    private bool _closeAsked;

    /// <summary>
    /// Raised on the main thread when the player asks to close the window: the title bar's close button (X), Alt+F4,
    /// the exit key (<c>WindowConfig.ExitOnEscape</c>), or <see cref="RequestClose"/>. Set
    /// <see cref="WindowCloseRequest.Cancel"/> to keep running, for example to ask about unsaved changes first, then
    /// call <see cref="App.RequestExit"/> when the player confirms. Without handlers, the window closes and the app exits.
    /// </summary>
    /// <remarks>
    /// <para>Handlers run between frames, in the order added. A handler that throws is logged and doesn't cancel. The
    /// request object is reused, so don't keep it.</para>
    /// <para><b>Backend note.</b> The close button and exit key reach Yeti through raylib's <c>WindowShouldClose</c>.
    /// The raylib build Raylib-cs 8.1.0 ships (raylib 6.0, desktop GLFW backend, GLFW 3.4 on Linux) clears that flag
    /// every frame (<c>PollInputEvents</c> resets GLFW's should-close flag), so after a cancel each new click is a new
    /// request. raylib's SDL and RGFW backends instead latch the flag and offer no call to clear it; Yeti asks only when
    /// the flag turns on, so a cancelled close isn't asked again every frame there, but the close button then stays
    /// silent until the window is recreated. <see cref="RequestClose"/> works the same on every backend.</para>
    /// </remarks>
    public event Action<WindowCloseRequest>? CloseRequested;

    /// <summary>
    /// Asks to close the window as its close button does: <see cref="CloseRequested"/> handlers run before the next
    /// frame and may cancel; otherwise the app exits. Use <see cref="App.RequestExit"/> to exit without asking.
    /// </summary>
    public void RequestClose() => _closeAsked = true;

    /// <summary>Takes a close asked for with <see cref="RequestClose"/>, if any.</summary>
    internal bool TakeCloseRequest()
    {
        var asked = _closeAsked;
        _closeAsked = false;
        return asked;
    }

    /// <summary>
    /// Runs the <see cref="CloseRequested"/> handlers for a close the player asked for. True when the window should
    /// close (no handler cancelled); a handler that throws is logged through <paramref name="log"/> and doesn't cancel.
    /// </summary>
    internal bool ConfirmClose(Microsoft.Extensions.Logging.ILogger? log)
    {
        if (CloseRequested is not { } handlers) return true;
        _closeRequest.Reset();
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<WindowCloseRequest>)handler)(_closeRequest); }
            catch (Exception e) { log?.LogError(e, "A Window.CloseRequested handler threw; the window closes unless another handler cancels."); }
        }
        return !_closeRequest.Cancel;
    }
}

/// <summary>A request to close the window, passed to <see cref="Window.CloseRequested"/> handlers.</summary>
public sealed class WindowCloseRequest
{
    internal WindowCloseRequest() { }

    /// <summary>
    /// Set to true to keep the window open. Once a handler sets it, it stays set for the later handlers: setting it back
    /// to false is ignored, so one handler can't overrule another's reason to stay open.
    /// </summary>
    public bool Cancel
    {
        get => _cancel;
        set => _cancel |= value;
    }

    private bool _cancel;

    /// <summary>Starts a new request.</summary>
    internal void Reset() => _cancel = false;
}

/// <summary>How <see cref="Window.Fullscreen"/> fills the screen.</summary>
public enum FullscreenMode
{
    /// <summary>A borderless window covering the monitor at its desktop resolution. The default.</summary>
    Borderless,

    /// <summary>Exclusive fullscreen; the monitor's video mode is set to the window size (the monitor's own resolution).</summary>
    Exclusive,
}

/// <summary>A connected monitor, from <see cref="Window.Monitors"/>.</summary>
/// <param name="Index">The monitor's index, for <see cref="Window.MonitorIndex"/>.</param>
/// <param name="Name">The system's name for it.</param>
/// <param name="Width">Current width in pixels.</param>
/// <param name="Height">Current height in pixels.</param>
/// <param name="RefreshRate">Refresh rate in Hz.</param>
public readonly record struct MonitorInfo(int Index, string Name, int Width, int Height, int RefreshRate);
