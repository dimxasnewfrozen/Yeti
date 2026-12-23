using Microsoft.Extensions.Logging;
using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The SDL3 window (docs/design/sdl3-backend.md 4.1). Like the raylib window it remembers what it last applied, so
/// <see cref="Apply"/> touches SDL only for settings that changed: fullscreen is left before a mode or monitor change,
/// and the windowed size is kept while fullscreen.
/// </summary>
/// <remarks>
/// Sizes: <see cref="WindowSample.Width"/>/<see cref="WindowSample.Height"/> are SDL's window coordinates (the space mouse
/// and touch positions are in) and <see cref="WindowSample.RenderWidth"/>/<see cref="WindowSample.RenderHeight"/> its
/// pixels. On Windows they are equal, both physical pixels, as with raylib; on Wayland and macOS with a scaled display
/// the window is in points and the pixels are more. The content scale is relative to window coordinates (display scale
/// ÷ pixel density), so <see cref="WindowOptions.ScaleWithDpi"/> doesn't scale a window the system already scales.
/// <para>
/// The SDL_gpu device reaches the window through <see cref="Sdl3Platform.Surface"/>: <see cref="Handle"/> is
/// the <c>SDL_Window*</c> to claim, and <see cref="VSync"/>, <see cref="MsaaSamples"/> and <see cref="Minimized"/> are
/// the settings it applies to the swapchain and back buffer. The frame cap is applied here, in <see cref="Present"/>.
/// </para>
/// </remarks>
internal sealed class Sdl3WindowSurface(Sdl3Platform platform) : IWindowSurface
{
    private bool _scaleWithDpi;
    private bool _startMaximized;
    private (int W, int H) _windowedSize;
    private WindowMode _applied = WindowMode.Windowed;
    private int _appliedFps = -1;
    private uint _capDisplay;
    private int _capRefresh;
    private ulong _lastFrameEnd;
    private uint[] _displays = [];
    private bool _displaysStale = true;

    /// <summary>The <c>SDL_Window*</c>, or 0 before <see cref="Create"/> and after <see cref="Close"/>. For the GPU device.</summary>
    internal nint Handle { get; private set; }

    /// <summary>The window's SDL id, to match window events.</summary>
    internal uint Id { get; private set; }

    /// <summary>Whether Escape asks to close the window.</summary>
    internal bool ExitOnEscape { get; private set; }

    /// <summary>The vsync wanted (at creation, then by <see cref="Apply"/>); the GPU device sets the swapchain's present mode from it.</summary>
    internal bool VSync { get; private set; }

    /// <summary>The multisample count asked for at creation; 0 = off. The GPU device sizes its back buffer with it.</summary>
    internal int MsaaSamples { get; private set; }

    /// <summary>Whether the window is minimized (no swapchain image to draw to).</summary>
    internal bool Minimized => Handle != 0 && (SDL.GetWindowFlags(Handle) & SDL.WindowFlags.Minimized) != 0;

    /// <summary>Whether the window has keyboard focus.</summary>
    internal bool Focused => Handle != 0 && (SDL.GetWindowFlags(Handle) & SDL.WindowFlags.InputFocus) != 0;

    /// <summary>The window's size in window coordinates (0×0 before it exists).</summary>
    internal (int Width, int Height) Size
    {
        get
        {
            if (Handle == 0) return default;
            SDL.GetWindowSize(Handle, out var w, out var h);
            return (w, h);
        }
    }

    /// <inheritdoc />
    public void Create(in WindowOptions options, ILogger log)
    {
        platform.Initialize(log);
        // Hidden until Show has its monitor and display-scaled size. The GPU device claims the window, and a window made
        // for its driver up front (Vulkan; Metal on macOS) isn't re-created then. Without a Vulkan loader that flag fails,
        // so retry without it (creating the device then reports the missing driver).
        var flags = SDL.WindowFlags.Hidden | SDL.WindowFlags.HighPixelDensity;
        if (options.Resizable) flags |= SDL.WindowFlags.Resizable;
        var metal = SdlGpu.Platform.Driver == "metal";
        var handle = SDL.CreateWindow(options.Title, options.Width, options.Height, flags | (metal ? SDL.WindowFlags.Metal : SDL.WindowFlags.Vulkan));
        if (handle == 0)
        {
            log.LogWarning("SDL3 could not create a {Driver} window ({Error}); trying a plain one.", metal ? "Metal" : "Vulkan", SDL.GetError());
            handle = SDL.CreateWindow(options.Title, options.Width, options.Height, flags);
        }
        if (handle == 0) throw new InvalidOperationException("SDL3 could not create the window: " + SDL.GetError());
        Handle = handle;
        Id = SDL.GetWindowID(handle);
        SDL.StartTextInput(handle); // always on, like raylib's character queue
        ExitOnEscape = options.ExitOnEscape;
        VSync = options.VSync;
        MsaaSamples = options.MsaaSamples;
        _windowedSize = (options.Width, options.Height);
        _scaleWithDpi = options.ScaleWithDpi;
        _startMaximized = options.Maximized;
        _displaysStale = true;
        _lastFrameEnd = SDL.GetTicksNS();
        Sdl3Importers.Instance.WindowOpened(options.MsaaSamples > 0); // the built-in font exists from here on, as with raylib
    }

    /// <inheritdoc />
    public float Show(int? monitor)
    {
        if (monitor is { } m && m < MonitorCount && m != CurrentMonitor()) MoveToMonitor(m);
        var scale = ContentScale();
        if (_scaleWithDpi && MathF.Abs(scale - 1f) > 0.01f) SizeForScale(scale);
        _windowedSize = Size;
        SDL.ShowWindow(Handle);
        if (_startMaximized) SDL.MaximizeWindow(Handle);
        return scale;
    }

    /// <summary>Multiplies the window's size by <paramref name="scale"/>, clamped to the work area, and centres it there (as the raylib window does).</summary>
    private void SizeForScale(float scale)
    {
        var display = SDL.GetDisplayForWindow(Handle);
        if (!SDL.GetDisplayUsableBounds(display, out var area)) return;
        // Leave room for the title bar and borders, which aren't part of the drawable size.
        var frame = (int)MathF.Ceiling(32 * scale);
        var width = Math.Clamp((int)MathF.Round(_windowedSize.W * scale), 1, Math.Max(1, area.W - frame / 2));
        var height = Math.Clamp((int)MathF.Round(_windowedSize.H * scale), 1, Math.Max(1, area.H - frame));
        SDL.SetWindowSize(Handle, width, height);
        SDL.SetWindowPosition(Handle, area.X + (area.W - width) / 2, area.Y + Math.Max(frame, (area.H - height + frame) / 2));
    }

    /// <inheritdoc />
    /// <remarks>Set by <see cref="Sdl3Platform.PumpEvents"/> for this frame's events only, so each click is a new request.</remarks>
    public bool ShouldClose() => platform.CloseRequested;

    /// <inheritdoc />
    public void Apply(in WindowRequest request)
    {
        var wantMode = request.Mode;
        var monitor = request.Monitor;
        if (monitor is { } m && (m >= MonitorCount || m == CurrentMonitor())) monitor = null;

        // Leave fullscreen first if it must end or change (mode or monitor).
        if (_applied != WindowMode.Windowed && (wantMode != _applied || monitor != null))
        {
            SDL.SetWindowFullscreen(Handle, false);
            _applied = WindowMode.Windowed;
            SDL.SetWindowSize(Handle, _windowedSize.W, _windowedSize.H);
        }
        if (monitor is { } target) MoveToMonitor(target);
        if (request.Size is { } size)
        {
            _windowedSize = size;
            if (_applied == WindowMode.Windowed) SDL.SetWindowSize(Handle, size.Width, size.Height);
        }
        if (wantMode != WindowMode.Windowed && _applied == WindowMode.Windowed)
        {
            _windowedSize = Size;
            if (wantMode == WindowMode.Borderless) SDL.SetWindowFullscreenMode(Handle, 0); // desktop fullscreen
            else SetExclusiveMode();
            SDL.SetWindowFullscreen(Handle, true);
            _applied = wantMode;
        }
        VSync = request.VSync; // the GPU device applies it to the swapchain
        var fps = request.TargetFps;
        if (fps == 0 && request.VSync) fps = MonitorRefreshCap();
        _appliedFps = fps;
    }

    /// <summary>Exclusive fullscreen at the monitor's desktop resolution and refresh rate.</summary>
    private void SetExclusiveMode()
    {
        var display = SDL.GetDisplayForWindow(Handle);
        if (SDL.GetDesktopDisplayMode(display) is { } desktop
            && SDL.GetClosestFullscreenDisplayMode(display, desktop.W, desktop.H, desktop.RefreshRate, false, out var mode))
            SDL.SetWindowFullscreenMode(Handle, mode);
        else
            SDL.SetWindowFullscreenMode(Handle, 0); // no mode list: desktop fullscreen
    }

    private void MoveToMonitor(int index)
    {
        var display = Displays()[index];
        var centered = (int)SDL.WindowPosCenteredDisplay((int)display);
        SDL.SetWindowPosition(Handle, centered, centered);
    }

    /// <summary>The current monitor's refresh rate (60 when the system reports 0), re-read only when the monitor changes.</summary>
    private int MonitorRefreshCap()
    {
        var display = SDL.GetDisplayForWindow(Handle);
        if (display != _capDisplay || _capRefresh == 0)
        {
            _capDisplay = display;
            var hz = SDL.GetCurrentDisplayMode(display) is { } mode ? (int)MathF.Round(mode.RefreshRate) : 0;
            _capRefresh = hz > 0 ? hz : 60;
        }
        return _capRefresh;
    }

    /// <inheritdoc />
    public WindowSample Sample()
    {
        SDL.GetWindowSize(Handle, out var width, out var height);
        SDL.GetWindowSizeInPixels(Handle, out var pixelWidth, out var pixelHeight);
        return new WindowSample(width, height, Focused, ContentScale(), CurrentMonitor(), pixelWidth, pixelHeight);
    }

    /// <summary>The content scale in window coordinates: 1 at 100 %, 1.5 at 150 % on Windows; 1 where the system scales the window (Retina).</summary>
    private float ContentScale()
    {
        var display = SDL.GetWindowDisplayScale(Handle);
        var density = SDL.GetWindowPixelDensity(Handle);
        var scale = density > 0 ? display / density : display;
        return scale > 0 && float.IsFinite(scale) ? scale : 1f;
    }

    /// <inheritdoc />
    public void SetTitle(string title) => SDL.SetWindowTitle(Handle, title);

    /// <inheritdoc />
    /// <remarks><c>SDL_SetWindowRelativeMouseMode</c>: SDL hides the cursor and gives it back while the window has no focus.</remarks>
    public void CaptureMouse(bool on) => SDL.SetWindowRelativeMouseMode(Handle, on);

    /// <inheritdoc />
    /// <remarks>Nothing to do: events were pumped by <see cref="Sdl3Platform.PumpEvents"/>, and the frame is timed from one <see cref="Present"/> to the next.</remarks>
    public void BeginFrame() { }

    /// <inheritdoc />
    /// <remarks>
    /// The GPU device presents at its end of frame; this waits for the frame cap, timed from the last
    /// <see cref="Present"/> as raylib's <c>EndDrawing</c> does (events, update and drawing all count), with
    /// <c>SDL_DelayPrecise</c>.
    /// </remarks>
    public void Present()
    {
        var now = SDL.GetTicksNS();
        if (_appliedFps > 0)
        {
            var period = 1_000_000_000UL / (ulong)_appliedFps;
            var elapsed = now - _lastFrameEnd;
            if (elapsed < period)
            {
                SDL.DelayPrecise(period - elapsed);
                now = SDL.GetTicksNS();
            }
        }
        _lastFrameEnd = now;
        platform.FramePresented(now);
    }

    /// <inheritdoc />
    public int MonitorCount => Displays().Length;

    /// <inheritdoc />
    public PlatformMonitor GetMonitor(int index)
    {
        var display = Displays()[index];
        var name = SDL.GetDisplayName(display) ?? "";
        return SDL.GetCurrentDisplayMode(display) is { } mode
            ? new PlatformMonitor(name, mode.W, mode.H, (int)MathF.Round(mode.RefreshRate))
            : new PlatformMonitor(name, 0, 0, 0);
    }

    /// <summary>The index of the monitor the window is on (0 when unknown).</summary>
    private int CurrentMonitor()
    {
        var index = Array.IndexOf(Displays(), SDL.GetDisplayForWindow(Handle));
        return Math.Max(index, 0);
    }

    /// <summary>Marks the monitor list for re-reading (a display was added, removed or moved).</summary>
    internal void DisplaysChanged() => _displaysStale = true;

    /// <summary>The connected displays' ids, read again only after a display event (no per-frame allocation).</summary>
    private uint[] Displays()
    {
        if (_displaysStale)
        {
            _displays = SDL.GetDisplays(out _) ?? [];
            _displaysStale = false;
        }
        return _displays;
    }

    /// <inheritdoc />
    public void Close()
    {
        if (Handle != 0)
        {
            SDL.StopTextInput(Handle);
            SDL.DestroyWindow(Handle);
        }
        Handle = 0;
        Id = 0;
        Sdl3Importers.Instance.WindowClosed();
        platform.Shutdown();
    }
}
