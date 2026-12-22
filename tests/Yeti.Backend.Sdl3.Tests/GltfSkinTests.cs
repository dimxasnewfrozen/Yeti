using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Yeti.Assets;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M24 A8: glTF skins as the file means them. The bind pose comes from the inverse bind matrices (not the rest pose),
/// meshes bound rigidly to a joint still follow it, and the shared <see cref="GltfSkins"/> pass the raylib backend uses
/// gives the same bind pose.
/// </summary>
public sealed class GltfSkinTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yeti-skin-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // The rest pose puts the arm 1 m up; the inverse bind matrices say the mesh was bound with it 2 m up.
    private static readonly Vector3[] SkinnedAtBind = [new(0, 2, 0), new(1, 2, 0), new(0, 3, 0)];
    private static readonly Vector3[] AtRest = [new(0, 1, 0), new(1, 1, 0), new(0, 2, 0)];

    [Fact]
    public void The_bind_pose_comes_from_the_inverse_bind_matrices()
    {
        var model = LoadModel(Gltf());
        Assert.Equal(new Vector3(0, 2, 0), model.BindPose[1].Translation); // was the rest pose's (0, 1, 0)
        Assert.Equal(Vector3.Zero, model.BindPose[0].Translation);
        Assert.Equal(new Vector3(3, 0, 0), model.BindPose[2].Translation); // agrees with the rest pose: kept
    }

    [Fact]
    public void At_the_rest_pose_the_skinned_and_the_rigidly_bound_mesh_sit_where_the_file_puts_them()
    {
        var model = LoadModel(Gltf());
        var rest = LoadAnimations(Gltf())[0].Frames[0];
        Assert.Equal(AtRest, Skin(model, rest, 0), Near);
        Assert.Equal(AtRest, Skin(model, rest, 1), Near); // the rigid mesh under the arm
    }

    [Fact]
    public void Without_inverse_bind_matrices_the_rest_pose_stays_the_bind_pose()
    {
        var model = LoadModel(Gltf(d => d["skins"]![0]!.AsObject().Remove("inverseBindMatrices")));
        Assert.Equal(new Vector3(0, 1, 0), model.BindPose[1].Translation);
    }

    [Fact]
    public void The_shared_pass_rebinds_a_model_the_way_the_raylib_backend_hands_it_over()
    {
        // raylib's loader gives the rest pose as the bind pose and bakes the rigid mesh at the arm's rest pose.
        var model = new ModelData
        {
            Bones = [new BoneData("Root", -1), new BoneData("Arm", 0), new BoneData("Ik", -1)],
            BindPose = [Pose(Vector3.Zero), Pose(new Vector3(0, 1, 0)), Pose(new Vector3(3, 0, 0))],
            Meshes = [Mesh(SkinnedAtBind), Mesh(AtRest)],
        };
        var file = System.Text.Encoding.UTF8.GetBytes(Gltf().ToJsonString());
        Assert.Equal(1, GltfSkins.ApplyInverseBinds(model, file, _ => null, "test.gltf"));
        Assert.Equal(new Vector3(0, 2, 0), model.BindPose[1].Translation);
        Assert.Equal(SkinnedAtBind, Positions(model.Meshes[1]), Near); // carried to the arm's bind pose
    }

    [Fact]
    public void A_clip_ends_on_its_last_key()
    {
        // raylib's key search fell back to key 1 at the last key's time, so a one-shot clip (a death) snapped back.
        var frames = LoadAnimations(Gltf())[0].Frames;
        Assert.Equal(61, frames.Length);
        var end = frames[^1];
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(end[0].Rotation, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2))), 4);
        Assert.Equal(new Vector3(-1, 0, 0), end[1].Translation, Near); // the arm swung round with the root
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(frames[30][0].Rotation, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4))), 4);
    }

    [Fact]
    public void Past_a_channels_last_key_the_last_key_holds()
    {
        // The root's three rotation keys end at 0.5 s; a 1 s translation on the arm makes the clip longer. raylib showed
        // key 1 (45 degrees) for the rest of the clip.
        var doc = Gltf(d =>
        {
            d["bufferViews"]![5] = new JsonObject { ["buffer"] = 0, ["byteOffset"] = 384, ["byteLength"] = 12 }; // times 0, 0.25, 0.5
            d["animations"]![0]!["samplers"]!.AsArray().Add(new JsonObject { ["input"] = 7, ["output"] = 8 });
            d["animations"]![0]!["channels"]!.AsArray().Add(new JsonObject { ["sampler"] = 1, ["target"] = new JsonObject { ["node"] = 1, ["path"] = "translation" } });
            d["accessors"]!.AsArray().Add(new JsonObject { ["bufferView"] = 7, ["componentType"] = 5126, ["count"] = 2, ["type"] = "SCALAR" });
            d["accessors"]!.AsArray().Add(new JsonObject { ["bufferView"] = 8, ["componentType"] = 5126, ["count"] = 2, ["type"] = "VEC3" });
            d["bufferViews"]!.AsArray().Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = 324, ["byteLength"] = 12, ["byteStride"] = 8 }); // times 0, 1
            d["bufferViews"]!.AsArray().Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = 396, ["byteLength"] = 24 });
        }, extra: [0, 0.25f, 0.5f, 0, 1, 0, 0, 1, 0]);
        var frames = LoadAnimations(doc)[0].Frames;
        Assert.Equal(61, frames.Length);
        var quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(frames[45][0].Rotation, quarter)), 4);
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(frames[^1][0].Rotation, quarter)), 4);
    }

    [Fact]
    public void A_step_channel_shows_its_last_key_at_and_past_its_end()
    {
        var quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        var eighth = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4);
        var frames = LoadAnimations(Gltf(d => d["animations"]![0]!["samplers"]![0]!["interpolation"] = "STEP"))[0].Frames;
        Assert.Equal(61, frames.Length);
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(frames[59][0].Rotation, eighth)), 4); // key 1 holds until the last key
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(frames[60][0].Rotation, quarter)), 4);
    }

    [Fact]
    public void Each_channel_of_a_bone_keeps_its_own_interpolation()
    {
        // The root's rotation is LINEAR; a STEP scale on the same bone, listed after it, must not make the rotation step.
        var doc = Gltf(d =>
        {
            var animation = d["animations"]![0]!;
            var root = (int)animation["channels"]![0]!["target"]!["node"]!;
            animation["samplers"]!.AsArray().Add(new JsonObject { ["input"] = 7, ["output"] = 8, ["interpolation"] = "STEP" });
            animation["channels"]!.AsArray().Add(new JsonObject { ["sampler"] = 1, ["target"] = new JsonObject { ["node"] = root, ["path"] = "scale" } });
            d["accessors"]!.AsArray().Add(new JsonObject { ["bufferView"] = 7, ["componentType"] = 5126, ["count"] = 2, ["type"] = "SCALAR" });
            d["accessors"]!.AsArray().Add(new JsonObject { ["bufferView"] = 8, ["componentType"] = 5126, ["count"] = 2, ["type"] = "VEC3" });
            d["bufferViews"]!.AsArray().Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = 384, ["byteLength"] = 8 });
            d["bufferViews"]!.AsArray().Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = 392, ["byteLength"] = 24 });
        }, extra: [0, 1, 1, 1, 1, 2, 2, 2]);
        var frames = LoadAnimations(doc)[0].Frames;
        var between = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * 3 / 8); // 67.5 degrees, between keys 1 and 2
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(frames[45][0].Rotation, between)), 4);
        Assert.Equal(Vector3.One, frames[45][0].Scale, Near); // the scale steps
        Assert.Equal(new Vector3(2), frames[60][0].Scale, Near);
    }

    [Theory]
    [InlineData("STEP", 1)]
    [InlineData("LINEAR", 1)]
    [InlineData("CUBICSPLINE", 3)] // in-tangent, value, out-tangent
    public void A_channel_with_one_key_holds_it(string interpolation, int values)
    {
        var doc = Gltf(d =>
        {
            d["animations"]![0]!["samplers"]!.AsArray().Add(new JsonObject { ["input"] = 7, ["output"] = 8, ["interpolation"] = interpolation });
            d["animations"]![0]!["channels"]!.AsArray().Add(new JsonObject { ["sampler"] = 1, ["target"] = new JsonObject { ["node"] = 1, ["path"] = "translation" } });
            d["accessors"]!.AsArray().Add(new JsonObject { ["bufferView"] = 7, ["componentType"] = 5126, ["count"] = 1, ["type"] = "SCALAR" });
            d["accessors"]!.AsArray().Add(new JsonObject { ["bufferView"] = 8, ["componentType"] = 5126, ["count"] = values, ["type"] = "VEC3" });
            d["bufferViews"]!.AsArray().Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = 384, ["byteLength"] = 4 });
            d["bufferViews"]!.AsArray().Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = 388, ["byteLength"] = 12 * values });
        }, extra: values == 1 ? [0.25f, 0, 5, 0] : [0.25f, 9, 9, 9, 0, 5, 0, 9, 9, 9]);
        var frames = LoadAnimations(doc)[0].Frames;
        Assert.Equal(new Vector3(0, 5, 0), frames[0][1].Translation, Near); // before the key too
        Assert.Equal(new Vector3(-5, 0, 0), frames[60][1].Translation, Near); // turned with the root
    }

    [Fact]
    public void Every_root_joint_is_posed_in_its_parent_nodes_space()
    {
        // The Ik joint hangs off a non-joint Armature 3 m along X, beside the Root joint; raylib placed only joint 0 there.
        var model = LoadModel(Gltf());
        var rest = LoadAnimations(Gltf())[0].Frames[0];
        Assert.Equal(new Vector3(3, 0, 0), rest[2].Translation, Near);
        Assert.Equal(model.BindPose[2].Translation, rest[2].Translation, Near);
    }

    [Fact]
    public void Clip_and_bone_names_are_whole()
    {
        var doc = Gltf(d => d["nodes"]![1]!["name"] = LongBone);
        Assert.Equal(LongBone, LoadModel(doc).Bones[1].Name);   // raylib's fields cut it to 31 bytes
        Assert.Equal(LongClip, LoadAnimations(doc)[0].Name);
        var file = System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString()); // what the raylib backend puts back
        Assert.Equal([LongClip], GltfSkins.AnimationNames(file)!);
        Assert.Equal(["Root", LongBone, "Ik"], GltfSkins.JointNames(file)!);
    }

    // ------------------------------------------------------------------ helpers

    private static readonly IEqualityComparer<Vector3> Near = EqualityComparer<Vector3>.Create((a, b) => Vector3.Distance(a, b) < 1e-4f, v => 0);

    private static PoseData Pose(Vector3 t) => new() { Translation = t, Rotation = Quaternion.Identity, Scale = Vector3.One };

    private static MeshData Mesh(Vector3[] positions) => new() { VertexCount = positions.Length, Vertices = [.. positions.SelectMany(p => new[] { p.X, p.Y, p.Z })] };

    private static Vector3[] Positions(MeshData mesh) =>
        [.. Enumerable.Range(0, mesh.VertexCount).Select(v => new Vector3(mesh.Vertices![v * 3], mesh.Vertices[v * 3 + 1], mesh.Vertices[v * 3 + 2]))];

    /// <summary>Mesh <paramref name="mesh"/>'s vertices through the skin matrices (inverse bind, then pose) of its first bone.</summary>
    internal static Vector3[] Skin(ModelData model, PoseData[] pose, int mesh)
    {
        var m = model.Meshes[mesh];
        var result = Positions(m);
        for (var v = 0; v < result.Length; v++)
        {
            var bone = m.BoneIndices![v * 4];
            Assert.True(Matrix4x4.Invert(GltfSkins.ToMatrix(model.BindPose[bone]), out var inverse));
            result[v] = Vector3.Transform(result[v], inverse * GltfSkins.ToMatrix(pose[bone]));
        }
        return result;
    }

    internal ModelData LoadModel(JsonObject doc) => Sdl3Importers.LoadModel(Context(Write(doc)), null).Model;

    internal AnimationData[] LoadAnimations(JsonObject doc) => Sdl3Importers.Instance.ImportAnimations(Context(Write(doc)));

    private string Write(JsonObject doc)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".gltf");
        File.WriteAllText(path, doc.ToJsonString());
        return path;
    }

    private static AssetLoadContext Context(string path) =>
        (AssetLoadContext)Activator.CreateInstance(typeof(AssetLoadContext), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [Path.GetFullPath(path), false, null, null], null)!;

    internal const string LongClip = "Armature|Clip_with_a_name_longer_than_thirty_one_bytes";
    internal const string LongBone = "Arm_bone_with_a_name_longer_than_thirty_one_bytes";

    /// <summary>
    /// Root (joint 0) with Arm (joint 1, rest 1 m up, bound 2 m up) and a rigid mesh under it; Ik (joint 2) under a
    /// non-joint Armature 3 m along X. A skinned triangle on the arm, and one clip turning the root 0, 45 then 90 degrees
    /// about Z at 0, 0.5 and 1 s.
    /// </summary>
    internal static JsonObject Gltf(Action<JsonObject>? tweak = null, float[]? extra = null)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        foreach (var p in SkinnedAtBind) { w.Write(p.X); w.Write(p.Y); w.Write(p.Z); }   // 0: skinned positions, 36 bytes
        for (var v = 0; v < 3; v++) w.Write([1, 0, 0, 0]);                                // 36: joints, 12 bytes
        for (var v = 0; v < 3; v++) { w.Write(1f); w.Write(0f); w.Write(0f); w.Write(0f); } // 48: weights, 48 bytes
        foreach (var f in new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }) w.Write(f);           // 96: rigid positions, 36 bytes
        foreach (var t in new[] { Vector3.Zero, new Vector3(0, -2, 0), new Vector3(-3, 0, 0) }) // 132: inverse binds, 192 bytes
            foreach (var f in new[] { 1f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, t.X, t.Y, t.Z, 1 }) w.Write(f);
        foreach (var f in new float[] { 0, 0.5f, 1 }) w.Write(f);                           // 324: key times, 12 bytes
        var s45 = MathF.Sin(MathF.PI / 8);
        var c45 = MathF.Cos(MathF.PI / 8);
        foreach (var f in new[] { 0, 0, 0, 1, 0, 0, s45, c45, 0, 0, 0.70710677f, 0.70710677f }) w.Write(f); // 336: rotations, 48 bytes
        foreach (var f in extra ?? []) w.Write(f);                                         // 384: anything a test adds
        w.Flush();
        var bytes = buffer.ToArray();
        JsonObject View(int offset, int length) => new() { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = length };
        JsonObject Acc(int view, int component, int count, string type) =>
            new() { ["bufferView"] = view, ["componentType"] = component, ["count"] = count, ["type"] = type };
        var doc = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["nodes"] = new JsonArray(
                new JsonObject { ["name"] = "Root", ["children"] = new JsonArray(1) },
                new JsonObject { ["name"] = "Arm", ["translation"] = new JsonArray(0, 1, 0), ["children"] = new JsonArray(3) },
                new JsonObject { ["name"] = "Skinned", ["mesh"] = 0, ["skin"] = 0 },
                new JsonObject { ["name"] = "Rigid", ["mesh"] = 1 },
                new JsonObject { ["name"] = "Armature", ["translation"] = new JsonArray(3, 0, 0), ["children"] = new JsonArray(5) },
                new JsonObject { ["name"] = "Ik" }),
            ["skins"] = new JsonArray(new JsonObject { ["joints"] = new JsonArray(0, 1, 5), ["inverseBindMatrices"] = 4 }),
            ["meshes"] = new JsonArray(
                new JsonObject
                {
                    ["primitives"] = new JsonArray(new JsonObject
                    {
                        ["attributes"] = new JsonObject { ["POSITION"] = 0, ["JOINTS_0"] = 1, ["WEIGHTS_0"] = 2 },
                    }),
                },
                new JsonObject { ["primitives"] = new JsonArray(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = 3 } }) }),
            ["animations"] = new JsonArray(new JsonObject
            {
                ["name"] = LongClip,
                ["samplers"] = new JsonArray(new JsonObject { ["input"] = 5, ["output"] = 6 }),
                ["channels"] = new JsonArray(new JsonObject { ["sampler"] = 0, ["target"] = new JsonObject { ["node"] = 0, ["path"] = "rotation" } }),
            }),
            ["accessors"] = new JsonArray(
                Acc(0, 5126, 3, "VEC3"), Acc(1, 5121, 3, "VEC4"), Acc(2, 5126, 3, "VEC4"), Acc(3, 5126, 3, "VEC3"),
                Acc(4, 5126, 3, "MAT4"), Acc(5, 5126, 3, "SCALAR"), Acc(6, 5126, 3, "VEC4")),
            ["bufferViews"] = new JsonArray(View(0, 36), View(36, 12), View(48, 48), View(96, 36), View(132, 192), View(324, 12), View(336, 48)),
            ["buffers"] = new JsonArray(new JsonObject
            {
                ["byteLength"] = bytes.Length,
                ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(bytes),
            }),
        };
        tweak?.Invoke(doc);
        return doc;
    }
}
