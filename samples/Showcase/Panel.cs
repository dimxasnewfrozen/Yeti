using System.Globalization;
using System.Numerics;
using Yeti;
using Yeti.Atmosphere;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.UI;
using Yeti.UI.Settings;

namespace Showcase;

/// <summary>The panel's widgets.</summary>
internal sealed class PanelState
{
    public Entity Root, Time, TimeLabel, Pbr, Ibl, Reflections, Probes, Status;
    public Entity Exposure, ToneMapper, ToneMapperLabel, Ao, AoLabel, Bloom, Dof;
    public ToneMapper Curve = Yeti.Graphics.ToneMapper.AgX;
    public int AoMode; // 0 GTAO, 1 SSAO, 2 off
    public Entity GpuFoliage, HiZ, Density, FoliageLabel;

    /// <summary>M23 A7: GPU-driven meshlets (the native Vulkan backend with mesh shaders).</summary>
    public Entity Meshlets;
    public Entity Clustered, Heatmap, Fireflies, LightsLabel;
    public (int Lights, int Views, int Fireflies) ShownLights = (-1, -1, -1);
    public Entity Antialiasing, AntialiasingLabel, Ssr; // M22 S4
    public bool Taa = true;
    public Entity Fog, FogDensity; // M22 S8
    public float BakedHour = float.NaN;
    public int ShownMinute = -1, ShownProbes = -1;
    public bool ShownGpu = true;
    public FoliageStats ShownFoliage = new(false, -1, 0, 0, 0, 0, 0, 0);
    // M22 S9: rain, the tour, the A/B measure row, and the panel's hide button and its tab.
    public Entity Rain, TourButton, MeasureFeature, MeasureFeatureLabel, MeasureButton, MeasureResult, HideButton, Tab;
    // M23b B2: ray-traced shadows, ambient occlusion and reflections (native Vulkan with ray queries; null entities elsewhere).
    public Entity RtShadows, RtAo, RtReflections, RtGi; // M23b B3a: global illumination
    public Entity Vrs; // M23b B4: variable-rate shading
    public bool UserHidden;
    // M23b B6: the GPU-time readout (Costs): the "GPU frame" line, a cell beside each feature, and GPU particles' toggle.
    public Entity GpuFrame, GpuParticles;
    public bool ShownGpuParticles = true;
    public readonly List<CostCell> CostCells = [];
}

/// <summary>
/// The settings panel (top left; F1 hides it), in two columns: the time of day (21:00 at the left, through the night and
/// dawn, to 9:00), a toggle for every M22 feature that exists so far (PBR or Classic lighting, image-based lighting, its
/// reflections, the reflection probe; the post stack: auto-exposure, the tone mapper, GTAO or SSAO, bloom, depth of field;
/// temporal anti-aliasing and screen-space reflections; GPU foliage, its Hi-Z culling and the foliage density), the
/// quality tier through the M21 settings menu's binder (<c>graphics.quality</c>), and (M22 S9) rain, the guided tour and
/// the A/B measure row (<see cref="Measure"/>). M23b B6: each feature's GPU time beside its toggle and a "GPU frame"
/// line at the top (<see cref="Costs"/>). The Hide button or F1 folds it away to a small tab.
/// </summary>
internal static class Panel
{
    /// <summary>The slider's ends: 21:00 and, ten hours later, 9:00.</summary>
    public const float FirstHour = 21f, Hours = 12f;

    public static void Add(App app, ShowcaseOptions options, bool settingsMenu)
    {
        var state = app.Resources.Insert(new PanelState());
        var hide = app.Resources.Get<InputActions>().Button("showcase.panel").Bind(Key.F1);
        app.OnStartup(a =>
        {
            var world = a.World;
            var lighting = a.Resources.Get<Lighting>();
            var canvas = world.CreateEntity(new UiCanvas { SortOrder = 10 });
            // Two columns side by side (the panel outgrew one column with the quality row, M22 S4).
            state.Root = world.CreateEntity(UiRect.TopLeft(new Vector2(16, 16), new Vector2(2 * ColumnWidth + 42, 740)), new UiPanel(new Color(14, 16, 22, 215)),
                new UiStack(UiAxis.Horizontal, 14, controlChildSize: true) { Padding = new Vector4(14) }, new Name("panel"));
            canvas.AddChild(state.Root);
            if (options.NoPanel) state.Root.AddTag<UiHidden>();
            var left = Column(world, state.Root);
            var right = Column(world, state.Root);
            var title = world.CreateEntity(UiRect.Sized(new Vector2(0, 32)), new UiStack(UiAxis.Horizontal, 8, controlChildSize: true),
                new UiLayoutElement { PreferredSize = new Vector2(0, 32) });
            title.AddChild(world.CreateEntity(UiRect.Sized(new Vector2(250, 32)), new UiText("Yeti showcase", 24, TextAlign.Left),
                new UiLayoutElement { PreferredSize = new Vector2(250, 32) }));
            state.HideButton = Button(world, "hide", "Hide (F1)", 100);
            title.AddChild(state.HideButton);
            left.AddChild(title);
            // Shown while the player has hidden the panel: one click (or F1) brings it back.
            state.Tab = world.CreateEntity(UiRect.TopLeft(new Vector2(16, 16), new Vector2(130, 30)), new UiButton(), new UiText("Panel (F1)", 16),
                new Name("panel-tab"));
            canvas.AddChild(state.Tab);
            state.Tab.AddTag<UiHidden>();
            Add(world, left, Text(world, "RMB look, WASD, Q/E, Shift; Tab walk; F1 panel", 15, new Color(170, 180, 195)));
            // M23b B6: the GPU frame's total (and the camera pass, where the "cam" costs sit), from the pass timings.
            state.GpuFrame = Text(world, "", 15, new Color(150, 220, 160));
            Add(world, left, state.GpuFrame);
            state.TimeLabel = Text(world, "", 18);
            Add(world, left, state.TimeLabel);
            state.Time = world.CreateEntity(UiRect.Sized(new Vector2(0, 22)), new UiSlider(0f, 1f, Slider(options.Hour), 0.005f),
                new UiLayoutElement { PreferredSize = new Vector2(0, 22) });
            left.AddChild(state.Time);
            state.Pbr = Toggle(world, left, "PBR lighting (off: Classic)", lighting.Model == LightingModel.Pbr);
            state.Ibl = Toggle(world, left, "Image-based lighting", lighting.Ibl.Enabled);
            state.Reflections = Toggle(world, left, "IBL reflections", lighting.Ibl.Specular);
            state.Probes = Toggle(world, left, "Reflection probe", a.Resources.Get<ReflectionProbes>().Enabled);
            var post = FlyCamera.Post(options);
            state.Exposure = Toggle(world, left, "Auto-exposure", post.AutoExposure.Enabled, state, "exposure");
            (state.ToneMapper, state.ToneMapperLabel) = Cycle(world, left, "Tone mapper", "tonemapper");
            (state.Ao, state.AoLabel) = Cycle(world, left, "Ambient occlusion", "ao");
            Cost(world, state.Ao, state, "ao", () => state.AoMode != 2, CycleCostWidth);
            state.Bloom = Toggle(world, left, "Bloom", post.Bloom.Enabled, state, "bloom");
            state.Dof = Toggle(world, left, "Depth of field (auto focus)", options.Dof, state, "dof");
            // M22 S8: volumetric fog (the valley mist; off: the distance fog) and its density at dawn.
            var mist = a.Resources.Get<MistSettings>();
            state.Fog = Toggle(world, left, "Volumetric fog", mist.Enabled, state, "fog");
            state.FogDensity = world.CreateEntity(UiRect.Sized(new Vector2(80, 22)), new UiSlider(0f, 0.1f, mist.Density, 0.002f),
                new UiLayoutElement { PreferredSize = new Vector2(80, 22) });
            Line(world, left, "Fog density").AddChild(state.FogDensity);
            // M22 S9: rain (GPU particles), the guided tour, and the A/B probe on one feature; M23b B6: particles on the
            // GPU or the CPU.
            state.Rain = Toggle(world, left, "Rain", options.Rain);
            state.GpuParticles = Toggle(world, left, "GPU particles", true, state, "gpu-particles");
            var tour = Line(world, left, "Guided tour, night to dawn");
            state.TourButton = Button(world, "tour", "Play", 104);
            tour.AddChild(state.TourButton);
            var measure = Line(world, left, "Measure", 110);
            (state.MeasureFeature, state.MeasureFeatureLabel) = (world.CreateEntity(UiRect.Sized(new Vector2(150, 28)), new UiButton(), new Name("measure-feature"),
                new UiLayoutElement { PreferredSize = new Vector2(150, 28) }), world.CreateEntity(UiRect.Sized(new Vector2(150, 28)), new UiText("", 16)));
            state.MeasureFeature.AddChild(state.MeasureFeatureLabel);
            measure.AddChild(state.MeasureFeature);
            state.MeasureButton = Button(world, "measure", "Measure", 96);
            measure.AddChild(state.MeasureButton);
            state.MeasureResult = Text(world, "", 15, new Color(170, 180, 195));
            Add(world, left, state.MeasureResult);
            // M22 S4: temporal anti-aliasing (off: no anti-aliasing; MSAA never applies to the HDR post buffer) and
            // screen-space reflections.
            Add(world, right, Text(world, "Temporal", 18));
            state.Taa = post.TemporalAntiAliasing.Enabled;
            (state.Antialiasing, state.AntialiasingLabel) = Cycle(world, right, "Anti-aliasing", "antialiasing");
            Cost(world, state.Antialiasing, state, "taa", () => state.Taa, CycleCostWidth);
            state.Ssr = Toggle(world, right, "Screen-space reflections", post.ScreenSpaceReflections.Enabled, state, "ssr");
            // M22 S7: foliage on the GPU (off: placed and culled on the CPU), its occlusion culling and density.
            Add(world, right, Text(world, "Foliage", 18));
            var foliage = a.Resources.Get<FoliageSettings>();
            state.GpuFoliage = Toggle(world, right, "GPU foliage", !options.CpuFoliage, state, "gpu-foliage");
            state.ShownGpu = !options.CpuFoliage;
            state.HiZ = Toggle(world, right, "Hi-Z occlusion culling", foliage.HiZCulling, state, "hiz");
            var density = Line(world, right, "Foliage density");
            state.Density = world.CreateEntity(UiRect.Sized(new Vector2(80, 22)), new UiSlider(0f, 2f, foliage.Density, 0.05f),
                new UiLayoutElement { PreferredSize = new Vector2(80, 22) });
            density.AddChild(state.Density);
            state.FoliageLabel = Text(world, "", 15, new Color(170, 180, 195));
            Add(world, right, state.FoliageLabel);
            // M23b B2: ray tracing, each toggle against its raster fallback, only where the device traces rays.
            var rayTracing = a.Resources.Get<RayTracing>();
            if (rayTracing.Supported)
            {
                Add(world, right, Text(world, "Ray tracing (native Vulkan)", 18));
                // Each cell names the raster fallback the toggle switches to (M23b B6).
                state.RtShadows = Toggle(world, right, "RT shadows", rayTracing.Mode != RayTracingMode.Off && rayTracing.Shadows.Mode != RayTracedEffectMode.Off,
                    state, "rt-shadows");
                state.RtAo = Toggle(world, right, "RT ambient occlusion",
                    rayTracing.Mode != RayTracingMode.Off && rayTracing.AmbientOcclusion.Mode != RayTracedEffectMode.Off, state, "rt-ao");
                state.RtReflections = Toggle(world, right, "RT reflections",
                    rayTracing.Mode != RayTracingMode.Off && rayTracing.Reflections.Mode != RayTracedEffectMode.Off, state, "rt-reflections");
                state.RtGi = Toggle(world, right, "RT global illumination",
                    rayTracing.Mode != RayTracingMode.Off && rayTracing.GlobalIllumination.Mode != RayTracedEffectMode.Off, state, "rt-gi");
            }
            // M23b B4: variable-rate shading, only where the device has it.
            var vrs = a.Resources.Get<VariableRateShading>();
            if (vrs.Supported)
                state.Vrs = Toggle(world, right, "Variable-rate shading", vrs.Mode != VariableRateShadingMode.Off, state, "vrs");
            // M23 A7: static meshes as GPU-culled meshlets (native Vulkan with mesh shaders; elsewhere the classic path).
            // Built at load either way (BuildWhileOff, Program.cs), so the toggle switches them live (M23b B6).
            state.Meshlets = Toggle(world, right, "GPU meshlets", a.Resources.Get<MeshletRendering>().Mode != MeshletRenderingMode.Off, state, "meshlets");
            // M22 S5: clustered lighting (off: the camera's 8 strongest point lights), its heat map, and the firefly lights.
            state.Clustered = Toggle(world, right, "Clustered lighting", lighting.Clustered.Mode != ClusteredLightingMode.Off, state, "clustered");
            state.Heatmap = Toggle(world, right, "Light cluster heat map", lighting.Clustered.DebugHeatmap);
            var fireflies = Line(world, right, "Firefly lights");
            state.Fireflies = world.CreateEntity(UiRect.Sized(new Vector2(80, 22)),
                new UiSlider(0f, Lights.MaxFireflies, a.Resources.Get<LightShow>().Count, 10f), new UiLayoutElement { PreferredSize = new Vector2(80, 22) });
            fireflies.AddChild(state.Fireflies);
            state.LightsLabel = Text(world, "", 15, new Color(170, 180, 195));
            Add(world, right, state.LightsLabel);
            if (settingsMenu && a.Resources.TryGet<SettingsMenus>(out var menus) && a.Resources.TryGet<GraphicsSettingsState>(out _))
            {
                // The M21 settings menu's quality row: the binder steps through the tiers and saves the choice.
                var row = Line(world, right, "Quality", 90);
                var choice = world.CreateEntity(UiRect.Sized(new Vector2(200, 28)), new UiStack(UiAxis.Horizontal, 4, controlChildSize: true),
                    new Name("graphics.quality"), new UiLayoutElement { PreferredSize = new Vector2(200, 28) });
                choice.AddChild(Button(world, "prev", "<", 30));
                choice.AddChild(world.CreateEntity(UiRect.Sized(new Vector2(132, 28)), new UiText("", 18), new Name("value"),
                    new UiLayoutElement { PreferredSize = new Vector2(132, 28) }));
                choice.AddChild(Button(world, "next", ">", 30));
                row.AddChild(choice);
                menus.Bind(state.Root);
            }
            state.Status = Text(world, "", 15, new Color(170, 180, 195));
            Add(world, right, state.Status);
        });
        app.AddSystem(Phase.Update, new PanelSystem(state, hide), SystemOrder.Late + 10);
    }

    /// <summary>The slider position of an hour (hours before 21:00 count as the next morning).</summary>
    public static float Slider(float hour)
    {
        var since = hour - FirstHour;
        if (since < 0) since += 24f;
        return Math.Clamp(since / Hours, 0f, 1f);
    }

    /// <summary>A column's width in the two-column panel: a 240-pixel label, the control, and (M23b B6) the GPU-time cell.</summary>
    private const float ColumnWidth = 450;

    /// <summary>The GPU-time cell's width and text size.</summary>
    private const float CostWidth = 166, CycleCostWidth = 90, CostSize = 13;

    private static Entity Column(World world, Entity parent)
    {
        var column = world.CreateEntity(UiRect.Sized(new Vector2(ColumnWidth, 0)), new UiStack(UiAxis.Vertical, 6, controlChildSize: true),
            new UiLayoutElement { PreferredSize = new Vector2(ColumnWidth, 0) });
        parent.AddChild(column);
        return column;
    }

    /// <summary>
    /// M23b B2: the ray-tracing scene on while any effect is, and each effect On (whatever the quality tier) or Off, so a
    /// toggle compares it with its raster fallback.
    /// </summary>
    public static void ApplyRayTracing(RayTracing rayTracing, bool shadows, bool ao, bool reflections, bool gi)
    {
        rayTracing.Mode = shadows || ao || reflections || gi ? RayTracingMode.Auto : RayTracingMode.Off;
        rayTracing.GlobalIllumination.Mode = gi ? RayTracedEffectMode.On : RayTracedEffectMode.Off;
        rayTracing.Shadows.Mode = shadows ? RayTracedEffectMode.On : RayTracedEffectMode.Off;
        rayTracing.AmbientOcclusion.Mode = ao ? RayTracedEffectMode.On : RayTracedEffectMode.Off;
        rayTracing.Reflections.Mode = reflections ? RayTracedEffectMode.On : RayTracedEffectMode.Off;
    }

    private static Entity Text(World world, string text, float size, Color? color = null) =>
        world.CreateEntity(UiRect.Sized(new Vector2(0, size + 8)), new UiText(text, size, TextAlign.Left) { Color = color ?? Color.White },
            new UiLayoutElement { PreferredSize = new Vector2(0, size + 8) });

    private static void Add(World world, Entity parent, Entity child)
    {
        _ = world;
        parent.AddChild(child);
    }

    private static Entity Line(World world, Entity parent, string label, float labelWidth = 240)
    {
        var line = world.CreateEntity(UiRect.Sized(new Vector2(0, 28)), new UiStack(UiAxis.Horizontal, 8, controlChildSize: true),
            new UiLayoutElement { PreferredSize = new Vector2(0, 28) });
        line.AddChild(world.CreateEntity(UiRect.Sized(new Vector2(labelWidth, 28)), new UiText(label, 18, TextAlign.Left),
            new UiLayoutElement { PreferredSize = new Vector2(labelWidth, 28) }));
        parent.AddChild(line);
        return line;
    }

    private static Entity Toggle(World world, Entity parent, string label, bool value, PanelState? state = null, string? cost = null)
    {
        var line = Line(world, parent, label);
        var toggle = world.CreateEntity(UiRect.Sized(new Vector2(28, 28)), new UiToggle { Value = value }, new UiLayoutElement { PreferredSize = new Vector2(28, 28) });
        line.AddChild(toggle);
        if (state != null && cost != null) Cost(world, toggle, state, cost, () => toggle.Get<UiToggle>().Value);
        return toggle;
    }

    /// <summary>M23b B6: a GPU-time cell after <paramref name="control"/> on its line, for feature <paramref name="id"/>.</summary>
    private static void Cost(World world, Entity control, PanelState state, string id, Func<bool> on, float width = CostWidth)
    {
        var text = world.CreateEntity(UiRect.Sized(new Vector2(width, 28)), new UiText("", CostSize, TextAlign.Left) { Color = new Color(150, 220, 160) },
            new UiLayoutElement { PreferredSize = new Vector2(width, 28) });
        control.Parent.AddChild(text);
        state.CostCells.Add(new CostCell(Costs.Row(id), text, on));
    }

    /// <summary>A row with a button that steps through choices; returns the button and its label.</summary>
    private static (Entity Button, Entity Label) Cycle(World world, Entity parent, string label, string name)
    {
        var line = Line(world, parent, label);
        var button = world.CreateEntity(UiRect.Sized(new Vector2(104, 28)), new UiButton(), new Name(name),
            new UiLayoutElement { PreferredSize = new Vector2(104, 28) });
        var text = world.CreateEntity(UiRect.Sized(new Vector2(104, 28)), new UiText("", 16));
        button.AddChild(text);
        line.AddChild(button);
        return (button, text);
    }

    private static Entity Button(World world, string name, string text, float width) =>
        world.CreateEntity(UiRect.Sized(new Vector2(width, 28)), new UiButton(), new UiText(text, 18), new Name(name),
            new UiLayoutElement { PreferredSize = new Vector2(width, 28) });
}

/// <summary>Applies the panel to the lighting, the reflection probes and the time of day; re-bakes the probe when the time moved.</summary>
internal sealed class PanelSystem(PanelState state, InputAction hide) : GameSystem
{
    private Query<TimeOfDay> _time = null!;
    private Query<ParticleEmitter> _emitters = null!;

    private static readonly ToneMapper[] Curves = [ToneMapper.AgX, ToneMapper.AcesFitted, ToneMapper.Aces, ToneMapper.Reinhard, ToneMapper.None];
    private static readonly string[] AoNames = ["GTAO", "SSAO", "off"];

    protected override void OnAttach() => (_time, _emitters) = (App.World.Query<TimeOfDay>(), App.World.Query<ParticleEmitter>());

    /// <summary>The post-stack rows onto the camera's <see cref="PostProcess"/> (M22 S3).</summary>
    private void ApplyPost()
    {
        var events = App.Resources.Get<UiEvents>();
        if (events.WasClicked(state.ToneMapper)) state.Curve = Curves[(Array.IndexOf(Curves, state.Curve) + 1) % Curves.Length];
        if (events.WasClicked(state.Ao)) state.AoMode = (state.AoMode + 1) % AoNames.Length;
        if (events.WasClicked(state.Antialiasing)) state.Taa = !state.Taa;
        SetLabel(state.ToneMapperLabel, state.Curve.ToString());
        SetLabel(state.AoLabel, AoNames[state.AoMode]);
        SetLabel(state.AntialiasingLabel, state.Taa ? "TAA" : "off");
        var camera = App.Resources.Get<CameraState>().Camera;
        if (!camera.IsAlive || !camera.Has<PostProcess>()) return;
        ref var post = ref camera.Get<PostProcess>();
        post.AutoExposure.Enabled = state.Exposure.Get<UiToggle>().Value;
        post.ToneMapping.Mode = state.Curve;
        post.AmbientOcclusion.Enabled = state.AoMode != 2;
        post.AmbientOcclusion.Method = state.AoMode == 1 ? AmbientOcclusionMethod.Ssao : AmbientOcclusionMethod.Gtao;
        post.Bloom.Enabled = state.Bloom.Get<UiToggle>().Value;
        post.DepthOfField.Enabled = state.Dof.Get<UiToggle>().Value;
        post.TemporalAntiAliasing.Enabled = state.Taa; // M22 S4 (the quality tier may still cap them)
        post.ScreenSpaceReflections.Enabled = state.Ssr.Get<UiToggle>().Value;
    }

    /// <summary>The clustered-lighting rows (M22 S5): on (On) or off (Off), the heat map, and how many fireflies are lit.</summary>
    private void ApplyLights(Lighting lighting)
    {
        var clustered = lighting.Clustered;
        clustered.Mode = state.Clustered.Get<UiToggle>().Value ? ClusteredLightingMode.On : ClusteredLightingMode.Off;
        clustered.DebugHeatmap = state.Heatmap.Get<UiToggle>().Value;
        lighting.Clustered = clustered;
        var show = App.Resources.Get<LightShow>();
        show.Count = (int)state.Fireflies.Get<UiSlider>().Value;
        var stats = App.Resources.Get<RenderStats>();
        var shown = (stats.ClusteredLights, stats.ClusteredViews, show.Count);
        if (shown == state.ShownLights || App.Time.Frame % 15 != 0) return;
        state.ShownLights = shown;
        state.LightsLabel.Get<UiText>().Text = stats.ClusteredViews > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{show.Count} fireflies; {stats.ClusteredLights} lights in clusters")
            : string.Create(CultureInfo.InvariantCulture, $"{show.Count} fireflies; uniform path ({lighting.MaxPointLights} point lights per camera)");
    }

    private static void SetLabel(Entity label, string text)
    {
        ref var t = ref label.Get<UiText>();
        if (t.Text != text) t.Text = text;
    }

    protected override void OnUpdate()
    {
        if (!state.Root.IsAlive) return;
        var events = App.Resources.Get<UiEvents>();
        if (hide.WasPressed || events.WasClicked(state.HideButton) || events.WasClicked(state.Tab))
        {
            state.UserHidden = !state.Root.HasTag<UiHidden>();
            if (state.UserHidden) state.Root.AddTag<UiHidden>();
            else state.Root.RemoveTag<UiHidden>();
        }
        // The tab shows only while the player hid the panel (not for --no-panel, goldens or the tour's recording).
        var tab = state.UserHidden && state.Root.HasTag<UiHidden>();
        if (tab == state.Tab.HasTag<UiHidden>())
        {
            if (tab) state.Tab.RemoveTag<UiHidden>();
            else state.Tab.AddTag<UiHidden>();
        }
        if (events.WasClicked(state.TourButton)) App.Resources.Get<TourState>().Start();
        App.Resources.Get<Weather>().Rain = state.Rain.Get<UiToggle>().Value;
        var lighting = App.Resources.Get<Lighting>();
        var probes = App.Resources.Get<ReflectionProbes>();
        lighting.Model = state.Pbr.Get<UiToggle>().Value ? LightingModel.Pbr : LightingModel.Classic;
        var ibl = lighting.Ibl;
        ibl.Enabled = state.Ibl.Get<UiToggle>().Value;
        ibl.Specular = state.Reflections.Get<UiToggle>().Value;
        lighting.Ibl = ibl;
        probes.Enabled = state.Probes.Get<UiToggle>().Value;
        ApplyPost();
        ApplyLights(lighting);
        var mist = App.Resources.Get<MistSettings>();
        mist.Enabled = state.Fog.Get<UiToggle>().Value;
        mist.Density = state.FogDensity.Get<UiSlider>().Value;
        var foliage = App.Resources.Get<FoliageSettings>();
        var gpu = state.GpuFoliage.Get<UiToggle>().Value;
        if (gpu != state.ShownGpu)
        {
            state.ShownGpu = gpu;
            Foliage.SetGpu(App, gpu);
        }
        foliage.HiZCulling = state.HiZ.Get<UiToggle>().Value;
        App.Resources.Get<MeshletRendering>().Mode = state.Meshlets.Get<UiToggle>().Value ? MeshletRenderingMode.Auto : MeshletRenderingMode.Off;
        if (state.RtShadows.IsAlive)
            Panel.ApplyRayTracing(App.Resources.Get<RayTracing>(), state.RtShadows.Get<UiToggle>().Value, state.RtAo.Get<UiToggle>().Value,
                state.RtReflections.Get<UiToggle>().Value, state.RtGi.Get<UiToggle>().Value);
        var gpuParticles = state.GpuParticles.Get<UiToggle>().Value;
        if (gpuParticles != state.ShownGpuParticles)
        {
            // M23b B6: every emitter on the GPU (where it can run there) or the CPU; the particles move over at once.
            state.ShownGpuParticles = gpuParticles;
            foreach (var chunk in _emitters.Chunks)
                foreach (ref var emitter in chunk.Span1) emitter.Simulation = gpuParticles ? ParticleSimulation.Auto : ParticleSimulation.Cpu;
        }
        if (state.Vrs.IsAlive)
            App.Resources.Get<VariableRateShading>().Mode = state.Vrs.Get<UiToggle>().Value ? VariableRateShadingMode.On : VariableRateShadingMode.Off;
        foliage.Density = state.Density.Get<UiSlider>().Value;
        var stats = foliage.LastFrame;
        if (stats != state.ShownFoliage && App.Time.Frame % 15 == 0)
        {
            state.ShownFoliage = stats;
            state.FoliageLabel.Get<UiText>().Text = stats.GpuLayers > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Foliage: {stats.GpuLayers} GPU layers, {stats.GpuCandidates / 1000}k candidates, {stats.ComputePasses} passes")
                : string.Create(CultureInfo.InvariantCulture, $"Foliage: {stats.CpuLayers} CPU layers, {stats.CpuInstances / 1000}k drawn, {stats.CpuTiles} tiles");
        }

        var hour = (Panel.FirstHour + state.Time.Get<UiSlider>().Value * Panel.Hours) % 24f;
        foreach (var chunk in _time.Chunks)
            foreach (ref var t in chunk.Span1) t.Hours = hour;
        var minute = (int)(hour * 60f);
        if (minute != state.ShownMinute)
        {
            state.ShownMinute = minute;
            state.TimeLabel.Get<UiText>().Text = string.Create(CultureInfo.InvariantCulture, $"Time of day: {minute / 60:00}:{minute % 60:00}");
        }

        // The probe captured the scene at one hour: bake it again once the light moved on (the bake takes two frames).
        if (float.IsNaN(state.BakedHour)) state.BakedHour = hour;
        if (MathF.Abs(hour - state.BakedHour) > 0.25f && !probes.Baking)
        {
            probes.BakeAll();
            state.BakedHour = hour;
        }
        var shown = probes.Baking ? -2 : probes.BakedCount;
        if (shown != state.ShownProbes)
        {
            state.ShownProbes = shown;
            state.Status.Get<UiText>().Text = shown == -2 ? "Baking the reflection probe..." : string.Create(CultureInfo.InvariantCulture, $"Reflection probes baked: {shown}");
        }
    }
}
