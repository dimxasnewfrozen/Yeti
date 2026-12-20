using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// The view a light cluster grid is built for (M22 S5): the camera's matrices (System.Numerics, row vectors), its depth
/// range and the grid's size. Built once per camera by <see cref="ClusteredLights"/>; the CPU reference
/// (<see cref="ClusterMath"/>) and the compute kernel (<c>clusters_build.comp</c>) read the same values.
/// </summary>
internal readonly struct ClusterView
{
    public readonly Matrix4x4 View, Projection, InverseProjection;
    public readonly int X, Y, Z;

    /// <summary>The first slice's near depth (m; slice 0 also covers everything nearer).</summary>
    public readonly float Near;

    /// <summary>The last slice's far depth (m).</summary>
    public readonly float Far;

    /// <summary>Slices per natural-log unit of depth: <c>Z / ln(Far / Near)</c>.</summary>
    public readonly float SliceScale;

    public ClusterView(in Matrix4x4 view, in Matrix4x4 projection, float near, float far, int x, int y, int z)
    {
        View = view;
        Projection = projection;
        InverseProjection = Matrix4x4.Invert(projection, out var inverse) ? inverse : Matrix4x4.Identity;
        (X, Y, Z) = (Math.Max(1, x), Math.Max(1, y), Math.Max(1, z));
        Near = ClusterMath.SliceNearPlane(near);
        Far = MathF.Max(far, Near * 1.01f);
        SliceScale = Z / MathF.Log(Far / Near);
    }

    /// <summary>Clusters in the grid.</summary>
    public int Count => X * Y * Z;
}

/// <summary>
/// The math of clustered lighting (M22 S5, D-076; docs/design/advanced-visuals.md 3.4), pure and allocation-free: the
/// logarithmic depth slices, each cluster's view-space box, the light tests, and a CPU reference of the whole cluster
/// build that the GPU kernel (<c>clusters_build.comp</c>) mirrors line for line. View space looks down -z; depth is the
/// distance along the camera's forward axis.
/// </summary>
internal static class ClusterMath
{
    /// <summary>The smallest first-slice near depth (m): a camera nearer than this still slices from it.</summary>
    public const float MinNear = 0.05f;

    /// <summary>The first slice's near depth for a camera whose near plane is <paramref name="near"/>.</summary>
    public static float SliceNearPlane(float near) => float.IsFinite(near) && near > MinNear ? near : MinNear;

    /// <summary>The near depth of slice <paramref name="z"/>: 0 for slice 0 (it covers everything nearer), else <c>near · (far/near)^(z/Z)</c>.</summary>
    public static float SliceDepth(in ClusterView v, int z) => z <= 0 ? 0f : v.Near * MathF.Exp(z / v.SliceScale);

    /// <summary>The slice a view depth falls in, clamped to the grid.</summary>
    public static int Slice(in ClusterView v, float depth) =>
        depth <= v.Near ? 0 : Math.Clamp((int)MathF.Floor(MathF.Log(depth / v.Near) * v.SliceScale), 0, v.Z - 1);

    /// <summary>The index of cluster (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>): x fastest, then y, then z.</summary>
    public static int Index(in ClusterView v, int x, int y, int z) => (z * v.Y + y) * v.X + x;

    /// <summary>The cluster a world position falls in, as the lit shaders find it (yeti_clusters.glsl's <c>yetiClusterAt</c>).</summary>
    public static int ClusterAt(in ClusterView v, Vector3 position, Vector3 eye, Vector3 forward)
    {
        var clip = Vector4.Transform(new Vector4(position, 1f), v.View * v.Projection);
        var w = MathF.Max(clip.W, 1e-6f);
        var x = Math.Clamp((int)MathF.Floor((clip.X / w * 0.5f + 0.5f) * v.X), 0, v.X - 1);
        var y = Math.Clamp((int)MathF.Floor((clip.Y / w * 0.5f + 0.5f) * v.Y), 0, v.Y - 1);
        return Index(v, x, y, Slice(v, Vector3.Dot(position - eye, forward)));
    }

    /// <summary>
    /// The view-space box of cluster (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>): the four corner
    /// rays of its screen tile, cut at the slice's near and far depths. Works for perspective and orthographic cameras.
    /// </summary>
    public static (Vector3 Min, Vector3 Max) Bounds(in ClusterView v, int x, int y, int z)
    {
        var n0 = new Vector2((float)x / v.X, (float)y / v.Y) * 2f - Vector2.One;
        var n1 = new Vector2((float)(x + 1) / v.X, (float)(y + 1) / v.Y) * 2f - Vector2.One;
        var d0 = SliceDepth(v, z);
        var d1 = SliceDepth(v, z + 1);
        var lo = new Vector3(1e30f);
        var hi = new Vector3(-1e30f);
        for (var c = 0; c < 4; c++)
        {
            var ndc = new Vector2((c & 1) != 0 ? n1.X : n0.X, (c & 2) != 0 ? n1.Y : n0.Y);
            var a = Unproject(v.InverseProjection, ndc, -1f);
            var b = Unproject(v.InverseProjection, ndc, 1f);
            var p0 = AtDepth(a, b, d0);
            var p1 = AtDepth(a, b, d1);
            lo = Vector3.Min(lo, Vector3.Min(p0, p1));
            hi = Vector3.Max(hi, Vector3.Max(p0, p1));
        }
        return (lo, hi);
    }

    private static Vector3 Unproject(in Matrix4x4 inverseProjection, Vector2 ndc, float z)
    {
        var p = Vector4.Transform(new Vector4(ndc, z, 1f), inverseProjection);
        return new Vector3(p.X, p.Y, p.Z) / p.W;
    }

    private static Vector3 AtDepth(Vector3 a, Vector3 b, float d)
    {
        var t = (d - -a.Z) / (-b.Z - -a.Z);
        return a + (b - a) * t;
    }

    /// <summary>Whether a sphere touches a box (the closest point of the box is within the radius).</summary>
    public static bool SphereIntersectsBox(Vector3 center, float radius, Vector3 min, Vector3 max)
    {
        var d = center - Vector3.Clamp(center, min, max);
        return d.LengthSquared() <= radius * radius;
    }

    /// <summary>
    /// Whether a spot light's cone (apex <paramref name="apex"/>, unit <paramref name="direction"/>,
    /// <paramref name="range"/>, cosine of the outer half-angle <paramref name="cosOuter"/>) may touch a sphere: false
    /// only when the sphere is entirely outside the cone's side, beyond its range, or behind its apex (Wronski 2016).
    /// Conservative: it keeps some spheres just outside the cone's round end.
    /// </summary>
    public static bool ConeIntersectsSphere(Vector3 apex, Vector3 direction, float range, float cosOuter, Vector3 center, float radius)
    {
        var v = center - apex;
        var vv = Vector3.Dot(v, v);
        var along = Vector3.Dot(v, direction);
        var sinOuter = MathF.Sqrt(MathF.Max(1f - cosOuter * cosOuter, 0f));
        var side = cosOuter * MathF.Sqrt(MathF.Max(vv - along * along, 0f)) - along * sinOuter;
        return !(side > radius || along > radius + range || along < -radius);
    }

    /// <summary>
    /// Whether <paramref name="light"/> lands in the box: its range sphere touches it, and for a spot light its cone
    /// touches the box's bounding sphere too. <paramref name="viewPosition"/> and <paramref name="viewDirection"/> are the
    /// light's in view space; <paramref name="grow"/> widens the range (tests use it to bracket float rounding).
    /// </summary>
    public static bool Touches(in LightData light, bool spot, Vector3 viewPosition, Vector3 viewDirection, Vector3 min, Vector3 max, float grow = 0f)
    {
        var range = light.Range + grow;
        if (!SphereIntersectsBox(viewPosition, range, min, max)) return false;
        if (!spot) return true;
        var center = (min + max) * 0.5f;
        var radius = (max - min).Length() * 0.5f + grow;
        return ConeIntersectsSphere(viewPosition, viewDirection, range, light.Cone.Y, center, radius);
    }

    /// <summary>
    /// The CPU reference of one cluster build: for every cluster, the lights of <paramref name="lights"/> (in order; point
    /// or spot by <see cref="LightData.Spot"/>) that touch its box, at most
    /// <paramref name="perCluster"/> of them, written to <paramref name="indices"/> at <c>cluster · perCluster</c>, and
    /// the number that touched it (uncapped) to <paramref name="counts"/>, as the kernel writes them.
    /// </summary>
    public static void Assign(in ClusterView v, ReadOnlySpan<LightData> lights, int perCluster, Span<uint> counts, Span<uint> indices,
        float grow = 0f)
    {
        var view = v.View;
        for (var z = 0; z < v.Z; z++)
            for (var y = 0; y < v.Y; y++)
                for (var x = 0; x < v.X; x++)
                {
                    var cluster = Index(v, x, y, z);
                    var (min, max) = Bounds(v, x, y, z);
                    uint count = 0;
                    for (var i = 0; i < lights.Length; i++)
                    {
                        ref readonly var light = ref lights[i];
                        var spot = light.Spot;
                        var p = Vector3.Transform(light.Position, view);
                        var d = spot ? Vector3.Normalize(Vector3.TransformNormal(light.Direction, view)) : default;
                        if (!Touches(light, spot, p, d, min, max, grow)) continue;
                        if (count < perCluster) indices[cluster * perCluster + (int)count] = (uint)i;
                        count++;
                    }
                    counts[cluster] = count;
                }
    }
}
