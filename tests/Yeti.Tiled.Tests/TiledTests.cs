using System.Numerics;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Tiled.Tests;

/// <summary>
/// Loads the same small map as .tmj (external .tsj tileset) and .tmx (external .tsx tileset) and checks the converted
/// model. Fixture layout (4 x 3 cells of 16 px, tileset of 3 x 2 tiles with margin 2 and spacing 1):
/// <code>
/// solid:          deco (in group "grp", offset 10,20 + 1,2; opacity 0.5 * 0.5):
///   1 1 0 0         1H 2VD 3 0
///   1 1 2 1         0  0   0 0
///   0 0 1 1         0  0   0 4
/// </code>
/// Tile 2 (local 1) has solid=false; tile 3 (local 2) is animated.
/// </summary>
public class TiledTests
{
    public static TheoryData<string> Maps => new() { "map.tmj", "map.tmx" };

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static TileMap Load(string name, out TileMaps maps, out TileMapHandle handle)
    {
        maps = new TileMaps();
        handle = maps.Load(Fixture(name));
        return maps.Get(handle);
    }

    private static TileMap Load(string name) => Load(name, out _, out _);

    [Theory, MemberData(nameof(Maps))]
    public void Counts_layers_objects_and_tilesets(string file)
    {
        var map = Load(file);
        Assert.Equal(4, map.Width);
        Assert.Equal(3, map.Height);
        Assert.Equal(new Vector2(64, 48), map.PixelSize);
        Assert.Equal(2, map.TileLayers.Count);
        Assert.Single(map.ObjectLayers);
        Assert.Single(map.Tilesets);
        Assert.Equal(3, map.ObjectLayers[0].Objects.Count);
        Assert.Equal(0, map.FindTileLayer("solid"));
        Assert.Equal(1, map.FindTileLayer("deco"));
        Assert.Equal(-1, map.FindTileLayer("grp"));
        Assert.Equal(6, map.Tilesets[0].TileCount);
        Assert.Equal(Fixture("tiles.png"), map.Tilesets[0].ImagePath);
    }

    [Theory, MemberData(nameof(Maps))]
    public void Decodes_global_ids_and_flip_bits(string file)
    {
        var map = Load(file);
        var deco = map.TileLayers[map.FindTileLayer("deco")];

        var a = deco.GetTile(0, 0);
        Assert.Equal((0, 0, true, false, false), (a.TilesetIndex, a.LocalId, a.FlipH, a.FlipV, a.FlipD));
        var b = deco.GetTile(1, 0);
        Assert.Equal((0, 1, false, true, true), (b.TilesetIndex, b.LocalId, b.FlipH, b.FlipV, b.FlipD));
        var c = deco.GetTile(2, 0);
        Assert.Equal((0, 2, false, false, false), (c.TilesetIndex, c.LocalId, c.FlipH, c.FlipV, c.FlipD));
        Assert.True(deco.GetTile(3, 0).IsEmpty);
        Assert.Equal(-1, deco.GetTile(3, 0).TilesetIndex);
        Assert.Equal(3, deco.GetTile(3, 2).LocalId);
        Assert.True(deco.GetTile(-1, 0).IsEmpty); // out of range reads as empty

        var crate = map.ObjectLayers[0].FindByName("crate")!;
        Assert.Equal(TiledObjectKind.Tile, crate.Kind);
        Assert.Equal(2, crate.Tile.LocalId);
        Assert.True(crate.Tile.FlipH);
        Assert.False(crate.Tile.FlipV);
    }

    [Theory, MemberData(nameof(Maps))]
    public void Folds_group_offset_opacity_into_child_layers(string file)
    {
        var map = Load(file);
        var deco = map.TileLayers[map.FindTileLayer("deco")];
        Assert.Equal(new Vector2(11, 22), deco.Offset);
        Assert.Equal(0.25f, deco.Opacity, 1e-6f);
        Assert.True(deco.Visible);
        var solid = map.TileLayers[map.FindTileLayer("solid")];
        Assert.Equal(Vector2.Zero, solid.Offset);
        Assert.Equal(1f, solid.Opacity);
    }

    [Theory, MemberData(nameof(Maps))]
    public void Collision_rects_merge_and_skip_non_solid_tiles(string file)
    {
        var map = Load(file);
        var rects = map.BuildCollisionRects(map.FindTileLayer("solid"));
        // Tile 2 (solid=false) at (2,1) splits the right side into a column and a single cell.
        Assert.Equal(
            [new Rect(0, 0, 32, 32), new Rect(48, 16, 16, 32), new Rect(32, 32, 16, 16)],
            rects.ToArray());

        // Treating every non-empty tile as solid merges (2,1)-(3,2) into one block.
        var all = map.BuildCollisionRects(map.FindTileLayer("solid"), _ => true);
        Assert.Equal([new Rect(0, 0, 32, 32), new Rect(32, 16, 32, 32)], all.ToArray());

        // The layer offset is included.
        var deco = map.BuildCollisionRects(map.FindTileLayer("deco"), _ => true);
        Assert.Equal([new Rect(11, 22, 48, 16), new Rect(59, 54, 16, 16)], deco.ToArray());

        Assert.Throws<ArgumentOutOfRangeException>(() => map.BuildCollisionRects(5));
    }

    [Theory, MemberData(nameof(Maps))]
    public void Reads_typed_properties(string file)
    {
        var map = Load(file);
        var p = map.Properties;
        Assert.Equal(5, p.Count);
        Assert.True(p.GetBool("dark"));
        Assert.Equal(3, p.GetInt("level"));
        Assert.Equal(9.5f, p.GetFloat("gravity"));
        Assert.Equal(3f, p.GetFloat("level")); // ints read as floats
        Assert.Equal("Test", p.GetString("title"));
        Assert.Equal(new Color(0x33, 0x66, 0x99, 0x80), p.GetColor("sky")); // Tiled writes #AARRGGBB
        // Wrong kind or missing name gives the default.
        Assert.Equal(7, p.GetInt("title", 7));
        Assert.False(p.GetBool("missing"));
        Assert.Equal(Color.White, p.GetColor("missing", Color.White));

        var coin = map.ObjectLayers[0].FindByName("coin1")!;
        Assert.Equal("coin", coin.Class);
        Assert.Equal(5, coin.Properties.GetInt("value"));
        Assert.Equal(new Color(0, 255, 0, 255), coin.Properties.GetColor("tint"));

        var tileset = map.Tilesets[0];
        Assert.False(tileset.GetTileProperties(1).GetBool("solid", true));
        Assert.Equal(0, tileset.GetTileProperties(0).Count);
        Assert.Equal([new TileFrame(2, 100), new TileFrame(3, 150)], tileset.GetAnimation(2).ToArray());
    }

    [Theory, MemberData(nameof(Maps))]
    public void Source_rect_accounts_for_margin_and_spacing(string file)
    {
        var tileset = Load(file).Tilesets[0];
        Assert.Equal(3, tileset.Columns);
        Assert.Equal((1, 2), (tileset.Spacing, tileset.Margin));
        Assert.Equal(new Rect(2, 2, 16, 16), tileset.SourceRect(0));
        Assert.Equal(new Rect(36, 2, 16, 16), tileset.SourceRect(2));
        Assert.Equal(new Rect(19, 19, 16, 16), tileset.SourceRect(4));
        Assert.Throws<ArgumentOutOfRangeException>(() => tileset.SourceRect(6));
    }

    [Theory, MemberData(nameof(Maps))]
    public void Objects_have_kind_position_and_rotation(string file)
    {
        var objects = Load(file).ObjectLayers[0];
        var spawn = objects.FindByName("spawn")!;
        Assert.Equal(TiledObjectKind.Point, spawn.Kind);
        Assert.Equal(new Vector2(8, 24), spawn.Position);
        var coin = objects.FindByName("coin1")!;
        Assert.Equal(TiledObjectKind.Rect, coin.Kind);
        Assert.Equal(new Vector2(16, 16), coin.Size);
        Assert.Equal(MathF.PI / 2, coin.Rotation, 1e-5f);
        Assert.Equal(new Vector2(48, 48), objects.FindByName("crate")!.Position);
    }

    [Fact]
    public void Spawn_builds_root_with_layer_and_object_children()
    {
        var map = Load("map.tmj", out var maps, out var handle);
        var world = new World();
        var root = maps.Spawn(world, handle, new Vector2(100, 200));

        Assert.Equal(handle, root.Get<TileMapRoot>().Map);
        Assert.Equal(new Vector2(100, 200), root.Get<Transform2D>().Position);
        Assert.Equal(5, root.ChildCount); // 2 tile layers + 3 objects
        Assert.Equal(6, world.Count);

        var layers = new List<Entity>();
        var objects = new List<Entity>();
        foreach (var child in root.Children)
        {
            if (child.Has<TileLayerRef>()) layers.Add(child);
            if (child.Has<TiledObjectRef>()) objects.Add(child);
        }
        Assert.Equal(2, layers.Count);
        Assert.Equal(3, objects.Count);

        var deco = layers.Single(e => e.Get<TileLayerRef>().LayerIndex == map.FindTileLayer("deco"));
        Assert.Equal(new Vector2(11, 22), deco.Get<Transform2D>().Position);

        var coin = objects.Single(e => maps.GetObject(e.Get<TiledObjectRef>()).Name == "coin1");
        Assert.Equal(new Vector2(32, 16), coin.Get<Transform2D>().Position);
        Assert.Equal(MathF.PI / 2, coin.Get<Transform2D>().Rotation, 1e-5f);
        Assert.Equal(handle, coin.Get<TiledObjectRef>().Map);
    }

    [Fact]
    public void Find_layer_and_object_entities_by_name()
    {
        var map = Load("map.tmj", out var maps, out var handle);
        var root = maps.Spawn(new World(), handle, Vector2.Zero);

        var deco = maps.FindLayerEntity(root, "deco");
        Assert.Equal(map.FindTileLayer("deco"), deco.Get<TileLayerRef>().LayerIndex);
        Assert.Equal("coin1", maps.GetObject(maps.FindObjectEntity(root, "coin1").Get<TiledObjectRef>()).Name);
        Assert.False(maps.FindLayerEntity(root, "nope").IsAlive);
        Assert.False(maps.FindObjectEntity(root, "deco").IsAlive); // a layer name isn't an object

        root.DeleteTree();
        Assert.False(deco.IsAlive);
    }

    [Fact]
    public void Load_returns_the_cached_handle_for_the_same_file()
    {
        var maps = new TileMaps();
        var a = maps.Load(Fixture("map.tmj"));
        var b = maps.Load(Path.Combine(AppContext.BaseDirectory, "fixtures", ".", "map.tmj"));
        Assert.Equal(a, b);
        Assert.Equal(1, maps.Count);
        Assert.False(maps.TryGet(default, out _));
    }

    [Fact]
    public void Infinite_maps_throw()
    {
        var e = Assert.Throws<NotSupportedException>(() => new TileMaps().Load(Fixture("infinite.tmj")));
        Assert.Contains("Infinite", e.Message);
    }

    [Fact]
    public void Missing_and_unknown_files_throw()
    {
        Assert.Throws<FileNotFoundException>(() => new TileMaps().Load(Fixture("nope.tmj")));
        Assert.Throws<NotSupportedException>(() => new TileMaps().Load(Fixture("tiles.tsj")));
    }

    [Fact]
    public void Tiled_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(TileMaps).Assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Tiled's public API:\n" + string.Join("\n", violations));
    }
}
