using System.Runtime.InteropServices;
using Rl = Raylib_cs.Raylib;

namespace Yeti.Backend.Raylib;

/// <summary>
/// Reads the operating system's content scale (display scaling, "DPI") for the window, and the usable area of its
/// monitor. Everything stays in physical pixels: raylib's high-DPI mode is not used (it has coordinate and size quirks
/// on Windows), and without it raylib's own <c>GetWindowScaleDPI</c> reports 1 on Windows.
/// </summary>
/// <remarks>
/// Windows asks user32 (<c>GetDpiForWindow</c>, Windows 10 1607 and later). Linux asks GLFW inside the raylib library
/// (<c>glfwGetWindowContentScale</c>, which reads <c>Xft.dpi</c> on X11) when the library exports it. Elsewhere, and
/// when neither is available, the scale is raylib's, or 1. macOS reports 1: without a Retina framebuffer the window is
/// sized in points, which the system already scales. No call allocates.
/// </remarks>
internal static unsafe partial class DisplayScale
{
    private static bool _win32Failed;
    private static bool _glfwResolved;
    private static delegate* unmanaged[Cdecl]<nint> _glfwGetCurrentContext;
    private static delegate* unmanaged[Cdecl]<nint, float*, float*, void> _glfwGetWindowContentScale;

    /// <summary>The window's content scale: 1 at 100% (96 DPI), 1.5 at 150%. Always positive. Main thread, window open.</summary>
    public static float Read()
    {
        if (OperatingSystem.IsMacOS()) return 1f;
        if (OperatingSystem.IsWindows() && !_win32Failed)
        {
            try
            {
                var dpi = GetDpiForWindow((nint)Rl.GetWindowHandle());
                if (dpi > 0) return dpi / 96f;
            }
            catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
            {
                _win32Failed = true; // older Windows: fall through to raylib's value
            }
        }
        if (OperatingSystem.IsLinux() && Glfw())
        {
            var window = _glfwGetCurrentContext();
            if (window != 0)
            {
                float x = 0, y = 0;
                _glfwGetWindowContentScale(window, &x, &y);
                if (x > 0 && float.IsFinite(x)) return x;
            }
        }
        var s = Rl.GetWindowScaleDPI().X;
        return s > 0 && float.IsFinite(s) ? s : 1f;
    }

    /// <summary>
    /// The usable area (without taskbars and docks) of the monitor the window is on, in physical pixels: exact on
    /// Windows; elsewhere the monitor's whole area, less a margin for panels.
    /// </summary>
    public static (int X, int Y, int Width, int Height) WorkArea()
    {
        if (OperatingSystem.IsWindows() && !_win32Failed)
        {
            try
            {
                var monitor = MonitorFromWindow((nint)Rl.GetWindowHandle(), 2 /* MONITOR_DEFAULTTONEAREST */);
                var info = new MonitorInfoW { Size = sizeof(MonitorInfoW) };
                if (monitor != 0 && GetMonitorInfoW(monitor, &info) != 0)
                    return (info.WorkLeft, info.WorkTop, info.WorkRight - info.WorkLeft, info.WorkBottom - info.WorkTop);
            }
            catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
            {
                _win32Failed = true;
            }
        }
        var m = Rl.GetCurrentMonitor();
        var pos = Rl.GetMonitorPosition(m);
        int w = Rl.GetMonitorWidth(m), h = Rl.GetMonitorHeight(m);
        var margin = h / 16; // room for a panel or dock
        return ((int)pos.X, (int)pos.Y + margin, w, h - 2 * margin);
    }

    private static bool Glfw()
    {
        if (_glfwResolved) return _glfwGetWindowContentScale != null;
        _glfwResolved = true;
        if (!NativeLibrary.TryLoad("raylib", typeof(Rl).Assembly, null, out var lib)) return false;
        if (!NativeLibrary.TryGetExport(lib, "glfwGetCurrentContext", out var current)
            || !NativeLibrary.TryGetExport(lib, "glfwGetWindowContentScale", out var scale)) return false;
        _glfwGetCurrentContext = (delegate* unmanaged[Cdecl]<nint>)current;
        _glfwGetWindowContentScale = (delegate* unmanaged[Cdecl]<nint, float*, float*, void>)scale;
        return true;
    }

    /// <summary>Win32's <c>MONITORINFO</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoW
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
    }

    [LibraryImport("user32")]
    private static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32")]
    private static partial nint MonitorFromWindow(nint window, uint flags);

    [LibraryImport("user32")]
    private static partial int GetMonitorInfoW(nint monitor, MonitorInfoW* info);
}
