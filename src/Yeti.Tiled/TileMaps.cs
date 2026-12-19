using System.Numerics;
using Yeti.Assets;
using Yeti.Transforms;

namespace Yeti.Tiled;

/// <summary>A handle to a <see cref="TileMap"/> loaded by <see cref="TileMaps"/>. <c>default</c> is invalid.</summary>
public readonly record struct TileMapHandle : IAssetHandle<TileMapHandle>
{
    internal TileMapHandle(int id) => Id = id;

    /// <summary>The handle's id: the map's <see cref="Yeti.Assets.AssetServer"/> id, 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="TileMaps.Load"/> or <see cref="TileMaps.LoadAsync"/> (the map may not be loaded).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <inheritdoc />
    public static Type AssetType => typeof(TileMap);

    /// <inheritdoc />
    public static TileMapHandle FromAssetId(int id) => new(id);
}

/// <summary>On the root entity of a spawned map (see <see cref="TileMaps.Spawn"/>).</summary>
public struct TileMapRoot : IComponent
{
    /// <summary>The map this entity shows.</summary>
    public TileMapHandle Map;
}

/// <summary>On each tile-layer child of a spawned map. The client renders these.</summary>
public struct TileLayerRef : IComponent
{
    /// <summary>The map the layer belongs to.</summary>
    public TileMapHandle Map;

    /// <summary>Index into <see cref="TileMap.TileLayers"/>.</summary>
    public int LayerIndex;
}

/// <summary>On each object child of a spawned map. Look up the object with <see cref="TileMaps.GetObject"/>.</summary>
public struct TiledObjectRef : IComponent
{
    /// <summary>The map the object belongs to.</summary>
    public TileMapHandle Map;

    /// <summary>Index into <see cref="TileMap.ObjectLayers"/>.</summary>
    public int LayerIndex;

    /// <summary>Index into that layer's <see cref="ObjectLayer.Objects"/>.</summary>
    public int ObjectIndex;
}

/// <summary>
/// Loads Tiled maps (.tmx, .tmj, with embedded or external .tsx/.tsj tilesets) and spawns them as entities.
/// Inserted into <c>app.Resources</c> by <see cref="TiledPlugin"/>.
/// </summary>
/// <remarks>
/// <para>
/// Maps go through the app's <see cref="AssetServer"/>: a handle's <see cref="TileMapHandle.Id"/> is the asset id, paths
/// resolve against <see cref="AssetServer.Root"/>, and <see cref="Load"/> and <see cref="LoadAsync"/> share one cache.
/// Each load adds a reference; <see cref="Release"/> drops one, and the map is unloaded when none are left.
/// </para>
/// <para>
/// <b>Hot reload.</b> When the server's hot reload is on, saving a map, or an external tileset it uses, swaps in the
/// new <see cref="TileMap"/> under the same handle and raises an <see cref="AssetEventKind.Reloaded"/> event in
/// <see cref="AssetServer.Events"/> (check <c>e.Is&lt;TileMap&gt;()</c>). <see cref="Get"/> returns the new data and
/// the client redraws tile layers from it, but entities already made by <see cref="Spawn"/> are not respawned: a game
/// that wants new objects or layers deletes the old root on that event and spawns again. Until then, a layer or
/// object index on a spawned entity may no longer exist in the new map.
/// </para>
/// </remarks>
public sealed class TileMaps
{
    private readonly AssetServer _assets;
    private readonly HashSet<int> _ids = [];

    /// <summary>Creates a standalone cache with its own <see cref="AssetServer"/> (default root, no hot reload), for tools and tests.</summary>
    public TileMaps() : this(new AssetServer(new AssetConfig { HotReload = false })) { }

    /// <summary>Creates the cache on <paramref name="assets"/>, registering the Tiled map loader if it isn't yet.</summary>
    public TileMaps(AssetServer assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        _assets = assets;
        if (!assets.HasLoader<TileMap>())
            assets.Register(new TileMapLoader());
    }

    /// <summary>The number of maps loaded through this resource that are currently loaded.</summary>
    public int Count
    {
        get
        {
            var n = 0;
            foreach (var id in _ids)
                if (_assets.GetState(id) == LoadState.Loaded) n++;
            return n;
        }
    }

    /// <summary>
    /// Loads the map at <paramref name="path"/> now, or returns the existing handle if that file is already loaded.
    /// Adds a reference. Relative paths resolve against <see cref="AssetServer.Root"/>.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="NotSupportedException">The map is infinite or not orthogonal, or the extension is unknown.</exception>
    /// <exception cref="InvalidDataException">The file could not be parsed.</exception>
    public TileMapHandle Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var id = _assets.LoadNow<TileMap>(path);
        _ids.Add(id);
        return new TileMapHandle(id);
    }

    /// <summary>
    /// Starts loading the map at <paramref name="path"/> on a worker thread and returns its handle at once. Adds a
    /// reference. <see cref="TryGet"/> succeeds once <see cref="GetState"/> is <see cref="LoadState.Loaded"/>;
    /// <see cref="AssetServer.Events"/> reports the result (a failure is also logged).
    /// </summary>
    public TileMapHandle LoadAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var id = _assets.Load<TileMap>(path);
        _ids.Add(id);
        return new TileMapHandle(id);
    }

    /// <summary>The handle's load state.</summary>
    public LoadState GetState(TileMapHandle handle) => _assets.GetState(handle.Id);

    /// <summary>Drops a reference added by <see cref="Load"/> or <see cref="LoadAsync"/>; the map is unloaded when none are left.</summary>
    /// <remarks>Delete the map's spawned entities first: their handles stop resolving once it is unloaded.</remarks>
    /// <exception cref="ArgumentException">The handle is invalid.</exception>
    public void Release(TileMapHandle handle) => _assets.Release(handle.Id);

    /// <summary>The map behind <paramref name="handle"/>.</summary>
    /// <exception cref="ArgumentException">The handle is invalid, not loaded, or from another <see cref="AssetServer"/>.</exception>
    public TileMap Get(TileMapHandle handle) =>
        TryGet(handle, out var map)
            ? map
            : throw new ArgumentException($"Invalid tile map handle {handle.Id}.", nameof(handle));

    /// <summary>Gets the map behind <paramref name="handle"/>, if it is valid and loaded.</summary>
    public bool TryGet(TileMapHandle handle, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TileMap? map) =>
        _assets.TryGet<TileMap>(handle.Id, out map);

    /// <summary>The object a <see cref="TiledObjectRef"/> points to.</summary>
    /// <remarks>Throws if a hot reload removed that layer or object; see the class remarks.</remarks>
    public TiledObject GetObject(in TiledObjectRef objectRef) =>
        Get(objectRef.Map).ObjectLayers[objectRef.LayerIndex].Objects[objectRef.ObjectIndex];

    /// <summary>
    /// Finds the tile-layer entity named <paramref name="layerName"/> among the children of a map root returned by
    /// <see cref="Spawn"/>. Names are case-sensitive; with duplicates, the first layer in draw order wins.
    /// </summary>
    /// <returns>The layer entity, or the null entity (not <see cref="Entity.IsAlive"/>) if there is none.</returns>
    public Entity FindLayerEntity(Entity mapRoot, string layerName)
    {
        foreach (var child in mapRoot.Children)
            if (child.TryGet<TileLayerRef>(out var layer)
                && TryGet(layer.Map, out var map)
                && (uint)layer.LayerIndex < (uint)map.TileLayers.Count
                && map.TileLayers[layer.LayerIndex].Name == layerName)
                return child;
        return default;
    }

    /// <summary>
    /// Finds the object entity named <paramref name="objectName"/> among the children of a map root returned by
    /// <see cref="Spawn"/>. Names are case-sensitive; with duplicates, the first object (by layer, then object
    /// order) wins.
    /// </summary>
    /// <returns>The object entity, or the null entity (not <see cref="Entity.IsAlive"/>) if there is none.</returns>
    public Entity FindObjectEntity(Entity mapRoot, string objectName)
    {
        foreach (var child in mapRoot.Children)
            if (child.TryGet<TiledObjectRef>(out var obj)
                && TryGet(obj.Map, out var map)
                && (uint)obj.LayerIndex < (uint)map.ObjectLayers.Count
                && (uint)obj.ObjectIndex < (uint)map.ObjectLayers[obj.LayerIndex].Objects.Count
                && map.ObjectLayers[obj.LayerIndex].Objects[obj.ObjectIndex].Name == objectName)
                return child;
        return default;
    }

    /// <summary>
    /// Spawns <paramref name="map"/> into <paramref name="world"/>:
    /// <list type="bullet">
    /// <item>a root with <see cref="Transform2D"/> at <paramref name="position"/> and <see cref="TileMapRoot"/>;</item>
    /// <item>a child per tile layer with <see cref="Transform2D"/> at the layer offset and <see cref="TileLayerRef"/>;</item>
    /// <item>a child per object with <see cref="Transform2D"/> at its position and rotation, and <see cref="TiledObjectRef"/>.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// This makes structural changes; don't call it while iterating a query. Delete the map with
    /// <see cref="Entity.DeleteTree"/> on the root. Find children with <see cref="FindLayerEntity"/> and
    /// <see cref="FindObjectEntity"/>.
    /// </remarks>
    /// <returns>The root entity.</returns>
    public Entity Spawn(World world, TileMapHandle map, Vector2 position)
    {
        ArgumentNullException.ThrowIfNull(world);
        var data = Get(map);
        var root = world.CreateEntity(new Transform2D(position), new TileMapRoot { Map = map });

        for (var i = 0; i < data.TileLayers.Count; i++)
        {
            var child = world.CreateEntity(
                new Transform2D(data.TileLayers[i].Offset),
                new TileLayerRef { Map = map, LayerIndex = i });
            root.AddChild(child);
        }

        for (var l = 0; l < data.ObjectLayers.Count; l++)
        {
            var objects = data.ObjectLayers[l].Objects;
            for (var o = 0; o < objects.Count; o++)
            {
                var child = world.CreateEntity(
                    new Transform2D(objects[o].Position, objects[o].Rotation),
                    new TiledObjectRef { Map = map, LayerIndex = l, ObjectIndex = o });
                root.AddChild(child);
            }
        }
        return root;
    }
}
