using System.Numerics;
using ImGuiNET;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>How the gizmo edits the selection (W/E/R).</summary>
internal enum GizmoMode { Move, Rotate, Scale }

/// <summary>
/// Move/rotate/scale handles on the selection, drawn in screen space over the scene (ImGui's background draw list) and
/// hit-tested through the editor camera. The handles sit at the pivot: the selection's centre or the active entity's
/// origin (<see cref="GridSettings.PivotCenter"/>); Local axes are the active entity's. A drag edits every root-most
/// selected entity through <see cref="SelectionTransform"/>, as one undo step, with Teleport semantics like the
/// inspector. Snapping is absolute; the toolbar toggle turns it on, and holding Ctrl while dragging inverts it.
/// </summary>
internal sealed class Gizmo(GridSettings grid, UndoStack undo, EditorConfig config)
{
    /// <summary>The gizmo's grab handles: an axis, a plane, the centre or a ring.</summary>
    private enum Handle { None, X, Y, Z, XY, YZ, XZ, Center, RotX, RotY, RotZ }

    private const float RingSegments = 48;

    // Screen sizes are at 100% and grow with the editor's UI scale (display scale × UiScale × zoom).
    private static float PickPixels => UiScaling.Px(7f);
    private float AxisPixels => UiScaling.Px(config.GizmoSize);

    public GizmoMode Mode = GizmoMode.Move;
    public bool Local = config.GizmoLocalAxes;

    /// <summary>The transform engine the drags (and the hidden checks, align and distribute) go through.</summary>
    public SelectionTransform Transform { get; } = new(grid, undo);

    private readonly List<Entity> _targets = [];
    private Handle _hot, _drag;
    private object? _dragKey;
    private Vector2 _mouse0;
    private Vector3 _origin0, _hit0;
    private float _param0;
    private readonly Vector3[] _axes3 = new Vector3[3];

    /// <summary>True while a handle is hovered or dragged: the click belongs to the gizmo, not to picking.</summary>
    public bool Busy => _hot != Handle.None || _drag != Handle.None;

    public bool Dragging => _drag != Handle.None;

    /// <summary>
    /// The entities in <paramref name="selection"/> (root-most, editable) that have this view's transform kind, the
    /// reference (the active one if among them, else the first), and the pivot. False if there are none.
    /// </summary>
    public bool Resolve(IReadOnlyList<Entity> selection, Entity active, bool is3D, out Entity reference, out Vector3 pivot)
    {
        _targets.Clear();
        reference = default;
        pivot = default;
        foreach (var e in selection)
            if (e.IsAlive && e.Has<WorldMatrix>() && (is3D ? e.Has<Transform3D>() : e.Has<Transform2D>()))
                _targets.Add(e);
        if (_targets.Count == 0) return false;
        reference = _targets.Contains(active) ? active : _targets[0];
        if (grid.PivotCenter)
        {
            foreach (var e in _targets) pivot += e.Get<WorldMatrix>().Value.Translation;
            pivot /= _targets.Count;
        }
        else pivot = reference.Get<WorldMatrix>().Value.Translation;
        return true;
    }

    /// <summary>The entities the last <see cref="Resolve"/> kept.</summary>
    public IReadOnlyList<Entity> Targets => _targets;

    /// <summary>Hit-tests, drags and draws the gizmo of the selection. Call once per frame in edit view.</summary>
    public void Update(in CameraView view, bool is3D, IReadOnlyList<Entity> selection, Entity active, bool viewportHovered)
    {
        var io = ImGui.GetIO();
        if (!Resolve(selection, active, is3D, out var reference, out var pivot))
        {
            _hot = _drag = Handle.None;
            return;
        }
        var world = reference.Get<WorldMatrix>().Value;
        var draw = ImGui.GetBackgroundDrawList();
        if (is3D) Update3D(in view, reference, pivot, world, io, viewportHovered, draw);
        else Update2D(in view, reference, pivot, world, io, viewportHovered, draw);

        if (_drag != Handle.None && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            _drag = Handle.None;
            undo.CloseMerge();
        }
    }

    private bool BeginDrag(Handle hot, bool viewportHovered, Entity reference, bool is3D, Vector3 pivot)
    {
        if (hot == Handle.None || _drag != Handle.None || !viewportHovered || !ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return false;
        _drag = hot;
        _dragKey = new object(); // one undo step per drag
        _mouse0 = ImGui.GetIO().MousePos;
        Transform.Begin(_targets, reference, is3D, pivot);
        return true;
    }

    // ---------------------------------------------------------------- 2D

    private void Update2D(in CameraView view, Entity reference, Vector3 pivot, Matrix4x4 world, ImGuiIOPtr io, bool hovered, ImDrawListPtr dl)
    {
        var origin = new Vector2(pivot.X, pivot.Y);
        var os = view.WorldToScreen(origin);
        var local = Local || Mode == GizmoMode.Scale;
        var ax = local ? SafeNormalize(new Vector2(world.M11, world.M12), Vector2.UnitX) : Vector2.UnitX;
        var ay = local ? SafeNormalize(new Vector2(world.M21, world.M22), Vector2.UnitY) : Vector2.UnitY;
        var sx = SafeNormalize(view.WorldToScreen(origin + ax) - os, Vector2.UnitX);
        var sy = SafeNormalize(view.WorldToScreen(origin + ay) - os, Vector2.UnitY);
        var mouse = io.MousePos;
        var snap = grid.SnapNow(io.KeyCtrl);

        // Hover.
        if (_drag == Handle.None)
        {
            _hot = Handle.None;
            if (hovered)
            {
                if (Mode == GizmoMode.Rotate)
                {
                    if (MathF.Abs(Vector2.Distance(mouse, os) - AxisPixels * 0.8f) < PickPixels) _hot = Handle.RotZ;
                }
                else if (InSquare(mouse, os, UiScaling.Px(8))) _hot = Handle.Center;
                else if (SegmentDistance(mouse, os, os + sx * AxisPixels) < PickPixels) _hot = Handle.X;
                else if (SegmentDistance(mouse, os, os + sy * AxisPixels) < PickPixels) _hot = Handle.Y;
            }
        }
        if (BeginDrag(_hot, hovered, reference, false, pivot)) _origin0 = pivot;

        // Drag.
        if (_drag != Handle.None && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            Vector3 x3 = new(ax, 0), y3 = new(ay, 0);
            switch (Mode)
            {
                case GizmoMode.Move:
                {
                    var delta = view.ScreenToWorld(mouse) - view.ScreenToWorld(_mouse0);
                    var d3 = new Vector3(delta, 0);
                    _axes3[0] = x3;
                    _axes3[1] = y3;
                    switch (_drag)
                    {
                        case Handle.X: Transform.Move(x3 * Vector3.Dot(d3, x3), _axes3.AsSpan(0, 1), snap, _dragKey); break;
                        case Handle.Y: Transform.Move(y3 * Vector3.Dot(d3, y3), _axes3.AsSpan(1, 1), snap, _dragKey); break;
                        default: Transform.Move(x3 * Vector3.Dot(d3, x3) + y3 * Vector3.Dot(d3, y3), _axes3.AsSpan(0, 2), snap, _dragKey); break;
                    }
                    break;
                }
                case GizmoMode.Rotate:
                {
                    var o0 = view.WorldToScreen(new Vector2(_origin0.X, _origin0.Y));
                    var a0 = MathF.Atan2(_mouse0.Y - o0.Y, _mouse0.X - o0.X);
                    var a1 = MathF.Atan2(mouse.Y - o0.Y, mouse.X - o0.X);
                    Transform.Rotate2D(WrapAngle(a1 - a0), snap, _dragKey);
                    break;
                }
                case GizmoMode.Scale:
                {
                    _axes3[0] = x3;
                    _axes3[1] = y3;
                    if (_drag == Handle.Center) Transform.Scale(UniformFactor(mouse), -1, _axes3.AsSpan(0, 2), snap, _dragKey);
                    else Transform.Scale(ScaleFactor(_drag == Handle.Y ? sy : sx, os, mouse), _drag == Handle.Y ? 1 : 0, _axes3.AsSpan(0, 2), snap, _dragKey);
                    break;
                }
            }
        }

        // Draw.
        var active = _drag != Handle.None ? _drag : _hot;
        if (Mode == GizmoMode.Rotate)
        {
            dl.AddCircle(os, AxisPixels * 0.8f, Col(active == Handle.RotZ ? _hotColor : _blue), 64, UiScaling.Px(2.5f));
            return;
        }
        DrawAxis(dl, os, sx, active == Handle.X ? _hotColor : _red, Mode == GizmoMode.Scale);
        DrawAxis(dl, os, sy, active == Handle.Y ? _hotColor : _green, Mode == GizmoMode.Scale);
        dl.AddRectFilled(os - new Vector2(UiScaling.Px(7)), os + new Vector2(UiScaling.Px(7)), Col(active == Handle.Center ? _hotColor : White with { W = 0.55f }));
    }

    private float ScaleFactor(Vector2 axisScreen, Vector2 os, Vector2 mouse)
    {
        var p0 = Vector2.Dot(_mouse0 - os, axisScreen);
        var p1 = Vector2.Dot(mouse - os, axisScreen);
        return MathF.Abs(p0) < 1f ? 1f : p1 / p0;
    }

    private float UniformFactor(Vector2 mouse) => MathF.Max(0.01f, 1f + (mouse.X - _mouse0.X - (mouse.Y - _mouse0.Y)) / UiScaling.Px(100f));

    // ---------------------------------------------------------------- 3D

    private void Update3D(in CameraView view, Entity reference, Vector3 pivot, Matrix4x4 world, ImGuiIOPtr io, bool hovered, ImDrawListPtr dl)
    {
        var origin = _drag != Handle.None && Mode != GizmoMode.Move ? _origin0 : pivot;
        if (!view.TryWorldToScreen(origin, out var os)) return;
        var local = Local || Mode == GizmoMode.Scale;
        Span<Vector3> axes =
        [
            local ? SafeNormalize(new Vector3(world.M11, world.M12, world.M13), Vector3.UnitX) : Vector3.UnitX,
            local ? SafeNormalize(new Vector3(world.M21, world.M22, world.M23), Vector3.UnitY) : Vector3.UnitY,
            local ? SafeNormalize(new Vector3(world.M31, world.M32, world.M33), Vector3.UnitZ) : Vector3.UnitZ,
        ];
        var depth = MathF.Max(0.01f, Vector3.Dot(origin - view.Position, view.Forward));
        var perPixel = 2f * depth / (MathF.Max(1e-6f, view.Projection.M22) * Math.Max(1, view.ViewportHeight));
        var length = AxisPixels * perPixel;
        Span<Vector2> ends = stackalloc Vector2[3];
        for (var i = 0; i < 3; i++)
            ends[i] = view.TryWorldToScreen(origin + axes[i] * length, out var s) ? s : os;
        var mouse = io.MousePos;
        var (rayOrigin, rayDir) = view.ScreenRay(mouse);
        var snap = grid.SnapNow(io.KeyCtrl);

        // Hover.
        if (_drag == Handle.None)
        {
            _hot = Handle.None;
            if (hovered) _hot = Hover3D(in view, origin, os, axes, ends, length, mouse);
        }
        if (BeginDrag(_hot, hovered, reference, true, pivot))
        {
            _origin0 = origin;
            _param0 = AxisParam(origin, AxisOf(_drag, axes), rayOrigin, rayDir);
            _hit0 = PlaneHit(origin, PlaneNormal(_drag, axes), rayOrigin, rayDir) ?? origin;
            axes.CopyTo(_axes3);
        }

        // Drag (axes as they were when it started, so Local axes don't turn under a rotation drag).
        if (_drag != Handle.None && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            ReadOnlySpan<Vector3> a = _axes3;
            switch (Mode)
            {
                case GizmoMode.Move:
                {
                    if (_drag is Handle.X or Handle.Y or Handle.Z)
                    {
                        var i = _drag - Handle.X;
                        var axis = a[i];
                        Transform.Move(axis * (AxisParam(_origin0, axis, rayOrigin, rayDir) - _param0), a.Slice(i, 1), snap, _dragKey);
                    }
                    else if (PlaneHit(_origin0, PlaneNormal(_drag, a), rayOrigin, rayDir) is { } hit)
                    {
                        var d = hit - _hit0;
                        Span<Vector3> used = stackalloc Vector3[3];
                        var n = 0;
                        var move = Vector3.Zero;
                        for (var i = 0; i < 3; i++)
                        {
                            if (!InPlane(_drag, i)) continue;
                            move += a[i] * Vector3.Dot(d, a[i]);
                            used[n++] = a[i];
                        }
                        Transform.Move(move, used[..n], snap, _dragKey);
                    }
                    break;
                }
                case GizmoMode.Rotate:
                {
                    var axis = AxisOf(_drag, a);
                    if (!view.TryWorldToScreen(_origin0, out var o0)) break;
                    var a0 = MathF.Atan2(_mouse0.Y - o0.Y, _mouse0.X - o0.X);
                    var a1 = MathF.Atan2(mouse.Y - o0.Y, mouse.X - o0.X);
                    // Screen angles grow clockwise (y down); an axis pointing at the viewer turns counter-clockwise.
                    var angle = WrapAngle(a1 - a0) * (Vector3.Dot(axis, view.Forward) < 0 ? -1f : 1f);
                    Transform.Rotate3D(axis, angle, snap, _dragKey);
                    break;
                }
                case GizmoMode.Scale:
                {
                    if (_drag == Handle.Center) Transform.Scale(UniformFactor(mouse), -1, a, snap, _dragKey);
                    else
                    {
                        var p = AxisParam(_origin0, AxisOf(_drag, a), rayOrigin, rayDir);
                        var f = MathF.Abs(_param0) < 1e-5f ? 1f : p / _param0;
                        Transform.Scale(f, _drag - Handle.X, a, snap, _dragKey);
                    }
                    break;
                }
            }
        }

        Draw3D(in view, dl, origin, os, axes, ends, length);
    }

    private Handle Hover3D(in CameraView view, Vector3 origin, Vector2 os, ReadOnlySpan<Vector3> axes, ReadOnlySpan<Vector2> ends, float length, Vector2 mouse)
    {
        if (Mode == GizmoMode.Rotate)
        {
            var best = Handle.None;
            var bestDistance = PickPixels;
            for (var i = 0; i < 3; i++)
            {
                var d = RingDistance(in view, origin, axes[(i + 1) % 3], axes[(i + 2) % 3], length, mouse);
                if (d >= bestDistance) continue;
                bestDistance = d;
                best = Handle.RotX + i;
            }
            return best;
        }
        if (InSquare(mouse, os, UiScaling.Px(8))) return Handle.Center;
        if (Mode == GizmoMode.Move)
            for (var i = 0; i < 3; i++)
            {
                // Plane handles: small quads between pairs of axes.
                int a = i, b = (i + 1) % 3;
                if (PlaneQuad(in view, origin, axes[a], axes[b], length, out var q) && InQuad(mouse, q))
                    return PlaneHandle(a, b);
            }
        for (var i = 0; i < 3; i++)
            if (SegmentDistance(mouse, os, ends[i]) < PickPixels) return Handle.X + i;
        return Handle.None;
    }

    private void Draw3D(in CameraView view, ImDrawListPtr dl, Vector3 origin, Vector2 os, ReadOnlySpan<Vector3> axes, ReadOnlySpan<Vector2> ends, float length)
    {
        var active = _drag != Handle.None ? _drag : _hot;
        Span<Vector4> colors = [_red, _green, _blue];
        if (Mode == GizmoMode.Rotate)
        {
            for (var i = 0; i < 3; i++)
                DrawRing(in view, dl, origin, axes[(i + 1) % 3], axes[(i + 2) % 3], length, active == Handle.RotX + i ? _hotColor : colors[i]);
            return;
        }
        if (Mode == GizmoMode.Move)
            for (var i = 0; i < 3; i++)
            {
                int a = i, b = (i + 1) % 3;
                if (!PlaneQuad(in view, origin, axes[a], axes[b], length, out var q)) continue;
                var c = active == PlaneHandle(a, b) ? _hotColor : colors[(i + 2) % 3] with { W = 0.45f };
                dl.AddQuadFilled(q[0], q[1], q[2], q[3], Col(c));
            }
        for (var i = 0; i < 3; i++)
        {
            var dir = ends[i] - os;
            if (dir.LengthSquared() < 1) continue;
            DrawAxis(dl, os, Vector2.Normalize(dir), active == Handle.X + i ? _hotColor : colors[i], Mode == GizmoMode.Scale, dir.Length());
        }
        dl.AddRectFilled(os - new Vector2(UiScaling.Px(6)), os + new Vector2(UiScaling.Px(6)), Col(active == Handle.Center ? _hotColor : White with { W = 0.55f }));
    }

    private static Handle PlaneHandle(int a, int b) => (a, b) switch
    {
        (0, 1) => Handle.XY,
        (1, 2) => Handle.YZ,
        _ => Handle.XZ,
    };

    private static bool InPlane(Handle plane, int axis) => plane switch
    {
        Handle.XY => axis != 2,
        Handle.YZ => axis != 0,
        Handle.XZ => axis != 1,
        _ => true,
    };

    private static Vector3 AxisOf(Handle h, ReadOnlySpan<Vector3> axes) => h switch
    {
        Handle.X or Handle.RotX => axes[0],
        Handle.Y or Handle.RotY => axes[1],
        Handle.Z or Handle.RotZ => axes[2],
        _ => axes[0],
    };

    private static Vector3 PlaneNormal(Handle h, ReadOnlySpan<Vector3> axes) => h switch
    {
        Handle.XY => axes[2],
        Handle.YZ => axes[0],
        Handle.XZ => axes[1],
        _ => axes[2],
    };

    /// <summary>The parameter along the line origin + s·axis closest to the ray.</summary>
    private static float AxisParam(Vector3 origin, Vector3 axis, Vector3 rayOrigin, Vector3 rayDir)
    {
        var b = Vector3.Dot(axis, rayDir);
        var denom = 1f - b * b;
        if (denom < 1e-5f) return 0;
        var w = origin - rayOrigin;
        return (b * Vector3.Dot(rayDir, w) - Vector3.Dot(axis, w)) / denom;
    }

    private static Vector3? PlaneHit(Vector3 point, Vector3 normal, Vector3 rayOrigin, Vector3 rayDir)
    {
        var denom = Vector3.Dot(rayDir, normal);
        if (MathF.Abs(denom) < 1e-5f) return null;
        var t = Vector3.Dot(point - rayOrigin, normal) / denom;
        return t < 0 ? null : rayOrigin + rayDir * t;
    }

    private static bool PlaneQuad(in CameraView view, Vector3 origin, Vector3 a, Vector3 b, float length, out Vector2[] quad)
    {
        quad = QuadScratch;
        float lo = length * 0.25f, hi = length * 0.5f;
        return view.TryWorldToScreen(origin + a * lo + b * lo, out quad[0])
               & view.TryWorldToScreen(origin + a * hi + b * lo, out quad[1])
               & view.TryWorldToScreen(origin + a * hi + b * hi, out quad[2])
               & view.TryWorldToScreen(origin + a * lo + b * hi, out quad[3]);
    }

    private static readonly Vector2[] QuadScratch = new Vector2[4];

    private static float RingDistance(in CameraView view, Vector3 origin, Vector3 u, Vector3 v, float radius, Vector2 mouse)
    {
        var best = float.MaxValue;
        var have = view.TryWorldToScreen(origin + u * radius, out var prev);
        for (var i = 1; i <= RingSegments; i++)
        {
            var angle = i / RingSegments * MathF.Tau;
            var ok = view.TryWorldToScreen(origin + (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * radius, out var p);
            if (ok && have) best = MathF.Min(best, SegmentDistance(mouse, prev, p));
            prev = p;
            have = ok;
        }
        return best;
    }

    private static void DrawRing(in CameraView view, ImDrawListPtr dl, Vector3 origin, Vector3 u, Vector3 v, float radius, Vector4 color)
    {
        var col = Col(color);
        var have = view.TryWorldToScreen(origin + u * radius, out var prev);
        for (var i = 1; i <= RingSegments; i++)
        {
            var angle = i / RingSegments * MathF.Tau;
            var ok = view.TryWorldToScreen(origin + (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * radius, out var p);
            if (ok && have) dl.AddLine(prev, p, col, UiScaling.Px(2.5f));
            prev = p;
            have = ok;
        }
    }

    // ---------------------------------------------------------------- drawing and screen-space helpers

    private readonly Vector4 _red = ToVector(config.Colors.AxisX), _green = ToVector(config.Colors.AxisY),
        _blue = ToVector(config.Colors.AxisZ), _hotColor = ToVector(config.Colors.GizmoHot);
    private static readonly Vector4 White = new(1, 1, 1, 1);

    private static Vector4 ToVector(Color c) => new Vector4(c.R, c.G, c.B, c.A) / 255f;

    private static uint Col(Vector4 c) => ImGui.GetColorU32(c);

    private void DrawAxis(ImDrawListPtr dl, Vector2 from, Vector2 dir, Vector4 color, bool box, float length = -1f)
    {
        if (length < 0) length = AxisPixels;
        var col = Col(color);
        var end = from + dir * length;
        dl.AddLine(from, end, col, UiScaling.Px(3f));
        if (box)
        {
            dl.AddRectFilled(end - new Vector2(UiScaling.Px(5)), end + new Vector2(UiScaling.Px(5)), col);
            return;
        }
        var side = new Vector2(-dir.Y, dir.X);
        dl.AddTriangleFilled(end + dir * UiScaling.Px(12), end + side * UiScaling.Px(6), end - side * UiScaling.Px(6), col);
    }

    private static Vector2 SafeNormalize(Vector2 v, Vector2 fallback) => v.LengthSquared() > 1e-12f ? Vector2.Normalize(v) : fallback;
    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : fallback;

    private static float WrapAngle(float a)
    {
        while (a > MathF.PI) a -= MathF.Tau;
        while (a < -MathF.PI) a += MathF.Tau;
        return a;
    }

    private static bool InSquare(Vector2 p, Vector2 center, float half) =>
        MathF.Abs(p.X - center.X) <= half && MathF.Abs(p.Y - center.Y) <= half;

    private static float SegmentDistance(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        var t = ab.LengthSquared() > 1e-6f ? Math.Clamp(Vector2.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
        return Vector2.Distance(p, a + ab * t);
    }

    private static bool InQuad(Vector2 p, Vector2[] q)
    {
        // Convex quad: p is inside if it is on the same side of all four edges.
        var sign = 0;
        for (var i = 0; i < 4; i++)
        {
            var a = q[i];
            var b = q[(i + 1) % 4];
            var cross = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
            var s = cross > 0 ? 1 : cross < 0 ? -1 : 0;
            if (s == 0) continue;
            if (sign == 0) sign = s;
            else if (s != sign) return false;
        }
        return true;
    }
}
