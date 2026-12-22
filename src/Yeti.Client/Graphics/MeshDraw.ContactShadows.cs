using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// What the open camera's lit draws need for the sun's contact shadows (M24 A4, <see cref="ContactShadows"/>): last
/// frame's linear depth of the camera and the values of the view constants' <c>yetiContact*</c> members.
/// </summary>
/// <param name="Depth">Last frame's linear view depth (R32F, the camera's viewport; sampled through its combined heap slot).</param>
/// <param name="ViewProjection">Last frame's world-to-clip matrix as drawn (System.Numerics order).</param>
/// <param name="DepthRow">The row of last frame's view matrix that gives a linear depth (<see cref="ContactShadowMath.DepthRow"/>).</param>
/// <param name="Contact">Length, thickness, intensity, steps (<see cref="ContactShadowMath.Pack"/>).</param>
/// <param name="Fade">Fade start, fade end, the frame's jitter offset, unused.</param>
/// <param name="Width">The depth's width in texels.</param>
/// <param name="Height">The depth's height in texels.</param>
internal readonly record struct ContactShadowView(GpuTexture Depth, Matrix4x4 ViewProjection, Vector4 DepthRow, Vector4 Contact, Vector4 Fade,
    int Width, int Height);

internal sealed partial class MeshDraw
{
    private bool _contact;
    private ContactShadowView _contactView;

    /// <summary>Whether the open camera's lit draws march contact shadows (tests).</summary>
    internal bool ContactShadowsActive => _contact;

    /// <summary>
    /// The open camera's contact shadows (M24 A4), after <see cref="BeginCamera"/> and before its draws; null turns them
    /// off (the default for every camera, and after <see cref="EndCamera"/>). Only lit twins on a device that draws v2
    /// programs march them.
    /// </summary>
    public void SetContactShadows(in ContactShadowView? view)
    {
        var on = view.HasValue && _v2 != null && !_depthOnly && !view.Value.Depth.IsNull;
        if (!on && !_contact) return;
        _contact = on;
        _contactView = on ? view!.Value : default;
        RayTracedChanged(); // the view constants' extra members are written again (the same stamp)
    }

    /// <summary>The camera's contact-shadow depth to declare with its heap uses (<see cref="PrepareCameraV2"/>).</summary>
    private void DeclareContactShadows()
    {
        if (_contact) _heapUses[_heapUseCount++] = HeapUse.Sampled(_contactView.Depth);
    }

    /// <summary>Writes the contact shadows' members into a lit twin's view constants (<paramref name="layout"/>).</summary>
    private void WriteContactShadows(Std430Layout layout, Span<byte> bytes, IGpuDevice2 device)
    {
        var c = _contactView;
        Matrix(bytes, layout.OffsetOf(LitInterface2.ContactVP), Matrix4x4.Transpose(c.ViewProjection)); // Matrix takes raylib's order
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.Contact)..], c.Contact);
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.ContactFade)..], c.Fade);
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.ContactRow)..], c.DepthRow);
        var depth = new Int4((int)device.CombinedHeapIndexOf(c.Depth).Value, c.Width, c.Height, 1);
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.ContactDepth)..], in depth);
    }
}
