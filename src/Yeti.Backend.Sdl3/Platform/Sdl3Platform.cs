using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SDL3;
using Yeti.Backend.Raylib;
using Yeti.Input;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// Makes the GPU device on the SDL3 window: the one seam that lets a backend reuse SDL3's
/// window, input and audio with a device of its own, such as the native Vulkan backend's. <paramref name="window"/> is
/// already created; the device may claim it.
/// </summary>
internal delegate IGpuDevice? Sdl3DeviceFactory(Sdl3WindowSurface window, in DeviceOptions options);

/// <summary>
/// SDL3's platform services (docs/design/sdl3-backend.md 4): the window (<see cref="Sdl3WindowSurface"/>), input
/// (<see cref="Sdl3Input"/>), clipboard, cursors, time and SDL's log routed to the app log. Audio is raylib's raudio
/// (<see cref="RaylibAudio"/>, design 4.3): it needs no raylib window, so only its audio device opens.
/// </summary>
/// <remarks>
/// Nothing touches SDL until the runner creates the window (<see cref="Sdl3WindowSurface.Create"/>), which initializes
/// SDL's video and gamepad subsystems; closing the window releases cursors and gamepads and quits SDL. Main thread only.
/// The GPU device (<see cref="Sdl3GpuDevice"/>) claims the window; the runner disposes it before the window closes.
/// </remarks>
internal sealed class Sdl3Platform : IPlatform
{
    private static readonly SDL.LogOutputFunction LogOutput = WriteLog; // kept alive: SDL holds a pointer to it
    private static ILogger _log = NullLogger.Instance;

    private readonly Sdl3WindowSurface _window;
    private readonly Sdl3Input _input;
    private readonly Sdl3DeviceFactory _deviceFactory;
    private readonly RaylibAudio _audio = new();
    private readonly nint[] _cursors = new nint[Enum.GetValues<CursorShape>().Length];
    private bool _initialized;
    private bool _cursorVisible = true;
    private RectI? _textInputArea;
    private readonly Dictionary<Key, string?> _keyNames = [];
    private ulong _fpsStart;
    private int _fpsFrames;

    /// <summary>Creates the platform with the SDL_gpu device; SDL is initialized later, with the window.</summary>
    public Sdl3Platform() : this("sdl3", Sdl3GpuDevice.Create) { }

    /// <summary>
    /// Creates the platform for a backend that brings its own GPU device on SDL3's window (design D10): the native
    /// Vulkan backend. SDL is initialized later, with the window.
    /// </summary>
    /// <param name="name">The backend's name, for logs (<see cref="Name"/>).</param>
    /// <param name="deviceFactory">Makes the device in <see cref="CreateDevice"/>, once the window exists.</param>
    internal Sdl3Platform(string name, Sdl3DeviceFactory deviceFactory)
    {
        Name = name;
        _deviceFactory = deviceFactory;
        _window = new Sdl3WindowSurface(this);
        _input = new Sdl3Input(WindowSize, () => _window.Focused);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>The app log SDL's messages go to, once the window has started SDL (a null logger before).</summary>
    internal static ILogger Log => _log;

    /// <inheritdoc />
    /// <remarks>
    /// Printable keys only (letters, digits and punctuation), through <c>SDL_GetKeyFromScancode</c> and
    /// <c>SDL_GetKeyName</c>, cached until the keyboard layout changes. Named keys (Space, Enter, F1) keep Yeti's own
    /// names. Null before SDL is initialized.
    /// </remarks>
    public string? KeyName(Key key)
    {
        if (!_initialized || !(key is >= Key.Apostrophe and <= Key.Grave)) return null;
        if (_keyNames.TryGetValue(key, out var cached)) return cached;
        var code = SDL.GetKeyFromScancode((SDL.Scancode)Sdl3InputMapping.ToScancode(key), SDL.Keymod.None, false);
        var name = SDL.GetKeyName(code);
        cached = string.IsNullOrEmpty(name) ? null : name;
        _keyNames[key] = cached;
        return cached;
    }

    /// <inheritdoc />
    public bool HasGpu => true;

    /// <summary>The window, with the <c>SDL_Window*</c> (<see cref="Sdl3WindowSurface.Handle"/>) the GPU device claims.</summary>
    internal Sdl3WindowSurface Surface => _window;

    /// <inheritdoc />
    /// <remarks>
    /// By default an SDL_gpu device over Vulkan that claims the window (<see cref="Sdl3GpuDevice.Create"/>); a backend
    /// built on this platform makes its own (<see cref="Sdl3DeviceFactory"/>).
    /// </remarks>
    /// <exception cref="InvalidOperationException">The window isn't created yet, or there is no Vulkan device.</exception>
    public IGpuDevice? CreateDevice(in DeviceOptions options) => _deviceFactory(_window, options);

    /// <inheritdoc />
    public IWindowSurface Window => _window;

    /// <inheritdoc />
    public IPlatformInput Input => _input;

    /// <inheritdoc />
    public IAudioBackend Audio => _audio;

    /// <summary>Whether this frame's events asked to close the window (close button, Alt+F4, quit, or Escape when enabled).</summary>
    internal bool CloseRequested { get; private set; }

    /// <inheritdoc />
    /// <remarks>Main thread. SDL returns an empty string for an empty clipboard, reported as null.</remarks>
    public string? GetClipboard()
    {
        if (!_initialized) return null;
        var text = SDL.GetClipboardText();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <inheritdoc />
    /// <remarks>A failure (another process holds the clipboard, or the session may not use it) is logged as a warning.</remarks>
    public void SetClipboard(string text)
    {
        if (_initialized && !SDL.SetClipboardText(text))
            _log.LogWarning("SDL3 could not set the clipboard: {Error}", SDL.GetError());
    }

    /// <inheritdoc />
    /// <remarks>System cursors are created on first use and cached until the window closes.</remarks>
    public void SetCursor(CursorShape shape)
    {
        if (!_initialized) return;
        var i = (int)shape;
        if ((uint)i >= (uint)_cursors.Length) i = (int)CursorShape.Default;
        if (_cursors[i] == 0) _cursors[i] = SDL.CreateSystemCursor((SDL.SystemCursor)Sdl3InputMapping.ToSystemCursor((CursorShape)i));
        if (_cursors[i] != 0) SDL.SetCursor(_cursors[i]);
    }

    /// <inheritdoc />
    /// <remarks><c>SDL_ShowCursor</c>/<c>SDL_HideCursor</c>, called only when the value changes.</remarks>
    public bool CursorVisible
    {
        get => _cursorVisible;
        set
        {
            if (value == _cursorVisible) return;
            _cursorVisible = value;
            if (!_initialized) return;
            if (value) SDL.ShowCursor();
            else SDL.HideCursor();
        }
    }

    /// <inheritdoc />
    /// <remarks><c>SDL_SetTextInputArea</c> on the window, with the cursor at the area's left edge; only when it changes.</remarks>
    public void SetTextInputArea(RectI? area)
    {
        if (area == _textInputArea) return;
        _textInputArea = area;
        if (!_initialized || _window.Handle == 0) return;
        bool ok;
        if (area is { } a)
        {
            var rect = new SDL.Rect { X = a.X, Y = a.Y, W = a.Width, H = a.Height };
            ok = SDL.SetTextInputArea(_window.Handle, in rect, 0);
        }
        else
        {
            ok = SDL.SetTextInputArea(_window.Handle, 0, 0);
        }
        if (!ok) _log.LogDebug("SDL3 could not set the text input area: {Error}", SDL.GetError());
    }

    /// <inheritdoc />
    public double Now => _initialized ? SDL.GetTicksNS() / 1e9 : 0;

    /// <inheritdoc />
    /// <remarks>Frames presented over the last whole second.</remarks>
    public int Fps { get; private set; }

    /// <inheritdoc />
    /// <remarks>
    /// The <c>SDL_PollEvent</c> loop, at the start of each frame: it feeds the input, the window's close request (this
    /// frame only, so a cancelled close can be asked again) and the monitor list.
    /// </remarks>
    public void PumpEvents()
    {
        CloseRequested = false;
        _dropped.Clear();
        if (!_initialized) return;
        _input.BeginEvents();
        while (SDL.PollEvent(out var e))
        {
            switch ((SDL.EventType)e.Type)
            {
                case SDL.EventType.Quit:
                    CloseRequested = true;
                    break;
                case SDL.EventType.WindowCloseRequested when e.Window.WindowID == _window.Id:
                    CloseRequested = true;
                    break;
                case SDL.EventType.KeyDown when _window.ExitOnEscape && e.Key.Scancode == SDL.Scancode.Escape && !e.Key.Repeat:
                    CloseRequested = true;
                    _input.Handle(e); // the key still reaches input (raylib reports it too)
                    break;
                case >= SDL.EventType.DisplayFirst and <= SDL.EventType.DisplayLast:
                    _window.DisplaysChanged();
                    break;
                case SDL.EventType.DropFile:
                    if (Marshal.PtrToStringUTF8(e.Drop.Data) is { Length: > 0 } file) _dropped.Add(new DroppedFile(file, new Vector2(e.Drop.X, e.Drop.Y)));
                    break;
                case SDL.EventType.KeymapChanged:
                    _keyNames.Clear(); // the player switched keyboard layout
                    _input.Handle(e);
                    break;
                default:
                    _input.Handle(e);
                    break;
            }
        }
        AnswerDialog();
    }

    private readonly List<DroppedFile> _dropped = [];

    /// <inheritdoc />
    /// <remarks>SDL's drop events, whose position is where the mouse let go.</remarks>
    public IReadOnlyList<DroppedFile> DroppedFiles => _dropped;

    private readonly Lock _dialogGate = new();
    private (string[] Files, string? Error)? _dialogAnswer; // SDL may answer on another thread; handed over in PumpEvents
    private FileDialogRequest? _dialog;
    private SDL.DialogFileFilter[] _dialogFilters = []; // SDL reads them until the dialog closes
    private SDL.DialogFileCallback? _dialogCallback;

    /// <inheritdoc />
    /// <remarks><c>SDL_ShowOpenFileDialog</c>. One dialog at a time: asking again while one is open is refused.</remarks>
    public bool ShowOpenFileDialog(FileDialogRequest request)
    {
        if (!_initialized || _dialog != null) return false;
        _dialog = request;
        _dialogFilters = GC.AllocateArray<SDL.DialogFileFilter>(request.Filters.Count, pinned: true);
        for (var i = 0; i < _dialogFilters.Length; i++) _dialogFilters[i] = new SDL.DialogFileFilter(request.Filters[i].Name, string.Join(';', request.Filters[i].Extensions));
        _dialogCallback ??= OnDialog;
        SDL.ShowOpenFileDialog(_dialogCallback, 0, _window.Handle, _dialogFilters, _dialogFilters.Length, null, request.Many);
        return true;
    }

    private void OnDialog(nint userData, nint files, int filter)
    {
        var chosen = new List<string>();
        if (files != 0)
            for (var i = 0; Marshal.ReadIntPtr(files, i * nint.Size) is var at and not 0; i++)
                if (Marshal.PtrToStringUTF8(at) is { Length: > 0 } file) chosen.Add(file);
        lock (_dialogGate) _dialogAnswer = ([.. chosen], files == 0 ? SDL.GetError() : null);
    }

    private void AnswerDialog()
    {
        (string[] Files, string? Error) answer;
        lock (_dialogGate)
        {
            if (_dialogAnswer is not { } found) return;
            (answer, _dialogAnswer) = (found, null);
        }
        var request = _dialog;
        _dialog = null;
        foreach (var filter in _dialogFilters) filter.Dispose();
        _dialogFilters = [];
        request?.Done(answer.Files, answer.Error);
    }

    /// <summary>Initializes SDL (video and gamepads), its hints and its log. Called by <see cref="Sdl3WindowSurface.Create"/>.</summary>
    internal void Initialize(ILogger log)
    {
        if (_initialized) return;
        _log = log;
        SDL.SetLogOutputFunction(LogOutput, 0);
        SDL.SetHint(SDL.Hints.AppName, "Yeti");
        SDL.SetHint(SDL.Hints.NoSignalHandlers, "1");                // Ctrl+C ends the process, as with raylib
        SDL.SetHint(SDL.Hints.JoystickAllowBackgroundEvents, "1");   // GLFW reads pads while unfocused too
        SDL.SetHint(SDL.Hints.MouseTouchEvents, "1");                // the mouse is a touch point (raylib parity)
        if (!SDL.Init(SDL.InitFlags.Video | SDL.InitFlags.Gamepad))
            throw new InvalidOperationException("SDL3 could not start its video and gamepad subsystems: " + SDL.GetError());
        _initialized = true;
        _fpsStart = SDL.GetTicksNS();
        _fpsFrames = 0;
    }

    /// <summary>Counts a presented frame for <see cref="Fps"/>.</summary>
    internal void FramePresented(ulong now)
    {
        _fpsFrames++;
        var elapsed = now - _fpsStart;
        if (elapsed < 1_000_000_000UL) return;
        Fps = (int)Math.Round(_fpsFrames * 1e9 / elapsed);
        _fpsStart = now;
        _fpsFrames = 0;
    }

    /// <summary>Releases cursors and gamepads and quits SDL. Called by <see cref="Sdl3WindowSurface.Close"/>, after the GPU device is gone.</summary>
    internal void Shutdown()
    {
        if (!_initialized) return;
        _input.CloseAll();
        for (var i = 0; i < _cursors.Length; i++)
        {
            if (_cursors[i] != 0) SDL.DestroyCursor(_cursors[i]);
            _cursors[i] = 0;
        }
        SDL.Quit();
        _initialized = false;
        _log = NullLogger.Instance;
    }

    private Vector2 WindowSize()
    {
        var (w, h) = _window.Size;
        return new Vector2(w, h);
    }

    /// <summary>SDL's log, routed to the app log: SDL's priorities map to log levels, and the category is named.</summary>
    private static void WriteLog(nint userdata, SDL.LogCategory category, SDL.LogPriority priority, string message) =>
        _log.Log(ToLogLevel(priority), "SDL {Category}: {Message}", category, message);

    /// <summary>The log level for an SDL log priority.</summary>
    internal static LogLevel ToLogLevel(int priority) => priority switch
    {
        <= (int)SDL.LogPriority.Verbose => LogLevel.Trace,
        (int)SDL.LogPriority.Debug => LogLevel.Debug,
        (int)SDL.LogPriority.Info => LogLevel.Information,
        (int)SDL.LogPriority.Warn => LogLevel.Warning,
        (int)SDL.LogPriority.Error => LogLevel.Error,
        _ => LogLevel.Critical,
    };

    private static LogLevel ToLogLevel(SDL.LogPriority priority) => ToLogLevel((int)priority);

    /// <inheritdoc />
    /// <remarks>Quits SDL if the window was never closed (start-up failed before the runner's loop).</remarks>
    public void Dispose() => Shutdown();
}
