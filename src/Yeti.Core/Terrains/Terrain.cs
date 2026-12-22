using System.Numerics;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Terrains;

/// <summary>One texture layer of a <see cref="TerrainData"/>, painted through its splat weights.</summary>
public struct TerrainLayer
{
    /// <summary>The color texture, relative to the asset root. Loaded by clients only; empty draws <see cref="Tint"/> alone.</summary>
    [AssetPath] public string Texture;

    /// <summary>
    /// An optional tangent-space normal map (OpenGL convention), relative to the asset root. Used while the terrain has at
    /// most 4 layers (texture units are limited); ignored on <see cref="Triplanar"/> layers.
    /// </summary>
    [AssetPath] public string NormalMap;

    /// <summary>
    /// An optional material file (<c>.material.json</c>), relative to the asset root, to take the look from: its texture and
    /// normal map where <see cref="Texture"/> and <see cref="NormalMap"/> are empty, and its colour, which multiplies
    /// <see cref="Tint"/>. A change to the file shows at once. Loaded by clients only; its other fields don't apply to terrain.
    /// </summary>
    [AssetPath] public string Material;

    /// <summary>Meters one repeat of the texture covers. Default 4.</summary>
    [Unit(FieldUnit.Meters)]
    public float Tiling;

    /// <summary>Multiplies the texture. Default white.</summary>
    public Color Tint;

    /// <summary>
    /// Maps the texture from three axes instead of straight down, so it doesn't stretch on cliffs (rock layers). Costs
    /// three texture reads for this layer. Default off.
    /// </summary>
    public bool Triplanar;

    /// <summary>
    /// What the ground painted with this layer is made of (grass, dirt, rock...), for footsteps and effects: physics
    /// reports the most-weighted layer's material under a point (<c>PhysicsWorld3D.SurfaceAt</c>,
    /// <see cref="TerrainData.SurfaceAt"/>). <see cref="Surfaces.SurfaceMaterial.None"/> by default.
    /// </summary>
    public Surfaces.SurfaceMaterial Surface;

    /// <summary>
    /// Breaks up the texture's visible repeat, 0 (off) to 1: the texture is read twice, each read shifted by a
    /// random offset of up to this share of a repeat that changes smoothly across the ground, and the two are blended,
    /// so distant slopes don't show a grid of the same pattern. Costs one more texture read for this layer (three on
    /// <see cref="Triplanar"/> layers); normal maps aren't shifted. Clients on the GL backend draw without it. Defaults to
    /// <see cref="DefaultAntiTiling"/>; set 0 for textures that must line up (paths, markings).
    /// </summary>
    [Range(0, 1)]
    public float AntiTiling;

    /// <summary>The default <see cref="AntiTiling"/>: 1 (on).</summary>
    public const float DefaultAntiTiling = 1f;

    /// <summary>A layer with no texture, a tiling of 4 m, a white tint and <see cref="DefaultAntiTiling"/>.</summary>
    public TerrainLayer()
    {
        Texture = "";
        NormalMap = "";
        Material = "";
        Tiling = 4f;
        Tint = Color.White;
        AntiTiling = DefaultAntiTiling;
    }

    /// <summary>A layer showing <paramref name="texture"/> every <paramref name="tiling"/> meters.</summary>
    public TerrainLayer(string texture, float tiling = 4f) : this()
    {
        Texture = texture ?? "";
        Tiling = tiling;
    }
}

/// <summary>
/// A handle to a loaded <see cref="TerrainData"/> (a binary <c>.terrain</c> file, see <see cref="TerrainFile"/>). Store it
/// in <see cref="Terrain.Data"/>; scenes save it as the file's path. <c>default</c> is invalid.
/// </summary>
/// <remarks>
/// The loader is registered by Core's <see cref="AssetsPlugin"/> (a game may replace it). Besides files, the virtual path
/// <c>yeti:terrain/flat?samples=257&amp;size=256&amp;height=100&amp;chunk=32</c> (any of the parameters, in any order)
/// loads a flat terrain, for terrains a game shapes in code; scenes save that path, so the shape isn't saved.
/// </remarks>
public readonly record struct TerrainAsset : IAssetHandle<TerrainAsset>
{
    internal TerrainAsset(int id) => Id = id;

    /// <summary>The asset's <see cref="AssetServer"/> id: 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from a load (the data may not be loaded yet).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <inheritdoc />
    public static Type AssetType => typeof(TerrainData);

    /// <inheritdoc />
    public static TerrainAsset FromAssetId(int id) => new(id);

    /// <summary>Starts loading the terrain at <paramref name="path"/> in the background. Adds a reference.</summary>
    public static TerrainAsset Load(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return new TerrainAsset(assets.Load<TerrainData>(path));
    }

    /// <summary>Loads the terrain at <paramref name="path"/> now. Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a valid terrain.</exception>
    public static TerrainAsset LoadNow(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return new TerrainAsset(assets.LoadNow<TerrainData>(path));
    }

    /// <summary>
    /// Writes <paramref name="data"/> to <paramref name="path"/> (relative to the asset root), then loads it and returns
    /// its handle (one reference). The asset holds its own copy with exactly <paramref name="data"/>'s values (heights
    /// aren't rounded to the file's precision); get it with <see cref="TryGet"/> to change the terrain from then on. If
    /// the file was already loaded, that copy is updated in place.
    /// </summary>
    public static TerrainAsset Create(AssetServer assets, string path, TerrainData data)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(data);
        var full = Path.GetFullPath(path, assets.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using (var file = File.Create(full)) TerrainFile.Write(data, file);
        var handle = new TerrainAsset(assets.LoadNow<TerrainData>(full));
        if (handle.TryGet(assets, out var loaded) && !ReferenceEquals(loaded, data))
        {
            if (loaded.SamplesX != data.SamplesX || loaded.SamplesZ != data.SamplesZ || loaded.SplatWidth != data.SplatWidth
                || loaded.SplatDepth != data.SplatDepth || loaded.ChunkSize != data.ChunkSize)
            {
                assets.ReloadNow(handle.Id); // an older version of the file, of another size, was loaded
                handle.TryGet(assets, out loaded);
            }
            loaded.CopyFrom(data);
        }
        return handle;
    }

    /// <summary>The loaded data, if it is loaded.</summary>
    public bool TryGet(AssetServer assets, out TerrainData data)
    {
        data = null!;
        return assets != null && IsValid && assets.TryGet(Id, out data!) && data != null;
    }
}

/// <summary>
/// A heightfield terrain in the world: the entity's position is the terrain's corner (sample 0, 0); its rotation and
/// scale are ignored. The data lives in a <see cref="TerrainAsset"/>. Clients draw it (Yeti.Client), Yeti.Physics3D
/// builds static collision for it when <see cref="Collision"/> is set, and Yeti.Navigation bakes it into navmeshes
/// when <see cref="Navigation"/> is set. Headless plain data.
/// </summary>
[SceneName("yeti.terrain")]
public struct Terrain : IComponent
{
    /// <summary>The heights, splat weights and layers.</summary>
    public TerrainAsset Data;

    /// <summary>Casts shadows (clients). Default true.</summary>
    public bool CastShadows;

    /// <summary>Receives shadows (clients). Default true.</summary>
    public bool ReceiveShadows;

    /// <summary>The render layer (0..31) tested against <c>Camera3D.LayerMask</c>. Default 0.</summary>
    [Range(0, 31)]
    public int RenderLayer;

    /// <summary>Yeti.Physics3D builds static mesh colliders for it. Default true.</summary>
    public bool Collision;

    /// <summary>The collision category bits (like <c>Collider3D.Category</c>). Default 1.</summary>
    public uint Category;

    /// <summary>The categories it collides with (like <c>Collider3D.Mask</c>). Default all.</summary>
    public uint Mask;

    /// <summary>Surface friction (like <c>Collider3D.Friction</c>). Default 0.6.</summary>
    [Range(0)]
    public float Friction;

    /// <summary>Yeti.Navigation's terrain source includes it in navmesh bakes. Default true.</summary>
    public bool Navigation;

    /// <summary>A terrain with no data yet, drawn with shadows, colliding and walkable.</summary>
    public Terrain()
    {
        CastShadows = true;
        ReceiveShadows = true;
        Collision = true;
        Category = 1;
        Mask = uint.MaxValue;
        Friction = 0.6f;
        Navigation = true;
    }

    /// <summary>A terrain showing <paramref name="data"/>.</summary>
    public Terrain(TerrainAsset data) : this() => Data = data;

    /// <summary>Where a terrain entity's sample (0, 0) is in the world: its world position.</summary>
    public static Vector3 GetOrigin(Entity entity) => entity.WorldPosition();
}

/// <summary>
/// World-space questions about every <see cref="Terrain"/> in the world: the ground height under a point, its normal,
/// and raycasts. A resource added by Core's <see cref="AssetsPlugin"/>; headless, so servers and gameplay use it too.
/// Allocates nothing.
/// </summary>
/// <remarks>Where terrains overlap, the highest one answers <see cref="SampleHeight(Vector3, out float)"/>. Terrains whose data isn't loaded are skipped.</remarks>
public sealed class TerrainQueries
{
    private readonly AssetServer _assets;
    private readonly Query<Terrain> _query;

    internal TerrainQueries(World world, AssetServer assets)
    {
        _assets = assets;
        _query = world.Query<Terrain>();
    }

    /// <summary>The data of a terrain entity, if it has a <see cref="Terrain"/> whose data is loaded.</summary>
    public bool TryGetData(Entity entity, out TerrainData data)
    {
        data = null!;
        return entity.IsAlive && entity.TryGet<Terrain>(out var terrain) && terrain.Data.TryGet(_assets, out data);
    }

    /// <summary>The terrain height under <paramref name="position"/> (world X and Z; Y is ignored).</summary>
    /// <param name="position">The world point.</param>
    /// <param name="height">The world height of the ground there.</param>
    /// <param name="terrain">The terrain that answered.</param>
    /// <returns>False when no terrain covers the point.</returns>
    public bool SampleHeight(Vector3 position, out float height, out Entity terrain)
    {
        height = float.MinValue;
        terrain = default;
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                if (!chunk.Span1[i].Data.TryGet(_assets, out var data)) continue;
                var entity = chunk.Entities[i];
                var origin = Terrain.GetOrigin(entity);
                var local = position - origin;
                if (local.X < 0 || local.Z < 0 || local.X > data.Size.X || local.Z > data.Size.Y) continue;
                var h = data.SampleHeight(local.X, local.Z) + origin.Y;
                if (h <= height) continue;
                height = h;
                terrain = entity;
            }
        return terrain != default;
    }

    /// <summary>The terrain height under <paramref name="position"/>; false when no terrain covers it.</summary>
    public bool SampleHeight(Vector3 position, out float height) => SampleHeight(position, out height, out _);

    /// <summary>
    /// The <see cref="TerrainLayer.Surface"/> of the most-weighted layer under <paramref name="position"/> (world X and Z);
    /// false (and <see cref="Surfaces.SurfaceMaterial.None"/>) when no terrain covers it.
    /// </summary>
    public bool SurfaceAt(Vector3 position, out Surfaces.SurfaceMaterial surface)
    {
        surface = default;
        if (!SampleHeight(position, out _, out var terrain) || !TryGetData(terrain, out var data)) return false;
        var local = position - Terrain.GetOrigin(terrain);
        surface = data.SurfaceAt(local.X, local.Z);
        return true;
    }

    /// <summary>The smooth surface normal under <paramref name="position"/>; false (and +Y) when no terrain covers it.</summary>
    public bool SampleNormal(Vector3 position, out Vector3 normal)
    {
        normal = Vector3.UnitY;
        if (!SampleHeight(position, out _, out var terrain) || !TryGetData(terrain, out var data)) return false;
        var local = position - Terrain.GetOrigin(terrain);
        normal = data.SampleNormal(local.X, local.Z);
        return true;
    }

    /// <summary>Casts a ray against every terrain's triangles (both faces) and returns the closest hit.</summary>
    /// <param name="origin">The ray's start, in the world.</param>
    /// <param name="direction">Its direction; need not be normalized.</param>
    /// <param name="maxDistance">How far to look, in meters.</param>
    /// <param name="hit">The closest hit, with its terrain entity.</param>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out TerrainHit hit)
    {
        hit = default;
        var best = maxDistance;
        var found = false;
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                if (!chunk.Span1[i].Data.TryGet(_assets, out var data)) continue;
                var entity = chunk.Entities[i];
                var corner = Terrain.GetOrigin(entity);
                if (!data.Raycast(origin - corner, direction, best, out var h)) continue;
                found = true;
                best = h.Distance;
                hit = h;
                hit.Point += corner;
                hit.Entity = entity;
            }
        return found;
    }
}
