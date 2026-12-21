using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The load-time meshlet builder (M23 A7, D-077 A7 addendum): for a mesh without the model's <c>YETI_meshlets</c> stream
/// (an older or unimported file, a generated mesh), the renderer cuts the index buffer into meshlets in index order
/// (meshoptimizer's "scan" builder: a meshlet ends when the next triangle would exceed the vertex or triangle limit) and
/// computes meshoptimizer's bounds: a bounding sphere and the normal cone in the sphere form of the test. Simpler than the
/// import-time builder (meshoptimizer, spatial clustering), so the meshlets are less tight and cull less; the triangles,
/// their winding and the vertex buffer are the mesh's own, so the pixels are the same. Pure, deterministic, allocation
/// only for its result.
/// </summary>
internal static class MeshletBuilder
{
    /// <summary>The vertex limit of the meshlets the renderer draws (the mesh shader's <c>max_vertices</c>).</summary>
    public const int MaxVertices = 64;

    /// <summary>The triangle limit of the meshlets the renderer draws (the mesh shader's <c>max_primitives</c>).</summary>
    public const int MaxTriangles = 124;

    /// <summary>
    /// Builds the meshlets of <paramref name="mesh"/>'s triangles (its indices, or its vertices in threes), within
    /// <see cref="MaxVertices"/> and <see cref="MaxTriangles"/>. Null for a mesh without positions or triangles.
    /// </summary>
    public static MeshletData? Build(MeshData mesh)
    {
        var positions = mesh.Vertices;
        if (positions == null || mesh.VertexCount <= 0) return null;
        var indexCount = mesh.Indices != null ? Math.Min(mesh.Indices.Length, mesh.TriangleCount * 3) : mesh.VertexCount / 3 * 3;
        if (indexCount < 3) return null;
        var indices = new uint[indexCount];
        for (var i = 0; i < indexCount; i++) indices[i] = mesh.Indices != null ? mesh.Indices[i] : (uint)i;
        return Build(positions, mesh.VertexCount, indices);
    }

    /// <summary>Builds meshlets of a triangle list (<paramref name="positions"/>: xyz per vertex).</summary>
    public static MeshletData Build(float[] positions, int vertexCount, ReadOnlySpan<uint> indices)
    {
        var records = new List<MeshletRecord>(indices.Length / 3 / MaxTriangles + 1);
        var vertices = new List<uint>(indices.Length);
        var triangles = new List<uint>(indices.Length / 3);
        Span<int> local = stackalloc int[3];
        var map = new Dictionary<uint, int>(MaxVertices);
        var first = 0;
        var meshletVertices = 0;
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            uint i0 = indices[t], i1 = indices[t + 1], i2 = indices[t + 2];
            var added = (map.ContainsKey(i0) ? 0 : 1) + (i1 != i0 && !map.ContainsKey(i1) ? 1 : 0) + (i2 != i0 && i2 != i1 && !map.ContainsKey(i2) ? 1 : 0);
            if (meshletVertices + added > MaxVertices || triangles.Count - first >= MaxTriangles)
            {
                Flush(records, vertices, triangles, positions, ref first, ref meshletVertices, map);
            }
            for (var k = 0; k < 3; k++)
            {
                var v = indices[t + k];
                if ((uint)v >= (uint)vertexCount) throw new ArgumentOutOfRangeException(nameof(indices), $"Index {v} is past the mesh's {vertexCount} vertices.");
                if (!map.TryGetValue(v, out var slot))
                {
                    slot = meshletVertices++;
                    map[v] = slot;
                    vertices.Add(v);
                }
                local[k] = slot;
            }
            triangles.Add((uint)local[0] | (uint)local[1] << 8 | (uint)local[2] << 16);
        }
        Flush(records, vertices, triangles, positions, ref first, ref meshletVertices, map);
        return new MeshletData([.. records], [.. vertices], [.. triangles], MaxVertices, MaxTriangles, imported: false);
    }

    private static void Flush(List<MeshletRecord> records, List<uint> vertices, List<uint> triangles, float[] positions, ref int first,
        ref int meshletVertices, Dictionary<uint, int> map)
    {
        var triangleCount = triangles.Count - first;
        if (triangleCount == 0) return;
        var vertexOffset = vertices.Count - meshletVertices;
        var record = new MeshletRecord
        {
            VertexOffset = (uint)vertexOffset,
            TriangleOffset = (uint)first,
            VertexCount = (uint)meshletVertices,
            TriangleCount = (uint)triangleCount,
        };
        Bounds(ref record, vertices, triangles, positions);
        records.Add(record);
        first = triangles.Count;
        meshletVertices = 0;
        map.Clear();
    }

    /// <summary>
    /// meshoptimizer's cluster bounds for one meshlet (<c>meshopt_computeMeshletBounds</c>'s method, simplified): a
    /// bounding sphere (Ritter's, from the box's widest axis), the normal cone's axis as the normalized mean of the
    /// triangle normals and its cutoff as the sine of the widest angle to it (meshoptimizer's sphere-form cutoff), or a
    /// cutoff of 1 (never culls) when the normals spread over a hemisphere or more.
    /// </summary>
    internal static void Bounds(ref MeshletRecord m, List<uint> vertices, List<uint> triangles, float[] positions)
    {
        var offset = m.VertexOffset;
        Vector3 P(uint local) => Position(positions, vertices[(int)(offset + local)]);
        // Ritter: start from the two farthest points along the box's widest axis, then grow to cover the rest.
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        uint minX = 0, maxX = 0, minY = 0, maxY = 0, minZ = 0, maxZ = 0;
        for (var i = 0u; i < m.VertexCount; i++)
        {
            var p = P(i);
            if (p.X < min.X) (min.X, minX) = (p.X, i);
            if (p.Y < min.Y) (min.Y, minY) = (p.Y, i);
            if (p.Z < min.Z) (min.Z, minZ) = (p.Z, i);
            if (p.X > max.X) (max.X, maxX) = (p.X, i);
            if (p.Y > max.Y) (max.Y, maxY) = (p.Y, i);
            if (p.Z > max.Z) (max.Z, maxZ) = (p.Z, i);
        }
        var (a, b) = (P(minX), P(maxX));
        if (Vector3.DistanceSquared(P(minY), P(maxY)) > Vector3.DistanceSquared(a, b)) (a, b) = (P(minY), P(maxY));
        if (Vector3.DistanceSquared(P(minZ), P(maxZ)) > Vector3.DistanceSquared(a, b)) (a, b) = (P(minZ), P(maxZ));
        var center = (a + b) * 0.5f;
        var radius = Vector3.Distance(a, b) * 0.5f;
        for (var i = 0u; i < m.VertexCount; i++)
        {
            var p = P(i);
            var d = Vector3.Distance(p, center);
            if (d <= radius) continue;
            var grown = (radius + d) * 0.5f;
            center += (p - center) * ((grown - radius) / d);
            radius = grown;
        }
        // Cover every vertex exactly despite rounding in the growth steps.
        for (var i = 0u; i < m.VertexCount; i++) radius = MathF.Max(radius, Vector3.Distance(P(i), center));
        m.Center = center;
        m.Radius = radius;

        var sum = Vector3.Zero;
        var normals = 0;
        for (var t = 0u; t < m.TriangleCount; t++)
        {
            var n = Normal(triangles[(int)(m.TriangleOffset + t)], P);
            if (n == Vector3.Zero) continue;
            sum += n;
            normals++;
        }
        m.ConeAxis = Vector3.Zero;
        m.ConeCutoff = 1;
        if (normals == 0 || sum.LengthSquared() == 0) return;
        var axis = Vector3.Normalize(sum);
        var mindp = 1f;
        for (var t = 0u; t < m.TriangleCount; t++)
        {
            var n = Normal(triangles[(int)(m.TriangleOffset + t)], P);
            if (n != Vector3.Zero) mindp = MathF.Min(mindp, Vector3.Dot(n, axis));
        }
        // meshoptimizer: a cone ~168 degrees wide or more isn't useful.
        if (mindp <= 0.1f) return;
        m.ConeAxis = axis;
        m.ConeCutoff = MathF.Sqrt(1 - mindp * mindp);
    }

    private static Vector3 Normal(uint packed, Func<uint, Vector3> position)
    {
        var p0 = position(packed & 0xFF);
        var p1 = position(packed >> 8 & 0xFF);
        var p2 = position(packed >> 16 & 0xFF);
        var n = Vector3.Cross(p1 - p0, p2 - p0);
        var length = n.Length();
        return length > 1e-12f && float.IsFinite(length) ? n / length : Vector3.Zero;
    }

    private static Vector3 Position(float[] positions, uint v) => new(positions[(int)v * 3], positions[(int)v * 3 + 1], positions[(int)v * 3 + 2]);
}
