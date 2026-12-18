using System.Numerics;
using System.Text.Json;
using Yeti.Assets;
using Yeti.Testing;
using Yeti.Tilemaps;

namespace Yeti.Tests.Tilemaps;

/// <summary><see cref="TileGrid.MaxCells"/> is process-wide: tests that change it run alone.</summary>
[CollectionDefinition(nameof(MaxCellsCollection), DisableParallelization = true)]
public sealed class MaxCellsCollection;

/// <summary>Tile grids, their scene format and collision rectangles (D-046, D-047 review notes).</summary>
[Collection(nameof(MaxCellsCollection))]
public class TileGridTests
{
    private static readonly TileCell T1 = new(1);

    [Fact]
    public void Growth_adds_slack_on_the_growing_side_and_keeps_cells_in_place()
    {
        var grid = new TileGrid();
        Assert.True(grid.Set(0, 0, T1));
        Assert.Equal((1, 1), (grid.Width, grid.Height)); // the first cell: exactly what is needed

        grid.Set(1, 0, new TileCell(2));
        Assert.Equal(1 + 1 + TileGrid.GrowthChunk, grid.Width); // past the right edge: at least GrowthChunk of slack
        Assert.Equal(1, grid.Height);
        Assert.Equal(new TileCoord(0, 0), grid.Origin);

        var width = grid.Width;
        for (var x = 2; x < width; x++) grid.Set(x, 0, T1); // inside the slack: no growth
        Assert.Equal(width, grid.Width);

        grid.Set(-1, -1, T1); // negative coordinates grow left and up
        Assert.True(grid.Origin.X <= -1 - TileGrid.GrowthChunk + 1 && grid.Origin.Y <= -1);
        Assert.Equal(T1, grid.Get(0, 0));
        Assert.Equal(new TileCell(2), grid.Get(1, 0));
        Assert.Equal(T1, grid.Get(-1, -1));
        Assert.Equal(TileCell.Empty, grid.Get(-100, 50));
        Assert.False(grid.Set(-100, 50, TileCell.Empty)); // clearing outside the bounds doesn't grow
    }

    [Fact]
    public void Painting_a_long_line_grows_amortized()
    {
        var grid = new TileGrid();
        var resizes = 0;
        var width = 0;
        for (var x = 0; x < 2000; x++)
        {
            grid.Set(x, 0, T1);
            if (grid.Width != width) { resizes++; width = grid.Width; }
        }
        Assert.InRange(resizes, 1, 20); // geometric, not one copy per cell
    }

    [Fact]
    public void Version_bumps_on_every_change_only()
    {
        var grid = new TileGrid(4, 4);
        var v = grid.Version;
        Assert.False(grid.Set(0, 0, TileCell.Empty));
        Assert.Equal(v, grid.Version);
        grid.Set(0, 0, T1);
        Assert.True(grid.Version > v);
        v = grid.Version;
        Assert.Equal(3, grid.Fill(new TileCoord(1, 1), new TileCoord(0, 0), T1)); // (0, 0) was already set
        Assert.True(grid.Version > v);
    }

    [Fact]
    public void Trim_resize_clone_and_bounds()
    {
        var grid = new TileGrid();
        grid.Set(-3, 2, T1);
        grid.Set(5, 7, T1);
        Assert.True(grid.TryGetUsedBounds(out var min, out var max));
        Assert.Equal((new TileCoord(-3, 2), new TileCoord(5, 7)), (min, max));
        Assert.True(grid.Trim());
        Assert.Equal((new TileCoord(-3, 2), 9, 6), (grid.Origin, grid.Width, grid.Height));
        Assert.False(grid.Trim());

        var copy = grid.Clone();
        Assert.True(copy.ContentEquals(grid));
        copy.Set(0, 3, T1);
        Assert.False(copy.ContentEquals(grid));

        grid.Clear();
        Assert.False(grid.TryGetUsedBounds(out _, out _));
        Assert.True(grid.Trim());
        Assert.Equal(0, grid.Width);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileGrid(-1, 2));
    }

    [Fact]
    public void Growth_past_MaxCells_throws_and_changes_nothing()
    {
        var saved = TileGrid.MaxCells;
        try
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => TileGrid.MaxCells = 0);
            TileGrid.MaxCells = 100;
            var grid = new TileGrid();
            grid.Set(0, 0, T1);
            grid.Set(9, 0, T1);
            Assert.True(grid.Width * grid.Height <= 100);
            var before = (grid.Origin, grid.Width, grid.Height, grid.Version);
            var e = Assert.Throws<InvalidOperationException>(() => grid.Set(0, 50, T1));
            Assert.Contains("MaxCells", e.Message);
            Assert.Equal(before, (grid.Origin, grid.Width, grid.Height, grid.Version));
            Assert.Throws<InvalidOperationException>(() => grid.Fill(new TileCoord(0, 0), new TileCoord(20, 20), T1));
            Assert.Throws<ArgumentOutOfRangeException>(() => grid.Resize(default, 11, 10));
            // Far-apart cells can't make the size overflow either.
            Assert.Throws<InvalidOperationException>(() => grid.Set(int.MaxValue, int.MaxValue, T1));

            var tooBig = """{ "size": [11, 10], "rows": [] }""";
            Assert.Throws<FormatException>(() => new TileGridConverter().Read(JsonDocument.Parse(tooBig).RootElement));
        }
        finally
        {
            TileGrid.MaxCells = saved;
        }
    }

    // ---------------------------------------------------------------- scene format

    private static TileGrid RoundTrip(TileGrid grid, out string json)
    {
        var converter = new TileGridConverter();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) converter.Write(writer, grid);
        json = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        return converter.Read(JsonDocument.Parse(json).RootElement)!;
    }

    [Fact]
    public void The_converter_round_trips_flips_runs_negative_origins_and_empty_rows()
    {
        var grid = new TileGrid();
        grid.Set(-2, -1, new TileCell(5, flipH: true, flipD: true));
        grid.Fill(new TileCoord(0, 1), new TileCoord(3, 1), new TileCell(TileCell.MaxTile, flipV: true));
        grid.Set(1, 3, new TileCell(0));
        var back = RoundTrip(grid, out var json);
        Assert.True(back.ContentEquals(grid));
        Assert.Contains("\"origin\":[", json);
        Assert.Contains("5hd", json);
        Assert.Contains($"{TileCell.MaxTile}v*4", json);
        Assert.Contains("\"\"", json); // an empty row

        var empty = RoundTrip(new TileGrid(), out json);
        Assert.Equal(0, empty.Width);
        Assert.DoesNotContain("origin", json);
        Assert.Equal(0, new TileGridConverter().Read(JsonDocument.Parse("null").RootElement)!.Width);
        Assert.Null(new TileGridConverter().Copy(null));
    }

    [Theory]
    [InlineData("""[1, 2]""")]
    [InlineData("""{ "size": [2], "rows": [] }""")]
    [InlineData("""{ "size": [2, -1], "rows": [] }""")]
    [InlineData("""{ "size": [2, 1], "rows": ["1 1 1"] }""")]
    [InlineData("""{ "size": [2, 1], "rows": ["1", "2"] }""")]
    [InlineData("""{ "size": [2, 1], "rows": ["x"] }""")]
    [InlineData("""{ "size": [2, 1], "rows": ["1q"] }""")]
    [InlineData("""{ "size": [2, 1], "rows": ["1*0"] }""")]
    [InlineData("""{ "size": [2, 1], "rows": ["1*x"] }""")]
    [InlineData("""{ "size": [2, 1], "rows": ["99999999999"] }""")]
    [InlineData("""{ "size": [2, 1], "rows": [7] }""")]
    [InlineData("""{ "size": [2, 1], "rows": "1" }""")]
    [InlineData("""{ "origin": ["a", 0], "size": [2, 1] }""")]
    public void Malformed_grids_are_rejected_as_invalid_scene_data(string grid)
    {
        using var test = TestApp.Create();
        var scene = $$"""{ "version": 1, "entities": [ { "id": 1, "components": { "yeti.tilemap-2d": { "Layers": [ { "Name": "L", "Tiles": {{grid}} } ] } } } ] }""";
        var e = Assert.Throws<InvalidDataException>(() => test.LoadScene("bad.scene.json", scene));
        Assert.Contains("bad.scene.json", e.Message);
    }

    [Fact]
    public void A_tile_map_survives_a_scene_round_trip_and_each_spawn_gets_its_own_grid()
    {
        using var test = TestApp.Create();
        var map = new TileMap2D(default, "Ground") { CellSize = new Vector2(16, 16) };
        map.Layers[0].Collision = true;
        map.Layers[0].Tiles.Fill(new TileCoord(-1, 0), new TileCoord(2, 0), T1);
        test.World.CreateEntity(map);
        var scene = test.LoadScene("map.scene.json", test.SceneJson());
        var a = test.Spawn(scene);
        var b = test.Spawn(scene);
        Assert.True(a.Get<TileMap2D>().Layers[0].Tiles.ContentEquals(map.Layers[0].Tiles));
        a.Get<TileMap2D>().SetCell(0, 5, 5, T1);
        Assert.Equal(TileCell.Empty, b.Get<TileMap2D>().GetCell(0, 5, 5));
        Assert.True(b.Get<TileMap2D>().Layers[0].Collision);
    }

    // ---------------------------------------------------------------- collision

    [Fact]
    public void BuildRects_merges_solid_cells_per_collision_layer_with_offsets()
    {
        var map = new TileMap2D(default, "Solid", "Deco");
        map.Layers[0].Collision = true;
        map.Layers[0].Offset = new Vector2(100, 0);
        var g = map.Layers[0].Tiles;
        // ##.
        // ##.
        // .#P   (P: a passable tile)
        g.Fill(new TileCoord(-1, 0), new TileCoord(0, 1), T1);
        g.Set(0, 2, T1);
        g.Set(1, 2, new TileCell(9));
        map.Layers[1].Tiles.Fill(new TileCoord(0, 0), new TileCoord(5, 5), T1); // not a collision layer

        var tiles = new TileSet { Tiles = [new TileSetTile(9) { Solidity = TileSolidity.Passable }] };
        var rects = new List<Rect>();
        bool[]? scratch = null;
        var n = TileCollision.BuildRects(map, tiles, new Vector2(10, 10), rects, ref scratch);

        Assert.Equal(2, n);
        Assert.Contains(new Rect(90, 0, 20, 20), rects);
        Assert.Contains(new Rect(100, 20, 10, 10), rects);

        // Without a tileset every tile is solid; the scratch buffer is reused; output isn't cleared.
        var buffer = scratch;
        n = TileCollision.BuildRects(map, null, new Vector2(10, 10), rects, ref scratch);
        Assert.Equal(2, n); // the bottom row is now one 2-wide run
        Assert.Contains(new Rect(100, 20, 20, 10), rects);
        Assert.Same(buffer, scratch);
        Assert.Equal(4, rects.Count);

        tiles.SolidByDefault = false;
        Assert.Equal(0, TileCollision.BuildRects(map, tiles, new Vector2(10, 10), [], ref scratch));
    }

    [Fact]
    public void Merge_covers_every_cell_exactly_once()
    {
        var random = new Random(7);
        const int w = 23, h = 17;
        var mask = new bool[w * h];
        for (var i = 0; i < mask.Length; i++) mask[i] = random.Next(3) > 0;
        var expected = mask.Count(m => m);
        var copy = (bool[])mask.Clone();
        var rects = new List<Rect>();
        TileCollision.Merge(copy, w, h, Vector2.Zero, Vector2.One, rects);

        Assert.All(copy, Assert.False); // cleared as it goes
        var covered = new int[w * h];
        foreach (var r in rects)
            for (var y = (int)r.Y; y < r.Y + r.Height; y++)
                for (var x = (int)r.X; x < r.X + r.Width; x++)
                    covered[y * w + x]++;
        for (var i = 0; i < mask.Length; i++) Assert.Equal(mask[i] ? 1 : 0, covered[i]);
        Assert.True(rects.Count < expected);
    }
}
