using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Yeti.Import.Fbx;

/// <summary>
/// Limits and choices for converting FBX files. FBX files are untrusted input (a mod, a downloaded asset), so every
/// count has a ceiling; a file over one fails with a clear message instead of exhausting memory.
/// </summary>
public sealed record FbxImportOptions
{
    /// <summary>The largest FBX file accepted, in bytes (default 256 MB).</summary>
    public long MaxFileBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>The memory ufbx may use while loading, per allocator, in MB (default 1024).</summary>
    public int MaxMemoryMb { get; init; } = 1024;

    /// <summary>The deepest node hierarchy accepted (default 256).</summary>
    public int MaxNodeDepth { get; init; } = 256;

    /// <summary>The most nodes accepted (default 65,536).</summary>
    public int MaxNodes { get; init; } = 65536;

    /// <summary>The most triangle corners across all meshes, before welding (default 24 million: 8 million triangles).</summary>
    public long MaxCorners { get; init; } = 24_000_000;

    /// <summary>The most keys in one baked animation channel (default 1,000,000).</summary>
    public int MaxAnimationKeys { get; init; } = 1_000_000;

    /// <summary>The frame rate used when neither the sidecar nor the file gives one (default 30).</summary>
    public double DefaultFrameRate { get; init; } = 30;
}

/// <summary>
/// Converts FBX files to glTF binary (<c>.glb</c>) with ufbx (docs/design/shipping-essentials.md 4.1), so FBX models
/// load through the same glTF importer as everything else: meshes per material, skinning, baked animation clips and
/// metallic-roughness materials. Used at import time by <see cref="FbxProcessor"/>, and at run time only by games
/// that opt in with <see cref="FbxRuntimeFiles"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Space:</b> right-handed, Y up, metres, with pivots and geometry transforms baked; UVs flipped to glTF's top-left origin.</item>
/// <item><b>Meshes:</b> triangulated, one glTF primitive per material, identical corners welded.</item>
/// <item><b>Skinning:</b> the 4 strongest weights per vertex, renormalized; inverse bind matrices from the skin clusters.</item>
/// <item><b>Animations:</b> each animation stack becomes one glTF animation, sampled at the frame rate with linear
/// interpolation. Channels that never move from the rest pose are dropped.</item>
/// <item><b>Materials:</b> base colour, metallic, roughness, emissive, normal map and alpha mode; textures stay external
/// files referenced by relative path (absolute paths and <c>..</c> are reduced to the file name), or are embedded
/// when the FBX embeds PNG or JPEG data.</item>
/// <item><b>Dropped, with a warning:</b> blend shapes (Yeti has no morph targets yet). Cameras and lights are ignored.</item>
/// </list>
/// </remarks>
public static class FbxConverter
{
    /// <summary>The ufbx version the native library was built from, as <c>major.minor.patch</c>; null when it can't be loaded.</summary>
    public static string? NativeVersion
    {
        get
        {
            try
            {
                var v = YetiFbxNative.UfbxVersion();
                return string.Create(CultureInfo.InvariantCulture, $"{v / 1000000}.{v / 1000 % 1000}.{v % 1000}");
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return null;
            }
        }
    }

    /// <summary>Whether the native converter is available on this platform (win-x64 and linux-x64 are built by CI).</summary>
    public static bool IsAvailable => NativeVersion is not null;

    /// <summary>Converts an FBX file's bytes to a GLB.</summary>
    /// <param name="fbx">The FBX file (binary or ASCII).</param>
    /// <param name="settings">The asset's import settings (frame rate, scale); null for the defaults.</param>
    /// <param name="options">Limits; null for the defaults.</param>
    /// <param name="warnings">Receives what was dropped or adjusted; may be null.</param>
    /// <exception cref="InvalidDataException">The file isn't valid FBX, or exceeds a limit in <paramref name="options"/>.</exception>
    /// <exception cref="DllNotFoundException">The native converter isn't available (see <see cref="IsAvailable"/>).</exception>
    public static byte[] ConvertToGlb(ReadOnlySpan<byte> fbx, ImportSettings? settings = null, FbxImportOptions? options = null, ICollection<string>? warnings = null)
    {
        settings ??= ImportSettings.Default;
        options ??= new FbxImportOptions();
        if (fbx.Length > options.MaxFileBytes)
            throw new InvalidDataException($"the FBX file is {fbx.Length} bytes, over the limit of {options.MaxFileBytes} (FbxImportOptions.MaxFileBytes)");
        if (fbx.IsEmpty) throw new InvalidDataException("the FBX file is empty");

        using var scene = FbxScene.Open(fbx, options);
        return new Conversion(scene, settings, options, warnings).Run();
    }

    /// <summary>One conversion's state.</summary>
    private sealed class Conversion(FbxScene scene, ImportSettings settings, FbxImportOptions options, ICollection<string>? warnings)
    {
        private readonly GlbBuilder _glb = new();
        private readonly Dictionary<int, int> _textures = [];
        private YetiFbxNative.Node[] _nodes = [];

        public byte[] Run()
        {
            var info = scene.Info();
            if (info.NodeCount > options.MaxNodes)
                throw new InvalidDataException($"the FBX file has {info.NodeCount} nodes, over the limit of {options.MaxNodes} (FbxImportOptions.MaxNodes)");
            for (var i = 0; i < Math.Min(info.WarningCount, 32); i++) warnings?.Add("ufbx: " + scene.Warning(i));
            if (info.BlendShapeCount > 0)
                warnings?.Add($"{info.BlendShapeCount} blend shape(s) dropped: Yeti has no morph targets yet");

            var materials = new int[info.MaterialCount];
            for (var m = 0; m < info.MaterialCount; m++) materials[m] = AddMaterial(m);

            var meshes = new int[info.MeshCount];
            var skinned = new bool[info.MeshCount];
            var jointCounts = new int[info.MeshCount];
            long corners = 0;
            for (var m = 0; m < info.MeshCount; m++)
            {
                var mesh = scene.Mesh(m);
                jointCounts[m] = mesh.JointCount;
                skinned[m] = mesh.JointCount > 0;
                meshes[m] = AddMesh(m, mesh, materials, ref corners);
            }

            _nodes = new YetiFbxNative.Node[info.NodeCount];
            var children = new List<int>[info.NodeCount];
            for (var i = 0; i < info.NodeCount; i++)
            {
                _nodes[i] = scene.Node(i);
                children[i] = [];
            }
            for (var i = 0; i < info.NodeCount; i++)
            {
                var parent = _nodes[i].Parent;
                if (parent >= info.NodeCount) throw new InvalidDataException("node parent out of range");
                if (parent >= 0) children[parent].Add(i);
            }

            // Skins: one per skinned mesh, used by every node that instances it.
            var skins = new int[info.MeshCount];
            Array.Fill(skins, -1);
            for (var m = 0; m < info.MeshCount; m++)
                if (skinned[m] && meshes[m] >= 0) skins[m] = AddSkin(m, jointCounts[m], info.NodeCount);

            for (var i = 0; i < info.NodeCount; i++)
            {
                var n = _nodes[i];
                var node = new JsonObject { ["name"] = scene.NodeName(i) };
                if (n.Mesh >= 0 && n.Mesh < info.MeshCount && meshes[n.Mesh] >= 0)
                {
                    node["mesh"] = meshes[n.Mesh];
                    if (skins[n.Mesh] >= 0) node["skin"] = skins[n.Mesh];
                }
                if (n.Tx != 0 || n.Ty != 0 || n.Tz != 0) node["translation"] = GlbBuilder.ToArray([n.Tx, n.Ty, n.Tz]);
                var q = Quaternion.Normalize(new Quaternion(n.Rx, n.Ry, n.Rz, n.Rw));
                if (!float.IsFinite(q.W)) q = Quaternion.Identity;
                if (q != Quaternion.Identity) node["rotation"] = GlbBuilder.ToArray([q.X, q.Y, q.Z, q.W]);
                if (n.Sx != 1 || n.Sy != 1 || n.Sz != 1) node["scale"] = GlbBuilder.ToArray([n.Sx, n.Sy, n.Sz]);
                if (children[i].Count > 0)
                {
                    var list = new JsonArray();
                    foreach (var c in children[i]) list.Add(c);
                    node["children"] = list;
                }
                _glb.Nodes.Add(node);
            }

            var roots = new List<int>();
            for (var i = 0; i < info.NodeCount; i++)
                if (_nodes[i].Parent < 0) roots.Add(i);
            if (settings.Scale != 1f)
            {
                // A wrapper keeps animated root channels intact; it is the only node the converter adds.
                var wrapper = new JsonObject { ["name"] = "FbxImportScale", ["scale"] = GlbBuilder.ToArray([settings.Scale, settings.Scale, settings.Scale]) };
                var list = new JsonArray();
                foreach (var r in roots) list.Add(r);
                wrapper["children"] = list;
                _glb.Nodes.Add(wrapper);
                _glb.SceneNodes.Add(_glb.Nodes.Count - 1);
            }
            else
            {
                foreach (var r in roots) _glb.SceneNodes.Add(r);
            }

            var rate = settings.FrameRate ?? (info.FramesPerSecond > 0 && info.FramesPerSecond <= 1000 ? info.FramesPerSecond : options.DefaultFrameRate);
            for (var a = 0; a < info.AnimCount; a++) AddAnimation(a, rate, info.NodeCount);

            return _glb.Build($"Yeti.Import.Fbx (ufbx {FbxConverter.NativeVersion})");
        }

        private int AddMesh(int m, YetiFbxNative.Mesh mesh, int[] materials, ref long corners)
        {
            var primitives = new JsonArray();
            for (var p = 0; p < mesh.PartCount; p++)
            {
                var part = scene.Part(m, p);
                corners += part.TriangleCount * 3L;
                if (corners > options.MaxCorners)
                    throw new InvalidDataException($"the FBX file has more than {options.MaxCorners} triangle corners (FbxImportOptions.MaxCorners)");
                if (part.TriangleCount == 0) continue;
                var raw = scene.PartVertices(m, p, part.TriangleCount * 3);
                primitives.Add(AddPrimitive(raw, mesh, part.Material >= 0 && part.Material < materials.Length ? materials[part.Material] : -1));
            }
            if (primitives.Count == 0) return -1;
            _glb.Meshes.Add(new JsonObject { ["name"] = scene.MeshName(m), ["primitives"] = primitives });
            return _glb.Meshes.Count - 1;
        }

        private JsonObject AddPrimitive(YetiFbxNative.Vertex[] raw, YetiFbxNative.Mesh mesh, int material)
        {
            // Weld identical corners.
            var unique = new List<YetiFbxNative.Vertex>(raw.Length / 2);
            var lookup = new Dictionary<YetiFbxNative.Vertex, uint>(raw.Length / 2, VertexComparer.Instance);
            var indices = new uint[raw.Length];
            for (var i = 0; i < raw.Length; i++)
            {
                if (!lookup.TryGetValue(raw[i], out var index))
                {
                    index = (uint)unique.Count;
                    lookup.Add(raw[i], index);
                    unique.Add(raw[i]);
                }
                indices[i] = index;
            }

            var n = unique.Count;
            var attributes = new JsonObject();
            var positions = new float[n * 3];
            for (var i = 0; i < n; i++) (positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]) = (unique[i].Px, unique[i].Py, unique[i].Pz);
            attributes["POSITION"] = _glb.AddFloats(positions, "VEC3", minMax: true);
            if (mesh.HasNormals != 0)
            {
                var normals = new float[n * 3];
                for (var i = 0; i < n; i++)
                {
                    var v = Vector3.Normalize(new Vector3(unique[i].Nx, unique[i].Ny, unique[i].Nz));
                    if (!float.IsFinite(v.X)) v = Vector3.UnitY;
                    (normals[i * 3], normals[i * 3 + 1], normals[i * 3 + 2]) = (v.X, v.Y, v.Z);
                }
                attributes["NORMAL"] = _glb.AddFloats(normals, "VEC3");
            }
            if (mesh.HasTangents != 0)
            {
                var tangents = new float[n * 4];
                for (var i = 0; i < n; i++)
                {
                    var t = Vector3.Normalize(new Vector3(unique[i].Tx, unique[i].Ty, unique[i].Tz));
                    if (!float.IsFinite(t.X)) t = Vector3.UnitX;
                    (tangents[i * 4], tangents[i * 4 + 1], tangents[i * 4 + 2], tangents[i * 4 + 3]) = (t.X, t.Y, t.Z, unique[i].Tw < 0 ? -1f : 1f);
                }
                attributes["TANGENT"] = _glb.AddFloats(tangents, "VEC4");
            }
            if (mesh.HasUv0 != 0)
            {
                var uv = new float[n * 2];
                for (var i = 0; i < n; i++) (uv[i * 2], uv[i * 2 + 1]) = (unique[i].U0, unique[i].V0);
                attributes["TEXCOORD_0"] = _glb.AddFloats(uv, "VEC2");
            }
            if (mesh.HasUv1 != 0)
            {
                var uv = new float[n * 2];
                for (var i = 0; i < n; i++) (uv[i * 2], uv[i * 2 + 1]) = (unique[i].U1, unique[i].V1);
                attributes["TEXCOORD_1"] = _glb.AddFloats(uv, "VEC2");
            }
            if (mesh.HasColors != 0)
            {
                var colors = new float[n * 4];
                for (var i = 0; i < n; i++)
                    (colors[i * 4], colors[i * 4 + 1], colors[i * 4 + 2], colors[i * 4 + 3]) =
                        (Math.Clamp(unique[i].R, 0, 1), Math.Clamp(unique[i].G, 0, 1), Math.Clamp(unique[i].B, 0, 1), Math.Clamp(unique[i].A, 0, 1));
                attributes["COLOR_0"] = _glb.AddFloats(colors, "VEC4");
            }
            if (mesh.JointCount > 0)
            {
                var joints = new ushort[n * 4];
                var weights = new float[n * 4];
                for (var i = 0; i < n; i++)
                {
                    var v = unique[i];
                    (joints[i * 4], joints[i * 4 + 1], joints[i * 4 + 2], joints[i * 4 + 3]) = (v.J0, v.J1, v.J2, v.J3);
                    (weights[i * 4], weights[i * 4 + 1], weights[i * 4 + 2], weights[i * 4 + 3]) = (v.W0, v.W1, v.W2, v.W3);
                    for (var k = 0; k < 4; k++)
                        if (joints[i * 4 + k] >= mesh.JointCount) (joints[i * 4 + k], weights[i * 4 + k]) = (0, 0);
                }
                attributes["JOINTS_0"] = _glb.AddJoints(joints);
                attributes["WEIGHTS_0"] = _glb.AddFloats(weights, "VEC4");
            }
            var primitive = new JsonObject
            {
                ["attributes"] = attributes,
                ["indices"] = _glb.AddIndices(indices, n),
                ["mode"] = 4,
            };
            if (material >= 0) primitive["material"] = material;
            return primitive;
        }

        private int AddSkin(int mesh, int count, int nodeCount)
        {
            var (nodes, matrices) = scene.SkinJoints(mesh, count);
            var joints = new JsonArray();
            foreach (var node in nodes)
            {
                if (node < 0 || node >= nodeCount)
                    throw new InvalidDataException($"mesh {scene.MeshName(mesh)}: a skin cluster has no bone node");
                joints.Add(node);
            }
            var inverseBind = _glb.AddFloats(matrices, "MAT4", vertexData: false);
            _glb.Skins.Add(new JsonObject { ["joints"] = joints, ["inverseBindMatrices"] = inverseBind });
            return _glb.Skins.Count - 1;
        }

        private int AddMaterial(int index)
        {
            var m = scene.Material(index);
            var pbr = new JsonObject
            {
                ["baseColorFactor"] = GlbBuilder.ToArray([Clamp01(m.BaseR), Clamp01(m.BaseG), Clamp01(m.BaseB), Clamp01(m.BaseA)]),
                ["metallicFactor"] = Clamp01(m.Metallic),
                ["roughnessFactor"] = Clamp01(m.Roughness),
            };
            var material = new JsonObject { ["name"] = scene.MaterialName(index), ["pbrMetallicRoughness"] = pbr };
            if (Texture(m.BaseTexture) is { } baseTexture) pbr["baseColorTexture"] = new JsonObject { ["index"] = baseTexture };
            if (Texture(m.NormalTexture) is { } normal) material["normalTexture"] = new JsonObject { ["index"] = normal };
            var emissive = new[] { Clamp01(m.EmissiveR), Clamp01(m.EmissiveG), Clamp01(m.EmissiveB) };
            if (Texture(m.EmissiveTexture) is { } emissiveTexture)
            {
                material["emissiveTexture"] = new JsonObject { ["index"] = emissiveTexture };
                if (emissive[0] == 0 && emissive[1] == 0 && emissive[2] == 0) emissive = [1, 1, 1];
            }
            if (emissive[0] != 0 || emissive[1] != 0 || emissive[2] != 0) material["emissiveFactor"] = GlbBuilder.ToArray(emissive);
            if (Clamp01(m.BaseA) < 1f) material["alphaMode"] = "BLEND";
            _glb.Materials.Add(material);
            return _glb.Materials.Count - 1;
        }

        private static float Clamp01(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 0f;

        private int? Texture(int fbxTexture)
        {
            if (fbxTexture < 0) return null;
            if (_textures.TryGetValue(fbxTexture, out var existing)) return existing;

            JsonObject? image = null;
            var content = scene.TextureContent(fbxTexture);
            var mime = ImageMime(content);
            if (mime is not null)
            {
                image = new JsonObject { ["bufferView"] = _glb.AddView(content), ["mimeType"] = mime };
            }
            else if (SafeUri(scene.TexturePath(fbxTexture), out var note) is { } uri)
            {
                image = new JsonObject { ["uri"] = uri };
                if (note is not null) warnings?.Add(note);
            }
            if (image is null)
            {
                warnings?.Add($"texture {fbxTexture} has no usable file name or embedded image; dropped");
                return null;
            }
            if (_glb.Samplers.Count == 0) _glb.Samplers.Add(new JsonObject());
            _glb.Images.Add(image);
            _glb.Textures.Add(new JsonObject { ["source"] = _glb.Images.Count - 1, ["sampler"] = 0 });
            var index = _glb.Textures.Count - 1;
            _textures[fbxTexture] = index;
            return index;
        }

        private static string? ImageMime(ReadOnlySpan<byte> data)
        {
            if (data.Length >= 8 && data[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "image/jpeg";
            return null;
        }

        private void AddAnimation(int anim, double rate, int nodeCount)
        {
            var name = scene.AnimName(anim);
            var baked = scene.Bake(anim, rate, options.MaxAnimationKeys);
            // ufbx caps the segments it resamples (which bounds memory); a clip that would need more keys is refused
            // rather than silently thinned.
            var keys = scene.BakedDuration() * rate + 1;
            if (!(keys <= options.MaxAnimationKeys))
                throw new InvalidDataException($"animation '{name}' needs {keys:F0} keys per channel at {rate} fps, over the limit of {options.MaxAnimationKeys} (FbxImportOptions.MaxAnimationKeys)");
            var channels = new JsonArray();
            var samplers = new JsonArray();
            for (var b = 0; b < baked; b++)
            {
                var info = scene.BakedNode(b);
                if (info.Node < 0 || info.Node >= nodeCount) continue;
                var rest = _nodes[info.Node];
                AddChannel(b, 0, info.TranslationKeys, info.ConstantTranslation != 0, [rest.Tx, rest.Ty, rest.Tz], "translation", info.Node, channels, samplers);
                AddChannel(b, 1, info.RotationKeys, info.ConstantRotation != 0, [rest.Rx, rest.Ry, rest.Rz, rest.Rw], "rotation", info.Node, channels, samplers);
                AddChannel(b, 2, info.ScaleKeys, info.ConstantScale != 0, [rest.Sx, rest.Sy, rest.Sz], "scale", info.Node, channels, samplers);
            }
            if (channels.Count == 0)
            {
                warnings?.Add($"animation '{name}' moves nothing; dropped");
                return;
            }
            _glb.Animations.Add(new JsonObject { ["name"] = name, ["channels"] = channels, ["samplers"] = samplers });
        }

        private void AddChannel(int baked, int channel, int count, bool constant, float[] rest, string path, int node, JsonArray channels, JsonArray samplers)
        {
            if (count <= 0) return;
            if (count > options.MaxAnimationKeys)
                throw new InvalidDataException($"an animation channel has {count} keys, over the limit of {options.MaxAnimationKeys} (FbxImportOptions.MaxAnimationKeys)");
            var (times, values) = scene.BakedKeys(baked, channel, count);
            var width = rest.Length;
            if (constant && Near(values.AsSpan(0, width), rest, channel == 1)) return; // never leaves the rest pose

            // glTF needs strictly increasing input times: drop any key that doesn't advance.
            var keepTimes = new List<float>(count);
            var keepValues = new List<float>(count * width);
            for (var i = 0; i < count; i++)
            {
                if (!float.IsFinite(times[i]) || (keepTimes.Count > 0 && times[i] <= keepTimes[^1])) continue;
                keepTimes.Add(times[i]);
                for (var c = 0; c < width; c++) keepValues.Add(values[i * width + c]);
            }
            if (keepTimes.Count == 0) return;
            var input = _glb.AddFloats(CollectionsMarshal.AsSpan(keepTimes), "SCALAR", minMax: true, vertexData: false);
            var output = _glb.AddFloats(CollectionsMarshal.AsSpan(keepValues), width == 4 ? "VEC4" : "VEC3", vertexData: false);
            samplers.Add(new JsonObject { ["input"] = input, ["output"] = output, ["interpolation"] = "LINEAR" });
            channels.Add(new JsonObject { ["sampler"] = samplers.Count - 1, ["target"] = new JsonObject { ["node"] = node, ["path"] = path } });
        }

        private static bool Near(ReadOnlySpan<float> a, float[] b, bool quaternion)
        {
            const float epsilon = 1e-5f;
            var same = true;
            for (var i = 0; i < b.Length; i++) same &= MathF.Abs(a[i] - b[i]) <= epsilon;
            if (same || !quaternion) return same;
            for (var i = 0; i < b.Length; i++) if (MathF.Abs(a[i] + b[i]) > epsilon) return false; // q and -q are the same rotation
            return true;
        }
    }

    /// <summary>
    /// A texture path from the file as a safe relative glTF URI: separators normalized, absolute paths and paths with
    /// <c>..</c> reduced to the file name (with a note), each segment percent-encoded. Null when nothing usable is left.
    /// </summary>
    internal static string? SafeUri(string path, out string? note)
    {
        note = null;
        if (string.IsNullOrWhiteSpace(path)) return null;
        foreach (var ch in path) if (char.IsControl(ch)) return null;
        var normalized = path.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToList();
        if (segments.Count == 0) return null;
        var rooted = normalized.StartsWith('/') || (normalized.Length >= 2 && normalized[1] == ':') || segments[0].EndsWith(':');
        if (rooted || segments.Contains(".."))
        {
            note = $"texture path '{path}' {(rooted ? "is absolute" : "leaves the model's folder")}; using '{segments[^1]}' next to the model";
            segments = [segments[^1]];
        }
        if (segments[^1] == "..") return null;
        return string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    /// <summary>Compares vertices by their bytes, to weld identical ones.</summary>
    private sealed class VertexComparer : IEqualityComparer<YetiFbxNative.Vertex>
    {
        public static readonly VertexComparer Instance = new();

        public bool Equals(YetiFbxNative.Vertex a, YetiFbxNative.Vertex b) =>
            MemoryMarshal.AsBytes(new ReadOnlySpan<YetiFbxNative.Vertex>(in a)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<YetiFbxNative.Vertex>(in b)));

        public int GetHashCode(YetiFbxNative.Vertex v)
        {
            var hash = new HashCode();
            hash.AddBytes(MemoryMarshal.AsBytes(new ReadOnlySpan<YetiFbxNative.Vertex>(in v)));
            return hash.ToHashCode();
        }
    }
}
