using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace Yeti.Tests.Shared;

/// <summary>
/// Test meshes for the meshlet builder and stream (D-077 A7): a wavy grid as positions and indices, and the same grid
/// as a minimal GLB (one mesh, one indexed primitive, one node with an optional translation and uniform scale).
/// Deterministic; no randomness.
/// </summary>
internal static class MeshletTestMeshes
{
    /// <summary>A grid of <paramref name="cells"/>² quads in XZ facing +Y, gently waved in Y (so meshlets aren't all coplanar).</summary>
    public static (float[] Positions, uint[] Indices) Grid(int cells, float wave = 0.05f)
    {
        var side = cells + 1;
        var positions = new float[side * side * 3];
        for (var z = 0; z < side; z++)
            for (var x = 0; x < side; x++)
            {
                var i = (z * side + x) * 3;
                positions[i] = x;
                positions[i + 1] = wave * MathF.Sin(x * 0.7f) * MathF.Cos(z * 0.5f);
                positions[i + 2] = z;
            }
        var indices = new uint[cells * cells * 6];
        var k = 0;
        for (var z = 0; z < cells; z++)
            for (var x = 0; x < cells; x++)
            {
                var a = (uint)(z * side + x);
                var b = a + 1;
                var c = a + (uint)side;
                var d = c + 1;
                // Counter-clockwise seen from +Y (glTF's front faces): a, c, b and b, c, d.
                indices[k++] = a; indices[k++] = c; indices[k++] = b;
                indices[k++] = b; indices[k++] = c; indices[k++] = d;
            }
        return (positions, indices);
    }

    /// <summary>The grid as a GLB: POSITION (float VEC3) and 16-bit indices in one BIN chunk.</summary>
    public static byte[] GridGlb(int cells, float translateX = 0, float scale = 1)
    {
        var (positions, indices) = Grid(cells);
        var vertexCount = positions.Length / 3;
        var positionBytes = positions.Length * 4;
        var indexBytes = indices.Length * 2;
        var bin = new byte[positionBytes + ((indexBytes + 3) & ~3)];
        for (var i = 0; i < positions.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(i * 4), positions[i]);
        for (var i = 0; i < indices.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(positionBytes + i * 2), (ushort)indices[i]);
        float minY = float.MaxValue, maxY = float.MinValue;
        for (var v = 0; v < vertexCount; v++)
        {
            minY = MathF.Min(minY, positions[v * 3 + 1]);
            maxY = MathF.Max(maxY, positions[v * 3 + 1]);
        }
        var node = new JsonObject { ["mesh"] = 0 };
        if (translateX != 0) node["translation"] = new JsonArray(translateX, 0f, 0f);
        if (scale != 1) node["scale"] = new JsonArray(scale, scale, scale);
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
            ["nodes"] = new JsonArray(node),
            ["meshes"] = new JsonArray(new JsonObject
            {
                ["primitives"] = new JsonArray(new JsonObject
                {
                    ["attributes"] = new JsonObject { ["POSITION"] = 0 },
                    ["indices"] = 1,
                }),
            }),
            ["accessors"] = new JsonArray(
                new JsonObject
                {
                    ["bufferView"] = 0, ["componentType"] = 5126, ["count"] = vertexCount, ["type"] = "VEC3",
                    ["min"] = new JsonArray(0f, minY, 0f), ["max"] = new JsonArray((float)cells, maxY, (float)cells),
                },
                new JsonObject { ["bufferView"] = 1, ["componentType"] = 5123, ["count"] = indices.Length, ["type"] = "SCALAR" }),
            ["bufferViews"] = new JsonArray(
                new JsonObject { ["buffer"] = 0, ["byteOffset"] = 0, ["byteLength"] = positionBytes },
                new JsonObject { ["buffer"] = 0, ["byteOffset"] = positionBytes, ["byteLength"] = indexBytes }),
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length }),
        };
        var json = Encoding.UTF8.GetBytes(root.ToJsonString());
        var jsonPadded = (json.Length + 3) & ~3;
        var glb = new byte[12 + 8 + jsonPadded + 8 + bin.Length];
        var s = glb.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], (uint)glb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], (uint)jsonPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], 0x4E4F534A);
        json.CopyTo(s[20..]);
        s.Slice(20 + json.Length, jsonPadded - json.Length).Fill((byte)' ');
        var chunk = s[(20 + jsonPadded)..];
        BinaryPrimitives.WriteUInt32LittleEndian(chunk, (uint)bin.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk[4..], 0x004E4942);
        bin.CopyTo(chunk[8..]);
        return glb;
    }
}
