using System.Numerics;
using ImGuiNET;
using Yeti.UI;

namespace Yeti.Editor;

/// <summary>
/// The inspector's <see cref="UiRect"/> anchor presets, Unity style: a 4x4 grid of top/middle/bottom/stretch rows by
/// left/centre/right/stretch columns. A preset sets the anchors and keeps the element where it is on screen; holding Alt
/// also moves it there (pivot on the anchor, flush with the edge; zero margins on stretched axes). One undo step each.
/// </summary>
internal static class AnchorPresets
{
    private const string Popup = "anchor-presets";

    // Per axis: 0, 0.5, 1 are point anchors; -1 stretches (0..1).
    private static readonly float[] Columns = [0f, 0.5f, 1f, -1f];
    private static readonly float[] Rows = [0f, 0.5f, 1f, -1f];
    private static readonly string[] ColumnNames = ["left", "center", "right", "stretch"];
    private static readonly string[] RowNames = ["top", "middle", "bottom", "stretch"];

    /// <summary>The "Anchor presets" button and popup for <paramref name="entity"/>'s <see cref="UiRect"/>.</summary>
    public static void Draw(Entity entity, UndoStack undo)
    {
        if (ImGui.Button("Anchor presets...")) ImGui.OpenPopup(Popup);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Set the anchors (keeps the element in place). Hold Alt to also set the position and pivot.");
        if (!ImGui.BeginPopup(Popup)) return;
        var alt = ImGui.GetIO().KeyAlt;
        Ui.Dim(alt ? "Alt: anchors, position and pivot" : "Anchors (hold Alt to also set the position)");
        var r = entity.Get<UiRect>();
        for (var row = 0; row < 4; row++)
        {
            for (var col = 0; col < 4; col++)
            {
                if (col > 0) ImGui.SameLine();
                ImGui.PushID(row * 4 + col);
                var current = Matches(r, Columns[col], Rows[row]);
                if (Cell(Columns[col], Rows[row], current, alt))
                {
                    var after = Apply(entity, r, Columns[col], Rows[row], alt);
                    undo.Execute(new SetComponentCommand(entity, ComponentInfo.For(typeof(UiRect))!, r, after, null));
                    ImGui.CloseCurrentPopup();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{RowNames[row]} {ColumnNames[col]}");
                ImGui.PopID();
            }
        }
        ImGui.EndPopup();
    }

    private static bool Matches(in UiRect r, float x, float y) =>
        AxisMatches(r.AnchorMin.X, r.AnchorMax.X, x) && AxisMatches(r.AnchorMin.Y, r.AnchorMax.Y, y);

    private static bool AxisMatches(float min, float max, float preset) =>
        preset < 0 ? min == 0 && max == 1 : min == preset && max == preset;

    /// <summary>A cell: the parent's square with the anchored element drawn in it (stretch fills the axis).</summary>
    private static bool Cell(float x, float y, bool current, bool alt)
    {
        var k = UiScaling.Current; // sizes at 100%, scaled with the editor UI
        var size = 40f * k;
        var clicked = ImGui.InvisibleButton("cell", new Vector2(size));
        var lo = ImGui.GetItemRectMin();
        var dl = ImGui.GetWindowDrawList();
        var bg = ImGui.IsItemHovered() ? ImGuiCol.ButtonHovered : current ? ImGuiCol.ButtonActive : ImGuiCol.Button;
        dl.AddRectFilled(lo, lo + new Vector2(size), ImGui.GetColorU32(bg), 3f * k);
        var inner = lo + new Vector2(8 * k);
        var box = size - 16f * k;
        var t = 4f * k; // how far the anchor lines reach past the box
        dl.AddRect(inner, inner + new Vector2(box), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.45f)));
        // The element: a small square at the anchor point, or a bar along a stretched axis.
        var (x0, x1) = Span(x, box, k);
        var (y0, y1) = Span(y, box, k);
        var col = alt ? new Vector4(0.35f, 0.75f, 1f, 1f) : new Vector4(1f, 1f, 1f, 0.9f);
        dl.AddRectFilled(inner + new Vector2(x0, y0), inner + new Vector2(x1, y1), ImGui.GetColorU32(col));
        // The anchor itself in red.
        var red = ImGui.GetColorU32(new Vector4(0.95f, 0.3f, 0.3f, 1f));
        if (x >= 0) dl.AddLine(inner + new Vector2(x * box, -t), inner + new Vector2(x * box, box + t), red, k);
        else { dl.AddLine(inner + new Vector2(0, -t), inner + new Vector2(0, box + t), red, k); dl.AddLine(inner + new Vector2(box, -t), inner + new Vector2(box, box + t), red, k); }
        if (y >= 0) dl.AddLine(inner + new Vector2(-t, y * box), inner + new Vector2(box + t, y * box), red, k);
        else { dl.AddLine(inner + new Vector2(-t, 0), inner + new Vector2(box + t, 0), red, k); dl.AddLine(inner + new Vector2(-t, box), inner + new Vector2(box + t, box), red, k); }
        return clicked;

        static (float, float) Span(float a, float box, float k)
        {
            var s = 8f * k;
            if (a < 0) return (2 * k, box - 2 * k);
            var c = Math.Clamp(a * box, s * 0.5f, box - s * 0.5f);
            return (c - s * 0.5f, c + s * 0.5f);
        }
    }

    /// <summary>
    /// <paramref name="r"/> with the preset's anchors. Without <paramref name="setPosition"/> the offsets are recomputed so
    /// the element keeps its laid-out rect; with it, a point axis puts the pivot on the anchor (flush with that edge) and a
    /// stretched axis gets zero margins.
    /// </summary>
    internal static UiRect Apply(Entity entity, UiRect r, float x, float y, bool setPosition)
    {
        var size = r.OffsetMax - r.OffsetMin; // the fixed size along point axes
        var laidOut = entity.TryGet<UiComputedRect>(out var c) && c.Scale > 0;
        var hasParent = UiLayoutTool.ParentRect(entity, out var parentPx);
        if (laidOut) size = c.Rect.Size / c.Scale;
        var newMin = new Vector2(x < 0 ? 0 : x, y < 0 ? 0 : y);
        var newMax = new Vector2(x < 0 ? 1 : x, y < 0 ? 1 : y);

        if (setPosition)
        {
            var result = r;
            result.AnchorMin = newMin;
            result.AnchorMax = newMax;
            SetAxis(0, x);
            SetAxis(1, y);
            return result;

            void SetAxis(int axis, float a)
            {
                var omin = result.OffsetMin;
                var omax = result.OffsetMax;
                var pivot = result.Pivot;
                if (a < 0)
                {
                    Set(ref omin, axis, 0);
                    Set(ref omax, axis, 0);
                }
                else
                {
                    var s = Get(size, axis);
                    Set(ref pivot, axis, a);
                    Set(ref omin, axis, -a * s);
                    Set(ref omax, axis, (1 - a) * s);
                }
                result.OffsetMin = omin;
                result.OffsetMax = omax;
                result.Pivot = pivot;
            }
        }

        var kept = r;
        kept.AnchorMin = newMin;
        kept.AnchorMax = newMax;
        if (!laidOut || !hasParent) return kept; // not laid out: anchors only
        // Keep the rect: offsets = element corners - new anchor points (all in canvas units).
        var scale = c.Scale;
        var parentPos = parentPx.Position / scale;
        var parentSize = parentPx.Size / scale;
        var elementMin = c.Rect.Position / scale;
        var elementMax = elementMin + c.Rect.Size / scale;
        kept.OffsetMin = elementMin - (parentPos + newMin * parentSize);
        kept.OffsetMax = elementMax - (parentPos + newMax * parentSize);
        return kept;
    }

    private static float Get(Vector2 v, int axis) => axis == 0 ? v.X : v.Y;

    private static void Set(ref Vector2 v, int axis, float value)
    {
        if (axis == 0) v.X = value;
        else v.Y = value;
    }
}
