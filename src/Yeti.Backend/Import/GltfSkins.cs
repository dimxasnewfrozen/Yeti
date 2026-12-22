using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace Yeti.Backend;

/// <summary>
/// What every backend's glTF import reads from the file itself rather than from raylib's semantics (M24 A8): skin 0's
/// <c>inverseBindMatrices</c> and the full names of joints and animations. Both importers (raylib's native loader and the
/// SDL3/Vulkan port of it) take the bind pose from the joints' rest pose and keep names in 32-byte fields; this puts the
/// file's own bind pose and names back.
/// </summary>
internal static class GltfSkins
{
    /// <summary>
    /// How far (relative to the matrix's largest element) an inverse bind matrix may sit from the rest pose and still count
    /// as the same bind pose. Within it the importer's rest-pose bind is kept bit for bit, so files whose two poses agree
    /// import exactly as before.
    /// </summary>
    internal const float SameBindTolerance = 1e-4f;

    /// <summary>
    /// Replaces <paramref name="model"/>'s bind pose with skin 0's inverse bind matrices where they differ from the rest
    /// pose the importer used (glTF: the bind pose is the inverse bind matrices; the rest pose only fills joints without
    /// keys). Meshes the importer bound rigidly to a joint (a mesh without joints under a joint node) are moved so they
    /// still follow that joint as they did at rest. Returns the number of bones whose bind pose changed. A file without
    /// inverse bind matrices, or one whose matrices can't be read, is left as imported (with a warning for the latter).
    /// </summary>
    /// <param name="model">The imported model: bones in skin 0's joint order, meshes in the importers' order (each node
    /// with a mesh in node order, each of its triangle primitives).</param>
    /// <param name="file">The .gltf or .glb file's bytes.</param>
    /// <param name="side">Reads a buffer the file refers to by URI, relative to it; null when it's missing.</param>
    /// <param name="name">The file's name, for warnings.</param>
    public static int ApplyInverseBinds(ModelData model, ReadOnlySpan<byte> file, Func<string, byte[]?> side, string name)
    {
        if (model.Bones.Length == 0 || model.BindPose.Length != model.Bones.Length) return 0;
        Gltf doc;
        try
        {
            doc = Gltf.Parse(file);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or FormatException)
        {
            return 0; // the importer accepted the file; a part it doesn't need is unreadable
        }
        using var _ = doc;
        if (!doc.TrySkin(out var skin) || !skin.TryGetProperty("inverseBindMatrices", out var ibmIndex)) return 0;
        var joints = doc.Joints(skin);
        if (joints.Length != model.Bones.Length) return 0;
        float[]? ibm;
        try
        {
            ibm = doc.ReadMat4s(ibmIndex.GetInt32(), joints.Length, side);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or FormatException or ArgumentException)
        {
            ibm = null;
        }
        if (ibm == null)
        {
            (model.Warnings ??= []).Add($"'{name}': skin 0's inverse bind matrices can't be read; the rest pose is used as the bind pose.");
            return 0;
        }

        var meshWorld = doc.SkinnedMeshWorld();
        var changed = new Matrix4x4?[joints.Length];
        var count = 0;
        for (var b = 0; b < joints.Length; b++)
        {
            var inverse = Mat(ibm.AsSpan(b * 16, 16));
            if (!Matrix4x4.Invert(inverse, out var bind)) continue;
            bind *= meshWorld;
            var rest = ToMatrix(model.BindPose[b]);
            if (Same(bind, rest) || !Matrix4x4.Decompose(bind, out var scale, out var rotation, out var translation)) continue;
            model.BindPose[b] = new PoseData { Translation = translation, Rotation = Quaternion.Normalize(rotation), Scale = scale };
            changed[b] = rest;
            count++;
        }
        if (count > 0) MoveRigidAttachments(model, doc, joints, changed, name);
        return count;
    }

    /// <summary>
    /// Meshes bound rigidly to a joint were placed at the joint's rest pose; under the new bind pose they'd move by the
    /// difference, so their vertices are carried from the rest pose to the bind pose (the skin matrix then takes them back).
    /// </summary>
    private static void MoveRigidAttachments(ModelData model, Gltf doc, int[] joints, Matrix4x4?[] restOfChanged, string name)
    {
        var rigid = doc.RigidAttachments(joints);
        if (rigid.Count != model.Meshes.Length)
        {
            (model.Warnings ??= []).Add($"'{name}': its meshes don't match the importer's; meshes bound to a joint keep the rest pose.");
            return;
        }
        for (var m = 0; m < rigid.Count; m++)
        {
            var bone = rigid[m];
            if (bone < 0 || restOfChanged[bone] is not { } rest || !Matrix4x4.Invert(rest, out var toLocal)) continue;
            var move = toLocal * ToMatrix(model.BindPose[bone]);
            Transform(model.Meshes[m], move);
        }
    }

    private static void Transform(MeshData mesh, in Matrix4x4 m)
    {
        if (!Matrix4x4.Invert(m, out var inverse)) return;
        var normalMatrix = Matrix4x4.Transpose(inverse);
        var v = mesh.Vertices;
        if (v != null)
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                var p = Vector3.Transform(new Vector3(v[i], v[i + 1], v[i + 2]), m);
                (v[i], v[i + 1], v[i + 2]) = (p.X, p.Y, p.Z);
            }
        var n = mesh.Normals;
        if (n != null)
            for (var i = 0; i + 2 < n.Length; i += 3)
            {
                var d = Unit(Vector3.TransformNormal(new Vector3(n[i], n[i + 1], n[i + 2]), normalMatrix));
                (n[i], n[i + 1], n[i + 2]) = (d.X, d.Y, d.Z);
            }
        var t = mesh.Tangents;
        if (t != null)
            for (var i = 0; i + 3 < t.Length; i += 4)
            {
                var d = Unit(Vector3.TransformNormal(new Vector3(t[i], t[i + 1], t[i + 2]), m));
                (t[i], t[i + 1], t[i + 2]) = (d.X, d.Y, d.Z);
            }
    }

    private static Vector3 Unit(Vector3 v) => v.LengthSquared() > 0f ? Vector3.Normalize(v) : v;

    /// <summary>The names of the file's animations in file order (an unnamed one is ""), or null when it can't be read.</summary>
    public static string[]? AnimationNames(ReadOnlySpan<byte> file)
    {
        try
        {
            using var doc = Gltf.Parse(file);
            var animations = doc.Array("animations");
            var names = new string[animations.Count];
            for (var i = 0; i < names.Length; i++) names[i] = Name(animations[i]);
            return names;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The names of skin 0's joints in joint order (an unnamed one is ""), or null without a readable skin.</summary>
    public static string[]? JointNames(ReadOnlySpan<byte> file)
    {
        try
        {
            using var doc = Gltf.Parse(file);
            if (!doc.TrySkin(out var skin)) return null;
            var joints = doc.Joints(skin);
            var nodes = doc.Array("nodes");
            var names = new string[joints.Length];
            for (var i = 0; i < names.Length; i++) names[i] = (uint)joints[i] < (uint)nodes.Count ? Name(nodes[joints[i]]) : "";
            return names;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static string Name(JsonElement e) => e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";

    /// <summary>Whether two transforms are the same within <see cref="SameBindTolerance"/> of the larger's scale.</summary>
    internal static bool Same(in Matrix4x4 a, in Matrix4x4 b)
    {
        Span<float> x = stackalloc float[16];
        Span<float> y = stackalloc float[16];
        Copy(a, x);
        Copy(b, y);
        var largest = 1f;
        for (var i = 0; i < 16; i++) largest = MathF.Max(largest, MathF.Max(MathF.Abs(x[i]), MathF.Abs(y[i])));
        var limit = SameBindTolerance * largest;
        for (var i = 0; i < 16; i++)
            if (!(MathF.Abs(x[i] - y[i]) <= limit)) return false;
        return true;
    }

    private static void Copy(in Matrix4x4 m, Span<float> to)
    {
        (to[0], to[1], to[2], to[3]) = (m.M11, m.M12, m.M13, m.M14);
        (to[4], to[5], to[6], to[7]) = (m.M21, m.M22, m.M23, m.M24);
        (to[8], to[9], to[10], to[11]) = (m.M31, m.M32, m.M33, m.M34);
        (to[12], to[13], to[14], to[15]) = (m.M41, m.M42, m.M43, m.M44);
    }

    /// <summary>A pose as a matrix: scale, then rotate, then translate (System.Numerics row-vector order).</summary>
    internal static Matrix4x4 ToMatrix(in PoseData p) =>
        Matrix4x4.CreateScale(p.Scale) * Matrix4x4.CreateFromQuaternion(p.Rotation) * Matrix4x4.CreateTranslation(p.Translation);

    /// <summary>A glTF (column-major) matrix as System.Numerics' row-vector matrix: the same 16 floats in order.</summary>
    internal static Matrix4x4 Mat(ReadOnlySpan<float> m) => new(
        m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);

    /// <summary>The JSON of a .gltf or .glb with its GLB binary chunk, read just far enough for skins.</summary>
    private sealed class Gltf : IDisposable
    {
        private readonly JsonDocument _json;
        private readonly byte[]? _bin;
        private readonly Dictionary<string, List<JsonElement>> _arrays = new(StringComparer.Ordinal);

        private Gltf(JsonDocument json, byte[]? bin)
        {
            _json = json;
            _bin = bin;
        }

        public JsonElement Root => _json.RootElement;

        public void Dispose() => _json.Dispose();

        public static Gltf Parse(ReadOnlySpan<byte> file)
        {
            byte[]? bin = null;
            var json = file;
            if (file.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(file) == 0x46546C67) // "glTF"
            {
                if (file.Length < 20) throw new InvalidDataException("GLB too short");
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(file[12..]);
                if (length < 0 || 20L + length > file.Length) throw new InvalidDataException("GLB JSON chunk out of range");
                json = file.Slice(20, length);
                var next = 20 + ((length + 3) & ~3);
                if (next + 8 <= file.Length && BinaryPrimitives.ReadUInt32LittleEndian(file[(next + 4)..]) == 0x004E4942) // "BIN\0"
                {
                    var binLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(file[next..]);
                    if (binLength >= 0 && next + 8L + binLength <= file.Length) bin = file.Slice(next + 8, binLength).ToArray();
                }
            }
            var doc = JsonDocument.Parse(json.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                throw new InvalidDataException("glTF root isn't an object");
            }
            return new Gltf(doc, bin);
        }

        public List<JsonElement> Array(string name)
        {
            if (_arrays.TryGetValue(name, out var cached)) return cached;
            List<JsonElement> list = Root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray()] : [];
            return _arrays[name] = list;
        }

        public bool TrySkin(out JsonElement skin)
        {
            var skins = Array("skins");
            skin = skins.Count > 0 ? skins[0] : default;
            return skins.Count > 0 && skin.ValueKind == JsonValueKind.Object;
        }

        public int[] Joints(JsonElement skin)
        {
            if (!skin.TryGetProperty("joints", out var j) || j.ValueKind != JsonValueKind.Array) return [];
            var joints = new int[j.GetArrayLength()];
            var i = 0;
            foreach (var e in j.EnumerateArray()) joints[i++] = e.GetInt32();
            return joints;
        }

        /// <summary><paramref name="count"/> MAT4 floats from accessor <paramref name="index"/>, or null when they aren't there.</summary>
        public float[]? ReadMat4s(int index, int count, Func<string, byte[]?> side)
        {
            var accessors = Array("accessors");
            if ((uint)index >= (uint)accessors.Count) return null;
            var a = accessors[index];
            if (Int(a, "componentType", 0) != 5126 || !a.TryGetProperty("type", out var type) || type.GetString() != "MAT4") return null;
            if (Int(a, "count", 0) < count || !a.TryGetProperty("bufferView", out var bvIndex)) return null;
            var views = Array("bufferViews");
            var view = bvIndex.GetInt32();
            if ((uint)view >= (uint)views.Count) return null;
            var bv = views[view];
            var buffer = Buffer(Int(bv, "buffer", -1), side);
            if (buffer == null) return null;
            var start = (long)Int(bv, "byteOffset", 0) + Int(a, "byteOffset", 0);
            var stride = Int(bv, "byteStride", 0);
            if (stride == 0) stride = 64;
            var viewEnd = (long)Int(bv, "byteOffset", 0) + Int(bv, "byteLength", 0);
            if (start < 0 || stride < 64 || count > 0 && start + (long)(count - 1) * stride + 64 > Math.Min(viewEnd, buffer.Length)) return null;
            var result = new float[count * 16];
            for (var e = 0; e < count; e++)
                for (var k = 0; k < 16; k++)
                    result[e * 16 + k] = BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan((int)(start + (long)e * stride + k * 4), 4));
            return result;
        }

        private byte[]? Buffer(int index, Func<string, byte[]?> side)
        {
            var buffers = Array("buffers");
            if ((uint)index >= (uint)buffers.Count) return null;
            if (!buffers[index].TryGetProperty("uri", out var u) || u.ValueKind != JsonValueKind.String) return index == 0 ? _bin : null;
            var uri = u.GetString() ?? "";
            if (uri.StartsWith("data:", StringComparison.Ordinal))
            {
                var comma = uri.IndexOf(',', StringComparison.Ordinal);
                return comma > 0 && uri.AsSpan(0, comma).EndsWith(";base64", StringComparison.Ordinal) ? Convert.FromBase64String(uri[(comma + 1)..]) : null;
            }
            return side(uri) ?? (Uri.UnescapeDataString(uri) is var unescaped && unescaped != uri ? side(unescaped) : null);
        }

        /// <summary>
        /// The world transform of the first node that draws skin 0 (identity without one): the importers bake a mesh
        /// node's world transform into its vertices, so the bind pose is placed in the same space.
        /// </summary>
        public Matrix4x4 SkinnedMeshWorld()
        {
            var nodes = Array("nodes");
            for (var i = 0; i < nodes.Count; i++)
                if (nodes[i].TryGetProperty("mesh", out _) && Int(nodes[i], "skin", -1) == 0) return World(i);
            return Matrix4x4.Identity;
        }

        /// <summary>Per importer mesh (node order, triangle primitives): the joint it is bound rigidly to, or -1.</summary>
        public List<int> RigidAttachments(int[] joints)
        {
            var nodes = Array("nodes");
            var meshes = Array("meshes");
            var parents = Parents();
            var result = new List<int>();
            for (var i = 0; i < nodes.Count; i++)
            {
                var mesh = Int(nodes[i], "mesh", -1);
                if ((uint)mesh >= (uint)meshes.Count || !meshes[mesh].TryGetProperty("primitives", out var primitives)) continue;
                var parent = parents[i];
                var bone = parent >= 0 && !nodes[parent].TryGetProperty("mesh", out _) ? System.Array.IndexOf(joints, parent) : -1;
                foreach (var p in primitives.EnumerateArray())
                {
                    if (Int(p, "mode", 4) != 4) continue;
                    var hasJoints = p.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object
                        && attributes.EnumerateObject().Any(a => a.Name.StartsWith("JOINTS", StringComparison.Ordinal));
                    result.Add(hasJoints ? -1 : bone);
                }
            }
            return result;
        }

        private int[] Parents()
        {
            var nodes = Array("nodes");
            var parents = new int[nodes.Count];
            System.Array.Fill(parents, -1);
            for (var i = 0; i < nodes.Count; i++)
                if (nodes[i].TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                    foreach (var c in children.EnumerateArray())
                        if (c.GetInt32() is var child && (uint)child < (uint)parents.Length) parents[child] = i;
            return parents;
        }

        private Matrix4x4 World(int index)
        {
            var nodes = Array("nodes");
            var parents = Parents();
            var world = Matrix4x4.Identity;
            for (int n = index, steps = 0; n >= 0 && n < nodes.Count && steps++ <= nodes.Count; n = parents[n]) world *= Local(nodes[n]);
            return world;
        }

        private static Matrix4x4 Local(JsonElement node)
        {
            if (Floats(node, "matrix", 16) is { } m) return Mat(m);
            var t = Floats(node, "translation", 3);
            var r = Floats(node, "rotation", 4);
            var s = Floats(node, "scale", 3);
            var scale = s == null ? Vector3.One : new Vector3(s[0], s[1], s[2]);
            var rotation = r == null ? Quaternion.Identity : new Quaternion(r[0], r[1], r[2], r[3]);
            var translation = t == null ? Vector3.Zero : new Vector3(t[0], t[1], t[2]);
            return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(translation);
        }

        private static float[]? Floats(JsonElement e, string name, int n)
        {
            if (!e.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() < n) return null;
            var result = new float[n];
            for (var i = 0; i < n; i++) result[i] = a[i].GetSingle();
            return result;
        }

        private static int Int(JsonElement e, string name, int fallback) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : fallback;
    }
}
