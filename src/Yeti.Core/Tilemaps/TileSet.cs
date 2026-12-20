using System.Numerics;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Tilemaps;

/// <summary>How a tileset tile takes part in tile collision (see <see cref="TileSet.IsSolid"/>).</summary>
public enum TileSolidity
{
    /// <summary>Follows <see cref="TileSet.SolidByDefault"/>.</summary>
    Default,

    /// <summary>Always solid on a collision layer.</summary>
    Solid,

    /// <summary>Never solid (decoration, ladders, one-way logic the game handles itself).</summary>
    Passable,
}

/// <summary>One frame of a tile animation.</summary>
public struct TileAnimationFrame
{
    /// <summary>The tile shown during this frame, in the same tileset.</summary>
    public int Tile;

    /// <summary>How long the frame is shown, in milliseconds.</summary>
    public int DurationMs;

    /// <summary>A frame showing <paramref name="tile"/> for <paramref name="durationMs"/> milliseconds.</summary>
    public TileAnimationFrame(int tile, int durationMs)
    {
        Tile = tile;
        DurationMs = durationMs;
    }
}

/// <summary>Per-tile data of a <see cref="TileSet"/>. Only tiles that differ from the defaults need an entry.</summary>
public struct TileSetTile
{
    /// <summary>The tile index (0-based, row by row through the image).</summary>
    public int Id;

    /// <summary>A free-form class for game code ("water", "spikes", "ladder"); empty by default.</summary>
    public string Class;

    /// <summary>Whether the tile is solid on collision layers.</summary>
    public TileSolidity Solidity;

    /// <summary>Animation frames; empty if the tile isn't animated.</summary>
    public TileAnimationFrame[] Animation;

    /// <summary>An entry for tile 0 with no class, default solidity and no animation.</summary>
    public TileSetTile()
    {
        Class = "";
        Animation = [];
    }

    /// <summary>An entry for tile <paramref name="id"/>.</summary>
    public TileSetTile(int id) : this() => Id = id;
}

/// <summary>
/// A tileset for <see cref="TileMap2D"/>: an image cut into a grid of tiles, plus per-tile data (class, collision,
/// animation). A typed data asset (<c>.tileset.data.json</c> by convention), shared by handle
/// (<see cref="DataAsset{T}"/>), edited in the editor's inspector, and headless: servers load it for collision, and
/// only the client loads <see cref="Image"/>.
/// </summary>
/// <remarks>
/// <code>
/// {
///   "type": "yeti.tileset",
///   "version": 1,
///   "data": {
///     "Image": "tiles.png",
///     "TileWidth": 16,
///     "TileHeight": 16,
///     ...
///   }
/// }
/// </code>
/// Tile <c>i</c> is at column <c>i % columns</c>, row <c>i / columns</c> of the image, after <see cref="Margin"/> and
/// with <see cref="Spacing"/> between tiles, as in Tiled. After changing <see cref="Tiles"/> in place call
/// <see cref="MarkChanged"/> so tile colliders rebuild.
/// </remarks>
[DataAsset, SceneName("yeti.tileset")]
public sealed class TileSet : IChangeTracked
{
    /// <summary>The tileset image, relative to <see cref="AssetServer.Root"/>. Loaded by the client only.</summary>
    [AssetPath] public string Image = "";

    /// <summary>Tile width in the image, in pixels. Default 16.</summary>
    public int TileWidth = 16;

    /// <summary>Tile height in the image, in pixels. Default 16.</summary>
    public int TileHeight = 16;

    /// <summary>Pixels around the tiles at the image border. Default 0.</summary>
    public int Margin;

    /// <summary>Pixels between neighbouring tiles. Default 0.</summary>
    public int Spacing;

    /// <summary>The number of tile columns; 0 (the default) means as many as fit the image's width.</summary>
    public int Columns;

    /// <summary>The number of tiles; 0 (the default) means as many as fit the image.</summary>
    public int TileCount;

    /// <summary>A drawing offset applied to every tile, in pixels. Default zero.</summary>
    public Vector2 TileOffset;

    /// <summary>
    /// Whether tiles with <see cref="TileSolidity.Default"/> are solid on collision layers. Default true: every painted
    /// tile on a collision layer collides unless marked <see cref="TileSolidity.Passable"/> (as Tiled's
    /// <c>BuildCollisionRects</c> treats the <c>solid</c> property).
    /// </summary>
    public bool SolidByDefault = true;

    /// <summary>Per-tile data, in any order; tiles without an entry use the defaults.</summary>
    public TileSetTile[] Tiles = [];

    private TileSetTile[]? _indexed;
    private Dictionary<int, int>? _index;

    /// <summary>Increases with <see cref="MarkChanged"/>; tile colliders rebuild when it changes.</summary>
    public int Revision { get; private set; }

    /// <summary>Records an in-place change of the data (tile solidity, size), so tile colliders rebuild. The editor's Inspector calls it after each edit.</summary>
    public void MarkChanged()
    {
        Revision++;
        _indexed = null;
    }

    /// <summary>The entry for tile <paramref name="id"/>, if <see cref="Tiles"/> has one.</summary>
    public bool TryGetTile(int id, out TileSetTile tile)
    {
        if (!ReferenceEquals(_indexed, Tiles) || _index == null)
        {
            _index = new Dictionary<int, int>(Tiles.Length);
            for (var i = 0; i < Tiles.Length; i++) _index[Tiles[i].Id] = i;
            _indexed = Tiles;
        }
        if (_index.TryGetValue(id, out var at))
        {
            tile = Tiles[at];
            return true;
        }
        tile = default;
        return false;
    }

    /// <summary>Whether tile <paramref name="id"/> is solid on collision layers (its <see cref="TileSetTile.Solidity"/>, else <see cref="SolidByDefault"/>).</summary>
    public bool IsSolid(int id) =>
        TryGetTile(id, out var t) && t.Solidity != TileSolidity.Default ? t.Solidity == TileSolidity.Solid : SolidByDefault;

    /// <summary>The class of tile <paramref name="id"/>, or empty.</summary>
    public string GetClass(int id) => TryGetTile(id, out var t) ? t.Class ?? "" : "";

    /// <summary>The animation of tile <paramref name="id"/>; empty if it isn't animated.</summary>
    public ReadOnlySpan<TileAnimationFrame> GetAnimation(int id) =>
        TryGetTile(id, out var t) && t.Animation != null ? t.Animation : ReadOnlySpan<TileAnimationFrame>.Empty;

    /// <summary>The number of columns, using the image width when <see cref="Columns"/> is 0.</summary>
    /// <param name="imageWidth">The image's width in pixels, if known (0 if not).</param>
    public int ColumnsFor(int imageWidth)
    {
        if (Columns > 0) return Columns;
        if (imageWidth <= 0 || TileWidth <= 0) return 1;
        return Math.Max(1, (imageWidth - 2 * Margin + Spacing) / (TileWidth + Spacing));
    }

    /// <summary>The number of tiles, using the image size when <see cref="TileCount"/> is 0.</summary>
    public int CountFor(int imageWidth, int imageHeight)
    {
        if (TileCount > 0) return TileCount;
        if (imageHeight <= 0 || TileHeight <= 0) return 0;
        var rows = Math.Max(0, (imageHeight - 2 * Margin + Spacing) / (TileHeight + Spacing));
        return rows * ColumnsFor(imageWidth);
    }

    /// <summary>The pixel rectangle of tile <paramref name="id"/> in <see cref="Image"/>.</summary>
    /// <param name="id">The tile index.</param>
    /// <param name="imageWidth">The image's width in pixels, used when <see cref="Columns"/> is 0.</param>
    public Rect SourceRect(int id, int imageWidth = 0)
    {
        var columns = ColumnsFor(imageWidth);
        return new Rect(
            Margin + id % columns * (TileWidth + Spacing),
            Margin + id / columns * (TileHeight + Spacing),
            TileWidth,
            TileHeight);
    }

    /// <inheritdoc />
    public override string ToString() => $"TileSet({Image}, {TileWidth}x{TileHeight})";
}
