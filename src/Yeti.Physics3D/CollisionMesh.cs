using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Yeti.Assets;

namespace Yeti.Physics3D;

/// <summary>
/// A handle to triangle-mesh data for <see cref="Shape3D.ConvexHull"/> and <see cref="Shape3D.Mesh"/> colliders: the
/// vertex positions of a <c>.obj</c>, <c>.gltf</c> or <c>.glb</c> model, read headlessly (no client, no GPU), so servers
/// collide with the same model the client draws. Store it in <see cref="Collider3D.Mesh"/>; scenes save it as the file's
/// path. <c>default</c> is invalid.
/// </summary>
/// <remarks>
/// <para>
/// Load it like any asset: <c>CollisionMesh.Load(assets, "models/rock.glb")</c>, or let a scene load it. The model file
/// can be the same one a client <c>Model</c> draws; the two are separate assets with their own lifetimes. The loader is
/// registered by <see cref="Physics3DPlugin"/> for <see cref="CollisionMeshData"/>; a game can replace it
/// (<c>assets.Register(loader, replace: true)</c>) to read another format.
/// </para>
/// <para>
/// <b>Reading:</b> every triangle of every mesh in the default scene, with node transforms applied (glTF), or every face
/// (OBJ, fan-triangulated). Only positions are read; materials, normals and textures are ignored. glTF positions must be
/// floats (no quantization or Draco compression); sparse accessors aren't supported.
/// </para>
/// </remarks>
public readonly record struct CollisionMesh : IAssetHandle<CollisionMesh>
{
    internal CollisionMesh(int id) => Id = id;

    /// <summary>The asset's <see cref="AssetServer"/> id: 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from a load (the mesh may not be loaded yet).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <inheritdoc />
    public static Type AssetType => typeof(CollisionMeshData);

    /// <inheritdoc />
    public static CollisionMesh FromAssetId(int id) => new(id);

    /// <summary>Starts loading the mesh at <paramref name="path"/> in the background. Adds a reference.</summary>
    /// <remarks>A collider whose mesh isn't loaded yet has no body until it is.</remarks>
    public static CollisionMesh Load(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return new CollisionMesh(assets.Load<CollisionMeshData>(path));
    }

    /// <summary>Loads the mesh at <paramref name="path"/> now. Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a readable model.</exception>
    public static CollisionMesh LoadNow(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return new CollisionMesh(assets.LoadNow<CollisionMeshData>(path));
    }
}

/// <summary>
/// The loaded data behind a <see cref="CollisionMesh"/>: vertex positions and triangle indices. Public so a game can
/// register its own loader for another format, or inspect a mesh.
/// </summary>
public sealed class CollisionMeshData
{
    /// <summary>Wraps vertex positions and triangles.</summary>
    /// <param name="vertices">Positions in model space (meters).</param>
    /// <param name="indices">Three indices per triangle into <paramref name="vertices"/>, counter-clockwise when seen from the front (glTF and OBJ order). May be empty for a point cloud (convex hulls only need the points).</param>
    /// <exception cref="ArgumentException">There are no vertices, the index count isn't a multiple of 3, or an index is out of range.</exception>
    public CollisionMeshData(Vector3[] vertices, int[] indices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        if (vertices.Length == 0) throw new ArgumentException("A collision mesh needs at least one vertex.", nameof(vertices));
        if (indices.Length % 3 != 0) throw new ArgumentException("Triangle indices come in threes.", nameof(indices));
        foreach (var i in indices)
            if ((uint)i >= (uint)vertices.Length)
                throw new ArgumentException($"Index {i} is out of range (there are {vertices.Length} vertices).", nameof(indices));
        Vertices = vertices;
        Indices = indices;
    }

    /// <summary>Vertex positions in model space.</summary>
    public Vector3[] Vertices { get; }

    /// <summary>Three indices per triangle, counter-clockwise when seen from the front.</summary>
    public int[] Indices { get; }

    /// <summary>The number of triangles.</summary>
    public int TriangleCount => Indices.Length / 3;
}

/// <summary>Reads <see cref="CollisionMeshData"/> from OBJ, glTF and GLB files, headlessly.</summary>
internal sealed class CollisionMeshLoader : IAssetLoader<CollisionMeshData>
{
    public IReadOnlyList<string> Extensions { get; } = [".obj", ".gltf", ".glb"];

    public CollisionMeshData? LoadOnWorker(AssetLoadContext context)
    {
        var bytes = context.ReadAllBytes();
        try
        {
            return Path.GetExtension(context.Path).ToLowerInvariant() switch
            {
                ".obj" => ObjReader.Read(bytes),
                ".glb" => GltfReader.ReadGlb(bytes, context),
                _ => GltfReader.ReadGltf(bytes, context),
            };
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException or IndexOutOfRangeException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException($"'{context.Path}' isn't a readable model: {e.Message}", e);
        }
    }
}

/// <summary>Wavefront OBJ: <c>v</c> positions and <c>f</c> faces (fan-triangulated); everything else is ignored.</summary>
internal static class ObjReader
{
    public static CollisionMeshData Read(byte[] bytes)
    {
        var vertices = new List<Vector3>();
        var indices = new List<int>();
        var face = new List<int>();
        using var reader = new StringReader(Encoding.UTF8.GetString(bytes));
        var lineNumber = 0;
        Span<Range> parts = stackalloc Range[5];
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            var span = line.AsSpan().Trim();
            if (span.StartsWith("v ") || span.StartsWith("v\t"))
            {
                var rest = span[2..].Trim();
                var n = rest.SplitAny(parts, " \t", StringSplitOptions.RemoveEmptyEntries);
                if (n < 3) throw new InvalidDataException($"OBJ line {lineNumber}: a vertex needs x, y and z.");
                vertices.Add(new Vector3(Float(rest[parts[0]]), Float(rest[parts[1]]), Float(rest[parts[2]])));
            }
            else if (span.StartsWith("f ") || span.StartsWith("f\t"))
            {
                face.Clear();
                foreach (var token in span[2..].ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var slash = token.IndexOf('/');
                    var index = int.Parse(slash < 0 ? token : token[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture);
                    // 1-based; negative counts back from the last vertex so far.
                    var resolved = index > 0 ? index - 1 : vertices.Count + index;
                    if ((uint)resolved >= (uint)vertices.Count)
                        throw new InvalidDataException($"OBJ line {lineNumber}: vertex index {index} is out of range.");
                    face.Add(resolved);
                }
                for (var k = 1; k + 1 < face.Count; k++)
                {
                    indices.Add(face[0]);
                    indices.Add(face[k]);
                    indices.Add(face[k + 1]);
                }
            }
        }
        if (vertices.Count == 0) throw new InvalidDataException("The OBJ file has no vertices.");
        return new CollisionMeshData([.. vertices], [.. indices]);
    }

    private static float Float(ReadOnlySpan<char> s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
}

/// <summary>glTF 2.0 (<c>.gltf</c> with external or embedded buffers, and binary <c>.glb</c>): triangle positions only.</summary>
internal static class GltfReader
{
    private const uint GlbMagic = 0x46546C67; // "glTF"
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinChunk = 0x004E4942;

    public static CollisionMeshData ReadGlb(byte[] bytes, AssetLoadContext context)
    {
        if (bytes.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != GlbMagic)
            throw new InvalidDataException("Not a GLB file.");
        var offset = 12;
        ReadOnlyMemory<byte> json = default, bin = default;
        while (offset + 8 <= bytes.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            var type = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4));
            if (length < 0 || offset + 8 + length > bytes.Length) throw new InvalidDataException("GLB chunk out of range.");
            var chunk = bytes.AsMemory(offset + 8, length);
            if (type == JsonChunk && json.IsEmpty) json = chunk;
            else if (type == BinChunk && bin.IsEmpty) bin = chunk;
            offset += 8 + ((length + 3) & ~3);
        }
        if (json.IsEmpty) throw new InvalidDataException("The GLB file has no JSON chunk.");
        using var doc = JsonDocument.Parse(json);
        return Read(doc.RootElement, context, bin);
    }

    public static CollisionMeshData ReadGltf(byte[] bytes, AssetLoadContext context)
    {
        using var doc = JsonDocument.Parse(bytes);
        return Read(doc.RootElement, context, default);
    }

    private static CollisionMeshData Read(JsonElement root, AssetLoadContext context, ReadOnlyMemory<byte> glbBin)
    {
        if (root.TryGetProperty("extensionsRequired", out var required))
            foreach (var ext in required.EnumerateArray())
                throw new InvalidDataException($"glTF extension '{ext.GetString()}' isn't supported for collision meshes.");

        var buffers = new List<ReadOnlyMemory<byte>>();
        if (root.TryGetProperty("buffers", out var bufferArray))
        {
            var i = 0;
            foreach (var buffer in bufferArray.EnumerateArray())
            {
                if (!buffer.TryGetProperty("uri", out var uriElement))
                    buffers.Add(i == 0 ? glbBin : throw new InvalidDataException("Only the first glTF buffer may come from the GLB chunk."));
                else
                    buffers.Add(ReadUri(uriElement.GetString()!, context));
                i++;
            }
        }

        var vertices = new List<Vector3>();
        var indices = new List<int>();
        var meshes = root.TryGetProperty("meshes", out var m) ? m : default;
        var nodes = root.TryGetProperty("nodes", out var n) ? n : default;
        if (meshes.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The glTF file has no meshes.");

        var sceneIndex = root.TryGetProperty("scene", out var s) ? s.GetInt32() : 0;
        if (nodes.ValueKind == JsonValueKind.Array && root.TryGetProperty("scenes", out var scenes)
            && scenes.GetArrayLength() > sceneIndex && scenes[sceneIndex].TryGetProperty("nodes", out var sceneNodes))
        {
            foreach (var node in sceneNodes.EnumerateArray())
                AddNode(root, buffers, nodes, node.GetInt32(), Matrix4x4.Identity, vertices, indices, 0);
        }
        else
        {
            // No scene: every mesh, untransformed.
            for (var i = 0; i < meshes.GetArrayLength(); i++)
                AddMesh(root, buffers, meshes[i], Matrix4x4.Identity, vertices, indices);
        }
        if (vertices.Count == 0) throw new InvalidDataException("The glTF file has no triangles.");
        return new CollisionMeshData([.. vertices], [.. indices]);
    }

    private static void AddNode(JsonElement root, List<ReadOnlyMemory<byte>> buffers, JsonElement nodes, int index,
        Matrix4x4 parent, List<Vector3> vertices, List<int> indices, int depth)
    {
        if (depth > 256) throw new InvalidDataException("glTF node hierarchy is too deep (a cycle?).");
        var node = nodes[index];
        var world = LocalMatrix(node) * parent;
        if (node.TryGetProperty("mesh", out var mesh))
            AddMesh(root, buffers, root.GetProperty("meshes")[mesh.GetInt32()], world, vertices, indices);
        if (node.TryGetProperty("children", out var children))
            foreach (var child in children.EnumerateArray())
                AddNode(root, buffers, nodes, child.GetInt32(), world, vertices, indices, depth + 1);
    }

    private static Matrix4x4 LocalMatrix(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var matrix))
        {
            // Column-major for column vectors: read in order, it is System.Numerics' row-vector matrix.
            Span<float> a = stackalloc float[16];
            var i = 0;
            foreach (var v in matrix.EnumerateArray())
                if (i < 16) a[i++] = v.GetSingle();
            return new Matrix4x4(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11], a[12], a[13], a[14], a[15]);
        }
        var scale = node.TryGetProperty("scale", out var sc) ? Vec3(sc) : Vector3.One;
        var rotation = node.TryGetProperty("rotation", out var r)
            ? new Quaternion(r[0].GetSingle(), r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle())
            : Quaternion.Identity;
        var translation = node.TryGetProperty("translation", out var t) ? Vec3(t) : Vector3.Zero;
        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(translation);
    }

    private static Vector3 Vec3(JsonElement a) => new(a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle());

    private static void AddMesh(JsonElement root, List<ReadOnlyMemory<byte>> buffers, JsonElement mesh, Matrix4x4 world,
        List<Vector3> vertices, List<int> indices)
    {
        // A mirroring transform turns counter-clockwise triangles clockwise; swap them back.
        var mirrored = world.GetDeterminant() < 0;
        foreach (var primitive in mesh.GetProperty("primitives").EnumerateArray())
        {
            var mode = primitive.TryGetProperty("mode", out var md) ? md.GetInt32() : 4;
            if (mode is not (4 or 5 or 6)) continue; // points and lines have no surface
            var positions = ReadPositions(root, buffers, primitive.GetProperty("attributes").GetProperty("POSITION").GetInt32());
            var first = vertices.Count;
            foreach (var p in positions)
                vertices.Add(Vector3.Transform(p, world));

            int[] list;
            if (primitive.TryGetProperty("indices", out var ix))
                list = ReadIndices(root, buffers, ix.GetInt32());
            else
            {
                list = new int[positions.Length];
                for (var i = 0; i < list.Length; i++) list[i] = i;
            }
            for (var t = 0; ; t++)
            {
                int a, b, c;
                if (mode == 4)
                {
                    if (3 * t + 2 >= list.Length) break;
                    (a, b, c) = (list[3 * t], list[3 * t + 1], list[3 * t + 2]);
                }
                else if (mode == 5)
                {
                    if (t + 2 >= list.Length) break;
                    (a, b, c) = t % 2 == 0 ? (list[t], list[t + 1], list[t + 2]) : (list[t + 1], list[t], list[t + 2]);
                }
                else
                {
                    if (t + 2 >= list.Length) break;
                    (a, b, c) = (list[0], list[t + 1], list[t + 2]);
                }
                if ((uint)a >= (uint)positions.Length || (uint)b >= (uint)positions.Length || (uint)c >= (uint)positions.Length)
                    throw new InvalidDataException("glTF index out of range.");
                indices.Add(first + a);
                indices.Add(first + (mirrored ? c : b));
                indices.Add(first + (mirrored ? b : c));
            }
        }
    }

    private static Vector3[] ReadPositions(JsonElement root, List<ReadOnlyMemory<byte>> buffers, int accessorIndex)
    {
        var data = Accessor(root, buffers, accessorIndex, out var accessor, out var stride);
        if (accessor.GetProperty("componentType").GetInt32() != 5126 || accessor.GetProperty("type").GetString() != "VEC3")
            throw new InvalidDataException("glTF positions must be float VEC3 (quantized positions aren't supported).");
        var count = accessor.GetProperty("count").GetInt32();
        stride = stride == 0 ? 12 : stride;
        var result = new Vector3[count];
        var span = data.Span;
        for (var i = 0; i < count; i++)
        {
            var o = i * stride;
            result[i] = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span[o..]),
                BinaryPrimitives.ReadSingleLittleEndian(span[(o + 4)..]),
                BinaryPrimitives.ReadSingleLittleEndian(span[(o + 8)..]));
        }
        return result;
    }

    private static int[] ReadIndices(JsonElement root, List<ReadOnlyMemory<byte>> buffers, int accessorIndex)
    {
        var data = Accessor(root, buffers, accessorIndex, out var accessor, out var stride);
        var componentType = accessor.GetProperty("componentType").GetInt32();
        var size = componentType switch
        {
            5121 => 1,
            5123 => 2,
            5125 => 4,
            _ => throw new InvalidDataException($"glTF index component type {componentType} isn't supported."),
        };
        var count = accessor.GetProperty("count").GetInt32();
        stride = stride == 0 ? size : stride;
        var result = new int[count];
        var span = data.Span;
        for (var i = 0; i < count; i++)
        {
            var o = i * stride;
            result[i] = size switch
            {
                1 => span[o],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(span[o..]),
                _ => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span[o..])),
            };
        }
        return result;
    }

    /// <summary>The bytes an accessor reads from (starting at its first element) and the view's byte stride (0 = packed).</summary>
    private static ReadOnlyMemory<byte> Accessor(JsonElement root, List<ReadOnlyMemory<byte>> buffers, int index,
        out JsonElement accessor, out int stride)
    {
        accessor = root.GetProperty("accessors")[index];
        if (accessor.TryGetProperty("sparse", out _))
            throw new InvalidDataException("Sparse glTF accessors aren't supported for collision meshes.");
        if (!accessor.TryGetProperty("bufferView", out var viewIndex))
            throw new InvalidDataException("A glTF accessor without a buffer view has no data.");
        var view = root.GetProperty("bufferViews")[viewIndex.GetInt32()];
        var buffer = buffers[view.GetProperty("buffer").GetInt32()];
        var viewOffset = view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt32() : 0;
        var viewLength = view.GetProperty("byteLength").GetInt32();
        stride = view.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : 0;
        var accessorOffset = accessor.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
        if (viewOffset < 0 || viewLength < 0 || viewOffset + viewLength > buffer.Length || accessorOffset < 0 || accessorOffset > viewLength)
            throw new InvalidDataException("A glTF buffer view is out of range.");
        return buffer.Slice(viewOffset + accessorOffset, viewLength - accessorOffset);
    }

    private static ReadOnlyMemory<byte> ReadUri(string uri, AssetLoadContext context)
    {
        if (uri.StartsWith("data:", StringComparison.Ordinal))
        {
            var comma = uri.IndexOf(',');
            if (comma < 0 || !uri.AsSpan(0, comma).EndsWith(";base64"))
                throw new InvalidDataException("Only base64 data URIs are supported in glTF buffers.");
            return Convert.FromBase64String(uri[(comma + 1)..]);
        }
        var path = context.Dependency(Uri.UnescapeDataString(uri));
        return context.ReadAllBytes(path);
    }
}
