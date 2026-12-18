using System.Numerics;
using System.Text;
using Yeti.Tilemaps;
using Yeti.Transforms;
using static Yeti.Physics2D.Tests.Kit2D;

namespace Yeti.Physics2D.Tests;

/// <summary>Tile collision (D-046/D-047): merged static boxes per map, chunked rebuilds, settings and scene behaviour.</summary>
public class TileCollision2DTests
{
    private static readonly Vector2 Cell = new(16, 16);

    private static TileMapLayer Layer(string name, TileGrid grid, bool collision) =>
        new(name) { Tiles = grid, Collision = collision };

    private static Entity Map(App app, Vector2 position, params TileMapLayer[] layers) =>
        app.World.CreateEntity(new Transform2D(position), new TileMap2D { CellSize = Cell, Layers = layers });

    /// <summary>A grid with one solid row <paramref name="row"/> from x = 0 to <paramref name="width"/> - 1.</summary>
    private static TileGrid Floor(int width, int row)
    {
        var grid = new TileGrid(width, row + 1);
        grid.Fill(new TileCoord(0, row), new TileCoord(width - 1, row), new TileCell(1));
        return grid;
    }

    private static bool Solid(App app, Vector2 point) => app.Physics().OverlapCircle(point, 1, new List<Entity>()) > 0;

    [Fact]
    public void Collision_layers_build_boxes_covering_exactly_what_BuildRects_covers()
    {
        var app = NewApp();
        var rng = new Random(1234);
        var solid = new TileGrid(40, 20, new TileCoord(-3, -2)); // spans 3 x 2 chunks, with a negative origin
        for (var y = -2; y < 18; y++)
            for (var x = -3; x < 37; x++)
                if (rng.NextDouble() < 0.45) solid.Set(x, y, new TileCell(1 + rng.Next(5), flipH: rng.Next(2) == 0));
        var decor = new TileGrid(40, 20, new TileCoord(-3, -2));
        decor.Fill(new TileCoord(-3, -2), new TileCoord(36, 17), new TileCell(7)); // full, but not a collision layer
        var offset = new Vector2(8, -4);
        var position = new Vector2(100, 50);
        var mapEntity = Map(app, position, Layer("decor", decor, false), Layer("solid", solid, true) with { Offset = offset });
        app.Step();
        Assert.Equal(1, app.Physics().TileBodyCount);

        var rects = new List<Rect>();
        bool[]? scratch = null;
        var count = TileCollision.BuildRects(mapEntity.Get<TileMap2D>(), null, Cell, rects, ref scratch);
        Assert.Equal(rects.Count, count);
        Assert.True(count < 40 * 20 * 0.45, "boxes are merged");

        var hits = new List<Entity>();
        for (var y = -3; y < 19; y++)
            for (var x = -4; x < 38; x++)
            {
                var local = offset + new Vector2((x + 0.5f) * Cell.X, (y + 0.5f) * Cell.Y);
                var expected = !solid.Get(x, y).IsEmpty;
                Assert.Equal(expected, rects.Exists(r => r.Contains(local)));
                var n = app.Physics().OverlapCircle(position + local, 1, hits);
                Assert.True(expected == n > 0, $"cell ({x}, {y}): expected solid={expected}");
                if (n > 0) Assert.Equal(mapEntity, hits[0]);
            }
    }

    [Fact]
    public void Changing_a_tile_elsewhere_rebuilds_only_its_chunk_without_spurious_contact_events()
    {
        var app = NewApp(out var rec);
        var grid = Floor(64, 10); // the floor's top is y = 160; four chunks wide
        var map = Map(app, Vector2.Zero, Layer("ground", grid, true));
        var box = app.Box(new Vector2(40, 140));
        app.Step(120);
        Assert.InRange(box.Pos().Y, 149f, 150.5f);
        Assert.Single(rec.Begin);
        rec.Clear();

        // Paint and erase in chunk 3 (x >= 48), far from the box in chunk 0.
        map.Get<TileMap2D>().SetCell(0, 55, 5, new TileCell(2));
        app.Step(5);
        Assert.True(Solid(app, new Vector2(55.5f * 16, 5.5f * 16)));
        map.Get<TileMap2D>().SetCell(0, 60, 10, TileCell.Empty);
        app.Step(5);
        Assert.False(Solid(app, new Vector2(60.5f * 16, 10.5f * 16)));
        Assert.True(Solid(app, new Vector2(59.5f * 16, 10.5f * 16)));
        Assert.Empty(rec.Begin);
        Assert.Empty(rec.End);
        Assert.InRange(box.Pos().Y, 149f, 150.5f);

        // Erasing the tiles under the box rebuilds its chunk: it falls.
        for (var x = 0; x < 6; x++) map.Get<TileMap2D>().SetCell(0, x, 10, TileCell.Empty);
        app.Step(30);
        Assert.True(box.Pos().Y > 170);
    }

    [Fact]
    public void Tile_collision_can_be_turned_off()
    {
        var app = NewApp(new Physics2DConfig { TileCollision = false });
        Map(app, Vector2.Zero, Layer("ground", Floor(16, 10), true));
        var box = app.Box(new Vector2(40, 140));
        app.Step(60);
        Assert.Equal(0, app.Physics().TileBodyCount);
        Assert.True(box.Pos().Y > 170, "falls through the tiles");
    }

    [Fact]
    public void Maps_without_collision_layers_or_cell_size_get_no_body()
    {
        var app = NewApp();
        Map(app, Vector2.Zero, Layer("decor", Floor(16, 10), false));
        app.World.CreateEntity(new Transform2D(), new TileMap2D { Layers = [Layer("ground", Floor(16, 10), true)] }); // no cell size, no tileset
        app.Step();
        Assert.Equal(0, app.Physics().TileBodyCount);
    }

    [Fact]
    public void TileCollider2D_trigger_reports_the_map_and_does_not_collide()
    {
        var app = NewApp(out var rec);
        var map = Map(app, Vector2.Zero, Layer("water", Floor(16, 10), true));
        map.Add(new TileCollider2D { IsTrigger = true });
        var box = app.Box(new Vector2(40, 140));
        app.Step(60);
        Assert.True(box.Pos().Y > 170);
        var enter = Assert.Single(rec.Enter);
        Assert.Equal((map, box), (enter.Trigger, enter.Other));
    }

    [Fact]
    public void TileCollider2D_category_and_mask_filter_bodies()
    {
        var app = NewApp(out var rec);
        var map = Map(app, Vector2.Zero, Layer("ground", Floor(32, 10), true));
        map.Add(new TileCollider2D { Category = 2 });
        var passes = app.Body(new Vector2(40, 140), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(20, 20)) with { Mask = 1 });
        var lands = app.Body(new Vector2(200, 140), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(20, 20)) with { Mask = 2 });
        app.Step(60);
        Assert.True(passes.Pos().Y > 170);
        Assert.InRange(lands.Pos().Y, 149f, 150.5f);
        var begin = Assert.Single(rec.Begin);
        Assert.True((begin.A == map && begin.B == lands) || (begin.A == lands && begin.B == map));
    }

    [Theory]
    [InlineData(0f, true)]
    [InlineData(0.6f, false)] // the default
    public void TileCollider2D_friction_applies(float friction, bool slides)
    {
        var app = NewApp();
        var map = Map(app, Vector2.Zero, Layer("ground", Floor(64, 10), true));
        if (friction != 0.6f) map.Add(new TileCollider2D { Friction = friction });
        var box = app.Body(new Vector2(40, 149.5f), RigidBody2D.Dynamic, Collider2D.Box(new Vector2(20, 20)) with { Friction = 1 });
        app.Step(10);
        app.Physics().SetVelocity(box, new Vector2(200, 0));
        app.Step(30);
        var vx = app.Physics().GetVelocity(box).X;
        if (slides) Assert.InRange(vx, 190f, 201f);
        else Assert.True(vx < 100, $"friction should slow it, got {vx}");
    }

    [Fact]
    public void Changing_the_collider_settings_rebuilds_the_tiles()
    {
        var app = NewApp(out var rec);
        var map = Map(app, Vector2.Zero, Layer("ground", Floor(16, 10), true));
        var box = app.Box(new Vector2(40, 140));
        app.Step(60);
        Assert.InRange(box.Pos().Y, 149f, 150.5f);
        map.Add(new TileCollider2D { IsTrigger = true });
        app.Step(30);
        Assert.True(box.Pos().Y > 170);
    }

    [Fact]
    public void Moving_or_removing_the_map_moves_or_removes_its_body()
    {
        var app = NewApp();
        var map = Map(app, Vector2.Zero, Layer("ground", Floor(4, 0), true));
        app.Step();
        Assert.True(Solid(app, new Vector2(8, 8)));

        map.Get<Transform2D>().Position = new Vector2(500, 500);
        app.Step();
        Assert.False(Solid(app, new Vector2(8, 8)));
        Assert.True(Solid(app, new Vector2(508, 508)));

        map.Remove<TileMap2D>();
        app.Step();
        Assert.Equal(0, app.Physics().TileBodyCount);
        Assert.False(Solid(app, new Vector2(508, 508)));
    }

    [Fact]
    public void The_tile_body_is_never_saved_and_is_rebuilt_after_a_restore()
    {
        var app = NewApp();
        var map = Map(app, Vector2.Zero, Layer("ground", Floor(16, 10), true));
        map.Add(new TileCollider2D { Friction = 0.25f });
        app.Step();
        var entities = app.World.Count;
        Assert.Equal(1, app.Physics().TileBodyCount);
        Assert.Equal(0, app.Physics().BodyCount); // the tile body isn't an entity's body

        var scenes = app.Resources.Get<Scenes.Scenes>();
        using var stream = new MemoryStream();
        scenes.Save(app.World, stream);
        var json = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("yeti.tilemap-2d", json);
        Assert.Contains("yeti.tile-collider-2d", json);
        Assert.DoesNotContain("RigidBody2D", json);
        Assert.DoesNotContain("Collider2D\"", json);
        Assert.Equal(entities, app.World.Count);

        map.Delete();
        stream.Position = 0;
        var root = scenes.Spawn(scenes.Load(stream), app.World);
        app.NotifyWorldRestored();
        Assert.Equal(1, app.Physics().TileBodyCount);
        Assert.True(Solid(app, new Vector2(8, 168)));
        Assert.True(root.IsAlive);
    }
}
