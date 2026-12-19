using System.Numerics;
using Yeti.Assets;
using Yeti.Tilemaps;
using Yeti.Transforms;
using static Yeti.Physics2D.Tests.Kit2D;

namespace Yeti.Physics2D.Tests;

/// <summary>The code examples from docs/guides/tile-maps.md (painting from code, collision), compiled and run so the guide stays correct.</summary>
public class TileMapsGuideExampleTests
{
    [Fact]
    public void The_painting_and_collision_examples_run()
    {
        var root = Directory.CreateTempSubdirectory("yeti-tilemaps-guide-").FullName;
        var app = new App(new AppConfig { FixedHz = 60, Assets = new AssetConfig { Root = root, HotReload = false } });
        app.AddPlugin(new Physics2DPlugin());
        var level = default(Entity);

        // "Painting from code".
        app.OnStartup(a =>
        {
            var data = a.Resources.Get<DataAssets>();
            // Writes the tileset file (overwriting it) and loads it. data.LoadNow<TileSet>(path) loads one that exists.
            var tiles = data.Create("tiles.tileset.data.json", new TileSet { Image = "tiles.png", TileWidth = 16, TileHeight = 16 });

            var map = new TileMap2D(tiles, "ground", "decor");     // one empty layer per name, bottom first
            map.Layers[0].Collision = true;
            var ground = map.Layers[0].Tiles;
            ground.Fill(new TileCoord(0, 10), new TileCoord(39, 11), new TileCell(1));  // a 40 x 2 floor of tile 1
            ground.Set(12, 9, new TileCell(2, flipH: true));      // one tile, mirrored
            map.SetCell(1, 5, 9, new TileCell(5));                // a bush on the decor layer
            level = a.World.CreateEntity(new Transform2D(Vector2.Zero), new Name("level"), map);
        });
        app.Startup();
        try
        {
            Assert.True(File.Exists(Path.Combine(root, "tiles.tileset.data.json")));
            Assert.True(level.IsAlive);
            app.Step();
            Assert.Equal(1, app.Physics().TileBodyCount);
            var hits = new List<Entity>();
            Assert.True(app.Physics().OverlapCircle(new Vector2(12 * 16 + 8, 9 * 16 + 8), 1, hits) > 0);

            // The crate example: mark tile 2 as a crate, then dig the one under a point.
            var set = app.Resources.Get<DataAssets>().Get(level.Get<TileMap2D>().TileSet);
            set.Tiles = [new TileSetTile(2) { Class = "crate" }];
            var point = new Vector2(12 * 16 + 4, 9 * 16 + 4);
            {
                ref var map = ref level.Get<TileMap2D>();
                var tileSet = app.Resources.Get<DataAssets>().Get(map.TileSet);
                map.TryGetCellSize(tileSet, out var cellSize);
                var at = TileMap2D.LocalToCell(point - level.Get<Transform2D>().Position, cellSize);
                var cell = map.GetCell(0, at.X, at.Y);
                if (!cell.IsEmpty && tileSet.GetClass(cell.Tile) == "crate")
                    map.SetCell(0, at.X, at.Y, TileCell.Empty);   // physics rebuilds that chunk on the next step
            }
            app.Step();
            Assert.True(level.Get<TileMap2D>().GetCell(0, 12, 9).IsEmpty);
            Assert.Equal(0, app.Physics().OverlapCircle(new Vector2(12 * 16 + 8, 9 * 16 + 8), 1, hits));

            // "Collision": settings.
            level.Add(new TileCollider2D { Friction = 0.2f, Category = 2 });   // slippery ground in category 2
            app.Step();
            Assert.Equal(1, app.Physics().TileBodyCount);

            // "Collision": your own.
            {
                var map = level.Get<TileMap2D>();
                var tileSet = set;
                map.TryGetCellSize(tileSet, out var cellSize);
                var rects = new List<Rect>();
                bool[]? scratch = null;   // reuse it between rebuilds to avoid allocating
                TileCollision.BuildRects(map, tileSet, cellSize, rects, ref scratch);
                Assert.Single(rects); // the 40 x 2 floor is one box
            }
        }
        finally
        {
            app.Shutdown();
            Directory.Delete(root, true);
        }

        // Turning automatic tile collision off.
        var off = new App(new AppConfig { FixedHz = 60 });
        off.AddPlugin(new Physics2DPlugin(new Physics2DConfig { TileCollision = false }));
        off.Startup();
        try
        {
            var grid = new TileGrid();
            grid.Fill(new TileCoord(0, 0), new TileCoord(3, 0), new TileCell(0));
            off.World.CreateEntity(new Transform2D(Vector2.Zero),
                new TileMap2D { CellSize = new Vector2(16), Layers = [new TileMapLayer("solid") { Collision = true, Tiles = grid }] });
            off.Step();
            Assert.Equal(0, off.Physics().TileBodyCount);
        }
        finally
        {
            off.Shutdown();
        }
    }
}
