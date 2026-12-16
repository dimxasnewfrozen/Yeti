using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Tiled;

/// <summary>A handle to a <see cref="TileMap"/> loaded by <see cref="TileMaps"/>. <c>default</c> is invalid.</summary>
public readonly record struct TileMapHandle
{
    internal TileMapHandle(int id) => Id = id;

    /// <summary>The handle's id: 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="TileMaps.Load"/>.</summary>
    public bool IsValid => Id > 0;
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
    /// <summary>The map.</summary>
    public TileMapHandle Map;

    /// <summary>Index into <see cref="TileMap.TileLayers"/>.</summary>
    public int LayerIndex;
}

/// <summary>On each object child of a spawned map. Look up the object with <see cref="TileMaps.GetObject"/>.</summary>
public struct TiledObjectRef : IComponent
{
    /// <summary>The map.</summary>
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
public sealed class TileMaps
{
    private readonly List<TileMap> _maps = [];
    private readonly Dictionary<string, TileMapHandle> _byPath = new(StringComparer.Ordinal);

    /// <summary>The number of loaded maps.</summary>
    public int Count => _maps.Count;

    /// <summary>
    /// Loads the map at <paramref name="path"/>, or returns the existing handle if that file is already loaded.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="NotSupportedException">The map is infinite or not orthogonal, or the extension is unknown.</exception>
    /// <exception cref="InvalidDataException">The file could not be parsed.</exception>
    public TileMapHandle Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var fullPath = Path.GetFullPath(path);
        if (_byPath.TryGetValue(fullPath, out var existing))
            return existing;

        var map = TiledLoader.Load(fullPath);
        _maps.Add(map);
        var handle = new TileMapHandle(_maps.Count);
        _byPath[fullPath] = handle;
        return handle;
    }

    /// <summary>The map behind <paramref name="handle"/>.</summary>
    /// <exception cref="ArgumentException">The handle is invalid or from another <see cref="TileMaps"/>.</exception>
    public TileMap Get(TileMapHandle handle) =>
        TryGet(handle, out var map)
            ? map
            : throw new ArgumentException($"Invalid tile map handle {handle.Id}.", nameof(handle));

    /// <summary>Gets the map behind <paramref name="handle"/>, if it is valid.</summary>
    public bool TryGet(TileMapHandle handle, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TileMap? map)
    {
        if (handle.Id > 0 && handle.Id <= _maps.Count)
        {
            map = _maps[handle.Id - 1];
            return true;
        }
        map = null;
        return false;
    }

    /// <summary>The object a <see cref="TiledObjectRef"/> points to.</summary>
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
