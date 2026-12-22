using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Client;
using Yeti.Persistence;

namespace Yeti.Graphics;

/// <summary>How the window fills the screen, as a player setting.</summary>
public enum WindowDisplayMode
{
    /// <summary>A normal window.</summary>
    Windowed,
    /// <summary>A borderless window covering the monitor (<see cref="FullscreenMode.Borderless"/>).</summary>
    Borderless,
    /// <summary>Exclusive fullscreen (<see cref="FullscreenMode.Exclusive"/>).</summary>
    Exclusive,
}

/// <summary>
/// The player's graphics settings, saved with <see cref="Settings{T}"/> under <see cref="DefaultKey"/> by
/// <see cref="GraphicsSettingsPlugin"/>. Every field is optional: null means "the game's default" (its
/// <see cref="WindowConfig"/>, or <see cref="QualityTiers.DefaultTier"/>), so the saved file holds only what the player
/// changed, and a game that changes a default reaches every player who never touched it.
/// </summary>
/// <remarks>
/// Applied live: size, mode, monitor, vsync, frame cap, quality, anisotropy and render scale. Applied at the next launch:
/// <see cref="MsaaSamples"/> and <see cref="Backend"/> (<see cref="RestartFields"/>;
/// <see cref="GraphicsSettingsState.PendingRestart"/> says which changed). It describes the machine, not the player, so
/// it isn't meant for cloud sync.
/// </remarks>
public sealed class GraphicsSettings
{
    /// <summary>The storage key <see cref="GraphicsSettingsPlugin"/> uses by default: <c>settings/graphics.json</c>.</summary>
    public const string DefaultKey = "settings/graphics.json";

    /// <summary>The fields that apply only at the next launch: <c>MsaaSamples</c> and <c>Backend</c>.</summary>
    public static IReadOnlyList<string> RestartFields { get; } = [nameof(MsaaSamples), nameof(Backend)];

    /// <summary>The windowed drawable width in physical pixels; null: the game's <see cref="WindowConfig.Width"/>.</summary>
    public int? Width;

    /// <summary>The windowed drawable height in physical pixels; null: the game's <see cref="WindowConfig.Height"/>.</summary>
    public int? Height;

    /// <summary>Windowed or fullscreen; null: the game's <see cref="WindowConfig.Fullscreen"/> and <see cref="WindowConfig.FullscreenMode"/>.</summary>
    public WindowDisplayMode? Mode;

    /// <summary>The monitor index (<see cref="Window.Monitors"/>); null: the game's <see cref="WindowConfig.Monitor"/>.</summary>
    public int? Monitor;

    /// <summary>Vsync; null: the game's <see cref="WindowConfig.VSync"/>.</summary>
    public bool? VSync;

    /// <summary>Frame cap (0 uncapped); null: the game's <see cref="WindowConfig.TargetFps"/>.</summary>
    public int? TargetFps;

    /// <summary>MSAA samples (0, 2, 4, 8); null: the game's <see cref="WindowConfig.MsaaSamples"/>. Applies at the next launch.</summary>
    public int? MsaaSamples;

    /// <summary>A <see cref="QualityTier"/> name; null: <see cref="QualityTiers.DefaultTier"/>.</summary>
    public string? Quality;

    /// <summary>
    /// Anisotropic texture filtering (1 off, 2, 4, 8 or 16; clamped to 1..16 and to what the GPU supports); null: the
    /// quality tier's <see cref="QualityTier.Anisotropy"/>. Sharpens textures seen at grazing angles (distant terrain,
    /// floors). Applied live.
    /// </summary>
    public int? Anisotropy;

    /// <summary>
    /// The 3D render scale for temporal upscaling (<see cref="TemporalAntiAliasing.RenderScale"/>): 1 native, down to
    /// 0.25; the presets are <see cref="TemporalAntiAliasing.QualityScale"/> (0.77), <see cref="TemporalAntiAliasing.BalancedScale"/>
    /// (0.67) and <see cref="TemporalAntiAliasing.PerformanceScale"/> (0.5). Null: the quality tier's
    /// <see cref="QualityTier.RenderScale"/>. It reaches cameras that run temporal anti-aliasing and leave their own
    /// <see cref="TemporalAntiAliasing.RenderScale"/> at 0. Applied live.
    /// </summary>
    public float? RenderScale;

    /// <summary>
    /// Whether textures stream (<see cref="Graphics.TextureStreaming"/>); null: the game's choice, or the quality tier's
    /// <see cref="QualityTier.TextureStreaming"/>. Applied live on native Vulkan.
    /// </summary>
    public bool? TextureStreaming;

    /// <summary>
    /// The texture streaming budget in MiB (<see cref="Graphics.TextureStreaming.EffectiveBudgetBytes"/>); null: the game's
    /// own, or the quality tier's <see cref="QualityTier.TextureBudgetBytes"/>. Applied live.
    /// </summary>
    public int? TextureBudgetMegabytes;

    /// <summary>
    /// Whether ray tracing may run: false turns it off whatever the game and its scenes ask for; null or true leaves it to
    /// them and to the quality tier (<see cref="RenderQuality.RayTracing"/>). Applied live.
    /// </summary>
    public bool? RayTracing;

    /// <summary>A backend registered in <see cref="ClientBackends"/> (<c>"vulkan"</c>, <c>"sdl3"</c>, <c>"raylib"</c>); null: the game's own. Applies at the next launch.</summary>
    public string? Backend;

    /// <summary>A copy.</summary>
    public GraphicsSettings Clone() => (GraphicsSettings)MemberwiseClone();

    /// <summary>Common 16:9 and 16:10 sizes that fit in <paramref name="maxWidth"/> × <paramref name="maxHeight"/>, smallest first, for a resolution list.</summary>
    public static IReadOnlyList<(int Width, int Height)> CommonResolutions(int maxWidth, int maxHeight)
    {
        (int, int)[] all = [(1280, 720), (1280, 800), (1366, 768), (1440, 900), (1600, 900), (1680, 1050), (1920, 1080), (1920, 1200),
            (2560, 1440), (2560, 1600), (3200, 1800), (3840, 2160)];
        var list = new List<(int, int)>();
        foreach (var (w, h) in all)
            if (w <= maxWidth && h <= maxHeight) list.Add((w, h));
        if (list.Count == 0 && maxWidth > 0 && maxHeight > 0) list.Add((maxWidth, maxHeight));
        return list;
    }
}

/// <summary>
/// One graphics quality tier: caps and scales the renderers read through <see cref="RenderQuality"/>, plus the game's
/// own knobs (<see cref="Apply"/>). Game-owned data: the game replaces or edits <see cref="QualityTiers.Tiers"/>.
/// Caps never raise a value above the game's own setting (a 4096 shadow cap leaves a 2048 shadow map alone); the scales
/// multiply it.
/// </summary>
/// <param name="Name">The name settings store and menus show (or use as a localization key).</param>
public sealed record QualityTier(string Name)
{
    /// <summary>The largest shadow map resolution (directional cascades and local lights). Default 8192 (no cap).</summary>
    public int ShadowResolution { get; init; } = 8192;

    /// <summary>The most directional shadow cascades. Default 4.</summary>
    public int ShadowCascades { get; init; } = 4;

    /// <summary>Multiplies <see cref="ShadowSettings.Distance"/>. Default 1.</summary>
    public float ShadowDistance { get; init; } = 1;

    /// <summary>Whether SSAO may run (a camera's <c>PostProcess.AmbientOcclusion</c> with the SSAO method, or the deprecated <c>PostProcess.Ssao</c>, must also enable it). Default true.</summary>
    public bool Ssao { get; init; } = true;

    /// <summary>Whether bloom may run (a camera's <c>PostProcess.Bloom</c> must also enable it). Default true.</summary>
    public bool Bloom { get; init; } = true;

    /// <summary>Whether GTAO may run (a camera's <c>PostProcess.AmbientOcclusion</c> must also enable it; off at Low). Default true.</summary>
    public bool Gtao { get; init; } = true;

    /// <summary>
    /// Whether auto-exposure may meter with the compute histogram where the device has compute (High and
    /// Ultra); otherwise it averages with fragment passes. Default true.
    /// </summary>
    public bool ExposureHistogram { get; init; } = true;

    /// <summary>
    /// Whether depth of field may run (a camera's <c>PostProcess.DepthOfField</c> must also enable it;
    /// only Ultra among the default tiers). Default true.
    /// </summary>
    public bool DepthOfField { get; init; } = true;

    /// <summary>
    /// Whether temporal anti-aliasing may run (a camera's <c>PostProcess.TemporalAntiAliasing</c> must also enable it;
    /// Medium and up). Default true.
    /// </summary>
    public bool Taa { get; init; } = true;

    /// <summary>
    /// Whether screen-space reflections may run (a camera's <c>PostProcess.ScreenSpaceReflections</c> must also enable
    /// them; High and up). Default true.
    /// </summary>
    public bool Ssr { get; init; } = true;

    /// <summary>
    /// Whether screen-space reflections set to <see cref="SsrResolution.Auto"/> trace at full resolution
    /// (Ultra); else at half. Default false.
    /// </summary>
    public bool SsrFullResolution { get; init; }

    /// <summary>Whether image-based lighting from the sky may light PBR surfaces (<see cref="Lighting.Ibl"/> must also enable it). Default true.</summary>
    public bool Ibl { get; init; } = true;

    /// <summary>Whether the sky's and the probes' reflections may be used (off at Low). Default true.</summary>
    public bool IblSpecular { get; init; } = true;

    /// <summary>Whether baked <see cref="ReflectionProbe"/>s may light surfaces. Default true.</summary>
    public bool ReflectionProbes { get; init; } = true;

    /// <summary>
    /// Whether <see cref="ClusteredLightingMode.Auto"/> may light from light clusters where the device can build them
    /// (High and Ultra among the default tiers). Default true.
    /// </summary>
    public bool ClusteredLighting { get; init; } = true;

    /// <summary>
    /// Whether <see cref="VolumetricFogMode.Auto"/> may draw volumetric fog where the device can (High and
    /// Ultra among the default tiers). Default true.
    /// </summary>
    public bool VolumetricFog { get; init; } = true;

    /// <summary>
    /// Whether volumetric fog set to <see cref="VolumetricFogResolution.Auto"/> builds its full grid
    /// (Ultra); else half the tiles across and up. Default false.
    /// </summary>
    public bool VolumetricFogFullResolution { get; init; }

    /// <summary>
    /// Whether ray tracing may run at all, whatever <see cref="RayTracing.Mode"/> asks for. Default true, also in every
    /// default tier (the effects below have their own switches).
    /// </summary>
    public bool RayTracing { get; init; } = true;

    /// <summary>
    /// Whether ray-traced shadows in <see cref="RayTracedEffectMode.Auto"/> may run (High and Ultra among the
    /// default tiers; the ray-tracing scene must be on, <see cref="RayTracing.Mode"/>). Default true.
    /// </summary>
    public bool RayTracedShadows { get; init; } = true;

    /// <summary>Whether screen-space contact shadows (<see cref="Lighting.ContactShadows"/>) may run. Off at Low. Default true.</summary>
    public bool ContactShadows { get; init; } = true;

    /// <summary>Whether ray-traced ambient occlusion in <see cref="RayTracedEffectMode.Auto"/> may run (High and Ultra among the default tiers). Default true.</summary>
    public bool RayTracedAmbientOcclusion { get; init; } = true;

    /// <summary>Whether ray-traced reflections in <see cref="RayTracedEffectMode.Auto"/> may run (Ultra among the default tiers). Default true.</summary>
    public bool RayTracedReflections { get; init; } = true;

    /// <summary>Whether ray-traced global illumination in <see cref="RayTracedEffectMode.Auto"/> may run (Ultra among the default tiers). Default true.</summary>
    public bool RayTracedGlobalIllumination { get; init; } = true;

    /// <summary>Whether ray-traced effects at <see cref="RayTracingResolution.Auto"/> trace at full resolution (Ultra); else half. Default false.</summary>
    public bool RayTracingFullResolution { get; init; }

    /// <summary>
    /// Whether variable-rate shading in <see cref="VariableRateShadingMode.Auto"/> may run (Low and Medium among
    /// the default tiers, where frame time matters more than the last detail). Default true.
    /// </summary>
    public bool VariableRateShading { get; init; } = true;

    /// <summary>Multiplies <see cref="Lods.Bias"/>: below 1 drops detail sooner. Default 1.</summary>
    public float LodBias { get; init; } = 1;

    /// <summary>The share of scatter instances drawn (0..1), thinned evenly. Default 1.</summary>
    public float ScatterDensity { get; init; } = 1;

    /// <summary>Multiplies cameras' <c>LayerCullDistances</c> and scatter draw distances. Default 1.</summary>
    public float CullDistanceScale { get; init; } = 1;

    /// <summary>The most particles per emitter (with <see cref="Particles.MaxParticlesPerEmitter"/>, the smaller wins). Default 100 000.</summary>
    public int ParticleLimit { get; init; } = 100_000;

    /// <summary>
    /// The most GPU-simulated particles (with <see cref="GpuParticleSettings.Capacity"/>, the smaller wins). 0
    /// runs GPU emitters on the CPU. Default 1,000,000 (the default tiers: 0 Low and Medium, 1,000,000 High, 2,000,000 Ultra).
    /// </summary>
    public int GpuParticleCapacity { get; init; } = GpuParticleSettings.DefaultCapacity;

    /// <summary>
    /// The GPU foliage instance budget (with <see cref="FoliageSettings.MaxGpuInstances"/>, the smaller wins). 0
    /// places foliage layers on the CPU. Default 524,288 (the default tiers: 0 Low and Medium, 524,288 High, 1,048,576 Ultra).
    /// </summary>
    public int GpuFoliageInstances { get; init; } = FoliageSettings.DefaultGpuInstances;

    /// <summary>Multiplies every foliage layer's density. Default 1 (the default tiers: 0.4 Low, 0.7 Medium, 1 High, 1.25 Ultra).</summary>
    public float FoliageDensity { get; init; } = 1;

    /// <summary>Multiplies foliage rings and draw distances. Default 1 (the default tiers: 0.6 Low, 0.8 Medium, 1 High, 1.25 Ultra).</summary>
    public float FoliageDistance { get; init; } = 1;

    /// <summary>
    /// Whether textures stream (<see cref="Graphics.TextureStreaming"/>) unless the game sets
    /// <see cref="Graphics.TextureStreaming.Enabled"/> or the player <see cref="GraphicsSettings.TextureStreaming"/>. Default false, in
    /// every default tier.
    /// </summary>
    public bool TextureStreaming { get; init; }

    /// <summary>
    /// The memory budget of <see cref="Graphics.TextureStreaming"/>, in bytes, unless the game sets
    /// <see cref="Graphics.TextureStreaming.BudgetBytes"/> itself. Default 1 GiB (the default tiers: 256 MiB Low, 512 MiB Medium,
    /// 1 GiB High, 2 GiB Ultra).
    /// </summary>
    public long TextureBudgetBytes { get; init; } = 1L << 30;

    /// <summary>
    /// Anisotropic texture filtering (<see cref="RenderQuality.Anisotropy"/>): the most samples a mipmapped, linearly
    /// filtered, tiling texture takes along a grazing view (1 off, up to 16). Default 8 (the default tiers: 2 Low,
    /// 4 Medium, 8 High, 16 Ultra). The player's <see cref="GraphicsSettings.Anisotropy"/> overrides it.
    /// </summary>
    public int Anisotropy { get; init; } = RenderQuality.DefaultAnisotropy;

    /// <summary>
    /// The 3D render scale for temporal upscaling (<see cref="RenderQuality.RenderScale"/>): cameras that run temporal
    /// anti-aliasing and leave their own <see cref="TemporalAntiAliasing.RenderScale"/> at 0 render the scene at this
    /// fraction of their output's width and height and reconstruct it to the output. Default 1 (native; every default tier
    /// keeps 1, so upscaling is the game's or the player's choice). The player's <see cref="GraphicsSettings.RenderScale"/>
    /// overrides it.
    /// </summary>
    public float RenderScale { get; init; } = 1f;

    /// <summary>The game's own knobs, run when the tier becomes current (after <see cref="RenderQuality"/> is written).</summary>
    public Action<App>? Apply { get; init; }
}

/// <summary>
/// The quality tiers a game offers and the current one. A resource added by <see cref="GraphicsSettingsPlugin"/> (or
/// the game). <see cref="Set"/> writes the tier into <see cref="RenderQuality"/>, which the renderers read; scene
/// component data is never rewritten.
/// </summary>
/// <remarks>
/// The defaults (<see cref="Defaults"/>): <b>Low</b> (1024 shadows, 2 cascades, half shadow distance, no SSAO, GTAO or
/// bloom, LOD bias 0.6, half scatter, 0.6 cull distance, 2 000 particles, 256 MiB, PBR with the sky's diffuse light but
/// no image-based reflections or reflection probes), <b>Medium</b> (2048, 3 cascades, 0.75 distance, no SSAO, bloom,
/// LOD 0.8, 0.75 scatter, 0.8 cull, 10 000 particles, 512 MiB), <b>High</b> (2048, 4 cascades, everything at 1, 100 000
/// particles, 1 GiB) and <b>Ultra</b> (no shadow cap, 1.25 distance, LOD 1.25, 1.25 cull, 2 GiB). GPU particles: none
/// on Low and Medium (their emitters run on the CPU), 1,000,000 on High, 2,000,000 on Ultra. GPU foliage: none on Low
/// and Medium (layers place on the CPU, at 0.4 and 0.7 density and 0.6 and 0.8 distance), 524,288 instances on High,
/// 1,048,576 on Ultra with 1.25 density and distance. The post stack: GTAO from Medium up, the auto-exposure histogram
/// from High up (lower tiers meter with the fragment average), depth of field allowed on Ultra only (it still runs only
/// where a camera enables it). Clustered lighting: from High up (<see cref="ClusteredLightingMode.Auto"/>; Low and
/// Medium keep the uniform light arrays). Temporal effects: TAA from Medium up, screen-space reflections from High up,
/// at half resolution, and at full resolution on Ultra (each still runs only where a camera enables it). Volumetric
/// fog: from High up, at half resolution on High and full on Ultra (it still runs only where
/// <see cref="Lighting.VolumetricFog"/> enables it). Contact shadows: from Medium up (they still run only where
/// <see cref="Lighting.ContactShadows"/> enables them). Ray tracing (only while <see cref="RayTracing.Mode"/> turns the
/// scene on, off by default): shadows and ambient occlusion from High up, at half resolution on High and full on Ultra,
/// and reflections and global illumination on Ultra. Anisotropic texture filtering: 2× Low, 4× Medium, 8× High, 16×
/// Ultra. Render scale (temporal upscaling): 1 (native) on every tier.
/// </remarks>
public sealed class QualityTiers
{
    private App? _app;
    private RenderQuality? _quality;

    /// <summary>Creates the tier list: <paramref name="tiers"/>, or <see cref="Defaults"/>.</summary>
    public QualityTiers(IEnumerable<QualityTier>? tiers = null)
    {
        Tiers = [.. tiers ?? Defaults];
        Current = Find(DefaultTier) ?? (Tiers.Count > 0 ? Tiers[0] : new QualityTier("Default"));
    }

    /// <summary>Low, Medium, High and Ultra, as documented on the class.</summary>
    public static IReadOnlyList<QualityTier> Defaults { get; } =
    [
        new("Low")
        {
            ShadowResolution = 1024, ShadowCascades = 2, ShadowDistance = 0.5f, Ssao = false, Gtao = false, Bloom = false, LodBias = 0.6f,
            ExposureHistogram = false, DepthOfField = false, ClusteredLighting = false, Taa = false, Ssr = false, VolumetricFog = false,
            ScatterDensity = 0.5f, CullDistanceScale = 0.6f, ParticleLimit = 2_000, TextureBudgetBytes = 256L << 20,
            IblSpecular = false, ReflectionProbes = false, GpuParticleCapacity = 0,
            GpuFoliageInstances = 0, FoliageDensity = 0.4f, FoliageDistance = 0.6f,
            RayTracedShadows = false, RayTracedAmbientOcclusion = false, RayTracedReflections = false, RayTracedGlobalIllumination = false,
            Anisotropy = 2, ContactShadows = false,
        },
        new("Medium")
        {
            ShadowResolution = 2048, ShadowCascades = 3, ShadowDistance = 0.75f, Ssao = false, LodBias = 0.8f,
            ScatterDensity = 0.75f, CullDistanceScale = 0.8f, ParticleLimit = 10_000, TextureBudgetBytes = 512L << 20,
            GpuParticleCapacity = 0, ExposureHistogram = false, DepthOfField = false, ClusteredLighting = false, Ssr = false, VolumetricFog = false,
            GpuFoliageInstances = 0, FoliageDensity = 0.7f, FoliageDistance = 0.8f,
            RayTracedShadows = false, RayTracedAmbientOcclusion = false, RayTracedReflections = false, RayTracedGlobalIllumination = false,
            Anisotropy = 4,
        },
        new("High") { ShadowResolution = 2048, DepthOfField = false, RayTracedReflections = false, RayTracedGlobalIllumination = false, VariableRateShading = false },
        new("Ultra")
        {
            ShadowDistance = 1.25f, LodBias = 1.25f, CullDistanceScale = 1.25f, TextureBudgetBytes = 2L << 30, GpuParticleCapacity = 2_000_000,
            GpuFoliageInstances = 1_048_576, FoliageDensity = 1.25f, FoliageDistance = 1.25f, SsrFullResolution = true,
            VolumetricFogFullResolution = true, RayTracingFullResolution = true, VariableRateShading = false, Anisotropy = 16,
        },
    ];

    /// <summary>The tiers, in menu order. Edit it while building the app.</summary>
    public List<QualityTier> Tiers { get; }

    /// <summary>The tier used when the settings name none (or one that no longer exists). Default <c>"High"</c>.</summary>
    public string DefaultTier { get; set; } = "High";

    /// <summary>The current tier.</summary>
    public QualityTier Current { get; private set; }

    /// <summary>
    /// The player's anisotropy (<see cref="GraphicsSettings.Anisotropy"/>), which <see cref="Set"/> writes over the
    /// tier's; null keeps the tier's. Set by <see cref="GraphicsSettingsPlugin"/>.
    /// </summary>
    internal int? AnisotropyOverride { get; set; }

    /// <summary>
    /// The player's render scale (<see cref="GraphicsSettings.RenderScale"/>), which <see cref="Set"/> writes over the
    /// tier's; null keeps the tier's. Set by <see cref="GraphicsSettingsPlugin"/>.
    /// </summary>
    internal float? RenderScaleOverride { get; set; }

    /// <summary>The player's ray-tracing choice (<see cref="GraphicsSettings.RayTracing"/>): false turns it off in every tier. Set by <see cref="GraphicsSettingsPlugin"/>.</summary>
    internal bool? RayTracingOverride { get; set; }

    /// <summary>
    /// The player's texture streaming and budget (<see cref="GraphicsSettings.TextureStreaming"/>,
    /// <see cref="GraphicsSettings.TextureBudgetMegabytes"/>), which <see cref="Set"/> passes on; null leaves the game's or
    /// the tier's. Set by <see cref="GraphicsSettingsPlugin"/>.
    /// </summary>
    internal (bool? Enabled, int? Megabytes) TextureStreamingOverride { get; set; }

    /// <summary>Raised after <see cref="Set"/> changes the tier.</summary>
    public event Action<QualityTier>? Changed;

    /// <summary>The tier named <paramref name="name"/> (case-insensitive), or null.</summary>
    public QualityTier? Find(string? name)
    {
        if (name == null) return null;
        foreach (var t in Tiers)
            if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) return t;
        return null;
    }

    /// <summary>
    /// Makes <paramref name="name"/> (null: <see cref="DefaultTier"/>) current: writes it into <see cref="RenderQuality"/>
    /// and runs its <see cref="QualityTier.Apply"/>. An unknown name falls back to the default tier. Returns whether the
    /// named tier was found.
    /// </summary>
    public bool Set(string? name)
    {
        var tier = Find(name);
        var found = tier != null;
        tier ??= Find(DefaultTier) ?? (Tiers.Count > 0 ? Tiers[0] : null);
        if (tier == null) return false;
        var changed = !ReferenceEquals(tier, Current);
        Current = tier;
        _quality?.Apply(tier);
        if (_quality != null && AnisotropyOverride is { } anisotropy) _quality.Anisotropy = anisotropy;
        if (_quality != null && RayTracingOverride == false) _quality.RayTracing = false;
        if (_quality != null && RenderScaleOverride is { } renderScale) _quality.RenderScale = renderScale;
        if (_quality != null)
        {
            _quality.PlayerTextureStreaming = TextureStreamingOverride.Enabled;
            _quality.PlayerTextureBudgetBytes = TextureStreamingOverride.Megabytes is { } mib and > 0 ? (long)mib << 20 : null;
        }
        if (_app != null) tier.Apply?.Invoke(_app);
        if (changed) Changed?.Invoke(tier);
        return found;
    }

    /// <summary>Connects the tiers to the app's <see cref="RenderQuality"/>.</summary>
    internal void Attach(App app, RenderQuality quality)
    {
        _app = app;
        _quality = quality;
    }
}

/// <summary>
/// The caps and scales the renderers apply on top of the game's own settings: shadows, SSAO, bloom, LOD, scatter, cull
/// distances, particles, texture anisotropy and the render scale. A resource <see cref="ClientPlugin"/> adds; the defaults cap nothing. A
/// <see cref="QualityTier"/> writes it (<see cref="QualityTiers.Set"/>), or a game sets it directly.
/// </summary>
public sealed class RenderQuality
{
    /// <summary>The largest shadow map resolution, directional and local. Default no cap.</summary>
    public int MaxShadowResolution { get; set; } = int.MaxValue;

    /// <summary>The most directional cascades. Default 4.</summary>
    public int MaxShadowCascades { get; set; } = ShadowSettings.MaxCascades;

    /// <summary>Multiplies the shadow distance. Default 1.</summary>
    public float ShadowDistanceScale { get; set; } = 1;

    /// <summary>Whether SSAO may run. Default true.</summary>
    public bool Ssao { get; set; } = true;

    /// <summary>Whether bloom may run. Default true.</summary>
    public bool Bloom { get; set; } = true;

    /// <summary>Whether GTAO may run. Default true.</summary>
    public bool Gtao { get; set; } = true;

    /// <summary>Whether auto-exposure may meter with the compute histogram (else the fragment average). Default true.</summary>
    public bool ExposureHistogram { get; set; } = true;

    /// <summary>Whether depth of field may run. Default true.</summary>
    public bool DepthOfField { get; set; } = true;

    /// <summary>Whether temporal anti-aliasing may run (off at the Low tier). Default true.</summary>
    public bool Taa { get; set; } = true;

    /// <summary>Whether screen-space reflections may run (off below the High tier). Default true.</summary>
    public bool Ssr { get; set; } = true;

    /// <summary>Whether screen-space reflections in <see cref="SsrResolution.Auto"/> trace at full resolution (the Ultra tier). Default false.</summary>
    public bool SsrFullResolution { get; set; }

    /// <summary>Whether image-based lighting may run. Default true.</summary>
    public bool Ibl { get; set; } = true;

    /// <summary>Whether image-based reflections may run (off at the Low tier). Default true.</summary>
    public bool IblSpecular { get; set; } = true;

    /// <summary>Whether reflection probes may light surfaces (off at the Low tier). Default true.</summary>
    public bool ReflectionProbes { get; set; } = true;

    /// <summary>Whether <see cref="ClusteredLightingMode.Auto"/> may light from light clusters (off at Low and Medium). Default true.</summary>
    public bool ClusteredLighting { get; set; } = true;

    /// <summary>Whether <see cref="VolumetricFogMode.Auto"/> may draw volumetric fog (off at Low and Medium). Default true.</summary>
    public bool VolumetricFog { get; set; } = true;

    /// <summary>Whether volumetric fog in <see cref="VolumetricFogResolution.Auto"/> builds its full grid (the Ultra tier); else half. Default false.</summary>
    public bool VolumetricFogFullResolution { get; set; }

    /// <summary>Whether ray tracing may run at all, over <see cref="RayTracing.Mode"/> and a scene's <see cref="SceneLook.RayTracing"/>. Default true.</summary>
    public bool RayTracing { get; set; } = true;

    /// <summary>Whether ray-traced shadows in <see cref="RayTracedEffectMode.Auto"/> may run. Default true.</summary>
    public bool RayTracedShadows { get; set; } = true;

    /// <summary>Whether screen-space contact shadows (<see cref="Lighting.ContactShadows"/>) may run. Default true.</summary>
    public bool ContactShadows { get; set; } = true;

    /// <summary>Whether ray-traced ambient occlusion in <see cref="RayTracedEffectMode.Auto"/> may run. Default true.</summary>
    public bool RayTracedAmbientOcclusion { get; set; } = true;

    /// <summary>Whether ray-traced reflections in <see cref="RayTracedEffectMode.Auto"/> may run. Default true.</summary>
    public bool RayTracedReflections { get; set; } = true;

    /// <summary>Whether ray-traced global illumination in <see cref="RayTracedEffectMode.Auto"/> may run. Default true.</summary>
    public bool RayTracedGlobalIllumination { get; set; } = true;

    /// <summary>Whether ray-traced effects at <see cref="RayTracingResolution.Auto"/> trace at full resolution (the Ultra tier). Default false.</summary>
    public bool RayTracingFullResolution { get; set; }

    /// <summary>Whether variable-rate shading in <see cref="VariableRateShadingMode.Auto"/> may run. Default true.</summary>
    public bool VariableRateShading { get; set; } = true;

    /// <summary>Multiplies <see cref="Lods.Bias"/>. Default 1.</summary>
    public float LodBias { get; set; } = 1;

    /// <summary>The share of scatter instances drawn, 0..1. Default 1.</summary>
    public float ScatterDensity { get; set; } = 1;

    /// <summary>Multiplies layer cull distances and scatter draw distances. Default 1.</summary>
    public float CullDistanceScale { get; set; } = 1;

    /// <summary>The most particles per emitter. Default no cap.</summary>
    public int MaxParticlesPerEmitter { get; set; } = int.MaxValue;

    /// <summary>The most GPU-simulated particles (caps <see cref="GpuParticleSettings.Capacity"/>); 0 runs GPU emitters on the CPU. Default no cap.</summary>
    public int MaxGpuParticles { get; set; } = int.MaxValue;

    /// <summary>The GPU foliage instance budget (caps <see cref="FoliageSettings.MaxGpuInstances"/>); 0 places foliage on the CPU. Default no cap.</summary>
    public int MaxGpuFoliageInstances { get; set; } = int.MaxValue;

    /// <summary>Multiplies foliage densities. Default 1.</summary>
    public float FoliageDensity { get; set; } = 1;

    /// <summary>Multiplies foliage rings and draw distances. Default 1.</summary>
    public float FoliageDistance { get; set; } = 1;

    /// <summary>Whether textures stream, unless the game sets <see cref="Graphics.TextureStreaming.Enabled"/> itself. Default false.</summary>
    public bool TextureStreaming { get; set; }

    /// <summary>The player's choices (<see cref="GraphicsSettings.TextureStreaming"/>, <see cref="GraphicsSettings.TextureBudgetMegabytes"/>), which win over the game's; null for none. Set by <see cref="QualityTiers.Set"/>.</summary>
    internal bool? PlayerTextureStreaming { get; set; }

    /// <inheritdoc cref="PlayerTextureStreaming" />
    internal long? PlayerTextureBudgetBytes { get; set; }

    /// <summary>The texture memory budget in bytes, which <see cref="Graphics.TextureStreaming"/> follows. Default no limit (streaming then uses its own 512 MiB).</summary>
    public long TextureBudgetBytes { get; set; } = long.MaxValue;

    /// <summary>The anisotropy <see cref="Anisotropy"/> and <see cref="QualityTier.Anisotropy"/> start at: 8.</summary>
    public const int DefaultAnisotropy = 8;

    /// <summary>
    /// Anisotropic filtering for mipmapped, linearly filtered, tiling textures (terrain layers, material textures): 1
    /// off, up to 16, clamped to what the GPU supports. Depth, shadow, post-processing, UI, font and clamped lookups never
    /// use it. Changes apply on the next frame. Default <see cref="DefaultAnisotropy"/> (8).
    /// </summary>
    public int Anisotropy { get; set; } = DefaultAnisotropy;

    /// <summary><see cref="Anisotropy"/> clamped to 1..16.</summary>
    internal int AnisotropyLevel => Math.Clamp(Anisotropy, 1, 16);

    /// <summary>
    /// The 3D render scale for temporal upscaling: cameras that run temporal anti-aliasing and leave their own
    /// <see cref="TemporalAntiAliasing.RenderScale"/> at 0 render the scene at this fraction of their output's width and
    /// height (clamped to <see cref="TemporalAntiAliasing.MinRenderScale"/>..1), and the TAA resolve reconstructs it to the
    /// output. Native Vulkan and SDL3 only; the GL backend (no TAA) renders at the output size. Changes apply on the next
    /// frame. Default 1 (native).
    /// </summary>
    public float RenderScale { get; set; } = 1f;

    /// <summary>Writes <paramref name="tier"/>'s caps and scales.</summary>
    public void Apply(QualityTier tier)
    {
        ArgumentNullException.ThrowIfNull(tier);
        MaxShadowResolution = tier.ShadowResolution;
        MaxShadowCascades = tier.ShadowCascades;
        ShadowDistanceScale = tier.ShadowDistance;
        Ssao = tier.Ssao;
        Bloom = tier.Bloom;
        Gtao = tier.Gtao;
        ExposureHistogram = tier.ExposureHistogram;
        DepthOfField = tier.DepthOfField;
        Taa = tier.Taa;
        Ssr = tier.Ssr;
        SsrFullResolution = tier.SsrFullResolution;
        Ibl = tier.Ibl;
        IblSpecular = tier.IblSpecular;
        ReflectionProbes = tier.ReflectionProbes;
        ClusteredLighting = tier.ClusteredLighting;
        VolumetricFog = tier.VolumetricFog;
        VolumetricFogFullResolution = tier.VolumetricFogFullResolution;
        RayTracing = tier.RayTracing;
        RayTracedShadows = tier.RayTracedShadows;
        ContactShadows = tier.ContactShadows;
        RayTracedAmbientOcclusion = tier.RayTracedAmbientOcclusion;
        RayTracedReflections = tier.RayTracedReflections;
        RayTracedGlobalIllumination = tier.RayTracedGlobalIllumination;
        RayTracingFullResolution = tier.RayTracingFullResolution;
        VariableRateShading = tier.VariableRateShading;
        LodBias = tier.LodBias;
        ScatterDensity = tier.ScatterDensity;
        CullDistanceScale = tier.CullDistanceScale;
        MaxParticlesPerEmitter = tier.ParticleLimit;
        MaxGpuParticles = tier.GpuParticleCapacity;
        MaxGpuFoliageInstances = tier.GpuFoliageInstances;
        FoliageDensity = tier.FoliageDensity;
        FoliageDistance = tier.FoliageDistance;
        TextureStreaming = tier.TextureStreaming;
        TextureBudgetBytes = tier.TextureBudgetBytes;
        Anisotropy = tier.Anisotropy;
        RenderScale = tier.RenderScale;
    }

    /// <summary>Back to no caps (and the default <see cref="Anisotropy"/>).</summary>
    public void Reset()
    {
        MaxShadowResolution = int.MaxValue;
        MaxShadowCascades = ShadowSettings.MaxCascades;
        ShadowDistanceScale = 1;
        Ssao = Bloom = Ibl = IblSpecular = ReflectionProbes = Gtao = ExposureHistogram = DepthOfField = ClusteredLighting = Taa = Ssr = VolumetricFog = true;
        SsrFullResolution = VolumetricFogFullResolution = RayTracingFullResolution = false;
        RayTracing = RayTracedShadows = RayTracedAmbientOcclusion = RayTracedReflections = RayTracedGlobalIllumination = VariableRateShading = ContactShadows = true;
        LodBias = ScatterDensity = CullDistanceScale = 1;
        MaxParticlesPerEmitter = int.MaxValue;
        MaxGpuParticles = int.MaxValue;
        MaxGpuFoliageInstances = int.MaxValue;
        FoliageDensity = FoliageDistance = 1;
        TextureStreaming = false;
        TextureBudgetBytes = long.MaxValue;
        Anisotropy = DefaultAnisotropy;
        RenderScale = 1f;
    }

    /// <summary>The shadow settings with the caps applied.</summary>
    internal ShadowSettings Cap(ShadowSettings s)
    {
        var maxRes = Math.Max(256, MaxShadowResolution);
        if (s.Resolution > maxRes) s.Resolution = maxRes;
        if (s.LocalResolution > maxRes) s.LocalResolution = maxRes;
        if (s.Cascades > Math.Max(1, MaxShadowCascades)) s.Cascades = Math.Max(1, MaxShadowCascades);
        if (ShadowDistanceScale > 0 && float.IsFinite(ShadowDistanceScale)) s.Distance *= ShadowDistanceScale;
        return s;
    }

    /// <summary>A usable cull scale (positive and finite, else 1).</summary>
    internal float CullScale => CullDistanceScale > 0 && float.IsFinite(CullDistanceScale) ? CullDistanceScale : 1f;

    /// <summary>A usable LOD bias multiplier.</summary>
    internal float LodScale => LodBias > 0 && float.IsFinite(LodBias) ? LodBias : 1f;

    /// <summary>Whether scatter instance <paramref name="index"/> is kept at <see cref="ScatterDensity"/>: an even, stable thinning.</summary>
    internal static bool KeepInstance(int index, float density)
    {
        if (!(density < 1f)) return true;
        if (!(density > 0f)) return false;
        var h = (uint)index * 2654435761u; // Knuth's multiplicative hash: neighbours spread over the range
        return (h >> 8) * (1f / (1 << 24)) < density;
    }
}

/// <summary>
/// The backends a game ships, by name, so a graphics setting can pick one at the next launch. Yeti's own three are
/// registered by default: <c>"vulkan"</c> (native, the default on Windows and Linux), <c>"sdl3"</c> (the
/// default on macOS) and <c>"raylib"</c> (OpenGL 3.3, frozen); register others, or replace these, with their factory,
/// for example <c>backends.Register("mine", MyBackend.Create)</c>. A resource added by <see cref="GraphicsSettingsPlugin"/>.
/// </summary>
public sealed class ClientBackends
{
    /// <summary>The raylib backend's name (OpenGL 3.3; frozen, used only when a game or the player picks it).</summary>
    public const string Raylib = "raylib";

    /// <summary>The SDL3 backend's name (SDL_gpu on Vulkan, Metal on macOS; the default on macOS).</summary>
    public const string Sdl3 = "sdl3";

    /// <summary>The native Vulkan backend's name (the default on Windows and Linux).</summary>
    public const string Vulkan = "vulkan";

    /// <summary>
    /// The engine's default backend's name on this machine (what a game gets with <c>WindowConfig.Backend</c> null):
    /// <see cref="Vulkan"/> when a GPU meets the native baseline, else <see cref="Sdl3"/> when SDL3's device can run
    /// (below the baseline, and on macOS), else <see cref="Raylib"/> (no Vulkan driver). Probed once per process.
    /// </summary>
    public static string Default => Client.DefaultBackend.Name;

    private readonly List<(string Name, Func<ClientBackend> Create)> _backends =
        [(Vulkan, Client.DefaultBackend.CreateVulkan), (Sdl3, Client.DefaultBackend.CreateSdl3), (Raylib, Client.DefaultBackend.CreateRaylib)];

    /// <summary>Registers (or replaces) a backend under <paramref name="name"/> (case-insensitive).</summary>
    public ClientBackends Register(string name, Func<ClientBackend> create)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(create);
        var i = IndexOf(name);
        if (i >= 0) _backends[i] = (name, create);
        else _backends.Add((name, create));
        return this;
    }

    /// <summary>Registers a backend in an object initializer: <c>Backends = { ["sdl3"] = Sdl3Backend.Create }</c>.</summary>
    public Func<ClientBackend> this[string name]
    {
        get => IndexOf(name) is var i and >= 0 ? _backends[i].Create : throw new KeyNotFoundException($"No backend named '{name}'.");
        set => Register(name, value);
    }

    /// <summary>The registered names, in order.</summary>
    public IReadOnlyList<string> Names => _backends.Select(static b => b.Name).ToArray();

    /// <summary>Whether <paramref name="name"/> is registered.</summary>
    public bool Contains(string? name) => name != null && IndexOf(name) >= 0;

    /// <summary>Creates the backend named <paramref name="name"/>, or null when none is registered.</summary>
    public ClientBackend? Create(string? name) => name != null && IndexOf(name) is var i and >= 0 ? _backends[i].Create() : null;

    private int IndexOf(string name)
    {
        for (var i = 0; i < _backends.Count; i++)
            if (string.Equals(_backends[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}

/// <summary>
/// What <see cref="GraphicsSettingsPlugin"/> launched with and what is waiting for a restart. A resource.
/// </summary>
public sealed class GraphicsSettingsState
{
    internal GraphicsSettingsState(Settings<GraphicsSettings> settings, string launchedBackend, string? fallbackFrom)
    {
        Settings = settings;
        LaunchedBackend = launchedBackend;
        BackendFallback = fallbackFrom;
    }

    /// <summary>The saved settings.</summary>
    public Settings<GraphicsSettings> Settings { get; }

    /// <summary>The MSAA samples the window opened with.</summary>
    public int LaunchedMsaaSamples { get; private set; }

    /// <summary>The backend the app runs on (its <see cref="ClientBackend.Name"/>).</summary>
    public string LaunchedBackend { get; private set; }

    /// <summary>
    /// The backend the settings asked for that failed to start at the last launch (it never presented a frame), so this
    /// launch fell back to the game's default and cleared the setting; null when nothing failed. A menu can tell the player.
    /// </summary>
    public string? BackendFallback { get; }

    /// <summary>The window config the app was built with, once <see cref="ClientPlugin"/> has run.</summary>
    internal WindowConfig? Config { get; set; }

    /// <summary>
    /// The fields of <paramref name="settings"/> (default: the saved <see cref="Settings"/> value) that differ from what
    /// the app launched with and apply only after a restart (a subset of <see cref="GraphicsSettings.RestartFields"/>).
    /// </summary>
    public IReadOnlyList<string> PendingRestart(GraphicsSettings? settings = null)
    {
        settings ??= Settings.Value;
        List<string> pending = [];
        var msaa = settings.MsaaSamples ?? Config?.MsaaSamples ?? LaunchedMsaaSamples;
        if (msaa != LaunchedMsaaSamples) pending.Add(nameof(GraphicsSettings.MsaaSamples));
        var backend = settings.Backend ?? DefaultBackendName;
        if (!string.Equals(backend, LaunchedBackend, StringComparison.OrdinalIgnoreCase)) pending.Add(nameof(GraphicsSettings.Backend));
        return pending;
    }

    /// <summary>The backend the game uses when the settings name none.</summary>
    internal string DefaultBackendName { get; set; } = ClientBackends.Default;

    /// <summary>The backend the settings ask for, checked against <see cref="Backends"/>; null: the game's own.</summary>
    internal string? RequestedBackend { get; init; }

    internal ClientBackends? Backends { get; init; }

    internal ISaveStorage? Storage { get; init; }

    internal ILogger? Log { get; init; }

    /// <summary>Whether the window config was built with <see cref="WindowConfig.With"/> of the saved settings.</summary>
    internal bool ConfigHasSettings { get; private set; }

    private bool _marker;

    /// <summary>
    /// Called by <see cref="ClientPlugin"/> before it opens anything: the config with the saved settings and, when they
    /// pick a backend other than the game's, that backend (writing the crash-loop guard's marker first).
    /// </summary>
    internal WindowConfig Prepare(WindowConfig config)
    {
        var result = config.With(Settings.Value);
        ConfigHasSettings = true;
        var gameDefault = config.Backend?.Name ?? ClientBackends.Default;
        if (RequestedBackend is { } name && !string.Equals(name, gameDefault, StringComparison.OrdinalIgnoreCase)
            && Backends?.Create(name) is { } backend)
        {
            try
            {
                _markerStarted = DateTimeOffset.UtcNow;
                Storage?.Write(GraphicsSettingsPlugin.PendingMarkerKey, LaunchGuard.Marker(name, Environment.ProcessId, _markerStarted, crashReportsArmed: false));
                _marker = true;
                _trial = name;
            }
            catch (IOException e)
            {
                Log?.LogWarning("The backend marker couldn't be written ({Reason}); the crash-loop guard is off for this launch", e.Message);
            }
            result = result with { Backend = backend };
        }
        DefaultBackendName = gameDefault;
        return result;
    }

    /// <summary>Records what the window opens with.</summary>
    internal void Launched(WindowConfig config, string backendName)
    {
        Config = config;
        LaunchedMsaaSamples = config.MsaaSamples;
        LaunchedBackend = backendName;
        if (!ConfigHasSettings) DefaultBackendName = backendName; // built without the settings: its backend is the game's own
    }

    private DateTimeOffset _markerStarted;
    private string? _trial;

    /// <summary>The backend this launch is trying out (a marker is pending), for crash reports; null otherwise.</summary>
    internal string? TrialBackend => _marker ? _trial : null;

    /// <summary>
    /// Once crash reporting has armed (<see cref="App.Run"/>), records in the marker that this launch's session is
    /// tracked, so the next launch can ask the crash reports whether it really ended badly (<see cref="LaunchGuard"/>).
    /// </summary>
    internal void NoteCrashSession(bool armed)
    {
        if (!_marker || !armed || _trial == null) return;
        try { Storage?.Write(GraphicsSettingsPlugin.PendingMarkerKey, LaunchGuard.Marker(_trial, Environment.ProcessId, _markerStarted, crashReportsArmed: true)); }
        catch (IOException e) { Log?.LogWarning("The backend marker couldn't be updated ({Reason})", e.Message); }
    }

    /// <summary>Removes the crash-loop guard's marker, if this launch wrote one.</summary>
    internal void ClearMarker()
    {
        if (!_marker) return;
        _marker = false;
        try { Storage?.Delete(GraphicsSettingsPlugin.PendingMarkerKey); }
        catch (IOException e) { Log?.LogWarning("The backend marker couldn't be removed ({Reason})", e.Message); }
    }
}
