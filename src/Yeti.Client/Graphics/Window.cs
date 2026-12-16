using System.Numerics;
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

    /// <summary>Whether the window has keyboard focus.</summary>
    public bool IsFocused { get; private set; } = true;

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

    /// <summary>Called by the runner once the native window exists.</summary>
    internal void Opened()
    {
        _open = true;
        Refresh();
    }

    /// <summary>Called by the runner before closing the native window.</summary>
    internal void Closed() => _open = false;

    /// <summary>Samples size and focus. Called by the runner at the start of each frame.</summary>
    internal void Refresh()
    {
        Width = Raylib.GetScreenWidth();
        Height = Raylib.GetScreenHeight();
        IsFocused = Raylib.IsWindowFocused();
    }

    /// <summary>Takes the queued screenshot path, if any.</summary>
    internal string? TakeScreenshotRequest()
    {
        var path = _pendingScreenshot;
        _pendingScreenshot = null;
        return path;
    }
}
