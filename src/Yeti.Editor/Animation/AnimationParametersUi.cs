using Yeti.Animation;

namespace Yeti.Editor;

/// <summary>
/// <see cref="AnimationParameters"/> as a compact list: one row per used slot with a widget for its type (a trigger gets
/// a Set button and its count), a remove button, and a row to add one. The inspector's drawer for the component and the
/// animation graph editor's Parameters section.
/// </summary>
internal sealed class AnimationParametersUi
{
    private static readonly string[] TypeNames = ["Float", "Int", "Bool", "Trigger"];
    private string _newName = "";
    private int _newType;

    /// <summary>Registers the inspector drawer (built in; a game replaces it by registering its own).</summary>
    public static void Register(EditorExtensions extensions)
    {
        var ui = new AnimationParametersUi();
        extensions.AddInspector((EditorContext ctx, Entity _, ref AnimationParameters p) => ui.Draw(ctx.Gui, ref p));
    }

    /// <summary>Draws the list; true when <paramref name="p"/> changed.</summary>
    public bool Draw(EditorGui gui, ref AnimationParameters p)
    {
        var changed = false;
        var count = p.Count;
        if (count == 0) gui.LabelDim("No parameters. Gameplay sets them with SetFloat/SetBool/SetTrigger; add one below to try a graph.");
        for (var i = 0; i < AnimationParameters.Capacity; i++)
        {
            ref var slot = ref p[i];
            if (slot.Type == AnimationParameterType.None) continue;
            gui.PushId(i);
            gui.SetNextWidth(110);
            gui.Label(slot.Name ?? "");
            gui.SameLine();
            switch (slot.Type)
            {
                case AnimationParameterType.Float:
                    gui.SetNextWidth(90);
                    changed |= gui.FloatField("##v", ref slot.Float, 0.05f);
                    break;
                case AnimationParameterType.Int:
                    gui.SetNextWidth(90);
                    changed |= gui.IntField("##v", ref slot.Int);
                    break;
                case AnimationParameterType.Bool:
                    var on = slot.Int != 0;
                    if (gui.Checkbox("##v", ref on))
                    {
                        slot.Int = on ? 1 : 0;
                        changed = true;
                    }
                    break;
                case AnimationParameterType.Trigger:
                    if (gui.SmallButton("Set"))
                    {
                        p.SetTrigger(slot.Name!);
                        changed = true;
                    }
                    gui.Tooltip("Fire the trigger once: each graph takes one transition for it.");
                    gui.SameLine();
                    gui.LabelDim(TriggerCount(slot.Int));
                    break;
            }
            gui.SameLine();
            if (gui.SmallButton("x"))
            {
                p.Remove(slot.Name!);
                changed = true;
            }
            gui.Tooltip("Remove the parameter.");
            gui.PopId();
        }
        if (count >= AnimationParameters.Capacity)
        {
            gui.LabelDim($"All {AnimationParameters.Capacity} slots used.");
            return changed;
        }
        gui.SetNextWidth(110);
        gui.TextField("##new", ref _newName, 64);
        gui.SameLine();
        gui.SetNextWidth(80);
        gui.Combo("##type", ref _newType, TypeNames);
        gui.SameLine();
        gui.BeginDisabled(string.IsNullOrWhiteSpace(_newName) || p.Contains(_newName.Trim()));
        if (gui.SmallButton("Add"))
        {
            var name = _newName.Trim();
            switch (_newType)
            {
                case 1: p.SetInt(name, 0); break;
                case 2: p.SetBool(name, false); break;
                case 3: p.SetTrigger(name); p.ResetTrigger(name); break; // a trigger that isn't pending
                default: p.SetFloat(name, 0f); break;
            }
            _newName = "";
            changed = true;
        }
        gui.EndDisabled();
        return changed;
    }

    // Trigger counts as text without allocating for the common small counts.
    private static readonly string[] Counts = Enumerable.Range(0, 64).Select(n => $"x{n}").ToArray();

    private static string TriggerCount(int n) => (uint)n < (uint)Counts.Length ? Counts[n] : "x" + n;
}
