using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// What the open camera's lit draws need for ray-traced shadows (M23b B2, <see cref="RayTracedShadows"/>): the frame's top
/// level and records, the blue-noise texture, and the values of the view constants' <c>yetiRt*</c> members.
/// </summary>
/// <param name="TopLevel">The frame's top level (declared as traced by the camera's sections).</param>
/// <param name="TopLevelAddress">Its device address.</param>
/// <param name="RecordsAddress">The per-instance records' device address.</param>
/// <param name="Noise">The blue-noise texture (sampled through its combined heap slot).</param>
/// <param name="Sun">tan(half the sun's angle), rays per pixel, max distance (m), the quad filter's strength.</param>
/// <param name="Local">The light radius (m), rays per pixel, strength, unused.</param>
/// <param name="Frame">The frame's R2 offset (xy), unused.</param>
/// <param name="Flags">1: the directional light traces; 2: point and spot lights trace.</param>
internal readonly record struct RayTracedShadowView(GpuAccelerationStructure TopLevel, ulong TopLevelAddress, ulong RecordsAddress, GpuTexture Noise,
    Vector4 Sun, Vector4 Local, Vector4 Frame, int Flags)
{
    /// <summary><see cref="Flags"/>: the directional light traces.</summary>
    public const int SunFlag = 1;

    /// <summary><see cref="Flags"/>: point and spot lights trace.</summary>
    public const int LocalFlag = 2;
}

internal sealed partial class MeshDraw
{
    private bool _rtShadows, _rtGi;
    private RayTracedShadowView _rt;
    private RayTracedGiView _gi;
    private int _rtStamp; // changes with every camera's values (0: none)
    private int _rtStamps;
    private int _passRtStamp;

    /// <summary>Where a ray-traced variant that fails to compile is logged (M23b B2).</summary>
    public ILogger? Log { get; set; }

    /// <summary>Whether the open camera's lit draws trace their shadows (tests).</summary>
    internal bool RayTracedShadowsActive => _rtShadows;

    /// <summary>Whether the open camera's lit draws take their diffuse ambient from the probe volume (tests).</summary>
    internal bool RayTracedGlobalIlluminationActive => _rtGi;

    /// <summary>The open camera's ray-traced variant: <see cref="V2Twin.ShadowsVariant"/> and <see cref="V2Twin.GlobalIlluminationVariant"/> bits (0: none).</summary>
    private int RayTracedVariant => (_rtShadows ? V2Twin.ShadowsVariant : 0) | (_rtGi ? V2Twin.GlobalIlluminationVariant : 0);

    /// <summary>
    /// The open camera's ray-traced shadows (M23b B2), after <see cref="BeginCamera"/> and before its draws; null turns
    /// them off (the default for every camera, and after <see cref="EndCamera"/>). Only lit twins with a ray-traced variant
    /// on a device that draws v2 programs trace; the rest keep the shadow maps.
    /// </summary>
    public void SetRayTracedShadows(in RayTracedShadowView? view)
    {
        var on = view.HasValue && _v2 != null && !_depthOnly;
        if (!on && !_rtShadows) return;
        _rtShadows = on;
        _rt = on ? view!.Value : default;
        RayTracedChanged();
    }

    /// <summary>
    /// The open camera's ray-traced global illumination (M23b B3a), after <see cref="BeginCamera"/> and before its draws;
    /// null turns it off (the default for every camera, and after <see cref="EndCamera"/>). Only lit twins with a
    /// ray-traced variant on a device that draws v2 programs sample the probes; the rest keep the image-based ambient.
    /// </summary>
    public void SetRayTracedGlobalIllumination(in RayTracedGiView? view)
    {
        var on = view.HasValue && _v2 != null && !_depthOnly;
        if (!on && !_rtGi) return;
        _rtGi = on;
        _gi = on ? view!.Value : default;
        RayTracedChanged();
    }

    /// <summary>A new stamp for the camera's ray-traced values (0 while none are on), so the view constants are written again.</summary>
    private void RayTracedChanged()
    {
        _rtStamp = _rtShadows || _rtGi || _contact ? ++_rtStamps : 0; // M24 A4: and the contact shadows
        if (_rtStamps == int.MaxValue) _rtStamps = 0;
        CameraChangedV2();
    }

    /// <summary>The shader a twin draws with: its ray-traced shadows variant while the camera traces them and it has one.</summary>
    private GpuShader ShaderFor(V2Twin twin, bool meshlet)
    {
        if (RayTracedVariant is var variant and not 0 && twin.Source != null && twin.RayTraced(_v2!.Device2, meshlet, Log, variant) is { } traced) return traced;
        return meshlet ? twin.Meshlet!.Value : twin.Shader;
    }

    /// <summary>The camera's ray-traced resources to declare with its heap uses (<see cref="PrepareCameraV2"/>).</summary>
    private void DeclareRayTraced()
    {
        if (_rtGi)
        {
            _heapUses[_heapUseCount++] = HeapUse.Sampled(_gi.Irradiance);
            _heapUses[_heapUseCount++] = HeapUse.Sampled(_gi.Visibility);
            _heapUses[_heapUseCount++] = HeapUse.Sampled(_gi.ProbeData);
        }
        if (!_rtShadows) return;
        _heapUses[_heapUseCount++] = HeapUse.Traced(_rt.TopLevel);
        if (!_rt.Noise.IsNull) _heapUses[_heapUseCount++] = HeapUse.Sampled(_rt.Noise);
    }

    /// <summary>Writes the ray-traced shadows' members into a lit twin's view constants (<paramref name="layout"/>).</summary>
    private void WriteRayTraced(Std430Layout layout, Span<byte> bytes, IGpuDevice2 device)
    {
        if (_rtGi)
        {
            var gi = _gi;
            MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.GiVolume)..], gi.Volume);
            var counts = new Int4(gi.Counts.X, gi.Counts.Y, gi.Counts.Z, gi.TilesPerRow);
            MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.GiCounts)..], in counts);
            var cells = new Int4(gi.Cells.X, gi.Cells.Y, gi.Cells.Z, 1);
            MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.GiCells)..], in cells);
            var atlas = new Int4(gi.IrradianceSlot, gi.VisibilitySlot, gi.ProbeDataSlot, BitConverter.SingleToInt32Bits(gi.SpecularOcclusion)); // w: M23b B7a
            MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.GiAtlas)..], in atlas);
            MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.GiBias)..], gi.Bias);
        }
        if (!_rtShadows) return;
        var rt = _rt;
        var scene = new Int4((int)(uint)rt.TopLevelAddress, (int)(uint)(rt.TopLevelAddress >> 32), (int)(uint)rt.RecordsAddress, (int)(uint)(rt.RecordsAddress >> 32));
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.RtScene)..], in scene);
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.RtSun)..], rt.Sun);
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.RtLocal)..], rt.Local);
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.RtFrame)..], rt.Frame);
        var noise = rt.Noise.IsNull ? 0 : (int)device.CombinedHeapIndexOf(rt.Noise).Value;
        var flags = new Int4(noise, rt.Flags, 0, 0);
        MemoryMarshal.Write(bytes[layout.OffsetOf(LitInterface2.RtFlags)..], in flags);
    }
}
