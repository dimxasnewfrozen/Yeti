using System.Globalization;
using System.Numerics;
using Yeti.Assets;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a GPU mesh managed by <see cref="Meshes"/>. Copy it freely; <c>default</c> is invalid.
/// </summary>
/// <remarks>
/// Primitives (<see cref="Meshes.Cube"/>, ...) are assets with virtual paths such as <c>yeti:mesh/cube?size=1</c>, so
/// scenes save them. A mesh made with <see cref="Meshes.Create"/> has a negative <see cref="Id"/>, has no path, and
/// can't be saved in a scene.
/// </remarks>
public readonly struct Mesh : IEquatable<Mesh>, IAssetHandle<Mesh>
{
    internal Mesh(int id) => Id = id;

    /// <summary>
    /// The handle's id: positive for primitives (their <see cref="AssetServer"/> id), negative for meshes made with
    /// <see cref="Meshes.Create"/>, 0 for invalid. Ids are never reused.
    /// </summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Meshes"/> (it may not be loaded).</summary>
    public bool IsValid => Id != 0;

    /// <summary>The <see cref="AssetServer"/> id; 0 for invalid handles and for meshes made with <see cref="Meshes.Create"/>.</summary>
    public int AssetId => Id > 0 ? Id : 0;

    /// <summary>The asset type meshes are registered under.</summary>
    public static Type AssetType => typeof(MeshAsset);

    /// <summary>A handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>.</summary>
    public static Mesh FromAssetId(int id) => new(id > 0 ? id : 0);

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

/// <summary>A GPU mesh with its local bounds. Primitives are parsed on a worker and built on the main thread.</summary>
internal sealed class MeshAsset
{
    public MeshKey Key;

    /// <summary>The CPU data (picking, bounds) with its device side (<see cref="MeshData.Gpu"/>); null until built.</summary>
    public MeshData? Native;
    public BoundingSphere Bounds;
}

internal enum MeshShape : byte { Cube, Sphere, Plane, Cylinder, Capsule }

/// <summary>
/// A primitive's shape and parameters; <see cref="Path"/> is its canonical virtual path: the shape name, then every
/// parameter in a fixed order with defaults written out, floats in invariant round-trip form. Equal keys are the same
/// primitive however their paths were spelled.
/// </summary>
internal readonly record struct MeshKey(MeshShape Shape, float A, float B, int I, int J)
{
    private const string Prefix = AssetServer.VirtualScheme + "mesh/";

    public string Path => Shape switch
    {
        MeshShape.Cube => $"{Prefix}cube?size={F(A)}",
        MeshShape.Sphere => $"{Prefix}sphere?radius={F(A)}&rings={I}&slices={J}",
        MeshShape.Plane => $"{Prefix}plane?width={F(A)}&depth={F(B)}&resX={I}&resZ={J}",
        MeshShape.Cylinder => $"{Prefix}cylinder?radius={F(A)}&height={F(B)}&slices={I}",
        _ => $"{Prefix}capsule?radius={F(A)}&height={F(B)}&rings={I}&slices={J}",
    };

    /// <summary>The canonical form of a mesh path (see <see cref="Path"/>); throws like <see cref="Parse"/>.</summary>
    public static string Canonicalize(string path) => Parse(path).Path;

    private static string F(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses <c>yeti:mesh/&lt;shape&gt;?name=value&amp;...</c>. Parameters may come in any order; missing ones take
    /// the defaults of the matching <see cref="Meshes"/> method.
    /// </summary>
    /// <exception cref="NotSupportedException">Not a <c>yeti:mesh/</c> path, or an unknown shape.</exception>
    /// <exception cref="ArgumentException">A parameter is unknown, malformed or out of range.</exception>
    public static MeshKey Parse(string path)
    {
        if (!path.StartsWith(Prefix, StringComparison.Ordinal))
            throw new NotSupportedException($"'{path}' is not a mesh path; meshes load from yeti:mesh/<shape>?... paths.");
        var rest = path.AsSpan(Prefix.Length);
        var q = rest.IndexOf('?');
        var shapeName = (q < 0 ? rest : rest[..q]).ToString();
        var query = q < 0 ? ReadOnlySpan<char>.Empty : rest[(q + 1)..];
        var key = shapeName switch
        {
            "cube" => new MeshKey(MeshShape.Cube, 1f, 0, 0, 0),
            "sphere" => new MeshKey(MeshShape.Sphere, 0.5f, 0, 16, 16),
            "plane" => new MeshKey(MeshShape.Plane, 1f, 1f, 1, 1),
            "cylinder" => new MeshKey(MeshShape.Cylinder, 0.5f, 1f, 16, 0),
            "capsule" => new MeshKey(MeshShape.Capsule, 0.5f, 2f, 8, 16),
            _ => throw new NotSupportedException($"Unknown mesh shape '{shapeName}' in '{path}'."),
        };
        foreach (var range in query.Split('&'))
        {
            var pair = query[range];
            if (pair.IsEmpty) continue;
            var eq = pair.IndexOf('=');
            if (eq <= 0) throw new ArgumentException($"Malformed parameter '{pair}' in '{path}'.", nameof(path));
            var name = pair[..eq].ToString();
            var value = pair[(eq + 1)..];
            key = (key.Shape, name) switch
            {
                (MeshShape.Cube, "size") or (MeshShape.Sphere or MeshShape.Cylinder or MeshShape.Capsule, "radius")
                    or (MeshShape.Plane, "width") => key with { A = Float(value, path) },
                (MeshShape.Plane, "depth") or (MeshShape.Cylinder or MeshShape.Capsule, "height") => key with { B = Float(value, path) },
                (MeshShape.Sphere or MeshShape.Capsule, "rings") or (MeshShape.Plane, "resX") or (MeshShape.Cylinder, "slices")
                    => key with { I = Int(value, path) },
                (MeshShape.Sphere or MeshShape.Capsule, "slices") or (MeshShape.Plane, "resZ") => key with { J = Int(value, path) },
                _ => throw new ArgumentException($"Unknown parameter '{name}' for a {shapeName} in '{path}'.", nameof(path)),
            };
        }
        key.Validate();
        return key;
    }

    /// <summary>Checks the parameters, with the same rules as the <see cref="Meshes"/> methods.</summary>
    public void Validate()
    {
        switch (Shape)
        {
            case MeshShape.Cube:
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(A, "size");
                break;
            case MeshShape.Sphere:
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(A, "radius");
                ArgumentOutOfRangeException.ThrowIfLessThan(I, 3, "rings");
                ArgumentOutOfRangeException.ThrowIfLessThan(J, 3, "slices");
                break;
            case MeshShape.Plane:
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(A, "width");
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(B, "depth");
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(I, "resX");
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(J, "resZ");
                break;
            case MeshShape.Cylinder:
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(A, "radius");
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(B, "height");
                ArgumentOutOfRangeException.ThrowIfLessThan(I, 3, "slices");
                break;
            default:
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(A, "radius");
                ArgumentOutOfRangeException.ThrowIfLessThan(B, 2f * A, "height");
                ArgumentOutOfRangeException.ThrowIfLessThan(I, 2, "rings");
                ArgumentOutOfRangeException.ThrowIfLessThan(J, 3, "slices");
                break;
        }
        if (!float.IsFinite(A) || !float.IsFinite(B))
            throw new ArgumentOutOfRangeException(nameof(A), "Mesh sizes must be finite.");
    }

    private static float Float(ReadOnlySpan<char> value, string path) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)
            ? f
            : throw new ArgumentException($"'{value}' is not a number in '{path}'.", nameof(path));

    private static int Int(ReadOnlySpan<char> value, string path) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)
            ? i
            : throw new ArgumentException($"'{value}' is not an integer in '{path}'.", nameof(path));
}

/// <summary>
/// Builds primitive meshes from their virtual paths. No file I/O. Paths are normalized to a <see cref="MeshKey"/>, and
/// assets with equal keys share one GPU mesh, so differently spelled paths for the same primitive (e.g.
/// <c>yeti:mesh/cube</c> and <c>yeti:mesh/cube?size=1.0</c>) don't upload it twice even though the server keeps them
/// under separate ids.
/// </summary>
internal sealed class MeshLoader(Window window) : IAssetLoader<MeshAsset>
{
    private readonly Dictionary<MeshKey, (MeshData Native, BoundingSphere Bounds, int Users)> _shared = []; // main thread only

    public IReadOnlyList<string> Extensions => [];

    public MeshAsset LoadOnWorker(AssetLoadContext context) => new() { Key = MeshKey.Parse(context.Path) };

    public bool FinishOnMainThread(MeshAsset asset, AssetLoadContext context)
    {
        if (!window.IsOpen)
            throw new InvalidOperationException("Meshes need the window: create them in app.OnStartup or in a system, not while building the app.");
        var k = asset.Key;
        if (_shared.TryGetValue(k, out var shared))
        {
            _shared[k] = shared with { Users = shared.Users + 1 };
            asset.Native = shared.Native;
            asset.Bounds = shared.Bounds;
            return true;
        }
        var importers = GpuInterop.Importers;
        var native = k.Shape switch
        {
            MeshShape.Cube => Meshes.Generated(importers.GenerateMesh(MeshPrimitive.Cube, k.A, k.A, k.A, 0, 0)),
            MeshShape.Sphere => Meshes.Generated(importers.GenerateMesh(MeshPrimitive.Sphere, k.A, 0, 0, k.I, k.J)),
            MeshShape.Plane => Meshes.Generated(importers.GenerateMesh(MeshPrimitive.Plane, k.A, k.B, 0, k.I, k.J)),
            MeshShape.Cylinder => Meshes.CenteredCylinder(k.A, k.B, k.I),
            _ => Meshes.BuildCapsule(k.A, k.B, k.I, k.J),
        };
        if (native.Gpu == null) throw new InvalidOperationException($"Could not create the mesh '{context.Path}'.");
        asset.Native = native;
        asset.Bounds = Meshes.ComputeBounds(native);
        _shared[k] = (native, asset.Bounds, 1);
        return true;
    }

    public void Unload(MeshAsset asset)
    {
        if (asset.Native is not { } native) return; // never finished: nothing uploaded, nothing shared
        if (_shared.TryGetValue(asset.Key, out var shared) && ReferenceEquals(shared.Native, native))
        {
            if (shared.Users > 1)
                _shared[asset.Key] = shared with { Users = shared.Users - 1 };
            else
            {
                _shared.Remove(asset.Key);
                GpuInterop.Destroy(native);
            }
        }
        else
        {
            GpuInterop.Destroy(native);
        }
        asset.Native = null;
    }
}

/// <summary>
/// Creates GPU meshes: primitives, which are assets on the app's <see cref="AssetServer"/>, and meshes built from
/// your own vertex data. A resource added by <see cref="Client.ClientPlugin"/>. Everything still loaded is freed at
/// shutdown.
/// </summary>
/// <remarks>
/// <para>Primitives are centered on the origin (the plane lies in XZ facing +Y; cylinder and capsule stand along Y) and are
/// cached: asking twice with the same parameters returns the same handle. Their virtual paths are
/// <c>yeti:mesh/cube?size=1</c>, <c>yeti:mesh/sphere?radius=0.5&amp;rings=16&amp;slices=16</c>,
/// <c>yeti:mesh/plane?width=1&amp;depth=1&amp;resX=1&amp;resZ=1</c>,
/// <c>yeti:mesh/cylinder?radius=0.5&amp;height=1&amp;slices=16</c> and
/// <c>yeti:mesh/capsule?radius=0.5&amp;height=2&amp;rings=8&amp;slices=16</c>; scenes save primitive handles as these.
/// <see cref="Meshes"/> holds one reference to each primitive it hands out.</para>
/// <para>Meshes from <see cref="Create"/> stay outside the asset server: they have no path and can't be saved in a scene.</para>
/// <para>Meshes live on the GPU, so create them once the window exists: in <c>app.OnStartup</c> callbacks or in systems,
/// not while building the app. Call from the main thread.</para>
/// </remarks>
public sealed class Meshes
{
    private readonly Window _window;
    private readonly AssetServer _assets;
    private readonly Dictionary<MeshKey, Mesh> _cache = [];
    private readonly List<MeshData?> _created = [null]; // index = -Id
    private readonly List<BoundingSphere> _createdBounds = [default];
    private int _createdCount;

    internal Meshes(Window window, AssetServer assets)
    {
        _window = window;
        _assets = assets;
        assets.Register(new MeshLoader(window));
    }

    /// <summary>The number of meshes currently loaded: primitives handed out by this resource plus created meshes.</summary>
    public int Count
    {
        get
        {
            var n = _createdCount;
            foreach (var mesh in _cache.Values)
                if (_assets.GetState(mesh.Id) == LoadState.Loaded) n++;
            return n;
        }
    }

    /// <summary>A cube with edges of <paramref name="size"/> meters.</summary>
    public Mesh Cube(float size = 1f) => Cached(new MeshKey(MeshShape.Cube, size, 0, 0, 0));

    /// <summary>A UV sphere. More <paramref name="rings"/> (latitude) and <paramref name="slices"/> (longitude) is smoother.</summary>
    public Mesh Sphere(float radius = 0.5f, int rings = 16, int slices = 16) =>
        Cached(new MeshKey(MeshShape.Sphere, radius, 0, rings, slices));

    /// <summary>A flat rectangle in the XZ plane facing +Y, subdivided <paramref name="resX"/> × <paramref name="resZ"/> times.</summary>
    public Mesh Plane(float width = 1f, float depth = 1f, int resX = 1, int resZ = 1) =>
        Cached(new MeshKey(MeshShape.Plane, width, depth, resX, resZ));

    /// <summary>A capped cylinder along Y, centered on the origin.</summary>
    public Mesh Cylinder(float radius = 0.5f, float height = 1f, int slices = 16) =>
        Cached(new MeshKey(MeshShape.Cylinder, radius, height, slices, 0));

    /// <summary>
    /// A capsule along Y, centered on the origin. <paramref name="height"/> is the total height, tip to tip (at least
    /// <c>2 * radius</c>). <paramref name="rings"/> is per hemisphere.
    /// </summary>
    public Mesh Capsule(float radius = 0.5f, float height = 2f, int rings = 8, int slices = 16) =>
        Cached(new MeshKey(MeshShape.Capsule, radius, height, rings, slices));

    /// <summary>
    /// Creates a mesh from triangles: every three <paramref name="indices"/> form one counter-clockwise (front-facing)
    /// triangle. Not cached, and not an asset: it has no path and can't be saved in a scene.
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
        var native = Upload(positions, normals, uvs, indices);
        if (native.Gpu == null) throw new InvalidOperationException("Could not create the mesh.");
        _created.Add(native);
        _createdBounds.Add(ComputeBounds(native));
        _createdCount++;
        return new Mesh(-(_created.Count - 1));
    }

    /// <summary>The mesh's load state. Created meshes are <see cref="LoadState.Loaded"/> until unloaded.</summary>
    public LoadState GetState(Mesh mesh) =>
        mesh.Id < 0 ? (IsLoaded(mesh) ? LoadState.Loaded : LoadState.NotLoaded) : _assets.GetState(mesh.Id);

    /// <summary>Whether <paramref name="mesh"/> is valid and loaded.</summary>
    public bool IsLoaded(Mesh mesh) => TryGet(mesh.Id, out _, out _);

    /// <summary>
    /// Frees the mesh's GPU memory now. Its handles become unloaded and draw nothing; asking for the same primitive
    /// again creates it anew (under the same id). Unloading twice is harmless.
    /// </summary>
    public void Unload(Mesh mesh)
    {
        if (mesh.Id > 0)
        {
            if (_assets.GetPath(mesh.Id) is not { } path) return;
            // Normalize: the handle may come from a differently spelled path (a scene's), and only the cache entry
            // that is this very handle may be dropped.
            if (AssetServer.IsVirtualPath(path) && _cache.TryGetValue(MeshKey.Parse(path), out var cached) && cached == mesh)
                _cache.Remove(MeshKey.Parse(path));
            while (_assets.GetRefCount(mesh.Id) > 0) _assets.Release(mesh.Id);
            _assets.Unpin(mesh.Id);
            return;
        }
        var index = -mesh.Id;
        if (index <= 0 || index >= _created.Count || _created[index] is not { } created) return;
        GpuInterop.Destroy(created);
        _created[index] = null;
        _createdCount--;
    }

    /// <summary>The mesh (CPU data and device side) and its local bounds, if loaded. Resolved per draw so reloads apply.</summary>
    internal bool TryGet(int id, out MeshData native, out BoundingSphere bounds)
    {
        if (id > 0 && _assets.TryGet<MeshAsset>(id, out var asset) && asset.Native is { Gpu: not null } loaded)
        {
            (native, bounds) = (loaded, asset.Bounds);
            return true;
        }
        var index = -id;
        if (index > 0 && index < _created.Count && _created[index] is { Gpu: not null } created)
        {
            (native, bounds) = (created, _createdBounds[index]);
            return true;
        }
        (native, bounds) = (null!, default);
        return false;
    }

    /// <summary>Frees everything. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll()
    {
        _assets.UnloadAll<MeshAsset>();
        _cache.Clear();
        for (var i = 1; i < _created.Count; i++)
            if (_created[i] is { } created) GpuInterop.Destroy(created);
        _created.Clear();
        _created.Add(null);
        _createdBounds.Clear();
        _createdBounds.Add(default);
        _createdCount = 0;
    }

    private Mesh Cached(MeshKey key)
    {
        if (_cache.TryGetValue(key, out var cached) && _assets.GetState(cached.Id) == LoadState.Loaded) return cached;
        key.Validate();
        EnsureWindow();
        if (cached.IsValid) _assets.Release(cached.Id); // drop the stale reference before taking a new one
        var mesh = new Mesh(_assets.LoadNow<MeshAsset>(key.Path));
        _cache[key] = mesh;
        return mesh;
    }

    internal static BoundingSphere ComputeBounds(MeshData native)
    {
        var (min, max) = native.Bounds(); // raylib's GetMeshBoundingBox
        return BoundingSphere.FromBox(min, max);
    }

    private void EnsureWindow()
    {
        if (!_window.IsOpen)
            throw new InvalidOperationException("Meshes need the window: create them in app.OnStartup or in a system, not while building the app.");
    }

    /// <summary>raylib's cylinder spans y = 0..height; shift it down so it's centered like the other primitives.</summary>
    internal static MeshData CenteredCylinder(float radius, float height, int slices)
    {
        var mesh = GpuInterop.Importers.GenerateMesh(MeshPrimitive.Cylinder, radius, height, 0, slices, 0);
        if (mesh.Vertices != null)
        {
            var half = height * 0.5f;
            for (var i = 0; i < mesh.VertexCount; i++) mesh.Vertices[i * 3 + 1] -= half;
        }
        return Generated(mesh);
    }

    /// <summary>A generated mesh (the backend's <see cref="IAssetImporters.GenerateMesh"/>), uploaded to the device.</summary>
    internal static MeshData Generated(MeshData mesh)
    {
        if (mesh.VertexCount > 0 && mesh.Vertices != null) GpuInterop.UploadMesh(mesh, dynamic: false);
        return mesh;
    }

    internal static MeshData BuildCapsule(float radius, float height, int rings, int slices)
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
    /// Copies the data into the mesh's CPU arrays (picking and bounds read them) and uploads it into device buffers. A
    /// mesh of more than 65,535 vertices uploads with 32-bit indices (S7a, <see cref="GpuInterop.UploadMesh32"/>); its CPU
    /// arrays are unindexed triangles, which is what picking (<see cref="MeshRaycast"/>) reads without 16-bit indices.
    /// </summary>
    private static MeshData Upload(ReadOnlySpan<Vector3> positions, ReadOnlySpan<Vector3> normals, ReadOnlySpan<Vector2> uvs, ReadOnlySpan<int> indices)
    {
        var indexed = positions.Length <= ushort.MaxValue;
        var vertexCount = indexed ? positions.Length : indices.Length;
        var mesh = new MeshData
        {
            VertexCount = vertexCount,
            TriangleCount = indices.Length / 3,
            Vertices = new float[vertexCount * 3],
            Normals = new float[vertexCount * 3],
            TexCoords = new float[vertexCount * 2],
        };
        var vertices = System.Runtime.InteropServices.MemoryMarshal.Cast<float, Vector3>(mesh.Vertices.AsSpan());
        var outNormals = System.Runtime.InteropServices.MemoryMarshal.Cast<float, Vector3>(mesh.Normals.AsSpan());
        var outUvs = System.Runtime.InteropServices.MemoryMarshal.Cast<float, Vector2>(mesh.TexCoords.AsSpan());
        if (indexed)
        {
            positions.CopyTo(vertices);
            normals.CopyTo(outNormals);
            if (uvs.Length != 0) uvs.CopyTo(outUvs);
            mesh.Indices = new ushort[indices.Length];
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
            GpuInterop.UploadMesh32(mesh, positions, normals, uvs, indices); // indexed on the GPU
            return mesh;
        }
        GpuInterop.UploadMesh(mesh, dynamic: false); // device buffers, one stream per attribute
        return mesh;
    }
}
