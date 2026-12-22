using System.Runtime.CompilerServices;

namespace Yeti.Graphics;

/// <summary>When a ray-traced effect (<see cref="RayTracedShadows"/>, <see cref="RayTracedAmbientOcclusion"/>, <see cref="RayTracedReflections"/>, <see cref="RayTracedGlobalIllumination"/>) replaces its raster fallback.</summary>
public enum RayTracedEffectMode
{
    /// <summary>Never: the raster fallback (shadow maps, GTAO or SSAO, screen-space reflections, the image-based ambient) always runs.</summary>
    Off,

    /// <summary>
    /// The default: while the ray-tracing scene is on (<see cref="RayTracing.Mode"/>) and the quality tier allows it
    /// (<see cref="RenderQuality.RayTracedShadows"/> and its siblings: High has shadows and occlusion, Ultra adds the
    /// reflections and global illumination). Elsewhere the fallback runs.
    /// </summary>
    Auto,

    /// <summary>Whenever the ray-tracing scene is on and the device can trace rays, whatever the tier; elsewhere the fallback runs, with one log line.</summary>
    On,
}

/// <summary>At what resolution a ray-traced screen effect traces (<see cref="RayTracedAmbientOcclusion.Resolution"/>, <see cref="RayTracedReflections.Resolution"/>).</summary>
public enum RayTracingResolution
{
    /// <summary>By the quality tier: full at Ultra (<see cref="RenderQuality.RayTracingFullResolution"/>), else half.</summary>
    Auto,

    /// <summary>One ray batch per 2×2 pixels (a quarter of the rays), upsampled by the denoiser.</summary>
    Half,

    /// <summary>One ray batch per pixel.</summary>
    Full,
}

/// <summary>
/// Ray-traced shadows (M23b B2, D-077; <see cref="RayTracing.Shadows"/>): on the native Vulkan backend with ray queries,
/// the built-in lit and terrain shaders replace their shadow-map lookups with shadow rays through the frame's
/// acceleration structures. They apply where the shadow maps would: the directional light that casts shadows, and (with
/// <see cref="LocalLights"/>) the point and spot lights that cast shadows, on surfaces that receive them, with
/// <see cref="Lighting.Shadows"/> on and the camera's shadows on.
/// </summary>
/// <remarks>
/// <para><b>Soft shadows.</b> The sun is a disc of <see cref="SunAngularDiameter"/> and local lights spheres of
/// <see cref="LightRadius"/>: each ray aims at a point of that disc picked by a blue-noise sequence that changes every
/// frame. The sun's visibility is then shared across each 2×2 pixel quad, weighted by how alike the four surfaces are
/// (<see cref="SpatialFilter"/>), and temporal anti-aliasing, when the camera has it, averages the frames. Without it a
/// wide penumbra keeps some fine-grained noise: raise <see cref="RaysPerPixel"/>.</para>
/// <para><b>What casts.</b> Everything in the ray-tracing scene whose renderer casts shadows (<c>CastShadows</c>), at
/// rest (no wind, no skinning: see <see cref="RayTracing"/>), including objects a camera fades as occluders (the fade is
/// the camera's alone). Transparent surfaces don't cast. Alpha-tested surfaces cast through their cutout.</para>
/// <para><b>Fallbacks.</b> The shadow maps still render, for the shaders that keep them (custom shaders, foliage grass,
/// impostors, volumetric fog). Elsewhere (SDL3, raylib, GPUs without ray queries) the shadow maps are used.</para>
/// </remarks>
public sealed class RayTracedShadows
{
    private float _sun = 0.53f, _radius = 0.05f, _distance = 500f, _filter = 1f;
    private int _rays = 1, _localRays = 1;

    /// <summary>When ray-traced shadows replace the shadow maps (default <see cref="RayTracedEffectMode.Auto"/>: High and Ultra while the scene is on).</summary>
    public RayTracedEffectMode Mode { get; set; } = RayTracedEffectMode.Auto;

    /// <summary>The directional light's angular diameter, in degrees (default 0.53: the sun); 0 for hard shadows.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative or above 30.</exception>
    public float SunAngularDiameter
    {
        get => _sun;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 30f);
            _sun = value;
        }
    }

    /// <summary>The radius of point and spot lights as light sources, in meters (default 0.05); 0 for hard shadows.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public float LightRadius
    {
        get => _radius;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _radius = value;
        }
    }

    /// <summary>Shadow rays per pixel for the directional light (default 1, at most 16).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 1 or above 16.</exception>
    public int RaysPerPixel
    {
        get => _rays;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 16);
            _rays = value;
        }
    }

    /// <summary>Shadow rays per pixel and per point or spot light (default 1, at most 16).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 1 or above 16.</exception>
    public int LocalRaysPerPixel
    {
        get => _localRays;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 16);
            _localRays = value;
        }
    }

    /// <summary>How far the directional light's shadow rays look for occluders, in meters (default 500).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive.</exception>
    public float MaxDistance
    {
        get => _distance;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _distance = value;
        }
    }

    /// <summary>
    /// The denoiser's strength for the directional light, 0..1 (default 1): how much each pixel's visibility is averaged
    /// with its 2×2 quad's similar surfaces. 0 keeps every pixel's own rays.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..1.</exception>
    public float SpatialFilter
    {
        get => _filter;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1f);
            _filter = value;
        }
    }

    /// <summary>
    /// Whether point and spot lights that cast shadows trace them too (default true). With clustered lighting every such
    /// light does (not only the few the shadow atlas holds); with the uniform light arrays, the ones the atlas holds.
    /// </summary>
    public bool LocalLights { get; set; } = true;
}

/// <summary>
/// Ray-traced ambient occlusion (M23b B2; <see cref="RayTracing.AmbientOcclusion"/>): for a camera whose
/// <see cref="PostProcess.AmbientOcclusion"/> is on, short cosine-weighted rays from each pixel's surface through the
/// acceleration structures replace GTAO or SSAO (which stay the fallback). The occlusion is accumulated over frames
/// (reprojected with the camera's motion, started again on a cut) and blurred with the occlusion's bilateral blur, then
/// darkens the image as the fallback's does (the camera's <see cref="AmbientOcclusion.Intensity"/>).
/// </summary>
/// <remarks>
/// Off-screen geometry occludes too (unlike GTAO), and so do objects behind thin ones. Grass and other dense foliage aren't
/// in the scene, so they don't occlude.
/// </remarks>
public sealed class RayTracedAmbientOcclusion
{
    private float _radius;
    private int _rays = 2, _frames = 16;

    /// <summary>When ray-traced occlusion replaces GTAO and SSAO (default <see cref="RayTracedEffectMode.Auto"/>: High and Ultra while the scene is on).</summary>
    public RayTracedEffectMode Mode { get; set; } = RayTracedEffectMode.Auto;

    /// <summary>The rays' length, in meters; 0 (the default) uses the camera's <see cref="AmbientOcclusion.Radius"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public float Radius
    {
        get => _radius;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _radius = value;
        }
    }

    /// <summary>Rays per traced pixel each frame (default 2, at most 16).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 1 or above 16.</exception>
    public int RaysPerPixel
    {
        get => _rays;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 16);
            _rays = value;
        }
    }

    /// <summary>
    /// The denoiser's history length: the most frames a pixel's occlusion averages (default 16; 1 turns the temporal
    /// accumulation off). Longer is smoother and slower to follow moving objects.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 1 or above 64.</exception>
    public int TemporalFrames
    {
        get => _frames;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 64);
            _frames = value;
        }
    }

    /// <summary>The tracing resolution (default <see cref="RayTracingResolution.Auto"/>: half, full at Ultra).</summary>
    public RayTracingResolution Resolution { get; set; } = RayTracingResolution.Auto;

    /// <summary>
    /// The distance from the camera, in meters, at which the occlusion has faded out (default 60; over its last quarter; 0:
    /// never). Far away the raster's levels of detail, impostors and draw distances part from the scene the rays see,
    /// and a pixel covers more than the rays' radius. It also fades in the distance fog, as GTAO does.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public float MaxDistance
    {
        get => _maxDistance;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxDistance = value;
        }
    }

    private float _maxDistance = 60f;
}

/// <summary>
/// Ray-traced reflections (M23b B2; <see cref="RayTracing.Reflections"/>): for a camera whose
/// <see cref="PostProcess.ScreenSpaceReflections"/> are on, surfaces smoother than <see cref="MaxRoughness"/> trace a
/// reflection ray (a GGX sample by roughness, picked by blue noise) through the acceleration structures, replacing the
/// screen-space trace (the fallback). They reach what the screen doesn't show.
/// </summary>
/// <remarks>
/// <para><b>One bounce, simplified hit shading:</b> a hit is lit by the directional light (shadowed by one more ray when
/// <see cref="Shadowed"/>) and the hemispheric ambient, on its base colour (texture and tint); no point lights, no maps
/// other than the base colour, no emission. A ray that escapes leaves the reflection probes and the sky to the surface,
/// as a screen-space miss does, and so do rough surfaces, faded in towards <see cref="MaxRoughness"/>.</para>
/// <para><b>Denoising:</b> each frame's rays are blurred with their neighbours (wider on rougher surfaces, never across
/// edges) and blended with last frame's reflections reprojected with the camera (started again on a cut), clamped to
/// the neighbourhood. Surfaces read the result as they read screen-space reflections: the next frame, where they were.</para>
/// </remarks>
public sealed class RayTracedReflections
{
    private float _roughness = 0.6f, _distance = 200f;
    private int _rays = 1, _frames = 8;

    /// <summary>When ray-traced reflections replace the screen-space ones (default <see cref="RayTracedEffectMode.Auto"/>: Ultra while the scene is on).</summary>
    public RayTracedEffectMode Mode { get; set; } = RayTracedEffectMode.Auto;

    /// <summary>Surfaces at least this rough trace nothing (the probes and the sky reflect there), 0.01..1 (default 0.6).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0.01..1.</exception>
    public float MaxRoughness
    {
        get => _roughness;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 0.01f);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1f);
            _roughness = value;
        }
    }

    /// <summary>How far reflection rays look, in meters (default 200).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive.</exception>
    public float MaxDistance
    {
        get => _distance;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _distance = value;
        }
    }

    /// <summary>Reflection rays per traced pixel each frame (default 1, at most 8).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 1 or above 8.</exception>
    public int RaysPerPixel
    {
        get => _rays;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 8);
            _rays = value;
        }
    }

    /// <summary>The denoiser's history length: the most frames a reflection averages on the roughest traced surfaces (default 8; mirrors keep fewer; 1: no history).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 1 or above 64.</exception>
    public int TemporalFrames
    {
        get => _frames;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 64);
            _frames = value;
        }
    }

    /// <summary>Whether a hit's directional light is shadowed by a second ray (default true).</summary>
    public bool Shadowed { get; set; } = true;

    /// <summary>The tracing resolution (default <see cref="RayTracingResolution.Auto"/>: half, full at Ultra).</summary>
    public RayTracingResolution Resolution { get; set; } = RayTracingResolution.Auto;
}

/// <summary>
/// Ray-traced diffuse global illumination (M23b B3a, D-077; <see cref="RayTracing.GlobalIllumination"/>): a grid of
/// irradiance probes (DDGI-style) around the camera, each tracing <see cref="RaysPerProbe"/> rays through the acceleration
/// structures every frame and blending what they see into its irradiance (and its distances, for visibility) with
/// <see cref="Hysteresis"/>. The built-in lit and terrain shaders (PBR) then take their diffuse indirect light from the
/// eight probes around each pixel, in place of the image-based (or hemispheric) ambient; outside the volume it fades back
/// to that ambient. Specular indirect light keeps its sources (the reflection probes, the sky, the reflections); the sky's
/// share of it is darkened where the probes see less of the sky (<see cref="SpecularOcclusion"/>, M23b B7a).
/// </summary>
/// <remarks>
/// <para><b>What a ray sees.</b> A hit is lit as the ray-traced reflections light theirs (base colour, the directional light
/// shadowed by one more ray), plus the probes' own light at the hit (more bounces, through the feedback, scaled by
/// <see cref="MultiBounce"/>) and its material's emission (<see cref="Emission"/>); a ray that escapes brings back the sky
/// (the image-based sky's radiance where it is on, matched to the ambient as the lit shaders match it, else the hemispheric
/// ambient). Point and spot lights and anything not in the ray-tracing scene (grass, particles, skinned models) don't
/// light the probes.</para>
/// <para><b>The volume</b> holds <see cref="ProbeCountX"/> × <see cref="ProbeCountY"/> × <see cref="ProbeCountZ"/> probes
/// <see cref="ProbeSpacing"/> apart, centred on <see cref="Anchor"/> (default: the first 3D camera drawn each frame), and
/// scrolls in whole cells as it moves: probes that wrap around to the other side start again from what they see.</para>
/// <para><b>Leaks.</b> Each probe also keeps the mean and the mean square of its rays' distances; a surface weighs a probe
/// down when that probe probably can't see it (a Chebyshev test) or lies behind it. Thin walls (thinner than about a
/// tenth of <see cref="ProbeSpacing"/>) can still leak light; <see cref="NormalBias"/> and <see cref="ViewBias"/> trade
/// leaks for contact darkening.</para>
/// <para><b>Probes in geometry (M23b B3b).</b> A share of each probe's rays (its fixed rays: a
/// quarter, 16 at the default 64) go the same way every frame and don't feed its light. From them,
/// <see cref="ProbeRelocation"/> moves a probe out of walls and away from close surfaces, and
/// <see cref="ProbeClassification"/> turns off the probes inside geometry or far from any surface; an off probe costs only
/// its fixed rays. <see cref="UpdatePeriod"/> spreads the updates over frames.</para>
/// </remarks>
public sealed class RayTracedGlobalIllumination
{
    private float _spacing = 2f, _hysteresis = 0.97f, _intensity = 1f, _multiBounce = 1f, _normalBias = 0.1f, _viewBias = 0.3f, _distance = 100f;
    private float _maxOffset = 0.45f, _clearance = 0.25f, _backface = 0.25f, _specularOcclusion = 1f;
    private int _x = 32, _y = 8, _z = 32, _rays = 64, _period = 1;

    /// <summary>When the probes replace the image-based diffuse ambient (default <see cref="RayTracedEffectMode.Auto"/>: Ultra while the scene is on).</summary>
    public RayTracedEffectMode Mode { get; set; } = RayTracedEffectMode.Auto;

    /// <summary>The distance between neighbouring probes, in meters (default 2).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive, or above 1000.</exception>
    public float ProbeSpacing
    {
        get => _spacing;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1000f);
            _spacing = value;
        }
    }

    /// <summary>Probes along world X (default 32), 2..64.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 2..64.</exception>
    public int ProbeCountX
    {
        get => _x;
        set => _x = Count(value);
    }

    /// <summary>Probes along world Y, up (default 8), 2..64.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 2..64.</exception>
    public int ProbeCountY
    {
        get => _y;
        set => _y = Count(value);
    }

    /// <summary>Probes along world Z (default 32), 2..64.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 2..64.</exception>
    public int ProbeCountZ
    {
        get => _z;
        set => _z = Count(value);
    }

    /// <summary>Rays each probe traces every frame (default 64), 8..256. Fewer is cheaper and noisier (a higher <see cref="Hysteresis"/> hides it, slower to follow changes).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 8..256.</exception>
    public int RaysPerProbe
    {
        get => _rays;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 8);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 256);
            _rays = value;
        }
    }

    /// <summary>
    /// How much of last frame's probe light each frame keeps, 0..0.999 (default 0.97: about 33 frames' memory). Higher is
    /// smoother and slower to follow a moving sun or objects.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative or above 0.999.</exception>
    public float Hysteresis
    {
        get => _hysteresis;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 0.999f);
            _hysteresis = value;
        }
    }

    /// <summary>Multiplies the probes' light on surfaces (default 1), 0..16.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative or above 16.</exception>
    public float Intensity
    {
        get => _intensity;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 16f);
            _intensity = value;
        }
    }

    /// <summary>
    /// How much of the probes' own light a ray's hit passes on (default 1), 0..1: the feedback that gives more than one
    /// bounce over frames. 0 keeps one bounce of the sun and the sky.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..1.</exception>
    public float MultiBounce
    {
        get => _multiBounce;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1f);
            _multiBounce = value;
        }
    }

    /// <summary>How far, in meters, a surface's probe lookup moves along its normal (default 0.1), against self-shadowing.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public float NormalBias
    {
        get => _normalBias;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _normalBias = value;
        }
    }

    /// <summary>How far, in meters, a surface's probe lookup moves towards the camera (default 0.3), against self-shadowing.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative.</exception>
    public float ViewBias
    {
        get => _viewBias;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _viewBias = value;
        }
    }

    /// <summary>How far the probes' rays look, in meters (default 100); a ray that hits nothing by then sees the sky.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive.</exception>
    public float MaxDistance
    {
        get => _distance;
        set
        {
            SettingChecks.ThrowIfNaN(value);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _distance = value;
        }
    }

    /// <summary>Where the volume is centred, in world space; null (the default): on the first 3D camera drawn each frame.</summary>
    public System.Numerics.Vector3? Anchor { get; set; }

    /// <summary>
    /// Whether probes move out of geometry (default true; M23b B3b): a probe whose fixed rays mostly see back faces moves
    /// past the nearest one, and a probe closer to a surface than <see cref="ProbeClearance"/> moves away from it, within
    /// <see cref="MaxProbeOffset"/> of its grid point. Probes stuck inside walls and rocks then stop darkening (and
    /// tinting) the surfaces next to them.
    /// </summary>
    public bool ProbeRelocation { get; set; } = true;

    /// <summary>
    /// Whether probes inside geometry or with no surface within a cell of them turn off (default true; M23b B3b): an off
    /// probe traces only its fixed rays (to notice when it is needed again), skips the update and doesn't light surfaces.
    /// </summary>
    public bool ProbeClassification { get; set; } = true;

    /// <summary>How far relocation may move a probe from its grid point, as a fraction of <see cref="ProbeSpacing"/> (default 0.45), 0..0.5.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..0.5.</exception>
    public float MaxProbeOffset
    {
        get => _maxOffset;
        set => _maxOffset = Fraction(value, 0.5f);
    }

    /// <summary>
    /// How close a surface may be to a probe before relocation pushes the probe away, as a fraction of
    /// <see cref="ProbeSpacing"/> (default 0.25), 0..0.5.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..0.5.</exception>
    public float ProbeClearance
    {
        get => _clearance;
        set => _clearance = Fraction(value, 0.5f);
    }

    /// <summary>
    /// The share of a probe's fixed rays that must hit back faces for it to count as inside geometry (default 0.25), 0..1:
    /// relocation then moves it out, and classification turns it off if it is still inside.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..1.</exception>
    public float BackfaceThreshold
    {
        get => _backface;
        set => _backface = Fraction(value, 1f);
    }

    /// <summary>
    /// Every how many frames each probe updates (default 1: all every frame), 1..8 (M23b B3b). At N, a different 1/N of
    /// the probes (interleaved) traces and blends each frame, so the rays and the update cost about 1/N, and the light
    /// follows changes N times slower (<see cref="Hysteresis"/> applies per update). Probes that wrap around as the volume
    /// scrolls update at once.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 1..8.</exception>
    public int UpdatePeriod
    {
        get => _period;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 8);
            _period = value;
        }
    }

    /// <summary>
    /// Whether a probe ray's hit adds its material's emitted colour (<see cref="Material.EmissiveColor"/> times
    /// <see cref="Material.EmissiveIntensity"/>, or a model material's emissive factor; default true; M23b B3b), so
    /// glowing surfaces light their surroundings. Emission maps aren't read: the factor stands for the whole surface.
    /// </summary>
    public bool Emission { get; set; } = true;

    /// <summary>
    /// How much the probes darken the sky's share of the reflected (specular) ambient, 0..1 (default 1; M23b B7a). Where the
    /// probes give a surface less diffuse light than the sky would (under a canopy, in a room), that share stands for how
    /// much of the sky the surface sees; at 1 its reflection of the sky darkens accordingly (rough and grazing reflections
    /// by the same share, a mirror seen head-on less), at 0 not at all. Reflection probes' captures and ray-traced and
    /// screen-space reflections, which see the scene, aren't affected.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..1.</exception>
    public float SpecularOcclusion
    {
        get => _specularOcclusion;
        set => _specularOcclusion = Fraction(value, 1f);
    }

    /// <summary>The number of probes in the volume.</summary>
    public int ProbeCount => _x * _y * _z;

    private static float Fraction(float value, float max)
    {
        SettingChecks.ThrowIfNaN(value);
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, max);
        return value;
    }

    private static int Count(int value)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 64);
        return value;
    }
}

/// <summary>The settings' shared range check: comparisons let NaN through, so a NaN setting is refused up front (the M23b review).</summary>
internal static class SettingChecks
{
    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> when <paramref name="value"/> is NaN.</summary>
    public static void ThrowIfNaN(float value, [CallerArgumentExpression(nameof(value))] string? name = null)
    {
        if (float.IsNaN(value)) throw new ArgumentOutOfRangeException(name, value, "The setting must be a number, not NaN.");
    }
}
