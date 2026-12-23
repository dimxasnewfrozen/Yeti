using Microsoft.Extensions.Logging;
using Yeti.Input;

namespace Yeti.Backend;

/// <summary>
/// A backend's platform services for one app: the window and its surface, input, audio, clipboard, cursor and time
/// (docs/design/backend-abstraction.md 2.7). Main thread only. Created by <see cref="ClientBackend.CreatePlatform"/>
/// while the app is built, used by the client runner, and inserted into <c>app.Resources</c> so engine plugins (the
/// editor's clipboard, the stats overlay) can reach it.
/// </summary>
/// <remarks>
/// Each frame the runner starts the window's frame (<see cref="IWindowSurface.BeginFrame"/>), clears and draws it on the
/// GPU device, and presents it (<see cref="IWindowSurface.Present"/>).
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
    /// Creates the GPU device on the window's context. Called by the runner once, right after
    /// <see cref="IWindowSurface.Create"/>; the runner disposes it before closing the window. Null when the platform
    /// can't make one (a GL context without the 3.3 entry points).
    /// </summary>
    IGpuDevice? CreateDevice(in DeviceOptions options);

    /// <summary>The window.</summary>
    IWindowSurface Window { get; }

    /// <summary>Keyboard, mouse, gamepad and touch.</summary>
    IPlatformInput Input { get; }

    /// <summary>The audio device; <see cref="SilentAudio"/> on a platform without one.</summary>
    IAudioBackend Audio { get; }

    /// <summary>The system clipboard's text, or null when it is empty or can't be read.</summary>
    string? GetClipboard();

    /// <summary>Puts <paramref name="text"/> on the system clipboard.</summary>
    void SetClipboard(string text);

    /// <summary>Sets the mouse cursor's shape.</summary>
    void SetCursor(CursorShape shape);

    /// <summary>
    /// Whether the mouse cursor shows over the window (default true). The editor hides it when ImGui draws its own
    /// cursor or asks for none.
    /// </summary>
    bool CursorVisible { get; set; }

    /// <summary>
    /// Where text is being typed, in window coordinates (the same units as the mouse position), so an input method can
    /// place its candidate window next to it without covering the text; null when no text field has focus. Platforms
    /// without IME placement ignore it (raylib/GLFW).
    /// </summary>
    void SetTextInputArea(RectI? area);

    /// <summary>Monotonic time in seconds since the platform started; the runner takes the frame delta from it.</summary>
    double Now { get; }

    /// <summary>Frames per second, averaged by the platform, for stats displays.</summary>
    int Fps { get; }

    /// <summary>Processes window and input events. Called at the start of each frame (raylib polls inside <see cref="IWindowSurface.Present"/>).</summary>
    void PumpEvents();

    /// <summary>
    /// The name of <paramref name="key"/> (a physical position) in the current keyboard layout, such as "Z" for
    /// <see cref="Key.W"/> on AZERTY, or null when the platform doesn't know the layout (raylib) or the window isn't open
    /// yet. Feeds <c>InputNames.KeyNames</c>. Main thread.
    /// </summary>
    string? KeyName(Key key) => null;

    /// <summary>The files dropped on the window from outside (Explorer, a file manager) this frame. Empty on platforms that don't report them.</summary>
    IReadOnlyList<DroppedFile> DroppedFiles => [];

    /// <summary>
    /// Opens the system's dialog to choose files. It returns at once; <see cref="FileDialogRequest.Done"/> gets the answer in a
    /// later <see cref="PumpEvents"/>, on the main thread. False when the platform has no such dialog.
    /// </summary>
    bool ShowOpenFileDialog(FileDialogRequest request) => false;
}

/// <summary>A file or folder dropped on the window.</summary>
/// <param name="Path">Its full path.</param>
/// <param name="Position">Where it was dropped, in window coordinates.</param>
internal readonly record struct DroppedFile(string Path, System.Numerics.Vector2 Position);

/// <summary>What to ask for in the system's file dialog.</summary>
/// <param name="Filters">The kinds of files to choose from: a name, and extensions without a dot ("glb"), or "*" for all.</param>
/// <param name="Many">Whether several files can be chosen.</param>
/// <param name="Done">Gets the chosen files' full paths, none when it was cancelled; and why, when the dialog couldn't open.</param>
internal sealed record FileDialogRequest(IReadOnlyList<(string Name, string[] Extensions)> Filters, bool Many, Action<string[], string?> Done);

/// <summary>Guesses a gamepad's button layout from its name, for platforms that report only a name (raylib/GLFW).</summary>
internal static class GamepadLayoutNames
{
    /// <summary>Xbox, PlayStation or Nintendo when the name says so; <see cref="GamepadLayout.Generic"/> otherwise.</summary>
    public static GamepadLayout FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return GamepadLayout.Generic;
        static bool Has(string n, string part) => n.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (Has(name, "xbox") || Has(name, "xinput") || Has(name, "x-box")) return GamepadLayout.Xbox;
        if (Has(name, "playstation") || Has(name, "dualshock") || Has(name, "dualsense") || Has(name, "ps3") || Has(name, "ps4")
            || Has(name, "ps5") || Has(name, "sony")) return GamepadLayout.PlayStation;
        if (Has(name, "nintendo") || Has(name, "switch") || Has(name, "joy-con") || Has(name, "joycon")) return GamepadLayout.Nintendo;
        return GamepadLayout.Generic;
    }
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

    /// <summary>Hides the cursor and reports only its movement, without an edge to stop at (relative mouse mode), or stops doing so.</summary>
    void CaptureMouse(bool on) { }

    /// <summary>
    /// Starts a frame on the window (raylib: <c>BeginDrawing</c>, which times the frame for the cap). It draws nothing:
    /// the runner clears the window as the GPU device's first pass of the frame.
    /// </summary>
    void BeginFrame();

    /// <summary>Presents the frame the GPU device drew, waits for the frame cap and (raylib) polls input for the next one.</summary>
    void Present();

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
/// <param name="RenderWidth">The framebuffer's width in pixels (high DPI: larger than <paramref name="Width"/>); 0 = the same.</param>
/// <param name="RenderHeight">The framebuffer's height in pixels; 0 = the same as <paramref name="Height"/>.</param>
internal readonly record struct WindowSample(int Width, int Height, bool Focused, float ContentScale, int Monitor, int RenderWidth = 0, int RenderHeight = 0);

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
