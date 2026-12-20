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
    public Entity Clustered, Heatmap, Fireflies, LightsLabel;
    public (int Lights, int Views, int Fireflies) ShownLights = (-1, -1, -1);
    public float BakedHour = float.NaN;
    public int ShownMinute = -1, ShownProbes = -1;
    public bool ShownGpu = true;
    public FoliageStats ShownFoliage = new(false, -1, 0, 0, 0, 0, 0, 0);
}

/// <summary>
/// The settings panel (top left; F1 hides it): the time of day (21:00 at the left, through the night and dawn, to 9:00),
/// a toggle for every M22 feature that exists so far (PBR or Classic lighting, image-based lighting, its reflections,
/// the reflection probe; the post stack: auto-exposure, the tone mapper, GTAO or SSAO, bloom, depth of field; GPU foliage,
/// its Hi-Z culling and the foliage density), and the quality tier through the M21 settings menu's binder
/// (<c>graphics.quality</c>).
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
            state.Root = world.CreateEntity(UiRect.TopLeft(new Vector2(16, 16), new Vector2(380, 790)), new UiPanel(new Color(14, 16, 22, 215)),
                new UiStack(UiAxis.Vertical, 6, controlChildSize: true) { Padding = new Vector4(14) }, new Name("panel"));
            canvas.AddChild(state.Root);
            Add(world, state.Root, Text(world, "Yeti showcase", 24));
            Add(world, state.Root, Text(world, "RMB look, WASD, Q/E, Shift; Tab walk; F1 panel", 15, new Color(170, 180, 195)));
            state.TimeLabel = Text(world, "", 18);
            Add(world, state.Root, state.TimeLabel);
            state.Time = world.CreateEntity(UiRect.Sized(new Vector2(0, 22)), new UiSlider(0f, 1f, Slider(options.Hour), 0.005f),
                new UiLayoutElement { PreferredSize = new Vector2(0, 22) });
            state.Root.AddChild(state.Time);
            state.Pbr = Toggle(world, state.Root, "PBR lighting (off: Classic)", lighting.Model == LightingModel.Pbr);
            state.Ibl = Toggle(world, state.Root, "Image-based lighting", lighting.Ibl.Enabled);
            state.Reflections = Toggle(world, state.Root, "IBL reflections", lighting.Ibl.Specular);
            state.Probes = Toggle(world, state.Root, "Reflection probe", a.Resources.Get<ReflectionProbes>().Enabled);
            var post = FlyCamera.Post();
            state.Exposure = Toggle(world, state.Root, "Auto-exposure", post.AutoExposure.Enabled);
            (state.ToneMapper, state.ToneMapperLabel) = Cycle(world, state.Root, "Tone mapper", "tonemapper");
            (state.Ao, state.AoLabel) = Cycle(world, state.Root, "Ambient occlusion", "ao");
            state.Bloom = Toggle(world, state.Root, "Bloom", post.Bloom.Enabled);
            state.Dof = Toggle(world, state.Root, "Depth of field (auto focus)", options.Dof);
            // M22 S7: foliage on the GPU (off: placed and culled on the CPU), its occlusion culling and density.
            var foliage = a.Resources.Get<FoliageSettings>();
            state.GpuFoliage = Toggle(world, state.Root, "GPU foliage (off: CPU)", !options.CpuFoliage);
            state.ShownGpu = !options.CpuFoliage;
            state.HiZ = Toggle(world, state.Root, "Hi-Z occlusion culling", foliage.HiZCulling);
            var density = Line(world, state.Root, "Foliage density");
            state.Density = world.CreateEntity(UiRect.Sized(new Vector2(80, 22)), new UiSlider(0f, 2f, foliage.Density, 0.05f),
                new UiLayoutElement { PreferredSize = new Vector2(80, 22) });
            density.AddChild(state.Density);
            state.FoliageLabel = Text(world, "", 15, new Color(170, 180, 195));
            Add(world, state.Root, state.FoliageLabel);
            // M22 S5: clustered lighting (off: the camera's 8 strongest point lights), its heat map, and the firefly lights.
            state.Clustered = Toggle(world, state.Root, "Clustered lighting", lighting.Clustered.Mode != ClusteredLightingMode.Off);
            state.Heatmap = Toggle(world, state.Root, "Light cluster heat map", lighting.Clustered.DebugHeatmap);
            var fireflies = Line(world, state.Root, "Firefly lights");
            state.Fireflies = world.CreateEntity(UiRect.Sized(new Vector2(80, 22)),
                new UiSlider(0f, Lights.MaxFireflies, a.Resources.Get<LightShow>().Count, 10f), new UiLayoutElement { PreferredSize = new Vector2(80, 22) });
            fireflies.AddChild(state.Fireflies);
            state.LightsLabel = Text(world, "", 15, new Color(170, 180, 195));
            Add(world, state.Root, state.LightsLabel);
            if (settingsMenu && a.Resources.TryGet<SettingsMenus>(out var menus) && a.Resources.TryGet<GraphicsSettingsState>(out _))
            {
                // The M21 settings menu's quality row: the binder steps through the tiers and saves the choice.
                var row = Line(world, state.Root, "Quality");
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
            Add(world, state.Root, state.Status);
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

    private static Entity Text(World world, string text, float size, Color? color = null) =>
        world.CreateEntity(UiRect.Sized(new Vector2(0, size + 8)), new UiText(text, size, TextAlign.Left) { Color = color ?? Color.White },
            new UiLayoutElement { PreferredSize = new Vector2(0, size + 8) });

    private static void Add(World world, Entity parent, Entity child)
    {
        _ = world;
        parent.AddChild(child);
    }

    private static Entity Line(World world, Entity parent, string label)
    {
        var line = world.CreateEntity(UiRect.Sized(new Vector2(0, 28)), new UiStack(UiAxis.Horizontal, 8, controlChildSize: true),
            new UiLayoutElement { PreferredSize = new Vector2(0, 28) });
        line.AddChild(world.CreateEntity(UiRect.Sized(new Vector2(260, 28)), new UiText(label, 18, TextAlign.Left),
            new UiLayoutElement { PreferredSize = new Vector2(260, 28) }));
        parent.AddChild(line);
        return line;
    }

    private static Entity Toggle(World world, Entity parent, string label, bool value)
    {
        var line = Line(world, parent, label);
        var toggle = world.CreateEntity(UiRect.Sized(new Vector2(28, 28)), new UiToggle { Value = value }, new UiLayoutElement { PreferredSize = new Vector2(28, 28) });
        line.AddChild(toggle);
        return toggle;
    }

    /// <summary>A row with a button that steps through choices; returns the button and its label.</summary>
    private static (Entity Button, Entity Label) Cycle(World world, Entity parent, string label, string name)
    {
        var line = Line(world, parent, label);
        var button = world.CreateEntity(UiRect.Sized(new Vector2(96, 28)), new UiButton(), new Name(name),
            new UiLayoutElement { PreferredSize = new Vector2(96, 28) });
        var text = world.CreateEntity(UiRect.Sized(new Vector2(96, 28)), new UiText("", 16));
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

    private static readonly ToneMapper[] Curves = [ToneMapper.AgX, ToneMapper.AcesFitted, ToneMapper.Aces, ToneMapper.Reinhard, ToneMapper.None];
    private static readonly string[] AoNames = ["GTAO", "SSAO", "off"];

    protected override void OnAttach() => _time = App.World.Query<TimeOfDay>();

    /// <summary>The post-stack rows onto the camera's <see cref="PostProcess"/> (M22 S3).</summary>
    private void ApplyPost()
    {
        var events = App.Resources.Get<UiEvents>();
        if (events.WasClicked(state.ToneMapper)) state.Curve = Curves[(Array.IndexOf(Curves, state.Curve) + 1) % Curves.Length];
        if (events.WasClicked(state.Ao)) state.AoMode = (state.AoMode + 1) % AoNames.Length;
        SetLabel(state.ToneMapperLabel, state.Curve.ToString());
        SetLabel(state.AoLabel, AoNames[state.AoMode]);
        var camera = App.Resources.Get<CameraState>().Camera;
        if (!camera.IsAlive || !camera.Has<PostProcess>()) return;
        ref var post = ref camera.Get<PostProcess>();
        post.AutoExposure.Enabled = state.Exposure.Get<UiToggle>().Value;
        post.ToneMapping.Mode = state.Curve;
        post.AmbientOcclusion.Enabled = state.AoMode != 2;
        post.AmbientOcclusion.Method = state.AoMode == 1 ? AmbientOcclusionMethod.Ssao : AmbientOcclusionMethod.Gtao;
        post.Bloom.Enabled = state.Bloom.Get<UiToggle>().Value;
        post.DepthOfField.Enabled = state.Dof.Get<UiToggle>().Value;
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
        if (hide.WasPressed)
        {
            if (state.Root.HasTag<UiHidden>()) state.Root.RemoveTag<UiHidden>();
            else state.Root.AddTag<UiHidden>();
        }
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
        var foliage = App.Resources.Get<FoliageSettings>();
        var gpu = state.GpuFoliage.Get<UiToggle>().Value;
        if (gpu != state.ShownGpu)
        {
            state.ShownGpu = gpu;
            Foliage.SetGpu(App, gpu);
        }
        foliage.HiZCulling = state.HiZ.Get<UiToggle>().Value;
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
