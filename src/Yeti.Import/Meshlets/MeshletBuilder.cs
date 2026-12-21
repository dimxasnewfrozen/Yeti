using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Yeti.Import.Meshlets;

/// <summary>
/// Limits of the meshlets <see cref="MeshletProcessor"/> builds (D-077 A7). The defaults suit every mesh-shader GPU
/// (NVIDIA's recommended 64 vertices and 124 triangles; AMD, Intel and lavapipe allow 256 of each).
/// </summary>
public sealed record MeshletOptions
{
    /// <summary>The most vertices a meshlet references (3..256; default 64).</summary>
    public int MaxVertices { get; init; } = 64;

    /// <summary>The most triangles in a meshlet (1..256; default 124).</summary>
    public int MaxTriangles { get; init; } = 124;

    /// <summary>
    /// How much meshoptimizer favours tight normal cones (better backface culling) over small bounds (0..1; default 0.25,
    /// meshoptimizer's recommendation when cone culling is used).
    /// </summary>
    public float ConeWeight { get; init; } = 0.25f;

    /// <summary>Primitives with fewer triangles get no meshlets (they gain nothing from culling; default 64).</summary>
    public int MinTriangles { get; init; } = 64;

    /// <summary>The options as cache-key text.</summary>
    internal string Key => string.Create(CultureInfo.InvariantCulture, $"v={MaxVertices};t={MaxTriangles};cone={ConeWeight:R};min={MinTriangles}");

    internal void Validate()
    {
        if (MaxVertices is < 3 or > 256) throw new ArgumentOutOfRangeException(nameof(MaxVertices), MaxVertices, "3..256");
        if (MaxTriangles is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(MaxTriangles), MaxTriangles, "1..256");
        if (!(ConeWeight >= 0 && ConeWeight <= 1)) throw new ArgumentOutOfRangeException(nameof(ConeWeight), ConeWeight, "0..1");
        if (MinTriangles < 0) throw new ArgumentOutOfRangeException(nameof(MinTriangles), MinTriangles, "0 or more");
    }
}

/// <summary>
/// One meshlet of the stream (the <c>YETI_meshlets</c> record, 48 bytes, std430-compatible): the bounding sphere, the
/// normal cone (axis, and meshoptimizer's cutoff for the sphere form of the test: the sine of the normals' spread; 1 or
/// more never culls), and the meshlet's ranges in the vertex and triangle arrays. The runtime's reader (<c>Yeti.Backend.MeshletRecord</c>) has the same layout.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MeshletRecord
{
    public Vector3 Center;
    public float Radius;
    public Vector3 ConeAxis;
    public float ConeCutoff;
    public uint VertexOffset;
    public uint TriangleOffset;
    public uint VertexCount;
    public uint TriangleCount;

    /// <summary>The record's size in bytes.</summary>
    public const int Size = 48;
}

/// <summary>
/// A mesh's meshlets: the records, the vertex array (indices of the mesh's vertices) and the triangle array (one
/// <c>uint</c> per triangle, its three corners as bytes 0–2: indices into the meshlet's own vertices).
/// </summary>
internal sealed record MeshletSet(MeshletRecord[] Meshlets, uint[] Vertices, uint[] Triangles)
{
    /// <summary>The triangles in all meshlets.</summary>
    public long TriangleCount => Triangles.LongLength;
}

/// <summary>
/// Builds meshlets with meshoptimizer v1.3 (D-077 A7): the triangles are reordered for the vertex cache
/// (<c>meshopt_optimizeVertexCache</c>), split into meshlets (<c>meshopt_buildMeshlets</c>, then
/// <c>meshopt_optimizeMeshlet</c> on each), and each gets its bounds (<c>meshopt_computeMeshletBounds</c>). The mesh's
/// vertex order is kept (meshlets index the vertex buffer the classic path draws), so vertex-fetch locality comes from
/// the meshlets' own vertex lists. Deterministic: the same mesh and options give the same bytes.
/// </summary>
internal static unsafe class MeshletBuilder
{
    /// <summary>Whether the native library is loadable and is the version this binding was written for.</summary>
    public static bool IsAvailable => NativeVersion == YetiMeshoptNative.ExpectedVersion;

    /// <summary>meshoptimizer's version (1030 for v1.3), or null when the native library is missing or of another ABI.</summary>
    public static int? NativeVersion
    {
        get
        {
            try
            {
                return YetiMeshoptNative.AbiVersion() == YetiMeshoptNative.Abi ? YetiMeshoptNative.Version() : null;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return null;
            }
        }
    }

    /// <summary>Builds the meshlets of a triangle list.</summary>
    /// <param name="positions">float3 positions, <paramref name="strideFloats"/> floats apart.</param>
    /// <param name="strideFloats">Floats from one position to the next (3 for packed positions).</param>
    /// <param name="vertexCount">The mesh's vertices.</param>
    /// <param name="indices">Triangle corners (a multiple of 3), each below <paramref name="vertexCount"/>.</param>
    /// <param name="options">Limits; null for the defaults.</param>
    /// <exception cref="InvalidDataException">An index is out of range, or the counts are malformed.</exception>
    /// <exception cref="DllNotFoundException">The native library isn't built (<see cref="IsAvailable"/>).</exception>
    public static MeshletSet Build(ReadOnlySpan<float> positions, int strideFloats, int vertexCount, ReadOnlySpan<uint> indices, MeshletOptions? options = null)
    {
        options ??= new MeshletOptions();
        options.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(strideFloats, 3);
        if (vertexCount <= 0 || (long)(vertexCount - 1) * strideFloats + 3 > positions.Length)
            throw new InvalidDataException($"the mesh claims {vertexCount} vertices, but has positions for fewer");
        if (indices.Length % 3 != 0) throw new InvalidDataException($"{indices.Length} triangle corners isn't a multiple of 3");
        if (indices.IsEmpty) return new MeshletSet([], [], []);
        if (!IsAvailable)
            throw new DllNotFoundException("yeti_meshopt (meshoptimizer v1.3) isn't built: run native/meshoptimizer/build.ps1 (Windows) or build.sh (Linux/macOS)");

        var optimized = new uint[indices.Length];
        var maxMeshlets = YetiMeshoptNative.BuildMeshletsBound(indices.Length, options.MaxVertices, options.MaxTriangles);
        Check(maxMeshlets);
        var meshlets = new YetiMeshoptNative.Meshlet[maxMeshlets];
        var meshletVertices = new uint[indices.Length];
        var meshletTriangles = new byte[indices.Length];
        long count;
        fixed (float* p = positions)
        fixed (uint* source = indices, ordered = optimized, mv = meshletVertices)
        fixed (byte* mt = meshletTriangles)
        fixed (YetiMeshoptNative.Meshlet* m = meshlets)
        {
            Check(YetiMeshoptNative.OptimizeVertexCache(ordered, source, indices.Length, vertexCount));
            count = YetiMeshoptNative.BuildMeshlets(m, meshlets.LongLength, mv, mt, ordered, optimized.Length, p, vertexCount,
                strideFloats * sizeof(float), options.MaxVertices, options.MaxTriangles, options.ConeWeight);
            Check(count);
        }

        var records = new MeshletRecord[count];
        long vertexTotal = 0, triangleTotal = 0;
        for (var i = 0; i < count; i++)
        {
            vertexTotal += meshlets[i].VertexCount;
            triangleTotal += meshlets[i].TriangleCount;
        }
        var vertices = new uint[vertexTotal];
        var triangles = new uint[triangleTotal];
        uint vertexAt = 0, triangleAt = 0;
        fixed (float* p = positions)
        fixed (uint* mv = meshletVertices)
        fixed (byte* mt = meshletTriangles)
        {
            for (var i = 0; i < count; i++)
            {
                var meshlet = meshlets[i];
                YetiMeshoptNative.Bounds b;
                Check(YetiMeshoptNative.MeshletBounds(&b, mv + meshlet.VertexOffset, (int)meshlet.VertexCount, mt + meshlet.TriangleOffset,
                    (int)meshlet.TriangleCount, p, vertexCount, strideFloats * sizeof(float)));
                records[i] = new MeshletRecord
                {
                    Center = new Vector3(b.CenterX, b.CenterY, b.CenterZ),
                    Radius = b.Radius,
                    ConeAxis = new Vector3(b.AxisX, b.AxisY, b.AxisZ),
                    ConeCutoff = b.Cutoff,
                    VertexOffset = vertexAt,
                    TriangleOffset = triangleAt,
                    VertexCount = meshlet.VertexCount,
                    TriangleCount = meshlet.TriangleCount,
                };
                for (var v = 0; v < meshlet.VertexCount; v++) vertices[vertexAt++] = mv[meshlet.VertexOffset + v];
                for (var t = 0; t < meshlet.TriangleCount; t++)
                {
                    var at = meshlet.TriangleOffset + t * 3;
                    triangles[triangleAt++] = mt[at] | (uint)mt[at + 1] << 8 | (uint)mt[at + 2] << 16;
                }
            }
        }
        return new MeshletSet(records, vertices, triangles);
    }

    private static void Check(long result)
    {
        if (result >= 0) return;
        throw new InvalidDataException(result switch
        {
            YetiMeshoptNative.ErrorIndex => "a triangle corner indexes past the mesh's vertices",
            YetiMeshoptNative.ErrorLimit => "meshlet limits outside meshoptimizer's (256 vertices, 512 triangles)",
            YetiMeshoptNative.ErrorCapacity => "meshlet output smaller than meshoptimizer's bound",
            _ => "malformed mesh counts",
        });
    }
}
