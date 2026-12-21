using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// What the open camera's lit draws need for ray-traced global illumination (M23b B3a,
/// <see cref="RayTracedGlobalIllumination"/>): the probe atlases and the values of the view constants' <c>yetiGi*</c> members.
/// </summary>
/// <param name="Irradiance">The irradiance atlas (sampled bilinearly through <paramref name="IrradianceSlot"/>).</param>
/// <param name="Visibility">The visibility atlas (through <paramref name="VisibilitySlot"/>).</param>
/// <param name="Volume">The first probe's position (xyz) and the spacing (w).</param>
/// <param name="Counts">Probes per axis.</param>
/// <param name="TilesPerRow">Atlas tiles per row.</param>
/// <param name="Cells">The first probe's world cell.</param>
/// <param name="IrradianceSlot">The irradiance atlas's combined heap slot (bilinear, clamped).</param>
/// <param name="VisibilitySlot">The visibility atlas's combined heap slot.</param>
/// <param name="Bias">The normal bias, the view bias (m), the intensity, the visibility's maximum distance (m).</param>
internal readonly record struct RayTracedGiView(GpuTexture Irradiance, GpuTexture Visibility, Vector4 Volume, ProbeCell Counts, int TilesPerRow, ProbeCell Cells,
    int IrradianceSlot, int VisibilitySlot, Vector4 Bias);

internal sealed partial class RayTracedFrame
{
    /// <summary>The probe volume's GLSL include (yeti_gi.glsl), shared by the lit shaders' variant and the kernels.</summary>
    public const string GiIncludeFile = "yeti_gi.glsl";

    /// <summary>The probe kernels' files.</summary>
    public const string GiTraceKernel = "rt_gi_trace.comp", GiBlendKernel = "rt_gi_blend.comp";

    /// <summary>The probe kernels' graph passes (their GPU times are the effect's cost).</summary>
    public const string GiTracePass = "ray tracing: GI probe rays", GiBlendPass = "ray tracing: GI probe update";

    private readonly Kernel _giTrace = new(GiTraceKernel), _giBlend = new(GiBlendKernel);
    private GpuTexture _giIrradiance, _giVisibility, _giRays;
    private ProbeCell _giCounts, _giOrigin;
    private int _giRaysPerProbe;
    private bool _giHistory, _giUpdated;
    private RayTracedGiView _giView;

    /// <summary>What the sky gives the probes' rays that miss and the hits outside the volume: the image-based sky light where it is on.</summary>
    /// <param name="Atlas">The IBL atlas (null: the hemispheric ambient).</param>
    /// <param name="Mode">0 none, 1 the sky's own brightness, 2 matched to the ambient (the lit shaders' <c>yetiIblParams.x</c>).</param>
    /// <param name="Diffuse">The IBL's diffuse intensity.</param>
    /// <param name="Rows">The IBL atlas's rows.</param>
    public readonly record struct SkyLighting(GpuTexture Atlas, int Mode, float Diffuse, int Rows);

    [StructLayout(LayoutKind.Sequential)]
    private struct GiParams
    {
        public Matrix4x4 Rotation;
        public Vector4 Volume;
        public Int4 Counts, Cells, Atlas;
        public Vector4 Bias;
        public Int4 Previous;
        public UInt4 Images;
        public Vector4 ToSun, SunColor, AmbientUp, AmbientDown, Blend, Sky;
    }

    /// <summary>The probe volume's first world cell this frame (tests); default before the first update.</summary>
    internal ProbeCell GiOrigin => _giOrigin;

    /// <summary>
    /// Updates the probe volume once per frame (the first call of a frame does it; later cameras' calls return the same
    /// state): centres it on <see cref="RayTracedGlobalIllumination.Anchor"/> or <paramref name="camera"/>, traces the
    /// probes' rays and blends them into the atlases. Outside any pass, before the camera's. False when it can't run (the
    /// lit shaders then keep the image-based ambient).
    /// </summary>
    public bool UpdateGlobalIllumination(ICommandList cmd, Vector3 camera, in HitLighting lighting, in SkyLighting sky)
    {
        if (!GlobalIllumination) return false;
        if (_giUpdated) return !_giView.Irradiance.IsNull;
        _giUpdated = true;
        _giView = default;
        if (cmd is not ICommandListV2 { DrawsV2: true } list || _device is not { } device || !Compile(device, _giTrace) || !Compile(device, _giBlend)) return false;
        var g = settings.GlobalIllumination;
        var counts = new ProbeCell(g.ProbeCountX, g.ProbeCountY, g.ProbeCountZ);
        var probes = counts.X * counts.Y * counts.Z;
        if (counts != _giCounts || g.RaysPerProbe != _giRaysPerProbe || _giIrradiance.IsNull)
        {
            if (!EnsureGlobalIllumination(device.V1, counts, g.RaysPerProbe)) return false;
        }
        var spacing = g.ProbeSpacing;
        var origin = ProbeVolume.OriginCell(g.Anchor ?? camera, spacing, counts);
        var resetAll = !_giHistory || _giSpacing != spacing; // new atlases, or another grid
        _giSpacing = spacing;
        var previous = resetAll ? origin : _giOrigin;
        var tiles = ProbeVolume.TilesPerRow(probes);
        var linear = device.V1.GetSampler(SamplerDesc.ClampedLinear);
        int irradianceSlot = (int)device.CombinedHeapIndexOf(_giIrradiance, linear).Value, visibilitySlot = (int)device.CombinedHeapIndexOf(_giVisibility, linear).Value;
        var iblOn = sky.Mode > 0 && !sky.Atlas.IsNull;
        var p = new GiParams
        {
            Rotation = Matrix4x4.CreateFromQuaternion(ProbeVolume.RayRotation(_frame)),
            Volume = new Vector4(origin.ToVector() * spacing, spacing),
            Counts = new Int4(counts.X, counts.Y, counts.Z, tiles),
            Cells = new Int4(origin.X, origin.Y, origin.Z, 0),
            Atlas = new Int4(irradianceSlot, visibilitySlot, (int)device.HeapIndexOf(_giIrradiance).Value, (int)device.HeapIndexOf(_giVisibility).Value),
            Bias = new Vector4(g.NormalBias, g.ViewBias, g.Intensity, VisibilityDistance(spacing)),
            Previous = new Int4(previous.X, previous.Y, previous.Z, resetAll ? 1 : 0),
            Images = new UInt4(device.HeapIndexOf(_giRays).Value, iblOn ? device.CombinedHeapIndexOf(sky.Atlas).Value : 0u, (uint)g.RaysPerProbe, _giHistory ? 1u : 0u),
            ToSun = new Vector4(lighting.ToSun, 1f),
            SunColor = new Vector4(lighting.SunColor, settings.Shadows.MaxDistance),
            AmbientUp = new Vector4(lighting.AmbientUp, iblOn ? sky.Mode : 0),
            AmbientDown = new Vector4(lighting.AmbientDown, Math.Max(sky.Rows, 1)),
            Blend = new Vector4(g.Hysteresis, VisibilityDistance(spacing), g.MaxDistance, g.MultiBounce),
            Sky = new Vector4(sky.Diffuse, 0, 0, 0),
        };
        var parameters = Parameters(cmd, device, p);
        cmd.BeginComputePass([StorageBinding.Of(0, _giRays)], GiTracePass);
        try
        {
            Span<HeapUse> uses = stackalloc HeapUse[4];
            var n = 0;
            if (!scene.TopLevel.IsNull) uses[n++] = HeapUse.Traced(scene.TopLevel);
            if (_giHistory)
            {
                uses[n++] = HeapUse.Sampled(_giIrradiance);
                uses[n++] = HeapUse.Sampled(_giVisibility);
            }
            if (iblOn) uses[n++] = HeapUse.Sampled(sky.Atlas);
            list.UseHeap(uses[..n]);
            Dispatch(cmd, list, device, _giTrace, parameters, g.RaysPerProbe, probes);
        }
        finally
        {
            cmd.EndComputePass();
        }
        cmd.BeginComputePass([StorageBinding.Of(0, _giIrradiance), StorageBinding.Of(1, _giVisibility)], GiBlendPass);
        try
        {
            list.UseHeap([HeapUse.Sampled(_giRays)]);
            var groupsX = Math.Min(probes, 1024);
            DispatchGroups(cmd, list, device, _giBlend, parameters, groupsX, (probes + groupsX - 1) / groupsX);
        }
        finally
        {
            cmd.EndComputePass();
        }
        _giOrigin = origin;
        _giHistory = true;
        _giView = new RayTracedGiView(_giIrradiance, _giVisibility, p.Volume, counts, tiles, origin, irradianceSlot, visibilitySlot, p.Bias);
        return true;
    }

    /// <summary>The volume for the lit draws this frame (<see cref="MeshDraw.SetRayTracedGlobalIllumination"/>); null when it didn't update.</summary>
    public RayTracedGiView? GlobalIlluminationView() => GlobalIllumination && _giUpdated && !_giView.Irradiance.IsNull ? _giView : null;

    /// <summary>
    /// Starts a frame with global illumination on <paramref name="device"/> without a scene (tests on a recording device:
    /// no top level, so the rays trace nothing); <see cref="BeginFrame"/> does this in a running app.
    /// </summary>
    internal void BeginGlobalIlluminationForTests(IGpuDevice2 device, long frame)
    {
        _device = device;
        _frame = frame;
        GlobalIllumination = true;
        _giUpdated = false;
    }

    /// <summary>How far a probe's distances count for visibility: one and a half times a cell's diagonal.</summary>
    internal static float VisibilityDistance(float spacing) => 1.5f * MathF.Sqrt(3f) * spacing;

    private float _giSpacing;

    private bool EnsureGlobalIllumination(IGpuDevice device, ProbeCell counts, int rays)
    {
        FreeGlobalIllumination();
        var probes = counts.X * counts.Y * counts.Z;
        var (iw, ih) = ProbeVolume.AtlasSize(probes, ProbeVolume.IrradianceTile);
        var (vw, vh) = ProbeVolume.AtlasSize(probes, ProbeVolume.VisibilityTile);
        var (rw, rh) = ProbeVolume.RayTextureSize(probes, rays);
        const TextureUsage usage = TextureUsage.Storage | TextureUsage.Sampled;
        _giIrradiance = device.CreateTexture(new TextureDesc(iw, ih, TextureFormat.Rgba16F, usage, Name: "rt gi irradiance"));
        _giVisibility = device.CreateTexture(new TextureDesc(vw, vh, TextureFormat.Rgba16F, usage, Name: "rt gi visibility"));
        _giRays = device.CreateTexture(new TextureDesc(rw, rh, TextureFormat.Rgba16F, usage, Name: "rt gi rays"));
        if (_giIrradiance.IsNull || _giVisibility.IsNull || _giRays.IsNull)
        {
            FreeGlobalIllumination();
            return false;
        }
        (_giCounts, _giRaysPerProbe, _giHistory) = (counts, rays, false);
        return true;
    }

    private void FreeGlobalIllumination()
    {
        if (_giIrradiance.IsNull && _giVisibility.IsNull && _giRays.IsNull) return;
        GpuInterop.Destroy(_giIrradiance);
        GpuInterop.Destroy(_giVisibility);
        GpuInterop.Destroy(_giRays);
        _giIrradiance = _giVisibility = _giRays = default;
        (_giCounts, _giRaysPerProbe, _giHistory, _giView) = (default, 0, false, default);
    }
}
