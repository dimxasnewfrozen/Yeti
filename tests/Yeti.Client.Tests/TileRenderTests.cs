using System.Numerics;
using Raylib_cs;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Tiled;
using Yeti.Tilemaps;

namespace Yeti.Client.Tests;

/// <summary>
/// Tile drawing placement (D-046): a <see cref="TileMap2D"/> imported from Tiled draws every tile exactly where the Tiled
/// layer (<c>TileLayerKind</c>) draws it, with the same source rectangle, flips and rotation.
/// </summary>
public sealed class TileRenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yeti-tests", Guid.NewGuid().ToString("N"));
    private readonly AssetServer _assets;

    public TileRenderTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "tiled-fixtures")))
            File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        _assets = new AssetServer(new AssetConfig { Root = _dir, HotReload = false });
    }

    public void Dispose()
    {
        _assets.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private const int ImageWidth = 54; // tiles.png in the fixtures

    [Theory]
    [InlineData("map.tmj", 1f)]
    [InlineData("map.tmx", 2f)]
    [InlineData("multi.tmj", 1f)]
    [InlineData("multi.tmj", 3f)]
    public void Imported_maps_draw_every_tile_where_the_Tiled_layer_does(string file, float scale)
    {
        var maps = new TileMaps(_assets);
        var map = maps.Get(maps.Load(file));
        var data = new DataAssets(_assets);
        var position = new Vector2(100, 50);
        var result = TiledImport.Import(new World(), map, data, _assets, position);
        var s = new Vector2(scale);

        // Tiled side: each layer entity sits at the layer offset under the root (TileMaps.Spawn), so its world position is
        // root + offset * scale; cells are the map's tile size.
        var expected = new List<(int Layer, int X, int Y, TilePlacement P)>();
        for (var l = 0; l < map.TileLayers.Count; l++)
        {
            var layer = map.TileLayers[l];
            var layerPosition = position + layer.Offset * s;
            for (var y = 0; y < layer.Height; y++)
                for (var x = 0; x < layer.Width; x++)
                {
                    var t = layer.GetTile(x, y);
                    if (t.IsEmpty || map.Tilesets[t.TilesetIndex].ImagePath.Length == 0) continue; // image collections aren't imported
                    var tileset = map.Tilesets[t.TilesetIndex];
                    var r = tileset.SourceRect(t.LocalId);
                    expected.Add((l, x, y, TileLayerKind.Place(new Rectangle(r.X, r.Y, r.Width, r.Height), t.FlipH, t.FlipV, t.FlipD,
                        tileset.TileOffset, layerPosition, s, x, y, new Vector2(map.TileWidth, map.TileHeight))));
                }
        }

        // TileMap2D side: the root (one tileset) or one child per tileset, all at the root's position.
        var actual = new List<(int Layer, int X, int Y, TilePlacement P)>();
        var holders = result.Root.Has<TileMap2D>() ? [result.Root] : result.Root.Children.ToArray();
        foreach (var holder in holders)
        {
            ref readonly var tm = ref holder.Get<TileMap2D>();
            var set = data.Get(tm.TileSet);
            Assert.True(tm.TryGetCellSize(set, out var cell));
            var columns = set.ColumnsFor(ImageWidth);
            foreach (var (layer, l) in tm.Layers.Select((layer, l) => (layer, l)))
            {
                var source = map.FindTileLayer(layer.Name);
                var grid = layer.Tiles;
                var origin = TileMap2DKind.LayerOrigin(position, s, layer.Offset, grid.Origin, cell);
                for (var y = 0; y < grid.Height; y++)
                    for (var x = 0; x < grid.Width; x++)
                    {
                        var c = grid.Cells[y * grid.Width + x];
                        if (c.IsEmpty) continue;
                        actual.Add((source, x + grid.Origin.X, y + grid.Origin.Y, TileLayerKind.Place(TileMap2DKind.SourceRect(set, c.Tile, columns),
                            c.FlipH, c.FlipV, c.FlipD, set.TileOffset, origin, s, x, y, cell)));
                    }
            }
        }

        Assert.NotEmpty(expected);
        Assert.Equal(expected.OrderBy(e => (e.Layer, e.Y, e.X)), actual.OrderBy(e => (e.Layer, e.Y, e.X)));
    }

    [Fact]
    public void Layer_origin_includes_offset_grid_origin_and_scale()
    {
        Assert.Equal(new Vector2(10 + (4 - 2 * 16) * 2, 20 + (6 + 3 * 8) * 2),
            TileMap2DKind.LayerOrigin(new Vector2(10, 20), new Vector2(2), new Vector2(4, 6), new TileCoord(-2, 3), new Vector2(16, 8)));
    }

    [Fact]
    public void Source_rects_step_by_tile_size_spacing_and_margin()
    {
        var set = new TileSet { TileWidth = 16, TileHeight = 16, Margin = 2, Spacing = 1 };
        Assert.Equal(new Rectangle(2, 2, 16, 16), TileMap2DKind.SourceRect(set, 0, 3));
        Assert.Equal(new Rectangle(36, 2, 16, 16), TileMap2DKind.SourceRect(set, 2, 3));
        Assert.Equal(new Rectangle(19, 19, 16, 16), TileMap2DKind.SourceRect(set, 4, 3));
        var r = set.SourceRect(4, ImageWidth); // Core's own computation agrees
        Assert.Equal(new Rectangle(r.X, r.Y, r.Width, r.Height), TileMap2DKind.SourceRect(set, 4, set.ColumnsFor(ImageWidth)));
    }

    [Fact]
    public void Tiles_sit_on_the_bottom_left_of_their_cell_like_Tiled()
    {
        var cell = new Vector2(16, 16);
        // A plain 16 px tile at cell (2, 1): covers 32..48 x 16..32, centered.
        var p = TileLayerKind.Place(new Rectangle(0, 0, 16, 16), false, false, false, Vector2.Zero, Vector2.Zero, Vector2.One, 2, 1, cell);
        Assert.Equal(new TilePlacement(new Rectangle(0, 0, 16, 16), new Rectangle(40, 24, 16, 16), new Vector2(8, 8), 0), p);

        // An oversized 32 x 48 tile reaches up and right from the cell's bottom-left; the tile offset moves it.
        p = TileLayerKind.Place(new Rectangle(0, 0, 32, 48), false, false, false, new Vector2(1, -2), new Vector2(100, 0), Vector2.One, 0, 0, cell);
        Assert.Equal(new Rectangle(100 + 16 + 1, 16 - 24 - 2, 32, 48), p.Dest);

        // Flips: H and V mirror the source; D turns the image 90 degrees and swaps the footprint.
        Assert.Equal(-16f, TileLayerKind.Place(new Rectangle(0, 0, 16, 16), true, false, false, default, default, Vector2.One, 0, 0, cell).Source.Width);
        Assert.Equal(-16f, TileLayerKind.Place(new Rectangle(0, 0, 16, 16), false, true, false, default, default, Vector2.One, 0, 0, cell).Source.Height);
        var d = TileLayerKind.Place(new Rectangle(0, 0, 16, 32), false, false, true, default, default, Vector2.One, 0, 0, cell);
        Assert.Equal((90f, -32f), (d.Rotation, d.Source.Height));
        Assert.Equal(new Vector2(16, 8), new Vector2(d.Dest.X, d.Dest.Y)); // the center of its 32 x 16 footprint
        Assert.Equal(270f, TileLayerKind.Place(new Rectangle(0, 0, 16, 16), false, true, true, default, default, Vector2.One, 0, 0, cell).Rotation);
        var dhv = TileLayerKind.Place(new Rectangle(0, 0, 16, 16), true, true, true, default, default, Vector2.One, 0, 0, cell);
        Assert.Equal((90f, -16f, 16f), (dhv.Rotation, dhv.Source.Width, dhv.Source.Height));
    }
}
