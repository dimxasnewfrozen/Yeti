using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// The widgets editor extensions draw with: an immediate-mode facade over the editor's UI library, in Yeti types only.
/// Each call draws one widget at the current position in the current window; the <c>bool</c> widgets return true on
/// the frame the user changed the value or clicked.
/// </summary>
/// <remarks>
/// <para>
/// Labels double as widget ids within a window, so two widgets with the same label conflict: add a hidden suffix
/// (<c>"Speed##a"</c>, the part after <c>##</c> isn't shown) or wrap them in <see cref="PushId(int)"/>/<see cref="PopId"/>.
/// <see cref="BeginWindow(string)"/>, <see cref="TreeNode"/>, <see cref="PushId(int)"/> and
/// <see cref="BeginDisabled"/> must be paired with their end calls.
/// </para>
/// <para>
/// The <c>Draw*</c> methods draw shapes in screen pixels behind the editor's windows, for viewport gizmos (see
/// <see cref="EditorViewport"/> for world-to-screen mapping).
/// </para>
/// <para>Labels are drawn as given, never parsed as format strings. Calls don't allocate apart from the strings you pass.</para>
/// </remarks>
public sealed class EditorGui
{
    private readonly FieldEditor _fields;

    internal EditorGui(AssetServer assets, World world, EntityLabels labels, EditorExtensions extensions)
    {
        _fields = new FieldEditor(assets, world, labels, extensions, this);
    }

    /// <summary>
    /// Draws labelled fields as the inspector does: the label on the left, in the column its rows share. On while the
    /// inspector and the built-in settings panels draw; other panels keep the label on the right, since they lay fields
    /// out with <see cref="SetNextWidth"/> and <see cref="SameLine"/>.
    /// </summary>
    internal bool LeftLabels { get; set; }

    private bool _hasWidth; // SetNextWidth sized the next field
    private (float Y, int Frame, nint Window) _sameLineAt; // the line SameLine last continued: another window's or an older frame's isn't this one

    private static unsafe (float, int, nint) Line() => (ImGui.GetCursorPosY(), ImGui.GetFrameCount(), (nint)ImGui.GetWindowDrawList().NativePtr);

    /// <summary>Begins a field row if this field takes one: then draw the widget as <c>##v</c> and call <see cref="Ui.EndField"/>.</summary>
    private bool Row(string label)
    {
        var sized = _hasWidth;
        _hasWidth = false;
        if (!LeftLabels || sized || label.StartsWith("##", StringComparison.Ordinal) || Line() == _sameLineAt) return false;
        Ui.BeginField(label);
        return true;
    }

    /// <summary>The asset loads the last <see cref="Fields{T}"/> edit took (handed to the undo command by <see cref="EditorContext.SetComponent{T}"/>).</summary>
    internal (int Old, int New)[]? TakeAssetChanges() => _fields.TakeAssetChanges();

    // ---------------------------------------------------------------- windows and layout

    /// <summary>
    /// Begins a window (dockable). Returns false while it is collapsed or hidden: skip its contents then, but always call
    /// <see cref="EndWindow"/>.
    /// </summary>
    public bool BeginWindow(string title) => ImGui.Begin(title);

    /// <summary>
    /// Begins a window with a close button that clears <paramref name="open"/>. Returns false while it is collapsed or
    /// hidden; always call <see cref="EndWindow"/>.
    /// </summary>
    public bool BeginWindow(string title, ref bool open) => ImGui.Begin(title, ref open);

    /// <summary>Ends the window begun by <see cref="BeginWindow(string)"/>.</summary>
    public void EndWindow() => ImGui.End();

    /// <summary>Brings the window titled <paramref name="title"/> to the front (its tab, if docked) and focuses it.</summary>
    public void FocusWindow(string title) => ImGui.SetWindowFocus(title);

    /// <summary>A horizontal line.</summary>
    public void Separator() => ImGui.Separator();

    /// <summary>Puts the next widget on the same line as the previous one.</summary>
    public void SameLine()
    {
        ImGui.SameLine();
        _sameLineAt = Line();
    }

    /// <summary>A little vertical space.</summary>
    public void Spacing() => ImGui.Spacing();

    /// <summary>Indents the following widgets (undo with <see cref="Unindent"/>).</summary>
    public void Indent() => ImGui.Indent();

    /// <summary>Ends an <see cref="Indent"/>.</summary>
    public void Unindent() => ImGui.Unindent();

    /// <summary>
    /// Splits the following widgets into <paramref name="count"/> columns (filled left to right with
    /// <see cref="NextColumn"/>); <c>Columns(1)</c> ends them.
    /// </summary>
    public void Columns(int count, bool border = false) => ImGui.Columns(Math.Max(1, count), null, border);

    /// <summary>Moves to the next column (see <see cref="Columns"/>).</summary>
    public void NextColumn() => ImGui.NextColumn();

    /// <summary>
    /// The width of the next widget, in pixels at 100% (multiplied by <see cref="UiScale"/>); negative values leave
    /// that much room on the right (-1: fill the line).
    /// </summary>
    public void SetNextWidth(float width)
    {
        ImGui.SetNextItemWidth(width * UiScaling.Current);
        _hasWidth = true;
    }

    /// <summary>
    /// The editor's current UI scale: the display's content scale × <see cref="DebugOverlayConfig.UiScale"/> ×
    /// <see cref="EditorConfig.UiScale"/> × the user's zoom. Multiply fixed pixel sizes (gizmo handles, pick radii) by
    /// it so they keep their size on high-DPI displays. Text and widgets already follow it; the <c>Draw*</c> thicknesses
    /// are multiplied by it.
    /// </summary>
    public float UiScale => UiScaling.Current;

    /// <summary>Scopes the ids of the following widgets (pair with <see cref="PopId"/>): use it in loops of same-labelled widgets.</summary>
    public void PushId(int id) => ImGui.PushID(id);

    /// <summary>Scopes the ids of the following widgets by a string (pair with <see cref="PopId"/>).</summary>
    public void PushId(string id) => ImGui.PushID(id);

    /// <summary>Ends a <see cref="PushId(int)"/>.</summary>
    public void PopId() => ImGui.PopID();

    /// <summary>Greys out and disables the following widgets while <paramref name="disabled"/> (pair with <see cref="EndDisabled"/>).</summary>
    public void BeginDisabled(bool disabled = true) => ImGui.BeginDisabled(disabled);

    /// <summary>Ends a <see cref="BeginDisabled"/>.</summary>
    public void EndDisabled() => ImGui.EndDisabled();

    /// <summary>
    /// A collapsible tree node. When it returns true it is open: draw its children, then call <see cref="TreePop"/>.
    /// </summary>
    public bool TreeNode(string label, bool defaultOpen = false) =>
        ImGui.TreeNodeEx(label, defaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);

    /// <summary>Closes an open <see cref="TreeNode"/>.</summary>
    public void TreePop() => ImGui.TreePop();

    /// <summary>A full-width section header; true while expanded. Needs no closing call.</summary>
    public bool CollapsingHeader(string label, bool defaultOpen = true) => Ui.Header(label, defaultOpen);

    // ---------------------------------------------------------------- text

    /// <summary>A line of text.</summary>
    public void Label(string text) => ImGui.TextUnformatted(text);

    /// <summary>A line of greyed-out text, for hints.</summary>
    public void LabelDim(string text) => Ui.Dim(text);

    /// <summary>Text in <paramref name="color"/>.</summary>
    public void LabelColored(Color color, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ToU32(color));
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    /// <summary>Text that wraps at the window's edge.</summary>
    public void LabelWrapped(string text)
    {
        ImGui.PushTextWrapPos(0f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    /// <summary>Shows <paramref name="text"/> as a tooltip while the previous widget is hovered (also when disabled).</summary>
    public void Tooltip(string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) return;
        ImGui.BeginTooltip();
        ImGui.TextUnformatted(text);
        ImGui.EndTooltip();
    }

    /// <summary>Whether the mouse is over the previous widget.</summary>
    public bool IsItemHovered => ImGui.IsItemHovered();

    // ---------------------------------------------------------------- buttons and fields

    /// <summary>A button; true on the frame it is clicked. <paramref name="width"/>: 0 fits the label, -1 fills the line.</summary>
    public bool Button(string label, float width = 0) => ImGui.Button(label, new Vector2(width, 0));

    /// <summary>A button without frame padding, to sit inline with text.</summary>
    public bool SmallButton(string label) => ImGui.SmallButton(label);

    /// <summary>A selectable row; true on the frame it is clicked.</summary>
    public bool Selectable(string label, bool selected = false) => ImGui.Selectable(label, selected);

    /// <summary>A checkbox bound to <paramref name="value"/>; true on the frame it is toggled.</summary>
    public bool Checkbox(string label, ref bool value)
    {
        if (!Row(label)) return Ui.Checkbox(label, ref value);
        var changed = Ui.Checkbox("##v", ref value);
        Ui.EndField();
        return changed;
    }

    /// <summary>
    /// A float, dragged by <paramref name="speed"/> per pixel or typed after a double-click. With
    /// <paramref name="min"/> &lt; <paramref name="max"/> the value is clamped to that range.
    /// </summary>
    public bool FloatField(string label, ref float value, float speed = 0.1f, float min = 0, float max = 0)
    {
        if (!Row(label)) return Ui.Number(label, ref value, speed, min, max);
        var changed = Ui.Number("##v", ref value, speed, min, max);
        Ui.EndField();
        return changed;
    }

    /// <summary>An integer, dragged or typed; clamped like <see cref="FloatField"/>.</summary>
    public bool IntField(string label, ref int value, float speed = 0.2f, int min = 0, int max = 0)
    {
        if (!Row(label)) return Ui.Integer(label, ref value, speed, min, max);
        var changed = Ui.Integer("##v", ref value, speed, min, max);
        Ui.EndField();
        return changed;
    }

    /// <summary>A 2-component vector.</summary>
    public bool VectorField(string label, ref Vector2 value, float speed = 0.1f)
    {
        if (!Row(label)) return ImGui.DragFloat2(label, ref value, speed);
        var changed = Ui.Vector(MemoryMarshal.CreateSpan(ref Unsafe.As<Vector2, float>(ref value), 2), speed);
        Ui.EndField();
        return changed;
    }

    /// <summary>A 3-component vector.</summary>
    public bool VectorField(string label, ref Vector3 value, float speed = 0.1f)
    {
        if (!Row(label)) return ImGui.DragFloat3(label, ref value, speed);
        var changed = Ui.Vector(MemoryMarshal.CreateSpan(ref Unsafe.As<Vector3, float>(ref value), 3), speed);
        Ui.EndField();
        return changed;
    }

    /// <summary>A 4-component vector.</summary>
    public bool VectorField(string label, ref Vector4 value, float speed = 0.1f)
    {
        if (!Row(label)) return ImGui.DragFloat4(label, ref value, speed);
        var changed = Ui.Vector(MemoryMarshal.CreateSpan(ref Unsafe.As<Vector4, float>(ref value), 4), speed);
        Ui.EndField();
        return changed;
    }

    /// <summary>A colour with alpha: a swatch that opens a picker, plus RGBA fields.</summary>
    public bool ColorField(string label, ref Color value)
    {
        var v = new Vector4(value.R, value.G, value.B, value.A) / 255f;
        bool changed;
        if (Row(label))
        {
            changed = Ui.Swatch("##v", ref v);
            Ui.EndField();
        }
        else changed = ImGui.ColorEdit4(label, ref v, ImGuiColorEditFlags.AlphaBar);
        if (!changed) return false;
        v = Vector4.Clamp(v, Vector4.Zero, Vector4.One) * 255f + new Vector4(0.5f);
        value = new Color((byte)v.X, (byte)v.Y, (byte)v.Z, (byte)v.W);
        return true;
    }

    /// <summary>A single-line text box; <paramref name="maxLength"/> is in UTF-8 bytes.</summary>
    public bool TextField(string label, ref string value, int maxLength = 256)
    {
        value ??= "";
        if (!Row(label)) return ImGui.InputText(label, ref value, (uint)Math.Max(1, maxLength));
        var changed = ImGui.InputText("##v", ref value, (uint)Math.Max(1, maxLength));
        Ui.EndField();
        return changed;
    }

    /// <summary>A path to one of the project's files, relative to the asset root: typed, dropped from Assets, or chosen from the list behind its button.</summary>
    internal bool FileField(string label, ref string path, params string[] endings)
    {
        path ??= "";
        var row = Row(label);
        if (!row)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(label);
            ImGui.SameLine();
        }
        ImGui.PushID(label);
        var changed = _fields.DrawPath("##v", ref path, endings);
        ImGui.PopID();
        if (row) Ui.EndField();
        return changed;
    }

    /// <summary>A button that opens the list of the project's files with these endings, and takes one dropped on it. Returns the file, once it is chosen.</summary>
    internal string? FileButton(string label, params string[] endings)
    {
        var picked = _fields.PickFile(ImGui.GetID(label), label, endings, "");
        return picked ?? FieldEditor.AcceptFile(endings);
    }

    /// <summary>A drop-down of <paramref name="items"/>; <paramref name="index"/> is the selected one (-1: none).</summary>
    public bool Combo(string label, ref int index, string[] items)
    {
        if (!Row(label)) return ComboBox(label, ref index, items);
        var changed = ComboBox("##v", ref index, items);
        Ui.EndField();
        return changed;
    }

    private static bool ComboBox(string label, ref int index, string[] items)
    {
        if (!ImGui.BeginCombo(label, (uint)index < (uint)items.Length ? items[index] : "")) return false;
        var changed = false;
        for (var i = 0; i < items.Length; i++)
        {
            ImGui.PushID(i);
            if (ImGui.Selectable(items[i], i == index))
            {
                index = i;
                changed = true;
            }
            ImGui.PopID();
        }
        ImGui.EndCombo();
        return changed;
    }

    /// <summary>A drop-down of an enum's named values.</summary>
    public bool EnumField<T>(string label, ref T value) where T : struct, Enum
    {
        var values = EnumCache<T>.Values;
        var index = Array.IndexOf(values, value);
        if (!Combo(label, ref index, EnumCache<T>.Names)) return false;
        value = values[index];
        return true;
    }

    /// <summary>An enum's values and names, looked up once.</summary>
    private static class EnumCache<T> where T : struct, Enum
    {
        public static readonly T[] Values = Enum.GetValues<T>();
        public static readonly string[] Names = Array.ConvertAll(Values, v => v.ToString());
    }

    /// <summary>
    /// Every field of <paramref name="value"/> that scenes can save, with the inspector's widgets (Euler-degree rotations,
    /// colours, asset paths, entity references, nullable toggles, nested structs, and the field drawers registered with
    /// <see cref="EditorExtensions.AddFieldDrawer{T}"/>). Returns true when a field changed; commit it with
    /// <see cref="EditorContext.SetComponent{T}"/> for undo. <paramref name="id"/> keeps per-value widget state apart,
    /// e.g. the entity id. A type with a field scenes can't store shows why instead.
    /// </summary>
    public bool Fields<T>(ref T value, int id = 0) where T : struct => FieldsWhere(ref value, id, null);

    /// <summary><see cref="Fields{T}"/> without the fields <paramref name="only"/> refuses.</summary>
    internal bool FieldsWhere<T>(ref T value, int id, Func<FieldMeta, bool>? only) where T : struct
    {
        var meta = StructCache<T>.Meta;
        if (meta == null)
        {
            LabelDim(StructCache<T>.Error ?? "");
            return false;
        }
        // One box per nesting level, so a field drawer that calls Fields<T> for the same T (a nested value) doesn't
        // overwrite the outer call's box. Boxes are made once per level and reused: no per-frame allocation.
        var level = StructCache<T>.Depth++;
        try
        {
            var boxes = StructCache<T>.Boxes;
            if (level == boxes.Length)
            {
                Array.Resize(ref StructCache<T>.Boxes, boxes.Length * 2);
                boxes = StructCache<T>.Boxes;
                for (var i = level; i < boxes.Length; i++) boxes[i] = default(T);
            }
            var box = boxes[level];
            Unsafe.Unbox<T>(box) = value;
            if (!_fields.DrawStruct(meta, box, id, only: only)) return false;
            value = Unsafe.Unbox<T>(box);
            return true;
        }
        finally
        {
            StructCache<T>.Depth--;
        }
    }

    /// <summary>The form of a settings object, which is edited in place, with a titled group per settings object inside it. True when a value changed.</summary>
    internal bool SettingsFields(SettingsSchema schema, object settings)
    {
        ImGui.PushID(schema.Type.FullName);
        var changed = schema.Meta.Fields.Length > 0 && _fields.DrawStruct(schema.Meta, settings, 0);
        foreach (var child in schema.Children)
        {
            if (child.Field.GetValue(settings) is not { } inner || !ImGui.TreeNodeEx(FieldNames.Readable(child.Name))) continue;
            changed |= SettingsFields(child.Schema, inner);
            ImGui.TreePop();
        }
        ImGui.PopID();
        return changed;
    }

    /// <summary>The last asset path that failed to load in <see cref="Fields{T}"/> or <see cref="AssetField{T}"/>, or null.</summary>
    public string? FieldError => _fields.Error;

    /// <summary>
    /// An asset handle field, as the inspector draws one: the asset's path, a text box (type a path under the asset root
    /// and press Enter) and a drop target for files dragged from the Assets panel. Returns true when it now holds another
    /// asset; the load's reference is handed to the next <see cref="EditorContext.SetComponent{T}"/> (or to the inspector
    /// when used inside a field drawer), so undo keeps the asset alive.
    /// </summary>
    /// <typeparam name="T">The handle type, such as <see cref="Graphics.Texture"/>.</typeparam>
    public bool AssetField<T>(string label, ref T handle) where T : struct, IAssetHandle<T>
    {
        if (HandleCache<T>.Meta is not { } meta)
        {
            LabelDim(label + ": " + HandleCache<T>.Error);
            return false;
        }
        var box = HandleCache<T>.Box; // reused: no allocation per frame
        Unsafe.Unbox<T>(box) = handle;
        var value = box;
        var row = Row(label);
        var edited = _fields.DrawAssetHandle(row ? "##v" : label, meta, ref value);
        if (row) Ui.EndField();
        if (!edited || value is not T changed) return false;
        handle = changed;
        return true;
    }

    /// <summary>An asset handle type's schema, looked up once (<c>Error</c>: why it has none).</summary>
    private static class HandleCache<T> where T : struct, IAssetHandle<T>
    {
        public static readonly object Box = default(T);
        public static readonly ValueMeta? Meta;
        public static readonly string? Error;

        static HandleCache()
        {
            try { Meta = SceneSchema.GetValueMeta(typeof(T), typeof(T).Name); }
            catch (NotSupportedException e) { Error = e.Message; }
        }
    }

    /// <summary>A struct type's schema and the boxes it is edited in, reused so drawing it doesn't allocate.</summary>
    private static class StructCache<T> where T : struct
    {
        public static object[] Boxes = [default(T)]; // by nesting depth (main thread only)
        public static int Depth;
        public static readonly StructMeta? Meta;
        public static readonly string? Error;

        static StructCache()
        {
            try { Meta = SceneSchema.GetStruct(typeof(T)); }
            catch (NotSupportedException e) { Error = e.Message; }
        }
    }

    // ---------------------------------------------------------------- viewport drawing

    /// <summary>A line in screen pixels, behind the editor's windows. <paramref name="thickness"/> is at 100% (× <see cref="UiScale"/>).</summary>
    public void DrawLine(Vector2 from, Vector2 to, Color color, float thickness = 1f) =>
        ImGui.GetBackgroundDrawList().AddLine(from, to, ToU32(color), thickness * UiScaling.Current);

    /// <summary>A rectangle outline in screen pixels; <paramref name="thickness"/> × <see cref="UiScale"/>.</summary>
    public void DrawRect(Vector2 min, Vector2 max, Color color, float thickness = 1f) =>
        ImGui.GetBackgroundDrawList().AddRect(min, max, ToU32(color), 0f, ImDrawFlags.None, thickness * UiScaling.Current);

    /// <summary>A filled rectangle in screen pixels.</summary>
    public void DrawRectFilled(Vector2 min, Vector2 max, Color color) =>
        ImGui.GetBackgroundDrawList().AddRectFilled(min, max, ToU32(color));

    /// <summary>A circle outline in screen pixels; <paramref name="thickness"/> × <see cref="UiScale"/>.</summary>
    public void DrawCircle(Vector2 center, float radius, Color color, float thickness = 1f) =>
        ImGui.GetBackgroundDrawList().AddCircle(center, radius, ToU32(color), 0, thickness * UiScaling.Current);

    /// <summary>A filled circle in screen pixels.</summary>
    public void DrawCircleFilled(Vector2 center, float radius, Color color) =>
        ImGui.GetBackgroundDrawList().AddCircleFilled(center, radius, ToU32(color));

    /// <summary>Text at a screen position (its top-left corner).</summary>
    public void DrawText(Vector2 at, Color color, string text) =>
        ImGui.GetBackgroundDrawList().AddText(at, ToU32(color), text);

    /// <summary>The mouse position in screen pixels.</summary>
    public Vector2 MousePosition => ImGui.GetIO().MousePos;

    /// <summary>Whether a text box has keyboard focus (so single-key shortcuts should be ignored).</summary>
    public bool WantsTextInput => ImGui.GetIO().WantTextInput;

    // ---------------------------------------------------------------- child regions, popups, progress

    /// <summary>
    /// Begins a scrolling region inside the current window (pair with <see cref="EndChild"/>, always). Sizes are pixels
    /// at 100% (× <see cref="UiScale"/>): 0 fills the remaining space on that axis, a negative value leaves that much room.
    /// Returns false while it is clipped away: skip its contents then.
    /// </summary>
    public bool BeginChild(string id, Vector2 size, bool border = false) =>
        ImGui.BeginChild(id, size * UiScaling.Current, border ? ImGuiChildFlags.Borders : ImGuiChildFlags.None);

    /// <summary>Ends a <see cref="BeginChild"/>.</summary>
    public void EndChild() => ImGui.EndChild();

    /// <summary>Opens the popup <paramref name="id"/> (drawn by <see cref="BeginPopup"/> in the same window, this frame or later).</summary>
    public void OpenPopup(string id) => ImGui.OpenPopup(id);

    /// <summary>Begins the popup <paramref name="id"/> while it is open; when it returns true, draw it and call <see cref="EndPopup"/>.</summary>
    public bool BeginPopup(string id) => ImGui.BeginPopup(id);

    /// <summary>Ends a <see cref="BeginPopup"/> that returned true.</summary>
    public void EndPopup() => ImGui.EndPopup();

    /// <summary>Closes the popup being drawn.</summary>
    public void CloseCurrentPopup() => ImGui.CloseCurrentPopup();

    /// <summary>A menu (or popup) item; true on the frame it is clicked.</summary>
    public bool MenuItem(string label, bool enabled = true, bool selected = false) => ImGui.MenuItem(label, "", selected, enabled);

    /// <summary>A submenu inside a popup or menu; when it returns true, draw its items and call <see cref="EndMenu"/>.</summary>
    public bool BeginMenu(string label, bool enabled = true) => ImGui.BeginMenu(label, enabled);

    /// <summary>Ends a <see cref="BeginMenu"/> that returned true.</summary>
    public void EndMenu() => ImGui.EndMenu();

    /// <summary>A progress bar for <paramref name="fraction"/> (0..1) with optional text on it; width as <see cref="SetNextWidth"/> (-1 fills).</summary>
    public void ProgressBar(float fraction, string? overlay = null, float width = -1f) =>
        ImGui.ProgressBar(Math.Clamp(float.IsFinite(fraction) ? fraction : 0f, 0f, 1f),
            new Vector2(width < 0 ? width : width * UiScaling.Current, 0), overlay ?? "");

    /// <summary>A float slider from <paramref name="min"/> to <paramref name="max"/>; Ctrl+click types a value.</summary>
    public bool SliderField(string label, ref float value, float min, float max)
    {
        if (!Row(label)) return Ui.Slider(label, ref value, min, max);
        var changed = Ui.Slider("##v", ref value, min, max);
        Ui.EndField();
        return changed;
    }

    /// <summary>Whether the current window (or one of its child regions) has keyboard focus.</summary>
    public bool IsWindowFocused => ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);

    /// <summary>
    /// Whether the previous widget (a text box) lost focus this frame after its value changed: commit a rename then,
    /// rather than on every keystroke.
    /// </summary>
    public bool IsItemDeactivatedAfterEdit => ImGui.IsItemDeactivatedAfterEdit();

    /// <summary>Whether the previous widget is being held (a drag handle while it is dragged).</summary>
    public bool IsItemActive => ImGui.IsItemActive();

    /// <summary>Whether the previous widget was clicked with <paramref name="button"/> this frame.</summary>
    public bool IsItemClicked(EditorMouseButton button = EditorMouseButton.Left) => ImGui.IsItemClicked((ImGuiMouseButton)button);

    /// <summary>Whether <paramref name="button"/> went down this frame (anywhere; combine with <see cref="CanvasHovered"/>).</summary>
    public bool IsMouseClicked(EditorMouseButton button = EditorMouseButton.Left) => ImGui.IsMouseClicked((ImGuiMouseButton)button);

    /// <summary>Whether <paramref name="button"/> was double-clicked this frame.</summary>
    public bool IsMouseDoubleClicked(EditorMouseButton button = EditorMouseButton.Left) => ImGui.IsMouseDoubleClicked((ImGuiMouseButton)button);

    /// <summary>Whether <paramref name="button"/> is held.</summary>
    public bool IsMouseDown(EditorMouseButton button = EditorMouseButton.Left) => ImGui.IsMouseDown((ImGuiMouseButton)button);

    /// <summary>The mouse wheel's movement this frame (positive: away from the user).</summary>
    public float MouseWheel => ImGui.GetIO().MouseWheel;

    /// <summary>How far the mouse moved since the last frame, in screen pixels.</summary>
    public Vector2 MouseDelta => ImGui.GetIO().MouseDelta;

    /// <summary>Whether any widget is hovered (so a click on empty space can be told apart).</summary>
    public bool IsAnyItemHovered => ImGui.IsAnyItemHovered();

    /// <summary>The size of <paramref name="text"/> in pixels with the current font.</summary>
    public Vector2 TextSize(string text) => ImGui.CalcTextSize(text);

    // ---------------------------------------------------------------- canvases (node editors, plots)

    private Vector2 _canvasOrigin, _canvasSize;

    /// <summary>
    /// Begins a canvas: a child region of <paramref name="size"/> (as <see cref="BeginChild"/>: pixels at 100%, 0 fills,
    /// negative leaves room) filled with <paramref name="background"/>, for node graphs and plots drawn with the
    /// <c>Canvas*</c> methods in canvas pixels (0,0 is its top-left corner) and made interactive with
    /// <see cref="CanvasHandle"/>. Always pair with <see cref="EndCanvas"/>. Canvases don't nest.
    /// </summary>
    public void BeginCanvas(string id, Vector2 size, Color background)
    {
        ImGui.BeginChild(id, size * UiScaling.Current, ImGuiChildFlags.Borders,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoMove);
        _canvasOrigin = ImGui.GetCursorScreenPos();
        _canvasSize = Vector2.Max(ImGui.GetContentRegionAvail(), Vector2.One);
        ImGui.GetWindowDrawList().AddRectFilled(_canvasOrigin, _canvasOrigin + _canvasSize, ToU32(background));
    }

    /// <summary>Ends a <see cref="BeginCanvas"/>.</summary>
    public void EndCanvas() => ImGui.EndChild();

    /// <summary>The current canvas' size in pixels.</summary>
    public Vector2 CanvasSize => _canvasSize;

    /// <summary>The current canvas' top-left corner in screen pixels.</summary>
    public Vector2 CanvasOrigin => _canvasOrigin;

    /// <summary>The mouse in the current canvas' pixels.</summary>
    public Vector2 CanvasMouse => ImGui.GetIO().MousePos - _canvasOrigin;

    /// <summary>Whether the mouse is over the current canvas (not over another window or an open popup).</summary>
    public bool CanvasHovered
    {
        get
        {
            if (!ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem)) return false;
            var m = CanvasMouse;
            return m.X >= 0 && m.Y >= 0 && m.X < _canvasSize.X && m.Y < _canvasSize.Y;
        }
    }

    /// <summary>
    /// An invisible button over a canvas rectangle (canvas pixels): a node to click, drag or right-click. True on the
    /// frame it is clicked; use <see cref="IsItemActive"/> and <see cref="MouseDelta"/> to drag it, and
    /// <see cref="IsItemClicked"/> for other buttons. <paramref name="id"/> must be unique in the canvas (see <see cref="PushId(int)"/>).
    /// </summary>
    public bool CanvasHandle(string id, Vector2 min, Vector2 max)
    {
        ImGui.SetCursorScreenPos(_canvasOrigin + min);
        return ImGui.InvisibleButton(id, Vector2.Max(max - min, Vector2.One),
            ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
    }

    /// <summary>A line in canvas pixels; <paramref name="thickness"/> × <see cref="UiScale"/>.</summary>
    public void CanvasLine(Vector2 from, Vector2 to, Color color, float thickness = 1f) =>
        ImGui.GetWindowDrawList().AddLine(_canvasOrigin + from, _canvasOrigin + to, ToU32(color), thickness * UiScaling.Current);

    /// <summary>A rectangle outline in canvas pixels, with rounded corners of <paramref name="rounding"/> pixels.</summary>
    public void CanvasRect(Vector2 min, Vector2 max, Color color, float thickness = 1f, float rounding = 0f) =>
        ImGui.GetWindowDrawList().AddRect(_canvasOrigin + min, _canvasOrigin + max, ToU32(color), rounding, ImDrawFlags.None, thickness * UiScaling.Current);

    /// <summary>A filled rectangle in canvas pixels, with rounded corners of <paramref name="rounding"/> pixels.</summary>
    public void CanvasRectFilled(Vector2 min, Vector2 max, Color color, float rounding = 0f) =>
        ImGui.GetWindowDrawList().AddRectFilled(_canvasOrigin + min, _canvasOrigin + max, ToU32(color), rounding);

    /// <summary>A circle outline in canvas pixels.</summary>
    public void CanvasCircle(Vector2 center, float radius, Color color, float thickness = 1f) =>
        ImGui.GetWindowDrawList().AddCircle(_canvasOrigin + center, radius, ToU32(color), 0, thickness * UiScaling.Current);

    /// <summary>A filled circle in canvas pixels.</summary>
    public void CanvasCircleFilled(Vector2 center, float radius, Color color) =>
        ImGui.GetWindowDrawList().AddCircleFilled(_canvasOrigin + center, radius, ToU32(color));

    /// <summary>A filled triangle in canvas pixels (an arrowhead).</summary>
    public void CanvasTriangleFilled(Vector2 a, Vector2 b, Vector2 c, Color color) =>
        ImGui.GetWindowDrawList().AddTriangleFilled(_canvasOrigin + a, _canvasOrigin + b, _canvasOrigin + c, ToU32(color));

    /// <summary>Text in canvas pixels (its top-left corner).</summary>
    public void CanvasText(Vector2 at, Color color, string text) =>
        ImGui.GetWindowDrawList().AddText(_canvasOrigin + at, ToU32(color), text);

    /// <summary>A colour in the UI library's packed form (ABGR bytes).</summary>
    internal static uint ToU32(Color c) => ((uint)c.A << 24) | ((uint)c.B << 16) | ((uint)c.G << 8) | c.R;
}

/// <summary>A mouse button, for <see cref="EditorGui"/>'s mouse queries.</summary>
public enum EditorMouseButton
{
    /// <summary>The left (primary) button.</summary>
    Left,

    /// <summary>The right (secondary) button.</summary>
    Right,

    /// <summary>The middle button (the wheel).</summary>
    Middle,
}
