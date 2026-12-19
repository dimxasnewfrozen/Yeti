using System.Globalization;
using System.Numerics;
using System.Text;
using Yeti.Testing;

namespace Yeti.Physics3D.Tests;

/// <summary>
/// The <see cref="CollisionMesh"/> loader on malformed and hostile files: every one fails quickly with "isn't a
/// readable model" instead of hanging, exhausting memory, producing non-finite geometry or reading files outside the
/// asset folder (M15 review).
/// </summary>
public class MeshLoaderSafetyTests
{
    private static TestApp NewApp(Physics3DConfig? config = null) =>
        TestApp.Create(app => app.AddPlugin(new Physics3DPlugin(config)));

    private static Exception LoadFails(TestApp t, string path)
    {
        var e = Assert.ThrowsAny<Exception>(() => CollisionMesh.LoadNow(t.Assets, path));
        var all = Messages(e);
        Assert.Contains("isn't a readable model", all);
        return e;
    }

    private static string Messages(Exception e)
    {
        var text = new StringBuilder();
        for (var x = e; x != null; x = x.InnerException) text.Append(x.Message).Append(" | ");
        return text.ToString();
    }

    private static CollisionMeshData Data(TestApp t, CollisionMesh mesh)
    {
        Assert.True(t.Assets.TryGet<CollisionMeshData>(mesh.Id, out var data));
        return data;
    }

    // A quad's four positions (48 bytes) and two triangles' 16-bit indices (12 bytes).
    private static byte[] QuadBin(float x0 = -1)
    {
        var bin = new byte[60];
        float[] p = [x0, 0, -1, 1, 0, -1, 1, 0, 1, -1, 0, 1];
        for (var i = 0; i < p.Length; i++) BitConverter.TryWriteBytes(bin.AsSpan(i * 4), p[i]);
        ushort[] idx = [0, 3, 2, 0, 2, 1];
        for (var i = 0; i < idx.Length; i++) BitConverter.TryWriteBytes(bin.AsSpan(48 + i * 2), idx[i]);
        return bin;
    }

    private static string DataUri(byte[] bin) => "data:application/octet-stream;base64," + Convert.ToBase64String(bin);

    /// <summary>A glTF of the quad; the parts can be swapped for broken ones.</summary>
    private static string Gltf(string? uri = null, string? nodes = null, string? scenes = null, int positionCount = 4,
        int indexCount = 6, string? positionView = null, int indexType = 5123)
    {
        uri ??= DataUri(QuadBin());
        nodes ??= """[ { "mesh": 0 } ]""";
        scenes ??= """[ { "nodes": [0] } ]""";
        positionView ??= """{ "buffer": 0, "byteOffset": 0, "byteLength": 48 }""";
        return $$"""
            { "asset": { "version": "2.0" }, "scene": 0, "scenes": {{scenes}}, "nodes": {{nodes}},
              "buffers": [ { "byteLength": 60, "uri": "{{uri.Replace("\\", "\\\\")}}" } ],
              "bufferViews": [ {{positionView}}, { "buffer": 0, "byteOffset": 48, "byteLength": 12 } ],
              "accessors": [ { "bufferView": 0, "componentType": 5126, "count": {{positionCount}}, "type": "VEC3" },
                             { "bufferView": 1, "componentType": {{indexType}}, "count": {{indexCount}}, "type": "SCALAR" } ],
              "meshes": [ { "primitives": [ { "attributes": { "POSITION": 0 }, "indices": 1 } ] } ] }
            """;
    }

    [Fact]
    public void The_well_formed_quad_loads()
    {
        using var t = NewApp();
        t.Files.Write("quad.gltf", Gltf());
        Assert.Equal(2, Data(t, CollisionMesh.LoadNow(t.Assets, "quad.gltf")).TriangleCount);
    }

    // ---------------------------------------------------------------- budgets

    [Fact]
    public void A_shared_node_DAG_bomb_stops_at_the_node_visit_budget()
    {
        using var t = NewApp();
        // Node i has node i+1 as both children: 2^40 instances of the mesh at the bottom from 41 nodes.
        var nodes = new StringBuilder("[");
        for (var i = 0; i < 40; i++) nodes.Append(CultureInfo.InvariantCulture, $$"""{ "children": [{{i + 1}}, {{i + 1}}] },""");
        nodes.Append("""{ "mesh": 0 } ]""");
        t.Files.Write("bomb.gltf", Gltf(nodes: nodes.ToString()));
        var e = LoadFails(t, "bomb.gltf");
        Assert.Contains("CollisionMeshMax", Messages(e)); // node visits, or vertices first: either budget names itself
    }

    [Fact]
    public void A_DAG_of_empty_nodes_alone_is_bounded_too()
    {
        using var t = NewApp(new Physics3DConfig { CollisionMeshMaxNodeVisits = 1000 });
        var nodes = new StringBuilder("[");
        for (var i = 0; i < 60; i++) nodes.Append(CultureInfo.InvariantCulture, $$"""{ "children": [{{i + 1}}, {{i + 1}}, {{i + 1}}] },""");
        nodes.Append("""{ } ]""");
        t.Files.Write("bomb.gltf", Gltf(nodes: nodes.ToString(), scenes: """[ { "nodes": [0] } ]"""));
        Assert.Contains("CollisionMeshMaxNodeVisits", Messages(LoadFails(t, "bomb.gltf")));
    }

    [Theory]
    [InlineData(2_000_000_000, 6)] // over the vertex budget: refused before allocating
    [InlineData(1_000_000, 6)]     // under the budget but past the buffer view's end
    [InlineData(4, 2_000_000_000)] // an index count over the triangle budget
    [InlineData(4, 1_000_000)]     // indices past the view's end
    [InlineData(-1, 6)]
    public void A_huge_or_out_of_range_accessor_count_fails_before_allocating(int positions, int indices)
    {
        using var t = NewApp();
        t.Files.Write("huge.gltf", Gltf(positionCount: positions, indexCount: indices));
        var before = GC.GetAllocatedBytesForCurrentThread();
        LoadFails(t, "huge.gltf");
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 16_000_000, "the counts were allocated");
    }

    [Fact]
    public void A_byte_stride_smaller_than_the_element_or_a_view_offset_past_the_buffer_fails()
    {
        using var t = NewApp();
        t.Files.Write("stride.gltf", Gltf(positionView: """{ "buffer": 0, "byteOffset": 0, "byteLength": 48, "byteStride": 4 }"""));
        LoadFails(t, "stride.gltf");
        t.Files.Write("offset.gltf", Gltf(positionView: """{ "buffer": 0, "byteOffset": 2147483000, "byteLength": 48 }"""));
        LoadFails(t, "offset.gltf");
    }

    [Fact]
    public void The_vertex_and_triangle_budgets_are_settings()
    {
        using (var t = NewApp(new Physics3DConfig { CollisionMeshMaxVertices = 3 }))
        {
            t.Files.Write("quad.gltf", Gltf());
            Assert.Contains("CollisionMeshMaxVertices", Messages(LoadFails(t, "quad.gltf")));
            t.Files.Write("quad.obj", "v 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nf 1 2 3 4\n");
            Assert.Contains("CollisionMeshMaxVertices", Messages(LoadFails(t, "quad.obj")));
        }
        using (var t = NewApp(new Physics3DConfig { CollisionMeshMaxTriangles = 1 }))
        {
            t.Files.Write("quad.gltf", Gltf());
            Assert.Contains("CollisionMeshMaxTriangles", Messages(LoadFails(t, "quad.gltf")));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => new Physics3DPlugin(new Physics3DConfig { CollisionMeshMaxNodeVisits = 0 }));
    }

    // ---------------------------------------------------------------- non-finite vertices

    [Theory]
    [InlineData("v NaN 0 0")]
    [InlineData("v 0 Infinity 0")]
    [InlineData("v 0 0 -Infinity")]
    [InlineData("v 1e39 0 0")] // overflows float
    public void Obj_refuses_non_finite_vertices(string line)
    {
        using var t = NewApp();
        t.Files.Write("bad.obj", $"v 0 0 0\nv 1 0 0\n{line}\nf 1 2 3\n");
        Assert.Contains("finite", Messages(LoadFails(t, "bad.obj")));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Gltf_refuses_non_finite_positions(float x)
    {
        using var t = NewApp();
        t.Files.Write("bad.gltf", Gltf(uri: DataUri(QuadBin(x))));
        Assert.Contains("finite", Messages(LoadFails(t, "bad.gltf")));
    }

    [Fact]
    public void Gltf_refuses_positions_a_node_transform_overflows()
    {
        using var t = NewApp();
        t.Files.Write("big.gltf", Gltf(nodes: """[ { "mesh": 0, "scale": [3e38, 3e38, 3e38], "translation": [3e38, 0, 0] } ]"""));
        Assert.Contains("finite", Messages(LoadFails(t, "big.gltf")));
    }

    [Fact]
    public void CollisionMeshData_refuses_non_finite_vertices()
    {
        var e = Assert.Throws<ArgumentException>(() => new CollisionMeshData([Vector3.Zero, new Vector3(float.NaN, 0, 0)], []));
        Assert.Contains("finite", e.Message);
        Assert.Throws<ArgumentException>(() => new CollisionMeshData([new Vector3(0, float.NegativeInfinity, 0)], []));
    }

    // ---------------------------------------------------------------- out-of-range indices

    [Theory]
    [InlineData("f 1 2 9")]
    [InlineData("f 0 1 2")]
    [InlineData("f 1 2 -9")]
    [InlineData("f 1 2 99999999999")] // past int: formerly an OverflowException that escaped the message
    [InlineData("f 1 2 x")]
    public void Obj_refuses_out_of_range_face_indices(string face)
    {
        using var t = NewApp();
        t.Files.Write("bad.obj", $"v 0 0 0\nv 1 0 0\nv 0 1 0\n{face}\n");
        LoadFails(t, "bad.obj");
    }

    [Theory]
    [InlineData(9L, 5123)]
    [InlineData(0xFFFFFFFFL, 5125)] // past int: formerly a checked-cast OverflowException
    public void Gltf_refuses_out_of_range_indices(long index, int type)
    {
        using var t = NewApp();
        var bin = QuadBin();
        if (type == 5125)
        {
            Array.Resize(ref bin, 48 + 12);
            BitConverter.TryWriteBytes(bin.AsSpan(48), 0u);
            BitConverter.TryWriteBytes(bin.AsSpan(52), 1u);
            BitConverter.TryWriteBytes(bin.AsSpan(56), (uint)index);
        }
        else BitConverter.TryWriteBytes(bin.AsSpan(48 + 4), (ushort)index);
        t.Files.Write("bad.gltf", Gltf(uri: DataUri(bin), indexCount: type == 5125 ? 3 : 6, indexType: type));
        Assert.Contains("out of range", Messages(LoadFails(t, "bad.gltf")));
    }

    [Theory]
    [InlineData("""[ { "mesh": 7 } ]""", null)]
    [InlineData("""[ { "children": [42] } ]""", null)]
    [InlineData(null, """[ { "nodes": [5] } ]""")]
    [InlineData("""[ { "mesh": 0, "rotation": [0] } ]""", null)]
    public void Gltf_refuses_out_of_range_node_mesh_and_scene_references(string? nodes, string? scenes)
    {
        using var t = NewApp();
        t.Files.Write("bad.gltf", Gltf(nodes: nodes, scenes: scenes));
        LoadFails(t, "bad.gltf");
    }

    [Fact]
    public void Number_overflow_in_the_json_is_a_readable_model_error()
    {
        using var t = NewApp();
        t.Files.Write("bad.gltf", Gltf().Replace("\"count\": 4,", "\"count\": 30000000000,"));
        LoadFails(t, "bad.gltf");
    }

    // ---------------------------------------------------------------- buffer URIs

    [Theory]
    [InlineData("../outside.bin")]
    [InlineData("../../outside.bin")]
    [InlineData("%2E%2E/outside.bin")]
    [InlineData("C:/outside.bin")]
    [InlineData("/outside.bin")]
    [InlineData(@"\\server\share\outside.bin")]
    [InlineData("file:///C:/outside.bin")]
    [InlineData("http://example.invalid/outside.bin")]
    public void A_buffer_uri_leaving_the_asset_folder_is_refused(string uri)
    {
        using var t = NewApp();
        var outside = Path.GetFullPath(Path.Combine(t.Files.Root, "..", "outside.bin"));
        t.Files.Write(outside, QuadBin()); // exists in the provider, so only the check stops it
        t.Files.Write("quad.gltf", Gltf(uri: uri));
        var reads = t.Files.ReadCount;
        LoadFails(t, "quad.gltf");
        Assert.Equal(reads + 1, t.Files.ReadCount); // the .gltf only
    }

    [Fact]
    public void A_relative_buffer_uri_inside_the_asset_folder_still_loads_with_dotdot()
    {
        using var t = NewApp();
        t.Files.Write("shared/quad bin.bin", QuadBin());
        t.Files.Write("models/quad.gltf", Gltf(uri: "../shared/quad%20bin.bin"));
        Assert.Equal(2, Data(t, CollisionMesh.LoadNow(t.Assets, "models/quad.gltf")).TriangleCount);
        t.Files.Write("models/sub/quad.gltf", Gltf(uri: "../../shared/quad%20bin.bin"));
        Assert.Equal(2, Data(t, CollisionMesh.LoadNow(t.Assets, "models/sub/quad.gltf")).TriangleCount);
    }
}
