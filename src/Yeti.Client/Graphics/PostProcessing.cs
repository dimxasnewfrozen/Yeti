using System.Numerics;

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

    /// <summary>The ACES filmic curve (Narkowicz's one-curve fit): contrasty, film-like highlights.</summary>
    Aces,

    /// <summary>
    /// Stephen Hill's fit of the ACES reference rendering and sRGB output transforms, with the AP1 colour matrices:
    /// truer hues than <see cref="Aces"/> (saturated lights desaturate towards white as they brighten).
    /// </summary>
    AcesFitted,

    /// <summary>
    /// Troy Sobotka's AgX (the common minimal fit): a gentle, wide-range curve that rolls very bright, saturated
    /// light smoothly to white without hue shifts. Suits HDR scenes with <see cref="AutoExposure"/>.
    /// </summary>
    AgX,
}

/// <summary>Glow around the bright parts of the image (see <see cref="PostProcess"/>).</summary>
/// <remarks>Create it with <c>new Bloom()</c> for the defaults; it starts disabled.</remarks>
public struct Bloom
{
    /// <summary>Whether bloom runs.</summary>
    public bool Enabled;

    /// <summary>Brightness (largest color channel, linear) above which pixels glow. Defaults to 1; lower it for LDR scenes.</summary>
    [Range(0)]
    public float Threshold;

    /// <summary>How much the glow adds to the image. Defaults to 0.6.</summary>
    [Range(0), Step(0.01)]
    public float Intensity;

    /// <summary>How far the glow spreads, as a multiplier of the blur's tap spacing (about 0.5..3). Defaults to 1.</summary>
    [Range(0), Step(0.05)]
    public float Radius;

    /// <summary>How gradually pixels start to glow below the threshold, 0 (hard cut) .. 1. Defaults to 0.5.</summary>
    [Range(0, 1)]
    public float SoftKnee;

    /// <summary>
    /// How the glow joins the image. False (the default, the original bloom): the glow is added on top, scaled by
    /// <see cref="Intensity"/>. True: the image blends towards the blurred image by <see cref="Intensity"/> (a fraction,
    /// typically 0.02..0.1), so no light is created (physically based bloom; pair it with <see cref="Threshold"/> 0 and
    /// <see cref="AutoExposure"/>).
    /// </summary>
    public bool EnergyConserving;

    /// <summary>
    /// An optional lens-dirt texture (smudges and dust, black where clean), stretched over the camera's viewport.
    /// Where the glow is bright, the dirt lights up. Default none.
    /// </summary>
    public Texture LensDirt;

    /// <summary>How brightly <see cref="LensDirt"/> lights up, as a multiple of the glow. Defaults to 1.</summary>
    [Range(0)]
    public float LensDirtIntensity;

    /// <summary>Creates disabled bloom with the defaults: threshold 1, intensity 0.6, radius 1, soft knee 0.5, additive, no lens dirt (dirt intensity 1).</summary>
    public Bloom()
    {
        Threshold = 1f;
        Intensity = 0.6f;
        Radius = 1f;
        SoftKnee = 0.5f;
        LensDirtIntensity = 1f;
    }
}

/// <summary>Exposure and the HDR-to-display curve (see <see cref="PostProcess"/>).</summary>
/// <remarks>
/// <para>Create it with <c>new ToneMapping()</c> for the defaults: no curve, exposure 1.</para>
/// <para>On 3D cameras with <see cref="LightingModel.Pbr"/> lighting, exposure and the curve work on linear HDR
/// light (the scene is decoded at the start of the post stack and encoded for the display after the curve); Classic
/// lighting and 2D cameras keep the original behaviour, the curve applied to display values. <see cref="Exposure"/>
/// multiplies <see cref="AutoExposure"/>'s exposure when both are on.</para>
/// </remarks>
public struct ToneMapping
{
    /// <summary>The curve. <see cref="ToneMapper.None"/> by default.</summary>
    public ToneMapper Mode;

    /// <summary>Linear multiplier applied before the curve. Values &lt;= 0 are treated as 1. Defaults to 1.</summary>
    [Range(0), Step(0.05)]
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
    [Range(0), Step(0.01)]
    public float Contrast;

    /// <summary>Saturation: 1 unchanged, 0 grayscale, above 1 more vivid.</summary>
    [Range(0), Step(0.01)]
    public float Saturation;

    /// <summary>Brightness multiplier: 1 unchanged.</summary>
    [Range(0), Step(0.01)]
    public float Brightness;

    /// <summary>Multiplied with the image; <see cref="Color.White"/> leaves it unchanged.</summary>
    public Color Tint;

    /// <summary>Darkening towards the corners: 0 none .. 1 strong.</summary>
    [Range(0, 1)]
    public float Vignette;

    /// <summary>How soft the vignette's edge is, 0..1. Defaults to 0.5.</summary>
    [Range(0, 1)]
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
/// <para>The occlusion fades out under fog (<see cref="Lighting.Fog"/>; it darkens the surface, not the fog in front
/// of it) and where the depth buffer can no longer resolve <see cref="Radius"/> (far away), so distant geometry
/// doesn't come back through the fog as dark, striped shapes.</para>
/// <para>Create it with <c>new Ssao()</c> for the defaults; it starts disabled.</para>
/// <para>Deprecated: use <see cref="PostProcess.AmbientOcclusion"/> with
/// <see cref="AmbientOcclusion.Method"/> = <see cref="AmbientOcclusionMethod.Ssao"/>, which runs the same SSAO. Set its
/// <see cref="AmbientOcclusion.Radius"/> explicitly to keep a look tuned here, because the defaults differ (0.5 m here,
/// 0.6 m there). This struct stays for existing scenes and code: it runs only while
/// <see cref="PostProcess.AmbientOcclusion"/> is off.</para>
/// </remarks>
[Obsolete("Use PostProcess.AmbientOcclusion with Method = AmbientOcclusionMethod.Ssao.")]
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

    /// <summary>The default <see cref="BlurSharpness"/> (the same as <see cref="AmbientOcclusion.DefaultBlurSharpness"/>).</summary>
    public const float DefaultBlurSharpness = AmbientOcclusion.DefaultBlurSharpness;
}

/// <summary>
/// Post-processing for the camera on the same entity (a <see cref="Camera2D"/> or <see cref="Camera3D"/>): the camera
/// renders into an internal HDR image (16-bit float color), then ambient occlusion (3D), depth of field (3D), bloom,
/// exposure (manual and automatic) and tone mapping, color grading and the user <see cref="Effects"/> run as full-screen
/// passes into the window (or the camera's <see cref="RenderTarget"/>).
/// </summary>
/// <remarks>
/// <para>Costs nothing while nothing is enabled: the camera then draws straight to its output as before. With any
/// effect on, the camera's viewport becomes opaque: it starts from the scene's clear color when the camera has no
/// <see cref="Camera3D.ClearColor"/>, instead of showing cameras drawn before it.</para>
/// <para>A scene can have a default for cameras without one: put it on the entity with the scene's <see cref="SceneLook"/>.
/// A camera's own always wins, also when it is not <see cref="Enabled"/>.</para>
/// <para>Create it with <c>new PostProcess()</c> (everything off but ready to enable) or an object initializer.
/// Everything is saved in scenes, <see cref="Effects"/> included (each effect's shader path and uniform values).</para>
/// </remarks>
public struct PostProcess : IComponent
{
    /// <summary>Master switch for this camera's post-processing. On by default.</summary>
    public bool Enabled;

    /// <summary>Glow around bright pixels.</summary>
    public Bloom Bloom;

    /// <summary>
    /// Deprecated screen-space ambient occlusion (3D cameras); used only while <see cref="AmbientOcclusion"/> is off. Use
    /// <see cref="AmbientOcclusion"/> with <see cref="AmbientOcclusionMethod.Ssao"/> instead.
    /// </summary>
    [Obsolete("Use PostProcess.AmbientOcclusion with Method = AmbientOcclusionMethod.Ssao.")]
    public Ssao Ssao;

    /// <summary>Ambient occlusion, GTAO by default or SSAO (3D cameras). Takes precedence over <see cref="Ssao"/>.</summary>
    public AmbientOcclusion AmbientOcclusion;

    /// <summary>Eye adaptation, an exposure that follows the scene's brightness.</summary>
    public AutoExposure AutoExposure;

    /// <summary>Depth of field (3D cameras). Off by default.</summary>
    public DepthOfField DepthOfField;

    /// <summary>Temporal anti-aliasing (3D cameras; native Vulkan and SDL3). Off by default; it runs first, in linear light.</summary>
    public TemporalAntiAliasing TemporalAntiAliasing;

    /// <summary>Screen-space reflections (3D cameras with PBR lighting; native Vulkan and SDL3). Off by default.</summary>
    public ScreenSpaceReflections ScreenSpaceReflections;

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
#pragma warning disable CS0618 // the deprecated Ssao field keeps its defaults for existing scenes and code
        Ssao = new Ssao();
#pragma warning restore CS0618
        AmbientOcclusion = new AmbientOcclusion();
        AutoExposure = new AutoExposure();
        DepthOfField = new DepthOfField();
        TemporalAntiAliasing = new TemporalAntiAliasing();
        ScreenSpaceReflections = new ScreenSpaceReflections();
        ToneMapping = new ToneMapping();
        ColorGrading = new ColorGrading();
    }
}

