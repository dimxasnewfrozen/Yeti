using Raylib_cs;
using Rl = Raylib_cs.Raylib;

namespace Yeti.Backend.Raylib;

/// <summary>
/// raylib's platform services: the GLFW window (<see cref="RaylibWindowSurface"/>), input
/// (<see cref="RaylibInputSource"/>), clipboard, cursor and time. raylib polls events inside <c>EndDrawing</c>, so
/// <see cref="PumpEvents"/> has nothing to do.
/// </summary>
internal sealed class RaylibPlatform : IPlatform
{
    private readonly RaylibWindowSurface _window = new();
    private readonly RaylibInputSource _input = new();

    /// <inheritdoc />
    public string Name => "raylib";

    /// <inheritdoc />
    public bool HasGpu => true;

    /// <inheritdoc />
    public IGpuDevice? CreateDevice(in DeviceOptions options) => GlDevice.Create(options);

    /// <inheritdoc />
    public IWindowSurface Window => _window;

    /// <inheritdoc />
    public IPlatformInput Input => _input;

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
    public double Now => Rl.GetTime();

    /// <inheritdoc />
    public int Fps => Rl.GetFPS();

    /// <inheritdoc />
    public void PumpEvents() { }

    /// <inheritdoc />
    public bool AudioReady => Rl.IsAudioDeviceReady();

    /// <inheritdoc />
    public void OpenAudio() => Rl.InitAudioDevice();

    /// <inheritdoc />
    public void CloseAudio() => Rl.CloseAudioDevice();

    /// <inheritdoc />
    public void BeginFrame(Color clear)
    {
        Rl.BeginDrawing();
        Rl.ClearBackground(new Raylib_cs.Color(clear.R, clear.G, clear.B, clear.A));
    }

    /// <inheritdoc />
    public void EndFrame() => Rl.EndDrawing();

    /// <inheritdoc />
    public bool SaveScreenshot(string fullPath)
    {
        Rlgl.DrawRenderBatchActive(); // flush batched draws so the capture includes everything drawn this frame
        var image = Rl.LoadImageFromScreen();
        try
        {
            return Rl.ExportImage(image, fullPath);
        }
        finally
        {
            Rl.UnloadImage(image);
        }
    }

    /// <inheritdoc />
    public void Dispose() { }
}
