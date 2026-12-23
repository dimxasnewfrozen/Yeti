using System.Globalization;
using System.Numerics;
using System.Reflection;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// Draws ImGui widgets for scene fields (<see cref="SceneSchema"/> value kinds) and writes edits back into boxed
/// structs. The caller writes the box to the entity when anything changed. Field types with a drawer registered in
/// <see cref="EditorExtensions.AddFieldDrawer{T}"/> use it instead.
/// </summary>
internal sealed partial class FieldEditor(AssetServer assets, World world, EntityLabels labels, EditorExtensions extensions, EditorGui gui)
{
    private readonly Dictionary<Type, (string[] Names, Array Values)> _enums = new();
    private readonly Dictionary<(int, FieldInfo, int), (Quaternion Q, Vector3 Euler)> _euler = new();
    private int _element; // the collection element being drawn (+1), keeping element rotations apart in _euler
    private static readonly List<string> IndexLabels = [];
    private readonly Dictionary<int, (string Key, string Relative)> _assetPaths = new();
    private readonly List<(int Old, int New)> _assetChanges = [];
    private readonly List<Entity> _entityMatches = [];
    private string _entitySearch = "";
    private string _entityMatchesFor = "";
    private int _entityId;

    /// <summary>The last asset load error, shown by the inspector until the next successful edit.</summary>
    public string? Error { get; private set; }

    /// <summary>
    /// A suffix appended to a path typed or dropped into an asset field of the given handle type, when the path has no
    /// options of its own: shader fields load surface shaders (<c>?surface</c>), since every saved shader field
    /// (<c>Material.Shader</c>, <c>ModelRenderer.Shader</c>) takes one. Main thread only.
    /// </summary>
    public static readonly Dictionary<Type, (string Suffix, string Hint)> AssetKeyOptions = new();

    /// <summary>
    /// Per-field overrides of <see cref="AssetKeyOptions"/> (a <see cref="Graphics.PostEffect"/>'s shader is a screen
    /// shader, though other <see cref="Graphics.Shader"/> fields are surface shaders). An empty suffix adds none.
    /// </summary>
    public static readonly Dictionary<FieldInfo, (string Suffix, string Hint)> FieldAssetKeyOptions = new();

    private static readonly Dictionary<FieldInfo, bool> NullableStrings = new();
    private static readonly NullabilityInfoContext Nullability = new();

    /// <summary>Whether <paramref name="field"/> is declared <c>string?</c> (cached per field).</summary>
    internal static bool IsNullableString(FieldInfo? field)
    {
        if (field == null || field.FieldType != typeof(string)) return false;
        lock (NullableStrings) // process-wide; NullabilityInfoContext isn't thread-safe either
        {
            if (NullableStrings.TryGetValue(field, out var nullable)) return nullable;
            nullable = Nullability.Create(field).WriteState == NullabilityState.Nullable;
            NullableStrings[field] = nullable;
            return nullable;
        }
    }

    /// <summary>
    /// The asset handles the last <see cref="DrawStruct"/> changed (old id, new id), or null. Each new id carries the
    /// reference its load took; the caller hands them to the undo command (<see cref="AssetRefs"/>).
    /// </summary>
    public (int Old, int New)[]? TakeAssetChanges()
    {
        if (_assetChanges.Count == 0) return null;
        var changes = _assetChanges.ToArray();
        _assetChanges.Clear();
        return changes;
    }

    /// <summary>
    /// An edit the user asked to give every selected object even though the edited one already has the value ("Set All to
    /// This Value", or that value typed over a mixed one). Taken by the caller after a draw that returned true.
    /// </summary>
    public FieldSpread? TakeSpread()
    {
        var spread = _spread;
        _spread = null;
        return spread;
    }

    private FieldSpread? _spread;
    private Type? _root;       // what _path starts from: the struct or class drawn, or a collection's element
    private bool _inElement;   // inside a collection, where a field has no fixed path
    private readonly List<FieldInfo> _path = [];

    /// <summary>The fields that differ from the prefab, as steps from what is drawn next; they are marked and can be reverted and applied. Set before each draw.</summary>
    public FieldInfo[][] Overridden { get; set; } = [];

    private (OverrideAction Action, string Field)? _overrideAction;

    /// <summary>What a field's menu asked to do with its override, once.</summary>
    public (OverrideAction Action, string Field)? TakeOverrideAction()
    {
        var action = _overrideAction;
        _overrideAction = null;
        return action;
    }

    /// <summary>Whether the field at the current path, or something in it, differs from the prefab.</summary>
    private bool DiffersHere()
    {
        if (_inElement) return false;
        foreach (var fields in Overridden)
        {
            if (fields.Length < _path.Count) continue;
            var same = true;
            for (var i = 0; i < _path.Count && same; i++) same = fields[i] == _path[i];
            if (same) return true;
        }
        return false;
    }

    private MixedNode? _mixed; // what differs between the selected objects at the value being drawn

    /// <summary>
    /// Draws every field of <paramref name="box"/>; returns true if one changed (the box is updated). With
    /// <paramref name="mixed"/> the values that differ between the selected objects show as such; <paramref name="only"/>
    /// leaves out fields.
    /// </summary>
    public bool DrawStruct(StructMeta meta, object box, int entityId, MixedNode? mixed = null, Func<FieldMeta, bool>? only = null)
    {
        Begin(meta.Type, entityId);
        var changed = false;
        var labels = gui.LeftLabels;
        gui.LeftLabels = true; // field drawers line up with the built-in fields
        for (var i = 0; i < meta.Fields.Length; i++)
        {
            var field = meta.Fields[i];
            if (only != null && !only(field)) continue;
            if (!DrawMember(field, box, mixed?[i], out _, out var value)) continue;
            field.Field.SetValue(box, value);
            changed = true;
        }
        gui.LeftLabels = labels;
        return changed;
    }

    /// <summary>
    /// Draws every field of <paramref name="instance"/> (a class instance such as a script, or a box) without writing
    /// anything: when one changes, reports it and its old and new values for the caller's undoable edit.
    /// </summary>
    public bool DrawFields(StructMeta meta, object instance, int entityId, out FieldMeta? changedField, out object? before, out object? after, MixedNode? mixed = null)
    {
        Begin(meta.Type, entityId);
        changedField = null;
        before = after = null;
        var labels = gui.LeftLabels;
        gui.LeftLabels = true;
        for (var i = 0; i < meta.Fields.Length; i++)
        {
            var field = meta.Fields[i];
            ImGui.PushID(field.Name);
            var changed = DrawMember(field, instance, mixed?[i], out var old, out var value);
            ImGui.PopID();
            if (!changed || changedField != null) continue;
            changedField = field;
            before = old;
            after = value;
        }
        gui.LeftLabels = labels;
        return changedField != null;
    }

    private void Begin(Type root, int entityId)
    {
        _entityId = entityId;
        _assetChanges.Clear();
        _spread = null;
        _root = root;
        _inElement = false;
        _path.Clear();
        Ui.TakeLabelMenu(); // a label drawn elsewhere
    }

    /// <summary>One field of a struct or object: its group's title, the value, and its right-click menu. Nothing while its condition hides it.</summary>
    private bool DrawMember(FieldMeta field, object container, MixedNode? mixed, out object? old, out object? value)
    {
        old = value = null;
        var hints = FieldHints.For(field.Field);
        if (!hints.IsShown(container)) return false;
        if (hints.Header is { } title) Ui.GroupTitle(title);
        old = value = field.Field.GetValue(container);
        var outer = _mixed;
        _mixed = mixed;
        _path.Add(field.Field);
        var differs = Overridden.Length > 0 && DiffersHere();
        var (outerDiffers, y) = (Ui.LabelDiffers, ImGui.GetCursorScreenPos().Y);
        Ui.LabelDiffers = differs;
        var changed = DrawValue(LabelOf(field.Field), field.Value, field.Field, ref value);
        Ui.LabelDiffers = outerDiffers;
        if (differs) Ui.MarkOverridden(y);
        changed |= FieldMenu(field, differs, ref value);
        _path.RemoveAt(_path.Count - 1);
        _mixed = outer;
        return changed;
    }

    /// <summary>A field's label: its name in words, except the material file's, which says what it is.</summary>
    internal static string LabelOf(FieldInfo field) => field == SharedField ? "Material file" : FieldNames.Readable(SettingsSchema.NameOf(field));

    /// <summary>The right-click menu of a field, on its label or its widget: back to the default, or the same value for the whole selection.</summary>
    private bool FieldMenu(FieldMeta field, bool differs, ref object? value)
    {
        var changed = false;
        ImGui.PushID(field.Name);
        if (Ui.TakeLabelMenu()) ImGui.OpenPopup("##field-menu");
        if (ImGui.BeginPopup("##field-menu"))
        {
            Ui.Dim(LabelOf(field.Field));
            if (differs)
            {
                var path = string.Join('.', _path.ConvertAll(static f => f.Name));
                if (ImGui.MenuItem("Revert to Prefab")) _overrideAction = (OverrideAction.Revert, path);
                if (ImGui.MenuItem("Apply to Prefab")) _overrideAction = (OverrideAction.Apply, path);
                ImGui.Separator();
            }
            var hasDefault = TryGetDefault(field.Value, out var initial);
            var different = hasDefault && (_mixed is { Any: true } || !MultiEdit.Same(field.Value, value, initial));
            if (ImGui.MenuItem("Reset to Default", "", false, different))
            {
                var ids = new List<int>();
                MultiEdit.CollectAssets(field.Value, value, ids);
                foreach (var id in ids) _assetChanges.Add((id, 0));
                value = SceneSchema.CopyValue(field.Value, initial);
                Spread();
                changed = true;
            }
            if (_mixed != null && ImGui.MenuItem("Set All to This Value", "", false, _mixed.Any))
            {
                Spread();
                changed = true;
            }
            ImGui.EndPopup();
        }
        ImGui.PopID();
        return changed;
    }

    /// <summary>Gives the field at the current path to the whole selection, whatever each object has now.</summary>
    private void Spread(int parts = 0)
    {
        if (!_inElement) _spread = new FieldSpread(_path.ConvertAll(static f => (PathStep)f).ToArray(), parts);
    }

    /// <summary>What the field at the current path holds in a new component, script or element.</summary>
    private bool TryGetDefault(ValueMeta meta, out object? value)
    {
        value = _root != null ? NewOf(_root) : null;
        if (value == null) return false;
        foreach (var field in _path)
        {
            // Inside a nullable that is off by default: what it starts with when switched on.
            value ??= DefaultOf(field.DeclaringType!);
            value = field.GetValue(value!);
        }
        return value != null || meta.Kind is ValueKind.Nullable or ValueKind.String or ValueKind.Array or ValueKind.List or ValueKind.Custom;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, object?> News = new(), Zeros = new();

    /// <summary>A new component, script or struct as the engine makes one (its constructor's defaults), shared: copy what is taken from it. Null if it can't be made.</summary>
    internal static object? NewOf(Type type) => News.GetOrAdd(type, static t =>
    {
        try { return Activator.CreateInstance(t); }
        catch (Exception e) when (e is MissingMethodException or TargetInvocationException or MemberAccessException) { return null; }
    });

    /// <summary>A struct type's all-zero value, whatever its constructor does; made once per type.</summary>
    internal static object ZeroOf(Type type) => Zeros.GetOrAdd(type, static t => System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t))!;

    /// <summary>One asset handle field (<see cref="EditorGui.AssetField{T}"/>): a path box with drop target, as in the inspector.</summary>
    public bool DrawAssetHandle(string label, ValueMeta meta, ref object? value) => DrawAsset(label, meta, ref value);

    /// <summary>Whether a value is one widget on a labelled row (not a tree of its own, a custom drawer, or a toggle and a value).</summary>
    private bool IsRow(ValueMeta meta) => meta.Kind switch
    {
        ValueKind.Array or ValueKind.List or ValueKind.Nullable => false,
        _ when extensions.FieldDrawers.ContainsKey(meta.Type) => false,
        ValueKind.Struct => meta.Type == typeof(Rect),
        _ => true,
    };

    /// <summary>One field: a labelled row, a tree of rows (collections, nested structs), or its extension's drawer.</summary>
    private bool DrawValue(string label, ValueMeta meta, FieldInfo field, ref object? value)
    {
        if (meta.Kind == ValueKind.Nullable) return DrawNullable(label, meta, field, ref value);
        if (extensions.FieldDrawers.TryGetValue(meta.Type, out var custom))
        {
            if (_mixed is { Any: true }) Ui.Dim(Ui.MixedText + " differs between the selected objects");
            return custom.Draw(gui, label, ref value);
        }
        if (meta.Kind is ValueKind.Array or ValueKind.List) return DrawCollection(label, meta, field, ref value);
        if (meta.Type == typeof(Graphics.Material)) return DrawMaterial(label, ref value);
        if (meta.Kind == ValueKind.Struct && meta.Type != typeof(Rect)) return DrawNested(label, meta, ref value);
        Ui.BeginField(label, FieldHints.For(field));
        var changed = DrawWidget(meta, field, ref value);
        Ui.EndField();
        return changed;
    }

    /// <summary>
    /// A checkbox that sets or clears the value, then the value's editor (greyed out while there is none, showing what is
    /// in effect instead where that is known). A <c>bool?</c> is one drop-down: not set, on or off.
    /// </summary>
    private bool DrawNullable(string label, ValueMeta meta, FieldInfo field, ref object? value)
    {
        var inner = meta.Inner!;
        var row = IsRow(inner);
        var has = value != null;
        var hints = FieldHints.For(field);
        var inEffect = !has && !_inElement && extensions.InEffect.TryGetValue(field, out var current) ? current() : null;
        if (inner.Kind == ValueKind.Bool && row) return DrawOptionalBool(label, hints, inEffect, ref value);
        ImGui.PushID(label);
        if (row) Ui.Label(label, hints);
        var toggled = Ui.Checkbox("##has", ref has);
        if (_mixed is { Presence: true }) Ui.CoverMixed();
        ImGui.PopID();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Has a value");
        if (toggled)
        {
            value = has ? SceneSchema.CopyValue(inner, StartOf(field, inEffect) ?? DefaultOf(inner.Type)) : null;
            return true;
        }
        ImGui.SameLine();
        if (row) Ui.Labelled();
        if (value != null) return DrawValue(label, inner, field, ref value);
        if (!row)
        {
            // Off, and more than one row: its name only, so what isn't set stays out of the way.
            ImGui.AlignTextToFramePadding();
            Ui.Dim(label);
            if (!_inElement) Ui.LabelItem(hints);
            return false;
        }
        // Off: the value's editor greyed out, so the row reads "enable checkbox + editor".
        var placeholder = inEffect ?? Placeholder(inner.Type); // cached: no boxing per frame
        ImGui.BeginDisabled();
        DrawValue(label, inner, field, ref placeholder);
        ImGui.EndDisabled();
        return false;
    }

    private static readonly string[] OnOff = ["Off", "On"];

    private bool DrawOptionalBool(string label, FieldHints hints, object? inEffect, ref object? value)
    {
        Ui.BeginField(label, hints);
        var changed = false;
        var preview = value is bool set ? OnOff[set ? 1 : 0] : inEffect is bool now ? now ? "Not set (on)" : "Not set (off)" : "Not set";
        if (ImGui.BeginCombo("##v", preview))
        {
            if (ImGui.Selectable("Not set", value == null)) (value, changed) = (null, true);
            for (var i = 1; i >= 0; i--)
                if (ImGui.Selectable(OnOff[i], value is bool v && v == (i == 1))) (value, changed) = (i == 1, true);
            ImGui.EndCombo();
        }
        if (_mixed is { Any: true }) Ui.CoverMixed();
        Ui.EndField();
        return changed;
    }

    /// <summary>What a nullable starts with when switched on: what is in effect now, switched on if that is off.</summary>
    private object? StartOf(FieldInfo field, object? inEffect) =>
        !_inElement && extensions.StartValues.TryGetValue(field, out var start) ? start(inEffect) : inEffect;

    /// <summary>Whether a nested struct is a feature that is switched off: its first field says so (<c>Enabled</c>, or a mode of None).</summary>
    private static bool IsOff(StructMeta meta, object value) => meta.Fields is [var first, ..] && first.Name switch
    {
        "Enabled" => first.Field.GetValue(value) is false,
        "Mode" => first.Field.GetValue(value) is Enum mode && mode.ToString() is "None" or "Off",
        _ => false,
    };

    /// <summary>A nested struct: a tree node with a row per field. A feature that is off starts closed, so a list of them can be read.</summary>
    private bool DrawNested(string label, ValueMeta meta, ref object? value)
    {
        var off = !_inElement && value != null && IsOff(meta.Struct!, value);
        var open = ImGui.TreeNodeEx(label, off ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.DefaultOpen);
        if (!_inElement && _path.Count > 0) Ui.LabelItem(FieldHints.For(_path[^1]));
        if (off)
        {
            ImGui.SameLine();
            Ui.Dim("off");
        }
        if (!open) return false;
        var nested = value!; // a boxed copy of the nested struct
        var changed = false;
        var mixed = _mixed;
        var menu = Ui.TakeLabelMenu(); // this node's: its fields have their own
        for (var i = 0; i < meta.Struct!.Fields.Length; i++)
        {
            var field = meta.Struct.Fields[i];
            if (!DrawMember(field, nested, mixed?[i], out _, out var inner)) continue;
            field.Field.SetValue(nested, inner);
            changed = true;
        }
        if (menu) Ui.KeepLabelMenu();
        ImGui.TreePop();
        if (changed) value = nested;
        return changed;
    }

    /// <summary>The widget of a row (the label is drawn, the width set and the id scoped).</summary>
    private unsafe bool DrawWidget(ValueMeta meta, FieldInfo field, ref object? value)
    {
        var hints = FieldHints.For(field);
        var mixed = _mixed is { Any: true };
        var changed = DrawWidget(meta, field, hints, mixed, ref value);
        if (mixed && meta.Kind is not (ValueKind.Int32 or ValueKind.Single or ValueKind.Vector2 or ValueKind.Vector3 or ValueKind.Vector4 or ValueKind.Quaternion))
            Ui.CoverMixed();
        return changed;
    }

    private unsafe bool DrawWidget(ValueMeta meta, FieldInfo field, FieldHints hints, bool mixed, ref object? value)
    {
        const string id = "##v";
        switch (meta.Kind)
        {
            case ValueKind.Bool:
            {
                var v = (bool)value!;
                if (!Ui.Checkbox(id, ref v)) return false;
                value = v;
                return true;
            }
            case ValueKind.Int32:
            {
                var v = (int)value!;
                if (!DrawInteger(id, hints, mixed, ref v)) return false;
                value = v;
                return true;
            }
            case ValueKind.Byte or ValueKind.SByte or ValueKind.Int16 or ValueKind.UInt16 or ValueKind.UInt32 or ValueKind.Int64:
            {
                var v = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                if (!ImGui.DragScalar(id, ImGuiDataType.S64, (IntPtr)(&v), hints.Step > 1 ? (float)hints.Step * 0.5f : 0.2f)) return false;
                return TryConvert((long)Math.Clamp(v, hints.Min, hints.Max), meta.Type, ref value);
            }
            case ValueKind.UInt64:
            {
                var v = (ulong)value!;
                if (!ImGui.DragScalar(id, ImGuiDataType.U64, (IntPtr)(&v), 0.2f)) return false;
                value = v;
                return true;
            }
            case ValueKind.Single:
            {
                var v = (float)value!;
                if (!DrawFloat(id, hints, mixed, ref v)) return false;
                value = v;
                return true;
            }
            case ValueKind.Double or ValueKind.Decimal:
            {
                var v = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (!ImGui.DragScalar(id, ImGuiDataType.Double, (IntPtr)(&v), hints.Step > 0 ? (float)hints.Step : 0.1f)) return false;
                return TryConvert(Math.Clamp(v, hints.Min, hints.Max), meta.Type, ref value);
            }
            case ValueKind.Char:
            {
                var s = value is char c && c != '\0' ? c.ToString() : "";
                if (!ImGui.InputText(id, ref s, 2) || s.Length == 0) return false;
                value = s[0];
                return true;
            }
            case ValueKind.String:
            {
                var s = (string?)value ?? "";
                if (!ImGui.InputText(id, ref s, 1024)) return false;
                // A cleared `string?` field goes back to null (its "unset" meaning, e.g. TwoBoneIK.MidBone), not "".
                value = s.Length == 0 && IsNullableString(field) ? null : s;
                return true;
            }
            case ValueKind.Enum: return DrawEnum(id, meta.Type, ref value);
            case ValueKind.Vector2:
            {
                var v = (Vector2)value!;
                if (!DrawVector(new Span<float>(&v, 2), hints)) return false;
                value = v;
                return true;
            }
            case ValueKind.Vector3:
            {
                var v = (Vector3)value!;
                if (!DrawVector(new Span<float>(&v, 3), hints)) return false;
                value = v;
                return true;
            }
            case ValueKind.Vector4:
            {
                var v = (Vector4)value!;
                if (!DrawVector(new Span<float>(&v, 4), hints)) return false;
                value = v;
                return true;
            }
            case ValueKind.Quaternion: return DrawQuaternion(field, ref value);
            case ValueKind.Color:
            {
                var c = (Color)value!;
                var v = new Vector4(c.R, c.G, c.B, c.A) / 255f;
                if (!Ui.Swatch(id, ref v)) return false;
                v = Vector4.Clamp(v, Vector4.Zero, Vector4.One) * 255f + new Vector4(0.5f);
                value = new Color((byte)v.X, (byte)v.Y, (byte)v.Z, (byte)v.W);
                return true;
            }
            case ValueKind.Entity: return DrawEntity(id, ref value);
            case ValueKind.Custom:
            {
                // A converter type: shown as text unless a field drawer is registered (EditorExtensions.AddFieldDrawer).
                ImGui.AlignTextToFramePadding();
                Ui.Dim(value?.ToString() ?? "null");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{meta.Type.Name}: saved by a scene converter. Register a field drawer to edit it.");
                return false;
            }
            case ValueKind.AssetHandle: return DrawAsset(id, meta, ref value, field);
            case ValueKind.Struct: // a Rect
            {
                var r = (Rect)value!;
                var v = new Vector4(r.X, r.Y, r.Width, r.Height);
                var changed = Ui.Vector(new Span<float>(&v, 4), 0.1f, axes: false);
                Ui.Tooltip("x, y, width, height");
                if (!changed) return false;
                value = new Rect(v.X, v.Y, v.Z, v.W);
                return true;
            }
        }
        return false;
    }

    /// <summary>A float with its field's unit, limits and step: a slider when it has a range, else a dragged number.</summary>
    private bool DrawFloat(string id, FieldHints hints, bool mixed, ref float value)
    {
        var shown = hints.ToShown(value);
        var changed = hints.HasSlider
            ? Ui.Slider(id, ref shown, (float)hints.SliderMin, (float)hints.SliderMax, hints.Unit, mixed, hints.Step)
            : Ui.Number(id, ref shown, SpeedOf(hints), unit: hints.Unit, mixed: mixed, step: hints.Step);
        if (!changed) return false;
        var old = value;
        value = hints.ToStored(shown);
        if (mixed && value == old) Spread(); // typed what this one already has: still an edit of the others
        return true;
    }

    private static float SpeedOf(FieldHints hints) => hints.Step > 0 ? (float)hints.Step * 0.5f : hints.Unit is "°" ? 0.5f : 0.1f;

    private bool DrawInteger(string id, FieldHints hints, bool mixed, ref int value)
    {
        var step = (int)Math.Clamp(hints.Step, 0, int.MaxValue);
        var old = value;
        var changed = hints.HasSlider
            ? Ui.Integer(id, ref value, 0f, (int)hints.SliderMin, (int)hints.SliderMax, hints.Unit, mixed, step, slider: true)
            : Ui.Integer(id, ref value, step > 1 ? step * 0.5f : 0.2f, unit: hints.Unit, mixed: mixed, step: step);
        if (!changed) return false;
        value = (int)Math.Clamp(value, Math.Max(hints.Min, int.MinValue), Math.Min(hints.Max, int.MaxValue));
        if (mixed && value == old) Spread();
        return true;
    }

    /// <summary>A vector's components, each converted and limited like a single number (the unit is in the help: there is no room for it here).</summary>
    private bool DrawVector(Span<float> values, FieldHints hints)
    {
        Span<float> shown = stackalloc float[values.Length];
        for (var i = 0; i < values.Length; i++) shown[i] = hints.ToShown(values[i]);
        if (!Ui.Vector(shown, SpeedOf(hints), mixed: _mixed?.Parts ?? 0, step: hints.Step)) return false;
        var moved = false;
        for (var i = 0; i < values.Length; i++)
            if (shown[i] != hints.ToShown(values[i])) (values[i], moved) = (hints.ToStored(shown[i]), true); // the others keep their exact value
        if (!moved) Spread(1 << Ui.EditedPart);
        return true;
    }

    /// <summary>
    /// An array or <c>List&lt;T&gt;</c>: a tree node with each element's editor and buttons to remove it or move it up
    /// or down, and "+ Add" for a default element. Edits never change the collection in place: a new one replaces it, so
    /// undo history (and the shared read box) keep the old one.
    /// </summary>
    private bool DrawCollection(string label, ValueMeta meta, FieldInfo field, ref object? value)
    {
        var items = value as System.Collections.IList; // arrays and lists
        var count = items?.Count ?? 0;
        var open = ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.None);
        if (!_inElement) Ui.LabelItem(FieldHints.For(field));
        ImGui.SameLine();
        Ui.Dim(_mixed is { Any: true } ? Ui.MixedText : IndexLabel(count, round: true));
        if (!open) return false;
        if (_mixed is { Any: true }) Ui.Dim("Differs between the selected objects: an edit gives this list to all of them.");
        var menu = Ui.TakeLabelMenu();

        int remove = -1, from = -1, to = -1, edited = -1;
        object? editedValue = null;
        var add = false;
        var outer = _element;
        // Elements have no fixed path from the component: their fields' defaults come from a new element.
        var (root, path, inElement, mixed) = (_root, _path.ToArray(), _inElement, _mixed);
        (_root, _inElement, _mixed) = (meta.Element!.Type, true, null);
        _path.Clear();
        for (var i = 0; i < count; i++)
        {
            ImGui.PushID(i);
            if (Ui.IconButton(Icons.Remove + "##remove", "Remove")) remove = i;
            ImGui.SameLine(0, 0);
            ImGui.BeginDisabled(i == 0);
            if (Ui.IconButton(Icons.Up + "##up", "Move up")) (from, to) = (i, i - 1);
            ImGui.EndDisabled();
            ImGui.SameLine(0, 0);
            ImGui.BeginDisabled(i == count - 1);
            if (Ui.IconButton(Icons.Down + "##down", "Move down")) (from, to) = (i, i + 1);
            ImGui.EndDisabled();
            ImGui.SameLine();
            var item = items![i];
            _element = outer * 31 + i + 1;
            if (IsRow(meta.Element!))
            {
                Ui.Dim(IndexLabel(i, round: false));
                ImGui.SameLine();
                Ui.Labelled();
            }
            if (DrawValue(IndexLabel(i, round: false), meta.Element!, field, ref item)) (edited, editedValue) = (i, item);
            _element = outer;
            ImGui.PopID();
        }
        (_root, _inElement, _mixed) = (root, inElement, mixed);
        _path.AddRange(path);
        if (ImGui.Button(Icons.Add + " Add")) add = true;
        if (menu) Ui.KeepLabelMenu();
        ImGui.TreePop();
        if (remove < 0 && from < 0 && edited < 0 && !add) return false;

        var values = new List<object?>(count + 1);
        for (var i = 0; i < count; i++) values.Add(items![i]);
        if (edited >= 0) values[edited] = editedValue;
        if (from >= 0) (values[from], values[to]) = (values[to], values[from]);
        if (remove >= 0) values.RemoveAt(remove);
        if (add) values.Add(DefaultOf(meta.Element!.Type));
        value = Build(meta, values);
        return true;
    }

    private static object Build(ValueMeta meta, List<object?> values)
    {
        if (meta.Kind == ValueKind.Array)
        {
            var array = Array.CreateInstance(meta.Element!.Type, values.Count);
            for (var i = 0; i < values.Count; i++) array.SetValue(values[i], i);
            return array;
        }
        var list = (System.Collections.IList)Activator.CreateInstance(meta.Type)!;
        foreach (var v in values) list.Add(v);
        return list;
    }

    /// <summary>"[3]", or "(3)" when <paramref name="round"/>; cached so drawing a collection doesn't allocate labels.</summary>
    private static string IndexLabel(int index, bool round)
    {
        var slot = index * 2 + (round ? 1 : 0);
        while (IndexLabels.Count <= slot)
        {
            var n = IndexLabels.Count / 2;
            IndexLabels.Add(IndexLabels.Count % 2 == 0 ? $"[{n}]" : $"({n})");
        }
        return IndexLabels[slot];
    }

    /// <summary>
    /// The value a nullable starts with when switched on, or a list's "+ Add" appends: identity rotation, white, a
    /// string's "", an enabled <see cref="Graphics.PostEffect"/> (its default is off, which would look like a dead
    /// effect), otherwise <c>new T()</c> (which runs a struct's parameterless constructor, if it has one).
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, object?> Placeholders = new();

    /// <summary>
    /// The greyed-out value drawn for a null nullable field: <see cref="DefaultOf"/>, made once per type and reused
    /// (drawn disabled, so it's never edited).
    /// </summary>
    internal static object? Placeholder(Type type) => Placeholders.GetOrAdd(type, static t => DefaultOf(t));

    internal static object? DefaultOf(Type type)
    {
        if (type == typeof(Quaternion)) return Quaternion.Identity;
        if (type == typeof(Graphics.PostEffect)) return new Graphics.PostEffect(default);
        if (type == typeof(Color)) return Color.White;
        if (type == typeof(string)) return "";
        if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 0);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)) return Activator.CreateInstance(type);
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    private static bool TryConvert(object v, Type type, ref object? value)
    {
        try
        {
            value = Convert.ChangeType(v, type, System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }
        catch (OverflowException) { return false; } // out of the field type's range: ignore
    }

    private bool DrawEnum(string label, Type type, ref object? value)
    {
        if (!_enums.TryGetValue(type, out var e))
            _enums[type] = e = (Enum.GetNames(type), Enum.GetValues(type));
        var current = Array.IndexOf(e.Values, value);
        if (!ImGui.BeginCombo(label, current >= 0 ? e.Names[current] : value?.ToString() ?? "")) return false;
        var changed = false;
        for (var i = 0; i < e.Names.Length; i++)
        {
            var picked = ImGui.Selectable(e.Names[i], i == current);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip) && type.GetField(e.Names[i]) is { } member) Ui.Help(null, XmlDocs.Summary(member) ?? "");
            if (!picked) continue;
            value = e.Values.GetValue(i);
            changed = true;
        }
        ImGui.EndCombo();
        return changed;
    }

    /// <summary>Edited as yaw/pitch/roll-style Euler degrees (X pitch, Y yaw, Z roll, as <see cref="Quaternion.CreateFromYawPitchRoll"/>).</summary>
    private unsafe bool DrawQuaternion(FieldInfo field, ref object? value)
    {
        var q = (Quaternion)value!;
        var key = (_entityId, field, _element);
        // Keep the angles the user typed while the quaternion is the one they produced, so they don't jump around.
        var euler = _euler.TryGetValue(key, out var cached) && cached.Q == q ? cached.Euler : ToEulerDegrees(q);
        var edited = Ui.Vector(new Span<float>(&euler, 3), 0.5f, mixed: _mixed?.Parts ?? 0);
        Ui.Tooltip("Degrees: pitch (X), yaw (Y), roll (Z)");
        if (!edited)
        {
            _euler[key] = (q, euler);
            return false;
        }
        var result = FromEulerDegrees(euler);
        if (result == q) Spread(1 << Ui.EditedPart); // typed what this one already has over a mixed one
        _euler[key] = (result, euler);
        value = result;
        return true;
    }

    internal static Quaternion FromEulerDegrees(Vector3 euler)
    {
        const float rad = MathF.PI / 180f;
        return Quaternion.CreateFromYawPitchRoll(euler.Y * rad, euler.X * rad, euler.Z * rad);
    }

    internal static Vector3 ToEulerDegrees(Quaternion q)
    {
        q = q.LengthSquared() > 0 ? Quaternion.Normalize(q) : Quaternion.Identity;
        var sinPitch = 2f * (q.W * q.X - q.Y * q.Z);
        var pitch = MathF.Abs(sinPitch) >= 1f ? MathF.CopySign(MathF.PI / 2, sinPitch) : MathF.Asin(sinPitch);
        var yaw = MathF.Atan2(2f * (q.W * q.Y + q.X * q.Z), 1f - 2f * (q.X * q.X + q.Y * q.Y));
        var roll = MathF.Atan2(2f * (q.W * q.Z + q.X * q.Y), 1f - 2f * (q.X * q.X + q.Z * q.Z));
        return new Vector3(pitch, yaw, roll) * (180f / MathF.PI);
    }

    private unsafe bool DrawEntity(string label, ref object? value)
    {
        var target = (Entity)value!;
        var preview = target.IsAlive ? labels.Label(target) : target == default ? "None" : "(deleted)";
        var open = ImGui.BeginCombo(label, preview, ImGuiComboFlags.HeightLargest);
        if (!open)
        {
            // Drop an entity dragged from the hierarchy onto the closed combo.
            if (ImGui.IsItemHovered() && !HierarchyPanel.DraggedEntity.IsAlive) ImGui.SetTooltip("Pick an entity, or drag one here from the Hierarchy.");
            if (ImGui.BeginDragDropTarget())
            {
                var accepted = ImGui.AcceptDragDropPayload(HierarchyPanel.Payload).NativePtr != null && HierarchyPanel.DraggedEntity.IsAlive;
                ImGui.EndDragDropTarget();
                if (accepted)
                {
                    value = HierarchyPanel.DraggedEntity;
                    return true;
                }
            }
            return false;
        }
        var appearing = ImGui.IsWindowAppearing();
        if (appearing)
        {
            _entitySearch = "";
            ImGui.SetKeyboardFocusHere();
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##find", "Search", ref _entitySearch, 64);
        // The match list is rebuilt when the combo opens or the search changes, not every frame.
        if (appearing || _entitySearch != _entityMatchesFor) FindEntities();

        var changed = false;
        if (ImGui.Selectable("None", target == default))
        {
            value = default(Entity);
            changed = true;
        }
        var clipper = Ui.NewClipper();
        clipper.Begin(_entityMatches.Count);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                var entity = _entityMatches[i];
                if (!entity.IsAlive) continue;
                ImGui.PushID(entity.Id);
                if (ImGui.Selectable(labels.Label(entity), entity == target))
                {
                    value = entity;
                    changed = true;
                }
                ImGui.PopID();
            }
        }
        clipper.End();
        clipper.Destroy();
        ImGui.EndCombo();
        return changed;
    }

    private void FindEntities()
    {
        _entityMatchesFor = _entitySearch;
        _entityMatches.Clear();
        foreach (var handle in world.Store.Entities)
        {
            var entity = new Entity(handle);
            if (_entitySearch.Length == 0 || labels.Label(entity).Contains(_entitySearch, StringComparison.OrdinalIgnoreCase))
                _entityMatches.Add(entity);
        }
    }

    /// <summary>
    /// Shows the asset's path. Typing a path and pressing Enter, dropping a file from the asset browser, or choosing or
    /// importing one in the list behind the button, loads it with the handle's asset type. The load's reference goes to the undo command (see <see cref="TakeAssetChanges"/>); the
    /// editor never releases references the game or a scene added.
    /// </summary>
    private unsafe bool DrawAsset(string label, ValueMeta meta, ref object? value, FieldInfo? field = null)
    {
        var ops = meta.Handle!;
        var id = ops.GetId(value!);
        var path = PathOf(id);
        var key = ImGui.GetID(label);
        ImGui.SetNextItemWidth(-(UiScaling.Px(EditorTheme.Current.IconButton) + ImGui.GetStyle().ItemInnerSpacing.X)); // room for the list's button
        var hasOptions = field != null && FieldAssetKeyOptions.TryGetValue(field, out var options) || AssetKeyOptions.TryGetValue(meta.Type, out options);
        var entered = ImGui.InputTextWithHint(label, id == 0 ? "(none: drop a file here)" : "(made in code)", ref path, 512, ImGuiInputTextFlags.EnterReturnsTrue);
        if (!entered && ImGui.IsItemHovered())
            ImGui.SetTooltip($"{ops.AssetType.Name} #{id}. Type a path under the asset root and press Enter, or drop a file from the Assets panel."
                             + (hasOptions ? " " + options.Hint : ""));
        if (ImGui.BeginDragDropTarget())
        {
            // Any file: the handle's loader decides (Collider3D.Mesh takes .obj, .gltf and .glb, say). Not folders.
            if (!AssetBrowser.DraggingFolder && ImGui.AcceptDragDropPayload(AssetBrowser.Payload).NativePtr != null && AssetBrowser.DraggedPath is { } dropped)
            {
                path = dropped;
                entered = true;
            }
            ImGui.EndDragDropTarget();
        }
        if (PickAsset(key, ops.AssetType, path) is { } picked)
        {
            path = picked;
            entered = true;
        }
        if (!entered) return false;

        path = path.Trim();
        if (hasOptions && options.Suffix.Length > 0 && path.Length > 0 && path.IndexOf('?') < 0) path += options.Suffix;
        int newId;
        if (path.Length == 0) newId = 0;
        else
        {
            try { newId = assets.LoadNow(ops.AssetType, path); }
            catch (Exception e)
            {
                Error = $"Could not load '{path}' as {ops.AssetType.Name}: {e.Message}";
                return false;
            }
        }
        _assetChanges.Add((id, newId)); // the undo command takes over the load's reference (AssetRefs)
        Error = null;
        value = ops.FromId(newId);
        return true;
    }

    private string _pickSearch = "";
    private List<string> _pickFiles = [];
    private (uint Field, int Entity, string Path)? _imported; // what an import brought for a field, until it is drawn next

    /// <summary>
    /// The button after an asset field: a searchable list of the project's files of its kind, with Import... for one from
    /// elsewhere. Returns the file to use, on the frame it is chosen or its import is done.
    /// </summary>
    private string? PickAsset(uint key, Type assetType, string current) => extensions.Importer is { } importer
        ? Pick(key, null, importer, () => importer.FilesFor(assetType), importer.EndingsFor(assetType), current) : null;

    /// <summary>The same for a path that isn't an asset handle (a terrain layer's texture): files with one of these endings.</summary>
    /// <param name="key">The field's id.</param>
    /// <param name="button">The button's text, or null for the small one that follows a field.</param>
    /// <param name="endings">The endings that fit, with their dots.</param>
    /// <param name="current">The path the field has.</param>
    public string? PickFile(uint key, string? button, IReadOnlyList<string> endings, string current) =>
        extensions.Importer is { } importer ? Pick(key, button, importer, () => importer.ProjectFiles(endings), endings, current) : null;

    /// <summary>A text field for a file of the project, with a drop target and the list of files behind the button.</summary>
    public unsafe bool DrawPath(string id, ref string path, IReadOnlyList<string> endings)
    {
        var key = ImGui.GetID(id);
        ImGui.SetNextItemWidth(-(UiScaling.Px(EditorTheme.Current.IconButton) + ImGui.GetStyle().ItemInnerSpacing.X));
        var changed = ImGui.InputTextWithHint(id, "(none: drop a file here)", ref path, 512);
        if (AcceptFile(endings) is { } dropped) (path, changed) = (dropped, true);
        if (PickFile(key, null, endings, path) is { } picked) (path, changed) = (picked, true);
        return changed;
    }

    /// <summary>The file with one of these endings dropped from Assets on the item just drawn, or null.</summary>
    public static unsafe string? AcceptFile(IReadOnlyList<string> endings)
    {
        if (!ImGui.BeginDragDropTarget()) return null;
        var path = !AssetBrowser.DraggingFolder && AssetBrowser.DraggedPath is { } dragged && endings.Any(e => dragged.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            && ImGui.AcceptDragDropPayload(AssetBrowser.Payload).NativePtr != null ? dragged : null;
        ImGui.EndDragDropTarget();
        return path;
    }

    private string? Pick(uint key, string? button, AssetImporter importer, Func<List<string>> files, IReadOnlyList<string> endings, string current)
    {
        if (button == null) ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        ImGui.PushID((int)key);
        string? picked = null;
        if (_imported is { } import && import.Field == key && import.Entity == _entityId) (picked, _imported) = (import.Path, null);
        if (button != null ? ImGui.Button(button) : Ui.IconButton(Icons.Folder + "##pick", "Choose a file, or import one"))
        {
            _pickSearch = "";
            _pickFiles = files();
            ImGui.OpenPopup("##files");
        }
        if (ImGui.BeginPopup("##files"))
        {
            var width = UiScaling.Px(320);
            if (ImGui.Button(Icons.Import + " Import...", new Vector2(width, 0)))
            {
                var entity = _entityId;
                importer.Choose(importer.FolderFor(current, endings), endings.Count > 0 ? ("Files for this field", endings) : null, many: false, files =>
                {
                    if (files.Count > 0) _imported = (key, entity, files[0]);
                });
                ImGui.CloseCurrentPopup();
            }
            Ui.Tooltip("Copy a file from your computer into the project and use it here");
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(width);
            ImGui.InputTextWithHint("##search", Icons.Search + "  Search", ref _pickSearch, 64);
            if (ImGui.BeginChild("list", new Vector2(width, UiScaling.Px(260))))
            {
                if (_pickFiles.Count == 0) Ui.Dim("The project has no file of this kind yet.");
                foreach (var file in _pickFiles)
                {
                    if (_pickSearch.Length > 0 && !file.Contains(_pickSearch, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!ImGui.Selectable(file, file == current)) continue;
                    picked = file;
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.EndChild();
            ImGui.EndPopup();
        }
        ImGui.PopID();
        return picked;
    }

    private string PathOf(int id)
    {
        if (id == 0) return "";
        var key = assets.GetPath(id) ?? "";
        if (_assetPaths.TryGetValue(id, out var cached) && cached.Key == key) return cached.Relative;
        var root = AssetServer.ToKey(assets.Root).TrimEnd('/') + "/";
        var relative = key.StartsWith(root, AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? key[root.Length..]
            : key;
        _assetPaths[id] = (key, relative);
        return relative;
    }
}
