namespace Yeti.Graphics;

/// <summary>
/// Temporal anti-aliasing for a 3D camera (M22 S4, D-076; see <see cref="PostProcess"/>): each frame the projection is
/// shifted by a sub-pixel offset (a Halton(2,3) sequence), and a resolve pass blends the frame with the history of the
/// frames before it, reprojected with the camera's motion and the motion vectors the surfaces write. Edges, thin grass
/// and specular sparkle settle into a stable, anti-aliased image; a sharpening pass then restores the detail the blend
/// softens.
/// </summary>
/// <remarks>
/// <para><b>Backends.</b> SDL3 only (D-076 D1): its motion vectors and history are tuned there. On the GL backend a
/// camera that enables it logs one warning and keeps its usual anti-aliasing. It runs in linear HDR light, first in the
/// post stack (before occlusion, exposure, depth of field and bloom), so everything after it sees the stable image. The
/// quality tier may cap it (<see cref="RenderQuality.Taa"/>: Medium and up among the default tiers).</para>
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
/// <para>Create it with <c>new TemporalAntiAliasing()</c> for the defaults; it starts disabled.</para>
/// </remarks>
public struct TemporalAntiAliasing
{
    /// <summary>Whether this camera resolves with temporal anti-aliasing. Off by default; a camera opts in (and out) here.</summary>
    public bool Enabled;

    /// <summary>Scales the sub-pixel jitter: 1 spans a whole pixel (offsets in -0.5..0.5), 0 turns it off. Defaults to 1.</summary>
    public float JitterScale;

    /// <summary>How many offsets the Halton(2,3) sequence cycles through, 1..64. Defaults to 8.</summary>
    public int JitterSamples;

    /// <summary>The history's weight where this frame disagrees with it most (more responsive, less smooth), 0..1. Defaults to 0.88.</summary>
    public float FeedbackMin;

    /// <summary>The history's weight where they agree (steadier, slower to react), 0..1. Defaults to 0.97.</summary>
    public float FeedbackMax;

    /// <summary>
    /// The size of the box the history is clipped into, in standard deviations of the 3x3 neighbourhood's colour (YCoCg):
    /// smaller rejects more history (less ghosting, more flicker). Defaults to 1.
    /// </summary>
    public float VarianceClip;

    /// <summary>The motion, in pixels per frame, at which the history's weight is halved (moving surfaces keep less of it). Defaults to 24.</summary>
    public float MotionRejection;

    /// <summary>The contrast-adaptive sharpening after the resolve, 0 (none) to 1. Defaults to 0.25.</summary>
    public float Sharpness;

    /// <summary>A camera that moves further than this in one frame (m) has cut: its history starts again. Defaults to 10.</summary>
    public float CutDistance;

    /// <summary>A camera that turns more than this in one frame (degrees) has cut: its history starts again. Defaults to 45.</summary>
    public float CutAngle;

    /// <summary>Creates disabled TAA with the defaults (see each field).</summary>
    public TemporalAntiAliasing()
    {
        JitterScale = 1f;
        JitterSamples = 8;
        FeedbackMin = 0.88f;
        FeedbackMax = 0.97f;
        VarianceClip = 1f;
        MotionRejection = 24f;
        Sharpness = 0.25f;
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
/// Screen-space reflections for a 3D camera (M22 S4, D-076; see <see cref="PostProcess"/>): each reflective pixel traces
/// its mirror ray through a hierarchical depth pyramid of the frame (Hi-Z) and takes the colour where it hits. Where
/// the ray finds nothing on screen, leaves it near an edge, or the surface is rough, the reflection fades to the
/// reflection probes and the sky's image-based light, which the lit shader keeps.
/// </summary>
/// <remarks>
/// <para><b>Backends.</b> SDL3 only (D-076 D1: a compute trace). On GL a camera that enables it logs one warning. The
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
    public float MaxDistance;

    /// <summary>The most steps a ray takes through the depth pyramid, 1..512. Defaults to 64.</summary>
    public int MaxSteps;

    /// <summary>How far behind a surface's depth a ray still counts as hitting it, in metres. Defaults to 0.5.</summary>
    public float Thickness;

    /// <summary>Surfaces this rough or rougher get no screen-space reflection; it fades in from 0.6 of it. Defaults to 0.6.</summary>
    public float MaxRoughness;

    /// <summary>The margin of the viewport over which reflections fade out, as a fraction of its size, 0..0.5. Defaults to 0.1.</summary>
    public float EdgeFade;

    /// <summary>Scales the reflected light. Defaults to 1.</summary>
    public float Intensity;

    /// <summary>Levels of the depth pyramid the trace climbs, 1..7 (each doubles the cells it can skip). Defaults to 7.</summary>
    public int HiZLevels;

    /// <summary>
    /// How far rough surfaces scatter their rays, 0..2, times the roughness squared (with temporal anti-aliasing only:
    /// the frames average into a glossy blur; 0 keeps mirror rays). Defaults to 0.35.
    /// </summary>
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
