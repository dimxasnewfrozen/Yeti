using System.Numerics;
using System.Runtime.InteropServices;

namespace Yeti.Editor;

/// <summary>
/// Dear ImGui's DockBuilder API (imgui_internal.h), which ImGui.NET doesn't wrap; the cimgui library it ships exports
/// it. Used once to lay out the default dock layout when imgui.ini has none.
/// </summary>
internal static partial class DockBuilder
{
    private const string Lib = "cimgui";

    /// <summary>ImGuiDockNodeFlags_DockSpace (internal flag).</summary>
    public const int DockSpaceFlag = 1 << 10;

    public const int DirLeft = 0, DirRight = 1, DirUp = 2, DirDown = 3;

    [LibraryImport(Lib, EntryPoint = "igDockBuilderGetNode")]
    public static partial IntPtr GetNode(uint nodeId);

    [LibraryImport(Lib, EntryPoint = "igDockBuilderRemoveNode")]
    public static partial void RemoveNode(uint nodeId);

    [LibraryImport(Lib, EntryPoint = "igDockBuilderAddNode")]
    public static partial uint AddNode(uint nodeId, int flags);

    [LibraryImport(Lib, EntryPoint = "igDockBuilderSetNodeSize")]
    private static partial void SetNodeSize(uint nodeId, Vec2 size);

    public static void SetNodeSize(uint nodeId, Vector2 size) => SetNodeSize(nodeId, new Vec2 { X = size.X, Y = size.Y });

    /// <summary>ImGui's <c>ImVec2</c>, passed by value.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Vec2 { public float X, Y; }

    [LibraryImport(Lib, EntryPoint = "igDockBuilderSplitNode")]
    public static partial uint SplitNode(uint nodeId, int splitDir, float sizeRatio, out uint outIdAtDir, out uint outIdAtOppositeDir);

    [LibraryImport(Lib, EntryPoint = "igDockBuilderDockWindow", StringMarshalling = StringMarshalling.Utf8)]
    public static partial void DockWindow(string windowName, uint nodeId);

    [LibraryImport(Lib, EntryPoint = "igDockBuilderFinish")]
    public static partial void Finish(uint nodeId);

    [LibraryImport(Lib, EntryPoint = "igDockBuilderGetCentralNode")]
    private static partial IntPtr GetCentralNode(uint nodeId);

    /// <summary>
    /// The rectangle in the middle of a dock space that no docked window covers, in screen pixels, or null when there is none.
    /// Reads ImGuiDockNode's Pos and Size: after six 4-byte fields, three node pointers, the window list (16 bytes) and the
    /// tab bar pointer, at byte 72 (imgui 1.91 docking).
    /// </summary>
    public static (Vector2 Min, Vector2 Size)? CentralRect(uint dockSpace)
    {
        if (GetNode(dockSpace) == IntPtr.Zero || GetCentralNode(dockSpace) is var node && node == IntPtr.Zero) return null;
        var rect = Marshal.PtrToStructure<Vector4>(node + 72);
        var (min, size) = (new Vector2(rect.X, rect.Y), new Vector2(rect.Z, rect.W));
        return size.X >= 1f && size.Y >= 1f && float.IsFinite(min.X + min.Y + size.X + size.Y) ? (min, size) : null;
    }

    [LibraryImport(Lib, EntryPoint = "igImHashStr", StringMarshalling = StringMarshalling.Utf8)]
    private static partial uint HashStr(string data, nuint dataSize, uint seed);

    [LibraryImport(Lib, EntryPoint = "igFindWindowSettingsByID")]
    private static partial IntPtr FindWindowSettingsById(uint id);

    /// <summary>
    /// The dock node imgui.ini (as loaded) saved for the window <paramref name="windowName"/>, or 0 if it has none (a
    /// floating window, or one the file doesn't know). Reads ImGuiWindowSettings.DockId: after ID, Pos, Size,
    /// ViewportPos (4 bytes each) and ViewportId, at byte 20 (imgui 1.91 docking).
    /// </summary>
    public static uint SavedDockId(string windowName)
    {
        var settings = FindWindowSettingsById(HashStr(windowName, 0, 0));
        return settings == IntPtr.Zero ? 0 : (uint)Marshal.ReadInt32(settings, 20);
    }
}
