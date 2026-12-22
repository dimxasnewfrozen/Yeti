using System.Numerics;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Tilemaps;

/// <summary>
/// One layer of a <see cref="TileMap2D"/>: a <see cref="TileGrid"/> of cells plus how it draws and collides.
/// </summary>
public struct TileMapLayer
{
    /// <summary>The layer's name, for game code and the editor's layer list.</summary>
    public string Name;

    /// <summary>Not drawn (and not painted on in the editor). Collision is unaffected.</summary>
    public bool Hidden;

    /// <summary>Editor only: the tile tools don't change this layer.</summary>
    public bool Locked;

    /// <summary>
    /// A collision layer: its solid tiles (see <see cref="TileSet.IsSolid"/>) become merged static boxes when
    /// Yeti.Physics2D is in the app. Off by default.
    /// </summary>
    public bool Collision;

    /// <summary>Opacity from 0 to 1. Default 1.</summary>
    [Range(0, 1)]
    public float Opacity;

    /// <summary>Offset from the map entity's origin, in pixels (+Y down). Applies to drawing and collision.</summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 Offset;

    /// <summary>
    /// Added to the map entity's draw order (<c>DrawOrder.Order</c> on the client), so a foreground layer can draw
    /// above sprites. Layers with the same value draw in list order. Default 0.
    /// </summary>
    public int ZIndex;

    /// <summary>The cells. A null grid counts as empty.</summary>
    public TileGrid Tiles;

    /// <summary>An empty, visible, fully opaque layer.</summary>
    public TileMapLayer()
    {
        Name = "";
        Opacity = 1f;
        Tiles = new TileGrid();
    }

    /// <summary>An empty, visible, fully opaque layer named <paramref name="name"/>.</summary>
    public TileMapLayer(string name) : this() => Name = name ?? "";
}

/// <summary>
/// A Yeti-native, editable tile map (Godot-style): a <see cref="TileSet"/> plus layers of cells, saved in scenes and
/// painted with the editor's tile tools. Headless plain data: the client draws it (culled and batched like Tiled
/// layers), Yeti.Physics2D builds collision for its <see cref="TileMapLayer.Collision"/> layers, and servers load it
/// like any component.
/// </summary>
/// <remarks>
/// <para>
/// <b>Coordinates.</b> Cell (x, y) covers <c>[x, x+1) × [y, y+1)</c> times the cell size, from the entity's origin plus
/// the layer's <see cref="TileMapLayer.Offset"/>, +Y down. The renderer applies the entity's position, rotation and
/// scale; Yeti.Physics2D's collision applies position and rotation but not scale; the editor's grid and painting apply
/// position and scale but not rotation. Tiles larger than a cell are bottom-aligned to it, as in Tiled.
/// </para>
/// <para>
/// <b>Objects.</b> A tile map holds tiles only. Place spawn points, pickups, enemies and triggers as ordinary entities
/// and prefab instances in the same scene (children of the map if they should move with it), not as an object layer.
/// Maps imported from Tiled keep their object layers only through <c>Yeti.Tiled</c>.
/// </para>
/// <para>
/// <b>Changes</b> go through the layers' <see cref="TileGrid"/>s (<see cref="SetCell"/>), which version themselves.
/// Replacing <see cref="Layers"/> or a grid also counts as a change.
/// </para>
/// </remarks>
[SceneName("yeti.tilemap-2d")]
public struct TileMap2D : IComponent
{
    /// <summary>The tileset every layer draws from.</summary>
    public DataAsset<TileSet> TileSet;

    /// <summary>The grid cell size in pixels; zero (the default) uses the tileset's tile size.</summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 CellSize;

    /// <summary>The layers, bottom first.</summary>
    public TileMapLayer[] Layers;

    /// <summary>A map with no tileset and no layers.</summary>
    public TileMap2D() => Layers = [];

    /// <summary>A map drawing from <paramref name="tileSet"/>, with one empty layer per name.</summary>
    public TileMap2D(DataAsset<TileSet> tileSet, params string[] layerNames)
    {
        TileSet = tileSet;
        Layers = new TileMapLayer[layerNames.Length];
        for (var i = 0; i < layerNames.Length; i++) Layers[i] = new TileMapLayer(layerNames[i]);
    }

    /// <summary>The cell size: <see cref="CellSize"/>, else <paramref name="tileSet"/>'s tile size; false if neither is set.</summary>
    public readonly bool TryGetCellSize(TileSet? tileSet, out Vector2 cellSize)
    {
        cellSize = CellSize;
        if (cellSize.X > 0 && cellSize.Y > 0) return true;
        if (tileSet != null && tileSet.TileWidth > 0 && tileSet.TileHeight > 0)
        {
            cellSize = new Vector2(tileSet.TileWidth, tileSet.TileHeight);
            return true;
        }
        return false;
    }

    /// <summary>The index of the first layer named <paramref name="name"/>, or -1.</summary>
    public readonly int FindLayer(string name)
    {
        var layers = Layers ?? [];
        for (var i = 0; i < layers.Length; i++)
            if (layers[i].Name == name) return i;
        return -1;
    }

    /// <summary>The cell (<paramref name="x"/>, <paramref name="y"/>) of layer <paramref name="layer"/>; empty outside it.</summary>
    /// <exception cref="IndexOutOfRangeException">No layer has that index.</exception>
    public readonly TileCell GetCell(int layer, int x, int y) => Layers[layer].Tiles?.Get(x, y) ?? default;

    /// <summary>Sets a cell of layer <paramref name="layer"/>, growing its grid as needed. Returns whether it changed.</summary>
    /// <exception cref="IndexOutOfRangeException">No layer has that index.</exception>
    public readonly bool SetCell(int layer, int x, int y, TileCell cell)
    {
        ref var l = ref Layers[layer];
        l.Tiles ??= new TileGrid();
        return l.Tiles.Set(x, y, cell);
    }

    /// <summary>The cell containing a point in the map's local space (pixels from the entity origin, without layer offsets).</summary>
    public static TileCoord LocalToCell(Vector2 local, Vector2 cellSize) =>
        new((int)MathF.Floor(local.X / cellSize.X), (int)MathF.Floor(local.Y / cellSize.Y));

    /// <summary>The top-left corner of a cell in the map's local space.</summary>
    public static Vector2 CellToLocal(TileCoord cell, Vector2 cellSize) => new(cell.X * cellSize.X, cell.Y * cellSize.Y);
}
