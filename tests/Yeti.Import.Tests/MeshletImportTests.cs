using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SharpGLTF.Schema2;
using Xunit;
using Yeti.Import.Meshlets;
using Yeti.Tests.Shared;

namespace Yeti.Import.Tests;

/// <summary>
/// D-077 A7: meshlets at import with meshoptimizer v1.3 (<c>yeti_meshopt</c>): the binding (version, counts, limits,
/// errors), the meshlets' coverage and bounds, determinism, and the <c>YETI_meshlets</c> stream in a GLB (still valid
/// glTF to an independent reader, SharpGLTF).
/// </summary>
public class MeshletImportTests
{
    /// <summary>
    /// The native library is built from source (native/meshoptimizer/build.*), not committed. Locally these tests skip when
    /// it hasn't been built; in CI (CI=true), where the build step makes it, a missing library is a failure.
    /// </summary>
    private static void RequireNative()
    {
        if (MeshletBuilder.IsAvailable) return;
        if (Environment.GetEnvironmentVariable("CI") is "true" or "1")
            Assert.Fail("yeti_meshopt native library missing in CI: native/meshoptimizer/build.* must run before the tests");
        Assert.Skip("yeti_meshopt isn't built here: run native/meshoptimizer/build.ps1 (Windows) or build.sh (Linux/macOS)");
    }

    [Fact]
    public void Native_library_is_meshoptimizer_1_3()
    {
        RequireNative();
        Assert.Equal(1030, MeshletBuilder.NativeVersion);
    }

    [Fact]
    public void Meshlets_cover_every_triangle_once_within_the_limits()
    {
        RequireNative();
        var (positions, indices) = MeshletTestMeshes.Grid(40);
        var options = new MeshletOptions();
        var set = MeshletBuilder.Build(positions, 3, positions.Length / 3, indices, options);

        Assert.NotEmpty(set.Meshlets);
        Assert.Equal(indices.Length / 3, set.TriangleCount);
        var expected = new HashSet<(uint, uint, uint)>();
        for (var t = 0; t < indices.Length; t += 3) expected.Add(Canonical(indices[t], indices[t + 1], indices[t + 2]));
        var seen = new HashSet<(uint, uint, uint)>();
        uint vertexAt = 0, triangleAt = 0;
        foreach (var m in set.Meshlets)
        {
            Assert.InRange(m.VertexCount, 3u, (uint)options.MaxVertices);
            Assert.InRange(m.TriangleCount, 1u, (uint)options.MaxTriangles);
            Assert.Equal(vertexAt, m.VertexOffset); // packed in order
            Assert.Equal(triangleAt, m.TriangleOffset);
            vertexAt += m.VertexCount;
            triangleAt += m.TriangleCount;
            for (var t = 0u; t < m.TriangleCount; t++)
            {
                var packed = set.Triangles[m.TriangleOffset + t];
                Assert.Equal(0u, packed >> 24);
                uint a = packed & 0xFF, b = packed >> 8 & 0xFF, c = packed >> 16 & 0xFF;
                Assert.True(a < m.VertexCount && b < m.VertexCount && c < m.VertexCount);
                // The winding is kept (a rotation of the source triangle), so backface culling and cones agree with it.
                Assert.True(seen.Add(Canonical(set.Vertices[m.VertexOffset + a], set.Vertices[m.VertexOffset + b], set.Vertices[m.VertexOffset + c])));
            }
        }
        Assert.Equal((uint)set.Vertices.Length, vertexAt);
        Assert.True(expected.SetEquals(seen));
    }

    [Fact]
    public void Bounding_spheres_contain_their_vertices_and_cones_face_the_surface()
    {
        RequireNative();
        var (positions, indices) = MeshletTestMeshes.Grid(24);
        var set = MeshletBuilder.Build(positions, 3, positions.Length / 3, indices);
        foreach (var m in set.Meshlets)
        {
            for (var v = 0u; v < m.VertexCount; v++)
            {
                var i = (int)set.Vertices[m.VertexOffset + v] * 3;
                var p = new Vector3(positions[i], positions[i + 1], positions[i + 2]);
                Assert.True(Vector3.Distance(p, m.Center) <= m.Radius * 1.0001f + 1e-5f);
            }
            // A nearly flat patch facing +Y: a tight cone around +Y.
            Assert.True(m.ConeCutoff is >= 0f and < 0.5f, $"cutoff {m.ConeCutoff}"); // meshoptimizer stores sin(half-angle) for the test
            Assert.True(Vector3.Dot(m.ConeAxis, Vector3.UnitY) > 0.99f, $"axis {m.ConeAxis}");
            // meshoptimizer's sphere form of the cone test: a camera below sees only back faces (culled), one above doesn't.
            Assert.True(ConeCulls(m, m.Center - new Vector3(0, 20, 0)));
            Assert.False(ConeCulls(m, m.Center + new Vector3(0, 20, 0)));
        }
    }

    [Fact]
    public void Building_is_deterministic()
    {
        RequireNative();
        var (positions, indices) = MeshletTestMeshes.Grid(32);
        var a = MeshletBuilder.Build(positions, 3, positions.Length / 3, indices);
        var b = MeshletBuilder.Build(positions, 3, positions.Length / 3, indices);
        Assert.Equal(MemoryMarshal.AsBytes(a.Meshlets.AsSpan()).ToArray(), MemoryMarshal.AsBytes(b.Meshlets.AsSpan()).ToArray());
        Assert.Equal(a.Vertices, b.Vertices);
        Assert.Equal(a.Triangles, b.Triangles);
    }

    [Fact]
    public void Bad_input_is_rejected_before_the_native_code()
    {
        RequireNative();
        var (positions, indices) = MeshletTestMeshes.Grid(4);
        var bad = (uint[])indices.Clone();
        bad[5] = 9999;
        Assert.Throws<InvalidDataException>(() => MeshletBuilder.Build(positions, 3, positions.Length / 3, bad));
        Assert.Throws<InvalidDataException>(() => MeshletBuilder.Build(positions, 3, positions.Length / 3, indices.AsSpan(0, 4)));
        Assert.Throws<ArgumentOutOfRangeException>(() => MeshletBuilder.Build(positions, 3, positions.Length / 3, indices, new MeshletOptions { MaxVertices = 300 }));
        Assert.Throws<InvalidDataException>(() => MeshletBuilder.Build(positions, 3, positions.Length / 3 + 1, indices));
    }

    [Fact]
    public void Glb_gains_a_meshlet_stream_that_glTF_readers_ignore()
    {
        RequireNative();
        var source = MeshletTestMeshes.GridGlb(20);
        var result = new MeshletProcessor().Process(new ImportContext("grid.glb", source, ImportSettings.Default));
        Assert.NotNull(result.Product);

        // Still valid glTF: SharpGLTF validates it, and the mesh is unchanged.
        var model = ModelRoot.ParseGLB(result.Product);
        Assert.Single(model.LogicalMeshes);
        Assert.Equal(20 * 20 * 6, model.LogicalMeshes[0].Primitives[0].GetIndices().Count);

        var (root, bin) = GlbMeshlets.Read(result.Product);
        Assert.Contains("YETI_meshlets", root["extensionsUsed"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.Null(root["extensionsRequired"]);
        var ext = root["extensions"]!["YETI_meshlets"]!;
        Assert.Equal(1, ext["version"]!.GetValue<int>());
        var entry = ext["primitives"]!.AsArray().Single()!;
        Assert.Equal(0, entry["mesh"]!.GetValue<int>());
        Assert.Equal(0, entry["primitive"]!.GetValue<int>());
        Assert.Equal(21 * 21, entry["vertexCount"]!.GetValue<int>());
        Assert.Equal(20 * 20 * 6, entry["indexCount"]!.GetValue<int>());

        // The stream is exactly what the builder makes for the same mesh.
        var (positions, indices) = MeshletTestMeshes.Grid(20);
        var set = MeshletBuilder.Build(positions, 3, positions.Length / 3, indices);
        Assert.Equal(set.Meshlets.Length, entry["meshletCount"]!.GetValue<int>());
        Assert.Equal(MemoryMarshal.AsBytes(set.Meshlets.AsSpan()).ToArray(), View(root, bin, entry["meshlets"]!.GetValue<int>()));
        Assert.Equal(MemoryMarshal.AsBytes(set.Vertices.AsSpan()).ToArray(), View(root, bin, entry["vertices"]!.GetValue<int>()));
        Assert.Equal(MemoryMarshal.AsBytes(set.Triangles.AsSpan()).ToArray(), View(root, bin, entry["triangles"]!.GetValue<int>()));
    }

    [Fact]
    public void Small_models_and_models_with_the_stream_ship_as_they_are()
    {
        RequireNative();
        var processor = new MeshletProcessor();
        var small = processor.Process(new ImportContext("small.glb", MeshletTestMeshes.GridGlb(4), ImportSettings.Default)); // 32 triangles
        Assert.Null(small.Product);
        var once = processor.Process(new ImportContext("grid.glb", MeshletTestMeshes.GridGlb(12), ImportSettings.Default)).Product!;
        Assert.Throws<InvalidDataException>(() => processor.Process(new ImportContext("grid.glb.glb", once, ImportSettings.Default)));
    }

    /// <summary>The grid GLB with its JSON changed by <paramref name="change"/>.</summary>
    private static byte[] Malformed(Action<JsonObject> change)
    {
        var (root, bin) = GlbMeshlets.Read(MeshletTestMeshes.GridGlb(20));
        change(root);
        return GlbMeshlets.Write(root, bin);
    }

    /// <summary>M23a review: wrong-typed JSON values are the file's fault, reported as such (no crash of yeti-import).</summary>
    [Theory]
    [InlineData("count")]
    [InlineData("mode")]
    [InlineData("mesh")]
    [InlineData("attributes")]
    [InlineData("stride type")]
    public void Wrong_typed_json_values_are_invalid_data(string what)
    {
        var glb = Malformed(root =>
        {
            switch (what)
            {
                case "count": root["accessors"]![0]!["count"] = "many"; break;
                case "mode": root["meshes"]![0]!["primitives"]![0]!["mode"] = "triangles"; break;
                case "mesh": root["meshes"]![0] = 5; break;
                case "attributes": root["meshes"]![0]!["primitives"]![0]!["attributes"] = new JsonArray(0); break;
                default: root["bufferViews"]![0]!["byteStride"] = new JsonArray(12); break;
            }
        });
        var e = Assert.Throws<InvalidDataException>(() => GlbMeshlets.Embed(glb, new MeshletOptions(), null, out _));
        Assert.Contains("malformed", e.Message, StringComparison.Ordinal);
    }

    /// <summary>A stride below one element (or not positive) is refused for that primitive, with a warning, before any read.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-12)]
    [InlineData(4)]
    public void Invalid_strides_leave_the_primitive_without_meshlets(int stride)
    {
        var glb = Malformed(root => root["bufferViews"]![0]!["byteStride"] = stride);
        var warnings = new List<string>();
        Assert.Null(GlbMeshlets.Embed(glb, new MeshletOptions(), warnings, out _));
        Assert.Contains(warnings, w => w.Contains("invalid byteStride", StringComparison.Ordinal));
        var negative = Malformed(root => root["accessors"]![0]!["count"] = -3);
        warnings.Clear();
        Assert.Null(GlbMeshlets.Embed(negative, new MeshletOptions(), warnings, out _));
        Assert.Contains(warnings, w => w.Contains("negative count", StringComparison.Ordinal));
    }

    /// <summary>yeti-import reports the malformed model and still imports the rest of the folder.</summary>
    [Fact]
    public void Publishing_reports_a_malformed_glb_and_imports_the_rest()
    {
        RequireNative();
        var dir = Directory.CreateTempSubdirectory("yeti-import-malformed-").FullName;
        try
        {
            var assets = Path.Combine(dir, "assets");
            Directory.CreateDirectory(assets);
            File.WriteAllBytes(Path.Combine(assets, "broken.glb"), Malformed(root => root["accessors"]![0]!["count"] = "many"));
            File.WriteAllBytes(Path.Combine(assets, "grid.glb"), MeshletTestMeshes.GridGlb(20));
            var output = new StringWriter();
            var error = new StringWriter();

            var exit = Yeti.Import.Tool.ImportTool.Run([assets, "--cache", Path.Combine(dir, "cache")], output, error);

            Assert.Equal(1, exit); // the publish fails, naming the one asset
            Assert.Contains("broken.glb", error.ToString(), StringComparison.Ordinal);
            Assert.Contains("malformed", error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("grid.glb", error.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(assets, "broken.glb"))); // left as it was
            Assert.False(File.Exists(Path.Combine(assets, "grid.glb"))); // the other model was imported: replaced by its product
            var product = Directory.GetFiles(assets, "grid*.glb").Single();
            Assert.NotNull(GlbMeshlets.Read(File.ReadAllBytes(product)).Root["extensions"]?["YETI_meshlets"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Cache_key_names_the_version_and_the_options()
    {
        var a = new MeshletProcessor().CacheKey;
        var b = new MeshletProcessor(new MeshletOptions { MaxTriangles = 64 }).CacheKey;
        Assert.StartsWith("meshlets/1;format=1;", a);
        Assert.NotEqual(a, b);
    }

    private static byte[] View(JsonNode root, byte[] bin, int view)
    {
        var v = root["bufferViews"]![view]!;
        return bin.AsSpan(v["byteOffset"]!.GetValue<int>(), v["byteLength"]!.GetValue<int>()).ToArray();
    }

    private static bool ConeCulls(MeshletRecord m, Vector3 camera)
    {
        var d = m.Center - camera;
        return Vector3.Dot(d, m.ConeAxis) >= m.ConeCutoff * d.Length() + m.Radius;
    }

    private static (uint, uint, uint) Canonical(uint a, uint b, uint c) =>
        a <= b && a <= c ? (a, b, c) : b <= a && b <= c ? (b, c, a) : (c, a, b);
}
