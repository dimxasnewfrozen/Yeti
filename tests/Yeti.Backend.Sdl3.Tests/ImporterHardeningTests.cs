using System.Reflection;
using System.Text.Json.Nodes;
using Yeti.Assets;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M20 review: the SDL3 importers treat model files as untrusted. Counts, indices, joints and key times from a file are
/// checked before they size an allocation or reach the GPU, malformed JSON gives an <see cref="InvalidDataException"/>,
/// and a staged OBJ's side files can't be read from outside its folder.
/// </summary>
public sealed class ImporterHardeningTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yeti-hardening-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // ------------------------------------------------------------------ glTF counts and indices

    [Fact]
    public void The_base_document_loads()
    {
        var model = LoadModel(Gltf());
        Assert.Equal(3, model.Meshes[0].VertexCount);
        Assert.Single(LoadAnimations(Gltf()));
    }

    [Theory]
    [InlineData(500_000_000, "claims 500000000 elements")]
    [InlineData(4, "claims 4 elements")]
    [InlineData(-3, "negative count")]
    public void An_accessor_count_that_does_not_fit_its_data_is_rejected(int count, string message)
    {
        var e = Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(d => d["accessors"]![0]!["count"] = count)));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_count_that_is_not_an_integer_is_invalid_data()
    {
        var e = Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(d => d["accessors"]![0]!["count"] = "3")));
        Assert.Contains("count is not an integer", e.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(d => d["meshes"]![0]!["primitives"]![0]!["indices"] = 1.5)));
    }

    [Fact]
    public void An_accessor_without_a_buffer_view_has_no_elements()
    {
        var model = LoadModel(Gltf(d => d["accessors"]![2]!.AsObject().Remove("bufferView"))); // the normals
        Assert.Equal(new float[9], model.Meshes[0].Normals); // fitted to the positions: zeros
    }

    [Fact]
    public void A_short_attribute_is_padded_to_the_vertex_count()
    {
        var normals = LoadModel(Gltf()).Meshes[0].Normals!; // the base document has 2 normals for 3 vertices
        Assert.Equal(9, normals.Length);
        Assert.Equal([0f, 0f, 0f], normals[6..]);
    }

    [Fact]
    public void An_index_past_the_vertices_is_rejected()
    {
        var e = Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(indices: [0, 1, 7])));
        Assert.Contains("index 7, but only 3 vertices", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_joint_past_the_skin_is_rejected_and_joints_without_a_skin_are_dropped()
    {
        var e = Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(joint: 5)));
        Assert.Contains("uses joint 5, but skin 0 has 1", e.Message, StringComparison.Ordinal);

        var unskinned = LoadModel(Gltf(d => d.Remove("skins"), joint: 5)).Meshes[0];
        Assert.Null(unskinned.BoneIndices);
        Assert.Null(unskinned.BoneWeights);
    }

    [Fact]
    public void A_skin_joint_that_is_not_a_node_is_rejected()
    {
        var e = Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(d => d["skins"]![0]!["joints"] = new JsonArray(99))));
        Assert.Contains("joint 0 is node 99, which doesn't exist", e.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => LoadAnimations(Gltf(d => d["skins"]![0]!["joints"] = new JsonArray(-1))));
    }

    [Fact]
    public void An_empty_joint_list_loads_the_model_without_bones_but_has_no_animations()
    {
        var doc = Gltf(d => d["skins"]![0]!["joints"] = new JsonArray(), joint: 0);
        Assert.Empty(LoadModel(doc).Bones);
        var e = Assert.Throws<InvalidDataException>(() => LoadAnimations(doc));
        Assert.Contains("skin 0 has no joints", e.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ animations

    [Fact]
    public void A_huge_key_time_is_rejected_instead_of_allocating_millions_of_frames()
    {
        var e = Assert.Throws<InvalidDataException>(() => LoadAnimations(Gltf(lastTime: 1e6f)));
        Assert.Contains($"longer than {GltfImporter.MaxClipSeconds} s", e.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => LoadAnimations(Gltf(lastTime: float.PositiveInfinity)));
        Assert.Equal(60 * 600 + 1, LoadAnimations(Gltf(lastTime: GltfImporter.MaxClipSeconds))[0].Frames.Length); // the limit itself loads
    }

    [Theory]
    [InlineData("missing", "has no sampler.")]
    [InlineData("out-of-range", "has no sampler 9")]
    [InlineData("no-input", "has no input or output")]
    [InlineData("string", "sampler is not an integer")]
    public void A_broken_sampler_reference_is_invalid_data(string fault, string message)
    {
        var doc = Gltf(d =>
        {
            var channel = d["animations"]![0]!["channels"]![0]!.AsObject();
            var sampler = d["animations"]![0]!["samplers"]![0]!.AsObject();
            switch (fault)
            {
                case "missing": channel.Remove("sampler"); break;
                case "out-of-range": channel["sampler"] = 9; break;
                case "no-input": sampler.Remove("input"); break;
                default: channel["sampler"] = "0"; break;
            }
        });
        var e = Assert.Throws<InvalidDataException>(() => LoadAnimations(doc));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Malformed_json_shapes_are_invalid_data_not_other_exceptions()
    {
        Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(d => d["nodes"]![0]!["mesh"] = "zero")));
        Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(d => d["accessors"]![0]!["componentType"] = 1234)));
        Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(d => d["accessors"]![0]!["type"] = "VEC7")));
        Assert.Throws<InvalidDataException>(() => LoadModel(Gltf(d => d["bufferViews"]![0]!["byteStride"] = -12)));
    }

    // ------------------------------------------------------------------ OBJ side files

    [Fact]
    public void A_staged_obj_cannot_read_side_files_outside_its_folder()
    {
        var staged = Directory.CreateDirectory(Path.Combine(_dir, "staged")).FullName;
        File.WriteAllText(Path.Combine(_dir, "outside.mtl"), "newmtl Secret\nKd 1 0 0\n");
        var secretImage = Path.Combine(Root, "tests/Yeti.Backend.Sdl3.Tests/Fixtures/fixture_obj.png");
        File.WriteAllText(Path.Combine(staged, "inside.mtl"), $"newmtl Inside\nmap_Kd {secretImage}\nbump ../../{Path.GetFileName(_dir)}/x.png\n");
        const string geometry = "v 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl Secret\nusemtl Inside\nf 1 2 3\n";

        foreach (var mtllib in new[] { "../outside.mtl", Path.Combine(_dir, "outside.mtl") })
        {
            File.WriteAllText(Path.Combine(staged, "escape.obj"), $"mtllib {mtllib}\n{geometry}");
            var cpu = Sdl3Importers.LoadModel(Context(Path.Combine(staged, "escape.obj")), Path.Combine(staged, "escape.obj"));
            Assert.Single(cpu.Model.Materials); // the library outside wasn't read: raylib's default material
        }

        File.WriteAllText(Path.Combine(staged, "texture.obj"), $"mtllib inside.mtl\n{geometry}");
        var model = Sdl3Importers.LoadModel(Context(Path.Combine(staged, "texture.obj")), Path.Combine(staged, "texture.obj"));
        Assert.Single(model.Model.Materials);
        Assert.Empty(model.Textures); // the absolute map_Kd and the ../ bump weren't read (and map_Kd drops the white default)
    }

    [Theory]
    [InlineData("/a/b/c.png", "/a/b", true)]
    [InlineData("/a/b", "/a/b/", true)]
    [InlineData("/a/bc/d.png", "/a/b", false)]
    [InlineData("/a/x.png", "/a/b", false)]
    public void Side_file_containment_uses_the_asset_root_rule(string path, string folder, bool inside) =>
        Assert.Equal(inside, SideFiles.IsInside(path, folder));

    // ------------------------------------------------------------------ helpers

    private static readonly string Root = ImportSnapshot.RepoRoot(AppContext.BaseDirectory);

    /// <summary>
    /// A one-triangle skinned glTF with a one-bone rotation clip, as JSON to tamper with: positions (accessor 0), indices
    /// (1), two normals for three vertices (2), joints (3), key times (4) and rotations (5).
    /// </summary>
    private static JsonObject Gltf(Action<JsonObject>? tweak = null, ushort[]? indices = null, byte joint = 0, float lastTime = 1)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        foreach (var f in new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }) w.Write(f);           // 0: positions, 36 bytes
        foreach (var i in indices ?? [0, 1, 2]) w.Write(i);                               // 36: indices, 6 bytes
        w.Write((ushort)0);                                                               // pad to 44
        foreach (var f in new float[] { 0, 0, 1, 0, 0, 1 }) w.Write(f);                   // 44: 2 normals, 24 bytes
        for (var v = 0; v < 3; v++) w.Write([joint, 0, 0, 0]);                            // 68: joints, 12 bytes
        w.Write(0f);                                                                      // 80: key times, 8 bytes
        w.Write(lastTime);
        foreach (var f in new float[] { 0, 0, 0, 1, 0, 0.7071068f, 0, 0.7071068f }) w.Write(f); // 88: rotations, 32 bytes
        w.Flush();
        var bytes = buffer.ToArray();
        JsonObject View(int offset, int length) => new() { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = length };
        JsonObject Acc(int view, int component, int count, string type) =>
            new() { ["bufferView"] = view, ["componentType"] = component, ["count"] = count, ["type"] = type };
        var doc = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["nodes"] = new JsonArray(
                new JsonObject { ["name"] = "Bone" },
                new JsonObject { ["name"] = "Mesh", ["mesh"] = 0, ["skin"] = 0 }),
            ["skins"] = new JsonArray(new JsonObject { ["joints"] = new JsonArray(0) }),
            ["meshes"] = new JsonArray(new JsonObject
            {
                ["primitives"] = new JsonArray(new JsonObject
                {
                    ["attributes"] = new JsonObject { ["POSITION"] = 0, ["NORMAL"] = 2, ["JOINTS_0"] = 3 },
                    ["indices"] = 1,
                }),
            }),
            ["animations"] = new JsonArray(new JsonObject
            {
                ["samplers"] = new JsonArray(new JsonObject { ["input"] = 4, ["output"] = 5 }),
                ["channels"] = new JsonArray(new JsonObject { ["sampler"] = 0, ["target"] = new JsonObject { ["node"] = 0, ["path"] = "rotation" } }),
            }),
            ["accessors"] = new JsonArray(
                Acc(0, 5126, 3, "VEC3"), Acc(1, 5123, 3, "SCALAR"), Acc(2, 5126, 2, "VEC3"),
                Acc(3, 5121, 3, "VEC4"), Acc(4, 5126, 2, "SCALAR"), Acc(5, 5126, 2, "VEC4")),
            ["bufferViews"] = new JsonArray(View(0, 36), View(36, 6), View(44, 24), View(68, 12), View(80, 8), View(88, 32)),
            ["buffers"] = new JsonArray(new JsonObject
            {
                ["byteLength"] = bytes.Length,
                ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(bytes),
            }),
        };
        tweak?.Invoke(doc);
        return doc;
    }

    private ModelData LoadModel(JsonObject doc) => Sdl3Importers.LoadModel(Context(Write(doc)), null).Model;

    private AnimationData[] LoadAnimations(JsonObject doc) => Sdl3Importers.Instance.ImportAnimations(Context(Write(doc)));

    private string Write(JsonObject doc)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".gltf");
        File.WriteAllText(path, doc.ToJsonString());
        return path;
    }

    /// <summary>An asset load context for a file on disk (its constructor is internal to Yeti.Core).</summary>
    private static AssetLoadContext Context(string path) =>
        (AssetLoadContext)Activator.CreateInstance(typeof(AssetLoadContext), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [Path.GetFullPath(path), false, null, null], null)!;
}
