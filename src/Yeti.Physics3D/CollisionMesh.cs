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
/// <para>
/// <b>Limits:</b> a file whose mesh would exceed <see cref="Physics3DConfig.CollisionMeshMaxVertices"/>,
/// <see cref="Physics3DConfig.CollisionMeshMaxTriangles"/> or <see cref="Physics3DConfig.CollisionMeshMaxNodeVisits"/>
/// (glTF nodes shared by several parents count once per instance), whose accessors reach past their buffer views, whose
/// indices are out of range, or whose positions aren't finite fails to load (<see cref="InvalidDataException"/>), checked
/// before the data is allocated. Buffer files must lie inside the asset folder (see <see cref="AssetLoadContext"/>).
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
    /// <exception cref="ArgumentException">There are no vertices, a vertex isn't finite (NaN or infinity), the index
    /// count isn't a multiple of 3, or an index is out of range.</exception>
    public CollisionMeshData(Vector3[] vertices, int[] indices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        if (vertices.Length == 0) throw new ArgumentException("A collision mesh needs at least one vertex.", nameof(vertices));
        for (var i = 0; i < vertices.Length; i++)
            if (!IsFinite(vertices[i]))
                throw new ArgumentException($"Vertex {i} is {vertices[i]}: collision mesh vertices must be finite (no NaN or infinity).", nameof(vertices));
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

    internal static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>
/// The built-in loader's budgets (<see cref="Physics3DConfig.CollisionMeshMaxVertices"/>,
/// <see cref="Physics3DConfig.CollisionMeshMaxTriangles"/>, <see cref="Physics3DConfig.CollisionMeshMaxNodeVisits"/>).
/// </summary>
internal sealed record CollisionMeshLimits(int MaxVertices, int MaxTriangles, int MaxNodeVisits)
{
    /// <summary>The <see cref="Physics3DConfig"/> defaults.</summary>
    public static CollisionMeshLimits Default { get; } = new(1 << 22, 1 << 22, 1 << 16);
}

/// <summary>Collects one file's vertices and triangles within <see cref="CollisionMeshLimits"/>.</summary>
internal sealed class MeshBuilder(CollisionMeshLimits limits)
{
    public readonly List<Vector3> Vertices = [];
    public readonly List<int> Indices = [];
    private int _nodeVisits;

    public CollisionMeshLimits Limits => limits;

    /// <summary>Throws before <paramref name="count"/> more vertices would exceed the budget (call before allocating them).</summary>
    public void ReserveVertices(long count)
    {
        if (count < 0) throw new InvalidDataException($"A vertex count of {count} is invalid.");
        if (Vertices.Count + count > limits.MaxVertices)
            throw new InvalidDataException($"The model has more than {limits.MaxVertices} vertices (Physics3DConfig.CollisionMeshMaxVertices).");
    }

    /// <summary>Throws before <paramref name="count"/> more triangles would exceed the budget.</summary>
    public void ReserveTriangles(long count)
    {
        if (count < 0) throw new InvalidDataException($"A triangle count of {count} is invalid.");
        if (Indices.Count / 3 + count > limits.MaxTriangles)
            throw new InvalidDataException($"The model has more than {limits.MaxTriangles} triangles (Physics3DConfig.CollisionMeshMaxTriangles).");
    }

    public void AddVertex(Vector3 v, string where)
    {
        if (!CollisionMeshData.IsFinite(v)) throw new InvalidDataException($"{where}: vertex {v} isn't finite (NaN, infinity or out of float range).");
        ReserveVertices(1);
        Vertices.Add(v);
    }

    public void AddTriangle(int a, int b, int c)
    {
        ReserveTriangles(1);
        Indices.Add(a);
        Indices.Add(b);
        Indices.Add(c);
    }

    /// <summary>Counts one glTF node instance against the budget.</summary>
    public void VisitNode()
    {
        if (++_nodeVisits > limits.MaxNodeVisits)
            throw new InvalidDataException($"The glTF scene instances more than {limits.MaxNodeVisits} nodes (Physics3DConfig.CollisionMeshMaxNodeVisits); are nodes shared many times over?");
    }

    public CollisionMeshData Build() => new([.. Vertices], [.. Indices]);
}

/// <summary>Reads <see cref="CollisionMeshData"/> from OBJ, glTF and GLB files, headlessly.</summary>
internal sealed class CollisionMeshLoader(CollisionMeshLimits limits) : IAssetLoader<CollisionMeshData>
{
    public CollisionMeshLoader() : this(CollisionMeshLimits.Default) { }

    public IReadOnlyList<string> Extensions { get; } = [".obj", ".gltf", ".glb"];

    public CollisionMeshData? LoadOnWorker(AssetLoadContext context)
    {
        var bytes = context.ReadAllBytes();
        try
        {
            return Path.GetExtension(context.Path).ToLowerInvariant() switch
            {
                ".obj" => ObjReader.Read(bytes, limits),
                ".glb" => GltfReader.ReadGlb(bytes, context, limits),
                _ => GltfReader.ReadGltf(bytes, context, limits),
            };
        }
        // Every malformed-file failure (JSON, number formats and overflow, ranges, missing properties, our own checks)
        // becomes one clear message; a missing or locked buffer file and fatal errors pass through as they are.
        catch (Exception e) when (e is not (IOException or UnauthorizedAccessException or OutOfMemoryException or OperationCanceledException))
        {
            throw new InvalidDataException($"'{context.Path}' isn't a readable model: {e.Message}", e);
        }
    }
}

/// <summary>Wavefront OBJ: <c>v</c> positions and <c>f</c> faces (fan-triangulated); everything else is ignored.</summary>
internal static class ObjReader
{
    public static CollisionMeshData Read(byte[] bytes, CollisionMeshLimits limits)
    {
        var mesh = new MeshBuilder(limits);
        var vertices = mesh.Vertices;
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
                mesh.AddVertex(new Vector3(Float(rest[parts[0]]), Float(rest[parts[1]]), Float(rest[parts[2]])), $"OBJ line {lineNumber}");
            }
            else if (span.StartsWith("f ") || span.StartsWith("f\t"))
            {
                face.Clear();
                foreach (var token in span[2..].ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var slash = token.IndexOf('/');
                    if (!int.TryParse(slash < 0 ? token : token[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                        throw new InvalidDataException($"OBJ line {lineNumber}: '{token}' isn't a vertex index.");
                    // 1-based; negative counts back from the last vertex so far.
                    var resolved = index > 0 ? index - 1L : (long)vertices.Count + index;
                    if (index == 0 || resolved < 0 || resolved >= vertices.Count)
                        throw new InvalidDataException($"OBJ line {lineNumber}: vertex index {index} is out of range.");
                    face.Add((int)resolved);
                }
                for (var k = 1; k + 1 < face.Count; k++)
                    mesh.AddTriangle(face[0], face[k], face[k + 1]);
            }
        }
        if (vertices.Count == 0) throw new InvalidDataException("The OBJ file has no vertices.");
        return mesh.Build();
    }

    private static float Float(ReadOnlySpan<char> s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
}

/// <summary>glTF 2.0 (<c>.gltf</c> with external or embedded buffers, and binary <c>.glb</c>): triangle positions only.</summary>
internal static class GltfReader
{
    private const uint GlbMagic = 0x46546C67; // "glTF"
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinChunk = 0x004E4942;

    public static CollisionMeshData ReadGlb(byte[] bytes, AssetLoadContext context, CollisionMeshLimits limits)
    {
        if (bytes.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != GlbMagic)
            throw new InvalidDataException("Not a GLB file.");
        var offset = 12;
        ReadOnlyMemory<byte> json = default, bin = default;
        while (offset + 8 <= bytes.Length)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            var type = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4));
            if (length > (uint)(bytes.Length - offset - 8)) throw new InvalidDataException("GLB chunk out of range.");
            var chunk = bytes.AsMemory(offset + 8, (int)length);
            if (type == JsonChunk && json.IsEmpty) json = chunk;
            else if (type == BinChunk && bin.IsEmpty) bin = chunk;
            offset += 8 + (int)((length + 3) & ~3u);
        }
        if (json.IsEmpty) throw new InvalidDataException("The GLB file has no JSON chunk.");
        using var doc = JsonDocument.Parse(json);
        return Read(doc.RootElement, context, bin, limits);
    }

    public static CollisionMeshData ReadGltf(byte[] bytes, AssetLoadContext context, CollisionMeshLimits limits)
    {
        using var doc = JsonDocument.Parse(bytes);
        return Read(doc.RootElement, context, default, limits);
    }

    private static CollisionMeshData Read(JsonElement root, AssetLoadContext context, ReadOnlyMemory<byte> glbBin, CollisionMeshLimits limits)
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
                    buffers.Add(ReadUri(uriElement.GetString() ?? "", context));
                i++;
            }
        }

        var mesh = new MeshBuilder(limits);
        var meshes = root.TryGetProperty("meshes", out var m) ? m : default;
        var nodes = root.TryGetProperty("nodes", out var n) ? n : default;
        if (meshes.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The glTF file has no meshes.");

        var sceneIndex = root.TryGetProperty("scene", out var s) ? s.GetInt32() : 0;
        if (nodes.ValueKind == JsonValueKind.Array && root.TryGetProperty("scenes", out var scenes)
            && sceneIndex >= 0 && scenes.GetArrayLength() > sceneIndex && scenes[sceneIndex].TryGetProperty("nodes", out var sceneNodes))
        {
            foreach (var node in sceneNodes.EnumerateArray())
                AddNode(root, buffers, nodes, node.GetInt32(), Matrix4x4.Identity, mesh, 0);
        }
        else
        {
            // No scene: every mesh, untransformed.
            for (var i = 0; i < meshes.GetArrayLength(); i++)
                AddMesh(root, buffers, meshes[i], Matrix4x4.Identity, mesh);
        }
        if (mesh.Vertices.Count == 0) throw new InvalidDataException("The glTF file has no triangles.");
        return mesh.Build();
    }

    private static void AddNode(JsonElement root, List<ReadOnlyMemory<byte>> buffers, JsonElement nodes, int index,
        Matrix4x4 parent, MeshBuilder mesh, int depth)
    {
        if (depth > 256) throw new InvalidDataException("glTF node hierarchy is too deep (a cycle?).");
        mesh.VisitNode(); // a node shared by many parents is visited once per instance: the budget bounds the expansion
        if ((uint)index >= (uint)nodes.GetArrayLength()) throw new InvalidDataException($"glTF node {index} is out of range.");
        var node = nodes[index];
        var world = LocalMatrix(node) * parent;
        if (node.TryGetProperty("mesh", out var meshIndex))
            AddMesh(root, buffers, Element(root.GetProperty("meshes"), meshIndex.GetInt32(), "mesh"), world, mesh);
        if (node.TryGetProperty("children", out var children))
            foreach (var child in children.EnumerateArray())
                AddNode(root, buffers, nodes, child.GetInt32(), world, mesh, depth + 1);
    }

    private static JsonElement Element(JsonElement array, int index, string what) =>
        (uint)index < (uint)array.GetArrayLength() ? array[index] : throw new InvalidDataException($"glTF {what} {index} is out of range.");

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

    private static void AddMesh(JsonElement root, List<ReadOnlyMemory<byte>> buffers, JsonElement gltfMesh, Matrix4x4 world, MeshBuilder mesh)
    {
        // A mirroring transform turns counter-clockwise triangles clockwise; swap them back.
        var mirrored = world.GetDeterminant() < 0;
        foreach (var primitive in gltfMesh.GetProperty("primitives").EnumerateArray())
        {
            var mode = primitive.TryGetProperty("mode", out var md) ? md.GetInt32() : 4;
            if (mode is not (4 or 5 or 6)) continue; // points and lines have no surface
            var positions = ReadPositions(root, buffers, primitive.GetProperty("attributes").GetProperty("POSITION").GetInt32(), mesh);
            var first = mesh.Vertices.Count;
            foreach (var p in positions)
                mesh.AddVertex(Vector3.Transform(p, world), "glTF position");

            int[] list;
            if (primitive.TryGetProperty("indices", out var ix))
                list = ReadIndices(root, buffers, ix.GetInt32(), mesh);
            else
            {
                list = new int[positions.Length];
                for (var i = 0; i < list.Length; i++) list[i] = i;
            }
            mesh.ReserveTriangles(mode == 4 ? list.Length / 3 : Math.Max(0, list.Length - 2));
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
                mesh.AddTriangle(first + a, first + (mirrored ? c : b), first + (mirrored ? b : c));
            }
        }
    }

    private static Vector3[] ReadPositions(JsonElement root, List<ReadOnlyMemory<byte>> buffers, int accessorIndex, MeshBuilder mesh)
    {
        var data = Accessor(root, buffers, accessorIndex, out var accessor, out var stride);
        if (accessor.GetProperty("componentType").GetInt32() != 5126 || accessor.GetProperty("type").GetString() != "VEC3")
            throw new InvalidDataException("glTF positions must be float VEC3 (quantized positions aren't supported).");
        var count = accessor.GetProperty("count").GetInt32();
        mesh.ReserveVertices(count); // before allocating: a huge count fails here
        stride = CheckRange(data, count, stride, 12, "position");
        var result = new Vector3[count];
        var span = data.Span;
        for (var i = 0; i < count; i++)
        {
            var o = i * stride;
            result[i] = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span[o..]),
                BinaryPrimitives.ReadSingleLittleEndian(span[(o + 4)..]),
                BinaryPrimitives.ReadSingleLittleEndian(span[(o + 8)..]));
            if (!CollisionMeshData.IsFinite(result[i])) throw new InvalidDataException($"glTF position {i} is {result[i]}: positions must be finite.");
        }
        return result;
    }

    private static int[] ReadIndices(JsonElement root, List<ReadOnlyMemory<byte>> buffers, int accessorIndex, MeshBuilder mesh)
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
        // At most three indices per triangle (strips and fans use fewer): more can't fit the triangle budget.
        if (count < 0 || count > 3L * mesh.Limits.MaxTriangles + 2)
            throw new InvalidDataException($"A glTF index count of {count} is invalid or over the triangle budget (Physics3DConfig.CollisionMeshMaxTriangles).");
        stride = CheckRange(data, count, stride, size, "index");
        var result = new int[count];
        var span = data.Span;
        for (var i = 0; i < count; i++)
        {
            var o = i * stride;
            var value = size switch
            {
                1 => span[o],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(span[o..]),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(span[o..]),
            };
            if (value > int.MaxValue) throw new InvalidDataException($"glTF index {value} is out of range.");
            result[i] = (int)value;
        }
        return result;
    }

    /// <summary>
    /// Checks that <paramref name="count"/> elements of <paramref name="elementSize"/> bytes, <paramref name="stride"/>
    /// apart (0: packed), fit in <paramref name="data"/>, before anything is allocated. Returns the effective stride.
    /// </summary>
    private static int CheckRange(ReadOnlyMemory<byte> data, int count, int stride, int elementSize, string what)
    {
        if (count < 0) throw new InvalidDataException($"A glTF {what} accessor has a negative count.");
        if (stride == 0) stride = elementSize;
        if (stride < elementSize) throw new InvalidDataException($"A glTF {what} buffer view's byteStride {stride} is smaller than its {elementSize}-byte elements.");
        if (count > 0 && (long)(count - 1) * stride + elementSize > data.Length)
            throw new InvalidDataException($"A glTF {what} accessor reads {count} elements past the end of its buffer view.");
        return stride;
    }

    /// <summary>The bytes an accessor reads from (starting at its first element) and the view's byte stride (0 = packed).</summary>
    private static ReadOnlyMemory<byte> Accessor(JsonElement root, List<ReadOnlyMemory<byte>> buffers, int index,
        out JsonElement accessor, out int stride)
    {
        accessor = Element(root.GetProperty("accessors"), index, "accessor");
        if (accessor.TryGetProperty("sparse", out _))
            throw new InvalidDataException("Sparse glTF accessors aren't supported for collision meshes.");
        if (!accessor.TryGetProperty("bufferView", out var viewIndex))
            throw new InvalidDataException("A glTF accessor without a buffer view has no data.");
        var view = Element(root.GetProperty("bufferViews"), viewIndex.GetInt32(), "buffer view");
        var bufferIndex = view.GetProperty("buffer").GetInt32();
        if ((uint)bufferIndex >= (uint)buffers.Count) throw new InvalidDataException($"glTF buffer {bufferIndex} is out of range.");
        var buffer = buffers[bufferIndex];
        var viewOffset = view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt32() : 0;
        var viewLength = view.GetProperty("byteLength").GetInt32();
        stride = view.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : 0;
        var accessorOffset = accessor.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
        if (viewOffset < 0 || viewLength < 0 || (long)viewOffset + viewLength > buffer.Length || accessorOffset < 0 || accessorOffset > viewLength || stride < 0)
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
        // A buffer is a file next to the model: never an absolute path, a UNC share or another scheme (file:, http:).
        // The context also refuses relative paths that leave the asset folder.
        var path = Uri.UnescapeDataString(uri);
        if (uri.Length == 0 || Uri.TryCreate(uri, UriKind.Absolute, out _) || Path.IsPathRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException($"glTF buffer URI '{uri}' must be a relative path inside the asset folder.");
        return context.ReadAllBytes(context.Dependency(path));
    }
}
