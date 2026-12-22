using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The frame's ray-traced effects (M23b B2, D-077; <see cref="RayTracedShadows"/>, <see cref="RayTracedAmbientOcclusion"/>,
/// <see cref="RayTracedReflections"/>): decides once per frame which run (<see cref="RayTracedEffectPolicy"/>), owns the
/// blue-noise texture and the compute kernels, and keeps each camera's occlusion history. The renderer asks it for a
/// camera's shadow constants (<see cref="ShadowView"/>), the post-processor for the occlusion (<see cref="TraceOcclusion"/>)
/// and the reflections (<see cref="TraceReflections"/>), in place of their fallbacks. Ray queries in compute passes (and
/// the lit fragment stage): no ray-tracing pipeline or shader binding table. Main thread only.
/// </summary>
internal sealed partial class RayTracedFrame(RayTracing settings, RayTracingScene scene)
{
    /// <summary>The shared GLSL include (yeti_rt.glsl).</summary>
    public const string IncludeFile = "yeti_rt.glsl";

    /// <summary>The kernels' files.</summary>
    public const string OcclusionKernel = "rt_ao.comp", ReflectionKernel = "rt_reflect.comp", ResolveKernel = "rt_reflect_resolve.comp";

    /// <summary>The kernels' graph passes (their GPU times are the effects' costs).</summary>
    public const string OcclusionPass = "ray tracing: ambient occlusion", ReflectionPass = "ray tracing: reflections", ResolvePass = "ray tracing: reflections resolve";

    /// <summary>The defines the tracing kernels compile with.</summary>
    public const string KernelDefines = "#define YETI_RAY_QUERY 1\n";

    private const int Words = 6; // push words: the top level, the records, the parameters

    /// <summary>A kernel's file and pipeline.</summary>
    private sealed class Kernel(string file)
    {
        public string File { get; } = file;
        public GpuShader Shader;
        public GpuComputePipeline Pipeline;
        public int State; // 0 not compiled, 1 ok, -1 failed
    }

    /// <summary>A camera's occlusion history (two textures swapped every frame) and output, and last frame's view.</summary>
    private sealed class OcclusionState
    {
        public GpuTexture HistoryA, HistoryB, Output;
        public int Width, Height;
        public bool Flip, Valid;
        public long LastFrame = -10;
        public Matrix4x4 PreviousViewProjection;
        public Vector3 PreviousEye, PreviousForward;
        public GpuTexture HistoryRead => Flip ? HistoryB : HistoryA;
        public GpuTexture HistoryWrite => Flip ? HistoryA : HistoryB;
    }

    private readonly Kernel _occlusion = new(OcclusionKernel), _reflect = new(ReflectionKernel), _resolve = new(ResolveKernel);
    private readonly Dictionary<int, OcclusionState> _states = [];
    private readonly List<int> _evict = [];
    private readonly uint[] _push = new uint[Words];
    private GpuTexture _noise;
    private IGpuDevice2? _device;
    private bool _warnedShadows, _warnedOcclusion, _warnedReflections, _warnedGlobalIllumination;
    private long _frame;
    private Vector2 _offset;

    /// <summary>The quality caps (the tiers' ray-tracing rows); null: none.</summary>
    public RenderQuality? Quality { get; init; }

    /// <summary>Where the one-line fallbacks and failed kernels are logged.</summary>
    public ILogger? Log { get; init; }

    /// <summary>The settings.</summary>
    public RayTracing Settings => settings;

    /// <summary>The scene the effects trace.</summary>
    public RayTracingScene Scene => scene;

    /// <summary>Whether ray-traced shadows run this frame.</summary>
    public bool Shadows { get; private set; }

    /// <summary>Whether ray-traced ambient occlusion runs this frame (for cameras with ambient occlusion).</summary>
    public bool Occlusion { get; private set; }

    /// <summary>Whether ray-traced reflections run this frame (for cameras with screen-space reflections).</summary>
    public bool Reflections { get; private set; }

    /// <summary>Whether ray-traced global illumination runs this frame (M23b B3a: the probe volume updates and lit surfaces sample it).</summary>
    public bool GlobalIllumination { get; private set; }

    /// <summary>The blue-noise texture (tests), made when an effect first runs.</summary>
    internal GpuTexture Noise => _noise;

    /// <summary>Kernel dispatches recorded this frame (tests).</summary>
    internal int Dispatches { get; private set; }

    /// <summary>
    /// Decides the frame's effects (after the scene's <see cref="RayTracingScene.Update"/>): each wanted one runs where the
    /// device traces rays and the scene has a top level; where the device can't, it logs one line and the fallback runs.
    /// </summary>
    public void BeginFrame()
    {
        Dispatches = 0;
        var device = GpuInterop.HasDevice ? GpuInterop.Device as IGpuDevice2 : null;
        var supported = DeviceSupports(GpuInterop.HasDevice ? GpuInterop.Device : null);
        settings.Supported = supported;
        var on = settings.Enabled;
        // Rule 7: the fallback lines are constant formats, filled in (with the device's name) only when one is logged, and
        // the logging delegate is made once, so a steady frame allocates nothing.
        var warn = _warn ??= Warn;
        Shadows = RayTracedEffectPolicy.Decide(on, settings.Shadows.Mode, Quality?.RayTracedShadows ?? true, supported, ref _warnedShadows, warn,
            ShadowsFallback) && scene.Ready;
        Occlusion = RayTracedEffectPolicy.Decide(on, settings.AmbientOcclusion.Mode, Quality?.RayTracedAmbientOcclusion ?? true, supported, ref _warnedOcclusion, warn,
            OcclusionFallback) && scene.Ready;
        Reflections = RayTracedEffectPolicy.Decide(on, settings.Reflections.Mode, Quality?.RayTracedReflections ?? true, supported, ref _warnedReflections, warn,
            ReflectionsFallback) && scene.Ready;
        GlobalIllumination = RayTracedEffectPolicy.Decide(on, settings.GlobalIllumination.Mode, Quality?.RayTracedGlobalIllumination ?? true, supported,
            ref _warnedGlobalIllumination, warn, GlobalIlluminationFallback) && scene.Ready;
        _giUpdated = false;
        if (!GlobalIllumination) FreeGlobalIllumination();
        if (!Shadows && !Occlusion && !Reflections && !GlobalIllumination)
        {
            if (_states.Count > 0) FreeStates();
            return;
        }
        if (!ReferenceEquals(device, _device)) Release();
        _device = device;
        EnsureNoise(device!);
        _frame = device!.V1.Frame;
        _offset = new Vector2(BlueNoise.Sample(0f, _frame, BlueNoise.R2X), BlueNoise.Sample(0f, _frame, BlueNoise.R2Y));
        // Cameras that stopped tracing for a while give their histories back.
        _evict.Clear();
        foreach (var (key, s) in _states)
            if (_frame - s.LastFrame > 300) _evict.Add(key);
        foreach (var key in _evict)
        {
            Free(_states[key]);
            _states.Remove(key);
        }
    }

    private const string ShadowsFallback = "Ray-traced shadows need the native Vulkan backend with ray queries; on {0} surfaces keep the shadow maps.";
    private const string OcclusionFallback = "Ray-traced ambient occlusion needs the native Vulkan backend with ray queries; on {0} cameras keep GTAO or SSAO.";
    private const string ReflectionsFallback = "Ray-traced reflections need the native Vulkan backend with ray queries; on {0} cameras keep screen-space reflections.";
    private const string GlobalIlluminationFallback =
        "Ray-traced global illumination needs the native Vulkan backend with ray queries; on {0} surfaces keep the image-based ambient.";

    private Action<string>? _warn;

    /// <summary>Logs a fallback line: <paramref name="format"/> with the device's name for <c>{0}</c> (only when one is logged).</summary>
    private void Warn(string format) =>
        Log?.LogWarning("{Message}", string.Format(CultureInfo.InvariantCulture, format, GpuInterop.HasDevice ? GpuInterop.Device.Name : "this device"));

    /// <summary>Whether <paramref name="device"/> traces rays: the native full tier with ray queries and compute.</summary>
    internal static bool DeviceSupports(IGpuDevice? device) =>
        device is IGpuDevice2 { Caps2.IsFull: true } d && d.Caps2.Has(GpuFeatures2.RayQuery | GpuFeatures2.Compute);

    // ------------------------------------------------------------------ shadows

    /// <summary>
    /// A camera's ray-traced shadow constants (<see cref="MeshDraw.SetRayTracedShadows"/>): the directional light traces
    /// when <paramref name="sun"/> (its shadows are on for the view), point and spot lights when <paramref name="local"/>
    /// and <see cref="RayTracedShadows.LocalLights"/>; <paramref name="strength"/> is <see cref="ShadowSettings.Strength"/>.
    /// Null when shadows don't trace this frame.
    /// </summary>
    public RayTracedShadowView? ShadowView(bool sun, bool local, float strength)
    {
        var s = settings.Shadows;
        var flags = (sun ? RayTracedShadowView.SunFlag : 0) | (local && s.LocalLights ? RayTracedShadowView.LocalFlag : 0);
        if (!Shadows || flags == 0) return null;
        return new RayTracedShadowView(scene.TopLevel, scene.TopLevelAddress, scene.RecordsAddress, _noise, SunConstants(s), LocalConstants(s, strength),
            new Vector4(_offset, 0, 0), flags);
    }

    /// <summary>The sun's view constants: tan(half its angle), rays, max distance, the quad filter's strength.</summary>
    internal static Vector4 SunConstants(RayTracedShadows s) =>
        new(MathF.Tan(s.SunAngularDiameter * 0.5f * (MathF.PI / 180f)), s.RaysPerPixel, s.MaxDistance, s.SpatialFilter);

    /// <summary>The local lights' view constants: the light radius, rays, the strength.</summary>
    internal static Vector4 LocalConstants(RayTracedShadows s, float strength) =>
        new(s.LightRadius, s.LocalRaysPerPixel, float.IsFinite(strength) ? Math.Clamp(strength, 0f, 1f) : 1f, 0f);

    // ------------------------------------------------------------------ ambient occlusion

    [StructLayout(LayoutKind.Sequential)]
    private struct OcclusionParams
    {
        public Matrix4x4 InverseViewProjection, PreviousViewProjection;
        public Vector4 Eye, PreviousEye;
        public Int4 Source, Target;
        public UInt4 Images;
        public Vector4 Frame;
        public UInt4 Misc;
        public Vector4 Fade;
    }

    /// <summary>
    /// The camera's ray-traced occlusion (in place of GTAO): traces into the camera's output texture, sized
    /// <paramref name="width"/>×<paramref name="height"/> (the occlusion's, full or half the buffer), and returns it for the
    /// bilateral blur and the composite; default when it can't run (the fallback then runs). Outside any pass.
    /// </summary>
    /// <param name="cmd">The frame's command list.</param>
    /// <param name="camera">The camera's key (its entity id).</param>
    /// <param name="view">The camera as drawn (its position and forward for cuts).</param>
    /// <param name="viewProjection">The view-projection the scene was drawn with (as drawn: jittered, flipped where the device flips).</param>
    /// <param name="depth">The scene depth.</param>
    /// <param name="source">The camera's viewport in the scene buffer, in pixels.</param>
    /// <param name="width">The output's width.</param>
    /// <param name="height">The output's height.</param>
    /// <param name="scale">Buffer pixels per output texel (1 or 2).</param>
    /// <param name="radius">The rays' length (m).</param>
    /// <param name="intensity">The camera's occlusion intensity.</param>
    /// <param name="fog">The distance fog's start and end (m), or zero for none: the occlusion fades out in it, as GTAO's does.</param>
    public GpuTexture TraceOcclusion(ICommandList cmd, int camera, in CameraView view, in Matrix4x4 viewProjection, GpuTexture depth, RectI source,
        int width, int height, int scale, float radius, float intensity, Vector2 fog)
    {
        if (!Occlusion || cmd is not ICommandListV2 { DrawsV2: true } list || _device is not { } device || !Compile(device, _occlusion)) return default;
        if (!_states.TryGetValue(camera, out var s)) _states[camera] = s = new OcclusionState();
        var resized = s.Width != width || s.Height != height || s.Output.IsNull;
        if (resized && !EnsureOcclusion(device.V1, s, width, height)) return default;
        if (!Matrix4x4.Invert(viewProjection, out var inverse)) return default;
        var a = settings.AmbientOcclusion;
        var reset = RayTracedEffectPolicy.ResetHistory(s.Valid && s.LastFrame == _frame - 1, resized, false, s.PreviousEye, s.PreviousForward,
            view.Position, view.Forward, 0f, 0f);
        int tx = source.X / scale, ty = source.Y / scale;
        int tw = Math.Min((source.Width + scale - 1) / scale, width - tx), th = Math.Min((source.Height + scale - 1) / scale, height - ty);
        var p = new OcclusionParams
        {
            InverseViewProjection = inverse,
            PreviousViewProjection = s.PreviousViewProjection,
            Eye = new Vector4(view.Position, a.Radius > 0 ? a.Radius : Math.Clamp(radius, 0.01f, 100f)),
            PreviousEye = new Vector4(s.PreviousEye, a.TemporalFrames),
            Source = new Int4(source.X, source.Y, source.Width, source.Height),
            Target = new Int4(tx, ty, tw, th),
            Images = new UInt4(device.HeapIndexOf(depth).Value, device.HeapIndexOf(s.HistoryRead).Value, device.HeapIndexOf(s.HistoryWrite).Value,
                device.HeapIndexOf(s.Output).Value),
            Frame = new Vector4(_offset, a.RaysPerPixel, Math.Clamp(intensity, 0f, 4f)),
            Misc = new UInt4(device.HeapIndexOf(_noise).Value, (uint)scale, reset ? 0u : 1u, 0),
            Fade = new Vector4(a.MaxDistance, fog.X, fog.Y, 0f),
        };
        cmd.BeginComputePass([StorageBinding.Of(0, s.HistoryWrite), StorageBinding.Of(1, s.Output)], OcclusionPass);
        try
        {
            list.UseHeap([HeapUse.Traced(scene.TopLevel), HeapUse.Sampled(depth), HeapUse.Sampled(s.HistoryRead), HeapUse.Sampled(_noise)]);
            Dispatch(cmd, list, device, _occlusion, Parameters(cmd, device, p), tw, th);
        }
        finally
        {
            cmd.EndComputePass();
        }
        s.PreviousViewProjection = viewProjection;
        s.PreviousEye = view.Position;
        s.PreviousForward = view.Forward;
        s.LastFrame = _frame;
        s.Valid = true;
        s.Flip = !s.Flip;
        return s.Output;
    }

    private static bool EnsureOcclusion(IGpuDevice device, OcclusionState s, int width, int height)
    {
        Free(s);
        var history = new TextureDesc(width, height, TextureFormat.Rgba16F, TextureUsage.Storage | TextureUsage.Sampled, Name: "rt occlusion history A");
        s.HistoryA = device.CreateTexture(history);
        s.HistoryB = device.CreateTexture(history with { Name = "rt occlusion history B" });
        s.Output = device.CreateTexture(new TextureDesc(width, height, TextureFormat.Rgba8, TextureUsage.Storage | TextureUsage.Sampled, Name: "rt occlusion"));
        (s.Width, s.Height, s.Valid) = (width, height, false);
        if (!s.HistoryA.IsNull && !s.HistoryB.IsNull && !s.Output.IsNull) return true;
        Free(s);
        return false;
    }

    // ------------------------------------------------------------------ reflections

    [StructLayout(LayoutKind.Sequential)]
    private struct ReflectParams
    {
        public Matrix4x4 InverseViewProjection;
        public Vector4 Eye;
        public Int4 Source, Target;
        public UInt4 Images;
        public Vector4 Frame, ToSun, SunColor, AmbientUp, AmbientDown;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResolveParams
    {
        public Matrix4x4 InverseViewProjection, PreviousViewProjection;
        public Int4 Source, Target;
        public UInt4 Images, Misc;
        public Vector4 PreviousRect, Params;
    }

    /// <summary>What a reflection hit is lit by: the directional light (towards it, linear colour) and the hemispheric ambient (linear).</summary>
    public readonly record struct HitLighting(Vector3 ToSun, Vector3 SunColor, Vector3 AmbientUp, Vector3 AmbientDown);

    /// <summary>
    /// The camera's ray-traced reflections (in place of the screen-space trace): traces into <paramref name="raw"/>, then
    /// denoises into <paramref name="next"/> (the camera's next reflection texture, at <paramref name="target"/>) with
    /// <paramref name="previous"/> (last frame's, at <paramref name="previousRect"/>) as the history unless
    /// <paramref name="reset"/>. False when it can't run (the screen-space trace then runs). Outside any pass.
    /// </summary>
    public bool TraceReflections(ICommandList cmd, in CameraView view, in Matrix4x4 viewProjection, in Matrix4x4 previousViewProjection, GpuTexture depth,
        GpuTexture surface, GpuTexture raw, GpuTexture previous, GpuTexture next, bool reset, Vector4 previousRect, RectI source, RectI target, int scale,
        in HitLighting lighting)
    {
        if (!Reflections || cmd is not ICommandListV2 { DrawsV2: true } list || _device is not { } device || !Compile(device, _reflect) || !Compile(device, _resolve))
            return false;
        if (!Matrix4x4.Invert(viewProjection, out var inverse)) return false;
        var r = settings.Reflections;
        var trace = new ReflectParams
        {
            InverseViewProjection = inverse,
            Eye = new Vector4(view.Position, r.MaxDistance),
            Source = new Int4(source.X, source.Y, source.Width, source.Height),
            Target = new Int4(target.X, target.Y, target.Width, target.Height),
            Images = new UInt4(device.HeapIndexOf(depth).Value, device.HeapIndexOf(surface).Value, device.HeapIndexOf(raw).Value, device.HeapIndexOf(_noise).Value),
            Frame = new Vector4(_offset, r.RaysPerPixel, r.MaxRoughness),
            ToSun = new Vector4(lighting.ToSun, r.Shadowed ? 1f : 0f),
            SunColor = new Vector4(lighting.SunColor, settings.Shadows.MaxDistance),
            AmbientUp = new Vector4(lighting.AmbientUp, 0f),
            AmbientDown = new Vector4(lighting.AmbientDown, scale),
        };
        cmd.BeginComputePass([StorageBinding.Of(0, raw)], ReflectionPass);
        try
        {
            list.UseHeap([HeapUse.Traced(scene.TopLevel), HeapUse.Sampled(depth), HeapUse.Sampled(surface), HeapUse.Sampled(_noise)]);
            Dispatch(cmd, list, device, _reflect, Parameters(cmd, device, trace), target.Width, target.Height);
        }
        finally
        {
            cmd.EndComputePass();
        }
        var resolve = new ResolveParams
        {
            InverseViewProjection = inverse,
            PreviousViewProjection = previousViewProjection,
            Source = trace.Source,
            Target = trace.Target,
            Images = new UInt4(device.HeapIndexOf(depth).Value, device.HeapIndexOf(surface).Value, device.HeapIndexOf(raw).Value,
                device.CombinedHeapIndexOf(previous).Value),
            Misc = new UInt4(device.HeapIndexOf(next).Value, reset ? 0u : 1u, (uint)scale, (uint)r.TemporalFrames),
            PreviousRect = previousRect,
            Params = new Vector4(r.MaxRoughness, view.Position.X, view.Position.Y, view.Position.Z),
        };
        cmd.BeginComputePass([StorageBinding.Of(0, next)], ResolvePass);
        try
        {
            list.UseHeap([HeapUse.Sampled(depth), HeapUse.Sampled(surface), HeapUse.Sampled(raw), HeapUse.Sampled(previous)]);
            Dispatch(cmd, list, device, _resolve, Parameters(cmd, device, resolve), target.Width, target.Height);
        }
        finally
        {
            cmd.EndComputePass();
        }
        return true;
    }

    // ------------------------------------------------------------------ shared

    /// <summary>The parameters in the frame ring, by address.</summary>
    private static ulong Parameters<T>(ICommandList cmd, IGpuDevice2 device, in T value) where T : unmanaged
    {
        var size = (Marshal.SizeOf<T>() + 15) & ~15;
        var slice = cmd.Transient(size, BufferUsage.Storage, out var data);
        data.Clear();
        MemoryMarshal.Write(data, in value);
        return device.DeviceAddressOf(slice.Buffer) + (ulong)slice.Offset;
    }

    private void Dispatch(ICommandList cmd, ICommandListV2 list, IGpuDevice2 device, Kernel kernel, ulong parameters, int width, int height) =>
        DispatchGroups(cmd, list, device, kernel, parameters, (width + 7) / 8, (height + 7) / 8);

    private void DispatchGroups(ICommandList cmd, ICommandListV2 list, IGpuDevice2 device, Kernel kernel, ulong parameters, int groupsX, int groupsY)
    {
        var tlas = scene.TopLevelAddress;
        var records = scene.RecordsAddress;
        (_push[0], _push[1], _push[2], _push[3]) = ((uint)tlas, (uint)(tlas >> 32), (uint)records, (uint)(records >> 32));
        (_push[4], _push[5]) = ((uint)parameters, (uint)(parameters >> 32));
        list.PushConstants(MemoryMarshal.AsBytes(_push.AsSpan()));
        cmd.BindComputePipeline(kernel.Pipeline);
        cmd.Dispatch(groupsX, groupsY);
        Dispatches++;
        _ = device;
    }

    /// <summary>The engine's includes the kernels read (yeti_rt.glsl, yeti_brdf.glsl).</summary>
    internal static string? Include(string name) => name is IncludeFile or GiIncludeFile or "yeti_brdf.glsl" ? LitShader.ReadResourceRaw(name) : null;

    /// <summary>Compiles <paramref name="kernel"/> on first use; false (logged once) when it fails.</summary>
    private bool Compile(IGpuDevice2 device, Kernel kernel)
    {
        if (kernel.State != 0) return kernel.State > 0;
        var result = device.CreateComputeShader2(new ComputeShaderDesc2(LitShader.ReadResourceRaw(kernel.File), kernel.File, KernelDefines, Include));
        if (!result.Ok)
        {
            kernel.State = -1;
            Log?.LogWarning("The ray-tracing kernel {Kernel} failed to compile; its effect keeps the raster fallback. {Log}", kernel.File, result.Log);
            return false;
        }
        kernel.Shader = result.Shader;
        kernel.Pipeline = device.GetComputePipeline2(new ComputePipelineDesc(kernel.Shader));
        kernel.State = 1;
        return true;
    }

    private void EnsureNoise(IGpuDevice2 device)
    {
        if (!_noise.IsNull) return;
        _ = device;
        _noise = GpuInterop.CreateTexture(BlueNoise.Size, BlueNoise.Size, TextureFormat.Rgba8, BlueNoise.Texels(), new SamplerDesc(Filter.Nearest, Filter.Nearest),
            name: "blue noise");
    }

    private static void Free(OcclusionState s)
    {
        GpuInterop.Destroy(s.HistoryA);
        GpuInterop.Destroy(s.HistoryB);
        GpuInterop.Destroy(s.Output);
        s.HistoryA = s.HistoryB = s.Output = default;
        s.Width = s.Height = 0;
        s.Valid = false;
    }

    private void FreeStates()
    {
        foreach (var s in _states.Values) Free(s);
        _states.Clear();
    }

    /// <summary>Frees the kernels, the noise and the histories (shutdown, or another device).</summary>
    public void Release()
    {
        FreeStates();
        FreeGlobalIllumination();
        if (GpuInterop.HasDevice)
        {
            var device = GpuInterop.Device;
            foreach (var k in (ReadOnlySpan<Kernel>)[_occlusion, _reflect, _resolve, _giTrace, _giStates, _giBlend])
                if (k.State == 1) device.Destroy(k.Shader);
            if (!_noise.IsNull) device.Destroy(_noise);
        }
        foreach (var k in (ReadOnlySpan<Kernel>)[_occlusion, _reflect, _resolve, _giTrace, _giStates, _giBlend]) k.State = 0;
        _noise = default;
        _device = null;
    }

    /// <summary>A camera's occlusion history state for tests: valid, the frame it last traced.</summary>
    internal (bool Valid, long LastFrame)? OcclusionStateOf(int camera) => _states.TryGetValue(camera, out var s) ? (s.Valid, s.LastFrame) : null;

    /// <summary>An <c>ivec4</c>.</summary>
    private readonly record struct Int4(int X, int Y, int Z, int W);

    /// <summary>A <c>uvec4</c>.</summary>
    private readonly record struct UInt4(uint X, uint Y, uint Z, uint W);
}
