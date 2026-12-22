using System.Numerics;

namespace Yeti.Tiled;

/// <summary>One frame of a tile animation.</summary>
/// <param name="LocalId">The tile shown during this frame, in the same tileset.</param>
/// <param name="DurationMs">How long the frame is shown, in milliseconds.</param>
public readonly record struct TileFrame(int LocalId, int DurationMs);

/// <summary>A tileset used by a <see cref="TileMap"/>: an image cut into tiles, plus per-tile data.</summary>
/// <remarks>
/// For an image-collection tileset (one image per tile) <see cref="ImagePath"/> is empty and each tile's
/// image comes from <see cref="GetTileImagePath"/>.
/// </remarks>
public sealed class Tileset
{
    /// <summary>What a tileset says about one tile.</summary>
    internal sealed class TileData
    {
        public string Class = "";
        public TiledProperties Properties = TiledProperties.Empty;
        public TileFrame[] Animation = [];
        public string ImagePath = "";
        public Rect Rect;
        public bool HasOwnImage;
    }

    private readonly Dictionary<int, TileData> _tiles;

    internal Tileset(
        string name, string className, string imagePath, Vector2 imageSize, int tileWidth, int tileHeight,
        int columns, int spacing, int margin, int tileCount, Vector2 tileOffset, TiledProperties properties,
        Dictionary<int, TileData> tiles, int firstGid)
    {
        Name = name;
        Class = className;
        ImagePath = imagePath;
        ImageSize = imageSize;
        TileWidth = tileWidth;
        TileHeight = tileHeight;
        Columns = columns;
        Spacing = spacing;
        Margin = margin;
        TileCount = tileCount;
        TileOffset = tileOffset;
        Properties = properties;
        _tiles = tiles;
        FirstGid = firstGid;
    }

    /// <summary>The first global tile id of this tileset in its map. Engine-internal.</summary>
    internal int FirstGid { get; }

    /// <summary>The tileset's name.</summary>
    public string Name { get; }

    /// <summary>The tileset's class, or empty.</summary>
    public string Class { get; }

    /// <summary>Absolute path to the tileset image, or empty for an image-collection tileset.</summary>
    public string ImagePath { get; }

    /// <summary>The image size in pixels (zero if unknown or an image collection).</summary>
    public Vector2 ImageSize { get; }

    /// <summary>Tile width in pixels.</summary>
    public int TileWidth { get; }

    /// <summary>Tile height in pixels.</summary>
    public int TileHeight { get; }

    /// <summary>The number of tile columns in the image.</summary>
    public int Columns { get; }

    /// <summary>Pixels between neighbouring tiles in the image.</summary>
    public int Spacing { get; }

    /// <summary>Pixels around the tiles at the image border.</summary>
    public int Margin { get; }

    /// <summary>The number of tiles.</summary>
    public int TileCount { get; }

    /// <summary>Drawing offset applied to every tile of this tileset, in pixels.</summary>
    public Vector2 TileOffset { get; }

    /// <summary>The tileset's own custom properties.</summary>
    public TiledProperties Properties { get; }

    /// <summary>Whether tile <paramref name="localId"/> is in this tileset.</summary>
    public bool ContainsTile(int localId) =>
        HasImage ? localId >= 0 && localId < TileCount : _tiles.ContainsKey(localId);

    private bool HasImage => ImagePath.Length > 0;

    /// <summary>
    /// The pixel rectangle of tile <paramref name="localId"/> in its image: in <see cref="ImagePath"/>, or for an
    /// image collection in <see cref="GetTileImagePath"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The tile is not in this tileset.</exception>
    public Rect SourceRect(int localId)
    {
        if (!ContainsTile(localId))
            throw new ArgumentOutOfRangeException(nameof(localId), localId, $"Tileset '{Name}' has no tile {localId}.");
        if (_tiles.TryGetValue(localId, out var tile) && tile.HasOwnImage)
            return tile.Rect;
        var columns = Math.Max(1, Columns);
        return new Rect(
            Margin + localId % columns * (TileWidth + Spacing),
            Margin + localId / columns * (TileHeight + Spacing),
            TileWidth,
            TileHeight);
    }

    /// <summary>The absolute image path for tile <paramref name="localId"/>: its own image in an image collection, else <see cref="ImagePath"/>.</summary>
    public string GetTileImagePath(int localId) =>
        _tiles.TryGetValue(localId, out var tile) && tile.HasOwnImage ? tile.ImagePath : ImagePath;

    /// <summary>The class of tile <paramref name="localId"/>, or empty.</summary>
    public string GetTileClass(int localId) => _tiles.TryGetValue(localId, out var tile) ? tile.Class : "";

    /// <summary>The custom properties of tile <paramref name="localId"/>, or <see cref="TiledProperties.Empty"/>.</summary>
    public TiledProperties GetTileProperties(int localId) =>
        _tiles.TryGetValue(localId, out var tile) ? tile.Properties : TiledProperties.Empty;

    /// <summary>The animation frames of tile <paramref name="localId"/>; empty if it isn't animated.</summary>
    public ReadOnlySpan<TileFrame> GetAnimation(int localId) =>
        _tiles.TryGetValue(localId, out var tile) ? tile.Animation : ReadOnlySpan<TileFrame>.Empty;

    /// <inheritdoc />
    public override string ToString() => $"Tileset({Name}, {TileCount} tiles of {TileWidth}x{TileHeight})";
}
