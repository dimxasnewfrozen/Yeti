namespace Yeti.Graphics;

/// <summary>
/// Temporal anti-aliasing for a 3D camera (see <see cref="PostProcess"/>): each frame the projection is
/// shifted by a sub-pixel offset (a Halton(2,3) sequence), and a resolve pass blends the frame with the history of the
/// frames before it, reprojected with the camera's motion and the motion vectors the surfaces write. Edges, thin grass
/// and specular sparkle settle into a stable, anti-aliased image; a sharpening pass then restores the detail the blend
/// softens. To stay crisp, the history is read with a Catmull-Rom filter, textures take a negative mip bias
/// (<see cref="MipBias"/>), the history is short and the sharpening strong.
/// </summary>
/// <remarks>
/// <para><b>Backends.</b> Native Vulkan and SDL3 (it needs compute). On the raylib backend a
/// camera that enables it logs one warning and keeps its usual anti-aliasing. It runs in linear HDR light, first in the
/// post stack (before exposure, depth of field and bloom), so everything after it sees the stable image. The camera's ambient
/// occlusion darkens the frame as the resolve reads it, so the edges it draws are anti-aliased too (exposure still
/// meters the scene without it). The quality tier may cap it (<see cref="RenderQuality.Taa"/>: Medium and up among the default tiers).</para>
/// <para><b>MSAA.</b> A camera with post-processing draws into a single-sampled HDR buffer, so the window's MSAA never
/// applied to it: with TAA on, the camera's anti-aliasing is TAA alone.</para>
/// <para><b>Motion.</b> The camera's motion comes from the depth buffer. Meshes, models and skinned models drawn one by
/// one also write their own motion (last frame's transform, and last frame's bones), which needs their entity seen the
/// frame before; instanced batches, GPU particles, decals, terrain and the sky move with the camera only, and GPU
/// foliage adds last frame's wind. Transparent surfaces and particles write no motion of their own and some ghosting
/// behind fast ones is accepted (the variance clipping bounds it; there is no reactive mask). Teleports: see
/// <see cref="MotionVectors"/>.</para>
/// <para><b>History.</b> One history per camera, reset when the camera's buffer changes size, when it jumps further than
/// <see cref="CutDistance"/> or turns more than <see cref="CutAngle"/> in a frame (a cut), and with
/// <see cref="MotionVectors.ResetHistory"/>.</para>
/// <para><b>Temporal upscaling.</b> With a <see cref="RenderScale"/> below 1 (the camera's, or the quality's
/// <see cref="RenderQuality.RenderScale"/>) the camera renders its 3D scene at that fraction of its output size and the
/// resolve reconstructs the output: each output pixel gathers the 3x3 jittered render samples around it, weighted by
/// their distance to its centre (a Blackman-Harris-like Gaussian), and blends them with the output-size history read
/// with Catmull-Rom, with the same clipping and rejection; the sharpening then runs at the output size. At render size:
/// the scene and everything it reads or writes (depth, motion vectors, the surface G-buffer, decals, contact-shadow depth,
/// the shading-rate image, the Hi-Z and meshlet occlusion, foliage blade widening), the <see cref="RenderStage.BeforePostProcess"/>
/// hooks, the ambient occlusion (GTAO, SSAO, ray traced) and the reflections (SSR, ray traced). At output size: the TAA
/// history and resolve, the sharpening, then exposure, depth of field, bloom, the composite, user effects,
/// <see cref="RenderStage.AfterPostProcess"/> hooks, and all 2D, text and UI. The texture mip bias adds log2 of the
/// scale (<see cref="MipBias"/>) and the jitter sequence grows (<see cref="JitterSamples"/>). The GL backend has no TAA,
/// so it renders at the output size.</para>
/// <para>Create it with <c>new TemporalAntiAliasing()</c> for the defaults; it starts disabled.</para>
/// </remarks>
public struct TemporalAntiAliasing
{
    /// <summary>Whether this camera resolves with temporal anti-aliasing. Off by default; a camera opts in (and out) here.</summary>
    public bool Enabled;

    /// <summary>Scales the sub-pixel jitter: 1 spans a whole pixel (offsets in -0.5..0.5), 0 turns it off. Defaults to 1.</summary>
    public float JitterScale;

    /// <summary>
    /// How many offsets the Halton(2,3) sequence cycles through, 1..64. Defaults to 8. With temporal upscaling it is
    /// multiplied by the square of the upscale ratio (output / render size), so every output pixel still gets samples near
    /// its centre: 8 becomes 14 at 0.77, 18 at 0.67 and 32 at 0.5.
    /// </summary>
    [Range(1, 64)]
    public int JitterSamples;

    /// <summary>The history's weight where this frame disagrees with it most (more responsive, less smooth), 0..1. Defaults to <see cref="DefaultFeedbackMin"/>.</summary>
    [Range(0, 1)]
    public float FeedbackMin;

    /// <summary>The history's weight where they agree (steadier, slower to react), 0..1. Defaults to <see cref="DefaultFeedbackMax"/>.</summary>
    [Range(0, 1)]
    public float FeedbackMax;

    /// <summary>The default <see cref="FeedbackMin"/>: 0.82 (0.88 before).</summary>
    public const float DefaultFeedbackMin = 0.82f;

    /// <summary>
    /// The default <see cref="FeedbackMax"/>: 0.95 (0.97 before). A shorter history keeps detail under motion;
    /// the Catmull-Rom history fetch and the variance clipping keep still grass as calm as before.
    /// </summary>
    public const float DefaultFeedbackMax = 0.95f;

    /// <summary>
    /// The size of the box the history is clipped into, in standard deviations of the 3x3 neighbourhood's colour (YCoCg):
    /// smaller rejects more history (less ghosting, more flicker). Defaults to 1.
    /// </summary>
    public float VarianceClip;

    /// <summary>The motion, in pixels per frame, at which the history's weight is halved (moving surfaces keep less of it). Defaults to <see cref="DefaultMotionRejection"/>.</summary>
    [Unit(FieldUnit.Pixels)]
    public float MotionRejection;

    /// <summary>The default <see cref="MotionRejection"/>: 16 pixels per frame (24 before).</summary>
    public const float DefaultMotionRejection = 16f;

    /// <summary>
    /// The contrast-adaptive sharpening after the resolve (AMD's CAS on the 3x3 neighbourhood: strongest on low-contrast
    /// detail, none on edges at full contrast, so no halos), 0 (none) to 1. Defaults to <see cref="DefaultSharpness"/>.
    /// </summary>
    public float Sharpness;

    /// <summary>The default <see cref="Sharpness"/>: 0.75 (0.25 before, with a weaker, cross-only CAS).</summary>
    public const float DefaultSharpness = 0.75f;

    /// <summary>
    /// The texture mip bias while this camera resolves with TAA: textures sample finer mip levels, whose extra
    /// detail the jitter averages instead of letting it shimmer. Negative is sharper; 0 turns it off; at most 4 levels
    /// either way. It applies to mipmapped, tiling textures (materials, terrain layers, imported models: the samplers
    /// <see cref="RenderQuality.Anisotropy"/> reaches), from the frame after TAA turns on until the frame after it turns
    /// off. With several TAA cameras the most negative wins. A camera that renders below its output size
    /// (<see cref="RenderScale"/>) adds log2(render / output) to it: -2 at a scale of 0.5. The sum is rounded to 1/8 level. Defaults to <see cref="DefaultMipBias"/>.
    /// </summary>
    public float MipBias;

    /// <summary>The default <see cref="MipBias"/>: -1 level.</summary>
    public const float DefaultMipBias = -1f;

    /// <summary>
    /// Temporal upscaling (TAAU): the fraction of the output's width and height the camera renders its 3D
    /// scene at, which the resolve reconstructs to the output from the jittered frames. 1 renders at the output size
    /// (plain TAA); 0 (the default) follows the quality's <see cref="RenderQuality.RenderScale"/> (the tier's, or the
    /// player's <see cref="GraphicsSettings.RenderScale"/>; 1 unless a game or player picks another). Clamped to
    /// <see cref="MinRenderScale"/>..1. Presets: <see cref="QualityScale"/>, <see cref="BalancedScale"/>,
    /// <see cref="PerformanceScale"/>. Only while TAA runs (native Vulkan and SDL3); see the remarks of
    /// <see cref="TemporalAntiAliasing"/> for which passes run at which size. Meant to be set, not animated: every new size
    /// allocates the camera's buffers again and restarts its history, so don't change it every frame (dynamic resolution).
    /// </summary>
    public float RenderScale;

    /// <summary>The "quality" upscaling preset for <see cref="RenderScale"/>: 0.77 (1.3× each way).</summary>
    public const float QualityScale = 0.77f;

    /// <summary>The "balanced" upscaling preset for <see cref="RenderScale"/>: 0.67 (1.5× each way).</summary>
    public const float BalancedScale = 0.67f;

    /// <summary>The "performance" upscaling preset for <see cref="RenderScale"/>: 0.5 (2× each way, a quarter of the pixels).</summary>
    public const float PerformanceScale = 0.5f;

    /// <summary>The smallest <see cref="RenderScale"/>: 0.25.</summary>
    public const float MinRenderScale = 0.25f;

    /// <summary>A camera that moves further than this in one frame (m) has cut: its history starts again. Defaults to 10.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float CutDistance;

    /// <summary>A camera that turns more than this in one frame (degrees) has cut: its history starts again. Defaults to 45.</summary>
    [Range(0), Unit(FieldUnit.Degrees)]
    public float CutAngle;

    /// <summary>Creates disabled TAA with the defaults (see each field).</summary>
    public TemporalAntiAliasing()
    {
        JitterScale = 1f;
        JitterSamples = 8;
        FeedbackMin = DefaultFeedbackMin;
        FeedbackMax = DefaultFeedbackMax;
        VarianceClip = 1f;
        MotionRejection = DefaultMotionRejection;
        Sharpness = DefaultSharpness;
        MipBias = DefaultMipBias;
        CutDistance = 10f;
        CutAngle = 45f;
    }
}

/// <summary>The resolution <see cref="ScreenSpaceReflections"/> traces at.</summary>
public enum SsrResolution
{
    /// <summary>The quality tier decides (<see cref="RenderQuality.SsrFullResolution"/>: full on Ultra, half below). The default.</summary>
    Auto,

    /// <summary>Half the width and height (a quarter of the rays).</summary>
    Half,

    /// <summary>One ray per pixel.</summary>
    Full,
}

/// <summary>
/// Screen-space reflections for a 3D camera (see <see cref="PostProcess"/>): each reflective pixel traces
/// its mirror ray through a hierarchical depth pyramid of the frame (Hi-Z) and takes the colour where it hits. Where
/// the ray finds nothing on screen, leaves it near an edge, or the surface is rough, the reflection fades to the
/// reflection probes and the sky's image-based light, which the lit shader keeps.
/// </summary>
/// <remarks>
/// <para><b>Backends.</b> Native Vulkan and SDL3 (a compute trace). On raylib a camera that enables it logs one warning. The
/// quality tier caps it (<see cref="RenderQuality.Ssr"/>: High and up among the default tiers) and picks the resolution
/// in <see cref="SsrResolution.Auto"/>.</para>
/// <para><b>How it joins the lighting.</b> The camera's PBR surfaces write their normal and roughness to a small G-buffer
/// next to the motion vectors; after the frame, the trace writes the reflected colour and a confidence, and the next
/// frame's lit shader blends it into its reflections (at where each surface was, so it follows motion), weighted by the
/// surface's Fresnel. So reflections are one frame late, they reflect each other over frames, and with temporal
/// anti-aliasing on they are smoothed by its history (rougher surfaces scatter their rays a little into a blur). Only
/// the built-in lit shader writes the surface (meshes, models, GPU foliage); terrain, custom surface shaders, particles
/// and the sky get none.</para>
/// <para>Create it with <c>new ScreenSpaceReflections()</c> for the defaults; it starts disabled.</para>
/// </remarks>
public struct ScreenSpaceReflections
{
    /// <summary>Whether this camera traces reflections. Off by default.</summary>
    public bool Enabled;

    /// <summary>The resolution of the trace. Defaults to <see cref="SsrResolution.Auto"/>.</summary>
    public SsrResolution Resolution;

    /// <summary>How far a ray goes, in metres. Defaults to 60.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(1)]
    public float MaxDistance;

    /// <summary>The most steps a ray takes through the depth pyramid, 1..512. Defaults to 64.</summary>
    [Range(1, 512)]
    public int MaxSteps;

    /// <summary>How far behind a surface's depth a ray still counts as hitting it, in metres. Defaults to 0.5.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Thickness;

    /// <summary>Surfaces this rough or rougher get no screen-space reflection; it fades in from 0.6 of it. Defaults to 0.6.</summary>
    [Range(0, 1)]
    public float MaxRoughness;

    /// <summary>The margin of the viewport over which reflections fade out, as a fraction of its size, 0..0.5. Defaults to 0.1.</summary>
    [Range(0, 0.5)]
    public float EdgeFade;

    /// <summary>Scales the reflected light. Defaults to 1.</summary>
    [Range(0)]
    public float Intensity;

    /// <summary>Levels of the depth pyramid the trace climbs, 1..7 (each doubles the cells it can skip). Defaults to 7.</summary>
    [Range(1, 7)]
    public int HiZLevels;

    /// <summary>
    /// How far rough surfaces scatter their rays, 0..2, times the roughness squared (with temporal anti-aliasing only:
    /// the frames average into a glossy blur; 0 keeps mirror rays). Defaults to 0.35.
    /// </summary>
    [Range(0, 2)]
    public float Scatter;

    /// <summary>
    /// The brightest reflected luminance (linear, before exposure); brighter hits are scaled down, so a scattered ray that
    /// meets a highlight doesn't sparkle. Defaults to 4.
    /// </summary>
    public float MaxBrightness;

    /// <summary>Creates disabled screen-space reflections with the defaults (see each field).</summary>
    public ScreenSpaceReflections()
    {
        MaxDistance = 60f;
        MaxSteps = 64;
        Thickness = 0.5f;
        MaxRoughness = 0.6f;
        EdgeFade = 0.1f;
        Intensity = 1f;
        HiZLevels = 7;
        Scatter = 0.35f;
        MaxBrightness = 4f;
    }
}
