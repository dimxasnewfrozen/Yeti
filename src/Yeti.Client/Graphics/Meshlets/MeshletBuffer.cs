using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The meshlet buffer of a mesh (M23 A7, D-077; yeti_meshlet.glsl): one storage buffer, so one heap slot, holding a header,
/// the meshlet records, the meshlets' vertex indices and triangles, and the vertex attributes the mesh shader fetches
/// (positions, normals, texture coordinates, colours, tangents), and for the compute fallback the meshlets' triangles as
/// mesh indices. The vertex buffers the classic path draws stay as they are.
/// </summary>
internal static class MeshletBuffer
{
    /// <summary>Header words.</summary>
    public const int HeaderWords = 16;

    /// <summary>Header slots: the meshlet count, then word offsets of each array (<see cref="None"/>: absent), then the vertex count.</summary>
    public const int Count = 0, Records = 1, VertexIndices = 2, Triangles = 3, Positions = 4, Normals = 5, TexCoords = 6, Colors = 7, Tangents = 8,
        VertexCount = 9, MeshIndices = 10;

    /// <summary>An absent stream's offset.</summary>
    public const uint None = uint.MaxValue;

    /// <summary>Words per meshlet record.</summary>
    public const int RecordWords = MeshletRecord.Size / 4;

    /// <summary>
    /// The buffer's words for <paramref name="mesh"/> and <paramref name="meshlets"/>. With <paramref name="meshIndices"/>,
    /// each meshlet's triangles are also written as mesh vertex indices (3 per triangle, from the meshlet's triangle offset
    /// × 3), which the compute fallback's indexed indirect draws read (<see cref="MeshIndices"/>).
    /// </summary>
    public static uint[] Build(MeshData mesh, MeshletData meshlets, bool meshIndices)
    {
        var n = mesh.VertexCount;
        var positions = mesh.Vertices ?? throw new ArgumentException("A meshlet mesh needs positions.", nameof(mesh));
        var words = HeaderWords + meshlets.Meshlets.Length * RecordWords + meshlets.Vertices.Length + meshlets.Triangles.Length + n * 3
            + (mesh.Normals != null ? n * 3 : 0) + (mesh.TexCoords != null ? n * 2 : 0) + (mesh.Colors != null ? n : 0) + (mesh.Tangents != null ? n * 4 : 0)
            + (meshIndices ? meshlets.Triangles.Length * 3 : 0);
        var data = new uint[words];
        var at = HeaderWords;
        data[Count] = (uint)meshlets.Meshlets.Length;
        data[VertexCount] = (uint)n;
        for (var k = Positions; k <= Tangents; k++) data[k] = None;
        data[MeshIndices] = None;

        data[Records] = (uint)at;
        MemoryMarshal.Cast<MeshletRecord, uint>(meshlets.Meshlets.AsSpan()).CopyTo(data.AsSpan(at));
        at += meshlets.Meshlets.Length * RecordWords;
        data[VertexIndices] = (uint)at;
        meshlets.Vertices.CopyTo(data.AsSpan(at));
        at += meshlets.Vertices.Length;
        data[Triangles] = (uint)at;
        meshlets.Triangles.CopyTo(data.AsSpan(at));
        at += meshlets.Triangles.Length;
        at = Floats(data, at, Positions, positions, n * 3);
        if (mesh.Normals != null) at = Floats(data, at, Normals, mesh.Normals, n * 3);
        if (mesh.TexCoords != null) at = Floats(data, at, TexCoords, mesh.TexCoords, n * 2);
        if (mesh.Colors != null)
        {
            data[Colors] = (uint)at;
            MemoryMarshal.Cast<byte, uint>(mesh.Colors.AsSpan(0, n * 4)).CopyTo(data.AsSpan(at));
            at += n;
        }
        if (mesh.Tangents != null) at = Floats(data, at, Tangents, mesh.Tangents, n * 4);
        if (meshIndices)
        {
            data[MeshIndices] = (uint)at;
            foreach (var m in meshlets.Meshlets)
            {
                for (var t = 0u; t < m.TriangleCount; t++)
                {
                    var packed = meshlets.Triangles[m.TriangleOffset + t];
                    var base3 = at + (int)(m.TriangleOffset + t) * 3;
                    data[base3] = meshlets.Vertices[m.VertexOffset + (packed & 0xFF)];
                    data[base3 + 1] = meshlets.Vertices[m.VertexOffset + (packed >> 8 & 0xFF)];
                    data[base3 + 2] = meshlets.Vertices[m.VertexOffset + (packed >> 16 & 0xFF)];
                }
            }
            at += meshlets.Triangles.Length * 3;
        }
        return data;
    }

    private static int Floats(uint[] data, int at, int slot, float[] values, int count)
    {
        data[slot] = (uint)at;
        MemoryMarshal.Cast<float, uint>(values.AsSpan(0, count)).CopyTo(data.AsSpan(at));
        return at + count;
    }
}
