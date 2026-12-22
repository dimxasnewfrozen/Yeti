using Yeti;
using Yeti.Atmosphere;
using Yeti.Graphics;

namespace Wildwood.Client;

/// <summary>
/// Applies the <see cref="DevLook"/> overrides each frame while there are any, and puts the level's look back once there
/// are none. While nothing is overridden it only reads: the level's components and the engine's resources are the
/// authored look, so a restarted level or an Inspector edit is picked up. (<c>LookSystem</c> applies the light and air,
/// <c>DressingSystem</c> the leaves and the foliage's placement.)
/// </summary>
internal sealed class DevLookSystem(DevLook look) : GameSystem
{
    private Query<HuntCamera, PostProcess> _cameras = null!;
    private Query<TimeOfDay> _clocks = null!;
    private Entity _camera, _clock;
    private bool _applied, _anisotropy, _tier;
    private int _authoredAnisotropy;
    private string? _authoredTier;

    protected override void OnAttach() => (_cameras, _clocks) = (World.Query<HuntCamera, PostProcess>(), World.Query<TimeOfDay>());

    protected override void OnUpdate()
    {
        Entity camera = default, clock = default;
        foreach (var chunk in _cameras.Chunks)
            if (chunk.Length > 0) camera = chunk.Entities[0];
        foreach (var chunk in _clocks.Chunks)
            if (chunk.Length > 0) clock = chunk.Entities[0];
        if (!camera.IsAlive) return;

        // A level that was spawned again brings its own look, whatever is overridden.
        if (!_applied || camera != _camera) look.Authored.Post = camera.Get<PostProcess>();
        if (clock.IsAlive && (!_applied || clock != _clock)) look.Authored.Hours = clock.Get<TimeOfDay>().Hours;
        if (!_applied) Read(look.Authored);
        (_camera, _clock) = (camera, clock);
        if (!look.Changed && !_applied) return;

        _applied = look.Changed;
        camera.Get<PostProcess>() = look.Post();
        if (clock.IsAlive) clock.Get<TimeOfDay>().Hours = look.Hour ?? look.Authored.Hours;
        Write(look.Authored);
        WriteQuality();
    }

    private void Read(AuthoredLook from)
    {
        var rt = Resources.Get<RayTracing>();
        (from.RayTracing, from.RtShadows, from.RtOcclusion) = (rt.Mode, rt.Shadows.Mode, rt.AmbientOcclusion.Mode);
        (from.RtReflections, from.RtGi) = (rt.Reflections.Mode, rt.GlobalIllumination.Mode);
        from.Vrs = Resources.Get<VariableRateShading>().Mode;
        from.Meshlets = Resources.Get<MeshletRendering>().Mode;
        from.Wind = Resources.Get<Wind>().Strength;
        var foliage = Resources.Get<FoliageSettings>();
        (from.FoliageWind, from.FoliageGusts, from.HiZ) = (foliage.WindStrength, foliage.GustStrength, foliage.HiZCulling);
        var lighting = Resources.Get<Lighting>();
        (from.Ibl, from.Model) = (lighting.Ibl.Enabled, lighting.Model);
    }

    private void Write(AuthoredLook from)
    {
        WriteRayTracing(Resources.Get<RayTracing>(), from);
        Resources.Get<VariableRateShading>().Mode = look[Feature.Vrs] == from.Has(Feature.Vrs) ? from.Vrs
            : look[Feature.Vrs] ? VariableRateShadingMode.On : VariableRateShadingMode.Off;
        Resources.Get<MeshletRendering>().Mode = look[Feature.Meshlets] ? MeshletRenderingMode.Auto : MeshletRenderingMode.Off;
        var (wind, foliage) = (look[Feature.Wind], Resources.Get<FoliageSettings>());
        Resources.Get<Wind>().Strength = wind ? from.Wind : 0f;
        (foliage.WindStrength, foliage.GustStrength) = wind ? (from.FoliageWind, from.FoliageGusts) : (0f, 0f);
        foliage.HiZCulling = look[Feature.HiZ];
        var lighting = Resources.Get<Lighting>();
        lighting.Ibl = lighting.Ibl with { Enabled = look[Feature.Ibl] };
        lighting.Model = look[Feature.Pbr] ? LightingModel.Pbr : LightingModel.Classic;
    }

    /// <summary>The ray-tracing scene on while any effect is, and each effect on (whatever the quality tier) or off.</summary>
    private void WriteRayTracing(RayTracing rt, AuthoredLook from)
    {
        if (!look.ChangesRayTracing)
        {
            (rt.Mode, rt.Shadows.Mode, rt.AmbientOcclusion.Mode) = (from.RayTracing, from.RtShadows, from.RtOcclusion);
            (rt.Reflections.Mode, rt.GlobalIllumination.Mode) = (from.RtReflections, from.RtGi);
            return;
        }
        rt.Shadows.Mode = Effect(Feature.RtShadows);
        rt.AmbientOcclusion.Mode = Effect(Feature.RtOcclusion);
        rt.Reflections.Mode = Effect(Feature.RtReflections);
        rt.GlobalIllumination.Mode = Effect(Feature.RtGi);
        rt.Mode = look[Feature.RtShadows] || look[Feature.RtOcclusion] || look[Feature.RtReflections] || look[Feature.RtGi]
            ? RayTracingMode.Auto : RayTracingMode.Off;
    }

    private RayTracedEffectMode Effect(Feature feature) => look[feature] ? RayTracedEffectMode.On : RayTracedEffectMode.Off;

    /// <summary>The quality tier (not saved: the player's settings keep theirs) and the anisotropy, which a tier also sets.</summary>
    private void WriteQuality()
    {
        if (Resources.TryGet<QualityTiers>(out var tiers) && (look.Tier != null || _tier))
        {
            if (!_tier) _authoredTier = tiers.Current.Name;
            _tier = look.Tier != null;
            var tier = look.Tier ?? _authoredTier;
            if (tiers.Current.Name != tier)
            {
                tiers.Set(tier);
                _anisotropy = false; // the tier wrote its own
            }
        }
        if (look.Anisotropy == null && !_anisotropy) return;
        var quality = Resources.Get<RenderQuality>();
        if (!_anisotropy) _authoredAnisotropy = quality.Anisotropy;
        _anisotropy = look.Anisotropy != null;
        quality.Anisotropy = look.Anisotropy ?? _authoredAnisotropy;
    }
}
