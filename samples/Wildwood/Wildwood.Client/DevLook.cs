using Yeti.Graphics;

namespace Wildwood.Client;

/// <summary>
/// The look without the developer panel: what the level's components say (post stack, <see cref="ForestLook"/>, clock) and
/// how the engine's resources started. Read from the running scene, never written down a second time.
/// </summary>
internal sealed class AuthoredLook
{
    /// <summary>The level camera's post stack.</summary>
    public PostProcess Post = new();

    /// <summary>The level's light and air.</summary>
    public ForestLook Look;

    /// <summary>The level's clock.</summary>
    public float Hours;

    /// <summary>The engine resources as the game started them.</summary>
    public RayTracingMode RayTracing;

    /// <summary>Each ray-traced effect's own mode.</summary>
    public RayTracedEffectMode RtShadows, RtOcclusion, RtReflections, RtGi;

    /// <summary>Variable-rate shading.</summary>
    public VariableRateShadingMode Vrs;

    /// <summary>GPU meshlets.</summary>
    public MeshletRenderingMode Meshlets;

    /// <summary>The wind's strength, and the undergrowth's own wind and gusts.</summary>
    public float Wind, FoliageWind, FoliageGusts;

    /// <summary>The foliage's Hi-Z culling, and image-based lighting.</summary>
    public bool HiZ, Ibl;

    /// <summary>The lighting model.</summary>
    public LightingModel Model;

    /// <summary>Whether the level has <paramref name="feature"/> on.</summary>
    public bool Has(Feature feature) => feature switch
    {
        Feature.Taa => Post.TemporalAntiAliasing.Enabled,
        Feature.Ssr => Post.ScreenSpaceReflections.Enabled,
        Feature.Occlusion => Post.AmbientOcclusion.Enabled,
        Feature.Bloom => Post.Bloom.Enabled,
        Feature.DepthOfField => Post.DepthOfField.Enabled,
        Feature.Exposure => Post.AutoExposure.Enabled,
        Feature.Mist => Look.Mist.Mode != VolumetricFogMode.Off,
        Feature.Haze => Look.HazeEnd > 0f,
        Feature.ContactShadows => Look.ContactShadows.Enabled,
        Feature.Ibl => Ibl,
        Feature.Pbr => Model == LightingModel.Pbr,
        Feature.Wind => Wind > 0f || FoliageWind > 0f,
        Feature.HiZ => HiZ,
        Feature.Vrs => Vrs != VariableRateShadingMode.Off,
        Feature.Meshlets => Meshlets != MeshletRenderingMode.Off,
        Feature.RtShadows => RayTracing != RayTracingMode.Off && RtShadows != RayTracedEffectMode.Off,
        Feature.RtOcclusion => RayTracing != RayTracingMode.Off && RtOcclusion != RayTracedEffectMode.Off,
        Feature.RtReflections => RayTracing != RayTracingMode.Off && RtReflections != RayTracedEffectMode.Off,
        Feature.RtGi => RayTracing != RayTracingMode.Off && RtGi != RayTracedEffectMode.Off,
        _ => true, // the dressing's translucency and GPU placement
    };
}

/// <summary>
/// What the developer panel changes, as overrides on the <see cref="Authored"/> look: a feature nobody touched has none,
/// so the level decides, and <see cref="Reset"/> is forgetting them all. Pure data and math; <c>DevLookSystem</c>
/// applies it.
/// </summary>
internal sealed class DevLook
{
    private readonly bool?[] _features = new bool?[Features.Rows.Length];

    /// <summary>The level's look.</summary>
    public readonly AuthoredLook Authored = new();

    /// <summary>The tone mapper, or null for the level's.</summary>
    public ToneMapper? Curve;

    /// <summary>The texture anisotropy (1..16), or null for the quality tier's.</summary>
    public int? Anisotropy;

    /// <summary>The quality tier's name, or null for the player's.</summary>
    public string? Tier;

    /// <summary>The hour of the day, or null for the level's clock.</summary>
    public float? Hour;

    /// <summary>Whether <paramref name="feature"/> should run: the panel's choice, else the level's.</summary>
    public bool this[Feature feature]
    {
        get => _features[(int)feature] ?? Authored.Has(feature);
        set => _features[(int)feature] = value;
    }

    /// <summary>Whether anything is overridden.</summary>
    public bool Changed => Curve != null || Anisotropy != null || Tier != null || Hour != null || Array.Exists(_features, f => f != null);

    /// <summary>Whether the panel overrides any ray-traced effect.</summary>
    public bool ChangesRayTracing => Array.Exists(_features[(int)Feature.RtShadows..((int)Feature.RtGi + 1)], f => f != null);

    /// <summary>Takes the command line's switches (those that were given).</summary>
    public void Apply(DevOptions options)
    {
        Hour = options.Hour;
        void Set(Feature feature, bool? value) => _features[(int)feature] = value;
        Set(Feature.Vrs, options.Vrs);
        Set(Feature.Meshlets, options.Meshlets);
        Set(Feature.RtShadows, options.RtShadows);
        Set(Feature.RtOcclusion, options.RtOcclusion);
        Set(Feature.RtReflections, options.RtReflections);
        Set(Feature.RtGi, options.RtGi);
    }

    /// <summary>Back to the level's authored look.</summary>
    public void Reset()
    {
        Array.Clear(_features);
        (Curve, Anisotropy, Tier, Hour) = (null, null, null, null);
    }

    /// <summary>The level's post stack with the overrides.</summary>
    public PostProcess Post()
    {
        var post = Authored.Post;
        post.TemporalAntiAliasing.Enabled = this[Feature.Taa];
        // The ray-traced twins take the raster effects' place, so they need them enabled (and fall back to them).
        post.ScreenSpaceReflections.Enabled = this[Feature.Ssr] || this[Feature.RtReflections];
        post.AmbientOcclusion.Enabled = this[Feature.Occlusion] || this[Feature.RtOcclusion];
        post.Bloom.Enabled = this[Feature.Bloom];
        post.AutoExposure.Enabled = this[Feature.Exposure];
        // The level authors no focus point, so the panel's depth of field focuses on what the camera looks at.
        if (this[Feature.DepthOfField] && !post.DepthOfField.Enabled) post.DepthOfField.AutoFocus = true;
        post.DepthOfField.Enabled = this[Feature.DepthOfField];
        post.ToneMapping.Mode = Curve ?? post.ToneMapping.Mode;
        return post;
    }

    /// <summary><paramref name="look"/> (the level's) with the overrides; a haze that is off ends at 0.</summary>
    public ForestLook Air(ForestLook look)
    {
        if (!this[Feature.Mist]) look.Mist.Mode = VolumetricFogMode.Off;
        else if (look.Mist.Mode == VolumetricFogMode.Off) look.Mist.Mode = VolumetricFogMode.On;
        if (!this[Feature.Haze]) look.HazeEnd = 0f;
        look.ContactShadows.Enabled = this[Feature.ContactShadows];
        return look;
    }
}
