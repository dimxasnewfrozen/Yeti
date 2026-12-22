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
internal sealed class FieldEditor(AssetServer assets, World world, EntityLabels labels, EditorExtensions extensions, EditorGui gui)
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

    /// <summary>
    /// Float fields stored in degrees, by <c>Namespace.Type.Field</c>, shown as a degree slider over their documented
    /// range. Named rather than typed because the editor doesn't reference the packages that declare them (physics).
    /// </summary>
    public static readonly Dictionary<string, (float Min, float Max)> DegreeFields = new(StringComparer.Ordinal)
    {
        ["Yeti.Physics3D.CharacterController3D.SlopeLimit"] = (0f, 90f),
        ["Yeti.Physics2D.CharacterController2D.SlopeLimit"] = (0f, 90f),
        ["Yeti.Graphics.LookAtIK.MaxAngle"] = (0f, 180f),
    };

    private static readonly Dictionary<FieldInfo, (float Min, float Max)?> DegreeCache = new();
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

    /// <summary>The degree range of <paramref name="field"/> if it is listed in <see cref="DegreeFields"/> (cached per field).</summary>
    internal static (float Min, float Max)? DegreeRange(FieldInfo? field)
    {
        if (field == null) return null;
        if (DegreeCache.TryGetValue(field, out var range)) return range;
        range = DegreeFields.TryGetValue(field.DeclaringType?.FullName + "." + field.Name, out var r) ? r : null;
        DegreeCache[field] = range;
        return range;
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

    /// <summary>Draws every field of <paramref name="box"/>; returns true if one changed (the box is updated).</summary>
    public bool DrawStruct(StructMeta meta, object box, int entityId)
    {
        _entityId = entityId;
        _assetChanges.Clear();
        var changed = false;
        var labels = gui.LeftLabels;
        gui.LeftLabels = true; // field drawers line up with the built-in fields
        foreach (var field in meta.Fields)
        {
            var value = field.Field.GetValue(box);
            if (!DrawValue(field.Name, field.Value, field.Field, ref value)) continue;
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
    public bool DrawFields(StructMeta meta, object instance, int entityId, out FieldMeta? changedField, out object? before, out object? after)
    {
        _entityId = entityId;
        _assetChanges.Clear();
        changedField = null;
        before = after = null;
        var labels = gui.LeftLabels;
        gui.LeftLabels = true;
        foreach (var field in meta.Fields)
        {
            var value = field.Field.GetValue(instance);
            var old = value;
            ImGui.PushID(field.Name);
            var changed = DrawValue(field.Name, field.Value, field.Field, ref value);
            ImGui.PopID();
            if (!changed || changedField != null) continue;
            changedField = field;
            before = old;
            after = value;
        }
        gui.LeftLabels = labels;
        return changedField != null;
    }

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
        if (extensions.FieldDrawers.TryGetValue(meta.Type, out var custom)) return custom.Draw(gui, label, ref value);
        if (meta.Kind is ValueKind.Array or ValueKind.List) return DrawCollection(label, meta, field, ref value);
        if (meta.Kind == ValueKind.Struct && meta.Type != typeof(Rect)) return DrawNested(label, meta, ref value);
        Ui.BeginField(label);
        var changed = DrawWidget(meta, field, ref value);
        Ui.EndField();
        return changed;
    }

    /// <summary>A checkbox that sets or clears the value, then the value's editor (greyed out while there is none).</summary>
    private bool DrawNullable(string label, ValueMeta meta, FieldInfo field, ref object? value)
    {
        var inner = meta.Inner!;
        var row = IsRow(inner);
        var has = value != null;
        ImGui.PushID(label);
        if (row) Ui.Label(label);
        var toggled = Ui.Checkbox("##has", ref has);
        ImGui.PopID();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Has a value");
        if (toggled)
        {
            value = has ? DefaultOf(inner.Type) : null;
            return true;
        }
        ImGui.SameLine();
        if (row) Ui.Labelled();
        if (value != null) return DrawValue(label, inner, field, ref value);
        // Off: the value's editor greyed out (its default), so the row reads "enable checkbox + editor".
        var placeholder = Placeholder(inner.Type); // cached: no boxing per frame
        ImGui.BeginDisabled();
        DrawValue(label, inner, field, ref placeholder);
        ImGui.EndDisabled();
        return false;
    }

    /// <summary>A nested struct: a tree node with a row per field.</summary>
    private bool DrawNested(string label, ValueMeta meta, ref object? value)
    {
        if (!ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen)) return false;
        var nested = value!; // a boxed copy of the nested struct
        var changed = false;
        foreach (var f in meta.Struct!.Fields)
        {
            var inner = f.Field.GetValue(nested);
            if (!DrawValue(f.Name, f.Value, f.Field, ref inner)) continue;
            f.Field.SetValue(nested, inner);
            changed = true;
        }
        ImGui.TreePop();
        if (changed) value = nested;
        return changed;
    }

    /// <summary>The widget of a row (the label is drawn, the width set and the id scoped).</summary>
    private unsafe bool DrawWidget(ValueMeta meta, FieldInfo field, ref object? value)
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
                if (!Ui.Integer(id, ref v, 0.2f)) return false;
                value = v;
                return true;
            }
            case ValueKind.Byte or ValueKind.SByte or ValueKind.Int16 or ValueKind.UInt16 or ValueKind.UInt32 or ValueKind.Int64:
            {
                var v = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                if (!ImGui.DragScalar(id, ImGuiDataType.S64, (IntPtr)(&v), 0.2f)) return false;
                return TryConvert(v, meta.Type, ref value);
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
                if (DegreeRange(field) is { } degrees)
                {
                    if (!Ui.Slider(id, ref v, degrees.Min, degrees.Max, "%.1f deg")) return false;
                    value = Math.Clamp(v, degrees.Min, degrees.Max);
                    return true;
                }
                if (!Ui.Number(id, ref v, 0.1f)) return false;
                value = v;
                return true;
            }
            case ValueKind.Double or ValueKind.Decimal:
            {
                var v = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (!ImGui.DragScalar(id, ImGuiDataType.Double, (IntPtr)(&v), 0.1f)) return false;
                return TryConvert(v, meta.Type, ref value);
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
                if (!Ui.Vector(new Span<float>(&v, 2), 0.1f)) return false;
                value = v;
                return true;
            }
            case ValueKind.Vector3:
            {
                var v = (Vector3)value!;
                if (!Ui.Vector(new Span<float>(&v, 3), 0.1f)) return false;
                value = v;
                return true;
            }
            case ValueKind.Vector4:
            {
                var v = (Vector4)value!;
                if (!Ui.Vector(new Span<float>(&v, 4), 0.1f)) return false;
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
        ImGui.SameLine();
        Ui.Dim(IndexLabel(count, round: true));
        if (!open) return false;

        int remove = -1, from = -1, to = -1, edited = -1;
        object? editedValue = null;
        var add = false;
        var outer = _element;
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
        if (ImGui.Button(Icons.Add + " Add")) add = true;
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
            if (!ImGui.Selectable(e.Names[i], i == current)) continue;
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
        var edited = Ui.Vector(new Span<float>(&euler, 3), 0.5f);
        Ui.Tooltip("Degrees: pitch (X), yaw (Y), roll (Z)");
        if (!edited)
        {
            _euler[key] = (q, euler);
            return false;
        }
        const float rad = MathF.PI / 180f;
        var result = Quaternion.CreateFromYawPitchRoll(euler.Y * rad, euler.X * rad, euler.Z * rad);
        _euler[key] = (result, euler);
        value = result;
        return true;
    }

    private static Vector3 ToEulerDegrees(Quaternion q)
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
    /// Shows the asset's path. Typing a path and pressing Enter, or dropping a file from the asset browser, loads it with
    /// the handle's asset type. The load's reference goes to the undo command (see <see cref="TakeAssetChanges"/>); the
    /// editor never releases references the game or a scene added.
    /// </summary>
    private unsafe bool DrawAsset(string label, ValueMeta meta, ref object? value, FieldInfo? field = null)
    {
        var ops = meta.Handle!;
        var id = ops.GetId(value!);
        var path = PathOf(id);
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
