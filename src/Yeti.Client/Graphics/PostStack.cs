namespace Yeti.Graphics;

/// <summary>Which pixels <see cref="AutoExposure"/> listens to.</summary>
public enum MeteringMode
{
    /// <summary>Every pixel of the camera's viewport counts the same.</summary>
    Average,

    /// <summary>
    /// The centre counts most: a pixel's weight is <c>1 - smoothstep(0, 1, r)</c>, with r its distance from the
    /// viewport's centre (0) to a corner (1). Keeps a bright sky at the top or a dark floor at the edges from swinging
    /// the exposure of what the player looks at.
    /// </summary>
    CentreWeighted,
}

/// <summary>
/// Eye adaptation (see <see cref="PostProcess"/>): meters the scene's average brightness each frame and moves the
/// exposure towards one that brings it to middle grey, over time, like an eye or a camera's auto exposure.
/// </summary>
/// <remarks>
/// <para><b>EV.</b> Brightness is in EV100, a reflected-light meter's reading of the scene's linear luminance L:
/// <c>EV = log2(L · 100 / 12.5)</c> (L 0.125 is EV 0; each EV doubles it). The exposure that brings EV to middle grey
/// is <c>0.18 / L · 2^Compensation</c>. <see cref="MinEv"/> and <see cref="MaxEv"/> clamp the reading, which bounds how
/// far the exposure goes: a night scene darker than <see cref="MinEv"/> stays dark.</para>
/// <para><b>How it meters.</b> On SDL3 at the High tier and above (<see cref="RenderQuality.ExposureHistogram"/>), a
/// compute pass builds a 256-bin histogram of the viewport's EVs between <see cref="MeterMinEv"/> and
/// <see cref="MeterMaxEv"/>, and the mean leaves out the darkest <see cref="LowPercent"/> and the brightest
/// 1 - <see cref="HighPercent"/> of the pixels (so a lamp or a black corner doesn't move it). Elsewhere (the GL backend,
/// lower tiers) fragment passes average the log luminance down a 64×64 chain to one pixel, with every pixel counted.
/// The two agree on even scenes and differ where a few pixels are far from the rest.</para>
/// <para>The adapted EV lives on the GPU, one per camera (no readback). The first frame a camera is metered it snaps
/// to the scene; after that it moves at <see cref="SpeedUp"/> or <see cref="SpeedDown"/>.
/// <see cref="ToneMapping.Exposure"/> still multiplies the result, as a manual trim.</para>
/// <para>Create it with <c>new AutoExposure()</c> for the defaults; it starts disabled.</para>
/// </remarks>
public struct AutoExposure
{
    /// <summary>Whether the exposure adapts. Off by default (the exposure is <see cref="ToneMapping.Exposure"/> alone).</summary>
    public bool Enabled;

    /// <summary>The darkest reading the exposure follows, in EV100: darker scenes are exposed as if they were this bright. Defaults to -2.</summary>
    public float MinEv;

    /// <summary>The brightest reading the exposure follows, in EV100. Defaults to 6.</summary>
    public float MaxEv;

    /// <summary>How fast the exposure catches up when the scene gets brighter, per second (an exponential rate: 3 closes 95% of the gap in one second). Defaults to 3.</summary>
    [Range(0)]
    public float SpeedUp;

    /// <summary>How fast it catches up when the scene gets darker, per second (eyes adapt to the dark slowly). Defaults to 1.</summary>
    [Range(0)]
    public float SpeedDown;

    /// <summary>EV added after metering: +1 doubles the exposure, -1 halves it. Defaults to 0.</summary>
    public float Compensation;

    /// <summary>Which pixels count. Defaults to <see cref="MeteringMode.Average"/>.</summary>
    public MeteringMode Metering;

    /// <summary>The darkest EV the meter tells apart; darker pixels (the sky at night, black) count as this. Defaults to -10.</summary>
    public float MeterMinEv;

    /// <summary>The brightest EV the meter tells apart; brighter pixels (the sun) count as this. Defaults to 14.</summary>
    public float MeterMaxEv;

    /// <summary>The histogram meter leaves out this fraction of the darkest pixels, 0..1. Defaults to 0.4.</summary>
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float LowPercent;

    /// <summary>The histogram meter keeps pixels up to this fraction, leaving out the brightest rest, 0..1. Defaults to 0.95.</summary>
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float HighPercent;

    /// <summary>
    /// Creates disabled auto-exposure with the defaults: EV -2..6, speed up 3 and down 1 per second, no compensation,
    /// average metering over EV -10..14, histogram keeping 40%..95%.
    /// </summary>
    public AutoExposure()
    {
        MinEv = -2f;
        MaxEv = 6f;
        SpeedUp = 3f;
        SpeedDown = 1f;
        MeterMinEv = -10f;
        MeterMaxEv = 14f;
        LowPercent = 0.4f;
        HighPercent = 0.95f;
    }
}

/// <summary>The technique <see cref="AmbientOcclusion"/> uses.</summary>
public enum AmbientOcclusionMethod
{
    /// <summary>
    /// Ground-truth ambient occlusion (Jimenez et al. 2016): searches the depth buffer for the horizon in a few
    /// directions around each pixel and integrates the cosine-weighted open sky analytically. Fewer samples, steadier
    /// and more accurate than <see cref="Ssao"/>. The default.
    /// </summary>
    Gtao,

    /// <summary>The older hemisphere-kernel SSAO: samples a hemisphere around each pixel against the depth.</summary>
    Ssao,
}

/// <summary>
/// Ambient occlusion for a 3D camera (see <see cref="PostProcess"/>): darkens creases, corners and contact points
/// from the scene's depth. GTAO by default, or SSAO; both rebuild positions and normals from the depth, run at half
/// resolution by default, and are smoothed by a depth-aware (bilateral) blur. On cameras that draw motion vectors
/// (<see cref="TemporalAntiAliasing"/> or <see cref="ScreenSpaceReflections"/> on, SDL3 and native Vulkan) the result is
/// also averaged over the last <see cref="TemporalFrames"/> frames, so it holds still on moving thin geometry; elsewhere
/// it has no history between frames.
/// </summary>
/// <remarks>
/// <para>The renderer is forward with no depth pre-pass, so the occlusion
/// multiplies the finished image (before bloom and tone mapping); it fades out under fog and where the depth buffer can
/// no longer resolve <see cref="Radius"/>. The quality tier may cap either method (<see cref="RenderQuality.Gtao"/>,
/// <see cref="RenderQuality.Ssao"/>).</para>
/// <para>Create it with <c>new AmbientOcclusion()</c> for the defaults; it starts disabled.</para>
/// </remarks>
public struct AmbientOcclusion
{
    /// <summary>Whether ambient occlusion runs (3D cameras only). Off by default.</summary>
    public bool Enabled;

    /// <summary>The technique. <see cref="AmbientOcclusionMethod.Gtao"/> by default.</summary>
    public AmbientOcclusionMethod Method;

    /// <summary>How far occluders count, in metres. Defaults to 0.6.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.05)]
    public float Radius;

    /// <summary>How dark full occlusion gets: 0 none .. 1 black (above 1 exaggerates). Defaults to 1.</summary>
    [Range(0), Step(0.05)]
    public float Intensity;

    /// <summary>Compute at half the width and height (a quarter of the pixels), then blur up. On by default.</summary>
    public bool HalfResolution;

    /// <summary>The depth-aware blur that removes the noise pattern. On by default.</summary>
    public bool Blur;

    /// <summary>
    /// How strongly a depth difference stops the <see cref="Blur"/>, relative to the pixel's depth: higher keeps the
    /// occlusion sharper at silhouettes (less halo onto the background), lower (say 5) smooths more across them. Values
    /// ≤ 0 or not finite use <see cref="DefaultBlurSharpness"/>, so a <c>default</c> struct still blurs sensibly.
    /// Defaults to 40.
    /// </summary>
    public float BlurSharpness;

    /// <summary>GTAO: search directions per pixel, 1..4 (each searches both ways). Defaults to 2.</summary>
    [ShowIf(nameof(Method), AmbientOcclusionMethod.Gtao), Range(1, 4)]
    public int Slices;

    /// <summary>GTAO: depth samples per direction and side, 1..16. Defaults to 4.</summary>
    [ShowIf(nameof(Method), AmbientOcclusionMethod.Gtao), Range(1, 16)]
    public int Steps;

    /// <summary>GTAO: where an occluder's weight starts to fade, as a fraction of <see cref="Radius"/> (0..1): it fades to none at the radius. Defaults to 0.4.</summary>
    [ShowIf(nameof(Method), AmbientOcclusionMethod.Gtao), Range(0, 1)]
    public float FalloffStart;

    /// <summary>GTAO: the largest search radius on screen, as a fraction of the viewport height, so close-ups stay cheap. Defaults to 0.1.</summary>
    [ShowIf(nameof(Method), AmbientOcclusionMethod.Gtao), Range(0, 1)]
    public float MaxScreenRadius;

    /// <summary>SSAO: kernel samples per pixel, 4..64. Defaults to 16.</summary>
    [ShowIf(nameof(Method), AmbientOcclusionMethod.Ssao), Range(4, 64)]
    public int Samples;

    /// <summary>SSAO: a depth offset in metres against self-occlusion on flat surfaces. Defaults to 0.025.</summary>
    [ShowIf(nameof(Method), AmbientOcclusionMethod.Ssao), Unit(FieldUnit.Meters), Step(0.005)]
    public float Bias;

    /// <summary>
    /// The most frames the occlusion averages on a camera that draws motion vectors (TAA or SSR on; SDL3 and native
    /// Vulkan): each frame's blurred occlusion is blended with the last frames', reprojected along the motion vectors and
    /// dropped where the surface wasn't there (a depth mismatch), at the screen's edges and after a cut. Longer is steadier
    /// on moving grass and leaves and slower to follow moving occluders. 1 turns the history off; values above 64 are
    /// treated as 64, and values ≤ 0 use <see cref="DefaultTemporalFrames"/>, so a <c>default</c> struct still
    /// accumulates. Ignored on cameras without motion vectors (GL, or TAA and SSR off) and under ray-traced occlusion,
    /// which keeps its own history (<see cref="RayTracedAmbientOcclusion.TemporalFrames"/>). Defaults to 8.
    /// </summary>
    public int TemporalFrames;

    /// <summary>
    /// Creates disabled ambient occlusion with the defaults: GTAO, radius 0.6 m, intensity 1, half resolution, blurred
    /// (sharpness 40), 2 slices of 4 steps, falloff from 0.4 of the radius, at most 0.1 of the screen; for SSAO 16
    /// samples and bias 0.025; averaged over up to 8 frames where the camera has motion vectors.
    /// </summary>
    public AmbientOcclusion()
    {
        Method = AmbientOcclusionMethod.Gtao;
        Radius = 0.6f;
        Intensity = 1f;
        HalfResolution = true;
        Blur = true;
        BlurSharpness = DefaultBlurSharpness;
        Slices = 2;
        Steps = 4;
        FalloffStart = 0.4f;
        MaxScreenRadius = 0.1f;
        Samples = 16;
        Bias = 0.025f;
        TemporalFrames = DefaultTemporalFrames;
    }

    /// <summary>The default <see cref="BlurSharpness"/>, 40.</summary>
    public const float DefaultBlurSharpness = 40f;

    /// <summary>The default <see cref="TemporalFrames"/>, 8.</summary>
    public const int DefaultTemporalFrames = 8;

    /// <summary>The largest <see cref="TemporalFrames"/> that counts, 64 (as <see cref="RayTracedAmbientOcclusion.TemporalFrames"/>).</summary>
    public const int MaxTemporalFrames = 64;
}

/// <summary>
/// Depth of field for a 3D camera (see <see cref="PostProcess"/>): what is far from the focus distance blurs into
/// round bokeh, gathered at half resolution and blended back by each pixel's blur size. An artistic choice: off by
/// default, and the quality tier may forbid it (<see cref="RenderQuality.DepthOfField"/>; only the Ultra default tier
/// allows it).
/// </summary>
/// <remarks>
/// <para><b>Blur size.</b> A thin lens of diameter <see cref="Aperture"/> metres focused at the focus distance blurs a
/// point at distance z by the angle <c>Aperture · |1/focus - 1/z|</c>, shown in pixels through the camera's field of
/// view. Points within <see cref="FocusRange"/> of the focus stay sharp (the distance beyond that band counts). The
/// radius is capped at <see cref="MaxBlur"/> of the viewport height.</para>
/// <para>Create it with <c>new DepthOfField()</c> for the defaults; it starts disabled.</para>
/// </remarks>
public struct DepthOfField
{
    /// <summary>Whether depth of field runs (3D cameras only). Off by default.</summary>
    public bool Enabled;

    /// <summary>The distance in focus, in metres from the camera. Ignored with <see cref="AutoFocus"/>. Defaults to 10.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float FocusDistance;

    /// <summary>How far in front of and behind the focus distance stays sharp, in metres. Defaults to 1.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float FocusRange;

    /// <summary>The lens diameter in metres: larger blurs more (a real 50 mm f/2 lens is 0.025; games exaggerate). Defaults to 0.1.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.01)]
    public float Aperture;

    /// <summary>Focus on whatever is at the centre of the view each frame instead of <see cref="FocusDistance"/>. Off by default.</summary>
    public bool AutoFocus;

    /// <summary>The largest blur radius, as a fraction of the viewport height (the cost grows with its square). Defaults to 0.012.</summary>
    [Range(0), Step(0.001)]
    public float MaxBlur;

    /// <summary>Creates disabled depth of field with the defaults: focus at 10 m ± 1 m, aperture 0.1 m, no auto-focus, blur up to 0.012 of the height.</summary>
    public DepthOfField()
    {
        FocusDistance = 10f;
        FocusRange = 1f;
        Aperture = 0.1f;
        MaxBlur = 0.012f;
    }
}
