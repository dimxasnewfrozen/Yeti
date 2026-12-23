using System.Numerics;

namespace Yeti.Combat;

/// <summary>The geometry of a <see cref="CombatShape"/>.</summary>
public enum CombatShapeKind
{
    /// <summary>A sphere of <see cref="CombatShape.Radius"/>.</summary>
    Sphere,

    /// <summary>A capsule along the shape's local Y, <see cref="CombatShape.Height"/> tall in total (caps included).</summary>
    Capsule,

    /// <summary>A box of <see cref="CombatShape.Size"/> (full size).</summary>
    Box,
}

/// <summary>
/// The volume of a <see cref="Hitbox"/> or <see cref="Hurtbox"/>, relative to its entity: a sphere, a capsule or a box,
/// placed at <see cref="Center"/> and turned by <see cref="Rotation"/>, then moved, turned and scaled with the entity's
/// world transform. Combat shapes are pure math, not physics bodies: they work without a physics package, in 2D (at
/// z = 0) and 3D, and on servers.
/// </summary>
public struct CombatShape
{
    /// <summary>Sphere, capsule or box.</summary>
    public CombatShapeKind Kind;

    /// <summary>The shape's center in the entity's space.</summary>
    public Vector3 Center;

    /// <summary>The shape's rotation in the entity's space; a zero quaternion counts as identity.</summary>
    public Quaternion Rotation;

    /// <summary>Sphere and capsule radius.</summary>
    [ShowIf(nameof(Kind), CombatShapeKind.Sphere, CombatShapeKind.Capsule), Range(0)]
    public float Radius;

    /// <summary>Capsule total height along its local Y, caps included; below twice the radius it is a sphere.</summary>
    [ShowIf(nameof(Kind), CombatShapeKind.Capsule), Range(0)]
    public float Height;

    /// <summary>Box full size.</summary>
    [ShowIf(nameof(Kind), CombatShapeKind.Box)]
    public Vector3 Size;

    /// <summary>A sphere of <paramref name="radius"/> around <paramref name="center"/>.</summary>
    public static CombatShape Sphere(float radius, Vector3 center = default) =>
        new() { Kind = CombatShapeKind.Sphere, Radius = radius, Center = center, Rotation = Quaternion.Identity };

    /// <summary>A capsule along local Y (turned by <paramref name="rotation"/>).</summary>
    public static CombatShape Capsule(float radius, float height, Vector3 center = default, Quaternion? rotation = null) =>
        new() { Kind = CombatShapeKind.Capsule, Radius = radius, Height = height, Center = center, Rotation = rotation ?? Quaternion.Identity };

    /// <summary>A box of full size <paramref name="size"/>.</summary>
    public static CombatShape Box(Vector3 size, Vector3 center = default, Quaternion? rotation = null) =>
        new() { Kind = CombatShapeKind.Box, Size = size, Center = center, Rotation = rotation ?? Quaternion.Identity };

    /// <summary>The shape in world space under the entity's world matrix <paramref name="world"/>.</summary>
    public readonly WorldShape ToWorld(in Matrix4x4 world)
    {
        var rotation = Rotation == default ? Quaternion.Identity : Quaternion.Normalize(Rotation);
        var local = Matrix4x4.CreateFromQuaternion(rotation);
        local.Translation = Center;
        var m = local * world;
        var ax = new Vector3(m.M11, m.M12, m.M13);
        var ay = new Vector3(m.M21, m.M22, m.M23);
        var az = new Vector3(m.M31, m.M32, m.M33);
        var shape = new WorldShape { Kind = Kind, Center = m.Translation };
        switch (Kind)
        {
            case CombatShapeKind.Box:
            {
                var sx = ax.Length();
                var sy = ay.Length();
                var sz = az.Length();
                shape.AxisX = sx > 0 ? ax / sx : Vector3.UnitX;
                shape.AxisY = sy > 0 ? ay / sy : Vector3.UnitY;
                shape.AxisZ = sz > 0 ? az / sz : Vector3.UnitZ;
                shape.HalfExtents = new Vector3(MathF.Abs(Size.X) * 0.5f * sx, MathF.Abs(Size.Y) * 0.5f * sy, MathF.Abs(Size.Z) * 0.5f * sz);
                shape.Bound = shape.HalfExtents.Length();
                break;
            }
            case CombatShapeKind.Capsule:
            {
                var radius = MathF.Abs(Radius) * MathF.Max(ax.Length(), az.Length());
                var half = MathF.Max(MathF.Abs(Height) * 0.5f - MathF.Abs(Radius), 0f);
                shape.A = Vector3.Transform(new Vector3(0, -half, 0), m);
                shape.B = Vector3.Transform(new Vector3(0, half, 0), m);
                shape.Radius = radius;
                shape.Bound = Vector3.Distance(shape.A, shape.B) * 0.5f + radius;
                break;
            }
            default:
            {
                var radius = MathF.Abs(Radius) * MathF.Max(ax.Length(), MathF.Max(ay.Length(), az.Length()));
                shape.A = shape.B = shape.Center;
                shape.Radius = radius;
                shape.Bound = radius;
                break;
            }
        }
        return shape;
    }
}

/// <summary>A <see cref="CombatShape"/> placed in world space: a segment with a radius (sphere, capsule) or an oriented box.</summary>
public struct WorldShape
{
    /// <summary>The shape's kind: sphere, capsule or box.</summary>
    public CombatShapeKind Kind;

    /// <summary>The shape's center in world space.</summary>
    public Vector3 Center;

    /// <summary>The radius of a bounding sphere around <see cref="Center"/>.</summary>
    public float Bound;

    /// <summary>Sphere and capsule: the core segment's ends (equal for a sphere).</summary>
    public Vector3 A, B;

    /// <summary>Sphere and capsule: the radius around the segment.</summary>
    public float Radius;

    /// <summary>Box: unit axes.</summary>
    public Vector3 AxisX, AxisY, AxisZ;

    /// <summary>Box: half sizes along the axes.</summary>
    public Vector3 HalfExtents;
}

/// <summary>Overlap tests between world shapes, pure and allocation-free. Touching counts as overlapping.</summary>
public static class CombatOverlap
{
    /// <summary>Whether two shapes overlap; <paramref name="point"/> is a point between them on their contact.</summary>
    public static bool Test(in WorldShape a, in WorldShape b, out Vector3 point)
    {
        point = (a.Center + b.Center) * 0.5f;
        var bound = a.Bound + b.Bound;
        if (Vector3.DistanceSquared(a.Center, b.Center) > bound * bound) return false;
        var aBox = a.Kind == CombatShapeKind.Box;
        var bBox = b.Kind == CombatShapeKind.Box;
        if (!aBox && !bBox)
        {
            ClosestSegmentSegment(a.A, a.B, b.A, b.B, out var pa, out var pb);
            var d = Vector3.Distance(pa, pb);
            if (d > a.Radius + b.Radius) return false;
            var n = d > 1e-6f ? (pb - pa) / d : Vector3.Zero;
            point = ((pa + n * a.Radius) + (pb - n * b.Radius)) * 0.5f;
            return true;
        }
        if (aBox && bBox)
        {
            if (!BoxesOverlap(a, b)) return false;
            var onB = ClosestOnBox(b, a.Center);
            point = (onB + ClosestOnBox(a, onB)) * 0.5f;
            return true;
        }
        ref readonly var box = ref aBox ? ref a : ref b;
        ref readonly var round = ref aBox ? ref b : ref a;
        var onSegment = ClosestOnSegmentToBox(box, round.A, round.B, out var onBox);
        var distance = Vector3.Distance(onSegment, onBox);
        if (distance > round.Radius) return false;
        point = onBox;
        return true;
    }

    /// <summary>The closest points of segments [p1, q1] and [p2, q2].</summary>
    public static void ClosestSegmentSegment(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2, out Vector3 c1, out Vector3 c2)
    {
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        var r = p1 - p2;
        var a = Vector3.Dot(d1, d1);
        var e = Vector3.Dot(d2, d2);
        var f = Vector3.Dot(d2, r);
        float s, t;
        const float eps = 1e-12f;
        if (a <= eps && e <= eps)
        {
            c1 = p1;
            c2 = p2;
            return;
        }
        if (a <= eps)
        {
            s = 0f;
            t = Math.Clamp(f / e, 0f, 1f);
        }
        else
        {
            var c = Vector3.Dot(d1, r);
            if (e <= eps)
            {
                t = 0f;
                s = Math.Clamp(-c / a, 0f, 1f);
            }
            else
            {
                var b = Vector3.Dot(d1, d2);
                var denom = a * e - b * b;
                s = denom > eps ? Math.Clamp((b * f - c * e) / denom, 0f, 1f) : 0f;
                t = (b * s + f) / e;
                if (t < 0f)
                {
                    t = 0f;
                    s = Math.Clamp(-c / a, 0f, 1f);
                }
                else if (t > 1f)
                {
                    t = 1f;
                    s = Math.Clamp((b - c) / a, 0f, 1f);
                }
            }
        }
        c1 = p1 + d1 * s;
        c2 = p2 + d2 * t;
    }

    /// <summary>The point of an oriented box closest to <paramref name="p"/> (p itself when inside).</summary>
    public static Vector3 ClosestOnBox(in WorldShape box, Vector3 p)
    {
        var d = p - box.Center;
        var x = Math.Clamp(Vector3.Dot(d, box.AxisX), -box.HalfExtents.X, box.HalfExtents.X);
        var y = Math.Clamp(Vector3.Dot(d, box.AxisY), -box.HalfExtents.Y, box.HalfExtents.Y);
        var z = Math.Clamp(Vector3.Dot(d, box.AxisZ), -box.HalfExtents.Z, box.HalfExtents.Z);
        return box.Center + box.AxisX * x + box.AxisY * y + box.AxisZ * z;
    }

    /// <summary>
    /// The point of segment [a, b] closest to a box, and the box's point closest to it. The distance to a convex set is
    /// convex along the segment, so a ternary search finds the minimum.
    /// </summary>
    public static Vector3 ClosestOnSegmentToBox(in WorldShape box, Vector3 a, Vector3 b, out Vector3 onBox)
    {
        float lo = 0f, hi = 1f;
        if (Vector3.DistanceSquared(a, b) > 1e-12f)
            for (var i = 0; i < 40; i++)
            {
                var m1 = lo + (hi - lo) / 3f;
                var m2 = hi - (hi - lo) / 3f;
                var p1 = Vector3.Lerp(a, b, m1);
                var p2 = Vector3.Lerp(a, b, m2);
                if (Vector3.DistanceSquared(p1, ClosestOnBox(box, p1)) <= Vector3.DistanceSquared(p2, ClosestOnBox(box, p2))) hi = m2;
                else lo = m1;
            }
        var p = Vector3.Lerp(a, b, (lo + hi) * 0.5f);
        onBox = ClosestOnBox(box, p);
        return p;
    }

    /// <summary>Separating-axis test for two oriented boxes.</summary>
    public static bool BoxesOverlap(in WorldShape a, in WorldShape b)
    {
        Span<Vector3> axes = stackalloc Vector3[15];
        axes[0] = a.AxisX; axes[1] = a.AxisY; axes[2] = a.AxisZ;
        axes[3] = b.AxisX; axes[4] = b.AxisY; axes[5] = b.AxisZ;
        var n = 6;
        for (var i = 0; i < 3; i++)
            for (var j = 3; j < 6; j++)
            {
                var c = Vector3.Cross(axes[i], axes[j]);
                if (c.LengthSquared() > 1e-10f) axes[n++] = Vector3.Normalize(c);
            }
        var t = b.Center - a.Center;
        for (var i = 0; i < n; i++)
        {
            var axis = axes[i];
            var ra = a.HalfExtents.X * MathF.Abs(Vector3.Dot(a.AxisX, axis)) + a.HalfExtents.Y * MathF.Abs(Vector3.Dot(a.AxisY, axis))
                     + a.HalfExtents.Z * MathF.Abs(Vector3.Dot(a.AxisZ, axis));
            var rb = b.HalfExtents.X * MathF.Abs(Vector3.Dot(b.AxisX, axis)) + b.HalfExtents.Y * MathF.Abs(Vector3.Dot(b.AxisY, axis))
                     + b.HalfExtents.Z * MathF.Abs(Vector3.Dot(b.AxisZ, axis));
            if (MathF.Abs(Vector3.Dot(t, axis)) > ra + rb) return false;
        }
        return true;
    }
}
