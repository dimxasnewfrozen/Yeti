using System.Numerics;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// The editor's own drawers for rendering types, registered through the public extension API (D-040) like a game's: a
/// <see cref="MaterialUniforms"/> drawer (named slots with typed editors and texture drops) and the Lighting panel.
/// Surface shader fields load as surface shaders (<see cref="Shaders.LoadSurface"/>). A game replaces a drawer by
/// registering its own for the same type.
/// </summary>
internal static class RenderingInspectors
{
    private static readonly string[] SlotLabels = ["Slot 0", "Slot 1", "Slot 2", "Slot 3"];

    public static void Register(EditorExtensions extensions)
    {
        FieldEditor.AssetKeyOptions[typeof(Shader)] = ("?surface",
            "Material and model shaders load as surface shaders (Shaders.LoadSurface): the path gets '?surface'.");
        FieldEditor.FieldAssetKeyOptions[typeof(PostEffect).GetField(nameof(PostEffect.Shader))!] = ("",
            "A post effect runs a screen shader (Shaders.Load): a fragment shader over the camera's image.");
        extensions.AddFieldDrawer<MaterialUniforms>(DrawUniforms);
        extensions.AddPanel(new LightingPanel(), EditorDock.Right, open: false);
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
/// The Lighting panel (Window menu): the renderer's light limits against the uniform budget, ambient light, the default
/// light and the global surface shader, from the <see cref="Lighting"/> resource. Run-time settings the game sets in
/// code: edits last until the app restarts, and the limits are fixed once the renderer has started.
/// </summary>
internal sealed class LightingPanel : IEditorPanel
{
    public string Title => "Lighting";

    public void Draw(EditorContext context)
    {
        var gui = context.Gui;
        if (!context.App.Resources.TryGet<Lighting>(out var lighting))
        {
            gui.LabelDim("No Lighting resource (3D rendering isn't in this app).");
            return;
        }
        gui.LabelWrapped("Run-time settings from the game's code: edits here last until the app restarts. Set them in code (the Lighting resource) to keep them.");
        gui.Separator();

        gui.Label("Light limits");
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
        gui.LabelDim($"{slots} of {Lighting.LightUniformBudget} vec4 uniform slots (2 per directional, 3 per point, 5 per spot, 5 per shadowed spot, 1 per shadowed point light)");
        if (frozen) gui.LabelDim("Fixed: the renderer has started. Set them while building the app.");
        gui.Separator();

        gui.Label("Shadows");
        var shadows = lighting.Shadows;
        var shadowsChanged = gui.IntField("Cascades (1-4)", ref shadows.Cascades, 0.05f, 1, ShadowSettings.MaxCascades);
        shadowsChanged |= gui.Checkbox("Tint cascades", ref shadows.DebugCascades);
        if (shadowsChanged) lighting.Shadows = shadows;
        gui.Tooltip("Tints the directional light's shadow cascades red, green, blue and yellow, to show where the splits fall.");
        gui.Separator();

        gui.Label("Ambient");
        var ambient = lighting.Ambient;
        var changed = gui.ColorField("Colour##ambient", ref ambient.Color);
        changed |= gui.FloatField("Intensity##ambient", ref ambient.Intensity, 0.01f, 0f, 8f);
        if (changed) lighting.Ambient = ambient;

        var useDefault = lighting.UseDefaultLight;
        if (gui.Checkbox("Default light when the scene has none", ref useDefault)) lighting.UseDefaultLight = useDefault;
        var direction = lighting.DefaultLightDirection;
        if (gui.VectorField("Default light direction", ref direction, 0.01f)) lighting.DefaultLightDirection = direction;

        var shader = lighting.Shader;
        if (gui.AssetField("Surface shader", ref shader))
        {
            gui.TakeAssetChanges(); // the resource holds the new shader now
            lighting.Shader = shader;
        }
        gui.Tooltip("Replaces the built-in lit shader for meshes without their own. Drop a .frag; it loads as a surface shader.");
    }

    private static void TrySet(EditorContext context, Action set)
    {
        try { set(); }
        catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException) { context.SetStatus(e.Message); }
    }
}
