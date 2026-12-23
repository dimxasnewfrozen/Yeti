using Microsoft.Extensions.Logging;
using Yeti.Input;

namespace Yeti.Backend;

/// <summary>
/// A backend with no window, GPU or audio device, for tests: a real client app (its <c>ClientPlugin</c> and runner)
/// runs its frames headlessly, on any machine, with time and input fully scripted.
/// </summary>
internal sealed class NullBackend(NullPlatformOptions? options = null) : ClientBackend
{
    /// <summary>The platform the last <see cref="CreatePlatform"/> call made, for the test to drive and inspect.</summary>
    public NullPlatform? Platform { get; private set; }

    /// <inheritdoc />
    public override string Name => "null";

    internal override IPlatform CreatePlatform() => Platform = new NullPlatform(options ?? new NullPlatformOptions());
}

/// <summary>Settings for <see cref="NullPlatform"/>.</summary>
internal sealed record NullPlatformOptions
{
    /// <summary>The window's drawable size, whatever the config asks for. Default 1280×720.</summary>
    public (int Width, int Height) Size { get; init; } = (1280, 720);

    /// <summary>How far <see cref="NullPlatform.Now"/> advances each frame, in seconds. Default 1/60.</summary>
    public double FrameStep { get; init; } = 1.0 / 60.0;

    /// <summary>The content scale the window reports. Default 1.</summary>
    public float ContentScale { get; init; } = 1f;

    /// <summary>The monitors it reports. Default one 1920×1080 at 60 Hz.</summary>
    public IReadOnlyList<PlatformMonitor> Monitors { get; init; } = [new("Null monitor", 1920, 1080, 60)];

    /// <summary>
    /// Whether <see cref="SilentAudio"/> acts as an open device (it remembers what it is told) instead of a missing one.
    /// Default false: sounds and music load silent and play nothing.
    /// </summary>
    public bool SimulateAudioDevice { get; init; }

    /// <summary>Whether creating the GPU device throws, as a platform without a usable GPU does (SDL3 without Vulkan).</summary>
    public bool FailDevice { get; init; }
}

/// <summary>
/// The null platform: a window that only records what it was asked, input from a script, <see cref="Backend.SilentAudio"/>,
/// an in-memory clipboard, and a clock that advances <see cref="NullPlatformOptions.FrameStep"/> per frame. It has no GPU, so the runner skips
/// <c>App.Render</c>.
/// </summary>
internal sealed class NullPlatform(NullPlatformOptions options) : IPlatform
{
    private readonly NullWindowSurface _window = new(options);
    private readonly bool _failDevice = options.FailDevice;
    private readonly NullInputSource _input = new();
    private readonly SilentAudio _audio = new(options.SimulateAudioDevice);
    private string? _clipboard;
    private long _pumps;

    /// <inheritdoc />
    public string Name => "null";

    /// <inheritdoc />
    public bool HasGpu => false;

    /// <summary>The recording device <see cref="CreateDevice"/> made, for the test to inspect.</summary>
    public RecordingDevice? Device { get; private set; }

    /// <inheritdoc />
    /// <remarks>A <see cref="RecordingDevice"/>: resources and commands are recorded, nothing is drawn.</remarks>
    public IGpuDevice? CreateDevice(in DeviceOptions options) =>
        _failDevice ? throw new InvalidOperationException("The null platform was told to fail its device.") : Device = new RecordingDevice(options);

    /// <inheritdoc />
    public IWindowSurface Window => _window;

    /// <inheritdoc />
    public IPlatformInput Input => _input;

    /// <inheritdoc />
    public IAudioBackend Audio => _audio;

    /// <summary>The silent audio, with what it was told.</summary>
    public SilentAudio SilentAudio => _audio;

    /// <summary>The window, with what it was asked.</summary>
    public NullWindowSurface Surface => _window;

    /// <summary>The scripted input source.</summary>
    public NullInputSource ScriptedInput => _input;

    /// <summary>Frames started (<see cref="NullWindowSurface.BeginFrame"/> calls).</summary>
    public int FramesBegun => _window.FramesBegun;

    /// <summary>Frames presented (<see cref="NullWindowSurface.Present"/> calls).</summary>
    public int FramesEnded => _window.FramesPresented;

    /// <summary>The last cursor shape set.</summary>
    public CursorShape Cursor { get; private set; }

    /// <summary>True once <see cref="Dispose"/> ran.</summary>
    public bool Disposed { get; private set; }

    /// <inheritdoc />
    public string? GetClipboard() => _clipboard;

    /// <inheritdoc />
    public void SetClipboard(string text) => _clipboard = text;

    /// <inheritdoc />
    public void SetCursor(CursorShape shape) => Cursor = shape;

    /// <inheritdoc />
    public bool CursorVisible { get; set; } = true;

    /// <summary>The last text input area set (null: none).</summary>
    public RectI? TextInputArea { get; private set; }

    /// <inheritdoc />
    public void SetTextInputArea(RectI? area) => TextInputArea = area;

    /// <inheritdoc />
    public double Now => _pumps * options.FrameStep;

    /// <inheritdoc />
    public int Fps => options.FrameStep > 0 ? (int)Math.Round(1.0 / options.FrameStep) : 0;

    /// <inheritdoc />
    public void PumpEvents()
    {
        _pumps++;
        DroppedFiles = _toDrop;
        _toDrop = [];
        var dialog = _dialog;
        _dialog = null;
        dialog?.Done(DialogAnswer, null);
    }

    private IReadOnlyList<DroppedFile> _toDrop = [];
    private FileDialogRequest? _dialog;

    /// <inheritdoc />
    public IReadOnlyList<DroppedFile> DroppedFiles { get; private set; } = [];

    /// <summary>Drops files on the window at the next <see cref="PumpEvents"/>.</summary>
    public void Drop(params DroppedFile[] files) => _toDrop = files;

    /// <summary>The files the player chooses in the next file dialog.</summary>
    public string[] DialogAnswer { get; set; } = [];

    /// <inheritdoc />
    public bool ShowOpenFileDialog(FileDialogRequest request)
    {
        _dialog = request;
        return true;
    }

    /// <inheritdoc />
    public void Dispose() => Disposed = true;
}

/// <summary>The null platform's window: reports a fixed size and records the requests it gets.</summary>
internal sealed class NullWindowSurface(NullPlatformOptions options) : IWindowSurface
{
    /// <summary>The options it was created with; null before <see cref="Create"/>.</summary>
    public WindowOptions? Created { get; private set; }

    /// <summary>Whether <see cref="Show"/> ran.</summary>
    public bool Shown { get; private set; }

    /// <summary>Whether <see cref="Close"/> ran.</summary>
    public bool Closed { get; private set; }

    /// <summary>The current title.</summary>
    public string Title { get; private set; } = "";

    /// <summary>The last request applied.</summary>
    public WindowRequest LastRequest { get; private set; }

    /// <summary>How many requests were applied (one per frame, plus one when shown).</summary>
    public int Requests { get; private set; }

    /// <summary>The monitor the window is on.</summary>
    public int Monitor { get; private set; }

    /// <summary>Set to make the next <see cref="ShouldClose"/> report a close request (the close button), once.</summary>
    public bool CloseClicked { get; set; }

    /// <inheritdoc />
    public void Create(in WindowOptions options, ILogger log)
    {
        Created = options;
        Title = options.Title;
    }

    /// <inheritdoc />
    public float Show(int? monitor)
    {
        if (monitor is { } m && m < options.Monitors.Count) Monitor = m;
        Shown = true;
        return options.ContentScale;
    }

    /// <inheritdoc />
    public bool ShouldClose()
    {
        var clicked = CloseClicked;
        CloseClicked = false;
        return clicked;
    }

    /// <inheritdoc />
    public void Apply(in WindowRequest request)
    {
        LastRequest = request;
        Requests++;
        if (request.Monitor is { } m && m < options.Monitors.Count) Monitor = m;
    }

    /// <inheritdoc />
    public WindowSample Sample() => new(options.Size.Width, options.Size.Height, true, options.ContentScale, Monitor);

    /// <inheritdoc />
    public void SetTitle(string title) => Title = title;

    /// <summary>Frames started.</summary>
    public int FramesBegun { get; private set; }

    /// <summary>Frames presented.</summary>
    public int FramesPresented { get; private set; }

    /// <inheritdoc />
    public void BeginFrame() => FramesBegun++;

    /// <inheritdoc />
    public void Present() => FramesPresented++;

    /// <inheritdoc />
    public int MonitorCount => options.Monitors.Count;

    /// <inheritdoc />
    public PlatformMonitor GetMonitor(int index) => options.Monitors[index];

    /// <inheritdoc />
    public void Close() => Closed = true;
}

/// <summary>Input from a script: <see cref="Script"/> writes the devices each frame, as a real backend's poll would.</summary>
internal sealed class NullInputSource : IPlatformInput
{
    /// <summary>Called once per frame with the devices (after their <c>BeginFrame</c>); null leaves them idle.</summary>
    public Action<InputDevices>? Script { get; set; }

    /// <summary>How many times the input was polled.</summary>
    public int Polls { get; private set; }

    /// <inheritdoc />
    public void Poll(InputDevices devices, bool readTouch)
    {
        Polls++;
        Script?.Invoke(devices);
    }
}
