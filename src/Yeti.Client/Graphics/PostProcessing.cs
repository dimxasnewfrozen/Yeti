using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Backend.Raylib;
using Raylib = Raylib_cs.Raylib;
using RlRenderTexture = Raylib_cs.RenderTexture2D;

namespace Yeti.Graphics;

/// <summary>
/// One user full-screen pass in a <see cref="PostProcess.Effects"/> list: a screen <see cref="Graphics.Shader"/> plus the
/// uniform values to give it. Effects run in list order, after bloom, tone mapping and color grading. Plain data, so
/// scenes save it (the shader as its path, the uniforms by name) and the editor edits it.
/// </summary>
/// <remarks>
/// <para>Uniforms live in <see cref="Uniforms"/>: up to <see cref="MaterialUniforms.Capacity"/> (4) named values,
/// numbers or textures, set with the typed <c>Set</c> overloads (setting an existing name allocates nothing). A name the
/// shader doesn't use is ignored. Textures are bound to the next free texture units. The effect also fills
/// <c>uniform vec2 resolution</c> and <c>uniform float time</c> if the shader declares them.</para>
/// <para><b>It is a struct</b>, so copies are independent values:</para>
/// <list type="bullet">
/// <item>Change an effect in place, through the array element: <c>post.Effects[0].Set("strength", 0.5f)</c>, or
/// <c>ref var e = ref post.Effects[0];</c>. A <c>foreach</c> variable or a local (<c>var e = post.Effects[0];</c>) is a
/// copy, and changing it changes nothing on screen.</item>
/// <item>The array, on the other hand, is a reference: copying the component
/// (<c>var post = entity.Get&lt;PostProcess&gt;();</c>, or a snapshot) copies the <see cref="PostProcess"/> but both
/// copies share one <see cref="PostProcess.Effects"/> array, so writing an element through either changes both. Assign
/// a new array (or clone it) to give a copy its own effects.</item>
/// <item><c>default(PostEffect)</c> (and a new array's elements) is <i>disabled</i>; the constructor enables it.</item>
/// </list>
/// </remarks>
public struct PostEffect
{
    /// <summary>The screen (fragment) shader, from <see cref="Shaders.Load"/>. A shader that isn't loaded (yet) skips the effect.</summary>
    public Shader Shader;

    /// <summary>Whether the effect runs. The constructor turns it on.</summary>
    public bool Enabled;

    /// <summary>The uniform values, by name.</summary>
    public MaterialUniforms Uniforms;

    /// <summary>Creates an enabled effect running <paramref name="shader"/>.</summary>
    public PostEffect(Shader shader)
    {
        Shader = shader;
        Enabled = true;
    }

    /// <summary>Sets a <c>float</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All 4 slots hold other names.</exception>
    public void Set(string name, float value) => Uniforms.Set(name, value);

    /// <summary>Sets a <c>vec2</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All 4 slots hold other names.</exception>
    public void Set(string name, Vector2 value) => Uniforms.Set(name, value);

    /// <summary>Sets a <c>vec3</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All 4 slots hold other names.</exception>
    public void Set(string name, Vector3 value) => Uniforms.Set(name, value);

    /// <summary>Sets a <c>vec4</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All 4 slots hold other names.</exception>
    public void Set(string name, Vector4 value) => Uniforms.Set(name, value);

    /// <summary>Sets a <c>vec4</c> uniform to a color, each channel 0..1.</summary>
    /// <exception cref="InvalidOperationException">All 4 slots hold other names.</exception>
    public void Set(string name, Color value) => Uniforms.Set(name, value);

    /// <summary>Sets an <c>int</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All 4 slots hold other names.</exception>
    public void Set(string name, int value) => Uniforms.Set(name, value);

    /// <summary>Sets a <c>sampler2D</c> uniform (a missing or loading texture binds the magenta checker).</summary>
    /// <exception cref="InvalidOperationException">All 4 slots hold other names.</exception>
    public void Set(string name, Texture value) => Uniforms.Set(name, value);
}

/// <summary>How <see cref="ToneMapping"/> maps HDR color into the displayable 0..1 range.</summary>
public enum ToneMapper
{
    /// <summary>No curve: values above 1 clip.</summary>
    None,

    /// <summary>Reinhard, <c>c / (1 + c)</c>: soft, keeps hues, a little flat.</summary>
    Reinhard,

    /// <summary>The ACES filmic curve (Narkowicz fit): contrasty, film-like highlights.</summary>
    Aces,
}

/// <summary>Glow around the bright parts of the image (see <see cref="PostProcess"/>).</summary>
/// <remarks>Create it with <c>new Bloom()</c> for the defaults; it starts disabled.</remarks>
public struct Bloom
{
    /// <summary>Whether bloom runs.</summary>
    public bool Enabled;

    /// <summary>Brightness (largest color channel, linear) above which pixels glow. Defaults to 1; lower it for LDR scenes.</summary>
    public float Threshold;

    /// <summary>How much the glow adds to the image. Defaults to 0.6.</summary>
    public float Intensity;

    /// <summary>How far the glow spreads, as a multiplier of the blur's tap spacing (about 0.5..3). Defaults to 1.</summary>
    public float Radius;

    /// <summary>How gradually pixels start to glow below the threshold, 0 (hard cut) .. 1. Defaults to 0.5.</summary>
    public float SoftKnee;

    /// <summary>Creates disabled bloom with the defaults: threshold 1, intensity 0.6, radius 1, soft knee 0.5.</summary>
    public Bloom()
    {
        Threshold = 1f;
        Intensity = 0.6f;
        Radius = 1f;
        SoftKnee = 0.5f;
    }
}

/// <summary>Exposure and the HDR-to-display curve (see <see cref="PostProcess"/>).</summary>
/// <remarks>Create it with <c>new ToneMapping()</c> for the defaults: no curve, exposure 1.</remarks>
public struct ToneMapping
{
    /// <summary>The curve. <see cref="ToneMapper.None"/> by default.</summary>
    public ToneMapper Mode;

    /// <summary>Linear multiplier applied before the curve. Values &lt;= 0 are treated as 1. Defaults to 1.</summary>
    public float Exposure;

    /// <summary>Creates tone mapping off, at exposure 1.</summary>
    public ToneMapping()
    {
        Mode = ToneMapper.None;
        Exposure = 1f;
    }
}

/// <summary>Final look adjustments after tone mapping (see <see cref="PostProcess"/>).</summary>
/// <remarks>Create it with <c>new ColorGrading()</c> for neutral values; it starts disabled.</remarks>
public struct ColorGrading
{
    /// <summary>Whether grading runs.</summary>
    public bool Enabled;

    /// <summary>Contrast around mid gray: 1 unchanged, above 1 punchier, below 1 flatter.</summary>
    public float Contrast;

    /// <summary>Saturation: 1 unchanged, 0 grayscale, above 1 more vivid.</summary>
    public float Saturation;

    /// <summary>Brightness multiplier: 1 unchanged.</summary>
    public float Brightness;

    /// <summary>Multiplied with the image; <see cref="Color.White"/> leaves it unchanged.</summary>
    public Color Tint;

    /// <summary>Darkening towards the corners: 0 none .. 1 strong.</summary>
    public float Vignette;

    /// <summary>How soft the vignette's edge is, 0..1. Defaults to 0.5.</summary>
    public float VignetteSmoothness;

    /// <summary>Creates disabled, neutral grading.</summary>
    public ColorGrading()
    {
        Contrast = 1f;
        Saturation = 1f;
        Brightness = 1f;
        Tint = Color.White;
        VignetteSmoothness = 0.5f;
    }
}

/// <summary>
/// Screen-space ambient occlusion (see <see cref="PostProcess"/>): darkens creases, corners and contact points from the
/// scene's depth, for 3D cameras. Depth-based, with normals rebuilt from the depth, a bilateral blur, and an optional half
/// resolution.
/// </summary>
/// <remarks>
/// <para>Yeti's renderer is forward with no depth pre-pass, so the occlusion multiplies the finished image (before bloom
/// and tone mapping) rather than only the ambient light: direct sunlight in a crease darkens too. Keep
/// <see cref="Intensity"/> moderate.</para>
/// <para>Create it with <c>new Ssao()</c> for the defaults; it starts disabled.</para>
/// </remarks>
public struct Ssao
{
    /// <summary>Whether SSAO runs (3D cameras only).</summary>
    public bool Enabled;

    /// <summary>How far occluders count, in meters. Defaults to 0.5.</summary>
    public float Radius;

    /// <summary>How dark full occlusion gets: 0 none .. 1 black (above 1 exaggerates). Defaults to 1.</summary>
    public float Intensity;

    /// <summary>Kernel samples per pixel, 4..64: more is smoother and slower. Defaults to 16.</summary>
    public int Samples;

    /// <summary>A depth offset in meters against self-occlusion on flat surfaces. Defaults to 0.025.</summary>
    public float Bias;

    /// <summary>Compute at half the width and height (a quarter of the pixels), then blur up. On by default.</summary>
    public bool HalfResolution;

    /// <summary>The depth-aware blur that removes the noise pattern. On by default.</summary>
    public bool Blur;

    /// <summary>
    /// How strongly a depth difference stops the <see cref="Blur"/>, relative to the pixel's depth: higher keeps the
    /// occlusion sharper at silhouettes (less halo onto the background), lower (say 5) smooths more across them. Values
    /// ≤ 0 or not finite use the default, 40, so a <c>default</c> struct still blurs sensibly.
    /// </summary>
    public float BlurSharpness;

    /// <summary>Creates disabled SSAO with the defaults: radius 0.5 m, intensity 1, 16 samples, bias 0.025, half resolution, blurred with sharpness 40.</summary>
    public Ssao()
    {
        Radius = 0.5f;
        Intensity = 1f;
        Samples = 16;
        Bias = 0.025f;
        HalfResolution = true;
        Blur = true;
        BlurSharpness = DefaultBlurSharpness;
    }

    /// <summary>The default <see cref="BlurSharpness"/>.</summary>
    public const float DefaultBlurSharpness = 40f;
}

/// <summary>
/// Post-processing for the camera on the same entity (a <see cref="Camera2D"/> or <see cref="Camera3D"/>): the camera
/// renders into an internal HDR image (16-bit float color where supported), then ambient occlusion (3D), bloom, exposure
/// and tone mapping, color grading and the user <see cref="Effects"/> run as full-screen passes into the window (or the camera's
/// <see cref="RenderTarget"/>).
/// </summary>
/// <remarks>
/// <para>Costs nothing while nothing is enabled: the camera then draws straight to its output as before. With any
/// effect on, the camera's viewport becomes opaque: it starts from the scene's clear color when the camera has no
/// <see cref="Camera3D.ClearColor"/>, instead of showing cameras drawn before it.</para>
/// <para>Create it with <c>new PostProcess()</c> (everything off but ready to enable) or an object initializer.
/// Everything is saved in scenes, <see cref="Effects"/> included (each effect's shader path and uniform values).</para>
/// </remarks>
public struct PostProcess : IComponent
{
    /// <summary>Master switch for this camera's post-processing. On by default.</summary>
    public bool Enabled;

    /// <summary>Glow around bright pixels.</summary>
    public Bloom Bloom;

    /// <summary>Screen-space ambient occlusion (3D cameras).</summary>
    public Ssao Ssao;

    /// <summary>Exposure and tone-mapping curve.</summary>
    public ToneMapping ToneMapping;

    /// <summary>Contrast, saturation, brightness, tint and vignette.</summary>
    public ColorGrading ColorGrading;

    /// <summary>User shader passes, run in order after the built-in ones. Null or empty for none.</summary>
    /// <remarks>
    /// The elements are structs: edit them through the array (<c>Effects[i].Enabled = false</c> or
    /// <c>ref var e = ref Effects[i]</c>), since <c>foreach</c> hands out copies. The array itself is shared by every
    /// copy of this component (<c>var post = entity.Get&lt;PostProcess&gt;();</c> is a copy whose <c>Effects</c> is the same array),
    /// so clone it before changing a copy you mean to keep separate. See <see cref="PostEffect"/>.
    /// </remarks>
    public PostEffect[]? Effects;

    /// <summary>Creates enabled post-processing with every effect off and neutral settings.</summary>
    public PostProcess()
    {
        Enabled = true;
        Bloom = new Bloom();
        Ssao = new Ssao();
        ToneMapping = new ToneMapping();
        ColorGrading = new ColorGrading();
    }
}

/// <summary>
/// Runs a camera's <see cref="PostProcess"/> stack: owns the built-in pass shaders and a small pool of HDR buffers keyed
/// by size (reused across cameras and frames; buffers unused for a few seconds are freed).
/// </summary>
/// <remarks>
/// M19 S8: every pass is a render pass on the GPU device, drawn with <see cref="Batch2D"/> (raylib's rlgl batch, so the
/// quads, matrices and blending are the ones raylib drew): the SSAO and blur passes, the bloom chain, the composite and
/// the user effects, each into a buffer or the camera's output named explicitly. Uploads never happen inside them, no
/// buffer is sampled while attached, and each sampled buffer was written earlier in the chain (or by the camera).
/// Transitional (S11): the scene buffer is still a raylib framebuffer too, because cameras set raylib up on it.
/// </remarks>
internal sealed class PostProcessor(Shaders shaders, Textures textures, Time time, Batch2D batch)
{
    private const int MaxMips = 6;
    private const int EvictAfterFrames = 300;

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
        public RlRenderTexture Scene; // colour + sampled depth; also raylib's framebuffer for the cameras' setup (S11)
        public GpuTexture SceneColor, SceneDepth;
        public Buffer Ping, Pong;
        public readonly Buffer[] Mips = new Buffer[MaxMips];
        public int MipCount;

        // SSAO (M18): the occlusion and the blur's other half, made on first use, at full or half size.
        public Buffer AoA, AoB;
        public bool AoHalf;
    }

    private readonly List<Buffers> _pool = [];
    private Buffers? _current;
    private int _frame;
    private bool _loaded, _failed;
    // The last buffer size the GPU refused; retried once the size changes (a resize, another camera's viewport).
    private int _failedWidth, _failedHeight;
    private GpuProgram _down = null!, _up = null!, _final = null!, _ssao = null!, _ssaoBlur = null!;
    private bool _ssaoOk;
    private GpuTexture _noise;
    private readonly Vector3[] _kernel = new Vector3[SsaoKernel.MaxSamples];
    private int _locAoEnabled, _locSsaoKernel, _locSsaoCount, _locSsaoProjection, _locSsaoInvProjection,
        _locSsaoViewRect, _locSsaoTexel, _locSsaoNoiseScale, _locSsaoRadius, _locSsaoBias, _locSsaoIntensity,
        _locBlurDirection, _locBlurInvProjection, _locBlurViewRect, _locBlurSharpness;
    private int _unitBloom, _unitAo, _unitNoise, _unitBlurDepth;
    private RenderSurface _sceneSurface;
    private int _locDownTexel, _locDownPrefilter, _locDownThreshold, _locDownKnee, _locUpTexel, _locUpRadius;
    private int _locBloomEnabled, _locBloomIntensity, _locExposure, _locToneMapper, _locGrading, _locContrast,
        _locSaturation, _locBrightness, _locTint, _locVignette, _locVignetteSmoothness, _locViewRect;
    private static readonly (int Unit, uint Texture)[] NoTextures = [];

    public void Load(ILogger log)
    {
        var vert = LitShader.ReadResource("post.vert");
        _down = Compile(vert, "bloom_down.frag", out var downOk);
        _up = Compile(vert, "bloom_up.frag", out var upOk);
        _final = Compile(vert, "post_final.frag", out var finalOk);
        if (!downOk || !upOk || !finalOk)
        {
            log.LogWarning("The built-in post-processing shaders failed to compile; PostProcess is ignored.");
            _failed = true;
        }
        _locDownTexel = _down.Find("texelSize");
        _locDownPrefilter = _down.Find("prefilter");
        _locDownThreshold = _down.Find("threshold");
        _locDownKnee = _down.Find("knee");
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
        LoadSsao(vert, log);
        _loaded = true;
    }

    /// <summary>A built-in screen shader over <paramref name="vert"/>; a fallback (and <paramref name="ok"/> false) if it fails.</summary>
    private static GpuProgram Compile(string vert, string fragment, out bool ok)
    {
        var program = GpuProgram.Compile(vert, LitShader.ReadResource(fragment), "", fragment, out _);
        ok = program != null;
        return program ?? GpuProgram.Fallback(fragment);
    }

    private void LoadSsao(string vert, ILogger log)
    {
        _ssao = Compile(vert, "ssao.frag", out var ssaoOk);
        _ssaoBlur = Compile(vert, "ssao_blur.frag", out var blurOk);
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
        _locBlurDirection = _ssaoBlur.Find("direction");
        _locBlurInvProjection = _ssaoBlur.Find("invProjection");
        _locBlurViewRect = _ssaoBlur.Find("viewRect");
        _locBlurSharpness = _ssaoBlur.Find("sharpness");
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
        // Point-sampled and repeating, on the device.
        _noise = GpuInterop.CreateTexture(SsaoKernel.NoiseSize, SsaoKernel.NoiseSize, TextureFormat.Rgba8, pixels,
            new SamplerDesc(Filter.Nearest, Filter.Nearest), name: "ssao noise");
    }

    public void Unload()
    {
        foreach (var b in _pool) Free(b);
        _pool.Clear();
        if (!_loaded) return;
        _down.Release();
        _up.Release();
        _final.Release();
        _ssao.Release();
        _ssaoBlur.Release();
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

    /// <summary>Whether the component asks for any pass (SSAO counts for 3D cameras only); false costs the camera nothing.</summary>
    public bool IsActive(in PostProcess p, bool is3D)
    {
        if (_failed || !_loaded || !p.Enabled) return false;
        if (is3D && SsaoActive(p.Ssao)) return true;
        if (p.Bloom.Enabled && p.Bloom.Intensity > 0) return true;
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

    /// <summary>Once per frame: frees buffers no camera used for a while.</summary>
    public void BeginFrame()
    {
        _frame++;
        for (var i = _pool.Count - 1; i >= 0; i--)
        {
            if (_frame - _pool[i].LastUsed <= EvictAfterFrames) continue;
            Free(_pool[i]);
            _pool.RemoveAt(i);
        }
    }

    /// <summary>
    /// Starts rendering a camera into the HDR scene buffer for <paramref name="output"/>: returns the buffer's surface,
    /// whose first pass clears it to <paramref name="background"/> (and its depth to 1). False if the buffer can't be
    /// made (the camera then draws straight to its output).
    /// </summary>
    public bool Begin(in RenderSurface output, Color background, out RenderSurface scene)
    {
        scene = default;
        var buffers = Acquire(output.PixelWidth, output.PixelHeight);
        if (buffers == null) return false;
        _current = buffers;
        scene = (buffers.Scene.Id != 0
            ? RenderSurface.Target(buffers.Scene, output.Width, output.Height)
            : RenderSurface.Target(buffers.SceneColor, buffers.SceneDepth, buffers.Width, buffers.Height, output.Width, output.Height)).WithClear(background);
        _sceneSurface = scene;
        if (buffers.Scene.Id != 0) scene.Begin(); // raylib's side of the camera's setup (transitional)
        return true;
    }

    /// <summary>
    /// Ends <see cref="Begin"/>: runs the passes on the device and writes the camera's viewport into
    /// <paramref name="output"/> (the window, or the camera's target; cleared first when it carries a
    /// <see cref="RenderSurface.Clear"/>).
    /// </summary>
    public void End(in PostProcess p, in RenderSurface output, in CameraView view)
    {
        var b = _current!;
        if (b.Scene.Id != 0) RenderSurface.End(); // raylib back on the window, in the state declared below
        _current = null;
        if (!GpuInterop.HasDevice || GpuInterop.Device.FrameCommands is not { } cmd) return; // no frame: nothing was drawn

        // raylib's state now, declared so that taking the context reads nothing back from GL (S7a): the window, its
        // whole viewport, no scissor or depth test, back faces culled.
        var gl = GpuInterop.Gl;
        var previous = gl?.DeclaredRaylibState;
        if (gl != null && gl.InRaylib)
            gl.DeclaredRaylibState = new RaylibGlState(0, new RectI(0, 0, Raylib.GetRenderWidth(), Raylib.GetRenderHeight()), null, false, CullMode.Back, NoTextures);
        try
        {
            Run(cmd, p, b, output, view);
        }
        finally
        {
            batch.End();
            if (gl != null)
            {
                gl.EnterRaylib();
                gl.DeclaredRaylibState = previous;
            }
        }
    }

    private void Run(ICommandList cmd, in PostProcess p, Buffers b, in RenderSurface output, in CameraView view)
    {
        // The viewport inside the scene buffer, in pixels and in uv.
        var s = output.Scale;
        var src = new Rect(view.ViewportX * s, view.ViewportY * s, view.ViewportWidth * s, view.ViewportHeight * s);
        var viewRect = new Vector4(src.X / b.Width, src.Y / b.Height, src.Width / b.Width, src.Height / b.Height);
        var dest = new Rect(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight);
        var scene = new TextureView(b.SceneColor, b.Width, b.Height);

        var ao = view.Is3D && SsaoActive(p.Ssao) ? RunSsao(cmd, p.Ssao, b, view, viewRect) : default;
        var bloom = p.Bloom.Enabled && p.Bloom.Intensity > 0 && b.MipCount > 0;
        if (bloom) RunBloom(cmd, p.Bloom, b);
        var bloomTexture = bloom ? b.Mips[0].Texture : default;

        var effects = CountEffects(p.Effects);
        // Composite pass: into the output, or into Ping when user effects follow.
        SetFinalUniforms(p, !bloomTexture.IsNull, !ao.IsNull, viewRect);
        if (effects == 0)
        {
            Draw(cmd, _final, scene, src, output, dest, Batch2D.Blend.Alpha, clear: true, (_unitBloom, bloomTexture), (_unitAo, ao));
            return;
        }
        Draw(cmd, _final, scene, Whole(scene), b.Ping.Surface, Whole(b.Ping.View), Batch2D.Blend.None, clear: false, (_unitBloom, bloomTexture), (_unitAo, ao));

        // User effects, ping-ponging; the last one writes the output.
        var source = b.Ping;
        var spare = b.Pong;
        var done = 0;
        foreach (ref readonly var e in p.Effects.AsSpan())
        {
            if (!e.Enabled || !shaders.TryGetProgram(e.Shader.Id, out var program)) continue;
            done++;
            Apply(program, e.Uniforms, new Vector2(b.Width, b.Height), (float)time.Elapsed);
            if (done == effects)
            {
                Draw(cmd, program, source.View, Whole(source.View), output, dest, Batch2D.Blend.Alpha, clear: true, default, default, e.Uniforms);
                break;
            }
            Draw(cmd, program, source.View, Whole(source.View), spare.Surface, Whole(spare.View), Batch2D.Blend.None, clear: false, default, default, e.Uniforms);
            (source, spare) = (spare, source);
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
        program.Push(w);
    }

    /// <summary>
    /// One full-screen pass: a device render pass on <paramref name="target"/> (clearing it first when
    /// <paramref name="clear"/> and the surface carries a clear), in which the batch draws the <paramref name="sourceRect"/>
    /// pixels of <paramref name="source"/> into <paramref name="dest"/> with <paramref name="program"/> and
    /// <paramref name="blend"/>, plus up to two engine textures and an effect's texture uniforms.
    /// </summary>
    private void Draw(ICommandList cmd, GpuProgram program, in TextureView source, Rect sourceRect, in RenderSurface target, Rect dest,
        in BlendState blend, bool clear, (int Unit, GpuTexture Texture) extra1, (int Unit, GpuTexture Texture) extra2,
        in MaterialUniforms uniforms = default)
    {
        var section = Batch2D.ForSurface(clear ? target : target.WithClear(null)) with { ExternalPass = true, Raylib = null };
        cmd.BeginRenderPass(section.Pass);
        batch.Begin(section);
        batch.SetShader(program);
        batch.SetBlend(blend);
        if (extra1.Unit >= 0) batch.SetExtraTexture(extra1.Unit, extra1.Texture);
        if (extra2.Unit >= 0) batch.SetExtraTexture(extra2.Unit, extra2.Texture);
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

    private void SetFinalUniforms(in PostProcess p, bool bloom, bool ao, Vector4 viewRect)
    {
        ref readonly var g = ref p.ColorGrading;
        var w = _final.Begin();
        w.Set(_locBloomEnabled, bloom ? 1 : 0);
        w.Set(_locBloomIntensity, p.Bloom.Intensity);
        w.Set(_locExposure, p.ToneMapping.Exposure > 0 && float.IsFinite(p.ToneMapping.Exposure) ? p.ToneMapping.Exposure : 1f);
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
        _final.Push(w);
    }

    private bool SsaoActive(in Ssao ssao) => _ssaoOk && ssao.Enabled && ssao.Intensity > 0 && ssao.Radius > 0;

    /// <summary>
    /// SSAO for the camera drawn into <paramref name="b"/>: the occlusion pass from the scene depth (full or half size),
    /// then the bilateral blur both ways. Returns the occlusion texture, or none if the buffers can't be made.
    /// </summary>
    private GpuTexture RunSsao(ICommandList cmd, in Ssao ssao, Buffers b, in CameraView view, Vector4 viewRect)
    {
        if (b.SceneDepth.IsNull || !EnsureAo(b, ssao.HalfResolution)) return default;
        var depth = new TextureView(b.SceneDepth, b.Width, b.Height);
        var projection = _sceneSurface.Projection(view.Projection); // as drawn: Y flipped
        Matrix4x4.Invert(projection, out var inverse);
        var count = Math.Clamp(ssao.Samples, 4, SsaoKernel.MaxSamples);
        var radius = Math.Clamp(ssao.Radius, 0.01f, 100f);
        var bias = float.IsFinite(ssao.Bias) ? MathF.Max(0f, ssao.Bias) : 0.025f;
        var intensity = Math.Clamp(ssao.Intensity, 0f, 4f);
        int aoWidth = b.AoA.Width, aoHeight = b.AoA.Height;
        var texel = new Vector2(1f / b.Width, 1f / b.Height);
        var noiseScale = new Vector2(aoWidth / (float)SsaoKernel.NoiseSize, aoHeight / (float)SsaoKernel.NoiseSize);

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
        _ssao.Push(w);
        Draw(cmd, _ssao, depth, Whole(depth), b.AoA.Surface, Whole(b.AoA.View), Batch2D.Blend.None, clear: false, (_unitNoise, _noise), default); // the depth is the source (texture0)
        if (!ssao.Blur) return b.AoA.Texture;

        var sharpness = float.IsFinite(ssao.BlurSharpness) && ssao.BlurSharpness > 0f ? ssao.BlurSharpness : Ssao.DefaultBlurSharpness;
        var blur = _ssaoBlur.Begin();
        blur.Set(_locBlurInvProjection, Matrix4x4.Transpose(inverse));
        blur.Set(_locBlurViewRect, viewRect);
        blur.Set(_locBlurSharpness, sharpness);
        blur.Set(_locBlurDirection, new Vector2(1f / aoWidth, 0f));
        _ssaoBlur.Push(blur);
        Draw(cmd, _ssaoBlur, b.AoA.View, Whole(b.AoA.View), b.AoB.Surface, Whole(b.AoB.View), Batch2D.Blend.None, clear: false, (_unitBlurDepth, b.SceneDepth), default);
        _ssaoBlur.Set(_locBlurDirection, new Vector2(0f, 1f / aoHeight));
        Draw(cmd, _ssaoBlur, b.AoB.View, Whole(b.AoB.View), b.AoA.Surface, Whole(b.AoA.View), Batch2D.Blend.None, clear: false, (_unitBlurDepth, b.SceneDepth), default);
        return b.AoA.Texture;
    }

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

    /// <summary>Dual-filter bloom: a thresholded 13-tap downsample chain, then tent upsamples added back up the chain into mip 0.</summary>
    private void RunBloom(ICommandList cmd, in Bloom bloom, Buffers b)
    {
        var threshold = MathF.Max(0f, bloom.Threshold);
        var knee = MathF.Max(threshold * Math.Clamp(bloom.SoftKnee, 0f, 1f), 1e-5f);
        var radius = Math.Clamp(float.IsFinite(bloom.Radius) ? bloom.Radius : 1f, 0.1f, 8f);

        var source = new TextureView(b.SceneColor, b.Width, b.Height);
        for (var i = 0; i < b.MipCount; i++)
        {
            var w = _down.Begin();
            w.Set(_locDownTexel, new Vector2(1f / source.Width, 1f / source.Height));
            w.Set(_locDownPrefilter, i == 0 ? 1 : 0);
            w.Set(_locDownThreshold, threshold);
            w.Set(_locDownKnee, knee);
            _down.Push(w);
            Draw(cmd, _down, source, Whole(source), b.Mips[i].Surface, Whole(b.Mips[i].View), Batch2D.Blend.None, clear: false, default, default);
            source = b.Mips[i].View;
        }

        for (var i = b.MipCount - 1; i > 0; i--)
        {
            var small = b.Mips[i].View;
            var w = _up.Begin();
            w.Set(_locUpTexel, new Vector2(1f / small.Width, 1f / small.Height));
            w.Set(_locUpRadius, radius);
            _up.Push(w);
            Draw(cmd, _up, small, Whole(small), b.Mips[i - 1].Surface, Whole(b.Mips[i - 1].View), Batch2D.Blend.Additive, clear: false, default, default);
        }
    }

    private Buffers? Acquire(int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        if (width == _failedWidth && height == _failedHeight) return null;
        foreach (var b in _pool)
        {
            if (b.Width != width || b.Height != height) continue;
            b.LastUsed = _frame;
            return b;
        }
        var created = new Buffers { Width = width, Height = height, LastUsed = _frame };
        if (GpuInterop.Gl != null)
        {
            created.Scene = RenderSurface.CreateBuffer(width, height, hdr: true, depth: true, depthTexture: true); // sampled by SSAO and decals
            GpuInterop.TryGetRenderTexture(created.Scene, out created.SceneColor, out created.SceneDepth);
        }
        else
        {
            // Other devices: device textures only (no raylib to set up).
            created.SceneColor = CreateBuffer(width, height, hdr: true, "post scene").Texture;
            created.SceneDepth = CreateDepth(width, height);
        }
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
        if (created.SceneColor.IsNull || created.SceneDepth.IsNull || !created.Ping.Ok || !created.Pong.Ok)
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
    /// render target that passes sample. None (an empty buffer) if the device refused it.
    /// </summary>
    private static Buffer CreateBuffer(int width, int height, bool hdr, string name)
    {
        try
        {
            var device = GpuInterop.Device;
            var texture = GpuInterop.Register(device.CreateTexture(new TextureDesc(width, height, hdr ? TextureFormat.Rgba16F : TextureFormat.Rgba8,
                TextureUsage.Sampled | TextureUsage.RenderTarget, Name: name)));
            device.SetTextureSampler(texture, new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.None, WrapMode.Clamp, WrapMode.Clamp));
            return new Buffer { Texture = texture, Width = width, Height = height };
        }
        catch (InvalidOperationException)
        {
            return default;
        }
    }

    /// <summary>The scene buffer's depth on devices without raylib: 24-bit, sampled by SSAO and decals; none if refused.</summary>
    private static GpuTexture CreateDepth(int width, int height)
    {
        try
        {
            return GpuInterop.Device.CreateTexture(new TextureDesc(width, height, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget,
                Name: "post scene depth"));
        }
        catch (InvalidOperationException)
        {
            return default;
        }
    }

    private static void Free(Buffers b)
    {
        if (b.Scene.Id != 0) GpuInterop.DestroyRenderTexture(b.Scene);
        else
        {
            GpuInterop.Destroy(b.SceneColor);
            GpuInterop.Destroy(b.SceneDepth);
        }
        b.Scene = default;
        b.SceneColor = b.SceneDepth = default;
        GpuInterop.Destroy(b.Ping.Texture);
        GpuInterop.Destroy(b.Pong.Texture);
        for (var i = 0; i < b.MipCount; i++) GpuInterop.Destroy(b.Mips[i].Texture);
        b.Ping = b.Pong = default;
        b.MipCount = 0;
        FreeAo(b);
    }
}
