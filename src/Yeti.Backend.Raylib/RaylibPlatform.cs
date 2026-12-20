using Raylib_cs;
using Rl = Raylib_cs.Raylib;

namespace Yeti.Backend.Raylib;

/// <summary>
/// raylib's platform services: the GLFW window (<see cref="RaylibWindowSurface"/>), input
/// (<see cref="RaylibInputSource"/>), audio (<see cref="RaylibAudio"/>), clipboard, cursor and time. raylib polls
/// events inside <c>EndDrawing</c> (<see cref="RaylibWindowSurface.Present"/>), so <see cref="PumpEvents"/> has nothing to do.
/// </summary>
internal sealed class RaylibPlatform : IPlatform
{
    private readonly RaylibWindowSurface _window = new();
    private readonly RaylibInputSource _input = new();
    private readonly RaylibAudio _audio = new();
    private bool _cursorVisible = true;

    /// <inheritdoc />
    public string Name => "raylib";

    /// <inheritdoc />
    public bool HasGpu => true;

    /// <inheritdoc />
    /// <remarks>The device draws a multisampled window into its own back buffer (<see cref="GlDevice.WindowSamples"/>).</remarks>
    public IGpuDevice? CreateDevice(in DeviceOptions options)
    {
        var device = GlDevice.Create(options);
        if (device != null) device.WindowSamples = _window.MsaaSamples;
        return device;
    }

    /// <inheritdoc />
    public IWindowSurface Window => _window;

    /// <inheritdoc />
    public IPlatformInput Input => _input;

    /// <inheritdoc />
    public IAudioBackend Audio => _audio;

    /// <inheritdoc />
    public string? GetClipboard() => Rl.GetClipboardText_();

    /// <inheritdoc />
    public void SetClipboard(string text) => Rl.SetClipboardText(text);

    /// <inheritdoc />
    public void SetCursor(CursorShape shape) => Rl.SetMouseCursor(shape switch
    {
        CursorShape.Arrow => MouseCursor.Arrow,
        CursorShape.IBeam => MouseCursor.IBeam,
        CursorShape.Crosshair => MouseCursor.Crosshair,
        CursorShape.PointingHand => MouseCursor.PointingHand,
        CursorShape.ResizeEW => MouseCursor.ResizeEw,
        CursorShape.ResizeNS => MouseCursor.ResizeNs,
        CursorShape.ResizeNWSE => MouseCursor.ResizeNwse,
        CursorShape.ResizeNESW => MouseCursor.ResizeNesw,
        CursorShape.ResizeAll => MouseCursor.ResizeAll,
        CursorShape.NotAllowed => MouseCursor.NotAllowed,
        _ => MouseCursor.Default,
    });

    /// <inheritdoc />
    /// <remarks>raylib's <c>ShowCursor</c>/<c>HideCursor</c>, called only when the value changes.</remarks>
    public bool CursorVisible
    {
        get => _cursorVisible;
        set
        {
            if (value == _cursorVisible) return;
            _cursorVisible = value;
            if (value) Rl.ShowCursor();
            else Rl.HideCursor();
        }
    }

    /// <inheritdoc />
    /// <remarks>Ignored: raylib (GLFW 3.4) has no call to place the input method's window.</remarks>
    public void SetTextInputArea(RectI? area) { }

    /// <inheritdoc />
    public double Now => Rl.GetTime();

    /// <inheritdoc />
    public int Fps => Rl.GetFPS();

    /// <inheritdoc />
    public void PumpEvents() { }

    /// <inheritdoc />
    public void Dispose() { }
}
