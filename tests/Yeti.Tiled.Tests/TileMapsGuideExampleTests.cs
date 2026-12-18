using System.Numerics;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Tiled.Tests;

/// <summary>The Tiled import example from docs/guides/tile-maps.md, compiled and run so the guide stays correct.</summary>
public class TileMapsGuideExampleTests
{
    [Fact]
    public void The_import_example_runs()
    {
        var root = Directory.CreateTempSubdirectory("yeti-tilemaps-guide-").FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "fixtures")))
            File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        File.Copy(Path.Combine(root, "map.tmj"), Path.Combine(root, "level1.tmj"));
        var app = new App(new AppConfig { Assets = new AssetConfig { Root = root, HotReload = false } });
        var warnings = new List<string>();

        // "Importing from Tiled": in code.
        app.AddPlugin(new TiledPlugin());
        app.OnStartup(a =>
        {
            var assets = a.Resources.Get<AssetServer>();
            var maps = a.Resources.Get<TileMaps>();
            var handle = maps.Load("level1.tmj");
            var result = TiledImport.Import(a.World, maps.Get(handle), a.Resources.Get<DataAssets>(), assets,
                Vector2.Zero, new TiledImportOptions { CollisionLayers = ["solid"] });
            foreach (var warning in result.Warnings) warnings.Add(warning); // the guide prints them
            maps.Release(handle);   // the converted map doesn't need the Tiled one

            a.Resources.Get<Scenes.Scenes>().Save(a.World, Path.Combine(assets.Root, "level1.scene.json"), [result.Root]);
        });
        app.Startup();
        try
        {
            var scene = File.ReadAllText(Path.Combine(root, "level1.scene.json"));
            Assert.Contains("yeti.tilemap-2d", scene);
            Assert.Contains("\"rows\"", scene);
            Assert.Contains(warnings, w => w.Contains("object layer", StringComparison.Ordinal));
        }
        finally
        {
            app.Shutdown();
            Directory.Delete(root, true);
        }
    }
}
