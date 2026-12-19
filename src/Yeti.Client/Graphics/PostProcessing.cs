using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using RlColor = Raylib_cs.Color;
using RlRenderTexture = Raylib_cs.RenderTexture2D;
using RlShader = Raylib_cs.Shader;
using RlTexture = Raylib_cs.Texture2D;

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
internal sealed unsafe class PostProcessor(Shaders shaders, Textures textures, Time time)
{
    // Uniform locations by (program, name): looked up once, so applying effects allocates nothing per frame.
    private readonly Dictionary<(uint Program, string Name), int> _locations = new();

    /// <summary>Forgets a freed program's uniform locations.</summary>
    public void Forget(uint program)
    {
        foreach (var key in _locations.Keys)
            if (key.Program == program) _locations.Remove(key);
    }

    private const int MaxMips = 6;
    private const int EvictAfterFrames = 300;

    private sealed class Buffers
    {
        public int Width, Height, LastUsed;
        public RlRenderTexture Scene, Ping, Pong;
        public readonly RlRenderTexture[] Mips = new RlRenderTexture[MaxMips];
        public int MipCount;

        // SSAO (M18): the occlusion and the blur's other half, made on first use, at full or half size.
        public RlRenderTexture AoA, AoB;
        public bool AoHalf;
    }

    private readonly List<Buffers> _pool = [];
    private Buffers? _current;
    private int _frame;
    private bool _loaded, _failed;
    // The last buffer size the GPU refused; retried once the size changes (a resize, another camera's viewport).
    private int _failedWidth, _failedHeight;
    private RlShader _down, _up, _final, _ssao, _ssaoBlur;
    private bool _ssaoOk;
    private RlTexture _noise;
    private Yeti.Backend.GpuTexture _noiseTexture;
    private readonly Vector3[] _kernel = new Vector3[SsaoKernel.MaxSamples];
    private int _locAoTex, _locAoEnabled, _locSsaoNoise, _locSsaoKernel, _locSsaoCount, _locSsaoProjection, _locSsaoInvProjection,
        _locSsaoViewRect, _locSsaoTexel, _locSsaoNoiseScale, _locSsaoRadius, _locSsaoBias, _locSsaoIntensity, _locBlurDepth,
        _locBlurDirection, _locBlurInvProjection, _locBlurViewRect, _locBlurSharpness;
    private RlTexture _aoComposite; // the occlusion the composite pass multiplies in, while it runs
    private RenderSurface _sceneSurface;
    private int _locDownTexel, _locDownPrefilter, _locDownThreshold, _locDownKnee, _locUpTexel, _locUpRadius;
    private int _locBloomTex, _locBloomEnabled, _locBloomIntensity, _locExposure, _locToneMapper, _locGrading, _locContrast,
        _locSaturation, _locBrightness, _locTint, _locVignette, _locVignetteSmoothness, _locViewRect;

    public void Load(ILogger log)
    {
        var vert = LitShader.ReadResource("post.vert");
        _down = Raylib.LoadShaderFromMemory(vert, LitShader.ReadResource("bloom_down.frag"));
        _up = Raylib.LoadShaderFromMemory(vert, LitShader.ReadResource("bloom_up.frag"));
        _final = Raylib.LoadShaderFromMemory(vert, LitShader.ReadResource("post_final.frag"));
        var def = Rlgl.GetShaderIdDefault();
        if (_down.Id == def || _up.Id == def || _final.Id == def || _down.Id == 0 || _up.Id == 0 || _final.Id == 0)
        {
            log.LogWarning("The built-in post-processing shaders failed to compile; PostProcess is ignored.");
            _failed = true;
        }
        _locDownTexel = Raylib.GetShaderLocation(_down, "texelSize");
        _locDownPrefilter = Raylib.GetShaderLocation(_down, "prefilter");
        _locDownThreshold = Raylib.GetShaderLocation(_down, "threshold");
        _locDownKnee = Raylib.GetShaderLocation(_down, "knee");
        _locUpTexel = Raylib.GetShaderLocation(_up, "texelSize");
        _locUpRadius = Raylib.GetShaderLocation(_up, "radius");
        _locBloomTex = Raylib.GetShaderLocation(_final, "bloomTex");
        _locBloomEnabled = Raylib.GetShaderLocation(_final, "bloomEnabled");
        _locBloomIntensity = Raylib.GetShaderLocation(_final, "bloomIntensity");
        _locExposure = Raylib.GetShaderLocation(_final, "exposure");
        _locToneMapper = Raylib.GetShaderLocation(_final, "toneMapper");
        _locGrading = Raylib.GetShaderLocation(_final, "grading");
        _locContrast = Raylib.GetShaderLocation(_final, "contrast");
        _locSaturation = Raylib.GetShaderLocation(_final, "saturation");
        _locBrightness = Raylib.GetShaderLocation(_final, "brightness");
        _locTint = Raylib.GetShaderLocation(_final, "tint");
        _locVignette = Raylib.GetShaderLocation(_final, "vignette");
        _locVignetteSmoothness = Raylib.GetShaderLocation(_final, "vignetteSmoothness");
        _locViewRect = Raylib.GetShaderLocation(_final, "viewRect");
        _locAoTex = Raylib.GetShaderLocation(_final, "aoTex");
        _locAoEnabled = Raylib.GetShaderLocation(_final, "aoEnabled");
        LoadSsao(vert, log);
        _loaded = true;
    }

    private void LoadSsao(string vert, ILogger log)
    {
        _ssao = Raylib.LoadShaderFromMemory(vert, LitShader.ReadResource("ssao.frag"));
        _ssaoBlur = Raylib.LoadShaderFromMemory(vert, LitShader.ReadResource("ssao_blur.frag"));
        var def = Rlgl.GetShaderIdDefault();
        _ssaoOk = _ssao.Id != 0 && _ssao.Id != def && _ssaoBlur.Id != 0 && _ssaoBlur.Id != def;
        if (!_ssaoOk)
        {
            log.LogWarning("The built-in SSAO shaders failed to compile; Ssao is ignored.");
            return;
        }
        _locSsaoNoise = Raylib.GetShaderLocation(_ssao, "noiseTex");
        _locSsaoKernel = Raylib.GetShaderLocation(_ssao, "kernel");
        _locSsaoCount = Raylib.GetShaderLocation(_ssao, "sampleCount");
        _locSsaoProjection = Raylib.GetShaderLocation(_ssao, "projection");
        _locSsaoInvProjection = Raylib.GetShaderLocation(_ssao, "invProjection");
        _locSsaoViewRect = Raylib.GetShaderLocation(_ssao, "viewRect");
        _locSsaoTexel = Raylib.GetShaderLocation(_ssao, "depthTexel");
        _locSsaoNoiseScale = Raylib.GetShaderLocation(_ssao, "noiseScale");
        _locSsaoRadius = Raylib.GetShaderLocation(_ssao, "radius");
        _locSsaoBias = Raylib.GetShaderLocation(_ssao, "bias");
        _locSsaoIntensity = Raylib.GetShaderLocation(_ssao, "intensity");
        _locBlurDepth = Raylib.GetShaderLocation(_ssaoBlur, "depthTex");
        _locBlurDirection = Raylib.GetShaderLocation(_ssaoBlur, "direction");
        _locBlurInvProjection = Raylib.GetShaderLocation(_ssaoBlur, "invProjection");
        _locBlurViewRect = Raylib.GetShaderLocation(_ssaoBlur, "viewRect");
        _locBlurSharpness = Raylib.GetShaderLocation(_ssaoBlur, "sharpness");

        SsaoKernel.Generate(_kernel, SsaoKernel.Seed);
        fixed (Vector3* k = _kernel) Raylib.SetShaderValueV(_ssao, _locSsaoKernel, k, ShaderUniformDataType.Vec3, _kernel.Length);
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
        _noiseTexture = GpuInterop.CreateTexture(SsaoKernel.NoiseSize, SsaoKernel.NoiseSize, Yeti.Backend.TextureFormat.Rgba8, pixels,
            new Yeti.Backend.SamplerDesc(Yeti.Backend.Filter.Nearest, Yeti.Backend.Filter.Nearest), name: "ssao noise");
        _noise = GpuInterop.AsRaylib(_noiseTexture);
    }

    public void Unload()
    {
        foreach (var b in _pool) Free(b);
        _pool.Clear();
        if (!_loaded) return;
        var def = Rlgl.GetShaderIdDefault();
        if (_down.Id != 0 && _down.Id != def) Raylib.UnloadShader(_down);
        if (_up.Id != 0 && _up.Id != def) Raylib.UnloadShader(_up);
        if (_final.Id != 0 && _final.Id != def) Raylib.UnloadShader(_final);
        if (_ssaoOk)
        {
            Raylib.UnloadShader(_ssao);
            Raylib.UnloadShader(_ssaoBlur);
            GpuInterop.Destroy(_noiseTexture);
            _noiseTexture = default;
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
            if (e.Enabled && shaders.TryGetNative(e.Shader.Id, out _)) n++;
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
    /// Starts rendering a camera into the HDR scene buffer for <paramref name="output"/>, cleared to
    /// <paramref name="background"/>. False if the buffer can't be made (the camera then draws straight to its output).
    /// </summary>
    public bool Begin(in RenderSurface output, Color background, out RenderSurface scene)
    {
        scene = default;
        var buffers = Acquire(output.PixelWidth, output.PixelHeight);
        if (buffers == null) return false;
        _current = buffers;
        scene = RenderSurface.Target(buffers.Width, buffers.Height, output.Width, output.Height);
        _sceneSurface = scene;
        scene.Begin(buffers.Scene);
        Raylib.ClearBackground(background.ToRaylib());
        return true;
    }

    /// <summary>
    /// Ends <see cref="Begin"/>: runs the passes and writes the camera's viewport into <paramref name="output"/> (the
    /// window, or <paramref name="outputTarget"/> when off-screen).
    /// </summary>
    public void End(in PostProcess p, in RenderSurface output, in RlRenderTexture outputTarget, in CameraView view)
    {
        RenderSurface.End();
        var b = _current!;
        _current = null;

        // The viewport inside the scene buffer, in pixels and in uv.
        var s = output.Scale;
        var src = new Rectangle(view.ViewportX * s, view.ViewportY * s, view.ViewportWidth * s, view.ViewportHeight * s);
        var viewRect = new Vector4(src.X / b.Width, src.Y / b.Height, src.Width / b.Width, src.Height / b.Height);

        _aoComposite = view.Is3D && SsaoActive(p.Ssao) ? RunSsao(p.Ssao, b, view, viewRect) : default;
        var bloom = p.Bloom.Enabled && p.Bloom.Intensity > 0 && b.MipCount > 0;
        if (bloom) RunBloom(p.Bloom, b);

        var effects = CountEffects(p.Effects);
        // Composite pass: into the output, or into Ping when user effects follow.
        Raylib.BeginShaderMode(_final);
        SetFinalUniforms(p, bloom ? b.Mips[0].Texture : default, viewRect);
        if (effects == 0)
        {
            ToOutput(b.Scene.Texture, src, output, outputTarget, view, bloomTexture: bloom ? b.Mips[0].Texture : default);
        }
        else
        {
            Pass(b.Scene.Texture, b.Ping, bloom ? b.Mips[0].Texture : default);
        }
        Raylib.EndShaderMode();
        _aoComposite = default;
        if (effects == 0) return;

        // User effects, ping-ponging; the last one writes the output.
        var source = b.Ping;
        var spare = b.Pong;
        var done = 0;
        foreach (ref readonly var e in p.Effects.AsSpan())
        {
            if (!e.Enabled || !shaders.TryGetNative(e.Shader.Id, out var native)) continue;
            done++;
            Raylib.BeginShaderMode(native);
            Apply(native, e.Uniforms, new Vector2(b.Width, b.Height), (float)time.Elapsed);
            if (done == effects)
            {
                ToOutput(source.Texture, src, output, outputTarget, view, default);
                Raylib.EndShaderMode();
                break;
            }
            Pass(source.Texture, spare, default);
            Raylib.EndShaderMode();
            (source, spare) = (spare, source);
        }
    }

    private int Location(RlShader native, string name)
    {
        if (_locations.TryGetValue((native.Id, name), out var location)) return location;
        location = Raylib.GetShaderLocation(native, name);
        _locations[(native.Id, name)] = location;
        return location;
    }

    /// <summary>Uploads an effect's uniforms plus <c>resolution</c> and <c>time</c> to its program (bound with BeginShaderMode).</summary>
    private void Apply(RlShader native, in MaterialUniforms uniforms, Vector2 resolution, float seconds)
    {
        var loc = Location(native, "resolution");
        if (loc >= 0) Raylib.SetShaderValue(native, loc, &resolution, ShaderUniformDataType.Vec2);
        loc = Location(native, "time");
        if (loc >= 0) Raylib.SetShaderValue(native, loc, &seconds, ShaderUniformDataType.Float);
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
        {
            var u = uniforms[i];
            if (string.IsNullOrEmpty(u.Name) || u.Kind == MaterialUniformKind.None) continue;
            loc = Location(native, u.Name);
            if (loc < 0) continue;
            var v = u.Value;
            switch (u.Kind)
            {
                case MaterialUniformKind.Float: Raylib.SetShaderValue(native, loc, &v, ShaderUniformDataType.Float); break;
                case MaterialUniformKind.Vec2: Raylib.SetShaderValue(native, loc, &v, ShaderUniformDataType.Vec2); break;
                case MaterialUniformKind.Vec3: Raylib.SetShaderValue(native, loc, &v, ShaderUniformDataType.Vec3); break;
                case MaterialUniformKind.Vec4: Raylib.SetShaderValue(native, loc, &v, ShaderUniformDataType.Vec4); break;
                case MaterialUniformKind.Int:
                {
                    var n = (int)v.X;
                    Raylib.SetShaderValue(native, loc, &n, ShaderUniformDataType.Int);
                    break;
                }
                case MaterialUniformKind.Texture:
                    var texture = textures.Resolve(u.Texture.Id);
                    if (texture.Id != 0) Raylib.SetShaderValueTexture(native, loc, texture); // bound to a free unit at the draw
                    break;
            }
        }
    }

    private void SetFinalUniforms(in PostProcess p, RlTexture bloomTexture, Vector4 viewRect)
    {
        var bloomOn = bloomTexture.Id != 0 ? 1 : 0;
        var intensity = p.Bloom.Intensity;
        var exposure = p.ToneMapping.Exposure > 0 && float.IsFinite(p.ToneMapping.Exposure) ? p.ToneMapping.Exposure : 1f;
        var mapper = (int)p.ToneMapping.Mode;
        ref readonly var g = ref p.ColorGrading;
        var grading = g.Enabled ? 1 : 0;
        float contrast = g.Contrast, saturation = g.Saturation, brightness = g.Brightness;
        var tint = new Vector3(g.Tint.R, g.Tint.G, g.Tint.B) / 255f;
        float vignette = Math.Clamp(g.Vignette, 0f, 1f), smooth = Math.Clamp(g.VignetteSmoothness, 0f, 1f);
        Raylib.SetShaderValue(_final, _locBloomEnabled, &bloomOn, ShaderUniformDataType.Int);
        Raylib.SetShaderValue(_final, _locBloomIntensity, &intensity, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_final, _locExposure, &exposure, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_final, _locToneMapper, &mapper, ShaderUniformDataType.Int);
        Raylib.SetShaderValue(_final, _locGrading, &grading, ShaderUniformDataType.Int);
        Raylib.SetShaderValue(_final, _locContrast, &contrast, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_final, _locSaturation, &saturation, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_final, _locBrightness, &brightness, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_final, _locTint, &tint, ShaderUniformDataType.Vec3);
        Raylib.SetShaderValue(_final, _locVignette, &vignette, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_final, _locVignetteSmoothness, &smooth, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_final, _locViewRect, &viewRect, ShaderUniformDataType.Vec4);
        var ao = _aoComposite.Id != 0 ? 1 : 0;
        Raylib.SetShaderValue(_final, _locAoEnabled, &ao, ShaderUniformDataType.Int);
    }

    private bool SsaoActive(in Ssao ssao) => _ssaoOk && ssao.Enabled && ssao.Intensity > 0 && ssao.Radius > 0;

    /// <summary>
    /// SSAO for the camera drawn into <paramref name="b"/>: the occlusion pass from the scene depth (full or half size),
    /// then the bilateral blur both ways. Returns the occlusion texture, or none if the buffers can't be made.
    /// </summary>
    private RlTexture RunSsao(in Ssao ssao, Buffers b, in CameraView view, Vector4 viewRect)
    {
        var depth = b.Scene.Depth;
        if (depth.Id == 0 || !EnsureAo(b, ssao.HalfResolution)) return default;
        var projection = _sceneSurface.Projection(view.Projection); // as drawn: Y flipped
        Matrix4x4.Invert(projection, out var inverse);
        var count = Math.Clamp(ssao.Samples, 4, SsaoKernel.MaxSamples);
        var radius = Math.Clamp(ssao.Radius, 0.01f, 100f);
        var bias = float.IsFinite(ssao.Bias) ? MathF.Max(0f, ssao.Bias) : 0.025f;
        var intensity = Math.Clamp(ssao.Intensity, 0f, 4f);
        int w = b.AoA.Texture.Width, h = b.AoA.Texture.Height;
        var texel = new Vector2(1f / b.Width, 1f / b.Height);
        var noiseScale = new Vector2(w / (float)SsaoKernel.NoiseSize, h / (float)SsaoKernel.NoiseSize);

        Raylib.BeginShaderMode(_ssao);
        Raylib.SetShaderValueMatrix(_ssao, _locSsaoProjection, Matrix4x4.Transpose(projection));
        Raylib.SetShaderValueMatrix(_ssao, _locSsaoInvProjection, Matrix4x4.Transpose(inverse));
        Raylib.SetShaderValue(_ssao, _locSsaoCount, &count, ShaderUniformDataType.Int);
        Raylib.SetShaderValue(_ssao, _locSsaoViewRect, &viewRect, ShaderUniformDataType.Vec4);
        Raylib.SetShaderValue(_ssao, _locSsaoTexel, &texel, ShaderUniformDataType.Vec2);
        Raylib.SetShaderValue(_ssao, _locSsaoNoiseScale, &noiseScale, ShaderUniformDataType.Vec2);
        Raylib.SetShaderValue(_ssao, _locSsaoRadius, &radius, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_ssao, _locSsaoBias, &bias, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_ssao, _locSsaoIntensity, &intensity, ShaderUniformDataType.Float);
        PassWith(depth, b.AoA, _ssao, _locSsaoNoise, _noise);
        Raylib.EndShaderMode();
        if (!ssao.Blur) return b.AoA.Texture;

        Raylib.BeginShaderMode(_ssaoBlur);
        var sharpness = float.IsFinite(ssao.BlurSharpness) && ssao.BlurSharpness > 0f ? ssao.BlurSharpness : Ssao.DefaultBlurSharpness;
        Raylib.SetShaderValueMatrix(_ssaoBlur, _locBlurInvProjection, Matrix4x4.Transpose(inverse));
        Raylib.SetShaderValue(_ssaoBlur, _locBlurViewRect, &viewRect, ShaderUniformDataType.Vec4);
        Raylib.SetShaderValue(_ssaoBlur, _locBlurSharpness, &sharpness, ShaderUniformDataType.Float);
        var horizontal = new Vector2(1f / w, 0f);
        Raylib.SetShaderValue(_ssaoBlur, _locBlurDirection, &horizontal, ShaderUniformDataType.Vec2);
        PassWith(b.AoA.Texture, b.AoB, _ssaoBlur, _locBlurDepth, depth);
        var vertical = new Vector2(0f, 1f / h);
        Raylib.SetShaderValue(_ssaoBlur, _locBlurDirection, &vertical, ShaderUniformDataType.Vec2);
        PassWith(b.AoB.Texture, b.AoA, _ssaoBlur, _locBlurDepth, depth);
        Raylib.EndShaderMode();
        return b.AoA.Texture;
    }

    private static bool EnsureAo(Buffers b, bool half)
    {
        if (b.AoA.Id != 0 && b.AoHalf == half) return true;
        FreeAo(b);
        int w = half ? Math.Max(1, b.Width / 2) : b.Width, h = half ? Math.Max(1, b.Height / 2) : b.Height;
        b.AoA = RenderSurface.CreateBuffer(w, h, hdr: false, depth: false);
        b.AoB = RenderSurface.CreateBuffer(w, h, hdr: false, depth: false);
        b.AoHalf = half;
        if (b.AoA.Id != 0 && b.AoB.Id != 0) return true;
        FreeAo(b);
        return false;
    }

    private static void FreeAo(Buffers b)
    {
        if (b.AoA.Id != 0) GpuInterop.DestroyRenderTexture(b.AoA);
        if (b.AoB.Id != 0) GpuInterop.DestroyRenderTexture(b.AoB);
        b.AoA = b.AoB = default;
    }

    /// <summary>Draws <paramref name="source"/> over <paramref name="target"/> with <paramref name="shader"/> (active) and one extra sampler bound.</summary>
    private static void PassWith(RlTexture source, in RlRenderTexture target, RlShader shader, int location, RlTexture extra)
    {
        int w = target.Texture.Width, h = target.Texture.Height;
        var surface = RenderSurface.Target(w, h, w, h);
        surface.Begin(target);
        if (location >= 0 && extra.Id != 0) Raylib.SetShaderValueTexture(shader, location, extra); // after Begin: its flush resets sampler slots
        Rlgl.DisableColorBlend();
        Raylib.DrawTexturePro(source, new Rectangle(0, 0, source.Width, source.Height), new Rectangle(0, 0, w, h), Vector2.Zero, 0f, RlColor.White);
        Rlgl.DrawRenderBatchActive();
        Rlgl.EnableColorBlend();
        RenderSurface.End();
    }

    /// <summary>Dual-filter bloom: a thresholded 13-tap downsample chain, then tent upsamples added back up the chain into mip 0.</summary>
    private void RunBloom(in Bloom bloom, Buffers b)
    {
        var threshold = MathF.Max(0f, bloom.Threshold);
        var knee = MathF.Max(threshold * Math.Clamp(bloom.SoftKnee, 0f, 1f), 1e-5f);
        var radius = Math.Clamp(float.IsFinite(bloom.Radius) ? bloom.Radius : 1f, 0.1f, 8f);

        Raylib.BeginShaderMode(_down);
        var source = b.Scene.Texture;
        for (var i = 0; i < b.MipCount; i++)
        {
            var texel = new Vector2(1f / source.Width, 1f / source.Height);
            var prefilter = i == 0 ? 1 : 0;
            Raylib.SetShaderValue(_down, _locDownTexel, &texel, ShaderUniformDataType.Vec2);
            Raylib.SetShaderValue(_down, _locDownPrefilter, &prefilter, ShaderUniformDataType.Int);
            Raylib.SetShaderValue(_down, _locDownThreshold, &threshold, ShaderUniformDataType.Float);
            Raylib.SetShaderValue(_down, _locDownKnee, &knee, ShaderUniformDataType.Float);
            Pass(source, b.Mips[i], default);
            source = b.Mips[i].Texture;
        }
        Raylib.EndShaderMode();

        Raylib.BeginShaderMode(_up);
        for (var i = b.MipCount - 1; i > 0; i--)
        {
            var small = b.Mips[i].Texture;
            var texel = new Vector2(1f / small.Width, 1f / small.Height);
            Raylib.SetShaderValue(_up, _locUpTexel, &texel, ShaderUniformDataType.Vec2);
            Raylib.SetShaderValue(_up, _locUpRadius, &radius, ShaderUniformDataType.Float);
            Pass(small, b.Mips[i - 1], default, additive: true);
        }
        Raylib.EndShaderMode();
    }

    /// <summary>Draws <paramref name="source"/> over the whole of <paramref name="target"/> with the current shader.</summary>
    private void Pass(RlTexture source, in RlRenderTexture target, RlTexture bloomTexture, bool additive = false)
    {
        int w = target.Texture.Width, h = target.Texture.Height;
        var surface = RenderSurface.Target(w, h, w, h);
        surface.Begin(target);
        if (bloomTexture.Id != 0) Raylib.SetShaderValueTexture(_final, _locBloomTex, bloomTexture);
        if (_aoComposite.Id != 0) Raylib.SetShaderValueTexture(_final, _locAoTex, _aoComposite);
        if (additive) Raylib.BeginBlendMode(BlendMode.Additive);
        else Rlgl.DisableColorBlend();
        Raylib.DrawTexturePro(source, new Rectangle(0, 0, source.Width, source.Height), new Rectangle(0, 0, w, h),
            Vector2.Zero, 0f, RlColor.White);
        Rlgl.DrawRenderBatchActive();
        if (additive) Raylib.EndBlendMode();
        else Rlgl.EnableColorBlend();
        RenderSurface.End();
    }

    /// <summary>Draws the <paramref name="source"/> rectangle into the camera's viewport on the output, with the current shader.</summary>
    private void ToOutput(RlTexture source, Rectangle sourceRect, in RenderSurface output, in RlRenderTexture outputTarget,
        in CameraView view, RlTexture bloomTexture)
    {
        if (output.Offscreen) output.Begin(outputTarget);
        if (bloomTexture.Id != 0) Raylib.SetShaderValueTexture(_final, _locBloomTex, bloomTexture);
        if (_aoComposite.Id != 0) Raylib.SetShaderValueTexture(_final, _locAoTex, _aoComposite);
        Raylib.DrawTexturePro(source, sourceRect,
            new Rectangle(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight), Vector2.Zero, 0f, RlColor.White);
        Rlgl.DrawRenderBatchActive();
        if (output.Offscreen) RenderSurface.End();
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
        created.Scene = RenderSurface.CreateBuffer(width, height, hdr: true, depth: true, depthTexture: true); // sampled by SSAO and decals
        created.Ping = RenderSurface.CreateBuffer(width, height, hdr: true, depth: false);
        created.Pong = RenderSurface.CreateBuffer(width, height, hdr: true, depth: false);
        int w = width, h = height;
        for (var i = 0; i < MaxMips; i++)
        {
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
            if (Math.Min(w, h) < 4) break;
            created.Mips[i] = RenderSurface.CreateBuffer(w, h, hdr: true, depth: false);
            if (created.Mips[i].Id == 0) break;
            created.MipCount++;
        }
        if (created.Scene.Id == 0 || created.Ping.Id == 0 || created.Pong.Id == 0)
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

    private static void Free(Buffers b)
    {
        if (b.Scene.Id != 0) GpuInterop.DestroyRenderTexture(b.Scene);
        if (b.Ping.Id != 0) GpuInterop.DestroyRenderTexture(b.Ping);
        if (b.Pong.Id != 0) GpuInterop.DestroyRenderTexture(b.Pong);
        for (var i = 0; i < b.MipCount; i++) GpuInterop.DestroyRenderTexture(b.Mips[i]);
        b.MipCount = 0;
        FreeAo(b);
    }
}
