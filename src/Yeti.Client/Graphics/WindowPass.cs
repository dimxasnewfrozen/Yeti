using Raylib_cs;
using Yeti.Backend;
using Yeti.Backend.Raylib;

namespace Yeti.Graphics;

/// <summary>
/// A device render pass on the window for code that draws after the client's screen pass, while raylib holds the GL
/// context: the editor's ImGui renderer (M19 S10). The pass keeps the window's contents. On the GL device it draws what
/// raylib still has batched first, declares raylib's window state for the hand-off (so it reads nothing back from GL),
/// and gives the context back to raylib when it ends, as <see cref="Batch2D"/>'s sections do. Transitional until S11.
/// </summary>
internal sealed class WindowPass
{
    private bool _open, _declared;
    private RaylibGlState? _previous;

    /// <summary>
    /// Opens the pass on <paramref name="surface"/> (the window) and returns the frame's command list, the pass and the
    /// whole-window viewport; null when there is no device or no frame (a minimized window).
    /// </summary>
    public ICommandList? Begin(in RenderSurface surface, out RenderPassDesc pass, out RectI viewport)
    {
        pass = default;
        viewport = default;
        if (_open || !GpuInterop.HasDevice || GpuInterop.Device.FrameCommands is not { } cmd) return null;
        var target = Batch2D.ForSurface(surface);
        if (GpuInterop.Gl is { } gl)
        {
            if (gl.InRaylib) Rlgl.DrawRenderBatchActive(); // raylib's own batch draws first, in order
            if (target.Raylib is { } raylib)
            {
                _previous = gl.DeclaredRaylibState;
                gl.DeclaredRaylibState = raylib;
                _declared = true;
            }
        }
        cmd.BeginRenderPass(target.Pass);
        _open = true;
        pass = target.Pass;
        viewport = target.Viewport;
        return cmd;
    }

    /// <summary>Ends the pass (on GL, handing the context back to raylib and restoring the previous declaration).</summary>
    public void End()
    {
        if (!_open) return;
        _open = false;
        if (GpuInterop.HasDevice) GpuInterop.Device.FrameCommands?.EndRenderPass();
        if (GpuInterop.Gl is { } gl)
        {
            gl.EnterRaylib();
            if (_declared) gl.DeclaredRaylibState = _previous;
        }
        _declared = false;
        _previous = null;
    }
}
