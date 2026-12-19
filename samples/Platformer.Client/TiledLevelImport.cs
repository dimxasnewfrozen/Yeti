using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Platformer;
using Yeti;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Tiled;
using Yeti.Tilemaps;
using Yeti.Transforms;

/// <summary>
/// The levels' import source: <c>dotnet run -- --import-tiled</c> (from this folder) regenerates <c>level1.scene.json</c>
/// and <c>level2.scene.json</c> in <c>assets/</c> from the Tiled maps next to them, for when a map is reworked in Tiled.
/// </summary>
/// <remarks>
/// <para>
/// Each map becomes a <see cref="TileMap2D"/> through <see cref="TiledImport"/> (with <c>tiles.tileset.data.json</c>): its
/// <c>solid</c> layer is the collision layer, and its <c>foreground</c> layer moves to a child map drawn above the player
/// (draw layer 2; the player is on 1). The level's <see cref="LevelDef"/> goes on the map. Each Tiled object becomes a
/// linked instance of a prefab at the object's position: <c>spawn</c> the player, <c>goal</c> the goal, and objects of
/// class <c>coin</c>, <c>torch</c> and <c>plank</c> their <c>&lt;class&gt;.prefab.json</c>.
/// </para>
/// <para>
/// One-way: it overwrites the level scenes, so edits made to them in the editor are lost. Once a level is authored in
/// the editor, its scene is the source and the map stays only as history.
/// </para>
/// </remarks>
internal static class TiledLevelImport
{
    public const string Flag = "--import-tiled";

    private sealed record Source(string Map, string Scene, LevelDef Def);

    private static readonly Source[] Levels =
    [
        new("level1.tmj", "level1.scene.json", new LevelDef { Number = 1, Next = "level2.scene.json", Sky = new Color(0x7C, 0xC0, 0xEB) }),
        new("level2.tmj", "level2.scene.json", new LevelDef { Number = 2, Next = "", Sky = new Color(0xF2, 0xA6, 0x5A) }),
    ];

    /// <summary>Spawned in this order, so bodies are created in the order the old code-built levels made them.</summary>
    private static string? PrefabFor(TiledObject obj, out int rank)
    {
        (rank, var prefab) = obj.Name == "spawn" ? (4, "player") : obj.Name == "goal" ? (3, "goal")
            : obj.Class switch { "coin" => (0, "coin"), "plank" => (1, "plank"), "torch" => (2, "torch"), _ => (5, null) };
        return prefab == null ? null : prefab + ".prefab.json";
    }

    public static void Run(App app)
    {
        var world = app.World;
        var assets = app.Resources.Get<AssetServer>();
        var maps = app.Resources.Get<TileMaps>();
        var scenes = app.Resources.Get<Scenes>();
        var data = app.Resources.Get<DataAssets>();
        foreach (var source in Levels)
        {
            var handle = maps.Load(source.Map);
            var map = maps.Get(handle);
            var result = TiledImport.Import(world, map, data, assets, Vector2.Zero, new TiledImportOptions { CollisionLayers = ["solid"] });
            foreach (var warning in result.Warnings) app.Log.LogInformation("import {Map}: {Warning}", source.Map, warning);
            var root = result.Root;
            root.Add(source.Def);

            // The foreground layer draws over the player: give it its own map entity on draw layer 2.
            var tiles = root.Get<TileMap2D>();
            var fg = tiles.FindLayer("foreground");
            if (fg >= 0)
            {
                var foreground = tiles with { Layers = [tiles.Layers[fg]] };
                root.Get<TileMap2D>().Layers = [.. tiles.Layers[..fg], .. tiles.Layers[(fg + 1)..]];
                root.AddChild(world.CreateEntity(new Transform2D(Vector2.Zero), new Name("foreground"), foreground, new DrawOrder(2)));
            }

            var roots = new List<Entity> { root };
            var objects = map.ObjectLayers[map.FindObjectLayer("objects")].Objects
                .Select(o => (Object: o, Prefab: PrefabFor(o, out var rank), Rank: rank))
                .OrderBy(o => o.Rank).ToList(); // stable: Tiled order within a kind
            foreach (var (obj, prefab, _) in objects)
            {
                if (prefab == null || !File.Exists(Path.Combine(assets.Root, prefab)))
                {
                    app.Log.LogWarning("import {Map}: object {Id} ({Name}{Class}) has no prefab; skipped", source.Map, obj.Id, obj.Name, obj.Class);
                    continue;
                }
                var instance = scenes.Spawn(scenes.Load(prefab), world, default, SpawnOptions.Linked);
                instance.Get<Transform2D>().Position = obj.Position;
                instance.Add(new Name(char.ToUpperInvariant(prefab[0]) + prefab[1..prefab.IndexOf('.')]));
                roots.Add(instance);
            }
            scenes.Save(world, Path.Combine(assets.Root, source.Scene), CollectionsMarshal.AsSpan(roots));
            app.Log.LogInformation("import: {Map} -> {Scene} ({Count} prefab instances)", source.Map, source.Scene, roots.Count - 1);
            foreach (var r in roots) r.DeleteTree();
            maps.Release(handle);
        }
    }
}
