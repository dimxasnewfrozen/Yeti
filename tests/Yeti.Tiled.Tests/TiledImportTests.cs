using System.Numerics;
using Yeti.Assets;
using Yeti.Tilemaps;

namespace Yeti.Tiled.Tests;

/// <summary>
/// <see cref="TiledImport"/> (D-046): the imported <see cref="TileMap2D"/> and <see cref="TileSet"/> data assets match the
/// source map cell for cell. Each test imports into a temp copy of the fixtures, since importing writes tileset files.
/// </summary>
public sealed class TiledImportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yeti-tests", Guid.NewGuid().ToString("N"));
    private readonly AssetServer _assets;
    private readonly DataAssets _data;
    private readonly TileMaps _maps;
    private readonly World _world = new();

    public TiledImportTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "fixtures")))
            File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        _assets = new AssetServer(new AssetConfig { Root = _dir, HotReload = false });
        _data = new DataAssets(_assets);
        _maps = new TileMaps(_assets);
    }

    public void Dispose()
    {
        _assets.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private TileMap Load(string file) => _maps.Get(_maps.Load(file));

    /// <summary>Every cell of <paramref name="source"/> that belongs to tileset <paramref name="tileset"/> matches the imported grid, flips included.</summary>
    private static void AssertSameCells(TileLayer source, int tileset, TileGrid grid)
    {
        Assert.Equal((source.Width, source.Height), (grid.Width, grid.Height));
        Assert.Equal(new TileCoord(0, 0), grid.Origin);
        for (var y = 0; y < source.Height; y++)
            for (var x = 0; x < source.Width; x++)
            {
                var t = source.GetTile(x, y);
                var cell = grid.Get(x, y);
                if (t.IsEmpty || t.TilesetIndex != tileset)
                {
                    Assert.True(cell.IsEmpty, $"({x}, {y}) should be empty");
                    continue;
                }
                Assert.Equal((t.LocalId, t.FlipH, t.FlipV, t.FlipD), (cell.Tile, cell.FlipH, cell.FlipV, cell.FlipD));
            }
    }

    [Theory]
    [InlineData("map.tmj")]
    [InlineData("map.tmx")]
    public void A_single_tileset_map_imports_onto_the_root_with_every_layer(string file)
    {
        var map = Load(file);
        var result = TiledImport.Import(_world, map, _data, _assets, new Vector2(100, 50),
            new TiledImportOptions { CollisionLayers = ["solid"] });

        var root = result.Root;
        Assert.Equal(new Vector2(100, 50), root.Get<Transforms.Transform2D>().Position);
        Assert.Equal(Path.GetFileNameWithoutExtension(file), root.Get<Name>().Value);
        Assert.Equal(0, root.ChildCount);
        ref readonly var tm = ref root.Get<TileMap2D>();
        Assert.Equal(new Vector2(16, 16), tm.CellSize);
        Assert.Equal(["solid", "deco"], tm.Layers.Select(l => l.Name));
        Assert.Equal(result.TileSets[0], tm.TileSet);

        for (var i = 0; i < map.TileLayers.Count; i++)
        {
            var source = map.TileLayers[i];
            var layer = tm.Layers[i];
            AssertSameCells(source, 0, layer.Tiles);
            Assert.Equal(source.Offset, layer.Offset);   // group offsets folded in: (11, 22) for deco
            Assert.Equal(source.Opacity, layer.Opacity); // and opacity: 0.25
            Assert.Equal(!source.Visible, layer.Hidden);
        }
        Assert.Equal(new Vector2(11, 22), tm.Layers[1].Offset);
        Assert.Equal([true, false], tm.Layers.Select(l => l.Collision));

        // Only the object layer is lost, and said so.
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("object layer", warning);
    }

    [Fact]
    public void The_tileset_data_asset_matches_the_Tiled_tileset()
    {
        var map = Load("map.tmj");
        var result = TiledImport.Import(_world, map, _data, _assets);
        var source = map.Tilesets[0];
        var set = _data.Get(Assert.Single(result.TileSets));

        Assert.Equal("tiles.png", set.Image); // relative to the asset root
        Assert.Equal((source.TileWidth, source.TileHeight, source.Margin, source.Spacing, source.Columns, source.TileCount, source.TileOffset),
            (set.TileWidth, set.TileHeight, set.Margin, set.Spacing, set.Columns, set.TileCount, set.TileOffset));
        for (var id = 0; id < source.TileCount; id++)
        {
            Assert.Equal(source.SourceRect(id), set.SourceRect(id));
            Assert.Equal(source.GetTileClass(id), set.GetClass(id));
            Assert.Equal(source.GetAnimation(id).ToArray().Select(f => (f.LocalId, f.DurationMs)),
                set.GetAnimation(id).ToArray().Select(f => (f.Tile, f.DurationMs)));
        }
        Assert.True(set.IsSolid(0));
        Assert.False(set.IsSolid(1)); // solid=false in Tiled
        Assert.True(set.SolidByDefault);

        // It was written next to the image, and loads back the same.
        var path = TiledImport.DefaultTileSetPath(source, _assets.Root);
        Assert.Equal("tiles.tileset.data.json", path);
        Assert.True(File.Exists(Path.Combine(_dir, path)));
        using var other = new AssetServer(new AssetConfig { Root = _dir, HotReload = false });
        var reloaded = new DataAssets(other).Get(new DataAssets(other).LoadNow<TileSet>(path));
        Assert.Equal((set.Image, set.TileCount, set.Tiles.Length), (reloaded.Image, reloaded.TileCount, reloaded.Tiles.Length));
    }

    [Theory]
    [InlineData("map.tmj")]
    [InlineData("map.tmx")]
    public void Collision_layers_merge_into_the_same_boxes_as_the_Tiled_map(string file)
    {
        var map = Load(file);
        var result = TiledImport.Import(_world, map, _data, _assets, options: new TiledImportOptions { CollisionLayers = ["solid"] });
        ref readonly var tm = ref result.Root.Get<TileMap2D>();
        var set = _data.Get(tm.TileSet);
        Assert.True(tm.TryGetCellSize(set, out var cell));

        var rects = new List<Rect>();
        bool[]? scratch = null;
        TileCollision.BuildRects(tm, set, cell, rects, ref scratch);
        Assert.Equal(map.BuildCollisionRects(map.FindTileLayer("solid")).ToArray(), rects);
    }

    [Fact]
    public void Collision_layers_come_from_a_property_a_name_list_or_a_callback()
    {
        var map = Load("multi.tmj");
        bool[] Collides(TiledImportOptions options)
        {
            var root = TiledImport.Import(new World(), map, _data, _assets, options: options).Root;
            return root.Children.ToArray().SelectMany(c => c.Get<TileMap2D>().Layers).Select(l => l.Collision).ToArray();
        }
        // terrain child: ground, deco; props child: ground, deco (each tileset keeps only layers it has tiles in).
        Assert.Equal([true, false, true, false], Collides(new TiledImportOptions()));                              // "collision" property
        Assert.Equal([false, false, false, false], Collides(new TiledImportOptions { CollisionProperty = "none" }));
        Assert.Equal([true, true, true, true], Collides(new TiledImportOptions { CollisionLayers = ["deco"] }));
        Assert.Equal([false, true, false, true], Collides(new TiledImportOptions { IsCollisionLayer = l => l.Name == "deco" }));
    }

    [Fact]
    public void Multiple_tilesets_import_as_one_child_map_each_and_warn_about_what_is_skipped()
    {
        var map = Load("multi.tmj");
        Assert.Equal(3, map.Tilesets.Count);
        var result = TiledImport.Import(_world, map, _data, _assets);

        Assert.False(result.Root.Has<TileMap2D>());
        var children = result.Root.Children.ToArray();
        Assert.Equal(["terrain", "props"], children.Select(c => c.Get<Name>().Value));
        Assert.Equal(3, result.TileSets.Count);
        Assert.True(result.TileSets[0].IsValid && result.TileSets[1].IsValid);
        Assert.False(result.TileSets[2].IsValid); // the image collection

        for (var t = 0; t < 2; t++)
        {
            ref readonly var tm = ref children[t].Get<TileMap2D>();
            Assert.Equal(result.TileSets[t], tm.TileSet);
            Assert.Equal(["ground", "deco"], tm.Layers.Select(l => l.Name));
            for (var l = 0; l < 2; l++) AssertSameCells(map.TileLayers[l], t, tm.Layers[l].Tiles);
        }
        // Flips survive: props tile 1 flipped H, terrain tile 1 flipped V+D, props tile 2 flipped V.
        Assert.Equal(new TileCell(1, flipH: true), children[1].Get<TileMap2D>().GetCell(0, 0, 1));
        Assert.Equal(new TileCell(1, flipV: true, flipD: true), children[0].Get<TileMap2D>().GetCell(0, 1, 1));
        Assert.Equal(new TileCell(2, flipV: true), children[1].Get<TileMap2D>().GetCell(1, 2, 1));
        // The image-collection tile at (2, 1) is dropped from every map.
        Assert.All(children, c => Assert.True(c.Get<TileMap2D>().GetCell(0, 2, 1).IsEmpty));

        var deco = children[0].Get<TileMap2D>().Layers[1];
        Assert.Equal((new Vector2(4, -2), 0.5f, true), (deco.Offset, deco.Opacity, deco.Hidden));

        Assert.Equal(2, result.Warnings.Count);
        Assert.Contains(result.Warnings, w => w.Contains("object layer"));
        Assert.Contains(result.Warnings, w => w.Contains("pictures") && w.Contains("image collection"));

        var props = _data.Get(result.TileSets[1]);
        Assert.Equal(new Vector2(2, -3), props.TileOffset);
        Assert.Equal((0, 0), (props.Margin, props.Spacing));
        var terrain = _data.Get(result.TileSets[0]);
        Assert.Equal("grass", terrain.GetClass(0));
        Assert.False(terrain.IsSolid(1));
        Assert.Equal([(2, 100), (4, 200)], terrain.GetAnimation(2).ToArray().Select(f => (f.Tile, f.DurationMs)));
    }

    [Fact]
    public void Re_importing_keeps_edited_tilesets_unless_told_to_overwrite()
    {
        var map = Load("map.tmj");
        var first = TiledImport.Import(_world, map, _data, _assets);
        // An edit made in the editor: saved to the tileset file.
        _data.GetRef(first.TileSets[0]).SolidByDefault = false;
        _data.Save(first.TileSets[0]);

        using (var server = new AssetServer(new AssetConfig { Root = _dir, HotReload = false }))
        {
            var data = new DataAssets(server);
            var kept = TiledImport.Import(new World(), new TileMaps(server).Get(new TileMaps(server).Load("map.tmj")), data, server);
            Assert.False(data.Get(kept.TileSets[0]).SolidByDefault);
        }
        using (var server = new AssetServer(new AssetConfig { Root = _dir, HotReload = false }))
        {
            var data = new DataAssets(server);
            var maps = new TileMaps(server);
            var replaced = TiledImport.Import(new World(), maps.Get(maps.Load("map.tmj")), data, server,
                options: new TiledImportOptions { OverwriteTileSets = true });
            Assert.True(data.Get(replaced.TileSets[0]).SolidByDefault);
        }
        Assert.True(first.TileSets[0].IsValid);
    }

    [Fact]
    public void Custom_tileset_paths_and_solid_property()
    {
        var map = Load("map.tmj");
        var result = TiledImport.Import(_world, map, _data, _assets, options: new TiledImportOptions
        {
            TileSetPath = t => $"sets/{t.Name}.data.json",
            SolidProperty = "nothing", // the fixture's solid=false is ignored
        });
        Assert.True(File.Exists(Path.Combine(_dir, "sets", "tiles.data.json")));
        Assert.True(_data.Get(result.TileSets[0]).IsSolid(1));
    }
}
