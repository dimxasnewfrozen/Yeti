using System.Numerics;
using Yeti.Assets;
using Yeti.Tilemaps;
using Yeti.Transforms;

namespace Yeti.Tiled;

/// <summary>Options for <see cref="TiledImport.Import"/>.</summary>
public sealed class TiledImportOptions
{
    /// <summary>
    /// Decides which tile layers become collision layers (<see cref="TileMapLayer.Collision"/>). Null (the default)
    /// uses the layer's bool custom property <see cref="CollisionProperty"/>, then <see cref="CollisionLayers"/>.
    /// </summary>
    public Func<TileLayer, bool>? IsCollisionLayer { get; init; }

    /// <summary>The layer bool property that marks a collision layer. Default <c>collision</c>.</summary>
    public string CollisionProperty { get; init; } = "collision";

    /// <summary>Layer names that are collision layers even without the property. Default none.</summary>
    public IReadOnlyCollection<string> CollisionLayers { get; init; } = [];

    /// <summary>
    /// The tile bool property that sets a tile's <see cref="TileSetTile.Solidity"/> (true: solid, false: passable;
    /// missing: default). Default <c>solid</c>, the property <see cref="TileMap.BuildCollisionRects"/> reads.
    /// </summary>
    public string SolidProperty { get; init; } = "solid";

    /// <summary>
    /// Where each tileset's data asset is written, relative to <see cref="AssetServer.Root"/>; given the Tiled tileset.
    /// Null (the default) puts <c>&lt;tileset name&gt;.tileset.data.json</c> next to the tileset image.
    /// </summary>
    public Func<Tileset, string>? TileSetPath { get; init; }

    /// <summary>Whether to overwrite tileset data assets that already exist (default false: existing ones are reused as they are).</summary>
    public bool OverwriteTileSets { get; init; }
}

/// <summary>What <see cref="TiledImport.Import"/> made.</summary>
/// <param name="Root">The map entity (with a <see cref="TileMap2D"/>, or with one child per tileset if the map uses several).</param>
/// <param name="TileSets">The tileset data assets used, by Tiled tileset index (default where a tileset was skipped).</param>
/// <param name="Warnings">What couldn't be converted (image-collection tilesets, object layers), for the user.</param>
public sealed record TiledImportResult(Entity Root, IReadOnlyList<DataAsset<TileSet>> TileSets, IReadOnlyList<string> Warnings);

/// <summary>
/// Converts Tiled maps into Yeti-native <see cref="TileMap2D"/> entities and <see cref="TileSet"/> data assets, so they
/// can be painted in the editor and saved in scenes. The Tiled loader (<see cref="TileMaps"/>) keeps working on its own;
/// importing is a one-way conversion. Headless.
/// </summary>
/// <remarks>
/// <para>
/// Each Tiled tile layer becomes a <see cref="TileMapLayer"/> with its name, visibility, opacity and offset. Each atlas
/// tileset becomes a <c>.tileset.data.json</c> data asset with its image, tile size, margin, spacing, columns, tile
/// count and offset, plus per-tile class, solidity (<see cref="TiledImportOptions.SolidProperty"/>) and animations. A
/// map that uses several tilesets becomes one child map per tileset, in tileset order.
/// </para>
/// <para>
/// <b>Not converted:</b> object layers (place objects as entities and prefabs instead), image-collection tilesets,
/// custom properties other than the ones above, and group/parallax settings beyond what Tiled flattens into layers.
/// </para>
/// </remarks>
public static class TiledImport
{
    /// <summary>
    /// Imports <paramref name="map"/> into <paramref name="world"/> at <paramref name="position"/>, writing (or reusing)
    /// one tileset data asset per atlas tileset through <paramref name="dataAssets"/>. Makes structural changes; don't
    /// call it while iterating a query.
    /// </summary>
    /// <exception cref="IOException">A tileset data asset couldn't be written.</exception>
    public static TiledImportResult Import(World world, TileMap map, DataAssets dataAssets, AssetServer assets,
        Vector2 position = default, TiledImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(dataAssets);
        ArgumentNullException.ThrowIfNull(assets);
        options ??= new TiledImportOptions();
        var warnings = new List<string>();
        if (map.ObjectLayers.Count > 0)
            warnings.Add($"{map.ObjectLayers.Count} object layer(s) not imported: place objects as entities or prefabs.");

        var handles = new DataAsset<TileSet>[map.Tilesets.Count];
        for (var t = 0; t < map.Tilesets.Count; t++)
        {
            var tileset = map.Tilesets[t];
            if (tileset.ImagePath.Length == 0)
            {
                warnings.Add($"Tileset '{tileset.Name}' is an image collection, which TileMap2D doesn't support; its tiles are skipped.");
                continue;
            }
            if (!UsesTileset(map, t)) continue;
            var path = options.TileSetPath?.Invoke(tileset) ?? DefaultTileSetPath(tileset, assets.Root);
            var full = Path.GetFullPath(path, assets.Root);
            handles[t] = File.Exists(full) && !options.OverwriteTileSets
                ? dataAssets.LoadNow<TileSet>(path)
                : dataAssets.Create(path, ToTileSet(tileset, assets.Root, options));
        }

        var name = Path.GetFileNameWithoutExtension(map.Path);
        var root = world.CreateEntity(new Transform2D(position), new Name(name));
        var used = 0;
        for (var t = 0; t < handles.Length; t++) if (handles[t].IsValid) used++;
        for (var t = 0; t < handles.Length; t++)
        {
            if (!handles[t].IsValid) continue;
            var component = new TileMap2D
            {
                TileSet = handles[t],
                CellSize = new Vector2(map.TileWidth, map.TileHeight),
                Layers = ToLayers(map, t, keepEmpty: used == 1, options),
            };
            if (used == 1) root.Add(component);
            else
            {
                var child = world.CreateEntity(new Transform2D(Vector2.Zero), new Name(map.Tilesets[t].Name), component);
                root.AddChild(child);
            }
        }
        return new TiledImportResult(root, handles, warnings);
    }

    /// <summary>The default tileset data asset path: <c>&lt;name&gt;.tileset.data.json</c> next to the image, relative to <paramref name="root"/>.</summary>
    public static string DefaultTileSetPath(Tileset tileset, string root)
    {
        ArgumentNullException.ThrowIfNull(tileset);
        var dir = Path.GetDirectoryName(tileset.ImagePath) ?? "";
        var name = tileset.Name.Length > 0 ? tileset.Name : Path.GetFileNameWithoutExtension(tileset.ImagePath);
        return RelativeTo(root, Path.Combine(dir, name + ".tileset.data.json"));
    }

    /// <summary>Converts a Tiled atlas tileset into <see cref="TileSet"/> data (image path relative to <paramref name="root"/>).</summary>
    public static TileSet ToTileSet(Tileset tileset, string root, TiledImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tileset);
        options ??= new TiledImportOptions();
        var set = new TileSet
        {
            Image = RelativeTo(root, tileset.ImagePath),
            TileWidth = tileset.TileWidth,
            TileHeight = tileset.TileHeight,
            Margin = tileset.Margin,
            Spacing = tileset.Spacing,
            Columns = tileset.Columns,
            TileCount = tileset.TileCount,
            TileOffset = tileset.TileOffset,
            SolidByDefault = true,
        };
        var tiles = new List<TileSetTile>();
        for (var id = 0; id < tileset.TileCount; id++)
        {
            var cls = tileset.GetTileClass(id);
            var props = tileset.GetTileProperties(id);
            var solidity = props.Contains(options.SolidProperty)
                ? props.GetBool(options.SolidProperty, true) ? TileSolidity.Solid : TileSolidity.Passable
                : TileSolidity.Default;
            var animation = tileset.GetAnimation(id);
            if (cls.Length == 0 && solidity == TileSolidity.Default && animation.IsEmpty) continue;
            var frames = new TileAnimationFrame[animation.Length];
            for (var f = 0; f < frames.Length; f++) frames[f] = new TileAnimationFrame(animation[f].LocalId, animation[f].DurationMs);
            tiles.Add(new TileSetTile(id) { Class = cls, Solidity = solidity, Animation = frames });
        }
        set.Tiles = [.. tiles];
        return set;
    }

    private static TileMapLayer[] ToLayers(TileMap map, int tilesetIndex, bool keepEmpty, TiledImportOptions options)
    {
        var layers = new List<TileMapLayer>();
        foreach (var source in map.TileLayers)
        {
            var grid = new TileGrid(source.Width, source.Height);
            var any = false;
            var tiles = source.Tiles;
            for (var y = 0; y < source.Height; y++)
                for (var x = 0; x < source.Width; x++)
                {
                    var t = tiles[y * source.Width + x];
                    if (t.IsEmpty || t.TilesetIndex != tilesetIndex) continue;
                    grid.Set(x, y, new TileCell(t.LocalId, t.FlipH, t.FlipV, t.FlipD));
                    any = true;
                }
            if (!any && !keepEmpty) continue;
            layers.Add(new TileMapLayer(source.Name)
            {
                Hidden = !source.Visible,
                Opacity = source.Opacity,
                Offset = source.Offset,
                Collision = IsCollision(source, options),
                Tiles = grid,
            });
        }
        return [.. layers];
    }

    private static bool IsCollision(TileLayer layer, TiledImportOptions options)
    {
        if (options.IsCollisionLayer is { } decide) return decide(layer);
        if (layer.Properties.GetBool(options.CollisionProperty)) return true;
        foreach (var name in options.CollisionLayers)
            if (name == layer.Name) return true;
        return false;
    }

    private static bool UsesTileset(TileMap map, int index)
    {
        foreach (var layer in map.TileLayers)
            foreach (var t in layer.Tiles)
                if (!t.IsEmpty && t.TilesetIndex == index) return true;
        return false;
    }

    private static string RelativeTo(string root, string path)
    {
        var full = Path.GetFullPath(path, root);
        var rel = Path.GetRelativePath(root, full);
        return (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel) ? full : rel).Replace('\\', '/');
    }
}
