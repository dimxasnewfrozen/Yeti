using System.Reflection;
using ImGuiNET;
using Yeti.Graphics;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>Material fields: the material file at the top, and with one, a switch per value for the object's own.</summary>
internal sealed partial class FieldEditor
{
    private static readonly StructMeta MaterialMeta = SceneSchema.GetStruct(typeof(Material));
    private string _saveAs = "";
    private string? _saveError;

    /// <summary>
    /// A <see cref="Material"/>. Without a file: its values. With one: the file's values greyed out, each with a checkbox that
    /// gives this object a value of its own.
    /// </summary>
    private bool DrawMaterial(string label, ref object? value)
    {
        var open = ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen);
        if (!_inElement && _path.Count > 0) Ui.LabelItem(FieldHints.For(_path[^1]));
        if (!open) return false;
        var menu = Ui.TakeLabelMenu();
        var mixed = _mixed;
        var box = value!; // a boxed copy
        var before = (Material)box;
        var changed = DrawMaterialFile(box, before, mixed);
        if (!before.Shared.IsValid || (changed && !((Material)box).Shared.IsValid))
        {
            for (var i = 0; i < MaterialMeta.Fields.Length; i++)
            {
                var field = MaterialMeta.Fields[i];
                if (Graphics.Materials.FieldOf(field.Name) == MaterialFields.None) continue;
                if (!DrawMember(field, box, mixed?[i], out _, out var inner)) continue;
                field.Field.SetValue(box, inner);
                changed = true;
            }
        }
        else changed |= DrawOwnValues(box, mixed);
        if (menu) Ui.KeepLabelMenu();
        ImGui.TreePop();
        if (changed) value = box;
        return changed;
    }

    private static readonly FieldInfo SharedField = typeof(Material).GetField(nameof(Material.Shared))!;
    private static readonly int SharedIndex = Array.FindIndex(MaterialMeta.Fields, static f => f.Name == nameof(Material.Shared));

    /// <summary>The row with the file, and under it what can be done with it.</summary>
    private bool DrawMaterialFile(object box, Material before, MixedNode? mixed)
    {
        var changed = false;
        var tools = extensions.MaterialTools;
        if (DrawMember(MaterialMeta.Fields[SharedIndex], box, mixed?[SharedIndex], out _, out var picked))
        {
            var shared = (SharedMaterial)picked!;
            // Taking the file away keeps the look; picking one takes all of it.
            var now = shared.IsValid || tools == null ? before : tools.Materials.Resolve(before);
            now.Shared = shared;
            now.Overrides = MaterialFields.None;
            CopyInto(box, now);
            changed = true;
        }
        if (tools == null) return changed;
        ImGui.PushID("material-file");
        if (((Material)box).Shared is { IsValid: true } file)
        {
            if (ImGui.SmallButton("Edit File") && assets.GetPath(file.Id) is { } key) tools.Edit(key);
            Ui.Tooltip("Shows the file in the inspector. Changes there reach everything that uses it.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Make Unique")) // the same look, in the object
            {
                var own = tools.Materials.Resolve((Material)box);
                _assetChanges.Add((file.Id, 0));
                (own.Shared, own.Overrides) = (default, MaterialFields.None);
                CopyInto(box, own);
                changed = true;
            }
            Ui.Tooltip("Copies the file's values into this object, which then no longer follows it.");
        }
        else
        {
            if (ImGui.SmallButton("Save as File..."))
            {
                _saveAs = tools.Suggest(_entityId);
                _saveError = null;
                ImGui.OpenPopup("save-material");
            }
            Ui.Tooltip("Writes these values to a material file that other objects can use too, and uses it here.");
        }
        if (ImGui.BeginPopup("save-material"))
        {
            Ui.Dim("New material file");
            ImGui.SetNextItemWidth(UiScaling.Px(300));
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            var enter = ImGui.InputText("##path", ref _saveAs, 260, ImGuiInputTextFlags.EnterReturnsTrue);
            if (_saveError != null) Ui.Error(_saveError);
            if (ImGui.Button("Save") || enter)
            {
                if (tools.Create(_saveAs, (Material)box, out var handle, out _saveError))
                {
                    _assetChanges.Add((0, handle.Id)); // the undo command keeps the file's reference
                    CopyInto(box, new Material(handle));
                    changed = true;
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }
        ImGui.PopID();
        return changed;
    }

    private static void CopyInto(object box, in Material value) => System.Runtime.CompilerServices.Unsafe.Unbox<Material>(box) = value;

    /// <summary>Every value with a checkbox: on, the object's own; off, the file's.</summary>
    private bool DrawOwnValues(object box, MixedNode? mixed)
    {
        var changed = false;
        var material = (Material)box;
        object file = extensions.MaterialTools?.Materials.Resolve(new Material(material.Shared)) ?? material;
        for (var i = 0; i < MaterialMeta.Fields.Length; i++)
        {
            var field = MaterialMeta.Fields[i];
            var flag = Graphics.Materials.FieldOf(field.Name);
            if (flag == MaterialFields.None) continue;
            var own = (material.Overrides & flag) != 0;
            var name = FieldNames.Readable(field.Name);
            var hints = FieldHints.For(field.Field);
            ImGui.PushID(field.Name);
            var row = IsRow(field.Value);
            if (row) Ui.Label(name, hints);
            var toggled = Ui.Checkbox("##own", ref own);
            ImGui.PopID();
            Ui.Tooltip(own ? "This object's own value. Untick to follow the material file." : "From the material file. Tick to give this object its own.");
            if (toggled)
            {
                material = (Material)box;
                material.Overrides ^= flag;
                CopyInto(box, material);
                if (own) field.Field.SetValue(box, field.Field.GetValue(file)); // starts from what it showed
                material = (Material)box;
                changed = true;
            }
            ImGui.SameLine();
            if (own)
            {
                if (row) Ui.Labelled();
                if (!DrawMember(field, box, mixed?[i], out _, out var inner)) continue;
                field.Field.SetValue(box, inner);
                changed = true;
                continue;
            }
            if (!row)
            {
                ImGui.AlignTextToFramePadding();
                Ui.Dim(name);
                Ui.LabelItem(hints);
                continue;
            }
            Ui.Labelled();
            var shown = field.Field.GetValue(file);
            ImGui.BeginDisabled();
            DrawValue(name, field.Value, field.Field, ref shown);
            ImGui.EndDisabled();
        }
        return changed;
    }
}
