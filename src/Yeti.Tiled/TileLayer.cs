using System.Numerics;

namespace Yeti.Tiled;

/// <summary>A grid of tiles in a <see cref="TileMap"/>, the size of the map.</summary>
/// <remarks>
/// Layers inside Tiled groups are flattened into <see cref="TileMap.TileLayers"/>, in draw order, with the group's
/// offset, opacity and visibility folded in.
/// </remarks>
public sealed class TileLayer
{
    private readonly TileRef[] _tiles;

    internal TileLayer(string name, string className, bool visible, float opacity, Vector2 offset,
        TiledProperties properties, int width, int height, TileRef[] tiles)
    {
        Name = name;
        Class = className;
        Visible = visible;
        Opacity = opacity;
        Offset = offset;
        Properties = properties;
        Width = width;
        Height = height;
        _tiles = tiles;
    }

    /// <summary>The layer's name.</summary>
    public string Name { get; }

    /// <summary>The layer's class, or empty.</summary>
    public string Class { get; }

    /// <summary>Whether the layer is shown.</summary>
    public bool Visible { get; }

    /// <summary>Opacity from 0 to 1.</summary>
    public float Opacity { get; }

    /// <summary>Offset from the map origin in pixels (+Y down).</summary>
    public Vector2 Offset { get; }

    /// <summary>The layer's custom properties.</summary>
    public TiledProperties Properties { get; }

    /// <summary>Width in tiles.</summary>
    public int Width { get; }

    /// <summary>Height in tiles.</summary>
    public int Height { get; }

    /// <summary>All cells, row by row from the top-left: the cell (x, y) is at <c>y * Width + x</c>.</summary>
    public ReadOnlySpan<TileRef> Tiles => _tiles;

    /// <summary>The cell at (<paramref name="x"/>, <paramref name="y"/>), or <see cref="TileRef.Empty"/> outside the layer.</summary>
    public TileRef GetTile(int x, int y) =>
        (uint)x < (uint)Width && (uint)y < (uint)Height ? _tiles[y * Width + x] : default;

    /// <inheritdoc />
    public override string ToString() => $"TileLayer({Name}, {Width}x{Height})";
}
