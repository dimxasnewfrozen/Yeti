using System.Numerics;
using ImGuiNET;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>How the gizmo edits the selection (W/E/R).</summary>
internal enum GizmoMode { Move, Rotate, Scale }

/// <summary>
/// Move/rotate/scale handles on the selected entity, drawn in screen space over the scene (ImGui's background draw
/// list) and hit-tested through the editor camera. Each drag is one <see cref="SetComponentCommand"/> (merged while
/// dragging), written with Teleport semantics like the inspector. Ctrl snaps.
/// </summary>
internal sealed class Gizmo(EditorConfig config, UndoStack undo)
{
    private enum Handle { None, X, Y, Z, XY, YZ, XZ, Center, RotX, RotY, RotZ }

    private const float AxisPixels = 90f, PickPixels = 7f, RingSegments = 48;
    private static readonly ComponentInfo Info2D = ComponentInfo.For(typeof(Transform2D))!;
    private static readonly ComponentInfo Info3D = ComponentInfo.For(typeof(Transform3D))!;

    public GizmoMode Mode = GizmoMode.Move;
    public bool Local;

    private Handle _hot, _drag;
    private object? _dragKey;
    private Vector2 _mouse0;
    private Transform2D _start2D;
    private Transform3D _start3D;
    private Vector3 _origin0, _hit0;
    private float _param0;

    /// <summary>True while a handle is hovered or dragged: the click belongs to the gizmo, not to picking.</summary>
    public bool Busy => _hot != Handle.None || _drag != Handle.None;

    public bool Dragging => _drag != Handle.None;

    /// <summary>Hit-tests, drags and draws the gizmo of <paramref name="entity"/>. Call once per frame in edit view.</summary>
    public void Update(in CameraView view, bool is3D, Entity entity, bool viewportHovered)
    {
        var io = ImGui.GetIO();
        if (!entity.IsAlive || !entity.TryGet<WorldMatrix>(out var world)
            || (is3D ? !entity.Has<Transform3D>() : !entity.Has<Transform2D>()))
        {
            _hot = _drag = Handle.None;
            return;
        }
        var parent = entity.Parent.IsAlive && entity.Parent.TryGet<WorldMatrix>(out var pm) ? pm.Value : Matrix4x4.Identity;
        var draw = ImGui.GetBackgroundDrawList();
        if (is3D) Update3D(in view, entity, world.Value, parent, io, viewportHovered, draw);
        else Update2D(in view, entity, world.Value, parent, io, viewportHovered, draw);

        if (_drag != Handle.None && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            _drag = Handle.None;
            undo.CloseMerge();
        }
    }

    private bool BeginDrag(Handle hot, bool viewportHovered)
    {
        if (hot == Handle.None || _drag != Handle.None || !viewportHovered || !ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return false;
        _drag = hot;
        _dragKey = new object(); // one undo step per drag
        _mouse0 = ImGui.GetIO().MousePos;
        return true;
    }

    private void Write(Entity entity, ComponentInfo info, object before, object after) =>
        undo.Execute(new SetComponentCommand(entity, info, before, after, _dragKey));

    private static float Snap(float value, float step, bool on) => on && step > 0 ? MathF.Round(value / step) * step : value;

    // ---------------------------------------------------------------- 2D

    private void Update2D(in CameraView view, Entity entity, Matrix4x4 world, Matrix4x4 parent, ImGuiIOPtr io, bool hovered, ImDrawListPtr dl)
    {
        var origin = new Vector2(world.M41, world.M42);
        var os = view.WorldToScreen(origin);
        var local = Local || Mode == GizmoMode.Scale;
        var ax = local ? SafeNormalize(new Vector2(world.M11, world.M12), Vector2.UnitX) : Vector2.UnitX;
        var ay = local ? SafeNormalize(new Vector2(world.M21, world.M22), Vector2.UnitY) : Vector2.UnitY;
        var sx = SafeNormalize(view.WorldToScreen(origin + ax) - os, Vector2.UnitX);
        var sy = SafeNormalize(view.WorldToScreen(origin + ay) - os, Vector2.UnitY);
        var mouse = io.MousePos;
        var snap = io.KeyCtrl;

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
                else if (InSquare(mouse, os, 8)) _hot = Handle.Center;
                else if (SegmentDistance(mouse, os, os + sx * AxisPixels) < PickPixels) _hot = Handle.X;
                else if (SegmentDistance(mouse, os, os + sy * AxisPixels) < PickPixels) _hot = Handle.Y;
            }
        }
        if (BeginDrag(_hot, hovered))
        {
            _start2D = entity.Get<Transform2D>();
            _origin0 = new Vector3(origin, 0);
        }

        // Drag.
        if (_drag != Handle.None && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            var t = _start2D;
            switch (Mode)
            {
                case GizmoMode.Move:
                {
                    var delta = view.ScreenToWorld(mouse) - view.ScreenToWorld(_mouse0);
                    var step = config.SnapMove2D;
                    Vector2 move = _drag switch
                    {
                        Handle.X => ax * Snap(Vector2.Dot(delta, ax), step, snap),
                        Handle.Y => ay * Snap(Vector2.Dot(delta, ay), step, snap),
                        _ => ax * Snap(Vector2.Dot(delta, ax), step, snap) + ay * Snap(Vector2.Dot(delta, ay), step, snap),
                    };
                    var newWorld = new Vector2(_origin0.X, _origin0.Y) + move;
                    if (Matrix4x4.Invert(parent, out var inverse)) t.Position = Vector2.Transform(newWorld, inverse);
                    break;
                }
                case GizmoMode.Rotate:
                {
                    var a0 = MathF.Atan2(_mouse0.Y - os.Y, _mouse0.X - os.X);
                    var a1 = MathF.Atan2(mouse.Y - os.Y, mouse.X - os.X);
                    var delta = WrapAngle(a1 - a0);
                    t.Rotation = _start2D.Rotation + Snap(delta, config.SnapAngleDegrees * MathF.PI / 180f, snap);
                    break;
                }
                case GizmoMode.Scale:
                {
                    var factor = ScaleFactor(_drag == Handle.Y ? sy : sx, os, mouse);
                    t.Scale = _drag switch
                    {
                        Handle.X => _start2D.Scale with { X = Snap(_start2D.Scale.X * factor, config.SnapScale, snap) },
                        Handle.Y => _start2D.Scale with { Y = Snap(_start2D.Scale.Y * factor, config.SnapScale, snap) },
                        _ => UniformScale(_start2D.Scale, mouse, snap),
                    };
                    break;
                }
            }
            Write(entity, Info2D, _start2D, t);
        }

        // Draw.
        var active = _drag != Handle.None ? _drag : _hot;
        if (Mode == GizmoMode.Rotate)
        {
            dl.AddCircle(os, AxisPixels * 0.8f, Col(active == Handle.RotZ ? Hot : Blue), 64, 2.5f);
            return;
        }
        DrawAxis(dl, os, sx, active == Handle.X ? Hot : Red, Mode == GizmoMode.Scale);
        DrawAxis(dl, os, sy, active == Handle.Y ? Hot : Green, Mode == GizmoMode.Scale);
        dl.AddRectFilled(os - new Vector2(7), os + new Vector2(7), Col(active == Handle.Center ? Hot : White with { W = 0.55f }));
    }

    private float ScaleFactor(Vector2 axisScreen, Vector2 os, Vector2 mouse)
    {
        var p0 = Vector2.Dot(_mouse0 - os, axisScreen);
        var p1 = Vector2.Dot(mouse - os, axisScreen);
        return MathF.Abs(p0) < 1f ? 1f : p1 / p0;
    }

    private Vector2 UniformScale(Vector2 start, Vector2 mouse, bool snap)
    {
        var f = MathF.Max(0.01f, 1f + (mouse.X - _mouse0.X - (mouse.Y - _mouse0.Y)) / 100f);
        return new Vector2(Snap(start.X * f, config.SnapScale, snap), Snap(start.Y * f, config.SnapScale, snap));
    }

    // ---------------------------------------------------------------- 3D

    private void Update3D(in CameraView view, Entity entity, Matrix4x4 world, Matrix4x4 parent, ImGuiIOPtr io, bool hovered, ImDrawListPtr dl)
    {
        var origin = world.Translation;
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
        var snap = io.KeyCtrl;

        // Hover.
        if (_drag == Handle.None)
        {
            _hot = Handle.None;
            if (hovered) _hot = Hover3D(in view, origin, os, axes, ends, length, mouse);
        }
        if (BeginDrag(_hot, hovered))
        {
            _start3D = entity.Get<Transform3D>();
            _origin0 = origin;
            _param0 = AxisParam(origin, AxisOf(_drag, axes), rayOrigin, rayDir);
            _hit0 = PlaneHit(origin, PlaneNormal(_drag, axes), rayOrigin, rayDir) ?? origin;
        }

        // Drag.
        if (_drag != Handle.None && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            var t = _start3D;
            var step = config.SnapMove3D;
            switch (Mode)
            {
                case GizmoMode.Move:
                {
                    Vector3 move;
                    if (_drag is Handle.X or Handle.Y or Handle.Z)
                    {
                        var axis = AxisOf(_drag, axes);
                        move = axis * Snap(AxisParam(_origin0, axis, rayOrigin, rayDir) - _param0, step, snap);
                    }
                    else if (PlaneHit(_origin0, PlaneNormal(_drag, axes), rayOrigin, rayDir) is { } hit)
                    {
                        var d = hit - _hit0;
                        move = default;
                        for (var i = 0; i < 3; i++)
                            if (InPlane(_drag, i)) move += axes[i] * Snap(Vector3.Dot(d, axes[i]), step, snap);
                    }
                    else break;
                    if (Matrix4x4.Invert(parent, out var inverse)) t.Position = Vector3.Transform(_origin0 + move, inverse);
                    break;
                }
                case GizmoMode.Rotate:
                {
                    var axis = AxisOf(_drag, axes);
                    var a0 = MathF.Atan2(_mouse0.Y - os.Y, _mouse0.X - os.X);
                    var a1 = MathF.Atan2(mouse.Y - os.Y, mouse.X - os.X);
                    // Screen angles grow clockwise (y down); an axis pointing at the viewer turns counter-clockwise.
                    var angle = WrapAngle(a1 - a0) * (Vector3.Dot(axis, view.Forward) < 0 ? -1f : 1f);
                    angle = Snap(angle, config.SnapAngleDegrees * MathF.PI / 180f, snap);
                    var parentRotation = Matrix4x4.Decompose(parent, out _, out var pr, out _) ? pr : Quaternion.Identity;
                    var worldRotation = Quaternion.Concatenate(Quaternion.Concatenate(_start3D.Rotation, parentRotation), Quaternion.CreateFromAxisAngle(axis, angle));
                    t.Rotation = Quaternion.Normalize(Quaternion.Concatenate(worldRotation, Quaternion.Inverse(parentRotation)));
                    break;
                }
                case GizmoMode.Scale:
                {
                    if (_drag == Handle.Center)
                    {
                        var f = MathF.Max(0.01f, 1f + (mouse.X - _mouse0.X - (mouse.Y - _mouse0.Y)) / 100f);
                        t.Scale = new Vector3(Snap(_start3D.Scale.X * f, config.SnapScale, snap), Snap(_start3D.Scale.Y * f, config.SnapScale, snap),
                            Snap(_start3D.Scale.Z * f, config.SnapScale, snap));
                    }
                    else
                    {
                        var p = AxisParam(_origin0, AxisOf(_drag, axes), rayOrigin, rayDir);
                        var f = MathF.Abs(_param0) < 1e-5f ? 1f : p / _param0;
                        var s = _start3D.Scale;
                        if (_drag == Handle.X) s.X = Snap(s.X * f, config.SnapScale, snap);
                        if (_drag == Handle.Y) s.Y = Snap(s.Y * f, config.SnapScale, snap);
                        if (_drag == Handle.Z) s.Z = Snap(s.Z * f, config.SnapScale, snap);
                        t.Scale = s;
                    }
                    break;
                }
            }
            Write(entity, Info3D, _start3D, t);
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
        if (InSquare(mouse, os, 8)) return Handle.Center;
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
        Span<Vector4> colors = [Red, Green, Blue];
        if (Mode == GizmoMode.Rotate)
        {
            for (var i = 0; i < 3; i++)
                DrawRing(in view, dl, origin, axes[(i + 1) % 3], axes[(i + 2) % 3], length, active == Handle.RotX + i ? Hot : colors[i]);
            return;
        }
        if (Mode == GizmoMode.Move)
            for (var i = 0; i < 3; i++)
            {
                int a = i, b = (i + 1) % 3;
                if (!PlaneQuad(in view, origin, axes[a], axes[b], length, out var q)) continue;
                var c = active == PlaneHandle(a, b) ? Hot : colors[(i + 2) % 3] with { W = 0.45f };
                dl.AddQuadFilled(q[0], q[1], q[2], q[3], Col(c));
            }
        for (var i = 0; i < 3; i++)
        {
            var dir = ends[i] - os;
            if (dir.LengthSquared() < 1) continue;
            DrawAxis(dl, os, Vector2.Normalize(dir), active == Handle.X + i ? Hot : colors[i], Mode == GizmoMode.Scale, dir.Length());
        }
        dl.AddRectFilled(os - new Vector2(6), os + new Vector2(6), Col(active == Handle.Center ? Hot : White with { W = 0.55f }));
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
            if (ok && have) dl.AddLine(prev, p, col, 2.5f);
            prev = p;
            have = ok;
        }
    }

    // ---------------------------------------------------------------- drawing and screen-space helpers

    private static readonly Vector4 Red = new(0.92f, 0.26f, 0.26f, 1), Green = new(0.36f, 0.82f, 0.30f, 1),
        Blue = new(0.30f, 0.52f, 0.95f, 1), Hot = new(1f, 0.85f, 0.2f, 1), White = new(1, 1, 1, 1);

    private static uint Col(Vector4 c) => ImGui.GetColorU32(c);

    private static void DrawAxis(ImDrawListPtr dl, Vector2 from, Vector2 dir, Vector4 color, bool box, float length = AxisPixels)
    {
        var col = Col(color);
        var end = from + dir * length;
        dl.AddLine(from, end, col, 3f);
        if (box)
        {
            dl.AddRectFilled(end - new Vector2(5), end + new Vector2(5), col);
            return;
        }
        var side = new Vector2(-dir.Y, dir.X);
        dl.AddTriangleFilled(end + dir * 12, end + side * 6, end - side * 6, col);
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
