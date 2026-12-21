namespace Yeti.Graphics;

/// <summary>When a ray-traced effect (<see cref="RayTracedShadows"/>, <see cref="RayTracedAmbientOcclusion"/>, <see cref="RayTracedReflections"/>) replaces its raster fallback.</summary>
public enum RayTracedEffectMode
{
    /// <summary>Never: the raster fallback (shadow maps, GTAO or SSAO, screen-space reflections) always runs.</summary>
    Off,

    /// <summary>
    /// The default: while the ray-tracing scene is on (<see cref="RayTracing.Mode"/>) and the quality tier allows it
    /// (<see cref="RenderQuality.RayTracedShadows"/> and its siblings: High has shadows and occlusion, Ultra adds the
    /// reflections). Elsewhere the fallback runs.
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
