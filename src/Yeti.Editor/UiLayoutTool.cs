using System.Numerics;
using ImGuiNET;
using Yeti.UI;

namespace Yeti.Editor;

/// <summary>
/// Game-UI layout editing in the edit view: picks the topmost laid-out UI element under the cursor (ahead of world
/// picking), and draws a rect gizmo on the selected <see cref="UiRect"/> elements. Dragging the active one's body moves it
/// (<see cref="UiRect.OffsetMin"/> and <see cref="UiRect.OffsetMax"/> together); its 8 handles resize it (Shift keeps the
/// aspect ratio; with snapping on, moved edges land on multiples of the 2D step in canvas units). Each drag is one undo
/// step. Anchors show as small markers on the parent's rect.
/// </summary>
/// <remarks>
/// Works in canvas layout units: screen deltas are divided by <see cref="UiComputedRect.Scale"/>, so it is exact for
/// <see cref="UiScaleMode.ScaleWithScreen"/> canvases. Inside a <see cref="UiStack"/> the stack places the element, so
/// dragging its body moves nothing (and records nothing); a hint by the cursor says so (<see cref="StackHint"/>).
/// Resizing still works.
/// </remarks>
internal sealed class UiLayoutTool
{
    // At 100%; they grow with the editor UI scale (display scale × UiScale × zoom).
    private static float HandleSize => UiScaling.Px(7f);
    private static float HandleHit => UiScaling.Px(8f);

    private readonly EditorState _state;
    private readonly UndoStack _undo;
    private readonly GridSettings _grid;
    private readonly EntityLabels _labels;
    private readonly UiFrame? _frame;
    private readonly ComponentInfo _rectInfo = ComponentInfo.For(typeof(UiRect))!;

    // The drag: -1 none, 0..7 a handle, 8 the body.
    private int _drag = -1, _hot = -1;
    private Entity _dragged;
    private UiRect _rect0;
    private Rect _units0; // the element in canvas units at the start
    private float _scale0;
    private Vector2 _mouse0;
    private object? _dragKey;

    public UiLayoutTool(App app, EditorState state, UndoStack undo, GridSettings grid, EntityLabels labels)
    {
        _state = state;
        _labels = labels;
        _undo = undo;
        _grid = grid;
        app.Resources.TryGet(out _frame);
        if (_frame != null) _frame.ShowsHidden = IsWorkedOn;
    }

    /// <summary>A hidden menu shows in edit mode while it, or something in it, is selected.</summary>
    private bool IsWorkedOn(Entity hidden)
    {
        if (!_state.EditMode || _state.IsPlaying) return false;
        foreach (var selected in _state.Selection)
            for (var e = selected; e.IsAlive; e = e.Parent)
                if (e == hidden) return true;
        return false;
    }

    /// <summary>A handle is hovered or a drag runs: the click belongs to this tool.</summary>
    public bool Busy => _hot >= 0 || _drag >= 0;

    public bool Dragging => _drag >= 0;

    /// <summary>Handle directions: -1 left/top, 0 middle, 1 right/bottom.</summary>
    private static readonly (int X, int Y)[] Handles = [(-1, -1), (0, -1), (1, -1), (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0)];

    /// <summary>The topmost laid-out UI element with a <see cref="UiRect"/> under <paramref name="screen"/>, or the null entity.</summary>
    public Entity Pick(Vector2 screen)
    {
        if (_frame == null) return default;
        var nodes = _frame.Nodes;
        for (var i = nodes.Length - 1; i >= 0; i--) // draw order: later nodes are on top
        {
            ref readonly var node = ref nodes[i];
            if (node.Hit(screen) && node.Entity.IsAlive && node.Entity.Has<UiRect>()) return node.Entity;
        }
        return default;
    }

    /// <summary>
    /// Draws the selected UI elements' rects and the active one's handles and anchors, and runs handle and body drags.
    /// The caller skips picking while <see cref="Busy"/>.
    /// </summary>
    public void Update(ImGuiIOPtr io, bool hovered)
    {
        var dl = ImGui.GetBackgroundDrawList();
        foreach (var e in _state.Selection)
            if (e != _state.Selected && LaidOut(e, out var r, out _))
                dl.AddRect(r.Position, r.Position + r.Size, EditorGui.ToU32(_state.Config.Colors.Selection), 0, ImDrawFlags.None, UiScaling.Px(1.5f));

        var active = _state.Selected;
        _hot = -1;
        if (!LaidOut(active, out var px, out var scale) || !active.Has<UiRect>() || _state.IsReadOnly(active, _labels))
        {
            _drag = -1;
            return;
        }

        DrawAnchors(dl, active);
        var yellow = EditorGui.ToU32(_state.Config.Colors.ActiveSelection);
        dl.AddRect(px.Position, px.Position + px.Size, yellow, 0, ImDrawFlags.None, UiScaling.Px(1.5f));

        var mouse = io.MousePos;
        if (_drag < 0 && hovered)
        {
            for (var h = 0; h < 8; h++)
                if (Vector2.DistanceSquared(mouse, HandlePoint(px, h)) <= HandleHit * HandleHit) { _hot = h; break; }
        }
        for (var h = 0; h < 8; h++)
        {
            var p = HandlePoint(px, h);
            var hot = h == _hot || h == _drag;
            dl.AddRectFilled(p - new Vector2(HandleSize * 0.5f), p + new Vector2(HandleSize * 0.5f),
                hot ? ImGui.GetColorU32(EditorTheme.Current.OverlayMark) : EditorGui.ToU32(_state.Config.Colors.Handle));
            dl.AddRect(p - new Vector2(HandleSize * 0.5f), p + new Vector2(HandleSize * 0.5f), ImGui.GetColorU32(EditorTheme.Current.OverlayEdge));
        }

        if (_drag < 0 && hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !io.KeyCtrl && !io.KeyShift)
        {
            if (_hot >= 0) Begin(active, _hot, px, scale, mouse);
            else if (Pick(mouse) == active) Begin(active, 8, px, scale, mouse);
        }

        if (_drag >= 0)
        {
            if (!_dragged.IsAlive || _dragged != active) _drag = -1;
            else if (ImGui.IsMouseDown(ImGuiMouseButton.Left) && _drag == 8 && StackHint(_dragged) is { } hint)
            {
                if (Vector2.DistanceSquared(mouse, _mouse0) > UiScaling.Px(3f) * UiScaling.Px(3f)) DrawHint(dl, mouse, hint);
            }
            else if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var after = Dragged(_rect0, _units0, _scale0, _drag, mouse - _mouse0, io.KeyShift, _grid.SnapNow(io.KeyCtrl), _grid.Step2D);
                if (!Same(after, _dragged.Get<UiRect>()))
                    _undo.Execute(new SetComponentCommand(_dragged, _rectInfo, _dragged.Get<UiRect>(), after, _dragKey));
            }
            else
            {
                _drag = -1;
                _undo.CloseMerge();
            }
        }
    }

    /// <summary>
    /// One whole drag of handle <paramref name="handle"/> (8: the body) by <paramref name="screenDelta"/> pixels, as the
    /// mouse would do it: one undo step. For the hidden checks. False if the element isn't laid out.
    /// </summary>
    internal bool ApplyDrag(Entity e, int handle, Vector2 screenDelta, bool keepAspect, bool snap)
    {
        if (!e.Has<UiRect>() || !LaidOut(e, out var px, out var scale)) return false;
        var before = e.Get<UiRect>();
        var units = new Rect(px.X / scale, px.Y / scale, px.Width / scale, px.Height / scale);
        var key = new object();
        for (var i = 1; i <= 4; i++) // a drag: several merged steps
            _undo.Execute(new SetComponentCommand(e, _rectInfo, e.Get<UiRect>(), Dragged(before, units, scale, handle, screenDelta * i / 4f, keepAspect, snap, _grid.Step2D), key));
        _undo.CloseMerge();
        return true;
    }

    /// <summary>Starts moving <paramref name="e"/> with the press that just selected it (click and drag in one go).</summary>
    public void BeginMove(Entity e, Vector2 mouse)
    {
        if (_drag < 0 && e.Has<UiRect>() && !_state.IsReadOnly(e, _labels) && LaidOut(e, out var px, out var scale))
            Begin(e, 8, px, scale, mouse);
    }

    private void Begin(Entity e, int handle, Rect px, float scale, Vector2 mouse)
    {
        _drag = handle;
        _dragged = e;
        _rect0 = e.Get<UiRect>();
        _scale0 = scale;
        _units0 = new Rect(px.X / scale, px.Y / scale, px.Width / scale, px.Height / scale);
        _mouse0 = mouse;
        _dragKey = new object(); // one undo step per drag
    }

    private static bool Same(in UiRect a, in UiRect b) =>
        a.OffsetMin == b.OffsetMin && a.OffsetMax == b.OffsetMax && a.AnchorMin == b.AnchorMin && a.AnchorMax == b.AnchorMax && a.Pivot == b.Pivot;

    /// <summary>
    /// Why moving <paramref name="e"/> does nothing, or null: its parent is a <see cref="UiStack"/>, which places its
    /// children itself.
    /// </summary>
    internal static string? StackHint(Entity e)
    {
        var parent = e.Parent;
        if (!parent.IsAlive || !parent.TryGet<UiStack>(out var stack)) return null;
        var order = stack.Axis == UiAxis.Vertical ? "up or down" : "left or right";
        return $"In a UiStack: the stack places this element. Move it {order} in the Hierarchy, or change the stack's "
               + "Spacing, Padding or Alignment. Resizing still works.";
    }

    /// <summary>The hint in a box beside the cursor.</summary>
    private static void DrawHint(ImDrawListPtr dl, Vector2 mouse, string hint)
    {
        var wrap = UiScaling.Px(320f);
        var size = ImGui.CalcTextSize(hint, wrap);
        var pad = new Vector2(UiScaling.Px(6f));
        var at = mouse + new Vector2(UiScaling.Px(18f), UiScaling.Px(12f));
        dl.AddRectFilled(at - pad, at + size + pad, ImGui.GetColorU32(EditorTheme.Current.Raised), UiScaling.Px(4f));
        dl.AddRect(at - pad, at + size + pad, ImGui.GetColorU32(EditorTheme.Current.Warning), UiScaling.Px(4f));
        dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(), at, ImGui.GetColorU32(EditorTheme.Current.Text), hint, wrap);
    }

    /// <summary>The element's laid-out rect (window pixels) and canvas scale, if it was laid out this frame.</summary>
    public bool LaidOut(Entity e, out Rect px, out float scale)
    {
        px = default;
        scale = 1;
        if (!e.IsAlive || _frame == null || !e.TryGet<UiComputedRect>(out var c) || _frame.IndexOf(e) < 0) return false;
        px = c.Rect;
        scale = c.Scale > 0 ? c.Scale : 1;
        return true;
    }

    private static Vector2 HandlePoint(Rect r, int h)
    {
        var (x, y) = Handles[h];
        return new Vector2(r.X + r.Width * (x + 1) * 0.5f, r.Y + r.Height * (y + 1) * 0.5f);
    }

    /// <summary>
    /// The rect after dragging handle <paramref name="handle"/> (8: the body) by <paramref name="screenDelta"/> pixels.
    /// Works on edges in canvas units (<paramref name="units0"/>, the element at the start) and shifts the offsets by
    /// how much each edge moved, so it holds for any anchors.
    /// </summary>
    internal static UiRect Dragged(in UiRect r0, Rect units0, float scale, int handle, Vector2 screenDelta, bool keepAspect, bool snap, float step)
    {
        var d = screenDelta / (scale > 0 ? scale : 1);
        float l = units0.X, t = units0.Y, r = units0.Right, b = units0.Bottom;
        if (handle == 8)
        {
            var x = l + d.X;
            var y = t + d.Y;
            if (snap) { x = GridSettings.SnapTo(x, step); y = GridSettings.SnapTo(y, step); }
            return Shift(r0, new Vector2(x - l, y - t), new Vector2(x - l, y - t));
        }

        var (hx, hy) = Handles[handle];
        float nl = l, nt = t, nr = r, nb = b;
        if (hx < 0) nl = Edge(l + d.X);
        if (hx > 0) nr = Edge(r + d.X);
        if (hy < 0) nt = Edge(t + d.Y);
        if (hy > 0) nb = Edge(b + d.Y);
        // No inside-out rects: an edge stops at the opposite one.
        if (hx < 0) nl = MathF.Min(nl, nr);
        if (hx > 0) nr = MathF.Max(nr, nl);
        if (hy < 0) nt = MathF.Min(nt, nb);
        if (hy > 0) nb = MathF.Max(nb, nt);

        if (keepAspect && units0.Width > 0 && units0.Height > 0)
        {
            var aspect = units0.Width / units0.Height;
            var w = nr - nl;
            var h = nb - nt;
            if (hx != 0 && hy != 0)
            {
                // Corner: the axis that changed more (relatively) leads; the opposite corner stays.
                if (MathF.Abs(w / units0.Width - 1) >= MathF.Abs(h / units0.Height - 1)) h = w / aspect;
                else w = h * aspect;
                if (hx < 0) nl = nr - w; else nr = nl + w;
                if (hy < 0) nt = nb - h; else nb = nt + h;
            }
            else if (hx != 0)
            {
                h = w / aspect; // an edge: the other axis grows around the centre
                var cy = (t + b) * 0.5f;
                nt = cy - h * 0.5f;
                nb = cy + h * 0.5f;
            }
            else
            {
                w = h * aspect;
                var cx = (l + r) * 0.5f;
                nl = cx - w * 0.5f;
                nr = cx + w * 0.5f;
            }
        }
        return Shift(r0, new Vector2(nl - l, nt - t), new Vector2(nr - r, nb - b));

        float Edge(float v) => snap ? GridSettings.SnapTo(v, step) : v;
    }

    private static UiRect Shift(UiRect r, Vector2 min, Vector2 max)
    {
        r.OffsetMin += min;
        r.OffsetMax += max;
        return r;
    }

    /// <summary>The parent's rect in window pixels (the window for a canvas root), if known.</summary>
    internal static bool ParentRect(Entity e, out Rect px)
    {
        var parent = e.Parent;
        if (parent.IsAlive && parent.TryGet<UiComputedRect>(out var c))
        {
            px = c.Rect;
            return true;
        }
        px = default;
        return false;
    }

    /// <summary>Small triangles at the four anchor corners on the parent's rect (a single point when the anchors meet).</summary>
    private static void DrawAnchors(ImDrawListPtr dl, Entity e)
    {
        if (!ParentRect(e, out var p)) return;
        var r = e.Get<UiRect>();
        var col = ImGui.GetColorU32(EditorTheme.Current.OverlayMark);
        var outline = ImGui.GetColorU32(EditorTheme.Current.OverlayEdge);
        dl.AddRect(p.Position, p.Position + p.Size, ImGui.GetColorU32(EditorTheme.Current.OverlayMark with { W = 0.25f }));
        var min = p.Position + r.AnchorMin * p.Size;
        var max = p.Position + r.AnchorMax * p.Size;
        Marker(new Vector2(min.X, min.Y), -1, -1);
        Marker(new Vector2(max.X, min.Y), 1, -1);
        Marker(new Vector2(min.X, max.Y), -1, 1);
        Marker(new Vector2(max.X, max.Y), 1, 1);

        // A triangle pointing at the anchor from outside the element's corner it holds, as Unity draws them.
        void Marker(Vector2 at, int sx, int sy)
        {
            var s = UiScaling.Px(9f);
            var a = at;
            var b = at + new Vector2(sx * s, sy * s * 0.45f);
            var c = at + new Vector2(sx * s * 0.45f, sy * s);
            dl.AddTriangleFilled(a, b, c, col);
            dl.AddTriangle(a, b, c, outline);
        }
    }
}
