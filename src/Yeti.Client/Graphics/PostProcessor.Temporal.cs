using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// What a camera's lit pass needs from its temporal effects this frame (M22 S4): the G-buffer-lite targets with the
/// camera's place in the motion data (last frame's view, and its reflections' mode and rect: <see cref="MotionVectors.AddView"/>),
/// and last frame's screen-space reflections, or default for none.
/// </summary>
internal readonly record struct TemporalFrame(GBufferTargets GBuffer, GpuTexture Reflections)
{
    /// <summary>Whether the camera writes its G-buffer this frame.</summary>
    public bool Active => GBuffer.Active;
}

/// <summary>The maths of temporal anti-aliasing and motion vectors (M22 S4), shared with the tests.</summary>
internal static class TemporalMath
{
    /// <summary>The radical inverse of <paramref name="index"/> in <paramref name="radix"/> (index 1 → 1/radix): the Halton sequence, in 0..1.</summary>
    public static float Halton(int index, int radix)
    {
        var result = 0f;
        var f = 1f;
        for (var i = index; i > 0; i /= radix)
        {
            f /= radix;
            result += f * (i % radix);
        }
        return result;
    }

    /// <summary>
    /// Frame <paramref name="frame"/>'s sub-pixel offset in pixels: Halton(2, 3) at index (frame mod samples) + 1 (index 0
    /// is the corner, skipped), centred to -0.5..0.5 and scaled.
    /// </summary>
    public static Vector2 Jitter(long frame, int samples, float scale)
    {
        var n = Math.Clamp(samples, 1, 64);
        var i = (int)(((frame % n) + n) % n) + 1;
        var s = float.IsFinite(scale) ? Math.Clamp(scale, 0f, 4f) : 1f;
        return new Vector2(Halton(i, 2) - 0.5f, Halton(i, 3) - 0.5f) * s;
    }

    /// <summary>
    /// <paramref name="projection"/> (GL clip space, System.Numerics order) shifted by <paramref name="pixels"/> on a
    /// <paramref name="width"/>×<paramref name="height"/> pixel viewport: a translation of clip x and y by 2·pixels/size
    /// times w, so perspective and orthographic projections both move by the same pixels everywhere.
    /// </summary>
    public static Matrix4x4 Jittered(in Matrix4x4 projection, Vector2 pixels, int width, int height)
    {
        var shift = Matrix4x4.Identity;
        shift.M41 = 2f * pixels.X / Math.Max(1, width);
        shift.M42 = 2f * pixels.Y / Math.Max(1, height);
        return projection * shift;
    }

    /// <summary>
    /// The dither phase of a temporal anti-aliasing camera's frame (M24 A6b), 0..2^24-1: the screen-door patterns' thresholds
    /// (lit.frag's and impostor.frag's <c>yetiDither</c>) shift by it, modulo 1, so the history averages cut-out edges,
    /// widened blades and level crossfades. Steps of sqrt(2) - 1, whose multiples spread evenly over any run of frames, and
    /// not the golden ratio, which the contact shadows' jitter steps by on the same noise.
    /// </summary>
    public static int DitherPhase(long frame) => (int)((frame & 0xFFFFFF) * 6949351 & 0xFFFFFF);

    /// <summary>
    /// The matrix from this frame's clip space as drawn (<paramref name="current"/>, jittered) to last frame's
    /// (<paramref name="previous"/>, without jitter), System.Numerics order: a pixel's NDC and depth through it give where
    /// its surface was on screen if only the camera moved.
    /// </summary>
    public static Matrix4x4 Reprojection(in Matrix4x4 current, in Matrix4x4 previous)
    {
        if (!Matrix4x4.Invert(current, out var inverse)) return Matrix4x4.Identity;
        return inverse * previous;
    }

    /// <summary>A world point's 0..1 viewport uv through a view-projection (System.Numerics order); false behind the camera.</summary>
    public static bool ToUv(Vector3 world, in Matrix4x4 viewProjection, out Vector2 uv)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), viewProjection);
        uv = default;
        if (clip.W <= 1e-5f) return false;
        uv = new Vector2(clip.X / clip.W * 0.5f + 0.5f, clip.Y / clip.W * 0.5f + 0.5f);
        return true;
    }

    /// <summary>
    /// The motion vector a surface point writes (lit.frag, M22 S4): where it was last frame (<paramref name="previousWorld"/>)
    /// minus where the camera's own motion would put it (<paramref name="world"/> through last frame's view-projection),
    /// in viewport uv. Zero for a static point, whatever the camera does.
    /// </summary>
    public static Vector2 Velocity(Vector3 previousWorld, Vector3 world, in Matrix4x4 previousViewProjection) =>
        ToUv(previousWorld, previousViewProjection, out var a) && ToUv(world, previousViewProjection, out var b) ? a - b : Vector2.Zero;

    /// <summary>Whether a camera moved further than <paramref name="distance"/> or turned more than <paramref name="angleDegrees"/> between two frames (a cut).</summary>
    public static bool IsCut(Vector3 lastPosition, Vector3 lastForward, Vector3 position, Vector3 forward, float distance, float angleDegrees)
    {
        if (float.IsFinite(distance) && distance > 0f && Vector3.DistanceSquared(lastPosition, position) > distance * distance) return true;
        if (!float.IsFinite(angleDegrees) || angleDegrees <= 0f || angleDegrees >= 180f) return false;
        var cos = Vector3.Dot(Vector3.Normalize(lastForward), Vector3.Normalize(forward));
        return cos < MathF.Cos(angleDegrees * (MathF.PI / 180f));
    }

    /// <summary>
    /// The texture mip bias for a camera resolving with temporal anti-aliasing (M24): <paramref name="bias"/>
    /// (<see cref="TemporalAntiAliasing.MipBias"/>; not finite: its default) plus log2(<paramref name="renderWidth"/> /
    /// <paramref name="outputWidth"/>), so a camera that renders below its output size (temporal upscaling) samples
    /// the mips of the output size; clamped to -4..0 and rounded to
    /// 1/<see cref="MipBiasSteps"/> of a level, since devices keep a sampler for every bias they are given.
    /// </summary>
    public static float MipBias(float bias, int renderWidth, int outputWidth)
    {
        if (!float.IsFinite(bias)) bias = TemporalAntiAliasing.DefaultMipBias;
        var scale = renderWidth > 0 && outputWidth > 0 ? MathF.Log2(renderWidth / (float)outputWidth) : 0f;
        return MathF.Round(Math.Clamp(bias + scale, -SamplerDesc.MaxMipLodBias, 0f) * MipBiasSteps) / MipBiasSteps;
    }

    /// <summary>The steps of <see cref="MipBias"/> in a mip level: 8.</summary>
    private const int MipBiasSteps = 8;

    /// <summary>
    /// The render scale a TAA camera uses (M24 temporal upscaling): its own <paramref name="camera"/>
    /// (<see cref="TemporalAntiAliasing.RenderScale"/>) when positive, else the quality's <paramref name="quality"/>
    /// (<see cref="RenderQuality.RenderScale"/>); not finite or not positive: 1. Clamped to
    /// <see cref="TemporalAntiAliasing.MinRenderScale"/>..1.
    /// </summary>
    public static float RenderScale(float camera, float quality)
    {
        var k = float.IsFinite(camera) && camera > 0f ? camera : float.IsFinite(quality) && quality > 0f ? quality : 1f;
        return Math.Clamp(k, TemporalAntiAliasing.MinRenderScale, 1f);
    }

    /// <summary>
    /// The scene buffer's size for an output of <paramref name="outputWidth"/>×<paramref name="outputHeight"/> pixels at
    /// <paramref name="scale"/>: each side rounded on its own, at least 1 (the scene surface then maps each axis with its
    /// own scale, <see cref="RenderSurface.Scaled"/>). The output size when the width rounds back to it (scale 1: native).
    /// </summary>
    public static (int Width, int Height) RenderSize(int outputWidth, int outputHeight, float scale)
    {
        if (outputWidth <= 0 || outputHeight <= 0 || !(scale < 1f)) return (outputWidth, outputHeight);
        var width = Math.Clamp((int)MathF.Round(outputWidth * scale), 1, outputWidth);
        if (width == outputWidth) return (outputWidth, outputHeight);
        return (width, Math.Clamp((int)MathF.Round(outputHeight * scale), 1, outputHeight));
    }

    /// <summary>
    /// The jitter sequence's length (M24): <paramref name="samples"/> (1..64) times the square of the upscale ratio
    /// (<paramref name="outputWidth"/> / <paramref name="renderWidth"/>) when the camera renders below its output, rounded
    /// up, at most 64: each output pixel then sees about as many samples near its centre as without upscaling.
    /// </summary>
    public static int JitterSamples(int samples, int renderWidth, int outputWidth)
    {
        var n = Math.Clamp(samples, 1, 64);
        if (renderWidth <= 0 || outputWidth <= renderWidth) return n;
        var ratio = outputWidth / (double)renderWidth;
        return Math.Clamp((int)Math.Ceiling(n * ratio * ratio - 1e-3), 1, 64);
    }
}

internal sealed partial class PostProcessor
{
    /// <summary>The reflections' depth pyramid levels (each its own storage texture; the trace reads all of them).</summary>
    internal const int SsrHiZLevels = 7;

    /// <summary>The temporal kernels, named after their files: the shared Hi-Z builder (M22 S7) and the reflection trace.</summary>
    internal static readonly string[] TemporalKernelFiles = ["foliage_hiz_depth.comp", "foliage_hiz_reduce.comp", "ssr_trace.comp"];

    private static readonly string[] HiZNames = ["ssr hi-z 0", "ssr hi-z 1", "ssr hi-z 2", "ssr hi-z 3", "ssr hi-z 4", "ssr hi-z 5", "ssr hi-z 6"];

    /// <summary>A camera's temporal state: its history and reflections (two of each, swapped every frame), its depth pyramid and last frame's view.</summary>
    private sealed class TemporalState
    {
        public GpuTexture HistoryA, HistoryB, SsrA, SsrB;
        public GpuTexture RtRaw; // M23b B2: the ray-traced reflections' trace, before the denoiser
        public readonly GpuTexture[] HiZ = new GpuTexture[SsrHiZLevels];
        public int SsrWidth, SsrHeight, HiZWidth, HiZHeight, SsrScale;
        public bool Flip, HistoryValid, SsrValid, HasPrevious;
        public long Frame;
        public int LastUsed;
        public int TaaFrame = int.MinValue;     // the frame the camera's TAA last ran: a gap starts the history again
        public Matrix4x4 PreviousViewProjection; // as drawn, unjittered
        public Vector3 PreviousPosition, PreviousForward;
        public Vector4 SsrRect;                  // the viewport's uv rect in the reflections written last
        public Matrix4x4 PreviousView;           // last frame's view (the occlusion history's depth test)

        // The screen-space occlusion's history (two, swapped every frame it runs; AccumulateAo).
        public GpuTexture AoA, AoB;
        public bool AoFlip, AoValid;
        public int AoFrame = int.MinValue;       // the frame the history was last written: a gap starts it again

        // This frame (PrepareTemporal → BeginTemporal → RunTemporal).
        public bool Taa, Ssr, Reset, Reflections;
        public int Prepared = -1, MotionView = -1;
        public Matrix4x4 ViewProjection, JitteredViewProjection; // as drawn
        public Vector2 JitterUv;                                // the jitter as drawn, in viewport uv
        public Matrix4x4 Reprojection, ToPreviousView;          // this frame's clip as drawn to last frame's clip, and to its view

        public GpuTexture HistoryPrevious => Flip ? HistoryB : HistoryA;
        public GpuTexture HistoryNext => Flip ? HistoryA : HistoryB;
        public GpuTexture SsrPrevious => Flip ? SsrB : SsrA;
        public GpuTexture SsrNext => Flip ? SsrA : SsrB;
        public GpuTexture AoPrevious => AoFlip ? AoB : AoA;
        public GpuTexture AoNext => AoFlip ? AoA : AoB;
    }

    private readonly Dictionary<int, TemporalState> _temporal = [];
    private TemporalState? _temporalNow;
    private GpuProgram _taaResolve = null!, _taaSharpen = null!, _aoTemporal = null!;
    private bool _taaOk, _aoTemporalOk, _temporalLoaded, _warnedUnsupported;
    private Kernel? _hizDepthKernel, _hizReduceKernel, _ssrKernel;
    private ILogger? _log;
    private readonly TextureBinding[] _ssrTextures = new TextureBinding[3];

    /// <summary>
    /// <c>YETI_DEBUG_RENDER_SCALE</c> (M24): a render scale (e.g. 0.67) that replaces <see cref="RenderQuality.RenderScale"/>
    /// for every TAA camera that leaves its own <see cref="TemporalAntiAliasing.RenderScale"/> at 0, to measure temporal
    /// upscaling in any game without changing it.
    /// </summary>
    internal const string RenderScaleVariable = "YETI_DEBUG_RENDER_SCALE";

    private static readonly float? DebugRenderScale =
        float.TryParse(Environment.GetEnvironmentVariable(RenderScaleVariable), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var k) && k > 0f ? k : null;

    /// <summary>The quality's render scale (<see cref="RenderQuality.RenderScale"/>), or <c>YETI_DEBUG_RENDER_SCALE</c>'s.</summary>
    private float QualityRenderScale => DebugRenderScale ?? Quality?.RenderScale ?? 1f;

    /// <summary>The motion vectors' entity history and the cameras' history resets (M22 S4); null: no resets.</summary>
    internal MotionVectors? Motion { get; set; }

    /// <summary>Temporal passes recorded in the last frame (tests): TAA resolve and sharpen, Hi-Z levels, traces.</summary>
    internal int TemporalPasses { get; private set; }

    private void LoadTemporal(IGpuDevice device, ILogger log)
    {
        _log = log;
        _temporalLoaded = true;
        if (!device.Caps.Compute || !device.Caps.StorageBuffers) return; // D-076 D1: SDL3 only
        var vert = LitShader.ReadResource("post.vert");
        _taaResolve = Compile(vert, "taa_resolve.frag", out var resolveOk, log);
        _taaSharpen = Compile(vert, "taa_sharpen.frag", out var sharpenOk, log);
        _taaOk = resolveOk && sharpenOk;
        if (!_taaOk) log.LogWarning("The temporal anti-aliasing shaders failed to compile; TemporalAntiAliasing is ignored.");
        _aoTemporal = Compile(vert, "ao_temporal.frag", out _aoTemporalOk, log);
        if (!_aoTemporalOk) log.LogWarning("The ambient occlusion history shader failed to compile; ambient occlusion keeps no history.");
        var kernels = new Kernel[TemporalKernelFiles.Length];
        for (var i = 0; i < kernels.Length; i++)
        {
            var result = device.CreateComputeShader(new ComputeShaderDesc(PrepareKernel(TemporalKernelFiles[i], device.Conventions), TemporalKernelFiles[i]));
            if (!result.Ok)
            {
                foreach (var k in kernels)
                    if (k != null) device.Destroy(k.Shader);
                log.LogWarning("The screen-space reflection kernel {Kernel} failed to compile; ScreenSpaceReflections is ignored. {Log}", TemporalKernelFiles[i], result.Log);
                return;
            }
            kernels[i] = new Kernel(result.Shader, result.Reflection!, device.GetComputePipeline(new ComputePipelineDesc(result.Shader)));
        }
        (_hizDepthKernel, _hizReduceKernel, _ssrKernel) = (kernels[0], kernels[1], kernels[2]);
        // M23 A6d: on the native device's full tier the trace dispatches through its v2 twin (KernelTwin); since M23b B5a the
        // Hi-Z kernels (shared with GPU foliage and meshlet occlusion) do too.
        for (var i = 0; i < kernels.Length; i++) kernels[i].V2 = KernelTwin.Create(device, TemporalKernelFiles[i], kernels[i].Reflection, log);
    }

    private void UnloadTemporal()
    {
        foreach (var state in _temporal.Values) FreeTemporal(state);
        _temporal.Clear();
        _temporalNow = null;
        if (_taaOk)
        {
            _taaResolve.Release();
            _taaSharpen.Release();
        }
        if (_aoTemporalOk) _aoTemporal.Release();
        _taaOk = _aoTemporalOk = false;
        if (GpuInterop.HasDevice)
            foreach (var k in (ReadOnlySpan<Kernel?>)[_hizDepthKernel, _hizReduceKernel, _ssrKernel])
            {
                if (k != null) GpuInterop.Device.Destroy(k.Shader);
                k?.V2?.Release(GpuInterop.Device);
            }
        _hizDepthKernel = _hizReduceKernel = _ssrKernel = null;
        Motion?.Unload(GpuInterop.HasDevice ? GpuInterop.Device : null);
        if (Motion != null) Motion.Supported = false;
        _temporalLoaded = false;
    }

    private void EvictTemporal()
    {
        TemporalPasses = 0;
        if (_temporal.Count == 0) return;
        _evict.Clear();
        foreach (var (key, state) in _temporal)
            if (_frame - state.LastUsed > EvictAfterFrames) _evict.Add(key);
        foreach (var key in _evict)
        {
            FreeTemporal(_temporal[key]);
            _temporal.Remove(key);
        }
    }

    /// <summary>Whether TAA and SSR can run on this device at all (compute and storage: SDL3; D-076 D1).</summary>
    private static bool TemporalSupported => GpuInterop.HasDevice && GpuInterop.Device.Caps is { Compute: true, StorageBuffers: true };

    /// <summary>Whether a camera's settings ask for TAA and it runs (the shaders compiled, the tier allows it, SDL3).</summary>
    private bool TaaActive(in PostProcess p)
    {
        if (!p.TemporalAntiAliasing.Enabled || !(Quality?.Taa ?? true)) return false;
        if (_taaOk) return true;
        WarnUnsupported();
        return false;
    }

    /// <summary>Whether a camera's settings ask for SSR and it runs (the kernels compiled, the tier allows it, SDL3).</summary>
    private bool SsrActive(in PostProcess p)
    {
        if (!p.ScreenSpaceReflections.Enabled || !(Quality?.Ssr ?? true)) return false;
        if (_ssrKernel != null) return true;
        WarnUnsupported();
        return false;
    }

    /// <summary>On a device without them (GL), the first camera that asks for TAA or SSR logs one warning (D-076 D1).</summary>
    private void WarnUnsupported()
    {
        if (_warnedUnsupported || !_temporalLoaded || TemporalSupported) return;
        _warnedUnsupported = true;
        _log?.LogWarning("Temporal anti-aliasing and screen-space reflections need the SDL3 backend (compute); on {Device} cameras keep their usual anti-aliasing and reflections.",
            GpuInterop.HasDevice ? GpuInterop.Device.Name : "this device");
    }

    /// <summary>Whether a camera with <paramref name="p"/> draws motion vectors this frame (TAA or SSR runs for it).</summary>
    internal bool WantsMotion(in PostProcess p) => _loaded && !_failed && p.Enabled && (TaaActive(p) || SsrActive(p));

    /// <summary>
    /// A 3D camera's temporal frame, before the 3D gather (from the render system, once per camera that
    /// <see cref="WantsMotion"/>): its state, the history reset (first frame, cut, <see cref="MotionVectors.ResetHistory"/>),
    /// and its view in the motion data: last frame's view-projection as drawn without jitter (this frame's after a reset),
    /// and last frame's reflections when they are still valid.
    /// </summary>
    internal void PrepareTemporal(in PostProcess p, in CameraView view)
    {
        if (Motion is not { } motion || !view.Is3D) return;
        var taa = TaaActive(p);
        var ssr = SsrActive(p);
        if (!taa && !ssr) return;
        var key = view.Entity.IsAlive ? view.Entity.Id : -1;
        if (!_temporal.TryGetValue(key, out var state))
        {
            state = new TemporalState();
            _temporal[key] = state;
        }
        state.LastUsed = _frame;
        state.Taa = taa;
        state.Ssr = ssr;
        ref readonly var t = ref p.TemporalAntiAliasing;
        var reset = !state.HasPrevious || motion.TakeReset(key)
            || TemporalMath.IsCut(state.PreviousPosition, state.PreviousForward, view.Position, view.Forward, t.CutDistance, t.CutAngle);
        state.Reset = reset;
        if (reset) state.HistoryValid = state.SsrValid = false;
        // The scene buffer is off-screen: the projection as drawn flips Y where the device does.
        var flip = GpuInterop.HasDevice && GpuInterop.Device.Conventions.OffscreenFlipY;
        state.ViewProjection = view.View * (flip ? ViewState.Flipped(view.Projection) : view.Projection);
        var previous = reset ? state.ViewProjection : state.PreviousViewProjection;
        state.Reflections = ssr && state.SsrValid;
        var intensity = float.IsFinite(p.ScreenSpaceReflections.Intensity) ? Math.Max(0f, p.ScreenSpaceReflections.Intensity) : 1f;
        state.MotionView = motion.AddView(previous, state.Reflections ? new Vector2(1f, intensity) : Vector2.Zero, state.SsrRect);
        state.Prepared = _frame;
        // M24: textures sample finer mips while TAA's jitter averages them (the AnisotropySystem applies it next frame),
        // plus log2 of the render scale when the camera upscales, so they sample the output size's mips.
        if (taa)
        {
            const int steps = 10_000;
            var scale = TemporalMath.RenderScale(t.RenderScale, QualityRenderScale);
            GpuInterop.TemporalMipBias = MathF.Min(GpuInterop.TemporalMipBias, TemporalMath.MipBias(t.MipBias, (int)MathF.Round(scale * steps), steps));
        }
    }

    /// <summary>
    /// A 3D camera starts (from <see cref="Begin(in RenderSurface, Color, in PostProcess, ref CameraView, out RenderSurface, out TemporalFrame)"/>,
    /// after <see cref="PrepareTemporal"/>): the G-buffer-lite, a history reset on a resize or after a frame without TAA, this frame's jitter applied to
    /// <paramref name="view"/>, and the lit pass's inputs.
    /// </summary>
    private void BeginTemporal(in PostProcess p, ref CameraView view, out TemporalFrame temporal)
    {
        temporal = default;
        _temporalNow = null;
        var key = view.Entity.IsAlive ? view.Entity.Id : -1;
        if (!_temporal.TryGetValue(key, out var state) || state.Prepared != _frame || Motion is not { } motion) return;
        var b = _current!;
        var o = _output ?? b; // M24: the output-size buffers when the camera upscales
        if (!EnsureGBuffer(b, taaOut: ReferenceEquals(o, b))) return;
        var taa = state.Taa;
        if (taa && state.TaaFrame != _frame - 1) state.HistoryValid = false; // TAA was off last frame: the history is stale
        if (taa && !EnsureHistory(state, o.Width, o.Height))
        {
            state.Taa = taa = false;
            if (!state.Ssr) return;
        }

        // This frame's jitter, on the projection as the camera draws it (System.Numerics, then as drawn: Y flipped).
        ref readonly var t = ref p.TemporalAntiAliasing;
        var s = _sceneSurface.Scale;
        int width = Math.Max(1, RenderSurface.WholePixels(view.ViewportWidth * s)), height = Math.Max(1, RenderSurface.WholePixels(view.ViewportHeight * _sceneSurface.ScaleY));
        // M24: the sequence grows with the upscale ratio, so each output pixel still gets samples near its centre.
        var samples = TemporalMath.JitterSamples(t.JitterSamples, b.Width, o.Width);
        var jitter = taa ? TemporalMath.Jitter(state.Frame, samples, t.JitterScale) : Vector2.Zero;
        if (jitter != Vector2.Zero) view.Projection = TemporalMath.Jittered(view.Projection, jitter, width, height);
        state.JitteredViewProjection = view.View * _sceneSurface.Projection(view.Projection);
        state.JitterUv = new Vector2(jitter.X / width, (_sceneSurface.FlipY ? -jitter.Y : jitter.Y) / height);
        // Before RunTemporal moves "last frame" on: where this frame's pixels were (the occlusion history reads them).
        state.Reprojection = TemporalMath.Reprojection(state.JitteredViewProjection, state.Reset ? state.ViewProjection : state.PreviousViewProjection);
        state.ToPreviousView = TemporalMath.Reprojection(state.JitteredViewProjection, state.Reset ? view.View : state.PreviousView);
        var phase = taa ? TemporalMath.DitherPhase(state.Frame) : 0; // M24 A6b
        state.Frame++;
        _temporalNow = state;
        temporal = new TemporalFrame(new GBufferTargets(b.Velocity, b.Surface, state.MotionView, motion.Texture, phase, taa),
            state.Reflections ? state.SsrPrevious : default);
    }

    /// <summary>
    /// The camera's TAA resolve and sharpening (from the render-size <paramref name="b"/> into the output-size
    /// <paramref name="o"/>, the same set unless the camera upscales), then its reflection trace (render size); ends its
    /// temporal frame.
    /// </summary>
    private void RunTemporal(ICommandList cmd, in PostProcess p, Buffers b, Buffers o, in CameraView view, Rect src, Vector4 viewRect, Rect srcOut,
        Vector4 viewRectOut, in Matrix4x4 projection, in Matrix4x4 inverse, bool linear, GpuTexture ao)
    {
        var state = _temporalNow!;
        _temporalNow = null;
        if (state.Taa) RunTaa(cmd, p.TemporalAntiAliasing, b, o, state, src, viewRect, srcOut, viewRectOut, linear, ao);
        if (state.Ssr) RunSsr(cmd, p.ScreenSpaceReflections, b, state, view, src, projection, inverse, linear);
        state.PreviousViewProjection = state.ViewProjection;
        state.PreviousView = view.View;
        state.PreviousPosition = view.Position;
        state.PreviousForward = view.Forward;
        state.HasPrevious = true;
        state.Flip = !state.Flip;
    }

    /// <summary>
    /// TAA: the resolve into the next history, then the sharpening into the anti-aliased scene the rest of the stack reads.
    /// M24 temporal upscaling: when <paramref name="o"/> is not <paramref name="b"/>, the resolve reads the render-size
    /// scene and writes the output-size history (taa_resolve.frag's reconstruction), and the sharpening writes
    /// <paramref name="o"/>'s scene colour. M24 A6b: <paramref name="ao"/>, the frame's occlusion (or none), darkens the scene
    /// as the resolve reads it, so the history anti-aliases it with the surfaces.
    /// </summary>
    private void RunTaa(ICommandList cmd, in TemporalAntiAliasing t, Buffers b, Buffers o, TemporalState state, Rect src, Vector4 viewRect, Rect srcOut,
        Vector4 viewRectOut, bool linear, GpuTexture ao)
    {
        var upscale = !ReferenceEquals(o, b);
        var texel = new Vector2(1f / b.Width, 1f / b.Height);
        var outTexel = new Vector2(1f / o.Width, 1f / o.Height);
        var previous = state.Reset ? state.ViewProjection : state.PreviousViewProjection;
        var r = _taaResolve;
        var w = r.Begin();
        w.Set(r.Find("reprojection"), Matrix4x4.Transpose(TemporalMath.Reprojection(state.JitteredViewProjection, previous)));
        w.Set(r.Find("viewRect"), viewRect);
        w.Set(r.Find("texel"), texel);
        w.Set(r.Find("jitter"), state.JitterUv);
        float lo = Unit(t.FeedbackMin, TemporalAntiAliasing.DefaultFeedbackMin), hi = Unit(t.FeedbackMax, TemporalAntiAliasing.DefaultFeedbackMax);
        w.Set(r.Find("feedback"), new Vector2(MathF.Min(lo, hi), hi));
        w.Set(r.Find("gamma"), float.IsFinite(t.VarianceClip) ? Math.Clamp(t.VarianceClip, 0.25f, 8f) : 1f);
        w.Set(r.Find("motionReject"), float.IsFinite(t.MotionRejection) && t.MotionRejection > 0f ? t.MotionRejection : TemporalAntiAliasing.DefaultMotionRejection);
        w.Set(r.Find("decode"), linear ? 1 : 0);
        w.Set(r.Find("historyValid"), state.HistoryValid ? 1 : 0);
        w.Set(r.Find("aoEnabled"), ao.IsNull ? 0 : 1);
        // M24: the output's viewport and texel for the history, and the upscale ratio (0: the plain TAA path).
        w.Set(r.Find("outRect"), viewRectOut);
        w.Set(r.Find("outTexel"), outTexel);
        w.Set(r.Find("upscale"), upscale ? srcOut.Width / MathF.Max(src.Width, 1f) : 0f);
        r.Stage(w);
        var history = new Buffer { Texture = state.HistoryNext, Width = o.Width, Height = o.Height };
        var extras = TaaExtras(r, state.HistoryValid ? state.HistoryPrevious : GpuInterop.Device.White, b.Velocity, b.SceneDepth, ao);
        Draw(cmd, r, new TextureView(b.SceneColor, b.Width, b.Height), src, history.Surface, srcOut, Batch2D.Blend.None, clear: false, default, extras, TaaPass);
        TemporalPasses++;

        var target = upscale ? new Buffer { Texture = o.SceneColor, Width = o.Width, Height = o.Height } : b.TaaOut;
        var sh = _taaSharpen;
        var sw = sh.Begin();
        sw.Set(sh.Find("viewRect"), viewRectOut);
        sw.Set(sh.Find("texel"), outTexel);
        sw.Set(sh.Find("sharpness"), Unit(t.Sharpness, TemporalAntiAliasing.DefaultSharpness));
        sw.Set(sh.Find("encode"), linear ? 1 : 0);
        sh.Stage(sw);
        Draw(cmd, sh, history.View, srcOut, target.Surface, srcOut, Batch2D.Blend.None, clear: false, default, [], TaaPass);
        TemporalPasses++;
        state.HistoryValid = true;
        state.TaaFrame = _frame;
        _sceneColor = target.Texture;

        static float Unit(float v, float fallback) => float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : fallback;
    }

    private ReadOnlySpan<(int Unit, GpuTexture Texture, GpuSampler Sampler)> TaaExtras(GpuProgram program, GpuTexture history, GpuTexture velocity, GpuTexture depth,
        GpuTexture ao = default)
    {
        var n = 0;
        Add(program.FindTexture("historyTex"), history, _linearClamp);
        Add(program.FindTexture("velocityTex"), velocity, _pointClamp);
        Add(program.FindTexture("depthTex"), depth, _pointClamp);
        Add(program.FindTexture("aoTex"), ao, _linearClamp);
        return _extras.AsSpan(0, n);

        void Add(int unit, GpuTexture texture, GpuSampler sampler)
        {
            if (unit >= 0 && !texture.IsNull) _extras[n++] = (unit, texture, sampler);
        }
    }

    /// <summary>
    /// The frames the screen-space occlusion averages for <see cref="AmbientOcclusion.TemporalFrames"/>
    /// <paramref name="frames"/>: ≤ 0 the default, at most <see cref="AmbientOcclusion.MaxTemporalFrames"/>; 1 keeps no history.
    /// </summary>
    internal static int AoTemporalFrames(int frames) =>
        frames <= 0 ? AmbientOcclusion.DefaultTemporalFrames : Math.Min(frames, AmbientOcclusion.MaxTemporalFrames);

    /// <summary>
    /// The screen-space occlusion's temporal accumulation on a camera with motion vectors (the GTAO flicker fix):
    /// <paramref name="occlusion"/> (this frame's, blurred) blended with the camera's history, reprojected along the motion
    /// vectors and rejected on disocclusion (ao_temporal.frag), into the next history, which it returns for the composite.
    /// Returns <paramref name="occlusion"/> as it is when the camera keeps no history (<see cref="AmbientOcclusion.TemporalFrames"/>
    /// 1) or the history can't be made.
    /// </summary>
    private GpuTexture AccumulateAo(ICommandList cmd, in AoParams ao, Buffers b, TemporalState state, GpuTexture occlusion, in Matrix4x4 inverse,
        Vector4 viewRect, Vector2 texel, int width, int height)
    {
        var frames = AoTemporalFrames(ao.Frames);
        if (frames <= 1 || !_aoTemporalOk || occlusion.IsNull || !EnsureAoHistory(state, width, height))
        {
            state.AoValid = false;
            return occlusion;
        }
        var valid = state.AoValid && state.AoFrame == _frame - 1 && !state.Reset;
        var r = _aoTemporal;
        var w = r.Begin();
        w.Set(r.Find("reprojection"), Matrix4x4.Transpose(state.Reprojection));
        w.Set(r.Find("toPreviousView"), Matrix4x4.Transpose(state.ToPreviousView));
        w.Set(r.Find("invProjection"), Matrix4x4.Transpose(inverse));
        w.Set(r.Find("viewRect"), viewRect);
        w.Set(r.Find("depthTexel"), texel);
        w.Set(r.Find("frames"), (float)frames);
        w.Set(r.Find("historyValid"), valid ? 1 : 0);
        r.Stage(w);
        var next = new Buffer { Texture = state.AoNext, Width = width, Height = height };
        var whole = new Rect(0, 0, width, height);
        var extras = TaaExtras(r, valid ? state.AoPrevious : GpuInterop.Device.White, b.Velocity, b.SceneDepth);
        Draw(cmd, r, new TextureView(occlusion, width, height), whole, next.Surface, whole, Batch2D.Blend.None, clear: false, default, extras, AoHistoryPass);
        TemporalPasses++;
        state.AoFlip = !state.AoFlip;
        state.AoValid = true;
        state.AoFrame = _frame;
        return next.Texture;
    }

    /// <summary>The camera's two occlusion histories at the occlusion's size (a new size starts them again).</summary>
    private static bool EnsureAoHistory(TemporalState state, int width, int height)
    {
        if (!state.AoA.IsNull && !state.AoB.IsNull)
        {
            var desc = GpuInterop.Device.Describe(state.AoA);
            if (desc.Width == width && desc.Height == height) return true;
        }
        GpuInterop.Destroy(state.AoA);
        GpuInterop.Destroy(state.AoB);
        state.AoA = CreateBuffer(width, height, hdr: true, "ao history A").Texture;
        state.AoB = CreateBuffer(width, height, hdr: true, "ao history B").Texture;
        state.AoValid = false;
        return !state.AoA.IsNull && !state.AoB.IsNull;
    }

    /// <summary>
    /// SSR: the nearest-depth pyramid of the camera's viewport (the shared Hi-Z kernels, one compute pass per level),
    /// then the trace into the camera's next reflection texture, which its lit pass reads next frame.
    /// </summary>
    private void RunSsr(ICommandList cmd, in ScreenSpaceReflections r, Buffers b, TemporalState state, in CameraView view, Rect src,
        in Matrix4x4 projection, in Matrix4x4 inverse, bool linear)
    {
        var traced = RayTraced is { Reflections: true }; // M23b B2: ray-traced reflections in place of the screen-space trace
        var full = traced
            ? RayTracedEffectPolicy.FullResolution(RayTraced!.Settings.Reflections.Resolution, Quality?.RayTracingFullResolution ?? false)
            : r.Resolution == SsrResolution.Full || (r.Resolution == SsrResolution.Auto && (Quality?.SsrFullResolution ?? false));
        var scale = full ? 1 : 2;
        var (x, y, w, h) = RenderSurface.WholePixels(src);
        if (traced && EnsureSsr(state, b, scale) && EnsureRtRaw(state) && TraceRayReflections(cmd, b, state, view, x, y, w, h, scale)) return;
        if (!EnsureSsr(state, b, scale) || !EnsureHiZ(state, w, h)) return;

        // The pyramid: level 0 the nearest linear depth of each pixel, then 2x2 reductions.
        var depthKernel = _hizDepthKernel!;
        var reduce = _hizReduceKernel!;
        var hiz2 = depthKernel.V2 != null && reduce.V2 != null && cmd is ICommandListV2 { DrawsV2: true } hizList ? hizList : null; // M23b B5a
        ReadOnlySpan<StorageBinding> level0 = [StorageBinding.Of(0, state.HiZ[0])];
        cmd.BeginComputePass(level0, HiZNames[0]);
        TemporalPasses++;
        var unit = depthKernel.Reflection.FindTexture("sceneDepth");
        if (hiz2 == null)
        {
            cmd.BindComputePipeline(depthKernel.Pipeline);
            if (unit >= 0) cmd.BindTextures([new TextureBinding(unit, b.SceneDepth, _pointClamp)]);
        }
        var u = depthKernel.Begin();
        u.Set(depthKernel.Find("source"), x, y, w, h);
        u.Set(depthKernel.Find("size"), w, h);
        u.Set(depthKernel.Find("inverseProjection"), Matrix4x4.Transpose(inverse));
        u.Set(depthKernel.Find("block"), 1);
        u.Set(depthKernel.Find("nearest"), 1);
        if (hiz2 != null)
            depthKernel.V2!.Dispatch(cmd, hiz2, depthKernel.Block, [new TextureBinding(unit, b.SceneDepth, _pointClamp)], level0, level0, (w + 7) / 8, (h + 7) / 8, 1,
                GpuInterop.Device.Frame);
        else
        {
            cmd.PushUniforms(u.Done());
            cmd.Dispatch((w + 7) / 8, (h + 7) / 8);
        }
        cmd.EndComputePass();
        Span<StorageBinding> reduceStorage = stackalloc StorageBinding[2];
        for (var k = 1; k < SsrHiZLevels; k++)
        {
            var (sw, sh) = HiZSize(state, k - 1);
            var (lw, lh) = HiZSize(state, k);
            reduceStorage[0] = StorageBinding.Of(0, state.HiZ[k]);
            reduceStorage[1] = StorageBinding.Of(1, state.HiZ[k - 1]);
            cmd.BeginComputePass(reduceStorage[..1], HiZNames[k]);
            TemporalPasses++;
            var ru = reduce.Begin();
            ru.Set(reduce.Find("sourceSize"), sw, sh);
            ru.Set(reduce.Find("size"), lw, lh);
            ru.Set(reduce.Find("nearest"), 1);
            if (hiz2 != null)
                reduce.V2!.Dispatch(cmd, hiz2, reduce.Block, [], reduceStorage, reduceStorage[..1], (lw + 7) / 8, (lh + 7) / 8, 1, GpuInterop.Device.Frame);
            else
            {
                cmd.BindComputePipeline(reduce.Pipeline);
                cmd.BindStorage(reduceStorage[1..]);
                cmd.PushUniforms(ru.Done());
                cmd.Dispatch((lw + 7) / 8, (lh + 7) / 8);
            }
            cmd.EndComputePass();
        }

        // The trace.
        var kernel = _ssrKernel!;
        int tx = x / scale, ty = y / scale, tw = (w + scale - 1) / scale, th = (h + scale - 1) / scale;
        tw = Math.Min(tw, state.SsrWidth - tx);
        th = Math.Min(th, state.SsrHeight - ty);
        var next = state.SsrNext;
        ReadOnlySpan<StorageBinding> traceWrites = [StorageBinding.Of(0, next)];
        cmd.BeginComputePass(traceWrites, "ssr trace");
        TemporalPasses++;
        var v2 = kernel.V2 != null && cmd is ICommandListV2 { DrawsV2: true } list ? list : null; // M23 A6d
        if (v2 == null) cmd.BindComputePipeline(kernel.Pipeline);
        var n = 0;
        n = Bind(n, kernel.Reflection.FindTexture("sceneDepth"), b.SceneDepth, _pointClamp);
        n = Bind(n, kernel.Reflection.FindTexture("surfaceTex"), b.Surface, _pointClamp);
        n = Bind(n, kernel.Reflection.FindTexture("sceneColor"), _sceneColor, _linearClamp);
        if (v2 == null) cmd.BindTextures(_ssrTextures.AsSpan(0, n));
        Span<StorageBinding> levels = stackalloc StorageBinding[SsrHiZLevels + 1];
        levels[SsrHiZLevels] = traceWrites[0];
        for (var k = 0; k < SsrHiZLevels; k++) levels[k] = StorageBinding.Of(1 + k, state.HiZ[k]);
        if (v2 == null) cmd.BindStorage(levels[..SsrHiZLevels]);
        var t = kernel.Begin();
        t.Set(kernel.Find("source"), x, y, w, h);
        t.Set(kernel.Find("target"), tx, ty, tw, th);
        t.Set(kernel.Find("bufferSize"), new Vector2(b.Width, b.Height));
        t.Set(kernel.Find("scale"), scale);
        t.Set(kernel.Find("projection"), Matrix4x4.Transpose(projection));
        t.Set(kernel.Find("inverseProjection"), Matrix4x4.Transpose(inverse));
        t.Set(kernel.Find("view"), Matrix4x4.Transpose(view.View));
        t.Set(kernel.Find("params"), new Vector4(Positive(r.MaxDistance, 60f), Positive(r.Thickness, 0.5f),
            float.IsFinite(r.MaxRoughness) ? Math.Clamp(r.MaxRoughness, 0.01f, 1f) : 0.6f, float.IsFinite(r.EdgeFade) ? Math.Clamp(r.EdgeFade, 0.001f, 0.5f) : 0.1f));
        t.Set(kernel.Find("steps"), Math.Clamp(r.MaxSteps, 1, 512), Math.Clamp(r.HiZLevels, 1, SsrHiZLevels));
        t.Set(kernel.Find("jitter"), state.Taa ? TemporalMath.Halton((int)(state.Frame % 64) + 1, 5) : 0f);
        t.Set(kernel.Find("near"), MathF.Max(view.Near, 1e-3f));
        t.Set(kernel.Find("shading"), new Vector2(float.IsFinite(r.Scatter) ? Math.Clamp(r.Scatter, 0f, 2f) : 0.35f, Positive(r.MaxBrightness, 4f)));
        t.Set(kernel.Find("decode"), linear ? 1 : 0);
        if (v2 != null)
            kernel.V2!.Dispatch(cmd, v2, kernel.Block, _ssrTextures.AsSpan(0, n), levels, traceWrites, (tw + 7) / 8, (th + 7) / 8, 1, GpuInterop.Device.Frame);
        else
        {
            cmd.PushUniforms(t.Done());
            cmd.Dispatch((tw + 7) / 8, (th + 7) / 8);
        }
        cmd.EndComputePass();
        state.SsrValid = true;
        state.SsrRect = new Vector4((float)tx / state.SsrWidth, (float)ty / state.SsrHeight, (float)w / scale / state.SsrWidth, (float)h / scale / state.SsrHeight);

        static float Positive(float v, float fallback) => float.IsFinite(v) && v > 0f ? v : fallback;
    }

    /// <summary>
    /// M23b B2: the camera's ray-traced reflections into its next reflection texture (trace, then the denoiser with last
    /// frame's as the history); false when they can't run, and the screen-space trace runs instead.
    /// </summary>
    private bool TraceRayReflections(ICommandList cmd, Buffers b, TemporalState state, in CameraView view, int x, int y, int w, int h, int scale)
    {
        int tx = x / scale, ty = y / scale, tw = Math.Min((w + scale - 1) / scale, state.SsrWidth - tx), th = Math.Min((h + scale - 1) / scale, state.SsrHeight - ty);
        var previous = state.Reset ? state.ViewProjection : state.PreviousViewProjection;
        var lighting = HitLighting?.Invoke() ?? new RayTracedFrame.HitLighting(Vector3.UnitY, Vector3.Zero, new Vector3(0.2f), new Vector3(0.1f));
        if (!RayTraced!.TraceReflections(cmd, view, state.JitteredViewProjection, previous, b.SceneDepth, b.Surface, state.RtRaw, state.SsrPrevious, state.SsrNext,
                state.Reset || !state.SsrValid, state.SsrRect, new RectI(x, y, w, h), new RectI(tx, ty, tw, th), scale, lighting))
            return false;
        TemporalPasses += 2;
        state.SsrValid = true;
        state.SsrRect = new Vector4((float)tx / state.SsrWidth, (float)ty / state.SsrHeight, (float)w / scale / state.SsrWidth, (float)h / scale / state.SsrHeight);
        return true;
    }

    /// <summary>The ray-traced reflections' trace texture at the reflections' size (M23b B2).</summary>
    private static bool EnsureRtRaw(TemporalState state)
    {
        if (!state.RtRaw.IsNull)
        {
            var desc = GpuInterop.Device.Describe(state.RtRaw);
            if (desc.Width == state.SsrWidth && desc.Height == state.SsrHeight) return true;
            GpuInterop.Destroy(state.RtRaw);
        }
        state.RtRaw = GpuInterop.Device.CreateTexture(new TextureDesc(state.SsrWidth, state.SsrHeight, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.Storage,
            Name: "rt reflections trace"));
        return !state.RtRaw.IsNull;
    }

    private int Bind(int n, int unit, GpuTexture texture, GpuSampler sampler)
    {
        if (unit < 0) return n;
        _ssrTextures[n] = new TextureBinding(unit, texture, sampler);
        return n + 1;
    }

    private static (int Width, int Height) HiZSize(TemporalState state, int k) => (Math.Max(1, state.HiZWidth >> k), Math.Max(1, state.HiZHeight >> k));

    /// <summary>
    /// The buffers' motion vectors and surface, and (with <paramref name="taaOut"/>: the camera resolves at this size, not
    /// upscaling) the anti-aliased scene, made on first use.
    /// </summary>
    private static bool EnsureGBuffer(Buffers b, bool taaOut)
    {
        if (!b.Velocity.IsNull)
        {
            if (!taaOut || b.TaaOut.Ok) return true;
            b.TaaOut = CreateBuffer(b.Width, b.Height, hdr: true, "taa output");
            return b.TaaOut.Ok;
        }
        var device = GpuInterop.Device;
        b.Velocity = device.CreateTexture(new TextureDesc(b.Width, b.Height, TextureFormat.Rg16F, TextureUsage.Sampled | TextureUsage.RenderTarget,
            Name: "motion vectors"));
        b.Surface = device.CreateTexture(new TextureDesc(b.Width, b.Height, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget,
            Name: "surface"));
        if (taaOut) b.TaaOut = CreateBuffer(b.Width, b.Height, hdr: true, "taa output");
        if (!b.Velocity.IsNull && !b.Surface.IsNull && (!taaOut || b.TaaOut.Ok)) return true;
        FreeGBuffer(b);
        return false;
    }

    private static void FreeGBuffer(Buffers b)
    {
        GpuInterop.Destroy(b.Velocity);
        GpuInterop.Destroy(b.Surface);
        GpuInterop.Destroy(b.TaaOut.Texture);
        b.Velocity = b.Surface = default;
        b.TaaOut = default;
    }

    /// <summary>
    /// The camera's two histories at <paramref name="width"/>×<paramref name="height"/>, the output size (a new size
    /// starts them again), checked against the textures themselves.
    /// </summary>
    private static bool EnsureHistory(TemporalState state, int width, int height)
    {
        if (!state.HistoryA.IsNull && !state.HistoryB.IsNull)
        {
            var desc = GpuInterop.Device.Describe(state.HistoryA);
            if (desc.Width == width && desc.Height == height) return true;
        }
        GpuInterop.Destroy(state.HistoryA);
        GpuInterop.Destroy(state.HistoryB);
        state.HistoryA = CreateBuffer(width, height, hdr: true, "taa history A").Texture;
        state.HistoryB = CreateBuffer(width, height, hdr: true, "taa history B").Texture;
        state.HistoryValid = false;
        return !state.HistoryA.IsNull && !state.HistoryB.IsNull;
    }

    /// <summary>The camera's two reflection textures at the buffer's size over <paramref name="scale"/>.</summary>
    private static bool EnsureSsr(TemporalState state, Buffers b, int scale)
    {
        int w = (b.Width + scale - 1) / scale, h = (b.Height + scale - 1) / scale;
        if (!state.SsrA.IsNull && state.SsrWidth == w && state.SsrHeight == h) return true;
        GpuInterop.Destroy(state.SsrA);
        GpuInterop.Destroy(state.SsrB);
        var device = GpuInterop.Device;
        var desc = new TextureDesc(w, h, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.Storage, Name: "ssr A");
        state.SsrA = device.CreateTexture(desc);
        state.SsrB = device.CreateTexture(desc with { Name = "ssr B" });
        foreach (var t in (ReadOnlySpan<GpuTexture>)[state.SsrA, state.SsrB])
            if (!t.IsNull) device.SetTextureSampler(t, SamplerDesc.ClampedLinear);
        (state.SsrWidth, state.SsrHeight, state.SsrScale) = (w, h, scale);
        state.SsrValid = false;
        return !state.SsrA.IsNull && !state.SsrB.IsNull;
    }

    /// <summary>The camera's depth pyramid for a <paramref name="width"/>×<paramref name="height"/> viewport.</summary>
    private static bool EnsureHiZ(TemporalState state, int width, int height)
    {
        if (!state.HiZ[0].IsNull && state.HiZWidth == width && state.HiZHeight == height) return true;
        FreeHiZ(state);
        state.HiZWidth = width;
        state.HiZHeight = height;
        var device = GpuInterop.Device;
        for (var k = 0; k < SsrHiZLevels; k++)
        {
            var (w, h) = HiZSize(state, k);
            state.HiZ[k] = device.CreateTexture(new TextureDesc(w, h, TextureFormat.R32F, TextureUsage.Storage, Name: HiZNames[k]));
            if (state.HiZ[k].IsNull)
            {
                FreeHiZ(state);
                return false;
            }
        }
        return true;
    }

    private static void FreeHiZ(TemporalState state)
    {
        for (var k = 0; k < SsrHiZLevels; k++)
        {
            GpuInterop.Destroy(state.HiZ[k]);
            state.HiZ[k] = default;
        }
        state.HiZWidth = state.HiZHeight = 0;
    }

    private static void FreeTemporal(TemporalState state)
    {
        GpuInterop.Destroy(state.HistoryA);
        GpuInterop.Destroy(state.HistoryB);
        GpuInterop.Destroy(state.SsrA);
        GpuInterop.Destroy(state.SsrB);
        GpuInterop.Destroy(state.RtRaw);
        GpuInterop.Destroy(state.AoA);
        GpuInterop.Destroy(state.AoB);
        state.HistoryA = state.HistoryB = state.SsrA = state.SsrB = state.RtRaw = state.AoA = state.AoB = default;
        FreeHiZ(state);
    }

    /// <summary>A camera's temporal state for tests: whether its history and reflections are valid, and its frame count.</summary>
    internal (bool History, bool Reflections, long Frame)? TemporalStateOf(int camera) =>
        _temporal.TryGetValue(camera, out var s) ? (s.HistoryValid, s.SsrValid, s.Frame) : null;

    /// <summary>A camera's occlusion history for tests: whether it is valid and the frame it was last written.</summary>
    internal (bool Valid, int Frame)? AoHistoryOf(int camera) => _temporal.TryGetValue(camera, out var s) ? (s.AoValid, s.AoFrame) : null;
}
