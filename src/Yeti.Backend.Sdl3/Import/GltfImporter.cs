using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpGLTF.Schema2;
using SharpGLTF.Validation;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// glTF/GLB import for the SDL3 backend (D-074): raylib 6.0's <c>LoadGLTF</c> and <c>LoadModelAnimationsGLTF</c> ported,
/// with their semantics and quirks, so models look and animate as on the raylib backend. SharpGLTF reads the container
/// (GLB chunks, buffers, data URIs, external files, images); the document's JSON is read directly for what cgltf parses
/// itself (node transforms and material factors through <c>atof</c>, attribute order, raw accessors).
/// </summary>
/// <remarks>
/// raylib's semantics, kept on purpose:
/// <list type="bullet">
/// <item>every node with a mesh is used, scenes are ignored; each triangle primitive becomes a mesh, its node's world
/// transform baked into positions, normals (inverse transpose) and tangents (the full matrix, translation included);</item>
/// <item>material 0 is a default material and glTF material i is i + 1; the maps (base colour, metallic and roughness split
/// into grey textures, normal, occlusion, emissive) are only read for a material with <c>pbrMetallicRoughness</c>;</item>
/// <item>only the first skin: bones in its joint order, parents found among its joints, the bind pose in model space
/// (from the skin's inverse bind matrices where they differ from the rest pose, <see cref="GltfSkins"/>);
/// a mesh without joints under a joint node is bound to it;</item>
/// <item>animations sampled at 60 per second, cubic-spline rotations with tangents scaled by the key interval, the root
/// bones in the space of their parent nodes. Unlike raylib, each channel keeps its own interpolation (raylib used the
/// bone's last channel's for all of them) and holds its last key at and past its time (raylib showed key 1 there).</item>
/// </list>
/// raylib's code is Copyright (c) 2013-2026 Ramon Santamaria (@raysan5), zlib/libpng licence.
/// </remarks>
internal static class GltfImporter
{
    private const float FrameRate = 60.0f; // GLTF_FRAMERATE

    /// <summary>Imports a glTF/GLB model's meshes, materials and skeleton on the CPU.</summary>
    /// <exception cref="InvalidDataException">The file isn't valid glTF, a buffer is missing, or it has no triangles.</exception>
    public static CpuModel LoadModel(byte[] file, string name, SideFiles side, ImageDecoder decode)
    {
        try
        {
            return LoadModelUnchecked(file, name, side, decode);
        }
        catch (Exception e) when (IsMalformed(e))
        {
            throw Malformed(name, e);
        }
    }

    private static CpuModel LoadModelUnchecked(byte[] file, string name, SideFiles side, ImageDecoder decode)
    {
        var doc = Document.Open(file, name, side);
        var nodes = doc.Nodes;
        var cpu = new CpuModel();
        var model = cpu.Model;

        // Meshes: one per triangle primitive of every node with a mesh, in node order.
        var meshes = new List<MeshData>();
        var meshMaterial = new List<int>();
        var meshSources = new List<(int Mesh, int Primitive, float[] World)>();
        var materialCount = doc.Array("materials").Count;
        foreach (var node in nodes)
        {
            if (node.Mesh < 0) continue;
            var world = doc.WorldMatrix(node.Index);
            var normalMatrix = RlMath.InverseTranspose(world);
            var primitiveIndex = -1;
            foreach (var primitive in doc.Primitives(node.Mesh))
            {
                primitiveIndex++;
                if (Mode(primitive) != 4) continue;
                meshSources.Add((node.Mesh, primitiveIndex, world));
                var mesh = new MeshData();
                LoadAttributes(doc, primitive, mesh, world, normalMatrix);
                FitStreams(mesh);
                if (primitive.TryGetProperty("indices", out var ind) && doc.Accessor(Document.Int(ind, "primitive indices")) is { HasData: true } indices)
                {
                    mesh.TriangleCount = indices.Count / 3;
                    if (indices.Component is Component.U16 or Component.U8 or Component.U32)
                    {
                        mesh.Indices = new ushort[indices.Count];
                        for (var k = 0; k < indices.Count; k++)
                        {
                            var index = mesh.Indices[k] = (ushort)indices.ReadUInt(k, 0);
                            if (index >= mesh.VertexCount) // the GPU would read past the vertex buffers
                                throw new InvalidDataException($"'{name}': mesh {node.Mesh} has index {index}, but only {mesh.VertexCount} vertices.");
                        }
                    }
                }
                else mesh.TriangleCount = mesh.VertexCount / 3;
                var material = primitive.TryGetProperty("material", out var mat) ? Document.Int(mat, "primitive material") : -1;
                meshMaterial.Add(material >= 0 && material < materialCount ? material + 1 : 0);
                meshes.Add(mesh);
            }
        }
        if (meshes.Count == 0) throw new InvalidDataException($"'{name}' has no triangle meshes.");
        AttachMeshlets(doc, name, meshes, meshSources, model);

        // Materials: the default one, then each glTF material.
        model.Materials = new MaterialData[materialCount + 1];
        for (var m = 0; m <= materialCount; m++) DefaultMaterial(ref model.Materials[m], cpu, m);
        for (var i = 0; i < materialCount; i++) LoadMaterial(doc, i, cpu, decode);

        // The first skin: bones and the bind pose.
        var skin = doc.FirstSkinJoints();
        if (skin != null)
        {
            model.Bones = Bones(doc, skin);
            model.BindPose = new PoseData[skin.Length];
            for (var b = 0; b < skin.Length; b++) model.BindPose[b] = RlMath.Decompose(doc.WorldMatrix(skin[b]));
        }

        // Joints and weights, or a joint parent's binding.
        var meshIndex = 0;
        foreach (var node in nodes)
        {
            if (node.Mesh < 0) continue;
            foreach (var primitive in doc.Primitives(node.Mesh))
            {
                if (Mode(primitive) != 4) continue;
                var mesh = meshes[meshIndex++];
                var hasJoints = LoadSkinning(doc, primitive, mesh);
                if (skin != null && !hasJoints && node.Parent >= 0 && nodes[node.Parent].Mesh < 0)
                {
                    var parentBone = Array.IndexOf(skin, node.Parent);
                    if (parentBone >= 0)
                    {
                        mesh.BoneIndices = new byte[mesh.VertexCount * 4];
                        mesh.BoneWeights = new float[mesh.VertexCount * 4];
                        for (var v = 0; v < mesh.VertexCount * 4; v += 4)
                        {
                            mesh.BoneIndices[v] = (byte)parentBone;
                            mesh.BoneWeights[v] = 1.0f;
                        }
                    }
                }
                mesh.BoneCount = model.Bones.Length;
                CheckBones(name, node.Mesh, mesh);
            }
        }

        model.Meshes = [.. meshes];
        model.MeshMaterial = [.. meshMaterial];
        if (skin != null) GltfSkins.ApplyInverseBinds(model, file, side.Read, name); // the file's bind pose, not the rest pose
        (model.BoundsMin, model.BoundsMax) = RlMath.ModelBounds(model.Meshes);
        return cpu;
    }

    /// <summary>
    /// Bone indices must name a bone before they reach the GPU. Without a skin there's nothing to skin against, so the
    /// joint streams are dropped; with one, an index past it rejects the file.
    /// </summary>
    private static void CheckBones(string name, int meshIndex, MeshData mesh)
    {
        if (mesh.BoneIndices == null) return;
        if (mesh.BoneCount == 0)
        {
            mesh.BoneIndices = null;
            mesh.BoneWeights = null;
            return;
        }
        foreach (var bone in mesh.BoneIndices)
            if (bone >= mesh.BoneCount) throw new InvalidDataException($"'{name}': mesh {meshIndex} uses joint {bone}, but skin 0 has {mesh.BoneCount}.");
    }

    /// <summary>
    /// The model's meshlet stream (the <c>YETI_meshlets</c> extension <c>Yeti.Import</c>'s meshlet processor
    /// writes; its format is documented there, <c>GlbMeshlets</c>): each entry's meshlets go to every mesh made from its
    /// glTF mesh and primitive, their bounds moved by the node's world matrix that raylib's import bakes into the
    /// positions. An entry that doesn't match the loaded primitive (vertex or index count), an unknown version, or data
    /// that fails <see cref="MeshletData.Validate"/> is skipped with a warning: the mesh draws through the classic path.
    /// </summary>
    private static void AttachMeshlets(Document doc, string name, List<MeshData> meshes, List<(int Mesh, int Primitive, float[] World)> sources, ModelData model)
    {
        if (!doc.TryGetRootExtension(MeshletsExtension, out var ext)) return;
        if (!ext.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1)
        {
            (model.Warnings ??= []).Add($"'{name}': {MeshletsExtension} has an unknown version; its meshlets are ignored.");
            return;
        }
        var maxVertices = ext.TryGetProperty("maxVertices", out var mv) && mv.TryGetInt32(out var v) ? v : 0;
        var maxTriangles = ext.TryGetProperty("maxTriangles", out var mt) && mt.TryGetInt32(out var t) ? t : 0;
        if (!ext.TryGetProperty("primitives", out var primitives) || primitives.ValueKind != JsonValueKind.Array) return;
        foreach (var entry in primitives.EnumerateArray())
        {
            try
            {
                var mesh = Document.Int(entry.GetProperty("mesh"), "meshlet entry's mesh");
                var primitive = Document.Int(entry.GetProperty("primitive"), "meshlet entry's primitive");
                var vertexCount = Document.Int(entry.GetProperty("vertexCount"), "meshlet entry's vertexCount");
                var indexCount = Document.Int(entry.GetProperty("indexCount"), "meshlet entry's indexCount");
                var count = Document.Int(entry.GetProperty("meshletCount"), "meshlet entry's meshletCount");
                var records = doc.ViewBytes(Document.Int(entry.GetProperty("meshlets"), "meshlet entry's meshlets"));
                var vertices = doc.ViewBytes(Document.Int(entry.GetProperty("vertices"), "meshlet entry's vertices"));
                var triangles = doc.ViewBytes(Document.Int(entry.GetProperty("triangles"), "meshlet entry's triangles"));
                if (count <= 0 || records.Length != count * MeshletRecord.Size || vertices.Length % 4 != 0 || triangles.Length % 4 != 0)
                    throw new InvalidDataException("its buffer views don't match its meshlet count");
                var data = new MeshletData(
                    MemoryMarshal.Cast<byte, MeshletRecord>(records).ToArray(), MemoryMarshal.Cast<byte, uint>(vertices).ToArray(),
                    MemoryMarshal.Cast<byte, uint>(triangles).ToArray(), maxVertices, maxTriangles, imported: true);
                for (var i = 0; i < meshes.Count; i++)
                {
                    if (sources[i].Mesh != mesh || sources[i].Primitive != primitive) continue;
                    var target = meshes[i];
                    var targetIndices = target.Indices?.Length ?? target.VertexCount;
                    if (target.VertexCount != vertexCount || targetIndices != indexCount)
                        throw new InvalidDataException($"it was built for {vertexCount} vertices and {indexCount} indices, the mesh has {target.VertexCount} and {targetIndices}");
                    if (!data.Validate(vertexCount, out var problem)) throw new InvalidDataException(problem);
                    var w = sources[i].World;
                    target.Meshlets = data.Transformed(new Matrix4x4(w[0], w[1], w[2], w[3], w[4], w[5], w[6], w[7], w[8], w[9], w[10], w[11], w[12], w[13], w[14], w[15]));
                }
            }
            catch (Exception e) when (e is InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                (model.Warnings ??= []).Add($"'{name}': a {MeshletsExtension} entry is ignored ({e.Message}); its mesh draws without meshlets.");
            }
        }
    }

    /// <summary>The meshlet stream's extension name.</summary>
    public const string MeshletsExtension = "YETI_meshlets";

    /// <summary>Imports a glTF/GLB file's skeletal animations (empty without a skin, as raylib).</summary>
    /// <exception cref="InvalidDataException">The file isn't valid glTF or a buffer is missing.</exception>
    /// <exception cref="InvalidDataException">The file isn't valid glTF, a buffer is missing, or a clip is longer than
    /// <see cref="MaxClipSeconds"/>.</exception>
    public static AnimationData[] LoadAnimations(byte[] file, string name, SideFiles side)
    {
        try
        {
            return LoadAnimationsUnchecked(file, name, side);
        }
        catch (Exception e) when (IsMalformed(e))
        {
            throw Malformed(name, e);
        }
    }

    /// <summary>
    /// The longest animation clip imported, in seconds: clips are sampled into 60 poses per second up front, so a file
    /// claiming a huge last key time (1e6 s would be 60M keyframes) is rejected rather than allocated. Ten minutes.
    /// </summary>
    public const float MaxClipSeconds = 600;

    /// <summary>JSON shape errors (a missing property, a string where a number belongs, an index out of range) from a malformed file.</summary>
    private static bool IsMalformed(Exception e) =>
        e is InvalidOperationException or FormatException or KeyNotFoundException or IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException;

    private static InvalidDataException Malformed(string name, Exception e) => new($"'{name}' is malformed glTF: {e.Message}", e);

    private static AnimationData[] LoadAnimationsUnchecked(byte[] file, string name, SideFiles side)
    {
        var doc = Document.Open(file, name, side);
        var skin = doc.FirstSkinJoints();
        if (skin == null) return [];
        if (skin.Length == 0) throw new InvalidDataException($"'{name}': skin 0 has no joints, so its animations have no bones.");
        var animations = doc.Array("animations");
        var result = new AnimationData[animations.Count];

        // Root bones are posed in the space of their parent node (identity when they have none). raylib places only bone 0
        // there; this places every root (rigs with IK or helper bones beside the hip hang them off the armature too).
        var bones = Bones(doc, skin);
        var roots = new List<(int Bone, PoseData World)>();
        for (var k = 0; k < bones.Length; k++)
        {
            if (bones[k].Parent >= 0) continue;
            var parent = doc.Nodes[skin[k]].Parent;
            roots.Add((k, RlMath.Decompose(parent >= 0 ? doc.WorldMatrix(parent) : Identity)));
        }
        var last = new float[1];

        for (var a = 0; a < animations.Count; a++)
        {
            var anim = animations[a];
            var channels = new BoneChannels[skin.Length];
            var duration = 0.0f;
            var samplers = anim.TryGetProperty("samplers", out var s) ? s : default;
            if (anim.TryGetProperty("channels", out var chs))
            {
                foreach (var channel in chs.EnumerateArray())
                {
                    if (!channel.TryGetProperty("target", out var target) || !target.TryGetProperty("node", out var tn)) continue;
                    var bone = Array.IndexOf(skin, Document.Int(tn, "animation channel's target node"));
                    if (bone < 0) continue; // not a bone of the skeleton
                    if (!channel.TryGetProperty("sampler", out var si)) throw new InvalidDataException($"'{name}': a channel of animation {a} has no sampler.");
                    var samplerIndex = Document.Int(si, "animation channel's sampler");
                    if (samplers.ValueKind != JsonValueKind.Array || (uint)samplerIndex >= (uint)samplers.GetArrayLength())
                        throw new InvalidDataException($"'{name}': animation {a} has no sampler {samplerIndex}.");
                    var sampler = samplers[samplerIndex];
                    if (!sampler.TryGetProperty("input", out var inputIndex) || !sampler.TryGetProperty("output", out var outputIndex))
                        throw new InvalidDataException($"'{name}': sampler {samplerIndex} of animation {a} has no input or output.");
                    var input = doc.Accessor(Document.Int(inputIndex, "sampler input"));
                    var keys = new Channel(Interpolation(sampler), input, doc.Accessor(Document.Int(outputIndex, "sampler output")));
                    switch (target.TryGetProperty("path", out var p) ? p.GetString() : null)
                    {
                        case "translation": channels[bone].Translate = keys; break;
                        case "rotation": channels[bone].Rotate = keys; break;
                        case "scale": channels[bone].Scale = keys; break;
                    }
                    if (!input.ReadFloat(input.Count - 1, last)) continue;
                    duration = last[0] > duration ? last[0] : duration;
                }
            }

            if (!(duration <= MaxClipSeconds))
                throw new InvalidDataException($"'{name}': animation {a} lasts {duration} s; clips longer than {MaxClipSeconds} s aren't imported.");
            var keyframes = (int)(duration * FrameRate) + 1;
            var frames = new PoseData[keyframes][];
            for (var j = 0; j < keyframes; j++)
            {
                var pose = frames[j] = new PoseData[skin.Length];
                var time = j / FrameRate;
                for (var k = 0; k < skin.Length; k++)
                {
                    var node = doc.Nodes[skin[k]];
                    var translation = node.Translation;
                    var rotation = node.Rotation;
                    var scale = node.Scale;
                    var ch = channels[k];
                    if (ch.Translate is { } t) translation = SampleVector(t.Interpolation, t.Input, t.Output, time, translation);
                    if (ch.Rotate is { } r) rotation = SampleRotation(r.Interpolation, r.Input, r.Output, time, rotation);
                    if (ch.Scale is { } sc) scale = SampleVector(sc.Interpolation, sc.Input, sc.Output, time, scale);
                    pose[k] = new PoseData { Translation = translation, Rotation = rotation, Scale = scale };
                }
                foreach (var (bone, world) in roots)
                {
                    ref var root = ref pose[bone];
                    root.Rotation = RlMath.Multiply(world.Rotation, root.Rotation);
                    root.Scale = RlMath.Mul(root.Scale, world.Scale);
                    root.Translation = RlMath.Mul(root.Translation, world.Scale);
                    root.Translation = RlMath.Rotate(root.Translation, world.Rotation);
                    root.Translation = RlMath.Add(root.Translation, world.Translation);
                }
                BuildPoseFromParents(bones, pose);
            }
            var animName = anim.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : ""; // whole (raylib cut names to 31 bytes)
            result[a] = new AnimationData { Name = animName, BoneCount = skin.Length, Frames = frames };
        }
        return result;
    }

    private static readonly float[] Identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    /// <summary>How an animation sampler finds values between its keys.</summary>
    private enum Interp { Linear, Step, CubicSpline }

    /// <summary>One animation channel: its key times, their values, and how values between keys are found.</summary>
    private readonly record struct Channel(Interp Interpolation, Accessor Input, Accessor Output);

    /// <summary>The channels that animate one bone; a null one leaves the node's own value.</summary>
    private struct BoneChannels
    {
        public Channel? Translate, Rotate, Scale;
    }

    private static Interp Interpolation(JsonElement sampler) =>
        !sampler.TryGetProperty("interpolation", out var i) ? Interp.Linear : i.GetString() switch
        {
            "LINEAR" => Interp.Linear,
            "STEP" => Interp.Step,
            "CUBICSPLINE" => Interp.CubicSpline,
            _ => Interp.Linear, // cgltf keeps its default for an unknown name
        };

    /// <summary>
    /// <c>GetPoseAtTimeGLTF</c>'s key search: the first interval holding <paramref name="time"/>. Before the first key
    /// the factor clamps to key 0; at or past the last key it holds the last key: factor 1 in the last interval, or for a channel
    /// without interpolation the last key itself (raylib fell back to key 0 with
    /// the last interval's times, so a clip's final frame, and every frame past a channel's end, showed key 1, and a
    /// one-shot clip such as a death snapped back towards its start). False when the times can't be read.
    /// </summary>
    private static bool FindKey(Accessor input, float time, ref Interp interpolation, out int keyframe, out float t, out float duration)
    {
        keyframe = 0;
        t = duration = 0;
        if (input.Count == 0) return false;
        float tstart = 0, tend = 0;
        Span<float> v = stackalloc float[1];
        for (var i = 0; i < input.Count - 1; i++)
        {
            if (!input.ReadFloat(i, v)) return false;
            tstart = v[0];
            if (!input.ReadFloat(i + 1, v)) return false;
            tend = v[0];
            if (tstart <= time && time < tend)
            {
                keyframe = i;
                break;
            }
            if (i == input.Count - 2 && time >= tend) keyframe = i; // at or past the last key: hold it
        }
        if (RlMath.FloatEquals(tend, tstart)) interpolation = Interp.Step; // constant, or a single key: no interpolation
        if (interpolation == Interp.Step && time >= tend) keyframe = input.Count - 1;
        duration = MathF.Max(tend - tstart, RlMath.Eps);
        t = (time - tstart) / duration;
        t = t < 0.0f ? 0.0f : t;
        t = t > 1.0f ? 1.0f : t;
        return true;
    }

    private static Vector3 SampleVector(Interp interpolation, Accessor input, Accessor output, float time, Vector3 current)
    {
        var cubic = interpolation == Interp.CubicSpline;
        if (!FindKey(input, time, ref interpolation, out var key, out var t, out _)) return current;
        if (output.Component != Component.F32) return current;
        if (output.NumComponents != 3) return current; // raylib would write a vec4 past the field
        Span<float> v = stackalloc float[3];
        switch (interpolation)
        {
            case Interp.Step:
                output.ReadFloat(cubic ? 3 * key + 1 : key, v); // a cubic key is in-tangent, value, out-tangent
                return new Vector3(v[0], v[1], v[2]);
            case Interp.Linear:
            {
                output.ReadFloat(key, v);
                var v1 = new Vector3(v[0], v[1], v[2]);
                output.ReadFloat(key + 1, v);
                return RlMath.Lerp(v1, new Vector3(v[0], v[1], v[2]), t);
            }
            default:
            {
                output.ReadFloat(3 * key + 1, v);
                var v1 = new Vector3(v[0], v[1], v[2]);
                output.ReadFloat(3 * key + 2, v);
                var tangent1 = new Vector3(v[0], v[1], v[2]);
                output.ReadFloat(3 * (key + 1) + 1, v);
                var v2 = new Vector3(v[0], v[1], v[2]);
                output.ReadFloat(3 * (key + 1), v);
                var tangent2 = new Vector3(v[0], v[1], v[2]);
                return RlMath.CubicHermite(v1, tangent1, v2, tangent2, t);
            }
        }
    }

    private static Quaternion SampleRotation(Interp interpolation, Accessor input, Accessor output, float time, Quaternion current)
    {
        var cubic = interpolation == Interp.CubicSpline;
        if (!FindKey(input, time, ref interpolation, out var key, out var t, out var duration)) return current;
        if (output.Component != Component.F32 || output.NumComponents != 4) return current;
        Span<float> v = stackalloc float[4];
        switch (interpolation)
        {
            case Interp.Step:
                output.ReadFloat(cubic ? 3 * key + 1 : key, v); // a cubic key is in-tangent, value, out-tangent
                return new Quaternion(v[0], v[1], v[2], v[3]);
            case Interp.Linear:
            {
                output.ReadFloat(key, v);
                var q1 = new Quaternion(v[0], v[1], v[2], v[3]);
                output.ReadFloat(key + 1, v);
                return RlMath.Slerp(q1, new Quaternion(v[0], v[1], v[2], v[3]), t);
            }
            default:
            {
                output.ReadFloat(3 * key + 1, v);
                var v1 = new Quaternion(v[0], v[1], v[2], v[3]);
                output.ReadFloat(3 * key + 2, v);
                var outTangent1 = new Quaternion(v[0], v[1], v[2], 0.0f);
                output.ReadFloat(3 * (key + 1) + 1, v);
                var v2 = new Quaternion(v[0], v[1], v[2], v[3]);
                output.ReadFloat(3 * (key + 1), v);
                var inTangent2 = new Quaternion(v[0], v[1], v[2], 0.0f);
                v1 = RlMath.Normalize(v1);
                v2 = RlMath.Normalize(v2);
                if (v1.X * v2.X + v1.Y * v2.Y + v1.Z * v2.Z + v1.W * v2.W < 0.0f) v2 = new Quaternion(-v2.X, -v2.Y, -v2.Z, -v2.W);
                outTangent1 = RlMath.ScaleQ(outTangent1, duration);
                inTangent2 = RlMath.ScaleQ(inTangent2, duration);
                return RlMath.CubicHermiteSpline(v1, outTangent1, v2, inTangent2, t);
            }
        }
    }

    /// <summary><c>BuildPoseFromParentJoints</c>: local poses to model space, skipping bones listed before their parent.</summary>
    private static void BuildPoseFromParents(BoneData[] bones, PoseData[] transforms)
    {
        for (var i = 0; i < bones.Length; i++)
        {
            var parent = bones[i].Parent;
            if (parent < 0 || parent > i) continue;
            ref var t = ref transforms[i];
            ref readonly var p = ref transforms[parent];
            t.Rotation = RlMath.Multiply(p.Rotation, t.Rotation);
            t.Scale = RlMath.Mul(t.Scale, p.Scale);
            t.Translation = RlMath.Mul(t.Translation, p.Scale);
            t.Translation = RlMath.Rotate(t.Translation, p.Rotation);
            t.Translation = RlMath.Add(t.Translation, p.Translation);
        }
    }

    /// <summary><c>LoadBoneInfoGLTF</c>: names (whole; raylib cut them to 31 bytes) and parents among the joints.</summary>
    private static BoneData[] Bones(Document doc, int[] joints)
    {
        var bones = new BoneData[joints.Length];
        for (var i = 0; i < joints.Length; i++)
        {
            var node = doc.Nodes[joints[i]];
            bones[i] = new BoneData(node.Name ?? "", node.Parent < 0 ? -1 : Array.IndexOf(joints, node.Parent));
        }
        return bones;
    }

    /// <summary>
    /// Sizes every vertex stream to the position count: attributes with fewer elements than POSITION (which raylib would
    /// read past) are padded with zeros, longer ones cut. Well-formed files are unchanged.
    /// </summary>
    private static void FitStreams(MeshData mesh)
    {
        var n = mesh.VertexCount;
        Fit(ref mesh.TexCoords, n * 2);
        Fit(ref mesh.TexCoords2, n * 2);
        Fit(ref mesh.Normals, n * 3);
        Fit(ref mesh.Tangents, n * 4);
        Fit(ref mesh.Colors, n * 4);

        static void Fit<T>(ref T[]? stream, int length)
        {
            if (stream == null || stream.Length == length) return;
            if (length == 0) stream = null;
            else Array.Resize(ref stream, length);
        }
    }

    private static int Mode(JsonElement primitive) => primitive.TryGetProperty("mode", out var m) ? Document.Int(m, "primitive mode") : 4;

    // ------------------------------------------------------------------ mesh attributes

    private static void LoadAttributes(Document doc, JsonElement primitive, MeshData mesh, float[] world, float[] normalMatrix)
    {
        if (!primitive.TryGetProperty("attributes", out var attributes)) return;
        foreach (var attribute in attributes.EnumerateObject())
        {
            var (kind, index) = AttributeKind(attribute.Name);
            var a = doc.Accessor(Document.Int(attribute.Value, $"attribute {attribute.Name}"));
            switch (kind)
            {
                case "POSITION":
                    if (mesh.Vertices != null || a.NumComponents != 3) break;
                    if (a.Component is Component.F32 or Component.U16 or Component.I16)
                    {
                        mesh.VertexCount = a.Count;
                        mesh.Vertices = ReadFloats(a, 3);
                        for (var k = 0; k < a.Count; k++) Store(mesh.Vertices, 3, k, RlMath.Transform(Load(mesh.Vertices, 3, k), world));
                    }
                    break;
                case "NORMAL":
                    if (mesh.Normals != null || a.NumComponents != 3) break;
                    if (a.Component is Component.F32 or Component.I16 or Component.U8 or Component.I8)
                    {
                        mesh.Normals = ReadFloats(a, 3);
                        var normalize = a.Component != Component.F32; // raylib normalizes only the integer formats
                        for (var k = 0; k < a.Count; k++)
                        {
                            var n = RlMath.Transform(Load(mesh.Normals, 3, k), normalMatrix);
                            Store(mesh.Normals, 3, k, normalize ? RlMath.Normalize(n) : n);
                        }
                    }
                    break;
                case "TANGENT":
                    if (mesh.Tangents != null || a.NumComponents != 4 || a.Component != Component.F32) break;
                    mesh.Tangents = ReadFloats(a, 4);
                    for (var k = 0; k < a.Count; k++)
                    {
                        var t = RlMath.Transform(new Vector3(mesh.Tangents[k * 4], mesh.Tangents[k * 4 + 1], mesh.Tangents[k * 4 + 2]), world);
                        mesh.Tangents[k * 4] = t.X;
                        mesh.Tangents[k * 4 + 1] = t.Y;
                        mesh.Tangents[k * 4 + 2] = t.Z;
                    }
                    break;
                case "TEXCOORD":
                {
                    float[]? uv = null;
                    if (a.NumComponents == 2)
                    {
                        if (a.Component == Component.F32) uv = ReadFloats(a, 2);
                        else if (a.Component == Component.U8)
                        {
                            uv = new float[a.Count * 2];
                            for (var k = 0; k < uv.Length; k++) uv[k] = a.ReadUInt(k / 2, k % 2) / 255.0f;
                        }
                        else if (a.Component == Component.U16)
                        {
                            uv = new float[a.Count * 2];
                            for (var k = 0; k < uv.Length; k++) uv[k] = a.ReadUInt(k / 2, k % 2) / 65535.0f;
                        }
                    }
                    if (index == 0) mesh.TexCoords = uv;
                    else if (index == 1) mesh.TexCoords2 = uv;
                    break;
                }
                case "COLOR":
                    if (mesh.Colors != null) break;
                    mesh.Colors = ReadColors(a);
                    break;
            }
        }
    }

    private static byte[]? ReadColors(Accessor a)
    {
        if (a.NumComponents == 3)
        {
            if (a.Component is not (Component.U8 or Component.U16 or Component.F32)) return null;
            var colors = new byte[a.Count * 4];
            for (var k = 0; k < a.Count; k++)
            {
                for (var c = 0; c < 3; c++) colors[k * 4 + c] = ColorByte(a, k, c);
                colors[k * 4 + 3] = 255;
            }
            return colors;
        }
        if (a.NumComponents == 4)
        {
            if (a.Component is not (Component.U8 or Component.U16 or Component.F32)) return null;
            var colors = new byte[a.Count * 4];
            for (var k = 0; k < a.Count; k++)
                for (var c = 0; c < 4; c++) colors[k * 4 + c] = ColorByte(a, k, c);
            return colors;
        }
        return null;
    }

    private static byte ColorByte(Accessor a, int k, int c) => a.Component switch
    {
        Component.U8 => (byte)a.ReadUInt(k, c),
        Component.U16 => (byte)(int)((float)a.ReadUInt(k, c) / 65535.0f * 255.0f),
        _ => (byte)(int)(a.ReadRawFloat(k, c) * 255.0f),
    };

    private static bool LoadSkinning(Document doc, JsonElement primitive, MeshData mesh)
    {
        var hasJoints = false;
        if (!primitive.TryGetProperty("attributes", out var attributes)) return false;
        foreach (var attribute in attributes.EnumerateObject())
        {
            var (kind, _) = AttributeKind(attribute.Name);
            if (kind == "JOINTS")
            {
                hasJoints = true;
                var a = doc.Accessor(Document.Int(attribute.Value, $"attribute {attribute.Name}"));
                if (a.NumComponents != 4 || a.Component is not (Component.U8 or Component.U16)) continue;
                mesh.BoneIndices = new byte[mesh.VertexCount * 4];
                var n = Math.Min(a.Count * 4, mesh.BoneIndices.Length);
                for (var b = 0; b < n; b++) mesh.BoneIndices[b] = (byte)a.ReadUInt(b / 4, b % 4); // u16 truncated, as raylib
            }
            else if (kind == "WEIGHTS")
            {
                var a = doc.Accessor(Document.Int(attribute.Value, $"attribute {attribute.Name}"));
                if (a.NumComponents != 4) continue;
                var scale = a.Component switch { Component.U8 => 255.0f, Component.U16 => 65535.0f, Component.F32 => 0f, _ => -1f };
                if (scale < 0) continue;
                mesh.BoneWeights = new float[mesh.VertexCount * 4];
                var n = Math.Min(a.Count * 4, mesh.BoneWeights.Length);
                for (var b = 0; b < n; b++)
                    mesh.BoneWeights[b] = scale == 0 ? a.ReadRawFloat(b / 4, b % 4) : a.ReadUInt(b / 4, b % 4) / scale;
            }
        }
        return hasJoints;
    }

    /// <summary>cgltf's attribute names: POSITION, NORMAL, TANGENT, TEXCOORD_n, COLOR_n, JOINTS_n, WEIGHTS_n.</summary>
    private static (string? Kind, int Index) AttributeKind(string name)
    {
        if (name.StartsWith('_')) return (null, 0);
        var us = name.IndexOf('_', StringComparison.Ordinal);
        var kind = us < 0 ? name : name[..us];
        if (kind is not ("POSITION" or "NORMAL" or "TANGENT" or "TEXCOORD" or "COLOR" or "JOINTS" or "WEIGHTS")) return (null, 0);
        var index = 0;
        if (us >= 0)
        {
            var digits = name.AsSpan(us + 1);
            var end = 0;
            while (end < digits.Length && char.IsAsciiDigit(digits[end])) end++;
            if (end > 0) index = int.Parse(digits[..end], System.Globalization.CultureInfo.InvariantCulture);
        }
        return (kind, index);
    }

    /// <summary>An attribute's components as floats, raw (no normalization), as raylib's <c>LOAD_ATTRIBUTE</c> casts them.</summary>
    private static float[] ReadFloats(Accessor a, int components)
    {
        var result = new float[a.Count * components];
        for (var k = 0; k < a.Count; k++)
            for (var c = 0; c < components; c++) result[k * components + c] = a.ReadRawFloat(k, c);
        return result;
    }

    private static Vector3 Load(float[] v, int stride, int k) => new(v[k * stride], v[k * stride + 1], v[k * stride + 2]);

    private static void Store(float[] v, int stride, int k, Vector3 value)
    {
        v[k * stride] = value.X;
        v[k * stride + 1] = value.Y;
        v[k * stride + 2] = value.Z;
    }

    // ------------------------------------------------------------------ materials

    private const int MapAlbedo = 0, MapMetalness = 1, MapNormal = 2, MapRoughness = 3, MapOcclusion = 4, MapEmission = 5;

    /// <summary><c>LoadMaterialDefault</c>: the white texture and colour on the albedo map, white on the metalness map.</summary>
    internal static void DefaultMaterial(ref MaterialData material, CpuModel cpu, int index)
    {
        material.Maps[MapAlbedo].Color = new Color(255, 255, 255, 255);
        material.Maps[MapMetalness].Color = new Color(255, 255, 255, 255);
        cpu.Textures.Add((index, MapAlbedo, null));
    }

    private static void LoadMaterial(Document doc, int i, CpuModel cpu, ImageDecoder decode)
    {
        var j = i + 1;
        ref var maps = ref cpu.Model.Materials[j].Maps;
        var json = doc.Array("materials")[i];
        cpu.Model.Materials[j].Pbr = GltfMaterials.Factors(json); // every factor, with or without a texture
        if (!json.TryGetProperty("pbrMetallicRoughness", out var pbr)) return; // raylib reads no maps without it

        if (doc.TextureImage(pbr, "baseColorTexture", decode) is { } albedo)
            cpu.SetTexture(j, MapAlbedo, albedo, doc.Nearest(pbr, "baseColorTexture"), doc.TextureSource(pbr, "baseColorTexture"));
        var baseColor = Document.Floats(pbr, "baseColorFactor", 4, 1.0f);
        maps[MapAlbedo].Color = new Color(ToByte(baseColor[0] * 255), ToByte(baseColor[1] * 255), ToByte(baseColor[2] * 255), ToByte(baseColor[3] * 255));

        if (pbr.TryGetProperty("metallicRoughnessTexture", out var mrTexture) && Document.HasTexture(mrTexture))
        {
            if (doc.TextureImage(pbr, "metallicRoughnessTexture", decode) is { Format: TextureFormat.Rgba8 } mr)
            {
                // Roughness from green, metalness from blue, as grey textures (sampled as (v, v, v, 1)).
                var roughness = new byte[mr.Width * mr.Height * 4];
                var metallic = new byte[mr.Width * mr.Height * 4];
                for (var p = 0; p < mr.Width * mr.Height; p++)
                {
                    roughness[p * 4] = roughness[p * 4 + 1] = roughness[p * 4 + 2] = mr.Pixels[p * 4 + 1];
                    metallic[p * 4] = metallic[p * 4 + 1] = metallic[p * 4 + 2] = mr.Pixels[p * 4 + 2];
                    roughness[p * 4 + 3] = metallic[p * 4 + 3] = 255;
                }
                var nearest = doc.Nearest(pbr, "metallicRoughnessTexture");
                cpu.SetTexture(j, MapRoughness, new ImageData(mr.Width, mr.Height, TextureFormat.Rgba8, roughness), nearest,
                    doc.TextureSource(pbr, "metallicRoughnessTexture", ImageChannel.Green));
                cpu.SetTexture(j, MapMetalness, new ImageData(mr.Width, mr.Height, TextureFormat.Rgba8, metallic), nearest,
                    doc.TextureSource(pbr, "metallicRoughnessTexture", ImageChannel.Blue));
            }
            maps[MapRoughness].Value = Document.Float(pbr, "roughnessFactor", 1.0f);
            maps[MapMetalness].Value = Document.Float(pbr, "metallicFactor", 1.0f);
        }
        if (doc.TextureImage(json, "normalTexture", decode) is { } normal)
            cpu.SetTexture(j, MapNormal, normal, doc.Nearest(json, "normalTexture"), doc.TextureSource(json, "normalTexture"));
        if (doc.TextureImage(json, "occlusionTexture", decode) is { } occlusion)
            cpu.SetTexture(j, MapOcclusion, occlusion, doc.Nearest(json, "occlusionTexture"), doc.TextureSource(json, "occlusionTexture"));
        if (json.TryGetProperty("emissiveTexture", out var emissiveTexture) && Document.HasTexture(emissiveTexture))
        {
            if (doc.TextureImage(json, "emissiveTexture", decode) is { } emissive)
                cpu.SetTexture(j, MapEmission, emissive, doc.Nearest(json, "emissiveTexture"), doc.TextureSource(json, "emissiveTexture"));
            var factor = Document.Floats(json, "emissiveFactor", 3, 0.0f);
            maps[MapEmission].Color = new Color(ToByte(factor[0] * 255), ToByte(factor[1] * 255), ToByte(factor[2] * 255), 255);
        }
    }

    /// <summary>C's float to <c>unsigned char</c> conversion as x64 compilers emit it (truncate to int, keep the low byte).</summary>
    internal static byte ToByte(float v) => unchecked((byte)(int)v);

    // ------------------------------------------------------------------ the document

    /// <summary>An accessor's component type, by its glTF (GL) number.</summary>
    private enum Component { None, I8 = 5120, U8 = 5121, I16 = 5122, U16 = 5123, U32 = 5125, F32 = 5126 }

    /// <summary>An accessor's raw view (cgltf's): element <c>k</c> at <c>offset + k·stride</c> in its buffer view.</summary>
    private sealed class Accessor
    {
        public int Count;
        public Component Component;
        public int NumComponents;
        public bool Normalized;
        public ArraySegment<byte> Data;
        public bool HasData;
        public int Offset;
        public int Stride;

        private int ComponentSize => Component switch { Component.I8 or Component.U8 => 1, Component.I16 or Component.U16 => 2, _ => 4 };

        private int At(int k, int c)
        {
            var at = Offset + k * Stride + c * ComponentSize;
            return k >= 0 && k < Count && at >= 0 && at + ComponentSize <= Data.Count ? at : -1;
        }

        /// <summary>A component as an unsigned integer (0 when out of range or without data).</summary>
        public uint ReadUInt(int k, int c)
        {
            var at = At(k, c);
            if (at < 0 || !HasData) return 0;
            var s = Data.AsSpan(at);
            return Component switch
            {
                Component.U8 => s[0],
                Component.I8 => (uint)(sbyte)s[0],
                Component.U16 => BinaryPrimitives.ReadUInt16LittleEndian(s),
                Component.I16 => (uint)BinaryPrimitives.ReadInt16LittleEndian(s),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(s),
            };
        }

        /// <summary>A component cast to float without normalization (<c>(float)value</c>).</summary>
        public float ReadRawFloat(int k, int c)
        {
            var at = At(k, c);
            if (at < 0 || !HasData) return 0;
            var s = Data.AsSpan(at);
            return Component switch
            {
                Component.F32 => BinaryPrimitives.ReadSingleLittleEndian(s),
                Component.U8 => s[0],
                Component.I8 => (sbyte)s[0],
                Component.U16 => BinaryPrimitives.ReadUInt16LittleEndian(s),
                Component.I16 => BinaryPrimitives.ReadInt16LittleEndian(s),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(s),
            };
        }

        /// <summary><c>cgltf_accessor_read_float</c>: an element's components, normalized integers converted.</summary>
        public bool ReadFloat(int k, Span<float> result)
        {
            if (result.Length < NumComponents) return false;
            if (!HasData)
            {
                result.Clear();
                return true;
            }
            if (k < 0 || k >= Count) return false;
            for (var c = 0; c < NumComponents; c++)
            {
                if (At(k, c) < 0) return false;
                result[c] = !Normalized || Component == Component.F32 ? ReadRawFloat(k, c) : Component switch
                {
                    Component.I16 => (short)ReadUInt(k, c) / 32767f,
                    Component.U16 => ReadUInt(k, c) / 65535f,
                    Component.I8 => (sbyte)ReadUInt(k, c) / 127f,
                    Component.U8 => ReadUInt(k, c) / 255f,
                    _ => 0,
                };
            }
            return true;
        }
    }

    /// <summary>A node: its parent (from the children lists), mesh, and cgltf's local transform fields.</summary>
    private sealed class Node
    {
        public int Index;
        public string? Name;
        public int Parent = -1;
        public int Mesh = -1;
        public Vector3 Translation;
        public Quaternion Rotation = Quaternion.Identity;
        public Vector3 Scale = Vector3.One;
        public float[]? Matrix;
    }

    /// <summary>The glTF JSON with SharpGLTF's loaded buffers and images.</summary>
    private sealed class Document
    {
        private readonly JsonElement _root;
        private readonly ModelRoot _gltf;
        private readonly Accessor?[] _accessors;
        private readonly Dictionary<string, List<JsonElement>> _arrays = new(StringComparer.Ordinal);

        public Node[] Nodes { get; }

        // Reads the node tree from the JSON as the file states it. A node's matrix, where given, wins over its translation,
        // rotation and scale.
        private Document(JsonElement root, ModelRoot gltf)
        {
            _root = root;
            _gltf = gltf;
            var nodes = Array("nodes");
            Nodes = new Node[nodes.Count];
            for (var i = 0; i < nodes.Count; i++)
            {
                var json = nodes[i];
                var node = Nodes[i] = new Node { Index = i };
                if (json.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) node.Name = n.GetString();
                if (json.TryGetProperty("mesh", out var m)) node.Mesh = Int(m, $"node {i}'s mesh");
                if (json.TryGetProperty("translation", out _))
                {
                    var t = Floats(json, "translation", 3, 0);
                    node.Translation = new Vector3(t[0], t[1], t[2]);
                }
                if (json.TryGetProperty("rotation", out _))
                {
                    var r = Floats(json, "rotation", 4, 0);
                    node.Rotation = new Quaternion(r[0], r[1], r[2], r[3]);
                }
                if (json.TryGetProperty("scale", out _))
                {
                    var s = Floats(json, "scale", 3, 1);
                    node.Scale = new Vector3(s[0], s[1], s[2]);
                }
                if (json.TryGetProperty("matrix", out _)) node.Matrix = Floats(json, "matrix", 16, 0);
            }
            for (var i = 0; i < nodes.Count; i++)
            {
                if (!nodes[i].TryGetProperty("children", out var children)) continue;
                foreach (var child in children.EnumerateArray())
                {
                    var c = Int(child, $"node {i}'s child");
                    if ((uint)c < (uint)Nodes.Length) Nodes[c].Parent = i;
                }
            }
            _accessors = new Accessor?[Array("accessors").Count];
        }

        /// <summary>Parses the file: the JSON (a GLB's first chunk), then SharpGLTF for buffers and images.</summary>
        public static Document Open(byte[] file, string name, SideFiles side)
        {
            ReadOnlyMemory<byte> json = file;
            if (file.Length >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(file) == 0x46546C67) // "glTF"
            {
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(12));
                if (length < 0 || 20 + length > file.Length) throw new InvalidDataException($"'{name}' is not a valid GLB file.");
                json = file.AsMemory(20, length);
            }
            JsonElement root;
            try
            {
                root = JsonDocument.Parse(json).RootElement;
            }
            catch (JsonException e)
            {
                throw new InvalidDataException($"'{name}' is not valid glTF: {e.Message}", e);
            }
            ModelRoot gltf;
            try
            {
                var context = ReadContext.Create(asset =>
                {
                    if (side.Read(asset) is { } bytes) return bytes;
                    // A missing image only loses its texture (raylib's LoadImage fails); a missing buffer fails the load.
                    if (IsImage(asset)) return System.Array.Empty<byte>();
                    throw new FileNotFoundException($"'{name}' needs '{asset}', which is missing.", asset);
                }).WithSettingsFrom(new ReadSettings { Validation = ValidationMode.Skip, JsonPreprocessor = ContainerOnly });
                using var stream = new MemoryStream(file, writable: false);
                gltf = context.ReadSchema2(stream);
            }
            catch (Exception e) when (e is not InvalidDataException and not OutOfMemoryException)
            {
                var missing = side.Missing.Count > 0 ? $" Missing: {string.Join(", ", side.Missing)}." : "";
                throw new InvalidDataException($"Could not load glTF '{name}': {e.Message}{missing}", e);
            }
            return new Document(root, gltf) { _side = side, _file = name, _binary = BinaryStart(file) };
        }

        private SideFiles? _side;
        private string _file = "";
        private long _binary; // where a GLB's binary chunk's data starts; 0 without one

        /// <summary>The offset of a GLB's binary chunk's data (header, JSON chunk, the chunk's own 8-byte header), or 0.</summary>
        private static long BinaryStart(byte[] file)
        {
            if (file.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(file) != 0x46546C67) return 0;
            var start = 20L + BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(12)) + 8;
            return start <= file.Length ? start : 0;
        }

        /// <summary>
        /// The document as SharpGLTF sees it: only the container (asset, buffers, buffer views, images). Everything else is
        /// read here from the JSON, so SharpGLTF's schema and link checks, stricter than cgltf's (empty arrays, undeclared or
        /// unsupported extensions), can't reject a file raylib loads.
        /// </summary>
        private static string ContainerOnly(string json)
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
            if (root == null) return json;
            var kept = new System.Text.Json.Nodes.JsonObject();
            foreach (var key in (ReadOnlySpan<string>)["asset", "buffers", "bufferViews", "images"])
                if (root[key] is { } node) kept[key] = node.DeepClone();
            if (kept["images"] is System.Text.Json.Nodes.JsonArray images)
                foreach (var image in images)
                    if (image is System.Text.Json.Nodes.JsonObject o) o.Remove("extensions");
            return kept.ToJsonString();
        }

        private static bool IsImage(string asset) =>
            Path.GetExtension(asset).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".gif" or ".qoi" or ".hdr" or ".psd" or ".webp" or ".ktx2" or ".dds";

        /// <summary>A root extension's object (<c>extensions.&lt;name&gt;</c>).</summary>
        public bool TryGetRootExtension(string name, out JsonElement extension)
        {
            extension = default;
            return _root.TryGetProperty("extensions", out var extensions) && extensions.ValueKind == JsonValueKind.Object
                && extensions.TryGetProperty(name, out extension) && extension.ValueKind == JsonValueKind.Object;
        }

        /// <summary>A buffer view's bytes.</summary>
        public ReadOnlySpan<byte> ViewBytes(int view)
        {
            if ((uint)view >= (uint)_gltf.LogicalBufferViews.Count) throw new InvalidDataException($"buffer view {view} doesn't exist");
            var content = _gltf.LogicalBufferViews[view].Content;
            return content.Array == null ? throw new InvalidDataException($"buffer view {view} has no data") : content.AsSpan();
        }

        /// <summary>A top-level array of the document (parsed once, then cached).</summary>
        public List<JsonElement> Array(string name)
        {
            if (_arrays.TryGetValue(name, out var cached)) return cached;
            List<JsonElement> list = _root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray()] : [];
            _arrays[name] = list;
            return list;
        }

        public IEnumerable<JsonElement> Primitives(int mesh)
        {
            var meshes = Array("meshes");
            if ((uint)mesh >= (uint)meshes.Count || !meshes[mesh].TryGetProperty("primitives", out var primitives)) return [];
            return primitives.EnumerateArray();
        }

        /// <summary>The joints of the first skin, or null without skins.</summary>
        public int[]? FirstSkinJoints()
        {
            var skins = Array("skins");
            if (skins.Count == 0) return null;
            if (!skins[0].TryGetProperty("joints", out var j)) return [];
            var joints = new int[j.GetArrayLength()];
            var i = 0;
            foreach (var e in j.EnumerateArray())
            {
                var node = Int(e, "skin 0's joint");
                if ((uint)node >= (uint)Nodes.Length) throw new InvalidDataException($"Skin 0's joint {i} is node {node}, which doesn't exist ({Nodes.Length} nodes).");
                joints[i++] = node;
            }
            return joints;
        }

        public Accessor Accessor(int index)
        {
            if ((uint)index >= (uint)_accessors.Length) throw new InvalidDataException($"Accessor {index} doesn't exist.");
            if (_accessors[index] is { } known) return known;
            var json = Array("accessors")[index];
            var count = json.TryGetProperty("count", out var c) ? Int(c, $"accessor {index}'s count") : 0;
            var component = json.TryGetProperty("componentType", out var ct) ? (Component)Int(ct, $"accessor {index}'s componentType") : Component.None;
            if (component is not (Component.I8 or Component.U8 or Component.I16 or Component.U16 or Component.U32 or Component.F32))
                throw new InvalidDataException($"Accessor {index} has an unknown componentType {(int)component}.");
            var a = new Accessor
            {
                Component = component,
                NumComponents = json.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() switch
                {
                    "SCALAR" => 1,
                    "VEC2" => 2,
                    "VEC3" => 3,
                    "VEC4" => 4,
                    "MAT2" => 4,
                    "MAT3" => 9,
                    "MAT4" => 16,
                    _ => 0,
                } : 0,
                Normalized = json.TryGetProperty("normalized", out var n) && n.ValueKind == JsonValueKind.True,
                Offset = json.TryGetProperty("byteOffset", out var o) ? Int(o, $"accessor {index}'s byteOffset") : 0,
            };
            if (a.NumComponents == 0) throw new InvalidDataException($"Accessor {index} has an unknown type.");
            if (count < 0 || a.Offset < 0) throw new InvalidDataException($"Accessor {index} has a negative count or byteOffset.");
            var elementSize = a.NumComponents * a.Component switch { Component.I8 or Component.U8 => 1, Component.I16 or Component.U16 => 2, _ => 4 };
            a.Stride = elementSize;
            if (json.TryGetProperty("bufferView", out var bv) && Int(bv, $"accessor {index}'s bufferView") is var view && (uint)view < (uint)_gltf.LogicalBufferViews.Count)
            {
                a.Data = _gltf.LogicalBufferViews[view].Content;
                a.HasData = a.Data.Array != null;
                var stride = Array("bufferViews")[view].TryGetProperty("byteStride", out var s) ? Int(s, $"buffer view {view}'s byteStride") : 0;
                if (stride < 0) throw new InvalidDataException($"Buffer view {view} has a negative byteStride.");
                if (stride != 0) a.Stride = stride;
            }
            // The count comes from the file: it must fit the data, or it would size arrays from nothing (a 6 GB
            // allocation for a 500M count). An accessor with no data (no buffer view) has no elements.
            var available = !a.HasData || a.Offset > a.Data.Count - elementSize ? 0 : (a.Data.Count - a.Offset - elementSize) / a.Stride + 1;
            if (a.HasData && count > available)
                throw new InvalidDataException($"Accessor {index} claims {count} elements, but its buffer view holds {available}.");
            a.Count = a.HasData ? count : 0;
            return _accessors[index] = a;
        }

        /// <summary>cgltf's local transform: the matrix, or translation, rotation and scale.</summary>
        private float[] LocalMatrix(int index)
        {
            var node = Nodes[index];
            if (node.Matrix != null) return (float[])node.Matrix.Clone();
            float tx = node.Translation.X, ty = node.Translation.Y, tz = node.Translation.Z;
            float qx = node.Rotation.X, qy = node.Rotation.Y, qz = node.Rotation.Z, qw = node.Rotation.W;
            float sx = node.Scale.X, sy = node.Scale.Y, sz = node.Scale.Z;
            return
            [
                (1 - 2 * qy * qy - 2 * qz * qz) * sx, (2 * qx * qy + 2 * qz * qw) * sx, (2 * qx * qz - 2 * qy * qw) * sx, 0f,
                (2 * qx * qy - 2 * qz * qw) * sy, (1 - 2 * qx * qx - 2 * qz * qz) * sy, (2 * qy * qz + 2 * qx * qw) * sy, 0f,
                (2 * qx * qz + 2 * qy * qw) * sz, (2 * qy * qz - 2 * qx * qw) * sz, (1 - 2 * qx * qx - 2 * qy * qy) * sz, 0f,
                tx, ty, tz, 1f,
            ];
        }

        /// <summary><c>cgltf_node_transform_world</c>.</summary>
        public float[] WorldMatrix(int index)
        {
            var lm = LocalMatrix(index);
            var visited = 0;
            for (var parent = Nodes[index].Parent; parent >= 0 && visited++ < Nodes.Length; parent = Nodes[parent].Parent)
            {
                var pm = LocalMatrix(parent);
                for (var i = 0; i < 4; i++)
                {
                    float l0 = lm[i * 4], l1 = lm[i * 4 + 1], l2 = lm[i * 4 + 2];
                    var r0 = l0 * pm[0] + l1 * pm[4] + l2 * pm[8];
                    var r1 = l0 * pm[1] + l1 * pm[5] + l2 * pm[9];
                    var r2 = l0 * pm[2] + l1 * pm[6] + l2 * pm[10];
                    lm[i * 4] = r0;
                    lm[i * 4 + 1] = r1;
                    lm[i * 4 + 2] = r2;
                }
                lm[12] += pm[12];
                lm[13] += pm[13];
                lm[14] += pm[14];
            }
            return lm;
        }

        public static bool HasTexture(JsonElement textureInfo) => textureInfo.TryGetProperty("index", out _);

        /// <summary>glTF's <c>NEAREST</c> filter (9728).</summary>
        private const int GlNearest = 9728;

        /// <summary>
        /// Whether <paramref name="owner"/>.<paramref name="property"/> (a texture info) asks for exact texels: its texture's
        /// sampler magnifies with <c>NEAREST</c> (pixel art, data). Those textures keep one level and point sampling.
        /// </summary>
        public bool Nearest(JsonElement owner, string property)
        {
            if (!owner.TryGetProperty(property, out var info) || !info.TryGetProperty("index", out var ti)) return false;
            var textures = Array("textures");
            if (ti.ValueKind != JsonValueKind.Number || !ti.TryGetInt32(out var texture) || (uint)texture >= (uint)textures.Count) return false;
            if (!textures[texture].TryGetProperty("sampler", out var si) || si.ValueKind != JsonValueKind.Number || !si.TryGetInt32(out var sampler)) return false;
            var samplers = Array("samplers");
            if ((uint)sampler >= (uint)samplers.Count) return false;
            return samplers[sampler].TryGetProperty("magFilter", out var mag) && mag.ValueKind == JsonValueKind.Number
                && mag.TryGetInt32(out var filter) && filter == GlNearest;
        }

        /// <summary>
        /// The decoded image of <paramref name="owner"/>.<paramref name="property"/> (a texture info), as raylib's
        /// <c>LoadImageFromCgltfImage</c> decodes it: data URIs as PNG, files by their extension, buffer views by MIME type.
        /// </summary>
        public ImageData? TextureImage(JsonElement owner, string property, ImageDecoder decode)
        {
            if (!owner.TryGetProperty(property, out var info) || !info.TryGetProperty("index", out var ti)) return null;
            var textures = Array("textures");
            var texture = Int(ti, "texture index");
            if ((uint)texture >= (uint)textures.Count || !textures[texture].TryGetProperty("source", out var src)) return null;
            var source = Int(src, "texture source");
            var images = Array("images");
            if ((uint)source >= (uint)images.Count || (uint)source >= (uint)_gltf.LogicalImages.Count) return null;
            var json = images[source];
            string? extension;
            if (json.TryGetProperty("uri", out var uri) && uri.GetString() is { } u)
            {
                if (u.Length > 5 && u.StartsWith("data:", StringComparison.Ordinal)) extension = u.Contains(',', StringComparison.Ordinal) ? ".png" : null;
                else
                {
                    var dot = u.LastIndexOf('.');
                    extension = dot >= 0 ? u[dot..] : null;
                }
            }
            else
            {
                var mime = json.TryGetProperty("mimeType", out var mt) ? mt.GetString() : null;
                extension = mime is "image/png" or "image\\/png" ? ".png" : mime is "image/jpeg" or "image\\/jpeg" ? ".jpg" : null;
                if (!json.TryGetProperty("bufferView", out _)) extension = null;
            }
            if (extension == null) return null;
            var content = _gltf.LogicalImages[source].Content;
            if (content.IsEmpty) return null;
            return decode(content.Content.Span, extension);
        }

        /// <summary>
        /// Where <see cref="TextureImage"/>'s image can be read again (texture streaming): a side file, or a byte
        /// range of the GLB or a side buffer. Null for data URIs, staged files and anything unusual: those load whole.
        /// </summary>
        public ImageSource? TextureSource(JsonElement owner, string property, ImageChannel channel = ImageChannel.All)
        {
            var info = owner.GetProperty(property);
            var json = Array("images")[Int(Array("textures")[Int(info.GetProperty("index"), "texture index")].GetProperty("source"), "texture source")];
            if (json.TryGetProperty("uri", out var uri) && uri.GetString() is { } u)
            {
                if (u.StartsWith("data:", StringComparison.Ordinal) || u.LastIndexOf('.') is var dot && dot < 0) return null;
                return _side?.PathOf(u) is { } path ? new ImageSource(path, 0, -1, u[dot..], channel) : null;
            }
            if (!json.TryGetProperty("bufferView", out var bv)) return null;
            var extension = json.TryGetProperty("mimeType", out var mt) && mt.GetString()?.EndsWith("jpeg", StringComparison.Ordinal) == true ? ".jpg" : ".png";
            var views = Array("bufferViews");
            var buffers = Array("buffers");
            var index = Int(bv, "image's bufferView");
            if ((uint)index >= (uint)views.Count) return null;
            var view = views[index];
            var buffer = view.TryGetProperty("buffer", out var b) ? Int(b, "buffer view's buffer") : -1;
            var offset = view.TryGetProperty("byteOffset", out var o) ? Int(o, "buffer view's byteOffset") : 0;
            var length = view.TryGetProperty("byteLength", out var n) ? Int(n, "buffer view's byteLength") : 0;
            if ((uint)buffer >= (uint)buffers.Count || offset < 0 || length <= 0) return null;
            if (!buffers[buffer].TryGetProperty("uri", out var file))
                return buffer == 0 && _binary > 0 && _side?.PathOf(_file) is { } self ? new ImageSource(self, _binary + offset, length, extension, channel) : null;
            if (file.GetString() is not { } f || f.StartsWith("data:", StringComparison.Ordinal)) return null;
            return _side?.PathOf(f) is { } side ? new ImageSource(side, offset, length, extension, channel) : null;
        }

        /// <summary>A float array property parsed as cgltf does (<c>atof</c> to double, then to float).</summary>
        public static float[] Floats(JsonElement owner, string property, int count, float fill)
        {
            var result = new float[count];
            System.Array.Fill(result, fill);
            if (!owner.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array) return result;
            var i = 0;
            foreach (var e in array.EnumerateArray())
            {
                if (i >= count) break;
                result[i++] = e.ValueKind == JsonValueKind.Number ? (float)e.GetDouble() : 0;
            }
            return result;
        }

        /// <summary>A JSON integer, or an <see cref="InvalidDataException"/> naming <paramref name="what"/>.</summary>
        public static int Int(JsonElement value, string what) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i) ? i : throw new InvalidDataException($"glTF {what} is not an integer: {value}.");

        public static float Float(JsonElement owner, string property, float fallback) =>
            owner.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : fallback;
    }
}
