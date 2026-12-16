using System.Drawing;
using System.Numerics;

namespace Yeti.Tiled;

/// <summary>
/// A loaded Tiled map: tile layers, object layers and tilesets. Immutable after loading, and headless, so
/// servers can use it for collision and spawn points. Coordinates are pixels with +Y down, like <c>Transform2D</c>.
/// </summary>
/// <remarks>Load maps through the <see cref="TileMaps"/> resource. Only finite orthogonal maps are supported.</remarks>
public sealed class TileMap
{
    internal TileMap(string path, string className, int width, int height, int tileWidth, int tileHeight,
        TiledProperties properties, TileLayer[] tileLayers, ObjectLayer[] objectLayers, Tileset[] tilesets)
    {
        Path = path;
        Class = className;
        Width = width;
        Height = height;
        TileWidth = tileWidth;
        TileHeight = tileHeight;
        Properties = properties;
        TileLayers = tileLayers;
        ObjectLayers = objectLayers;
        Tilesets = tilesets;
    }

    /// <summary>The absolute path the map was loaded from.</summary>
    public string Path { get; }

    /// <summary>The map's class, or empty.</summary>
    public string Class { get; }

    /// <summary>Width in tiles.</summary>
    public int Width { get; }

    /// <summary>Height in tiles.</summary>
    public int Height { get; }

    /// <summary>Width of a grid cell in pixels.</summary>
    public int TileWidth { get; }

    /// <summary>Height of a grid cell in pixels.</summary>
    public int TileHeight { get; }

    /// <summary>The map size in pixels.</summary>
    public Vector2 PixelSize => new(Width * TileWidth, Height * TileHeight);

    /// <summary>The map's custom properties.</summary>
    public TiledProperties Properties { get; }

    /// <summary>Tile layers in draw order (bottom first). Group layers are flattened.</summary>
    public IReadOnlyList<TileLayer> TileLayers { get; }

    /// <summary>Object layers in draw order. Group layers are flattened.</summary>
    public IReadOnlyList<ObjectLayer> ObjectLayers { get; }

    /// <summary>The tilesets that <see cref="TileRef.TilesetIndex"/> indexes.</summary>
    public IReadOnlyList<Tileset> Tilesets { get; }

    /// <summary>Gets the cell (<paramref name="x"/>, <paramref name="y"/>) of tile layer <paramref name="layerIndex"/>.</summary>
    /// <returns>True if the cell is inside the layer and not empty.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No tile layer has that index.</exception>
    public bool TryGetTile(int layerIndex, int x, int y, out TileRef tile)
    {
        tile = TileLayerAt(layerIndex).GetTile(x, y);
        return !tile.IsEmpty;
    }

    /// <summary>The index of the first tile layer named <paramref name="name"/>, or -1.</summary>
    public int FindTileLayer(string name)
    {
        for (var i = 0; i < TileLayers.Count; i++)
            if (TileLayers[i].Name == name) return i;
        return -1;
    }

    /// <summary>The index of the first object layer named <paramref name="name"/>, or -1.</summary>
    public int FindObjectLayer(string name)
    {
        for (var i = 0; i < ObjectLayers.Count; i++)
            if (ObjectLayers[i].Name == name) return i;
        return -1;
    }

    /// <summary>The custom properties of the tileset tile <paramref name="tile"/> refers to, or <see cref="TiledProperties.Empty"/>.</summary>
    public TiledProperties GetTileProperties(TileRef tile) =>
        tile.IsEmpty ? TiledProperties.Empty : Tilesets[tile.TilesetIndex].GetTileProperties(tile.LocalId);

    /// <summary>
    /// Builds collision rectangles for tile layer <paramref name="layerIndex"/>, merging neighbouring solid cells
    /// into as few rectangles as practical (greedy: extend each run along the row, then down the rows).
    /// </summary>
    /// <param name="layerIndex">Index into <see cref="TileLayers"/>.</param>
    /// <param name="isSolid">
    /// Decides which cells are solid. By default every non-empty tile is solid, unless its tileset tile has a
    /// bool property <c>"solid"</c> set to false.
    /// </param>
    /// <returns>Rectangles in map pixels (+Y down), relative to the map origin; the layer offset is included.
    /// Physics-agnostic: turn them into colliders in your game.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No tile layer has that index.</exception>
    public IReadOnlyList<RectangleF> BuildCollisionRects(int layerIndex, Func<TileRef, bool>? isSolid = null)
    {
        var layer = TileLayerAt(layerIndex);
        int w = layer.Width, h = layer.Height;
        var tiles = layer.Tiles;
        isSolid ??= IsSolidByDefault;

        // Solid and not yet covered by a rectangle.
        var open = new bool[w * h];
        for (var i = 0; i < open.Length; i++)
            open[i] = !tiles[i].IsEmpty && isSolid(tiles[i]);

        var rects = new List<RectangleF>();
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (!open[y * w + x]) continue;

                var runEnd = x + 1;
                while (runEnd < w && open[y * w + runEnd]) runEnd++;

                var bottom = y + 1;
                while (bottom < h && RowOpen(open, w, bottom, x, runEnd)) bottom++;

                for (var yy = y; yy < bottom; yy++)
                    Array.Fill(open, false, yy * w + x, runEnd - x);

                rects.Add(new RectangleF(
                    layer.Offset.X + x * TileWidth,
                    layer.Offset.Y + y * TileHeight,
                    (runEnd - x) * TileWidth,
                    (bottom - y) * TileHeight));
                x = runEnd - 1;
            }
        }
        return rects;
    }

    private static bool RowOpen(bool[] open, int w, int y, int x0, int x1)
    {
        for (var x = x0; x < x1; x++)
            if (!open[y * w + x]) return false;
        return true;
    }

    private bool IsSolidByDefault(TileRef tile) => GetTileProperties(tile).GetBool("solid", true);

    private TileLayer TileLayerAt(int layerIndex) =>
        (uint)layerIndex < (uint)TileLayers.Count
            ? TileLayers[layerIndex]
            : throw new ArgumentOutOfRangeException(nameof(layerIndex), layerIndex, $"The map has {TileLayers.Count} tile layers.");

    /// <inheritdoc />
    public override string ToString() => $"TileMap({System.IO.Path.GetFileName(Path)}, {Width}x{Height} tiles)";
}
