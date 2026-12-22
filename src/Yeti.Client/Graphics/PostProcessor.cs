using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// Runs a camera's <see cref="PostProcess"/> stack: owns the built-in pass shaders and a small pool of HDR buffers keyed
/// by size (reused across cameras and frames; buffers unused for a few seconds are freed).
/// </summary>
/// <remarks>
/// <para>M19 S8: every pass is a render pass on the GPU device, drawn with <see cref="Batch2D"/> (raylib's rlgl batch, so
/// the quads, matrices and blending are the ones raylib drew): the occlusion and blur passes, the bloom chain, the
/// composite and the user effects, each into a buffer or the camera's output named explicitly. Uploads never happen
/// inside them, no buffer is sampled while attached, and each sampled buffer was written earlier in the chain (or by the
/// camera). The scene buffer is two device textures (colour and a sampled depth, S11), like every other buffer.</para>
/// <para>M22 S3 (D-076): the order is ambient occlusion (GTAO or SSAO, then the bilateral blur), auto-exposure metering
/// and adaptation (two compute passes on devices with compute at the High tier and up, else five small fragment passes),
/// depth of field (two half-resolution passes), bloom, then the composite. 3D cameras with PBR lighting work in linear
/// light: the scene's display values are decoded where the stack reads them (bloom's first pass, the meter, the depth of
/// field and the composite), and the composite encodes after the tone-mapping curve.</para>
/// <para>M22 S4 (SDL3): temporal anti-aliasing and screen-space reflections run first (PostProcessor.Temporal.cs); the
/// passes after them read the anti-aliased image in place of the scene colour. M24 A6b: the occlusion runs before TAA,
/// which resolves the occluded scene, so its edges are anti-aliased too; without TAA the composite applies it.</para>
/// <para>M24 temporal upscaling: a TAA camera with a render scale below 1 draws into a smaller scene buffer set (the
/// camera's <c>render</c> buffers: scene colour and depth, motion vectors, surface, occlusion, reflections), and TAA
/// resolves into a second set at the output size (the <c>output</c> buffers: history, the anti-aliased scene, exposure,
/// depth of field, bloom, ping-pong), which the rest of the stack reads. Without upscaling both are the same set.</para>
/// </remarks>
internal sealed partial class PostProcessor(Shaders shaders, Textures textures, Time time, Batch2D batch, Lighting? lighting = null)
{
    private const int MaxMips = 6;
    private const int EvictAfterFrames = 300;

    /// <summary>The fragment meter's first level, in texels per side (then 16, 4 and 1).</summary>
    internal const int MeterSize = 64;

    /// <summary>The fragment meter's levels: 64, 16, 4, 1.</summary>
    internal const int MeterLevels = 4;

    /// <summary>The histogram meter's bins.</summary>
    internal const int HistogramBins = 256;

    /// <summary>The histogram kernel's group size per side.</summary>
    internal const int HistogramGroup = 16;

    /// <summary>The bokeh gather's spiral growth: the ring step in half-resolution pixels at radius 1 (Gustafsson's RAD_SCALE).</summary>
    internal const float DofSpacing = 0.5f;

    /// <summary>The exposure kernels, named after their files.</summary>
    internal static readonly string[] KernelFiles = ["exposure_histogram.comp", "exposure_adapt.comp"];

    /// <summary>A device colour buffer of the pool and its size.</summary>
    private struct Buffer
    {
        public GpuTexture Texture;
        public int Width, Height;

        public readonly bool Ok => !Texture.IsNull;

        public readonly TextureView View => new(Texture, Width, Height);

        public readonly RenderSurface Surface => RenderSurface.Target(Texture, default, Width, Height, Width, Height);
    }

    private sealed class Buffers
    {
        public int Width, Height, LastUsed;
        public GpuTexture SceneColor, SceneDepth; // colour + sampled depth
        public Buffer Ping, Pong;
        public readonly Buffer[] Mips = new Buffer[MaxMips];
        public int MipCount;

        // Ambient occlusion (M18; GTAO M22): the occlusion and the blur's other half, made on first use, at full or half size.
        public Buffer AoA, AoB;
        public bool AoHalf;

        // Depth of field (M22): the prepared half-resolution scene and the gathered bokeh, made on first use.
        public Buffer DofA, DofB;

        // M22 S4: the G-buffer-lite (motion vectors, surface) and the anti-aliased scene, made on first use.
        public GpuTexture Velocity, Surface;
        public Buffer TaaOut;
    }

    /// <summary>A camera's adapted exposure (M22): two 1x1 EV states, swapped every frame.</summary>
    private sealed class ExposureState
    {
        public GpuTexture A, B;
        public bool Flip, Histogram, Valid;
        public int LastUsed;

        public GpuTexture Previous => Flip ? B : A;

        public GpuTexture Next => Flip ? A : B;
    }

    /// <summary>A compute kernel and its uniform block.</summary>
    private sealed class Kernel(GpuShader shader, ShaderReflection reflection, GpuComputePipeline pipeline)
    {
        private readonly byte[] _block = new byte[Math.Max(16, reflection.BlockSize)];

        public GpuShader Shader { get; } = shader;
        public ShaderReflection Reflection { get; } = reflection;
        public GpuComputePipeline Pipeline { get; } = pipeline;

        public int Find(string name) => Reflection.Find(name);

        public UniformWriter Begin() => new(Shader, Reflection, _block);

        /// <summary>The uniform values as last written (M23 A6d: what the v2 twin's record copies).</summary>
        public ReadOnlySpan<byte> Block => _block;

        /// <summary>The kernel's v2 twin on the full tier (M23 A6d), or null.</summary>
        public KernelTwin? V2 { get; set; }
    }

    /// <summary>The ambient occlusion a camera asks for, from <see cref="AmbientOcclusion"/> or the deprecated <c>PostProcess.Ssao</c>.</summary>
    private struct AoParams
    {
        public AmbientOcclusionMethod Method;
        public float Radius, Intensity, Sharpness, FalloffStart, MaxScreenRadius, Bias;
        public bool Half, Blur;
        public int Slices, Steps, Samples, Frames;
    }

    private readonly List<Buffers> _pool = [];
    private readonly Dictionary<int, ExposureState> _exposure = [];
    private readonly List<int> _evict = [];
    private readonly Buffer[] _meter = new Buffer[MeterLevels];
    private Buffers? _current;
    private Buffers? _output; // M24: the output-size buffers while the camera upscales (TAAU), else null
    private int _frame;
    private bool _loaded, _failed;
    // The last buffer size the GPU refused; retried once the size changes (a resize, another camera's viewport).
    private int _failedWidth, _failedHeight;
    private GpuProgram _down = null!, _up = null!, _final = null!, _ssao = null!, _ssaoBlur = null!, _gtao = null!,
        _meterLum = null!, _meterReduce = null!, _meterAdapt = null!, _dofPrepare = null!, _dofBokeh = null!;
    private bool _ssaoOk, _gtaoOk, _meterOk, _dofOk;
    private Kernel? _histogramKernel, _adaptKernel;
    private GpuBuffer _histogram;
    private GpuSampler _linearClamp, _pointClamp;
    private GpuTexture _noise;
    private readonly Vector3[] _kernel = new Vector3[SsaoKernel.MaxSamples];
    private readonly (int Unit, GpuTexture Texture, GpuSampler Sampler)[] _extras = new (int, GpuTexture, GpuSampler)[Batch2D.MaxEngineTextures];
    private int _locAoEnabled, _locSsaoKernel, _locSsaoCount, _locSsaoProjection, _locSsaoInvProjection,
        _locSsaoViewRect, _locSsaoTexel, _locSsaoNoiseScale, _locSsaoRadius, _locSsaoBias, _locSsaoIntensity, _locSsaoFog, _locSsaoDepthStep,
        _locBlurDirection, _locBlurInvProjection, _locBlurViewRect, _locBlurSharpness, _locBlurDepthTexel;
    private int _unitBloom, _unitAo, _unitNoise, _unitBlurDepth, _unitExposure, _unitDof, _unitDepth, _unitDirt, _unitGtaoNoise;
    private RenderSurface _sceneSurface;
    private GpuTexture _sceneColor; // M22 S4: what the passes read as the scene: the scene buffer, or the anti-aliased image
    private int _locDownTexel, _locDownPrefilter, _locDownThreshold, _locDownKnee, _locDownDecode, _locUpTexel, _locUpRadius;
    private int _locBloomEnabled, _locBloomIntensity, _locExposure, _locToneMapper, _locGrading, _locContrast,
        _locSaturation, _locBrightness, _locTint, _locVignette, _locVignetteSmoothness, _locViewRect;

    /// <summary>Compute passes the exposure meter recorded in the last frame (tests).</summary>
    internal int ComputePasses { get; private set; }

    public void Load(ILogger log)
    {
        var vert = LitShader.ReadResource("post.vert");
        _down = Compile(vert, "bloom_down.frag", out var downOk, log);
        _up = Compile(vert, "bloom_up.frag", out var upOk, log);
        _final = Compile(vert, "post_final.frag", out var finalOk, log);
        if (!downOk || !upOk || !finalOk)
        {
            log.LogWarning("The built-in post-processing shaders failed to compile; PostProcess is ignored.");
            _failed = true;
        }
        _locDownTexel = _down.Find("texelSize");
        _locDownPrefilter = _down.Find("prefilter");
        _locDownThreshold = _down.Find("threshold");
        _locDownKnee = _down.Find("knee");
        _locDownDecode = _down.Find("decode");
        _locUpTexel = _up.Find("texelSize");
        _locUpRadius = _up.Find("radius");
        _locBloomEnabled = _final.Find("bloomEnabled");
        _locBloomIntensity = _final.Find("bloomIntensity");
        _locExposure = _final.Find("exposure");
        _locToneMapper = _final.Find("toneMapper");
        _locGrading = _final.Find("grading");
        _locContrast = _final.Find("contrast");
        _locSaturation = _final.Find("saturation");
        _locBrightness = _final.Find("brightness");
        _locTint = _final.Find("tint");
        _locVignette = _final.Find("vignette");
        _locVignetteSmoothness = _final.Find("vignetteSmoothness");
        _locViewRect = _final.Find("viewRect");
        _locAoEnabled = _final.Find("aoEnabled");
        _unitBloom = _final.FindTexture("bloomTex");
        _unitAo = _final.FindTexture("aoTex");
        _unitExposure = _final.FindTexture("exposureTex");
        _unitDof = _final.FindTexture("dofTex");
        _unitDepth = _final.FindTexture("depthTex");
        _unitDirt = _final.FindTexture("dirtTex");
        var device = GpuInterop.Device;
        _linearClamp = device.GetSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp));
        _pointClamp = device.GetSampler(new SamplerDesc(Filter.Nearest, Filter.Nearest, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp));
        LoadSsao(vert, log);
        _gtao = Compile(vert, "gtao.frag", out _gtaoOk, log);
        _unitGtaoNoise = _gtao.FindTexture("noiseTex");
        if (!_gtaoOk) log.LogWarning("The built-in GTAO shader failed to compile; AmbientOcclusion with GTAO is ignored.");
        _meterLum = Compile(vert, "exposure_lum.frag", out var lumOk, log);
        _meterReduce = Compile(vert, "exposure_reduce.frag", out var reduceOk, log);
        _meterAdapt = Compile(vert, "exposure_adapt.frag", out var adaptOk, log);
        _meterOk = lumOk && reduceOk && adaptOk;
        if (!_meterOk) log.LogWarning("The built-in auto-exposure shaders failed to compile; AutoExposure is ignored.");
        _dofPrepare = Compile(vert, "dof_prepare.frag", out var prepareOk, log);
        _dofBokeh = Compile(vert, "dof_bokeh.frag", out var bokehOk, log);
        _dofOk = prepareOk && bokehOk;
        if (!_dofOk) log.LogWarning("The built-in depth-of-field shaders failed to compile; DepthOfField is ignored.");
        LoadHistogram(device, log);
        LoadTemporal(device, log); // M22 S4
        if (Motion != null) Motion.Supported = _taaOk || _ssrKernel != null; // GPU skinning keeps last frame's bones only then
        _loaded = true;
    }

    /// <summary>
    /// A built-in screen shader over <paramref name="vert"/> (post.vert); a fallback (and <paramref name="ok"/> false) if it
    /// fails. M23 A6d: on the native device's full tier it also gets its v2 twin (<see cref="BatchInterface2"/>), which
    /// <see cref="Batch2D"/> draws instead.
    /// </summary>
    private static GpuProgram Compile(string vert, string fragment, out bool ok, ILogger log)
    {
        var program = GpuProgram.Compile(vert, LitShader.ReadResource(fragment), "", fragment, out _);
        ok = program != null;
        if (program != null) BatchInterface2.AttachTwin(program, BatchInterface2.PostVertex, fragment, fragment + " (v2)", log);
        return program ?? GpuProgram.Fallback(fragment);
    }

    /// <summary>The histogram meter's kernels and bins, on devices with compute and storage buffers (D-076 D1).</summary>
    private void LoadHistogram(IGpuDevice device, ILogger log)
    {
        if (!device.Caps.Compute || !device.Caps.StorageBuffers) return;
        var kernels = new Kernel[KernelFiles.Length];
        for (var i = 0; i < KernelFiles.Length; i++)
        {
            var result = device.CreateComputeShader(new ComputeShaderDesc(PrepareKernel(KernelFiles[i], device.Conventions), KernelFiles[i]));
            if (!result.Ok)
            {
                foreach (var k in kernels)
                    if (k != null) device.Destroy(k.Shader);
                log.LogWarning("The auto-exposure kernel {Kernel} failed to compile; auto-exposure meters with fragment passes. {Log}", KernelFiles[i], result.Log);
                return;
            }
            kernels[i] = new Kernel(result.Shader, result.Reflection!, device.GetComputePipeline(new ComputePipelineDesc(result.Shader)));
        }
        (_histogramKernel, _adaptKernel) = (kernels[0], kernels[1]);
        // M23 A6d: on the native device's full tier both kernels dispatch through their v2 twins (KernelTwin).
        for (var i = 0; i < kernels.Length; i++) kernels[i].V2 = KernelTwin.Create(device, KernelFiles[i], kernels[i].Reflection, log);
        // The bins start at zero (a load-time upload); the adaptation pass clears them after reading every frame.
        _histogram = device.CreateBuffer(new BufferDesc(HistogramBins * sizeof(uint), BufferUsage.Storage, Name: "exposure histogram"),
            new byte[HistogramBins * sizeof(uint)]);
    }

    /// <summary>An exposure kernel's source as the device compiles it.</summary>
    internal static string PrepareKernel(string file, in GpuConventions conventions) =>
        ShaderPreprocessor.PrepareCompute(LitShader.ReadResource(file), "", GpuProgram.EngineInclude, conventions);

    private void LoadSsao(string vert, ILogger log)
    {
        _ssao = Compile(vert, "ssao.frag", out var ssaoOk, log);
        _ssaoBlur = Compile(vert, "ssao_blur.frag", out var blurOk, log);
        _ssaoOk = ssaoOk && blurOk;
        if (!_ssaoOk)
        {
            log.LogWarning("The built-in SSAO shaders failed to compile; Ssao is ignored.");
            return;
        }
        _locSsaoKernel = _ssao.Find("kernel");
        _locSsaoCount = _ssao.Find("sampleCount");
        _locSsaoProjection = _ssao.Find("projection");
        _locSsaoInvProjection = _ssao.Find("invProjection");
        _locSsaoViewRect = _ssao.Find("viewRect");
        _locSsaoTexel = _ssao.Find("depthTexel");
        _locSsaoNoiseScale = _ssao.Find("noiseScale");
        _locSsaoRadius = _ssao.Find("radius");
        _locSsaoBias = _ssao.Find("bias");
        _locSsaoIntensity = _ssao.Find("intensity");
        _locSsaoFog = _ssao.Find("fog");
        _locSsaoDepthStep = _ssao.Find("depthStep");
        _locBlurDirection = _ssaoBlur.Find("direction");
        _locBlurInvProjection = _ssaoBlur.Find("invProjection");
        _locBlurViewRect = _ssaoBlur.Find("viewRect");
        _locBlurSharpness = _ssaoBlur.Find("sharpness");
        _locBlurDepthTexel = _ssaoBlur.Find("depthTexel");
        _unitNoise = _ssao.FindTexture("noiseTex");
        _unitBlurDepth = _ssaoBlur.FindTexture("depthTex");

        SsaoKernel.Generate(_kernel, SsaoKernel.Seed);
        var kernel = _ssao.Begin();
        kernel.SetArray(_locSsaoKernel, _kernel);
        _ssao.Push(kernel);
        Span<Vector2> rotations = stackalloc Vector2[SsaoKernel.NoiseSize * SsaoKernel.NoiseSize];
        SsaoKernel.Noise(rotations, SsaoKernel.Seed + 1);
        Span<byte> pixels = stackalloc byte[rotations.Length * 4];
        for (var i = 0; i < rotations.Length; i++)
        {
            pixels[i * 4] = (byte)Math.Clamp((rotations[i].X * 0.5f + 0.5f) * 255f + 0.5f, 0f, 255f);
            pixels[i * 4 + 1] = (byte)Math.Clamp((rotations[i].Y * 0.5f + 0.5f) * 255f + 0.5f, 0f, 255f);
            pixels[i * 4 + 3] = 255;
        }
        // Point-sampled and repeating, on the device (GTAO turns its slices by it too).
        _noise = GpuInterop.CreateTexture(SsaoKernel.NoiseSize, SsaoKernel.NoiseSize, TextureFormat.Rgba8, pixels,
            new SamplerDesc(Filter.Nearest, Filter.Nearest), name: "ssao noise");
    }

    public void Unload()
    {
        foreach (var b in _pool) Free(b);
        _pool.Clear();
        foreach (var e in _exposure.Values) FreeExposure(e);
        _exposure.Clear();
        FreeMeter();
        if (!_loaded) return;
        _down.Release();
        _up.Release();
        _final.Release();
        _ssao.Release();
        _ssaoBlur.Release();
        _gtao.Release();
        _meterLum.Release();
        _meterReduce.Release();
        _meterAdapt.Release();
        _dofPrepare.Release();
        _dofBokeh.Release();
        UnloadTemporal(); // M22 S4
        if (GpuInterop.HasDevice)
        {
            var device = GpuInterop.Device;
            if (_histogramKernel != null) device.Destroy(_histogramKernel.Shader);
            if (_adaptKernel != null) device.Destroy(_adaptKernel.Shader);
            _histogramKernel?.V2?.Release(device);
            _adaptKernel?.V2?.Release(device);
            if (!_histogram.IsNull) device.Destroy(_histogram);
        }
        _histogramKernel = _adaptKernel = null;
        _histogram = default;
        if (_ssaoOk)
        {
            GpuInterop.Destroy(_noise);
            _noise = default;
            _ssaoOk = false;
        }
        _loaded = false;
    }

    /// <summary>Whether the post-processing buffers can be used at all (the built-in shaders compiled).</summary>
    public bool Available => _loaded && !_failed;

    /// <summary>Whether the component asks for any pass (occlusion and depth of field count for 3D cameras only); false costs the camera nothing.</summary>
    public bool IsActive(in PostProcess p, bool is3D)
    {
        if (_failed || !_loaded || !p.Enabled) return false;
        if (is3D && (ResolveAo(p, out _) || DofActive(p.DepthOfField) || TaaActive(p) || SsrActive(p))) return true;
        if (BloomActive(p.Bloom) || ExposureActive(p.AutoExposure)) return true;
        if (p.ToneMapping.Mode != ToneMapper.None || (p.ToneMapping.Exposure > 0 && p.ToneMapping.Exposure != 1f)) return true;
        if (p.ColorGrading.Enabled) return true;
        return CountEffects(p.Effects) > 0;
    }

    private int CountEffects(PostEffect[]? effects)
    {
        if (effects == null) return 0;
        var n = 0;
        foreach (ref readonly var e in effects.AsSpan())
            if (e.Enabled && shaders.TryGetProgram(e.Shader.Id, out _)) n++;
        return n;
    }

    /// <summary>Once per frame: frees buffers and exposure states no camera used for a while.</summary>
    public void BeginFrame()
    {
        _frame++;
        GpuInterop.TemporalMipBias = 0f; // the TAA cameras of this frame ask for theirs (PrepareTemporal)
        ComputePasses = 0;
        for (var i = _pool.Count - 1; i >= 0; i--)
        {
            if (_frame - _pool[i].LastUsed <= EvictAfterFrames) continue;
            Free(_pool[i]);
            _pool.RemoveAt(i);
        }
        _evict.Clear();
        foreach (var (key, state) in _exposure)
            if (_frame - state.LastUsed > EvictAfterFrames) _evict.Add(key);
        foreach (var key in _evict)
        {
            FreeExposure(_exposure[key]);
            _exposure.Remove(key);
        }
        EvictTemporal(); // M22 S4
    }

    /// <summary>
    /// Starts rendering a camera into the HDR scene buffer for <paramref name="output"/>: returns the buffer's surface,
    /// whose first pass clears it to <paramref name="background"/> (and its depth to 1). False if the buffer can't be
    /// made (the camera then draws straight to its output).
    /// </summary>
    public bool Begin(in RenderSurface output, Color background, out RenderSurface scene) => Begin(output, background, 1f, out scene);

    /// <summary>
    /// <see cref="Begin(in RenderSurface, Color, out RenderSurface)"/> at <paramref name="renderScale"/> (M24 temporal
    /// upscaling): below 1 the scene buffer is that fraction of the output's size (<see cref="TemporalMath.RenderSize"/>),
    /// addressed in the output's logical size (each axis with its own scale, <see cref="RenderSurface.Scaled"/>), and an
    /// output-size buffer set is taken for TAA and the passes after it.
    /// Falls back to the output size if the output set can't be made.
    /// </summary>
    private bool Begin(in RenderSurface output, Color background, float renderScale, out RenderSurface scene)
    {
        scene = default;
        _output = null;
        var (width, height) = TemporalMath.RenderSize(output.PixelWidth, output.PixelHeight, renderScale);
        Buffers? buffers = null;
        if (width != output.PixelWidth || height != output.PixelHeight)
        {
            buffers = Acquire(width, height);
            _output = buffers != null ? Acquire(output.PixelWidth, output.PixelHeight, depth: false) : null;
            if (_output == null) buffers = null;
        }
        buffers ??= Acquire(output.PixelWidth, output.PixelHeight);
        if (buffers == null) return false;
        _current = buffers;
        _temporalNow = null;
        scene = _output != null
            ? RenderSurface.Scaled(buffers.SceneColor, buffers.SceneDepth, buffers.Width, buffers.Height, output.Width, output.Height).WithClear(background)
            : RenderSurface.Target(buffers.SceneColor, buffers.SceneDepth, buffers.Width, buffers.Height, output.Width, output.Height).WithClear(background);
        _sceneSurface = scene;
        return true;
    }

    /// <summary>
    /// The render scale a camera with <paramref name="p"/> draws at this frame (M24): its TAA's
    /// <see cref="TemporalAntiAliasing.RenderScale"/> or the quality's, when TAA runs for it (a 3D camera prepared by
    /// <see cref="PrepareTemporal"/>); otherwise 1.
    /// </summary>
    internal float RenderScaleOf(in PostProcess p, in CameraView view)
    {
        if (!view.Is3D || !TaaActive(p)) return 1f;
        var key = view.Entity.IsAlive ? view.Entity.Id : -1;
        if (!_temporal.TryGetValue(key, out var state) || state.Prepared != _frame || !state.Taa) return 1f;
        return TemporalMath.RenderScale(p.TemporalAntiAliasing.RenderScale, QualityRenderScale);
    }

    /// <summary>
    /// <see cref="Begin(in RenderSurface, Color, out RenderSurface)"/> for a camera with its settings (M22 S4): when the
    /// camera runs temporal anti-aliasing or screen-space reflections, also prepares its G-buffer-lite and temporal state,
    /// jitters <paramref name="view"/>'s projection for this frame (TAA), and returns what the camera's lit pass needs
    /// in <paramref name="temporal"/> (default otherwise).
    /// </summary>
    public bool Begin(in RenderSurface output, Color background, in PostProcess p, ref CameraView view, out RenderSurface scene, out TemporalFrame temporal)
    {
        temporal = default;
        if (!Begin(output, background, RenderScaleOf(p, view), out scene)) return false;
        if (view.Is3D) BeginTemporal(p, ref view, out temporal);
        return true;
    }

    /// <summary>
    /// Ends <see cref="Begin(in RenderSurface, Color, out RenderSurface)"/>: runs the passes on the device and writes the camera's viewport into
    /// <paramref name="output"/> (the window, or the camera's target; cleared first when it carries a
    /// <see cref="RenderSurface.Clear"/>).
    /// </summary>
    public void End(in PostProcess p, in RenderSurface output, in CameraView view)
    {
        var b = _current!;
        var o = _output ?? b;
        _current = _output = null;
        if (!GpuInterop.HasDevice || GpuInterop.Commands(GpuInterop.Device) is not { } cmd) return; // no frame: nothing was drawn
        try
        {
            Run(cmd, p, b, o, output, view);
        }
        finally
        {
            batch.End();
        }
    }

    /// <summary>
    /// Whether the stack works in linear light for this camera (M22 S3): 3D cameras with <see cref="LightingModel.Pbr"/>
    /// lighting, whose lit shader encodes linear light for the display. Classic lighting and 2D keep display values.
    /// </summary>
    private bool Linear(in CameraView view) => view.Is3D && (lighting?.Model ?? LightingModel.Pbr) == LightingModel.Pbr;

    /// <summary>
    /// The camera's post stack. <paramref name="b"/> holds the scene as drawn (render size) and <paramref name="o"/> the
    /// buffers at the output size, the same set unless the camera upscales (M24): the passes that read the scene's depth,
    /// motion or surface (TAA's input, occlusion, reflections) work on <paramref name="b"/>, and TAA's output and every
    /// pass after it on <paramref name="o"/>.
    /// </summary>
    private void Run(ICommandList cmd, in PostProcess p, Buffers b, Buffers o, in RenderSurface output, in CameraView view)
    {
        // The viewport inside the scene buffer, in pixels and in uv; and inside the output-size buffers.
        float s = _sceneSurface.Scale, sy = _sceneSurface.ScaleY;
        var src = new Rect(view.ViewportX * s, view.ViewportY * sy, view.ViewportWidth * s, view.ViewportHeight * sy);
        var viewRect = new Vector4(src.X / b.Width, src.Y / b.Height, src.Width / b.Width, src.Height / b.Height);
        var so = output.Scale;
        var srcOut = ReferenceEquals(o, b) ? src : new Rect(view.ViewportX * so, view.ViewportY * so, view.ViewportWidth * so, view.ViewportHeight * so);
        var viewRectOut = new Vector4(srcOut.X / o.Width, srcOut.Y / o.Height, srcOut.Width / o.Width, srcOut.Height / o.Height);
        var dest = new Rect(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight);
        var linear = Linear(view);
        var projection = _sceneSurface.Projection(view.Projection); // as drawn: Y flipped
        Matrix4x4.Invert(projection, out var inverse);
        _sceneColor = b.SceneColor;
        var temporal = _temporalNow; // the camera's motion vectors and history this frame, or null (RunTemporal ends it)
        var ao = view.Is3D && ResolveAo(p, out var aoParams) ? RunAo(cmd, aoParams, b, inverse, projection, viewRect, view, src, temporal) : default;
        // M24 A6b: TAA resolves the occluded scene. The occlusion comes from this frame's jittered depth, often at half size:
        // multiplied into the resolved image it would put the frame's stair-steps back on every silhouette it darkens.
        var occluded = temporal is { Taa: true } && !ao.IsNull;
        if (temporal != null) RunTemporal(cmd, p, b, o, view, src, viewRect, srcOut, viewRectOut, projection, inverse, linear, occluded ? ao : default); // M22 S4: may replace _sceneColor
        if (occluded) ao = default; // in the image already
        if (_sceneColor == b.SceneColor && !ReferenceEquals(o, b))
        {
            // M24: TAA didn't resolve into the output size after all: the stack runs at the render size, and the
            // composite stretches it onto the output (a bilinear upscale).
            (o, srcOut, viewRectOut) = (b, src, viewRect);
        }
        var scene = new TextureView(_sceneColor, o.Width, o.Height);

        // The exposure meters the scene without the occlusion, on every path.
        var exposure = !ExposureActive(p.AutoExposure) ? default
            : occluded ? RunExposure(cmd, p.AutoExposure, new TextureView(b.SceneColor, b.Width, b.Height), view, src, viewRect, linear)
            : RunExposure(cmd, p.AutoExposure, scene, view, srcOut, viewRectOut, linear);
        var dofLens = Vector4.Zero;
        var dof = view.Is3D && DofActive(p.DepthOfField) && !b.SceneDepth.IsNull
            ? RunDof(cmd, p.DepthOfField, b, o, view, srcOut, viewRect, inverse, linear, out dofLens) : default;
        var bloom = BloomActive(p.Bloom) && o.MipCount > 0;
        if (bloom) RunBloom(cmd, p.Bloom, o, linear);
        var bloomTexture = bloom ? o.Mips[0].Texture : default;
        var dirt = bloom && p.Bloom.LensDirt.IsValid && textures != null ? textures.View(p.Bloom.LensDirt.Id).Handle : default;

        var effects = CountEffects(p.Effects);
        // Composite pass: into the output, or into Ping when user effects follow.
        SetFinalUniforms(p, b, bloomTexture.IsNull ? 0 : o.MipCount, !ao.IsNull, !exposure.IsNull, !dirt.IsNull, linear, !dof.IsNull, dofLens, inverse, viewRect);
        var extras = FinalExtras(bloomTexture, ao, exposure, dof, dof.IsNull ? default : b.SceneDepth, dirt);
        if (effects == 0)
        {
            Draw(cmd, _final, scene, srcOut, output, dest, Batch2D.Blend.Alpha, clear: true, default, extras, CompositePass);
            return;
        }
        Draw(cmd, _final, scene, Whole(scene), o.Ping.Surface, Whole(o.Ping.View), Batch2D.Blend.None, clear: false, default, extras, CompositePass);

        // User effects, ping-ponging; the last one writes the output.
        var source = o.Ping;
        var spare = o.Pong;
        var done = 0;
        foreach (ref readonly var e in p.Effects.AsSpan())
        {
            if (!e.Enabled || !shaders.TryGetProgram(e.Shader.Id, out var program)) continue;
            done++;
            Apply(program, e.Uniforms, new Vector2(o.Width, o.Height), (float)time.Elapsed);
            if (done == effects)
            {
                Draw(cmd, program, source.View, Whole(source.View), output, dest, Batch2D.Blend.Alpha, clear: true, e.Uniforms, [], EffectPass);
                break;
            }
            Draw(cmd, program, source.View, Whole(source.View), spare.Surface, Whole(spare.View), Batch2D.Blend.None, clear: false, e.Uniforms, [], EffectPass);
            (source, spare) = (spare, source);
        }
    }

    /// <summary>The composite's engine textures (null ones are skipped), each with an explicit sampler.</summary>
    private ReadOnlySpan<(int Unit, GpuTexture Texture, GpuSampler Sampler)> FinalExtras(GpuTexture bloom, GpuTexture ao, GpuTexture exposure,
        GpuTexture dof, GpuTexture depth, GpuTexture dirt)
    {
        var n = 0;
        Add(_unitBloom, bloom, _linearClamp);
        Add(_unitAo, ao, _linearClamp);
        Add(_unitExposure, exposure, _pointClamp);
        Add(_unitDof, dof, _linearClamp);
        Add(_unitDepth, depth, _pointClamp);
        Add(_unitDirt, dirt, _linearClamp);
        return _extras.AsSpan(0, n);

        void Add(int unit, GpuTexture texture, GpuSampler sampler)
        {
            if (unit >= 0 && !texture.IsNull) _extras[n++] = (unit, texture, sampler);
        }
    }

    private static Rect Whole(in TextureView t) => new(0, 0, t.Width, t.Height);

    /// <summary>Pushes an effect's uniforms plus <c>resolution</c> and <c>time</c> to its program (its textures bind at the draw).</summary>
    private static void Apply(GpuProgram program, in MaterialUniforms uniforms, Vector2 resolution, float seconds)
    {
        var w = program.Begin();
        w.Set(program.Find("resolution", UniformType.Vec2), resolution);
        w.Set(program.Find("time", UniformType.Float), seconds);
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
        {
            var u = uniforms[i];
            if (string.IsNullOrEmpty(u.Name) || u.Kind is MaterialUniformKind.None or MaterialUniformKind.Texture) continue;
            GpuProgram.SetValue(ref w, program.Reflection, program.Find(u.Name), u.Kind, u.Value);
        }
        program.Stage(w);
    }

    /// <summary>
    /// One full-screen pass: a device render pass on <paramref name="target"/> (clearing it first when
    /// <paramref name="clear"/> and the surface carries a clear), in which the batch draws the <paramref name="sourceRect"/>
    /// pixels of <paramref name="source"/> into <paramref name="dest"/> with <paramref name="program"/> and
    /// <paramref name="blend"/>, plus engine textures (each with its sampler) and an effect's texture uniforms. A
    /// <paramref name="name"/> names the pass in the render graph (its GPU time, <c>YETI_DEBUG_GPU_PASSES</c>).
    /// </summary>
    private void Draw(ICommandList cmd, GpuProgram program, in TextureView source, Rect sourceRect, in RenderSurface target, Rect dest,
        in BlendState blend, bool clear, in MaterialUniforms uniforms, ReadOnlySpan<(int Unit, GpuTexture Texture, GpuSampler Sampler)> extras,
        string? name = null)
    {
        var section = Batch2D.ForSurface(clear ? target : target.WithClear(null)) with { ExternalPass = true };
        cmd.BeginRenderPass(name == null ? section.Pass : section.Pass with { Name = name });
        batch.Begin(section);
        batch.SetShader(program);
        batch.SetBlend(blend);
        foreach (var (unit, texture, sampler) in extras)
            if (unit >= 0) batch.SetExtraTexture(unit, texture, sampler);
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
        {
            var u = uniforms[i];
            if (string.IsNullOrEmpty(u.Name) || u.Kind != MaterialUniformKind.Texture) continue;
            var unit = program.FindTexture(u.Name);
            if (unit >= 0) batch.SetExtraTexture(unit, textures.View(u.Texture.Id).Handle);
        }
        Shapes2D.TexturePro(batch, source, sourceRect, dest, Vector2.Zero, 0f, Color.White);
        batch.End();
        cmd.EndRenderPass();
    }

    /// <summary>A pass with one engine texture (the common case).</summary>
    private void Draw(ICommandList cmd, GpuProgram program, in TextureView source, in Buffer target, int unit = -1, GpuTexture extra = default,
        GpuSampler sampler = default, string? name = null) =>
        Draw(cmd, program, source, Whole(source), target.Surface, Whole(target.View), Batch2D.Blend.None, clear: false, default,
            unit >= 0 && !extra.IsNull ? [(unit, extra, sampler.IsNull ? _pointClamp : sampler)] : [], name);

    private void SetFinalUniforms(in PostProcess p, Buffers b, int bloomMips, bool ao, bool autoExposure, bool dirt, bool linear, bool dof,
        Vector4 dofLens, in Matrix4x4 inverse, Vector4 viewRect)
    {
        ref readonly var g = ref p.ColorGrading;
        var manual = p.ToneMapping.Exposure > 0 && float.IsFinite(p.ToneMapping.Exposure) ? p.ToneMapping.Exposure : 1f;
        if (autoExposure)
        {
            // The shader multiplies by 2^-EV: 0.18 / L(EV) · 2^compensation = 0.18 · 8 · 2^(compensation - EV).
            var compensation = float.IsFinite(p.AutoExposure.Compensation) ? Math.Clamp(p.AutoExposure.Compensation, -16f, 16f) : 0f;
            manual *= ExposureMath.MiddleGrey * (100f / ExposureMath.MeterConstant) * MathF.Pow(2f, compensation);
        }
        var w = _final.Begin();
        w.Set(_locBloomEnabled, bloomMips > 0 ? 1 : 0);
        w.Set(_locBloomIntensity, p.Bloom.Intensity);
        w.Set(_final.Find("bloomMix"), p.Bloom.EnergyConserving ? 1 : 0);
        w.Set(_final.Find("bloomScale"), p.Bloom.EnergyConserving && bloomMips > 0 ? 1f / bloomMips : 1f);
        w.Set(_final.Find("dirtEnabled"), dirt ? 1 : 0);
        w.Set(_final.Find("dirtIntensity"), float.IsFinite(p.Bloom.LensDirtIntensity) ? MathF.Max(0f, p.Bloom.LensDirtIntensity) : 1f);
        w.Set(_locExposure, manual);
        w.Set(_final.Find("autoExposure"), autoExposure ? 1 : 0);
        w.Set(_final.Find("decode"), linear ? 1 : 0);
        w.Set(_locToneMapper, (int)p.ToneMapping.Mode);
        w.Set(_locGrading, g.Enabled ? 1 : 0);
        w.Set(_locContrast, g.Contrast);
        w.Set(_locSaturation, g.Saturation);
        w.Set(_locBrightness, g.Brightness);
        w.Set(_locTint, new Vector3(g.Tint.R, g.Tint.G, g.Tint.B) / 255f);
        w.Set(_locVignette, Math.Clamp(g.Vignette, 0f, 1f));
        w.Set(_locVignetteSmoothness, Math.Clamp(g.VignetteSmoothness, 0f, 1f));
        w.Set(_locViewRect, viewRect);
        w.Set(_locAoEnabled, ao ? 1 : 0);
        w.Set(_final.Find("dofEnabled"), dof ? 1 : 0);
        if (dof)
        {
            w.Set(_final.Find("dofLens"), dofLens);
            w.Set(_final.Find("invProjection"), Matrix4x4.Transpose(inverse));
            w.Set(_final.Find("depthTexel"), new Vector2(1f / b.Width, 1f / b.Height));
        }
        _final.Stage(w);
    }

    /// <summary>
    /// One step of 24-bit depth in the 0..1 range: the finest depth difference the occlusion passes rely on. 32-bit float
    /// depth (SDL3 on GPUs without D24) has the same step near the far end, so both backends fade the occlusion alike.
    /// </summary>
    internal const float DepthStep = 1f / ((1 << 24) - 1);

    private bool BloomActive(in Bloom bloom) => bloom.Enabled && bloom.Intensity > 0 && (Quality?.Bloom ?? true);

    private bool ExposureActive(in AutoExposure e) => _meterOk && e.Enabled;

    private bool DofActive(in DepthOfField d) =>
        _dofOk && d.Enabled && d.Aperture > 0 && d.MaxBlur > 0 && float.IsFinite(d.Aperture) && (Quality?.DepthOfField ?? true);

    /// <summary>The quality caps (M21): occlusion, bloom, the exposure histogram and depth of field run only where they allow.</summary>
    internal RenderQuality? Quality { get; set; }

    /// <summary>The frame's ray-traced effects (M23b B2): occlusion and reflections in place of GTAO/SSAO and SSR; null for none.</summary>
    internal RayTracedFrame? RayTraced { get; set; }

    /// <summary>What a ray-traced reflection's hit is lit by (M23b B2; the renderer's lights); null: no directional light, a grey ambient.</summary>
    internal Func<RayTracedFrame.HitLighting>? HitLighting { get; set; }

    /// <summary>
    /// The occlusion a camera asks for: <see cref="PostProcess.AmbientOcclusion"/> when it is on (GTAO or SSAO), else the
    /// deprecated <c>PostProcess.Ssao</c>; false when neither runs (off, capped by the tier, or its shader failed).
    /// </summary>
    private bool ResolveAo(in PostProcess p, out AoParams ao)
    {
        ao = default;
        if (p.AmbientOcclusion.Enabled)
        {
            ref readonly var a = ref p.AmbientOcclusion;
            var gtao = a.Method != AmbientOcclusionMethod.Ssao;
            if (gtao ? !_gtaoOk || !_ssaoOk || !(Quality?.Gtao ?? true) : !_ssaoOk || !(Quality?.Ssao ?? true)) return false;
            if (!(a.Intensity > 0) || !(a.Radius > 0)) return false;
            ao = new AoParams
            {
                Method = gtao ? AmbientOcclusionMethod.Gtao : AmbientOcclusionMethod.Ssao,
                Radius = a.Radius, Intensity = a.Intensity, Half = a.HalfResolution, Blur = a.Blur, Sharpness = a.BlurSharpness,
                Slices = a.Slices, Steps = a.Steps, FalloffStart = a.FalloffStart, MaxScreenRadius = a.MaxScreenRadius,
                Samples = a.Samples, Bias = a.Bias, Frames = a.TemporalFrames,
            };
            return true;
        }
#pragma warning disable CS0618 // the deprecated Ssao field still runs for existing scenes and code
        ref readonly var s = ref p.Ssao;
#pragma warning restore CS0618
        if (!_ssaoOk || !s.Enabled || !(s.Intensity > 0) || !(s.Radius > 0) || !(Quality?.Ssao ?? true)) return false;
        ao = new AoParams
        {
            Method = AmbientOcclusionMethod.Ssao, Radius = s.Radius, Intensity = s.Intensity, Half = s.HalfResolution, Blur = s.Blur,
            Sharpness = s.BlurSharpness, Samples = s.Samples, Bias = s.Bias,
        };
        return true;
    }

    /// <summary>
    /// Ambient occlusion for the camera drawn into <paramref name="b"/>: GTAO or SSAO from the scene depth (full or half
    /// size), then the bilateral blur both ways, then, when the camera has motion vectors (<paramref name="temporal"/>),
    /// the temporal accumulation with its history (<see cref="AccumulateAo"/>). Returns the occlusion texture, or none if
    /// the buffers can't be made.
    /// </summary>
    private GpuTexture RunAo(ICommandList cmd, in AoParams ao, Buffers b, in Matrix4x4 inverse, in Matrix4x4 projection, Vector4 viewRect, in CameraView view, Rect src,
        TemporalState? temporal)
    {
        // M23b B2: ray-traced occlusion in place of GTAO and SSAO, at its own resolution, then the same blur.
        var traced = RayTraced is { Occlusion: true } rt;
        var half = traced ? !RayTracedEffectPolicy.FullResolution(RayTraced!.Settings.AmbientOcclusion.Resolution, Quality?.RayTracingFullResolution ?? false) : ao.Half;
        if (b.SceneDepth.IsNull || !EnsureAo(b, half)) return default;
        var depth = new TextureView(b.SceneDepth, b.Width, b.Height);
        var radius = Math.Clamp(ao.Radius, 0.01f, 100f);
        var intensity = Math.Clamp(ao.Intensity, 0f, 4f);
        int aoWidth = b.AoA.Width, aoHeight = b.AoA.Height;
        var texel = new Vector2(1f / b.Width, 1f / b.Height);
        if (traced)
        {
            var source = new RectI((int)src.X, (int)src.Y, Math.Max(1, (int)src.Width), Math.Max(1, (int)src.Height));
            var occlusion = RayTraced!.TraceOcclusion(cmd, view.Entity.IsAlive ? view.Entity.Id : -1, view, view.View * projection, b.SceneDepth, source,
                aoWidth, aoHeight, half ? 2 : 1, radius, intensity, lighting?.Fog is { } fogs ? new Vector2(fogs.Start, fogs.End) : Vector2.Zero);
            if (!occlusion.IsNull) return BlurAo(cmd, ao, b, new TextureView(occlusion, aoWidth, aoHeight), inverse, viewRect, texel, aoWidth, aoHeight);
        }
        var noiseScale = new Vector2(aoWidth / (float)SsaoKernel.NoiseSize, aoHeight / (float)SsaoKernel.NoiseSize);
        var fog = lighting?.Fog is { } f ? new Vector3(1f, f.Start, f.End) : Vector3.Zero;

        if (ao.Method == AmbientOcclusionMethod.Gtao)
        {
            var g = _gtao;
            var w = g.Begin();
            w.Set(g.Find("projection"), Matrix4x4.Transpose(projection));
            w.Set(g.Find("invProjection"), Matrix4x4.Transpose(inverse));
            w.Set(g.Find("viewRect"), viewRect);
            w.Set(g.Find("depthTexel"), texel);
            w.Set(g.Find("noiseScale"), noiseScale);
            w.Set(g.Find("radius"), radius);
            w.Set(g.Find("intensity"), intensity);
            w.Set(g.Find("fog"), fog);
            w.Set(g.Find("depthStep"), DepthStep);
            w.Set(g.Find("slices"), Math.Clamp(ao.Slices, 1, 4));
            w.Set(g.Find("steps"), Math.Clamp(ao.Steps, 1, 16));
            w.Set(g.Find("falloffStart"), float.IsFinite(ao.FalloffStart) ? Math.Clamp(ao.FalloffStart, 0f, 0.99f) : 0.4f);
            w.Set(g.Find("maxScreenRadius"), float.IsFinite(ao.MaxScreenRadius) ? Math.Clamp(ao.MaxScreenRadius, 0.001f, 1f) : 0.1f);
            g.Stage(w);
            Draw(cmd, g, depth, b.AoA, _unitGtaoNoise, _noise, _pointClamp, AoPass); // the depth is the source (texture0)
        }
        else
        {
            var count = Math.Clamp(ao.Samples, 4, SsaoKernel.MaxSamples);
            var bias = float.IsFinite(ao.Bias) ? MathF.Max(0f, ao.Bias) : 0.025f;
            var w = _ssao.Begin();
            w.Set(_locSsaoProjection, Matrix4x4.Transpose(projection));
            w.Set(_locSsaoInvProjection, Matrix4x4.Transpose(inverse));
            w.Set(_locSsaoCount, count);
            w.Set(_locSsaoViewRect, viewRect);
            w.Set(_locSsaoTexel, texel);
            w.Set(_locSsaoNoiseScale, noiseScale);
            w.Set(_locSsaoRadius, radius);
            w.Set(_locSsaoBias, bias);
            w.Set(_locSsaoIntensity, intensity);
            w.Set(_locSsaoFog, fog);
            w.Set(_locSsaoDepthStep, DepthStep);
            _ssao.Stage(w);
            Draw(cmd, _ssao, depth, b.AoA, _unitNoise, _noise, _pointClamp, AoPass); // the depth is the source (texture0)
        }
        var blurred = BlurAo(cmd, ao, b, b.AoA.View, inverse, viewRect, texel, aoWidth, aoHeight);
        return temporal != null ? AccumulateAo(cmd, ao, b, temporal, blurred, inverse, viewRect, texel, aoWidth, aoHeight) : blurred;
    }

    /// <summary>The occlusion's bilateral blur both ways (when the camera asks for it): <paramref name="source"/> into AoB, then into AoA, which it returns.</summary>
    private GpuTexture BlurAo(ICommandList cmd, in AoParams ao, Buffers b, in TextureView source, in Matrix4x4 inverse, Vector4 viewRect, Vector2 texel,
        int aoWidth, int aoHeight)
    {
        if (!ao.Blur) return source.Handle;

        var sharpness = float.IsFinite(ao.Sharpness) && ao.Sharpness > 0f ? ao.Sharpness : AmbientOcclusion.DefaultBlurSharpness;
        var blur = _ssaoBlur.Begin();
        blur.Set(_locBlurInvProjection, Matrix4x4.Transpose(inverse));
        blur.Set(_locBlurViewRect, viewRect);
        blur.Set(_locBlurSharpness, sharpness);
        blur.Set(_locBlurDepthTexel, texel);
        blur.Set(_locBlurDirection, new Vector2(1f / aoWidth, 0f));
        _ssaoBlur.Stage(blur);
        Draw(cmd, _ssaoBlur, source, b.AoB, _unitBlurDepth, b.SceneDepth, name: AoBlurPass);
        blur = _ssaoBlur.Begin();
        blur.Set(_locBlurDirection, new Vector2(0f, 1f / aoHeight));
        _ssaoBlur.Stage(blur);
        Draw(cmd, _ssaoBlur, b.AoB.View, b.AoA, _unitBlurDepth, b.SceneDepth, name: AoBlurPass);
        return b.AoA.Texture;
    }

    /// <summary>The occlusion passes' names in the render graph (their GPU time, <c>YETI_DEBUG_GPU_PASSES</c>).</summary>
    internal const string AoPass = "ambient occlusion", AoBlurPass = "ambient occlusion blur", AoHistoryPass = "ambient occlusion history";

    /// <summary>
    /// The other post passes' names in the render graph (M23b B6: each feature's GPU time, <see cref="GpuPassTimings"/>):
    /// TAA's resolve and sharpen, bloom's mip chain, depth of field's prepare and bokeh, the portable tier's exposure
    /// meter, the composite (tone mapping), and user effects.
    /// </summary>
    internal const string TaaPass = "temporal anti-aliasing", BloomPass = "bloom", DofPass = "depth of field", ExposureMeterPass = "exposure meter",
        CompositePass = "post composite", EffectPass = "post effect";

    private static bool EnsureAo(Buffers b, bool half)
    {
        if (b.AoA.Ok && b.AoHalf == half) return true;
        FreeAo(b);
        int w = half ? Math.Max(1, b.Width / 2) : b.Width, h = half ? Math.Max(1, b.Height / 2) : b.Height;
        b.AoA = CreateBuffer(w, h, hdr: false, "ssao");
        b.AoB = CreateBuffer(w, h, hdr: false, "ssao blur");
        b.AoHalf = half;
        if (b.AoA.Ok && b.AoB.Ok) return true;
        FreeAo(b);
        return false;
    }

    private static void FreeAo(Buffers b)
    {
        GpuInterop.Destroy(b.AoA.Texture);
        GpuInterop.Destroy(b.AoB.Texture);
        b.AoA = b.AoB = default;
    }

    // ------------------------------------------------------------------ auto-exposure (M22 S3)

    /// <summary>
    /// Meters the camera's viewport of <paramref name="scene"/> and adapts its exposure state; returns the new state (a 1x1 texture whose red is the
    /// adapted EV100) for the composite. The histogram kernels where the device has compute and the tier allows it,
    /// else the fragment chain.
    /// </summary>
    private GpuTexture RunExposure(ICommandList cmd, in AutoExposure e, in TextureView scene, in CameraView view, Rect src, Vector4 viewRect, bool linear)
    {
        var histogram = _histogramKernel != null && (Quality?.ExposureHistogram ?? true);
        var key = view.Entity.IsAlive ? view.Entity.Id : -1;
        if (!_exposure.TryGetValue(key, out var state) || state.Histogram != histogram)
        {
            if (state != null) FreeExposure(state);
            state = CreateExposure(histogram);
            if (state == null) return default;
            _exposure[key] = state;
        }
        state.LastUsed = _frame;

        ExposureRanges(e, out var meterRange, out var evRange, out var keep, out var speed);
        speed.Z = time is null ? 0f : (float)Math.Clamp(time.RealDelta, 0, 1);
        var snap = !state.Valid;
        var previous = snap ? GpuInterop.Device.White : state.Previous;
        var next = state.Next;

        if (histogram)
        {
            var rect = new Vector4((int)src.X, (int)src.Y, Math.Max(1, (int)src.Width), Math.Max(1, (int)src.Height));
            // M23 A6d: on the full tier the kernels' v2 twins dispatch (one record each, everything through the heap). Each
            // dependent dispatch keeps its own compute pass on both tiers: there they are graph passes, and the graph's
            // barrier between them is the ordering.
            var v2 = cmd is ICommandListV2 { DrawsV2: true } list && _histogramKernel!.V2 != null && _adaptKernel!.V2 != null ? list : null;
            var k = _histogramKernel!;
            ReadOnlySpan<StorageBinding> bins = [StorageBinding.Of(0, _histogram)];
            cmd.BeginComputePass(bins, "exposure histogram");
            ComputePasses++;
            var unit = k.Reflection.FindTexture("sceneColor");
            var w = k.Begin();
            w.Set(k.Find("rect"), (int)rect.X, (int)rect.Y, (int)rect.Z, (int)rect.W);
            w.Set(k.Find("meterRange"), meterRange);
            w.Set(k.Find("metering"), e.Metering == MeteringMode.CentreWeighted ? 1 : 0);
            w.Set(k.Find("decode"), linear ? 1 : 0);
            var (groupsX, groupsY) = (((int)rect.Z + HistogramGroup - 1) / HistogramGroup, ((int)rect.W + HistogramGroup - 1) / HistogramGroup);
            if (v2 != null)
                k.V2!.Dispatch(cmd, v2, k.Block, [new TextureBinding(unit, scene.Handle, _pointClamp)], bins, bins, groupsX, groupsY, 1, GpuInterop.Device.Frame);
            else
            {
                cmd.BindComputePipeline(k.Pipeline);
                if (unit >= 0) cmd.BindTextures([new TextureBinding(unit, scene.Handle, _pointClamp)]);
                cmd.PushUniforms(w.Done());
                cmd.Dispatch(groupsX, groupsY);
            }
            cmd.EndComputePass();

            var a = _adaptKernel!;
            ReadOnlySpan<StorageBinding> adaptWrites = [StorageBinding.Of(0, _histogram), StorageBinding.Of(1, next)];
            cmd.BeginComputePass(adaptWrites, "exposure adapt");
            ComputePasses++;
            var prevUnit = a.Reflection.FindTexture("previous");
            var aw = a.Begin();
            aw.Set(a.Find("meterRange"), meterRange);
            aw.Set(a.Find("evRange"), evRange);
            aw.Set(a.Find("keep"), keep);
            aw.Set(a.Find("speed"), speed);
            aw.Set(a.Find("snap"), snap ? 1 : 0);
            if (v2 != null)
                a.V2!.Dispatch(cmd, v2, a.Block, [new TextureBinding(prevUnit, previous, _pointClamp)], adaptWrites, adaptWrites, 1, 1, 1, GpuInterop.Device.Frame);
            else
            {
                cmd.BindComputePipeline(a.Pipeline);
                if (prevUnit >= 0) cmd.BindTextures([new TextureBinding(prevUnit, previous, _pointClamp)]);
                cmd.PushUniforms(aw.Done());
                cmd.Dispatch(1);
            }
            cmd.EndComputePass();
        }
        else
        {
            if (!EnsureMeter()) return default;
            var lum = _meterLum;
            var w = lum.Begin();
            w.Set(lum.Find("viewRect"), viewRect);
            w.Set(lum.Find("cell"), new Vector2(viewRect.Z / MeterSize, viewRect.W / MeterSize));
            w.Set(lum.Find("meterRange"), meterRange);
            w.Set(lum.Find("metering"), e.Metering == MeteringMode.CentreWeighted ? 1 : 0);
            w.Set(lum.Find("decode"), linear ? 1 : 0);
            lum.Stage(w);
            Draw(cmd, lum, scene, src, _meter[0].Surface, Whole(_meter[0].View), Batch2D.Blend.None, clear: false, default, [], ExposureMeterPass);
            for (var i = 1; i < MeterLevels; i++) Draw(cmd, _meterReduce, _meter[i - 1].View, _meter[i], name: ExposureMeterPass);

            var adapt = _meterAdapt;
            var aw = adapt.Begin();
            aw.Set(adapt.Find("evRange"), evRange);
            aw.Set(adapt.Find("speed"), speed);
            aw.Set(adapt.Find("snap"), snap ? 1 : 0);
            adapt.Stage(aw);
            var target = new Buffer { Texture = next, Width = 1, Height = 1 };
            Draw(cmd, adapt, _meter[MeterLevels - 1].View, target, adapt.FindTexture("previous"), previous, name: ExposureMeterPass);
        }
        state.Flip = !state.Flip;
        state.Valid = true;
        return next;
    }

    /// <summary>The validated ranges and rates of <paramref name="e"/>, as the shaders take them.</summary>
    private static void ExposureRanges(in AutoExposure e, out Vector2 meterRange, out Vector2 evRange, out Vector2 keep, out Vector3 speed)
    {
        float lo = Finite(e.MeterMinEv, -10f), hi = Finite(e.MeterMaxEv, 14f);
        if (hi <= lo) (lo, hi) = (-10f, 14f);
        meterRange = new Vector2(lo, hi);
        float min = Finite(e.MinEv, -2f), max = Finite(e.MaxEv, 6f);
        if (max < min) (min, max) = (max, min);
        evRange = new Vector2(min, max);
        var low = Math.Clamp(Finite(e.LowPercent, 0.4f), 0f, 1f);
        keep = new Vector2(low, Math.Clamp(Finite(e.HighPercent, 0.95f), low, 1f));
        speed = new Vector3(MathF.Max(0f, Finite(e.SpeedUp, 3f)), MathF.Max(0f, Finite(e.SpeedDown, 1f)), 0f);

        static float Finite(float v, float fallback) => float.IsFinite(v) ? v : fallback;
    }

    private static ExposureState? CreateExposure(bool histogram)
    {
        var device = GpuInterop.Device;
        var usage = TextureUsage.Sampled | (histogram ? TextureUsage.Storage : TextureUsage.RenderTarget);
        var state = new ExposureState
        {
            Histogram = histogram,
            A = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba32F, usage, Name: "exposure state A")),
            B = device.CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba32F, usage, Name: "exposure state B")),
        };
        if (state.A.IsNull || state.B.IsNull)
        {
            FreeExposure(state);
            return null;
        }
        return state;
    }

    private static void FreeExposure(ExposureState state)
    {
        GpuInterop.Destroy(state.A);
        GpuInterop.Destroy(state.B);
        state.A = state.B = default;
    }

    /// <summary>The fragment meter's chain (64, 16, 4, 1), shared by every camera (each meters and adapts before the next).</summary>
    private bool EnsureMeter()
    {
        if (_meter[0].Ok) return true;
        var size = MeterSize;
        for (var i = 0; i < MeterLevels; i++, size /= 4)
        {
            _meter[i] = CreateBuffer(size, size, hdr: true, "exposure meter");
            if (!_meter[i].Ok)
            {
                FreeMeter();
                return false;
            }
        }
        return true;
    }

    private void FreeMeter()
    {
        for (var i = 0; i < MeterLevels; i++)
        {
            if (_meter[i].Ok) GpuInterop.Destroy(_meter[i].Texture);
            _meter[i] = default;
        }
    }

    // ------------------------------------------------------------------ depth of field (M22 S3)

    /// <summary>
    /// The half-resolution bokeh: the prepared scene with each pixel's blur radius, then the gather. Returns the bokeh
    /// for the composite, and the lens uniform both share in <paramref name="lens"/>.
    /// </summary>
    /// <remarks>
    /// M24: <paramref name="b"/> gives the depth (render size) and <paramref name="o"/> the scene and the half-resolution
    /// buffers (output size); <paramref name="src"/> is the viewport in <paramref name="o"/> and <paramref name="viewRect"/>
    /// in <paramref name="b"/> (the same uv).
    /// </remarks>
    private GpuTexture RunDof(ICommandList cmd, in DepthOfField d, Buffers b, Buffers o, in CameraView view, Rect src, Vector4 viewRect, in Matrix4x4 inverse,
        bool linear, out Vector4 lens)
    {
        lens = default;
        if (!EnsureDof(o)) return default;
        var height = MathF.Max(src.Height, 1f);
        var projectionY = MathF.Abs(view.Projection.M22);
        var maxRadius = Math.Clamp(d.MaxBlur, 0f, 0.1f) * height; // full-resolution pixels
        lens = new Vector4(d.AutoFocus ? -1f : MathF.Max(d.FocusDistance, 1e-3f), MathF.Max(0f, d.FocusRange),
            d.Aperture * projectionY * height * 0.25f, maxRadius);

        var prepare = _dofPrepare;
        var w = prepare.Begin();
        w.Set(prepare.Find("invProjection"), Matrix4x4.Transpose(inverse));
        w.Set(prepare.Find("viewRect"), viewRect);
        w.Set(prepare.Find("depthTexel"), new Vector2(1f / b.Width, 1f / b.Height));
        w.Set(prepare.Find("dofLens"), lens);
        w.Set(prepare.Find("decode"), linear ? 1 : 0);
        prepare.Stage(w);
        Draw(cmd, prepare, new TextureView(_sceneColor, o.Width, o.Height), o.DofA, prepare.FindTexture("depthTex"), b.SceneDepth, name: DofPass);

        var bokeh = _dofBokeh;
        var bw = bokeh.Begin();
        bw.Set(bokeh.Find("texel"), new Vector2(1f / o.DofA.Width, 1f / o.DofA.Height));
        bw.Set(bokeh.Find("maxRadius"), maxRadius * 0.5f);
        bw.Set(bokeh.Find("spacing"), DofSpacing);
        bokeh.Stage(bw);
        Draw(cmd, bokeh, o.DofA.View, o.DofB, name: DofPass);
        return o.DofB.Texture;
    }

    private static bool EnsureDof(Buffers b)
    {
        if (b.DofA.Ok) return true;
        int w = Math.Max(1, b.Width / 2), h = Math.Max(1, b.Height / 2);
        b.DofA = CreateBuffer(w, h, hdr: true, "dof prepare");
        b.DofB = CreateBuffer(w, h, hdr: true, "dof bokeh");
        if (b.DofA.Ok && b.DofB.Ok) return true;
        FreeDof(b);
        return false;
    }

    private static void FreeDof(Buffers b)
    {
        GpuInterop.Destroy(b.DofA.Texture);
        GpuInterop.Destroy(b.DofB.Texture);
        b.DofA = b.DofB = default;
    }

    // ------------------------------------------------------------------ bloom

    /// <summary>Dual-filter bloom: a thresholded 13-tap downsample chain, then tent upsamples added back up the chain into mip 0.</summary>
    private void RunBloom(ICommandList cmd, in Bloom bloom, Buffers b, bool linear)
    {
        var threshold = MathF.Max(0f, bloom.Threshold);
        var knee = MathF.Max(threshold * Math.Clamp(bloom.SoftKnee, 0f, 1f), 1e-5f);
        var radius = Math.Clamp(float.IsFinite(bloom.Radius) ? bloom.Radius : 1f, 0.1f, 8f);

        var source = new TextureView(_sceneColor, b.Width, b.Height);
        for (var i = 0; i < b.MipCount; i++)
        {
            var w = _down.Begin();
            w.Set(_locDownTexel, new Vector2(1f / source.Width, 1f / source.Height));
            w.Set(_locDownPrefilter, i == 0 ? 1 : 0);
            w.Set(_locDownThreshold, threshold);
            w.Set(_locDownKnee, knee);
            w.Set(_locDownDecode, i == 0 && linear ? 1 : 0);
            _down.Stage(w);
            Draw(cmd, _down, source, b.Mips[i], name: BloomPass);
            source = b.Mips[i].View;
        }

        for (var i = b.MipCount - 1; i > 0; i--)
        {
            var small = b.Mips[i].View;
            var w = _up.Begin();
            w.Set(_locUpTexel, new Vector2(1f / small.Width, 1f / small.Height));
            w.Set(_locUpRadius, radius);
            _up.Stage(w);
            Draw(cmd, _up, small, Whole(small), b.Mips[i - 1].Surface, Whole(b.Mips[i - 1].View), Batch2D.Blend.Additive, clear: false, default, [], BloomPass);
        }
    }

    /// <summary>
    /// The pooled buffer set of <paramref name="width"/>×<paramref name="height"/>, made on first use. Without
    /// <paramref name="depth"/> (M24: the output-size set of an upscaling camera, which never draws the scene) a new set
    /// gets no depth; a set without depth gets one when a camera draws into it later.
    /// </summary>
    private Buffers? Acquire(int width, int height, bool depth = true)
    {
        if (width <= 0 || height <= 0) return null;
        if (width == _failedWidth && height == _failedHeight) return null;
        foreach (var b in _pool)
        {
            if (b.Width != width || b.Height != height) continue;
            if (depth && b.SceneDepth.IsNull)
            {
                b.SceneDepth = CreateDepth(width, height);
                if (b.SceneDepth.IsNull) return null;
            }
            b.LastUsed = _frame;
            return b;
        }
        var created = new Buffers { Width = width, Height = height, LastUsed = _frame };
        // The scene: half-float colour (HDR: values above 1 survive for exposure, tone mapping and bloom) and a depth
        // texture the occlusion, the depth of field and decals sample (M19 S11: device textures, no framebuffer).
        created.SceneColor = CreateBuffer(width, height, hdr: true, "post scene").Texture;
        if (depth) created.SceneDepth = CreateDepth(width, height);
        created.Ping = CreateBuffer(width, height, hdr: true, "post ping");
        created.Pong = CreateBuffer(width, height, hdr: true, "post pong");
        int w = width, h = height;
        for (var i = 0; i < MaxMips; i++)
        {
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
            if (Math.Min(w, h) < 4) break;
            created.Mips[i] = CreateBuffer(w, h, hdr: true, "bloom");
            if (!created.Mips[i].Ok) break;
            created.MipCount++;
        }
        if (created.SceneColor.IsNull || (depth && created.SceneDepth.IsNull) || !created.Ping.Ok || !created.Pong.Ok)
        {
            Free(created);
            // Don't retry this size every frame; another size (e.g. after a resize) gets a fresh attempt.
            _failedWidth = width;
            _failedHeight = height;
            return null;
        }
        _pool.Add(created);
        return created;
    }

    /// <summary>
    /// A colour buffer on the device: half-float when <paramref name="hdr"/> (else 8-bit), bilinear and clamped, a
    /// render target that passes sample. (A device refuses a bad size by throwing; an attachment the driver can't render
    /// to fails when its pass begins, so there is no "refused" result to fall back on here.)
    /// </summary>
    private static Buffer CreateBuffer(int width, int height, bool hdr, string name)
    {
        var device = GpuInterop.Device;
        var texture = device.CreateTexture(new TextureDesc(width, height, hdr ? TextureFormat.Rgba16F : TextureFormat.Rgba8,
            TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name));
        device.SetTextureSampler(texture, new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp));
        return new Buffer { Texture = texture, Width = width, Height = height };
    }

    /// <summary>The scene buffer's depth: 24-bit, sampled by the occlusion, the depth of field and decals.</summary>
    private static GpuTexture CreateDepth(int width, int height) =>
        GpuInterop.Device.CreateTexture(new TextureDesc(width, height, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget,
            Name: "post scene depth"));

    private static void Free(Buffers b)
    {
        GpuInterop.Destroy(b.SceneColor);
        GpuInterop.Destroy(b.SceneDepth);
        b.SceneColor = b.SceneDepth = default;
        GpuInterop.Destroy(b.Ping.Texture);
        GpuInterop.Destroy(b.Pong.Texture);
        for (var i = 0; i < b.MipCount; i++) GpuInterop.Destroy(b.Mips[i].Texture);
        b.Ping = b.Pong = default;
        b.MipCount = 0;
        FreeAo(b);
        FreeDof(b);
        FreeGBuffer(b);
    }
}
