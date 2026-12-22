using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// Moves, rotates and scales a set of entities together around a pivot, with absolute snapping, as one
/// <see cref="MultiSetCommand"/> (merged by key while a gizmo drag lasts). <see cref="Begin"/> records where they
/// started; each call computes from that start, so a drag never accumulates error.
/// </summary>
/// <remarks>
/// <para>
/// Snapping uses the <b>reference</b> entity (the active one, or the first): its world position along the dragged
/// world axes lands on multiples of the step, its rotation on multiples of the angle step and its scale on multiples
/// of the scale step; the others move by the same amount, keeping their offsets. Along an axis that isn't a world axis
/// (Local mode on a turned entity) the distance moved is snapped instead. Rotation snaps the reference's world angle
/// (2D) or its angle around the dragged world axis (3D).
/// </para>
/// <para>
/// <b>Scaling a group</b> along one axis stretches every entity along the group's gizmo axis, not its own: each world
/// matrix is multiplied by the stretch and turned back into a local TRS transform. When the stretch isn't along an
/// entity's own axes (it is turned relative to the gizmo), the exact result is a shear, which a TRS transform can't
/// hold; the closest rotation and per-axis scale are kept (3D: <see cref="Matrix4x4.Decompose"/>; 2D: rotation from
/// the X axis, scales from the axis lengths). Uniform scaling, and scaling a single entity, multiply its own scale
/// exactly.
/// </para>
/// </remarks>
internal sealed class SelectionTransform(GridSettings grid, UndoStack undo)
{
    private static readonly ComponentInfo Info2D = ComponentInfo.For(typeof(Transform2D))!;
    private static readonly ComponentInfo Info3D = ComponentInfo.For(typeof(Transform3D))!;

    /// <summary>A selected entity's transform when the change began.</summary>
    private struct Item
    {
        public Entity Entity;
        public Transform2D Local2D;
        public Transform3D Local3D;
        public Matrix4x4 World, Parent, ParentInverse;
        public Quaternion ParentRotation;
    }

    private readonly List<Item> _items = [];
    private int _ref;
    private bool _is3D;
    private Vector3 _pivot;

    public int Count => _items.Count;

    /// <summary>Records the start state of <paramref name="targets"/> that have the transform of this view's kind.</summary>
    public void Begin(IReadOnlyList<Entity> targets, Entity reference, bool is3D, Vector3 pivot)
    {
        _items.Clear();
        _is3D = is3D;
        _pivot = pivot;
        _ref = 0;
        foreach (var e in targets)
        {
            if (!e.IsAlive || !e.TryGet<WorldMatrix>(out var world)) continue;
            var item = new Item { Entity = e, World = world.Value };
            if (is3D ? !e.TryGet(out item.Local3D) : !e.TryGet(out item.Local2D)) continue;
            var parent = e.Parent.IsAlive && e.Parent.TryGet<WorldMatrix>(out var pm) ? pm.Value : Matrix4x4.Identity;
            item.Parent = parent;
            if (!Matrix4x4.Invert(parent, out item.ParentInverse)) item.ParentInverse = Matrix4x4.Identity;
            item.ParentRotation = Matrix4x4.Decompose(parent, out _, out var pr, out _) ? pr : Quaternion.Identity;
            if (e == reference) _ref = _items.Count;
            _items.Add(item);
        }
    }

    private Item Ref => _items[_ref];

    // ---------------------------------------------------------------- move

    /// <summary>
    /// Moves by <paramref name="raw"/> (world units), snapped along <paramref name="axes"/> (the gizmo's dragged axes)
    /// when <paramref name="snap"/> is set.
    /// </summary>
    public void Move(Vector3 raw, ReadOnlySpan<Vector3> axes, bool snap, object? key)
    {
        if (_items.Count == 0) return;
        var start = Ref.World.Translation;
        var target = start + raw;
        if (snap)
        {
            var step = grid.MoveStep(_is3D);
            foreach (var axis in axes)
            {
                var k = WorldAxisIndex(axis);
                if (k >= 0) target = With(target, k, GridSettings.SnapTo(Get(target, k), step));
                else
                {
                    var d = Vector3.Dot(raw, axis);
                    target += axis * (GridSettings.SnapTo(d, step) - d);
                }
            }
        }
        Translate(target - start, key);
    }

    /// <summary>Moves every entity by <paramref name="delta"/> in world space, unsnapped (align, distribute, paste offsets).</summary>
    public void Translate(Vector3 delta, object? key)
    {
        var deltas = new Vector3[_items.Count];
        Array.Fill(deltas, delta);
        TranslateEach(deltas, key);
    }

    /// <summary>Moves each entity by its own world delta (align, distribute). Deltas are by <see cref="Begin"/> order.</summary>
    public void TranslateEach(ReadOnlySpan<Vector3> deltas, object? key)
    {
        var changes = new List<(Entity, object, object)>(_items.Count);
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            var world = item.World.Translation + deltas[i];
            if (_is3D)
            {
                var t = item.Local3D;
                t.Position = Vector3.Transform(world, item.ParentInverse);
                changes.Add((item.Entity, item.Local3D, t));
            }
            else
            {
                var t = item.Local2D;
                t.Position = Vector2.Transform(new Vector2(world.X, world.Y), item.ParentInverse);
                changes.Add((item.Entity, item.Local2D, t));
            }
        }
        Execute(changes, key);
    }

    /// <summary>The entities recorded by <see cref="Begin"/>, with their start world positions.</summary>
    public Entity EntityAt(int i) => _items[i].Entity;
    public Vector3 StartPosition(int i) => _items[i].World.Translation;

    // ---------------------------------------------------------------- rotate

    /// <summary>2D: turns by <paramref name="raw"/> radians around the pivot; snapped, the reference's rotation lands on a multiple of the angle step.</summary>
    public void Rotate2D(float raw, bool snap, object? key)
    {
        if (_items.Count == 0) return;
        var a = raw;
        if (snap)
        {
            var r0 = MathF.Atan2(Ref.World.M12, Ref.World.M11); // the world angle, like 3D
            a = GridSettings.SnapTo(r0 + raw, grid.AngleDegrees * MathF.PI / 180f) - r0;
        }
        var turn = Matrix3x2.CreateRotation(a);
        var pivot = new Vector2(_pivot.X, _pivot.Y);
        var changes = new List<(Entity, object, object)>(_items.Count);
        foreach (var item in _items)
        {
            var w = new Vector2(item.World.M41, item.World.M42);
            var t = item.Local2D;
            t.Position = Vector2.Transform(pivot + Vector2.Transform(w - pivot, turn), item.ParentInverse);
            t.Rotation = item.Local2D.Rotation + a;
            changes.Add((item.Entity, item.Local2D, t));
        }
        Execute(changes, key);
    }

    /// <summary>3D: turns by <paramref name="raw"/> radians around <paramref name="axis"/> (world, unit length) through the pivot.</summary>
    public void Rotate3D(Vector3 axis, float raw, bool snap, object? key)
    {
        if (_items.Count == 0) return;
        var a = raw;
        if (snap)
        {
            var a0 = AngleAround(Ref.World, axis);
            a = GridSettings.SnapTo(a0 + raw, grid.AngleDegrees * MathF.PI / 180f) - a0;
        }
        var q = Quaternion.CreateFromAxisAngle(axis, a);
        var changes = new List<(Entity, object, object)>(_items.Count);
        foreach (var item in _items)
        {
            var t = item.Local3D;
            var world = _pivot + Vector3.Transform(item.World.Translation - _pivot, q);
            t.Position = Vector3.Transform(world, item.ParentInverse);
            var worldRotation = Quaternion.Concatenate(Quaternion.Concatenate(item.Local3D.Rotation, item.ParentRotation), q);
            t.Rotation = Quaternion.Normalize(Quaternion.Concatenate(worldRotation, Quaternion.Inverse(item.ParentRotation)));
            changes.Add((item.Entity, item.Local3D, t));
        }
        Execute(changes, key);
    }

    /// <summary>
    /// The reference's turn around <paramref name="axis"/>: the angle of its local axis most perpendicular to it,
    /// projected on the plane, in a fixed basis. Rotating by α around the axis adds α.
    /// </summary>
    private static float AngleAround(in Matrix4x4 world, Vector3 axis)
    {
        var w = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(w, axis));
        var v = Vector3.Cross(axis, u);
        Span<Vector3> rows = [new(world.M11, world.M12, world.M13), new(world.M21, world.M22, world.M23), new(world.M31, world.M32, world.M33)];
        var best = rows[0];
        var bestDot = float.MaxValue;
        foreach (var row in rows)
        {
            if (row.LengthSquared() < 1e-12f) continue;
            var d = MathF.Abs(Vector3.Dot(Vector3.Normalize(row), axis));
            if (d >= bestDot) continue;
            bestDot = d;
            best = row;
        }
        var r = best - axis * Vector3.Dot(best, axis);
        return MathF.Atan2(Vector3.Dot(r, v), Vector3.Dot(r, u));
    }

    // ---------------------------------------------------------------- scale

    /// <summary>
    /// Scales by <paramref name="factor"/> along gizmo axis <paramref name="component"/> of <paramref name="axes"/>; each
    /// entity's own scale component i is multiplied, and its offset from the pivot is scaled. <paramref name="component"/>
    /// is the dragged axis, or -1 for uniform. Snapped, the reference's scale lands on a multiple of the scale step.
    /// </summary>
    public void Scale(float factor, int component, ReadOnlySpan<Vector3> axes, bool snap, object? key)
    {
        if (_items.Count == 0) return;
        var f = factor;
        if (snap)
        {
            var s0 = _is3D ? Get(Ref.Local3D.Scale, Math.Max(0, component)) : Get(new Vector3(Ref.Local2D.Scale, 0), Math.Max(0, component));
            if (MathF.Abs(s0) > 1e-6f)
            {
                var snapped = GridSettings.SnapTo(s0 * factor, grid.ScaleStep);
                if (snapped == 0) snapped = MathF.CopySign(grid.ScaleStep, s0);
                f = snapped / s0;
            }
        }
        Span<float> fs = [component is -1 or 0 ? f : 1, component is -1 or 1 ? f : 1, component is -1 or 2 ? f : 1];
        // A group stretched along one axis: each entity along the group's axis, through world space (see remarks).
        var stretch = Matrix4x4.Identity;
        var group = component >= 0 && _items.Count > 1;
        if (group)
            for (var j = 0; j < axes.Length && j < 3; j++)
            {
                var a = axes[j];
                var k = fs[j] - 1f;
                stretch.M11 += k * a.X * a.X; stretch.M12 += k * a.X * a.Y; stretch.M13 += k * a.X * a.Z;
                stretch.M21 += k * a.Y * a.X; stretch.M22 += k * a.Y * a.Y; stretch.M23 += k * a.Y * a.Z;
                stretch.M31 += k * a.Z * a.X; stretch.M32 += k * a.Z * a.Y; stretch.M33 += k * a.Z * a.Z;
            }
        var changes = new List<(Entity, object, object)>(_items.Count);
        foreach (var item in _items)
        {
            var offset = item.World.Translation - _pivot;
            var world = _pivot;
            for (var j = 0; j < axes.Length; j++) world += axes[j] * Vector3.Dot(offset, axes[j]) * fs[j];
            var stretched = item.World with { M41 = 0, M42 = 0, M43 = 0 };
            stretched = stretched * stretch;
            stretched.Translation = world;
            if (_is3D)
            {
                var t = item.Local3D;
                if (group) t = TransformMath.Local3D(stretched, item.Parent, t);
                else t.Scale = new Vector3(t.Scale.X * fs[0], t.Scale.Y * fs[1], t.Scale.Z * fs[2]);
                t.Position = Vector3.Transform(world, item.ParentInverse);
                changes.Add((item.Entity, item.Local3D, t));
            }
            else
            {
                var t = item.Local2D;
                if (group) t = TransformMath.Local2D(stretched, item.Parent, t);
                else t.Scale = new Vector2(t.Scale.X * fs[0], t.Scale.Y * fs[1]);
                t.Position = Vector2.Transform(new Vector2(world.X, world.Y), item.ParentInverse);
                changes.Add((item.Entity, item.Local2D, t));
            }
        }
        Execute(changes, key);
    }

    // ---------------------------------------------------------------- helpers

    private void Execute(List<(Entity, object, object)> changes, object? key)
    {
        if (changes.Count > 0) undo.Execute(new MultiSetCommand(_is3D ? Info3D : Info2D, changes, key));
    }

    /// <summary>0, 1 or 2 if <paramref name="axis"/> is (±) that world axis, else -1.</summary>
    private static int WorldAxisIndex(Vector3 axis)
    {
        for (var k = 0; k < 3; k++)
            if (MathF.Abs(MathF.Abs(Get(axis, k)) - 1f) < 1e-4f) return k;
        return -1;
    }

    public static float Get(Vector3 v, int k) => k switch { 0 => v.X, 1 => v.Y, _ => v.Z };

    public static Vector3 With(Vector3 v, int k, float value) => k switch
    {
        0 => v with { X = value },
        1 => v with { Y = value },
        _ => v with { Z = value },
    };
}
