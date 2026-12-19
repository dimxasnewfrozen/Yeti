using Microsoft.Extensions.Logging;
using Yeti.Input;

namespace Yeti.Backend;

/// <summary>
/// A backend's platform services for one app: the window and its surface, input, clipboard, cursor and time
/// (docs/design/backend-abstraction.md 2.7). Main thread only. Created by <see cref="ClientBackend.CreatePlatform"/>
/// while the app is built, used by the client runner, and inserted into <c>app.Resources</c> so engine plugins (the
/// editor's clipboard, the stats overlay) can reach it.
/// </summary>
/// <remarks>
/// The members under "transitional" exist until the GPU device (S3–S8) and the audio backend (S2) take them over: the
/// renderers still draw with raylib in between, so presenting a frame and taking a screenshot go through the platform.
/// </remarks>
internal interface IPlatform : IDisposable
{
    /// <summary>A short name for logs.</summary>
    string Name { get; }

    /// <summary>
    /// Whether the platform gives the renderers a GPU context once the window exists. False for the null platform: the
    /// runner then skips <c>App.Render</c> and screenshots, and GPU assets can't load (as before the window opens).
    /// </summary>
    bool HasGpu { get; }

    /// <summary>
    /// Creates the GPU device on the window's context (S3, D-073). Called by the runner once, right after
    /// <see cref="IWindowSurface.Create"/>; the runner disposes it before closing the window. Null when the platform
    /// can't make one (a GL context without the 3.3 entry points). Creating it must not change any state the renderers
    /// rely on: until S11 they still draw with raylib.
    /// </summary>
    IGpuDevice? CreateDevice(in DeviceOptions options);

    /// <summary>The window.</summary>
    IWindowSurface Window { get; }

    /// <summary>Keyboard, mouse, gamepad and touch.</summary>
    IPlatformInput Input { get; }

    /// <summary>The system clipboard's text, or null when it is empty or can't be read.</summary>
    string? GetClipboard();

    /// <summary>Puts <paramref name="text"/> on the system clipboard.</summary>
    void SetClipboard(string text);

    /// <summary>Sets the mouse cursor's shape.</summary>
    void SetCursor(CursorShape shape);

    /// <summary>Monotonic time in seconds since the platform started; the runner takes the frame delta from it.</summary>
    double Now { get; }

    /// <summary>Frames per second, averaged by the platform, for stats displays.</summary>
    int Fps { get; }

    /// <summary>Processes window and input events. Called at the start of each frame (raylib polls inside <see cref="EndFrame"/>).</summary>
    void PumpEvents();

    // ---------------------------------------------------------------- transitional (S1 until S2 and the device)

    /// <summary>Whether the audio device is open.</summary>
    bool AudioReady { get; }

    /// <summary>Opens the audio device; <see cref="AudioReady"/> says whether that worked.</summary>
    void OpenAudio();

    /// <summary>Closes the audio device.</summary>
    void CloseAudio();

    /// <summary>Starts drawing a frame and clears it to <paramref name="clear"/>.</summary>
    void BeginFrame(Color clear);

    /// <summary>Ends the frame: presents it, waits for the frame cap and (raylib) polls input for the next one.</summary>
    void EndFrame();

    /// <summary>Saves what has been drawn so far this frame as a PNG at <paramref name="fullPath"/>. False when it couldn't.</summary>
    bool SaveScreenshot(string fullPath);
}

/// <summary>
/// The native window. <see cref="Create"/> opens it hidden, <see cref="Show"/> places, sizes and shows it, and each
/// frame the runner calls <see cref="Apply"/> with the settings <c>Window</c> wants, then <see cref="Sample"/>.
/// </summary>
internal interface IWindowSurface
{
    /// <summary>Creates the window, hidden, with its GPU context (if the platform has one).</summary>
    void Create(in WindowOptions options, ILogger log);

    /// <summary>
    /// Moves the window to <paramref name="monitor"/> (when given and connected), sizes it for the display scale
    /// (<see cref="WindowOptions.ScaleWithDpi"/>), shows it and maximizes it if asked. Returns the content scale.
    /// </summary>
    float Show(int? monitor);

    /// <summary>Whether the player asked to close the window this frame (close button, Alt+F4, the exit key).</summary>
    bool ShouldClose();

    /// <summary>Applies the wanted settings, changing only what differs from what was applied before.</summary>
    void Apply(in WindowRequest request);

    /// <summary>The window's current size, focus, content scale and monitor.</summary>
    WindowSample Sample();

    /// <summary>Sets the title bar text.</summary>
    void SetTitle(string title);

    /// <summary>The number of connected monitors.</summary>
    int MonitorCount { get; }

    /// <summary>The monitor at <paramref name="index"/> (0..<see cref="MonitorCount"/>-1).</summary>
    PlatformMonitor GetMonitor(int index);

    /// <summary>Closes the window.</summary>
    void Close();
}

/// <summary>Writes the input devices' state into Core's <see cref="InputDevices"/> once per frame.</summary>
internal interface IPlatformInput
{
    /// <summary>
    /// Polls keyboard, mouse and gamepads into <paramref name="devices"/>, and touch points too when
    /// <paramref name="readTouch"/> is set. Runs in <c>Phase.First</c>, after <see cref="InputDevices.BeginFrame"/>.
    /// </summary>
    void Poll(InputDevices devices, bool readTouch);
}

/// <summary>How the window is created.</summary>
/// <param name="Title">Title bar text.</param>
/// <param name="Width">Initial drawable width (logical when <paramref name="ScaleWithDpi"/> is set).</param>
/// <param name="Height">Initial drawable height.</param>
/// <param name="Resizable">Whether the player can resize it.</param>
/// <param name="VSync">Initial vsync.</param>
/// <param name="MsaaSamples">Multisample count for the window's framebuffer; 0 = off.</param>
/// <param name="ExitOnEscape">Whether Escape asks to close.</param>
/// <param name="ScaleWithDpi">Multiply the size by the display's content scale when shown.</param>
/// <param name="Maximized">Maximize when shown.</param>
internal readonly record struct WindowOptions(
    string Title, int Width, int Height, bool Resizable, bool VSync, int MsaaSamples, bool ExitOnEscape, bool ScaleWithDpi, bool Maximized);

/// <summary>The window settings wanted this frame.</summary>
/// <param name="Mode">Windowed or which fullscreen.</param>
/// <param name="Monitor">A monitor to move to, or null to stay.</param>
/// <param name="Size">A new windowed drawable size, or null to keep it.</param>
/// <param name="VSync">Vsync on or off.</param>
/// <param name="TargetFps">
/// Frame cap; 0 = uncapped, except that with <paramref name="VSync"/> on the platform caps at the current monitor's
/// refresh rate (60 if unknown), the guard <c>Window.VSync</c> documents.
/// </param>
internal readonly record struct WindowRequest(WindowMode Mode, int? Monitor, (int Width, int Height)? Size, bool VSync, int TargetFps);

/// <summary>The window's state, sampled once per frame.</summary>
/// <param name="Width">Drawable width in pixels.</param>
/// <param name="Height">Drawable height in pixels.</param>
/// <param name="Focused">Whether it has keyboard focus.</param>
/// <param name="ContentScale">The display's content scale (1 at 100 %).</param>
/// <param name="Monitor">The index of the monitor it is on.</param>
internal readonly record struct WindowSample(int Width, int Height, bool Focused, float ContentScale, int Monitor);

/// <summary>A connected monitor.</summary>
/// <param name="Name">The system's name for it.</param>
/// <param name="Width">Current width in pixels.</param>
/// <param name="Height">Current height in pixels.</param>
/// <param name="RefreshRate">Refresh rate in Hz; 0 when unknown.</param>
internal readonly record struct PlatformMonitor(string Name, int Width, int Height, int RefreshRate);

/// <summary>Windowed, or one of the fullscreen modes (mirrors the public <c>FullscreenMode</c>).</summary>
internal enum WindowMode
{
    /// <summary>A normal window.</summary>
    Windowed,

    /// <summary>A borderless window covering the monitor.</summary>
    Borderless,

    /// <summary>Exclusive fullscreen at the monitor's resolution.</summary>
    Exclusive,
}

/// <summary>Mouse cursor shapes (the set ImGui asks for).</summary>
internal enum CursorShape
{
    /// <summary>The platform's default arrow.</summary>
    Default,

    /// <summary>Arrow.</summary>
    Arrow,

    /// <summary>Text I-beam.</summary>
    IBeam,

    /// <summary>Crosshair.</summary>
    Crosshair,

    /// <summary>Pointing hand.</summary>
    PointingHand,

    /// <summary>Horizontal resize.</summary>
    ResizeEW,

    /// <summary>Vertical resize.</summary>
    ResizeNS,

    /// <summary>Diagonal resize, top-left to bottom-right.</summary>
    ResizeNWSE,

    /// <summary>Diagonal resize, top-right to bottom-left.</summary>
    ResizeNESW,

    /// <summary>Move in all directions.</summary>
    ResizeAll,

    /// <summary>Not allowed.</summary>
    NotAllowed,
}
