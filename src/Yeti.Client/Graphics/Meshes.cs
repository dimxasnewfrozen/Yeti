using System.Numerics;
using Raylib_cs;
using RlMesh = Raylib_cs.Mesh;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a GPU mesh owned by <see cref="Meshes"/>. Copy it freely; <c>default</c> is invalid.
/// </summary>
public readonly struct Mesh : IEquatable<Mesh>
{
    internal Mesh(int id) => Id = id;

    /// <summary>The handle's id: 1-based, 0 means invalid. Ids are never reused.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Meshes"/> (it may since have been unloaded).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public bool Equals(Mesh other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Mesh other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same mesh.</summary>
    public static bool operator ==(Mesh left, Mesh right) => left.Equals(right);

    /// <summary>Whether two handles refer to different meshes.</summary>
    public static bool operator !=(Mesh left, Mesh right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"Mesh({Id})" : "Mesh(invalid)";
}

/// <summary>A local-space bounding sphere.</summary>
internal readonly record struct BoundingSphere(Vector3 Center, float Radius)
{
    public static BoundingSphere FromBox(Vector3 min, Vector3 max) => new((min + max) * 0.5f, (max - min).Length() * 0.5f);
}

/// <summary>
/// Creates and owns GPU meshes: primitives and meshes built from your own vertex data. A resource added by
/// <see cref="Client.ClientPlugin"/>. Everything still loaded is freed at shutdown.
/// </summary>
/// <remarks>
/// <para>Primitives are centered on the origin (the plane lies in XZ facing +Y; cylinder and capsule stand along Y) and are
/// cached: asking twice with the same parameters returns the same handle.</para>
/// <para>Meshes live on the GPU, so create them once the window exists: in <c>app.OnStartup</c> callbacks or in systems,
/// not while building the app. Call from the main thread.</para>
/// </remarks>
public sealed class Meshes
{
    private readonly Window _window;
    private readonly List<RlMesh> _native = [default]; // index 0 = invalid
    private readonly List<BoundingSphere> _bounds = [default];
    private readonly List<MeshKey?> _keys = [null];
    private readonly Dictionary<MeshKey, Mesh> _cache = [];
    private int _count;

    internal Meshes(Window window) => _window = window;

    /// <summary>The number of meshes currently loaded.</summary>
    public int Count => _count;

    /// <summary>A cube with edges of <paramref name="size"/> meters.</summary>
    public Mesh Cube(float size = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return Cached(new MeshKey(MeshShape.Cube, size, 0, 0, 0), static k => Raylib.GenMeshCube(k.A, k.A, k.A));
    }

    /// <summary>A UV sphere. More <paramref name="rings"/> (latitude) and <paramref name="slices"/> (longitude) is smoother.</summary>
    public Mesh Sphere(float radius = 0.5f, int rings = 16, int slices = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        ArgumentOutOfRangeException.ThrowIfLessThan(rings, 3);
        ArgumentOutOfRangeException.ThrowIfLessThan(slices, 3);
        return Cached(new MeshKey(MeshShape.Sphere, radius, 0, rings, slices), static k => Raylib.GenMeshSphere(k.A, k.I, k.J));
    }

    /// <summary>A flat rectangle in the XZ plane facing +Y, subdivided <paramref name="resX"/> × <paramref name="resZ"/> times.</summary>
    public Mesh Plane(float width = 1f, float depth = 1f, int resX = 1, int resZ = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resX);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resZ);
        return Cached(new MeshKey(MeshShape.Plane, width, depth, resX, resZ), static k => Raylib.GenMeshPlane(k.A, k.B, k.I, k.J));
    }

    /// <summary>A capped cylinder along Y, centered on the origin.</summary>
    public Mesh Cylinder(float radius = 0.5f, float height = 1f, int slices = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(slices, 3);
        return Cached(new MeshKey(MeshShape.Cylinder, radius, height, slices, 0), static k => CenteredCylinder(k.A, k.B, k.I));
    }

    /// <summary>
    /// A capsule along Y, centered on the origin. <paramref name="height"/> is the total height, tip to tip (at least
    /// <c>2 * radius</c>). <paramref name="rings"/> is per hemisphere.
    /// </summary>
    public Mesh Capsule(float radius = 0.5f, float height = 2f, int rings = 8, int slices = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 2f * radius);
        ArgumentOutOfRangeException.ThrowIfLessThan(rings, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(slices, 3);
        return Cached(new MeshKey(MeshShape.Capsule, radius, height, rings, slices), static k => BuildCapsule(k.A, k.B, k.I, k.J));
    }

    /// <summary>
    /// Creates a mesh from triangles: every three <paramref name="indices"/> form one counter-clockwise (front-facing)
    /// triangle. Not cached.
    /// </summary>
    /// <param name="positions">Vertex positions in meters.</param>
    /// <param name="normals">One per vertex, or empty to compute smooth normals from the triangles.</param>
    /// <param name="uvs">One per vertex, or empty for all-zero texture coordinates.</param>
    /// <param name="indices">Triangle list; a multiple of 3, each in <c>0..positions.Length-1</c>.</param>
    /// <exception cref="ArgumentException">The spans don't fit together.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Mesh Create(ReadOnlySpan<Vector3> positions, ReadOnlySpan<Vector3> normals, ReadOnlySpan<Vector2> uvs, ReadOnlySpan<int> indices)
    {
        if (positions.Length == 0) throw new ArgumentException("A mesh needs at least one vertex.", nameof(positions));
        if (normals.Length != 0 && normals.Length != positions.Length)
            throw new ArgumentException("Pass one normal per vertex, or none.", nameof(normals));
        if (uvs.Length != 0 && uvs.Length != positions.Length)
            throw new ArgumentException("Pass one UV per vertex, or none.", nameof(uvs));
        if (indices.Length == 0 || indices.Length % 3 != 0)
            throw new ArgumentException("Indices must be a non-empty multiple of 3.", nameof(indices));
        foreach (var index in indices)
            if ((uint)index >= (uint)positions.Length)
                throw new ArgumentException($"Index {index} is outside 0..{positions.Length - 1}.", nameof(indices));
        EnsureWindow();

        Vector3[]? computed = null;
        if (normals.Length == 0)
        {
            computed = ComputeNormals(positions, indices);
            normals = computed;
        }
        return Register(Upload(positions, normals, uvs, indices), null);
    }

    /// <summary>Whether <paramref name="mesh"/> is valid and still loaded.</summary>
    public bool IsLoaded(Mesh mesh) => mesh.Id > 0 && mesh.Id < _native.Count && _native[mesh.Id].VaoId != 0;

    /// <summary>Frees the mesh's GPU memory. Its handles become unloaded and draw nothing. Unloading twice is harmless.</summary>
    public void Unload(Mesh mesh)
    {
        if (!IsLoaded(mesh)) return;
        Raylib.UnloadMesh(_native[mesh.Id]);
        _native[mesh.Id] = default;
        if (_keys[mesh.Id] is { } key) _cache.Remove(key);
        _keys[mesh.Id] = null;
        _count--;
    }

    /// <summary>The backend mesh (VAO id 0 if unloaded or invalid).</summary>
    internal RlMesh Native(int id) => (uint)id < (uint)_native.Count ? _native[id] : default;

    /// <summary>The local bounding sphere.</summary>
    internal BoundingSphere Bounds(int id) => (uint)id < (uint)_bounds.Count ? _bounds[id] : default;

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        for (var i = 1; i < _native.Count; i++)
            if (_native[i].VaoId != 0) Raylib.UnloadMesh(_native[i]);
        _native.Clear();
        _native.Add(default);
        _bounds.Clear();
        _bounds.Add(default);
        _keys.Clear();
        _keys.Add(null);
        _cache.Clear();
        _count = 0;
    }

    private Mesh Cached(MeshKey key, Func<MeshKey, RlMesh> create)
    {
        if (_cache.TryGetValue(key, out var cached)) return cached;
        EnsureWindow();
        var mesh = Register(create(key), key);
        _cache[key] = mesh;
        return mesh;
    }

    private Mesh Register(RlMesh native, MeshKey? key)
    {
        if (native.VaoId == 0) throw new InvalidOperationException("Could not create the mesh.");
        var box = Raylib.GetMeshBoundingBox(native);
        _native.Add(native);
        _bounds.Add(BoundingSphere.FromBox(box.Min, box.Max));
        _keys.Add(key);
        _count++;
        return new Mesh(_native.Count - 1);
    }

    private void EnsureWindow()
    {
        if (!_window.IsOpen)
            throw new InvalidOperationException("Meshes need the window: create them in app.OnStartup or in a system, not while building the app.");
    }

    /// <summary>raylib's cylinder spans y = 0..height; shift it down so it's centered like the other primitives.</summary>
    private static unsafe RlMesh CenteredCylinder(float radius, float height, int slices)
    {
        var mesh = Raylib.GenMeshCylinder(radius, height, slices);
        if (mesh.VaoId == 0 || mesh.Vertices == null) return mesh;
        var half = height * 0.5f;
        for (var i = 0; i < mesh.VertexCount; i++) mesh.Vertices[i * 3 + 1] -= half;
        Raylib.UpdateMeshBuffer(mesh, 0, mesh.Vertices, mesh.VertexCount * 3 * sizeof(float), 0);
        return mesh;
    }

    private static RlMesh BuildCapsule(float radius, float height, int rings, int slices)
    {
        // Two hemispheres of (rings + 1) rows each; the band between their equators is the cylinder.
        var halfCylinder = height * 0.5f - radius;
        var rows = 2 * (rings + 1);
        var columns = slices + 1;
        var positions = new Vector3[rows * columns];
        var normals = new Vector3[positions.Length];
        var uvs = new Vector2[positions.Length];
        for (var r = 0; r < rows; r++)
        {
            var top = r <= rings;
            var phi = (top ? r : r - 1) * (MathF.PI / (2 * rings)); // 0 at the top pole, pi at the bottom pole
            var (sinPhi, cosPhi) = MathF.SinCos(phi);
            var yOffset = top ? halfCylinder : -halfCylinder;
            for (var j = 0; j < columns; j++)
            {
                var (sinTheta, cosTheta) = MathF.SinCos(j * (2f * MathF.PI / slices));
                var n = new Vector3(sinPhi * cosTheta, cosPhi, sinPhi * sinTheta);
                var v = r * columns + j;
                normals[v] = n;
                positions[v] = n * radius + new Vector3(0f, yOffset, 0f);
                uvs[v] = new Vector2((float)j / slices, (float)r / (rows - 1));
            }
        }
        var indices = new int[(rows - 1) * slices * 6];
        var k = 0;
        for (var r = 0; r < rows - 1; r++)
            for (var j = 0; j < slices; j++)
            {
                var a = r * columns + j;
                var b = a + columns;
                indices[k++] = a; indices[k++] = b + 1; indices[k++] = b;
                indices[k++] = a; indices[k++] = a + 1; indices[k++] = b + 1;
            }
        return Upload(positions, normals, uvs, indices);
    }

    internal static Vector3[] ComputeNormals(ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices)
    {
        var normals = new Vector3[positions.Length];
        for (var i = 0; i < indices.Length; i += 3)
        {
            int a = indices[i], b = indices[i + 1], c = indices[i + 2];
            var face = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]); // area-weighted
            normals[a] += face;
            normals[b] += face;
            normals[c] += face;
        }
        for (var i = 0; i < normals.Length; i++)
            normals[i] = normals[i].LengthSquared() > 0f ? Vector3.Normalize(normals[i]) : Vector3.UnitY;
        return normals;
    }

    /// <summary>
    /// Copies the data into raylib-allocated buffers (raylib frees them in <c>UnloadMesh</c>) and uploads it. raylib
    /// indices are 16-bit, so larger meshes are expanded to unindexed triangles.
    /// </summary>
    private static unsafe RlMesh Upload(ReadOnlySpan<Vector3> positions, ReadOnlySpan<Vector3> normals, ReadOnlySpan<Vector2> uvs, ReadOnlySpan<int> indices)
    {
        var indexed = positions.Length <= ushort.MaxValue;
        var vertexCount = indexed ? positions.Length : indices.Length;
        var mesh = new RlMesh
        {
            VertexCount = vertexCount,
            TriangleCount = indices.Length / 3,
            Vertices = (float*)Raylib.MemAlloc((uint)(vertexCount * 3 * sizeof(float))),
            Normals = (float*)Raylib.MemAlloc((uint)(vertexCount * 3 * sizeof(float))),
            TexCoords = (float*)Raylib.MemAlloc((uint)(vertexCount * 2 * sizeof(float))),
        };
        var vertices = new Span<Vector3>(mesh.Vertices, vertexCount);
        var outNormals = new Span<Vector3>(mesh.Normals, vertexCount);
        var outUvs = new Span<Vector2>(mesh.TexCoords, vertexCount);
        if (indexed)
        {
            positions.CopyTo(vertices);
            normals.CopyTo(outNormals);
            if (uvs.Length != 0) uvs.CopyTo(outUvs);
            else outUvs.Clear();
            mesh.Indices = (ushort*)Raylib.MemAlloc((uint)(indices.Length * sizeof(ushort)));
            for (var i = 0; i < indices.Length; i++) mesh.Indices[i] = (ushort)indices[i];
        }
        else
        {
            for (var i = 0; i < indices.Length; i++)
            {
                var src = indices[i];
                vertices[i] = positions[src];
                outNormals[i] = normals[src];
                outUvs[i] = uvs.Length != 0 ? uvs[src] : default;
            }
        }
        Raylib.UploadMesh(ref mesh, false);
        return mesh;
    }

    private enum MeshShape : byte { Cube, Sphere, Plane, Cylinder, Capsule }

    private readonly record struct MeshKey(MeshShape Shape, float A, float B, int I, int J);
}
