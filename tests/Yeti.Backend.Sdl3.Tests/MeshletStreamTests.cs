using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Yeti.Assets;
using Yeti.Import;
using Yeti.Import.Meshlets;
using Yeti.Tests.Shared;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// D-077 A7: the model format's meshlet stream round-trips. <c>Yeti.Import</c>'s meshlet processor writes
/// <c>YETI_meshlets</c> into a GLB; the glTF importer (the SDL3 and native backends') attaches it to the loaded meshes,
/// moved by the node's baked world matrix. Models without the stream (every file before A7) load as before, and a stream
/// that doesn't match its primitive is ignored with a warning.
/// </summary>
public sealed class MeshletStreamTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yeti-meshlets-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static void RequireNative()
    {
        if (MeshletProcessor.IsAvailable) return;
        if (Environment.GetEnvironmentVariable("CI") is "true" or "1")
            Assert.Fail("yeti_meshopt native library missing in CI: native/meshoptimizer/build.* must run before the tests");
        Assert.Skip("yeti_meshopt isn't built here: run native/meshoptimizer/build.ps1 (Windows) or build.sh (Linux/macOS)");
    }

    private static byte[] WithMeshlets(byte[] glb) =>
        new MeshletProcessor().Process(new ImportContext("grid.glb", glb, ImportSettings.Default)).Product!;

    [Fact]
    public void Models_without_the_stream_load_without_meshlets()
    {
        var model = Load(MeshletTestMeshes.GridGlb(16));
        Assert.Null(model.Meshes[0].Meshlets);
        Assert.Null(model.Warnings);
        var robot = Sdl3Importers.LoadModel(Context(Path.Combine(RepoRoot(), "samples/Sandbox3D.Client/assets/robot.glb")), null).Model;
        Assert.All(robot.Meshes, m => Assert.Null(m.Meshlets));
    }

    [Fact]
    public void Imported_meshlets_reach_the_loaded_mesh()
    {
        RequireNative();
        var model = Load(WithMeshlets(MeshletTestMeshes.GridGlb(16)));
        var mesh = model.Meshes[0];
        var meshlets = Assert.IsType<MeshletData>(mesh.Meshlets);
        Assert.True(meshlets.Imported);
        Assert.Equal(64, meshlets.MaxVertices);
        Assert.Equal(124, meshlets.MaxTriangles);
        Assert.True(meshlets.Validate(mesh.VertexCount, out _));
        Assert.Equal(mesh.TriangleCount, meshlets.Triangles.Length);

        // Byte for byte what the builder makes (the importer's record is the writer's).
        var (positions, indices) = MeshletTestMeshes.Grid(16);
        var set = MeshletBuilder.Build(positions, 3, positions.Length / 3, indices);
        Assert.Equal(MemoryMarshal.AsBytes(set.Meshlets.AsSpan()).ToArray(), MemoryMarshal.AsBytes(meshlets.Meshlets.AsSpan()).ToArray());
        Assert.Equal(set.Vertices, meshlets.Vertices);
        Assert.Equal(set.Triangles, meshlets.Triangles);
    }

    [Fact]
    public void Bounds_follow_the_node_transform_baked_into_the_mesh()
    {
        RequireNative();
        var plain = Load(WithMeshlets(MeshletTestMeshes.GridGlb(16))).Meshes[0].Meshlets!;
        var moved = Load(WithMeshlets(MeshletTestMeshes.GridGlb(16, translateX: 5, scale: 2))).Meshes[0];
        var meshlets = moved.Meshlets!;
        for (var i = 0; i < plain.Meshlets.Length; i++)
        {
            var a = plain.Meshlets[i];
            var b = meshlets.Meshlets[i];
            Assert.True(Vector3.Distance(a.Center * 2 + new Vector3(5, 0, 0), b.Center) < 1e-4f);
            Assert.Equal(a.Radius * 2, b.Radius, 1e-4f);
            Assert.Equal(a.ConeCutoff, b.ConeCutoff); // uniform scale keeps the cones
            Assert.True(Vector3.Distance(a.ConeAxis, b.ConeAxis) < 1e-5f);
            // Every vertex (the importer baked the transform into the positions) is inside the moved sphere.
            for (var v = 0u; v < b.VertexCount; v++)
            {
                var k = (int)meshlets.Vertices[b.VertexOffset + v] * 3;
                var p = new Vector3(moved.Vertices![k], moved.Vertices[k + 1], moved.Vertices[k + 2]);
                Assert.True(Vector3.Distance(p, b.Center) <= b.Radius * 1.0001f + 1e-4f);
            }
        }
    }

    [Fact]
    public void Non_uniform_scale_turns_the_cones_off()
    {
        var data = new MeshletData([new MeshletRecord { Center = Vector3.One, Radius = 1, ConeAxis = Vector3.UnitY, ConeCutoff = 0.2f, VertexCount = 3, TriangleCount = 1 }],
            [0, 1, 2], [0x020100], 64, 124, imported: true);
        var squashed = data.Transformed(Matrix4x4.CreateScale(1, 3, 1));
        Assert.Equal(1f, squashed.Meshlets[0].ConeCutoff);
        Assert.Equal(3f, squashed.Meshlets[0].Radius);
        var mirrored = data.Transformed(Matrix4x4.CreateScale(-1, 1, 1));
        Assert.Equal(1f, mirrored.Meshlets[0].ConeCutoff);
        var turned = data.Transformed(Matrix4x4.CreateRotationZ(MathF.PI / 2));
        Assert.Equal(0.2f, turned.Meshlets[0].ConeCutoff);
        Assert.True(Vector3.Distance(-Vector3.UnitX, turned.Meshlets[0].ConeAxis) < 1e-5f);
    }

    [Fact]
    public void A_stream_that_does_not_match_its_primitive_is_ignored()
    {
        RequireNative();
        var glb = WithMeshlets(MeshletTestMeshes.GridGlb(16));
        var (root, bin) = GlbMeshlets.Read(glb);
        root["extensions"]!["YETI_meshlets"]!["primitives"]![0]!["vertexCount"] = 7;
        var model = Load(GlbMeshlets.Write(root, bin));
        Assert.Null(model.Meshes[0].Meshlets);
        Assert.Contains(model.Warnings!, w => w.Contains("YETI_meshlets", StringComparison.Ordinal));

        // A triangle naming a vertex its meshlet doesn't have: rejected by validation, never uploaded.
        var (root2, bin2) = GlbMeshlets.Read(glb);
        var view = root2["bufferViews"]![root2["extensions"]!["YETI_meshlets"]!["primitives"]![0]!["triangles"]!.GetValue<int>()]!;
        bin2[view["byteOffset"]!.GetValue<int>()] = 200;
        var bad = Load(GlbMeshlets.Write(root2, bin2));
        Assert.Null(bad.Meshes[0].Meshlets);

        // An unknown version: ignored as a whole.
        var (root3, bin3) = GlbMeshlets.Read(glb);
        root3["extensions"]!["YETI_meshlets"]!["version"] = 99;
        Assert.Null(Load(GlbMeshlets.Write(root3, bin3)).Meshes[0].Meshlets);
    }

    private ModelData Load(byte[] glb)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".glb");
        File.WriteAllBytes(path, glb);
        return Sdl3Importers.LoadModel(Context(path), null).Model;
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Yeti.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("repo root not found");
    }

    /// <summary>An asset load context for a file on disk (its constructor is internal to Yeti.Core).</summary>
    private static AssetLoadContext Context(string path) =>
        (AssetLoadContext)Activator.CreateInstance(typeof(AssetLoadContext), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [Path.GetFullPath(path), false, null, null], null)!;
}
