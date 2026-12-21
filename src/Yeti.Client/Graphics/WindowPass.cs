using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A device render pass on the window for code that draws after the client's screen pass: the editor's ImGui renderer
/// (M19 S10). The pass keeps the window's contents.
/// </summary>
internal sealed class WindowPass
{
    private bool _open;

    /// <summary>
    /// Opens the pass on <paramref name="surface"/> (the window) and returns the frame's command list, the pass and the
    /// whole-window viewport; null when there is no device or no frame (a minimized window).
    /// </summary>
    public ICommandList? Begin(in RenderSurface surface, out RenderPassDesc pass, out RectI viewport)
    {
        pass = default;
        viewport = default;
        if (_open || !GpuInterop.HasDevice || GpuInterop.Commands(GpuInterop.Device) is not { } cmd) return null;
        var target = Batch2D.ForSurface(surface);
        cmd.BeginRenderPass(target.Pass);
        _open = true;
        pass = target.Pass;
        viewport = target.Viewport;
        return cmd;
    }

    /// <summary>Ends the pass.</summary>
    public void End()
    {
        if (!_open) return;
        _open = false;
        if (GpuInterop.HasDevice) GpuInterop.Commands(GpuInterop.Device)?.EndRenderPass();
    }
}
