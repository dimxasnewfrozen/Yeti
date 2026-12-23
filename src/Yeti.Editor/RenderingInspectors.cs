using System.Numerics;
using Yeti.Graphics;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// The editor's own drawers for rendering types, registered through the public extension API like a game's: a
/// <see cref="MaterialUniforms"/> drawer (named slots with typed editors and texture drops) and the Lighting panel.
/// Surface shader fields load as surface shaders (<see cref="Shaders.LoadSurface"/>). A game replaces a drawer by
/// registering its own for the same type.
/// </summary>
internal static class RenderingInspectors
{
    private static readonly string[] SlotLabels = ["Slot 0", "Slot 1", "Slot 2", "Slot 3"];

    public static void Register(EditorExtensions extensions, App app, SceneSettingsPanel settings)
    {
        FieldEditor.AssetKeyOptions[typeof(Shader)] = ("?surface",
            "Material and model shaders load as surface shaders (Shaders.LoadSurface): the path gets '?surface'.");
        FieldEditor.FieldAssetKeyOptions[typeof(PostEffect).GetField(nameof(PostEffect.Shader))!] = ("",
            "A post effect runs a screen shader (Shaders.Load): a fragment shader over the camera's image.");
        extensions.AddFieldDrawer<MaterialUniforms>(DrawUniforms);
        extensions.AddPanel(new LightingPanel(app, settings), EditorDock.Right, open: false);
        ShowWhatIsInEffect(extensions, app);
    }

    /// <summary>Scene fields that aren't set show the value the renderer uses instead, and start from it when switched on.</summary>
    private static void ShowWhatIsInEffect(EditorExtensions extensions, App app)
    {
        if (app.Resources.TryGet<ActiveSceneLook>(out var look))
            foreach (var field in typeof(SceneLook).GetFields())
            {
                var name = field.Name;
                extensions.InEffect[field] = () => look.InEffect(name);
            }
        // What is off starts on: switching it on is why the field is being set.
        Start<SceneLook>(nameof(SceneLook.ContactShadows), static now => (now is ContactShadows c ? c : new ContactShadows()) with { Enabled = true });
        Start<SceneLook>(nameof(SceneLook.VolumetricFog), static now => (now is VolumetricFog f ? f : new VolumetricFog()) with { Mode = VolumetricFogMode.Auto });
        Start<SceneLook>(nameof(SceneLook.GroundAmbient), now => now ?? (app.Resources.TryGet<Lighting>(out var l) ? l.Ambient : null));
        Start<SceneSettings>(nameof(SceneSettings.FogEnd), static now => now ?? 100f);
        if (!app.Resources.TryGet<Lighting>(out var lighting)) return;
        Settings(nameof(SceneSettings.AmbientColor), () => lighting.Ambient.Color);
        Settings(nameof(SceneSettings.AmbientIntensity), () => lighting.Ambient.Intensity);
        Settings(nameof(SceneSettings.FogColor), () => lighting.Fog?.Color);
        Settings(nameof(SceneSettings.FogStart), () => lighting.Fog?.Start);
        Settings(nameof(SceneSettings.FogEnd), () => lighting.Fog?.End);
        Settings(nameof(SceneSettings.ShadowDistance), () => lighting.Shadows.Distance);
        Settings(nameof(SceneSettings.ShadowStrength), () => lighting.Shadows.Strength);
        if (app.Resources.TryGet<Client.WindowConfig>(out var window)) Settings(nameof(SceneSettings.ClearColor), () => window.ClearColor);

        void Settings(string field, Func<object?> value) => extensions.InEffect[typeof(SceneSettings).GetField(field)!] = value;
        void Start<T>(string field, Func<object?, object?> value) => extensions.StartValues[typeof(T).GetField(field)!] = value;
    }

    /// <summary>The 4 named uniform slots: name, type, and an editor for the type (a texture takes drops from Assets).</summary>
    private static bool DrawUniforms(EditorGui gui, string label, ref MaterialUniforms value)
    {
        var used = 0;
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
            if (!string.IsNullOrEmpty(value[i].Name)) used++;
        if (!gui.TreeNode(label, defaultOpen: used > 0)) return false;
        gui.LabelDim($"{used} of {MaterialUniforms.Capacity} slots used. An empty name frees a slot.");
        var changed = false;
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
        {
            gui.PushId(i);
            var slot = value[i];
            if (DrawSlot(gui, SlotLabels[i], ref slot))
            {
                if (string.IsNullOrEmpty(slot.Name)) slot = default;
                switch (i)
                {
                    case 0: value.Uniform0 = slot; break;
                    case 1: value.Uniform1 = slot; break;
                    case 2: value.Uniform2 = slot; break;
                    default: value.Uniform3 = slot; break;
                }
                changed = true;
            }
            gui.PopId();
        }
        gui.TreePop();
        return changed;
    }

    private static bool DrawSlot(EditorGui gui, string label, ref MaterialUniform slot)
    {
        var name = slot.Name ?? "";
        gui.SetNextWidth(140);
        var changed = gui.TextField(label, ref name, 64);
        if (changed) slot.Name = name;
        if (string.IsNullOrEmpty(slot.Name)) return changed;
        gui.Indent();
        var kind = slot.Kind;
        if (gui.EnumField("Type", ref kind))
        {
            slot.Kind = kind;
            changed = true;
        }
        var v = slot.Value;
        switch (slot.Kind)
        {
            case MaterialUniformKind.Float:
                if (gui.FloatField("Value", ref v.X, 0.01f)) { slot.Value = v; changed = true; }
                break;
            case MaterialUniformKind.Vec2:
            {
                var v2 = new Vector2(v.X, v.Y);
                if (gui.VectorField("Value", ref v2, 0.01f)) { slot.Value = new Vector4(v2, 0, 0); changed = true; }
                break;
            }
            case MaterialUniformKind.Vec3:
            {
                var v3 = new Vector3(v.X, v.Y, v.Z);
                if (gui.VectorField("Value", ref v3, 0.01f)) { slot.Value = new Vector4(v3, 0); changed = true; }
                break;
            }
            case MaterialUniformKind.Vec4:
            {
                // vec4 doubles as a colour (channels 0..1): a swatch next to the numbers.
                var c = new Color((byte)(Math.Clamp(v.X, 0, 1) * 255), (byte)(Math.Clamp(v.Y, 0, 1) * 255), (byte)(Math.Clamp(v.Z, 0, 1) * 255), (byte)(Math.Clamp(v.W, 0, 1) * 255));
                if (gui.VectorField("Value", ref v, 0.01f)) { slot.Value = v; changed = true; }
                else if (gui.ColorField("As colour", ref c)) { slot.Value = new Vector4(c.R, c.G, c.B, c.A) / 255f; changed = true; }
                break;
            }
            case MaterialUniformKind.Int:
            {
                var n = (int)v.X;
                if (gui.IntField("Value", ref n)) { slot.Value = new Vector4(n, 0, 0, 0); changed = true; }
                break;
            }
            case MaterialUniformKind.Texture:
            {
                var t = slot.Texture;
                if (gui.AssetField("Texture", ref t)) { slot.Texture = t; changed = true; }
                break;
            }
            default:
                gui.LabelDim("Pick a type.");
                break;
        }
        gui.Unindent();
        return changed;
    }
}

/// <summary>
/// The Lighting panel (Window menu): the scene's look, saved with it. The light, fog and shadow reach of its
/// <see cref="SceneSettings"/>, its <see cref="SceneLook"/>, and the default <see cref="PostProcess"/> of cameras without
/// their own, all on the scene's settings entity and edited like any component. Under them the renderer's light limits,
/// which code sets while building the app.
/// </summary>
internal sealed class LightingPanel(App app, SceneSettingsPanel settings) : IEditorPanel
{
    private static readonly HashSet<string> LightFields =
    [
        nameof(SceneSettings.AmbientColor), nameof(SceneSettings.AmbientIntensity), nameof(SceneSettings.FogColor), nameof(SceneSettings.FogStart),
        nameof(SceneSettings.FogEnd), nameof(SceneSettings.ShadowDistance), nameof(SceneSettings.ShadowStrength),
    ];

    private static readonly Func<FieldMeta, bool> IsLight = static f => LightFields.Contains(f.Name);

    public string Title => "Lighting";

    /// <summary>The entity whose look is edited: the one in effect, else the scene's settings entity (which gets one on the first edit).</summary>
    internal Entity Source
    {
        get
        {
            var source = app.Resources.TryGet<ActiveSceneLook>(out var look) ? look.Source : default;
            return source.IsAlive && source.Has<SceneLook>() ? source : settings.Source;
        }
    }

    public void Draw(EditorContext context)
    {
        var gui = context.Gui;
        if (!app.Resources.TryGet<Lighting>(out var lighting))
        {
            gui.LabelDim("No Lighting resource (3D rendering isn't in this app).");
            return;
        }
        var source = Source;
        if (!source.IsAlive)
        {
            gui.LabelWrapped("This scene has no look of its own: it uses the engine's or the game's lighting.");
            gui.Spacing();
            gui.BeginDisabled(context.IsNetworked);
            if (gui.Button("Create Scene Look", -1)) settings.Create(context);
            gui.EndDisabled();
            gui.Spacing();
        }
        else DrawScene(context, source);
        if (gui.CollapsingHeader("Light limits (set in code)", defaultOpen: false)) DrawLimits(context, lighting);
    }

    private void DrawScene(EditorContext context, Entity source)
    {
        var gui = context.Gui;
        gui.Label("On");
        gui.SameLine();
        if (gui.SmallButton(context.Label(source) + "##source")) context.State.Selected = source;
        gui.Tooltip("Click to select this entity.");
        gui.LabelWrapped("Saved with the scene. What isn't set keeps the engine's or the game's value, shown greyed out.");
        if (gui.FieldError is { } error) gui.LabelWrapped(error);
        gui.BeginDisabled(context.IsReadOnly(source));
        gui.PushId(source.Id);

        var lightSource = settings.Source;
        if (lightSource.IsAlive && gui.CollapsingHeader("Light and fog"))
        {
            gui.BeginDisabled(context.IsNetworked); // shared simulation state, as in Scene Settings
            var light = lightSource.Get<SceneSettings>();
            if (gui.FieldsWhere(ref light, lightSource.Id, IsLight)) context.SetComponent(lightSource, light);
            gui.EndDisabled();
        }
        if (gui.CollapsingHeader("Look"))
        {
            var look = source.TryGet<SceneLook>(out var set) ? set : new SceneLook();
            if (gui.Fields(ref look, source.Id)) context.SetComponent(source, look);
        }
        if (gui.CollapsingHeader("Post-processing", defaultOpen: false)) DrawPostProcess(context, source);

        gui.PopId();
        gui.EndDisabled();
    }

    /// <summary>The scene's default post-processing: a <see cref="PostProcess"/> beside its look.</summary>
    private static void DrawPostProcess(EditorContext context, Entity source)
    {
        var gui = context.Gui;
        if (!source.TryGet<PostProcess>(out var post))
        {
            gui.LabelWrapped("Bloom, colour grading and the rest for every camera without a PostProcess of its own.");
            if (!gui.Button("Add Post-processing", -1)) return;
            if (source.Has<SceneLook>()) context.SetComponent(source, new PostProcess());
            else context.UndoStack.Execute(new CompositeCommand([Add<SceneLook>(source), Add<PostProcess>(source)])); // it counts beside a look only
            return;
        }
        gui.LabelDim("For cameras without a PostProcess of their own.");
        if (gui.Fields(ref post, source.Id)) context.SetComponent(source, post);
        if (gui.Button("Remove Post-processing", -1)) context.UndoStack.Execute(new RemoveComponentCommand(source, ComponentInfo.For(typeof(PostProcess))!));
    }

    private static AddComponentCommand Add<T>(Entity entity) where T : struct, IComponent => new(entity, ComponentInfo.For(typeof(T))!, null);

    /// <summary>The sizes of the shaders' light arrays, fixed once the renderer starts, and a view of the shadow cascades (not saved).</summary>
    private static void DrawLimits(EditorContext context, Lighting lighting)
    {
        var gui = context.Gui;
        var frozen = lighting.LimitsFrozen;
        gui.BeginDisabled(frozen);
        var d = lighting.MaxDirectionalLights;
        var p = lighting.MaxPointLights;
        var s = lighting.MaxSpotLights;
        if (gui.IntField("Directional (1-16)", ref d, 0.05f, 1, 16)) TrySet(context, () => lighting.MaxDirectionalLights = d);
        if (gui.IntField("Point (0-64)", ref p, 0.05f, 0, 64)) TrySet(context, () => lighting.MaxPointLights = p);
        if (gui.IntField("Spot (0-64)", ref s, 0.05f, 0, 64)) TrySet(context, () => lighting.MaxSpotLights = s);
        var ss = lighting.MaxShadowedSpotLights;
        var sp = lighting.MaxShadowedPointLights;
        if (gui.IntField("Shadowed spot (0-16)", ref ss, 0.05f, 0, 16)) TrySet(context, () => lighting.MaxShadowedSpotLights = ss);
        if (gui.IntField("Shadowed point (0-8)", ref sp, 0.05f, 0, 8)) TrySet(context, () => lighting.MaxShadowedPointLights = sp);
        gui.EndDisabled();
        var slots = Lighting.LightUniformSlots(lighting.MaxDirectionalLights, lighting.MaxPointLights, lighting.MaxSpotLights,
            lighting.MaxShadowedSpotLights, lighting.MaxShadowedPointLights);
        gui.LabelDim($"{slots} of {Lighting.LightUniformBudget} uniform slots");
        gui.Tooltip("vec4 slots: 2 per directional, 3 per point, 5 per spot, 5 per shadowed spot, 1 per shadowed point light.");
        if (frozen) gui.LabelDim("Fixed: the renderer has started. Set them while building the app.");

        var shadows = lighting.Shadows;
        if (gui.Checkbox("Tint cascades", ref shadows.DebugCascades)) lighting.Shadows = shadows;
        gui.Tooltip("Tints the sun's shadow cascades red, green, blue and yellow, to show where the splits fall. Not saved.");
    }

    private static void TrySet(EditorContext context, Action set)
    {
        try { set(); }
        catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException) { context.SetStatus(e.Message); }
    }
}
