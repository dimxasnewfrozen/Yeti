using System.Numerics;
using Yeti.Scenes;

namespace Yeti.Graphics;

/// <summary>
/// A scene's look, saved with it: the lighting, shadows, fog and wind a level is designed with, and which optional
/// effects it wants. Put it on the scene's settings entity, beside <see cref="SceneSettings"/> (which holds the ambient
/// light, distance fog and how far shadows reach); the editor's Lighting panel edits both. While its scene is the active
/// one, the client applies the values that are set to its resources. An unset (<c>null</c>) value leaves the engine's or
/// the game's own setting alone.
/// </summary>
/// <remarks>
/// <para><b>Cameras without post-processing.</b> A <see cref="PostProcess"/> on the same entity is the scene's default:
/// every 3D camera without a <see cref="PostProcess"/> of its own uses it (and 2D cameras too, with
/// <see cref="PostProcess2DCameras"/>). A camera opts out with its own, turned off.</para>
/// <para><b>Which entity.</b> As for <see cref="SceneSettings"/>: the one in the active scene, or with no active scene the
/// one with the lowest id.</para>
/// <para><b>What wins.</b> The scene's value is written when the scene becomes active and whenever that value changes,
/// not every frame. So a game that sets the resource afterwards keeps its value until then. When a value is unset, or the
/// scene unloads, the resource gets back what it held before the scene set it. A <see cref="Yeti.Atmosphere.TimeOfDay"/>
/// or a <see cref="Sky"/> that drives the ambient light writes it every frame and so wins over
/// <see cref="GroundAmbient"/>.</para>
/// <para><b>Limits.</b> The player's settings and the quality tier (<see cref="RenderQuality"/>) are applied on top when
/// drawing, so a scene can ask for an effect but never force it: the switches here mean "where the tier and the device
/// allow it".</para>
/// </remarks>
public struct SceneLook : IComponent
{
    /// <summary>The ambient light from below, for surfaces facing down (<see cref="Lighting.GroundAmbient"/>). The light from above is the scene settings' ambient.</summary>
    [Header("Ambient light"), OmitDefault]
    public AmbientLight? GroundAmbient;

    /// <summary>How the built-in shaders light surfaces: physically based, or the classic look (<see cref="Lighting.Model"/>).</summary>
    [OmitDefault]
    public LightingModel? LightingModel;

    /// <summary>Light and reflections from the sky (<see cref="Lighting.Ibl"/>).</summary>
    [OmitDefault]
    public ImageBasedLighting? SkyLighting;

    /// <summary>Whether a scene with no lights gets a default one, so nothing is black (<see cref="Lighting.UseDefaultLight"/>).</summary>
    [OmitDefault]
    public bool? UseDefaultLight;

    /// <summary>The direction the default light shines in (<see cref="Lighting.DefaultLightDirection"/>).</summary>
    [OmitDefault]
    public Vector3? DefaultLightDirection;

    /// <summary>A surface shader for every mesh without its own, in place of the built-in one (<see cref="Lighting.Shader"/>). None leaves it alone.</summary>
    [OmitDefault]
    public Shader SurfaceShader;

    /// <summary>Whether lights cast shadows at all (<see cref="ShadowSettings.Enabled"/>).</summary>
    [Header("Shadows"), OmitDefault]
    public bool? Shadows;

    /// <summary>The size of each of the sun's shadow maps (<see cref="ShadowSettings.Resolution"/>). Larger is sharper and costs more.</summary>
    [Range(256, 8192), Step(256), Unit(FieldUnit.Pixels), OmitDefault]
    public int? ShadowResolution;

    /// <summary>How many maps the sun's shadow is split into, sharper near the camera (<see cref="ShadowSettings.Cascades"/>). Use 3 or 4 for long distances.</summary>
    [Range(1, ShadowSettings.MaxCascades), OmitDefault]
    public int? ShadowCascades;

    /// <summary>How the maps are spread: 0 evenly, 1 with much more detail up close (<see cref="ShadowSettings.CascadeSplitLambda"/>).</summary>
    [Range(0, 1), OmitDefault]
    public float? CascadeSplit;

    /// <summary>How softly one map blends into the next, as a share of its depth (<see cref="ShadowSettings.CascadeBlend"/>).</summary>
    [Range(0, 0.5), OmitDefault]
    public float? CascadeBlend;

    /// <summary>How soft shadow edges are: 0 hard, 1 or 2 softer (<see cref="ShadowSettings.Softness"/>).</summary>
    [Range(0, 2), OmitDefault]
    public int? ShadowSoftness;

    /// <summary>Raise it when surfaces show striped shadows on themselves; too high detaches shadows from their objects (<see cref="ShadowSettings.DepthBias"/>).</summary>
    [Range(0), Step(0.05), OmitDefault]
    public float? ShadowDepthBias;

    /// <summary>Like the depth bias, but pushes along the surface's normal (<see cref="ShadowSettings.NormalBias"/>).</summary>
    [Range(0), Step(0.05), OmitDefault]
    public float? ShadowNormalBias;

    /// <summary>The size of a spot light's shadow map, and of each side of a point light's (<see cref="ShadowSettings.LocalResolution"/>).</summary>
    [Range(128, 4096), Step(128), Unit(FieldUnit.Pixels), OmitDefault]
    public int? LocalShadowResolution;

    /// <summary>Objects closer to a spot or point light than this cast no shadow (<see cref="ShadowSettings.LocalNear"/>).</summary>
    [Range(0), Step(0.01), Unit(FieldUnit.Meters), OmitDefault]
    public float? LocalShadowNear;

    /// <summary>Small shadows where things touch, such as feet and grass on the ground (<see cref="Lighting.ContactShadows"/>).</summary>
    [OmitDefault]
    public ContactShadows? ContactShadows;

    /// <summary>
    /// Volumetric fog and light shafts (<see cref="Lighting.VolumetricFog"/>). In a scene,
    /// <see cref="VolumetricFogMode.On"/> means <see cref="VolumetricFogMode.Auto"/>: the quality tier still decides.
    /// </summary>
    [Header("Fog and edges"), OmitDefault]
    public VolumetricFog? VolumetricFog;

    /// <summary>Whether the edges of cut-out textures and thin leaves are smoothed (<see cref="Lighting.AntiAliasCutouts"/>).</summary>
    [OmitDefault]
    public bool? AntiAliasCutouts;

    /// <summary>
    /// The wind's direction across the ground (X and Z), for everything that sways: <see cref="Wind.Direction"/> and
    /// foliage layers' <see cref="FoliageSettings.WindDirection"/>.
    /// </summary>
    [Header("Wind"), OmitDefault]
    public Vector2? WindDirection;

    /// <summary>How hard the steady wind blows; 0 is still, 1 is normal (<see cref="Wind.Strength"/>).</summary>
    [Range(0, SoftMax = 5), OmitDefault]
    public float? WindStrength;

    /// <summary>How much a gust adds to the strength at its peak; 0 for a steady wind (<see cref="Wind.GustStrength"/>).</summary>
    [Range(0, SoftMax = 5), OmitDefault]
    public float? GustStrength;

    /// <summary>The size of a gust (<see cref="Wind.GustScale"/>).</summary>
    [Range(0.01), Unit(FieldUnit.Meters), OmitDefault]
    public float? GustSize;

    /// <summary>How fast gusts travel (<see cref="Wind.GustSpeed"/>).</summary>
    [Unit(FieldUnit.MetersPerSecond), OmitDefault]
    public float? GustSpeed;

    /// <summary>How far the steady wind pushes the tops of grass and foliage layers (<see cref="FoliageSettings.WindStrength"/>).</summary>
    [Range(0), Step(0.01), Unit(FieldUnit.Meters), OmitDefault]
    public float? FoliageBend;

    /// <summary>Whether ray-traced effects may run (<see cref="RayTracing.Mode"/>), where the GPU, the quality tier and the player allow them.</summary>
    [Header("Ray tracing"), OmitDefault]
    public bool? RayTracing;

    /// <summary>Whether ray tracing draws the shadows (<see cref="RayTracing.Shadows"/>).</summary>
    [OmitDefault]
    public bool? RayTracedShadows;

    /// <summary>Whether ray tracing draws ambient occlusion (<see cref="RayTracing.AmbientOcclusion"/>).</summary>
    [OmitDefault]
    public bool? RayTracedOcclusion;

    /// <summary>Whether ray tracing draws reflections (<see cref="RayTracing.Reflections"/>).</summary>
    [OmitDefault]
    public bool? RayTracedReflections;

    /// <summary>Whether ray tracing bounces light between surfaces (<see cref="RayTracing.GlobalIllumination"/>).</summary>
    [OmitDefault]
    public bool? RayTracedBounceLight;

    /// <summary>
    /// Whether flat, fast-moving or foggy areas may be shaded more coarsely to save time
    /// (<see cref="VariableRateShading.Mode"/>), where the GPU and the quality tier allow it.
    /// </summary>
    [Header("Shading rate"), OmitDefault]
    public bool? VariableRateShading;

    /// <summary>How readily areas go coarse (<see cref="VariableRateShading.Aggressiveness"/>).</summary>
    [Range(0, 1), OmitDefault]
    public float? ShadingAggressiveness;

    /// <summary>The coarsest shading allowed (<see cref="VariableRateShading.MaxRate"/>).</summary>
    [OmitDefault]
    public ShadingRateLevel? CoarsestShading;

    /// <summary>
    /// Whether the scene's <see cref="PostProcess"/> (on this entity) also applies to 2D cameras without their own. Off by
    /// default: a 2D camera drawn over the 3D view would hide it, because post-processing makes its viewport opaque.
    /// </summary>
    [Header("Post-processing"), OmitDefault]
    public bool PostProcess2DCameras;
}

/// <summary>
/// The <see cref="SceneLook"/> in effect: finds it each frame, applies its values to the client's resources when they
/// change and gives back what it replaced, and hands cameras the scene's default <see cref="PostProcess"/>.
/// </summary>
internal sealed class ActiveSceneLook
{
    private readonly ActiveSceneSettings? _scenes;
    private readonly Query<SceneLook>? _looks;
    private readonly List<Setting> _settings = [];
    private readonly Dictionary<string, Setting> _byName = new(StringComparer.Ordinal);
    private bool _any;

    /// <summary>
    /// Without <paramref name="scenes"/> (no ScenesPlugin) nothing is ever applied. <paramref name="keepRayTracing"/> and
    /// <paramref name="keepShadingRate"/> leave those resources alone: a debug switch set them for a measurement.
    /// </summary>
    public ActiveSceneLook(World world, ActiveSceneSettings? scenes, Lighting lighting, Wind wind, FoliageSettings foliage, RayTracing rays,
        VariableRateShading rate, bool keepRayTracing = false, bool keepShadingRate = false)
    {
        _scenes = scenes;
        _looks = scenes != null ? world.Query<SceneLook>() : null;

        AddNullable(nameof(SceneLook.GroundAmbient), static (in l) => l.GroundAmbient, () => lighting.GroundAmbient, v => lighting.GroundAmbient = v);
        Add(nameof(SceneLook.LightingModel), static (in l) => l.LightingModel, () => lighting.Model, v => lighting.Model = v);
        Add(nameof(SceneLook.SkyLighting), static (in l) => l.SkyLighting, () => lighting.Ibl, v => lighting.Ibl = v);
        Add(nameof(SceneLook.UseDefaultLight), static (in l) => l.UseDefaultLight, () => lighting.UseDefaultLight, v => lighting.UseDefaultLight = v);
        Add(nameof(SceneLook.DefaultLightDirection), static (in l) => l.DefaultLightDirection, () => lighting.DefaultLightDirection, v => lighting.DefaultLightDirection = v);
        Add(nameof(SceneLook.SurfaceShader), static (in l) => l.SurfaceShader.IsValid ? l.SurfaceShader : null, () => lighting.Shader, v => lighting.Shader = v);

        AddShadow(nameof(SceneLook.Shadows), static (in l) => l.Shadows, static s => s.Enabled, static (ref ShadowSettings s, bool v) => s.Enabled = v);
        AddShadow(nameof(SceneLook.ShadowResolution), static (in l) => l.ShadowResolution, static s => s.Resolution, static (ref ShadowSettings s, int v) => s.Resolution = v);
        AddShadow(nameof(SceneLook.ShadowCascades), static (in l) => l.ShadowCascades, static s => s.Cascades, static (ref ShadowSettings s, int v) => s.Cascades = v);
        AddShadow(nameof(SceneLook.CascadeSplit), static (in l) => l.CascadeSplit, static s => s.CascadeSplitLambda, static (ref ShadowSettings s, float v) => s.CascadeSplitLambda = v);
        AddShadow(nameof(SceneLook.CascadeBlend), static (in l) => l.CascadeBlend, static s => s.CascadeBlend, static (ref ShadowSettings s, float v) => s.CascadeBlend = v);
        AddShadow(nameof(SceneLook.ShadowSoftness), static (in l) => l.ShadowSoftness, static s => s.Softness, static (ref ShadowSettings s, int v) => s.Softness = v);
        AddShadow(nameof(SceneLook.ShadowDepthBias), static (in l) => l.ShadowDepthBias, static s => s.DepthBias, static (ref ShadowSettings s, float v) => s.DepthBias = v);
        AddShadow(nameof(SceneLook.ShadowNormalBias), static (in l) => l.ShadowNormalBias, static s => s.NormalBias, static (ref ShadowSettings s, float v) => s.NormalBias = v);
        AddShadow(nameof(SceneLook.LocalShadowResolution), static (in l) => l.LocalShadowResolution, static s => s.LocalResolution, static (ref ShadowSettings s, int v) => s.LocalResolution = v);
        AddShadow(nameof(SceneLook.LocalShadowNear), static (in l) => l.LocalShadowNear, static s => s.LocalNear, static (ref ShadowSettings s, float v) => s.LocalNear = v);
        Add(nameof(SceneLook.ContactShadows), static (in l) => l.ContactShadows, () => lighting.ContactShadows, v => lighting.ContactShadows = v);

        Add(nameof(SceneLook.VolumetricFog), static (in l) => l.VolumetricFog, () => lighting.VolumetricFog, v =>
        {
            if (v.Mode == VolumetricFogMode.On) v.Mode = VolumetricFogMode.Auto; // the quality tier wins over a scene
            lighting.VolumetricFog = v;
        });
        Add(nameof(SceneLook.AntiAliasCutouts), static (in l) => l.AntiAliasCutouts, () => lighting.AntiAliasCutouts, v => lighting.AntiAliasCutouts = v);

        Add(nameof(SceneLook.WindDirection), static (in l) => l.WindDirection, () => wind.Direction, v => wind.Direction = v);
        Add("foliage wind direction", static (in l) => l.WindDirection, () => foliage.WindDirection, v => foliage.WindDirection = v);
        // The resources throw on values out of range; a scene file with one mustn't stop the game.
        Add(nameof(SceneLook.WindStrength), static (in l) => l.WindStrength, () => wind.Strength, v => wind.Strength = AtLeast(v, 0f));
        Add(nameof(SceneLook.GustStrength), static (in l) => l.GustStrength, () => wind.GustStrength, v => wind.GustStrength = AtLeast(v, 0f));
        Add(nameof(SceneLook.GustSize), static (in l) => l.GustSize, () => wind.GustScale, v => wind.GustScale = AtLeast(v, 0.01f));
        Add(nameof(SceneLook.GustSpeed), static (in l) => l.GustSpeed, () => wind.GustSpeed, v => wind.GustSpeed = v);
        Add(nameof(SceneLook.FoliageBend), static (in l) => l.FoliageBend, () => foliage.WindStrength, v => foliage.WindStrength = AtLeast(v, 0f));

        if (!keepRayTracing)
        {
            AddSwitch(nameof(SceneLook.RayTracing), static (in l) => l.RayTracing, () => rays.Mode, v => rays.Mode = v, RayTracingMode.Off, RayTracingMode.Auto);
            AddSwitch(nameof(SceneLook.RayTracedShadows), static (in l) => l.RayTracedShadows, () => rays.Shadows.Mode, v => rays.Shadows.Mode = v, RayTracedEffectMode.Off, RayTracedEffectMode.Auto);
            AddSwitch(nameof(SceneLook.RayTracedOcclusion), static (in l) => l.RayTracedOcclusion, () => rays.AmbientOcclusion.Mode, v => rays.AmbientOcclusion.Mode = v, RayTracedEffectMode.Off, RayTracedEffectMode.Auto);
            AddSwitch(nameof(SceneLook.RayTracedReflections), static (in l) => l.RayTracedReflections, () => rays.Reflections.Mode, v => rays.Reflections.Mode = v, RayTracedEffectMode.Off, RayTracedEffectMode.Auto);
            AddSwitch(nameof(SceneLook.RayTracedBounceLight), static (in l) => l.RayTracedBounceLight, () => rays.GlobalIllumination.Mode, v => rays.GlobalIllumination.Mode = v, RayTracedEffectMode.Off, RayTracedEffectMode.Auto);
        }
        if (!keepShadingRate)
        {
            AddSwitch(nameof(SceneLook.VariableRateShading), static (in l) => l.VariableRateShading, () => rate.Mode, v => rate.Mode = v, VariableRateShadingMode.Off, VariableRateShadingMode.Auto);
            Add(nameof(SceneLook.ShadingAggressiveness), static (in l) => l.ShadingAggressiveness, () => rate.Aggressiveness, v => rate.Aggressiveness = float.IsNaN(v) ? 0f : Math.Clamp(v, 0f, 1f));
            Add(nameof(SceneLook.CoarsestShading), static (in l) => l.CoarsestShading, () => rate.MaxRate, v => rate.MaxRate = v);
        }

        void AddShadow<T>(string name, Read<T> read, Func<ShadowSettings, T> get, SetShadow<T> set) where T : struct =>
            Add(name, read, () => get(lighting.Shadows), v =>
            {
                var shadows = lighting.Shadows;
                set(ref shadows, v);
                lighting.Shadows = shadows;
            });
    }

    private static float AtLeast(float value, float min) => value >= min ? value : min; // NaN too

    /// <summary>The entity whose look is in effect, or the null entity.</summary>
    public Entity Source { get; private set; }

    /// <summary>The look in effect; everything unset without one.</summary>
    public SceneLook Value;

    /// <summary>What the client uses right now for the <see cref="SceneLook"/> field <paramref name="name"/> (for the editor), or null.</summary>
    public object? InEffect(string name) => _byName.TryGetValue(name, out var setting) ? setting.InEffect : null;

    /// <summary>Finds the look in effect and applies what changed. Run in First, after the scene settings.</summary>
    public void Update()
    {
        if (_scenes == null) return;
        var any = _scenes.Find(_looks!, out var source, out Value, out _);
        Source = source;
        if (!any && !_any) return; // the common case: no scene look, now or before
        _any = any;
        foreach (var setting in _settings) setting.Apply(Value);
    }

    /// <summary>The post-processing <paramref name="view"/> uses: its camera's own, else the scene's default. False for none.</summary>
    public bool TryGetPostProcess(in CameraView view, out PostProcess post)
    {
        if (view.LookSource is { IsAlive: true } camera && camera.TryGet(out post)) return true;
        if (Source.IsAlive && (view.Is3D || Value.PostProcess2DCameras) && Source.TryGet(out post)) return true;
        post = default;
        return false;
    }

    private delegate T? Read<T>(in SceneLook look) where T : struct;

    private delegate void SetShadow<T>(ref ShadowSettings shadows, T value);

    private void Add<T>(string name, Read<T> read, Func<T> get, Action<T> set) where T : struct =>
        AddNullable(name, read, () => get(), v => set(v!.Value));

    private void AddSwitch<T>(string name, Read<bool> read, Func<T> get, Action<T> set, T off, T on) where T : struct, Enum
    {
        var setting = new Setting<T>((in SceneLook look) => read(look) is { } wanted ? wanted ? on : off : null, () => get(), v => set(v!.Value))
        {
            Shown = v => !EqualityComparer<T?>.Default.Equals(v, off),
        };
        _settings.Add(setting);
        _byName.Add(name, setting);
    }

    private void AddNullable<T>(string name, Read<T> read, Func<T?> get, Action<T?> set) where T : struct
    {
        var setting = new Setting<T>(read, get, set);
        _settings.Add(setting);
        _byName.Add(name, setting);
    }

    /// <summary>One value the scene can set on a resource.</summary>
    private abstract class Setting
    {
        public abstract void Apply(in SceneLook look);
        public abstract object? InEffect { get; }
    }

    private sealed class Setting<T>(Read<T> read, Func<T?> get, Action<T?> set) : Setting where T : struct
    {
        private T? _applied; // what the scene last asked for; null: the resource is the game's
        private T? _saved;   // what the resource held before the scene set it

        public Func<T?, object?>? Shown { get; init; }

        public override object? InEffect => Shown != null ? Shown(get()) : get();

        public override void Apply(in SceneLook look)
        {
            var wanted = read(look);
            if (wanted is null && _applied is null || Same(wanted, _applied)) return;
            if (_applied is null) _saved = get();
            _applied = wanted;
            set(wanted ?? _saved);
            if (wanted is null) _saved = null;
        }

        /// <summary>Compared field by field without boxing where the type allows it: this runs every frame.</summary>
        private static bool Same(in T? a, in T? b)
        {
            if (a.HasValue != b.HasValue) return false;
            if (!a.HasValue) return true;
            // The large plain structs (fog, contact shadows) have no equality of their own. Padding can only make two
            // equal values look different, which the slower comparison then settles.
            var x = a.GetValueOrDefault();
            var y = b.GetValueOrDefault();
            var bytesX = System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in x));
            var bytesY = System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in y));
            return bytesX.SequenceEqual(bytesY) || EqualityComparer<T>.Default.Equals(x, y);
        }
    }
}

/// <summary>Applies the scene's <see cref="SceneLook"/>, after its settings.</summary>
internal sealed class SceneLookSystem(ActiveSceneLook look) : GameSystem
{
    protected override void OnUpdate() => look.Update();
}
