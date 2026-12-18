using System.Numerics;
using System.Text;
using System.Text.Json;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Physics3D.Tests;

/// <summary>ConvexHull and Mesh colliders on <see cref="CollisionMesh"/> assets read from OBJ, glTF and GLB, headlessly.</summary>
public class MeshColliderTests
{
    // A 20 x 20 floor at y = 0, its two triangles counter-clockwise seen from above (facing +Y).
    private const string FloorObj = """
        # floor
        v -10 0 -10
        v 10 0 -10
        v 10 0 10
        v -10 0 10
        f 1 4 3
        f 1/1/1 3/3/1 2/2/1
        """;

    // A unit cube spanning 0..1 on each axis (its center is (0.5, 0.5, 0.5), not the origin); points only.
    private const string CubeObj = """
        v 0 0 0
        v 1 0 0
        v 0 1 0
        v 1 1 0
        v 0 0 1
        v 1 0 1
        v 0 1 1
        v 1 1 1
        """;

    private static TestApp NewApp(Physics3DConfig? config = null) =>
        TestApp.Create(app => app.AddPlugin(new Physics3DPlugin(config)));

    private static PhysicsWorld3D Physics(TestApp t) => t.Get<PhysicsWorld3D>();

    private static Entity Body(TestApp t, Vector3 position, RigidBody3D body, Collider3D collider) =>
        t.World.CreateEntity(new Transform3D(position), body, collider);

    private static Entity Floor(TestApp t, string path = "floor.obj")
    {
        t.Files.Write(path, FloorObj);
        return Body(t, Vector3.Zero, RigidBody3D.Static, Collider3D.TriangleMesh(CollisionMesh.LoadNow(t.Assets, path)));
    }

    // ---------------------------------------------------------------- readers

    [Fact]
    public void Obj_reads_vertices_and_fan_triangulates_faces()
    {
        using var t = NewApp();
        t.Files.Write("quad.obj", "v 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nvn 0 0 1\nf -4 -3 -2 -1\n");
        var mesh = CollisionMesh.LoadNow(t.Assets, "quad.obj");
        Assert.True(t.Assets.TryGet<CollisionMeshData>(mesh.Id, out var data));
        Assert.Equal(4, data.Vertices.Length);
        Assert.Equal([0, 1, 2, 0, 2, 3], data.Indices);
    }

    [Fact]
    public void A_bad_file_fails_the_load_with_a_message()
    {
        using var t = NewApp();
        t.Files.Write("bad.obj", "v 0 0 0\nf 1 2 3\n");
        var e = Assert.ThrowsAny<Exception>(() => CollisionMesh.LoadNow(t.Assets, "bad.obj"));
        Assert.Contains("out of range", e.Message);
        t.Files.Write("bad.glb", "not a glb");
        Assert.ThrowsAny<Exception>(() => CollisionMesh.LoadNow(t.Assets, "bad.glb"));
    }

    [Fact]
    public void Glb_applies_node_transforms_and_reads_16_bit_indices()
    {
        using var t = NewApp();
        // The floor quad, moved down 2 m by its node.
        t.Files.Write("floor.glb", Glb(QuadPositions(), [0, 3, 2, 0, 2, 1], translation: new Vector3(0, -2, 0)));
        var mesh = CollisionMesh.LoadNow(t.Assets, "floor.glb");
        Assert.True(t.Assets.TryGet<CollisionMeshData>(mesh.Id, out var data));
        Assert.Equal(2, data.TriangleCount);
        Assert.All(data.Vertices, v => Assert.Equal(-2f, v.Y));

        Body(t, Vector3.Zero, RigidBody3D.Static, Collider3D.TriangleMesh(mesh));
        t.StepFixed(1);
        Assert.True(Physics(t).Raycast(new Vector3(1, 5, 1), -Vector3.UnitY, 20, out var hit));
        Assert.Equal(-2f, hit.Point.Y, 1e-3f);
    }

    [Fact]
    public void Gltf_reads_an_embedded_buffer_without_indices()
    {
        using var t = NewApp();
        var p = QuadPositions();
        Vector3[] tris = [p[0], p[3], p[2], p[0], p[2], p[1]];
        t.Files.Write("floor.gltf", Gltf(tris));
        var mesh = CollisionMesh.LoadNow(t.Assets, "floor.gltf");
        Body(t, Vector3.Zero, RigidBody3D.Static, Collider3D.TriangleMesh(mesh));
        t.StepFixed(1);
        Assert.True(Physics(t).Raycast(new Vector3(-3, 5, 2), -Vector3.UnitY, 20, out var hit));
        Assert.Equal(0f, hit.Point.Y, 1e-3f);
    }

    // ---------------------------------------------------------------- triangle meshes

    [Fact]
    public void A_body_lands_on_a_static_triangle_mesh()
    {
        using var t = NewApp();
        var floor = Floor(t);
        var ball = Body(t, new Vector3(1, 3, -2), RigidBody3D.Dynamic, Collider3D.Sphere(0.5f));
        t.StepFixed(180);
        Assert.Equal(0.5f, ball.Get<Transform3D>().Position.Y, 0.05f);
        Assert.True(Physics(t).HasBody(floor));
    }

    [Fact]
    public void Triangle_meshes_are_one_sided_for_rays_and_found_by_overlaps()
    {
        using var t = NewApp();
        var floor = Floor(t);
        t.StepFixed(1);
        Assert.True(Physics(t).Raycast(new Vector3(0, 5, 0), -Vector3.UnitY, 10, out var hit));
        Assert.Equal(floor, hit.Entity);
        Assert.True(Vector3.Distance(Vector3.UnitY, hit.Normal) < 1e-3f, $"{hit.Normal}");
        Assert.False(Physics(t).Raycast(new Vector3(0, -5, 0), Vector3.UnitY, 10, out _), "the back of the floor isn't solid");

        var found = new List<Entity>();
        Assert.Equal(1, Physics(t).OverlapSphere(new Vector3(3, 0.2f, 3), 0.5f, found));
        Assert.Equal(floor, found[0]);
        Assert.Equal(0, Physics(t).OverlapSphere(new Vector3(3, 2, 3), 0.5f, found));
    }

    [Fact]
    public void A_dynamic_triangle_mesh_is_simulated_as_kinematic()
    {
        using var t = NewApp();
        t.Files.Write("floor.obj", FloorObj);
        var body = Body(t, new Vector3(0, 5, 0), RigidBody3D.Dynamic, Collider3D.TriangleMesh(CollisionMesh.LoadNow(t.Assets, "floor.obj")));
        t.StepFixed(60);
        Assert.Equal(5f, body.Get<Transform3D>().Position.Y, 1e-4f); // gravity doesn't move it
        Physics(t).SetVelocity(body, new Vector3(1, 0, 0));
        t.StepFixed(60);
        Assert.Equal(1f, body.Get<Transform3D>().Position.X, 0.02f); // but its velocity does
    }

    [Fact]
    public void Mesh_scale_comes_from_size()
    {
        using var t = NewApp();
        t.Files.Write("floor.obj", FloorObj);
        var mesh = CollisionMesh.LoadNow(t.Assets, "floor.obj");
        Body(t, Vector3.Zero, RigidBody3D.Static, Collider3D.TriangleMesh(mesh, new Vector3(0.1f, 1, 0.1f))); // 2 x 2
        t.StepFixed(1);
        Assert.True(Physics(t).Raycast(new Vector3(0.9f, 5, 0), -Vector3.UnitY, 10, out _));
        Assert.False(Physics(t).Raycast(new Vector3(1.1f, 5, 0), -Vector3.UnitY, 10, out _));
    }

    // ---------------------------------------------------------------- convex hulls

    [Fact]
    public void A_convex_hull_falls_rests_and_keeps_the_models_origin()
    {
        using var t = NewApp();
        Floor(t);
        t.Files.Write("cube.obj", CubeObj);
        var box = Body(t, new Vector3(2, 3, 0), RigidBody3D.Dynamic, Collider3D.ConvexHull(CollisionMesh.LoadNow(t.Assets, "cube.obj")));
        t.StepFixed(240);
        // The model's origin is its bottom corner, so the entity rests at y = 0 with x and z unchanged.
        var p = box.Get<Transform3D>().Position;
        Assert.True(Vector3.Distance(new Vector3(2, 0, 0), p) < 0.05f, $"{p}");
        Assert.True(Physics(t).Raycast(new Vector3(2.5f, 5, 0.5f), -Vector3.UnitY, 10, out var hit));
        Assert.Equal(1f, hit.Point.Y, 0.05f);
    }

    [Fact]
    public void A_convex_hulls_mass_comes_from_its_volume()
    {
        using var t = NewApp(new Physics3DConfig { Gravity = Vector3.Zero });
        t.Files.Write("cube.obj", CubeObj);
        var mesh = CollisionMesh.LoadNow(t.Assets, "cube.obj");
        // 2 x 2 x 2 at a density of 3: 24 kg.
        var box = Body(t, Vector3.Zero, RigidBody3D.Dynamic, Collider3D.ConvexHull(mesh, new Vector3(2)) with { Density = 3 });
        t.StepFixed(1);
        Physics(t).ApplyImpulse(box, new Vector3(24, 0, 0));
        Assert.Equal(1f, Physics(t).GetVelocity(box).X, 1e-3f);
    }

    [Fact]
    public void Flat_point_sets_fall_back_to_a_box()
    {
        using var t = NewApp();
        t.Files.Write("floor.obj", FloorObj); // coplanar: no solid hull
        var slab = Body(t, Vector3.Zero, RigidBody3D.Static, Collider3D.ConvexHull(CollisionMesh.LoadNow(t.Assets, "floor.obj")));
        t.StepFixed(1);
        Assert.True(Physics(t).Raycast(new Vector3(0, 5, 0), -Vector3.UnitY, 10, out var hit));
        Assert.Equal(slab, hit.Entity);
    }

    // ---------------------------------------------------------------- asset lifetime

    [Fact]
    public void A_mesh_collider_has_no_body_until_its_mesh_loads()
    {
        using var t = NewApp();
        t.Files.Write("floor.obj", FloorObj);
        var none = Body(t, Vector3.Zero, RigidBody3D.Static, Collider3D.TriangleMesh(default));
        var later = Body(t, Vector3.Zero, RigidBody3D.Static, Collider3D.TriangleMesh(CollisionMesh.Load(t.Assets, "floor.obj")));
        Assert.Throws<InvalidOperationException>(() => Physics(t).GetVelocity(none));

        t.WaitForAssets().StepFixed(1);
        Assert.False(Physics(t).HasBody(none));
        Assert.True(Physics(t).HasBody(later));
    }

    [Fact]
    public void A_reloaded_mesh_rebuilds_its_bodies_and_shared_shapes_outlive_one_user()
    {
        using var t = NewApp();
        var a = Floor(t);
        var mesh = a.Get<Collider3D>().Mesh;
        var b = Body(t, new Vector3(0, 0, 50), RigidBody3D.Static, Collider3D.TriangleMesh(mesh)); // shares the shape
        t.StepFixed(1);
        a.Delete();
        t.StepFixed(1);
        Assert.True(Physics(t).Raycast(new Vector3(0, 5, 50), -Vector3.UnitY, 10, out var hit));
        Assert.Equal(b, hit.Entity);

        t.Files.Write("floor.obj", FloorObj.Replace("v -10 0 -10", "v -10 1 -10").Replace("v 10 0 -10", "v 10 1 -10")
            .Replace("v 10 0 10", "v 10 1 10").Replace("v -10 0 10", "v -10 1 10"));
        t.WaitForAssets().StepFixed(1);
        Assert.True(Physics(t).Raycast(new Vector3(0, 5, 50), -Vector3.UnitY, 10, out hit));
        Assert.Equal(1f, hit.Point.Y, 1e-3f);
    }

    [Fact]
    public void Scenes_save_the_mesh_as_its_path()
    {
        using var t = NewApp();
        var floor = Floor(t, "level/floor.obj");
        var json = t.SceneJson(null, floor);
        Assert.Contains("level/floor.obj", json);

        var copy = t.SpawnScene(json, "copy.scene.json");
        t.WaitForAssets().StepFixed(1);
        Assert.Equal(Shape3D.Mesh, copy.Get<Collider3D>().Shape);
        Assert.True(Physics(t).HasBody(copy));
    }

    // ---------------------------------------------------------------- glTF builders

    private static Vector3[] QuadPositions() =>
        [new(-10, 0, -10), new(10, 0, -10), new(10, 0, 10), new(-10, 0, 10)];

    private static byte[] Floats(Vector3[] positions)
    {
        var bytes = new byte[positions.Length * 12];
        for (var i = 0; i < positions.Length; i++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 12), positions[i].X);
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 12 + 4), positions[i].Y);
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 12 + 8), positions[i].Z);
        }
        return bytes;
    }

    private static string Gltf(Vector3[] triangles)
    {
        var data = Floats(triangles);
        var doc = new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = data.Length, uri = "data:application/octet-stream;base64," + Convert.ToBase64String(data) } },
            bufferViews = new[] { new { buffer = 0, byteOffset = 0, byteLength = data.Length } },
            accessors = new[] { new { bufferView = 0, componentType = 5126, count = triangles.Length, type = "VEC3" } },
            meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0 } } } } },
        };
        return JsonSerializer.Serialize(doc);
    }

    private static byte[] Glb(Vector3[] positions, ushort[] indices, Vector3 translation)
    {
        var pos = Floats(positions);
        var idx = new byte[(indices.Length * 2 + 3) & ~3];
        for (var i = 0; i < indices.Length; i++) BitConverter.TryWriteBytes(idx.AsSpan(i * 2), indices[i]);
        var bin = pos.Concat(idx).ToArray();
        var doc = new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } },
            nodes = new object[] { new { children = new[] { 1 } }, new { mesh = 0, translation = new[] { translation.X, translation.Y, translation.Z } } },
            buffers = new[] { new { byteLength = bin.Length } },
            bufferViews = new[]
            {
                new { buffer = 0, byteOffset = 0, byteLength = pos.Length },
                new { buffer = 0, byteOffset = pos.Length, byteLength = indices.Length * 2 },
            },
            accessors = new object[]
            {
                new { bufferView = 0, componentType = 5126, count = positions.Length, type = "VEC3" },
                new { bufferView = 1, componentType = 5123, count = indices.Length, type = "SCALAR" },
            },
            meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0 }, indices = 1 } } } },
        };
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc));
        var jsonPadded = new byte[(json.Length + 3) & ~3];
        Array.Fill(jsonPadded, (byte)' ');
        json.CopyTo(jsonPadded, 0);

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0x46546C67u);
        w.Write(2u);
        w.Write((uint)(12 + 8 + jsonPadded.Length + 8 + bin.Length));
        w.Write((uint)jsonPadded.Length);
        w.Write(0x4E4F534Au);
        w.Write(jsonPadded);
        w.Write((uint)bin.Length);
        w.Write(0x004E4942u);
        w.Write(bin);
        return ms.ToArray();
    }
}
