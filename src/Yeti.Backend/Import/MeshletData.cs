using System.Numerics;
using System.Runtime.InteropServices;

namespace Yeti.Backend;

/// <summary>
/// One meshlet (D-077 A7; the <c>YETI_meshlets</c> stream's 48-byte record, which <c>Yeti.Import</c>'s
/// <c>MeshletRecord</c> writes with the same layout): the bounding sphere, the normal cone and the meshlet's ranges in
/// <see cref="MeshletData.Vertices"/> and <see cref="MeshletData.Triangles"/>. std430-compatible, so the GPU reads the
/// array as it is.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MeshletRecord
{
    /// <summary>The bytes of one record.</summary>
    public const int Size = 48;

    /// <summary>The bounding sphere's centre, in the mesh's space.</summary>
    public Vector3 Center;

    /// <summary>The bounding sphere's radius.</summary>
    public float Radius;

    /// <summary>The normal cone's axis (unit length; zero with <see cref="ConeCutoff"/> 1 when there's no useful cone).</summary>
    public Vector3 ConeAxis;

    /// <summary>
    /// The cone test's cutoff (meshoptimizer's <c>cone_cutoff</c>, the sine of the normals' spread): a meshlet is back-facing
    /// from <c>camera</c> when <c>dot(Center - camera, ConeAxis) &gt;= ConeCutoff * length(Center - camera) + Radius</c>. 1 or
    /// more never culls.
    /// </summary>
    public float ConeCutoff;

    /// <summary>The meshlet's first entry in <see cref="MeshletData.Vertices"/>.</summary>
    public uint VertexOffset;

    /// <summary>The meshlet's first entry in <see cref="MeshletData.Triangles"/>.</summary>
    public uint TriangleOffset;

    /// <summary>Its vertices.</summary>
    public uint VertexCount;

    /// <summary>Its triangles.</summary>
    public uint TriangleCount;
}

/// <summary>
/// A mesh's meshlets (D-077 A7): from the model's <c>YETI_meshlets</c> stream (built by meshoptimizer at import), or
/// built at load by the renderer for a mesh without one. <see cref="Vertices"/> holds indices of the mesh's vertices
/// (its vertex buffer, shared with the classic path); <see cref="Triangles"/> holds one <c>uint</c> per triangle, its
/// three corners as bytes 0–2, indices into the meshlet's own vertices.
/// </summary>
internal sealed class MeshletData
{
    /// <summary>Creates the data; the arrays are kept, not copied.</summary>
    public MeshletData(MeshletRecord[] meshlets, uint[] vertices, uint[] triangles, int maxVertices, int maxTriangles, bool imported)
    {
        Meshlets = meshlets;
        Vertices = vertices;
        Triangles = triangles;
        MaxVertices = maxVertices;
        MaxTriangles = maxTriangles;
        Imported = imported;
    }

    /// <summary>The meshlets.</summary>
    public MeshletRecord[] Meshlets { get; }

    /// <summary>The meshlets' vertices: indices of the mesh's vertices.</summary>
    public uint[] Vertices { get; }

    /// <summary>The meshlets' triangles: three local corners per <c>uint</c>.</summary>
    public uint[] Triangles { get; }

    /// <summary>The most vertices any meshlet has (the limit it was built with).</summary>
    public int MaxVertices { get; }

    /// <summary>The most triangles any meshlet has (the limit it was built with).</summary>
    public int MaxTriangles { get; }

    /// <summary>Whether the data came from the model file (meshoptimizer at import) rather than the load-time builder.</summary>
    public bool Imported { get; }

    /// <summary>
    /// Checks the data against a mesh of <paramref name="vertexCount"/> vertices: offsets and counts in range, every
    /// vertex index below the count, every corner below its meshlet's vertex count, the limits respected. A file's stream
    /// that fails is dropped (the classic path draws the mesh), so the GPU never reads out of bounds.
    /// </summary>
    public bool Validate(int vertexCount, out string? problem)
    {
        if (MaxVertices is < 3 or > 256 || MaxTriangles is < 1 or > 256)
        {
            problem = $"limits {MaxVertices}/{MaxTriangles} outside 3..256 vertices and 1..256 triangles";
            return false;
        }
        foreach (var m in Meshlets)
        {
            if (m.VertexCount == 0 || m.VertexCount > MaxVertices || m.TriangleCount == 0 || m.TriangleCount > MaxTriangles
                || (ulong)m.VertexOffset + m.VertexCount > (ulong)Vertices.Length || (ulong)m.TriangleOffset + m.TriangleCount > (ulong)Triangles.Length
                || !float.IsFinite(m.Radius) || m.Radius < 0)
            {
                problem = "a meshlet's ranges or bounds are out of range";
                return false;
            }
            for (var t = 0u; t < m.TriangleCount; t++)
            {
                var tri = Triangles[m.TriangleOffset + t];
                if ((tri & 0xFF) >= m.VertexCount || (tri >> 8 & 0xFF) >= m.VertexCount || (tri >> 16 & 0xFF) >= m.VertexCount || tri >> 24 != 0)
                {
                    problem = "a meshlet triangle names a vertex the meshlet doesn't have";
                    return false;
                }
            }
        }
        foreach (var v in Vertices)
        {
            if (v >= (uint)vertexCount)
            {
                problem = $"a meshlet vertex {v} is past the mesh's {vertexCount} vertices";
                return false;
            }
        }
        problem = null;
        return true;
    }

    /// <summary>
    /// The data with its bounds moved by <paramref name="transform"/> (raylib's import bakes a node's world matrix into
    /// its meshes' positions): centres transformed, radii scaled by the largest axis scale, cone axes turned by the
    /// rotation. A transform that isn't a rotation plus uniform positive scale disables the cones (cutoff 1), since
    /// skew and mirroring change which way triangles face. The vertex and triangle arrays are shared.
    /// </summary>
    public MeshletData Transformed(in Matrix4x4 transform)
    {
        if (transform.IsIdentity) return this;
        var x = new Vector3(transform.M11, transform.M12, transform.M13);
        var y = new Vector3(transform.M21, transform.M22, transform.M23);
        var z = new Vector3(transform.M31, transform.M32, transform.M33);
        float sx = x.Length(), sy = y.Length(), sz = z.Length();
        var scale = MathF.Max(sx, MathF.Max(sy, sz));
        var min = MathF.Min(sx, MathF.Min(sy, sz));
        var orthogonal = MathF.Abs(Vector3.Dot(x, y)) <= 1e-4f * sx * sy && MathF.Abs(Vector3.Dot(y, z)) <= 1e-4f * sy * sz
            && MathF.Abs(Vector3.Dot(x, z)) <= 1e-4f * sx * sz;
        var conesKept = min > 0 && scale - min <= 1e-4f * scale && orthogonal && transform.GetDeterminant() > 0;
        var meshlets = new MeshletRecord[Meshlets.Length];
        for (var i = 0; i < meshlets.Length; i++)
        {
            var m = Meshlets[i];
            m.Center = Vector3.Transform(m.Center, transform);
            m.Radius *= scale;
            if (conesKept && m.ConeCutoff < 1)
                m.ConeAxis = Vector3.Normalize(Vector3.TransformNormal(m.ConeAxis, transform) / scale);
            else
            {
                m.ConeAxis = Vector3.Zero;
                m.ConeCutoff = 1;
            }
            meshlets[i] = m;
        }
        return new MeshletData(meshlets, Vertices, Triangles, MaxVertices, MaxTriangles, Imported);
    }
}

/// <summary>
/// The device side of a mesh's meshlets (D-077 A7): one storage buffer (the client's meshlet buffer: the meshlets and the
/// vertex attributes the mesh shader reads), so one heap slot per mesh.
/// </summary>
internal sealed class MeshletGpu
{
    /// <summary>The meshlet buffer.</summary>
    public GpuBuffer Buffer;

    /// <summary>How many meshlets.</summary>
    public int Count;

    /// <summary>Whether they came from the model file (meshoptimizer at import) rather than the load-time builder.</summary>
    public bool Imported;

    /// <summary>The CPU data the buffer was made from (the CPU statistics' culling reference reads it).</summary>
    public MeshletData? Cpu;

    /// <summary>Whether every vertex colour is opaque (alpha 255, or no colours): only then may the triangles draw in any order.</summary>
    public bool OpaqueColors;

    /// <summary>
    /// The byte offset of the buffer's index section (the meshlets' triangles as 32-bit mesh vertex indices), which the
    /// compute + drawIndexedIndirectCount fallback binds as the index buffer (M23b B0); -1 without one (mesh shaders).
    /// </summary>
    public int IndexOffset = -1;
}
