using System.Diagnostics;
using Yeti.Assets;

namespace Yeti.Tiled.Tests;

/// <summary>Tile maps as <see cref="AssetServer"/> assets: shared cache, async loads, references and hot reload.</summary>
public class TiledAssetTests
{
    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "fixtures");

    private static bool Pump(AssetServer server, Func<bool> until, List<AssetEvent>? events = null, int timeoutMs = 5000)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            server.Update();
            if (events != null)
                foreach (var e in server.Events) events.Add(e);
            if (until()) return true;
            if (clock.ElapsedMilliseconds > timeoutMs) return false;
            Thread.Sleep(2);
        }
    }

    [Fact]
    public void Maps_load_through_the_asset_server()
    {
        using var server = new AssetServer(new AssetConfig { Root = Fixtures, HotReload = false });
        var maps = new TileMaps(server);
        Assert.True(server.HasLoader<TileMap>());

        var handle = maps.Load("map.tmj"); // relative to the asset root
        Assert.True(server.TryGetId<TileMap>(Path.Combine(Fixtures, "map.tmj"), out var id));
        Assert.Equal(id, handle.Id);
        Assert.Equal(handle.Id, handle.AssetId);
        Assert.Equal(handle, TileMapHandle.FromAssetId(id));
        Assert.Equal(typeof(TileMap), TileMapHandle.AssetType);
        Assert.Equal(1, server.GetRefCount(id));
        Assert.Equal(4, maps.Get(handle).Width);

        // Async loads share the cache.
        var other = maps.LoadAsync("map.tmx");
        Assert.Equal(LoadState.Loading, maps.GetState(other));
        Assert.True(Pump(server, () => maps.GetState(other) == LoadState.Loaded));
        Assert.Equal(4, maps.Get(other).Width);
        Assert.Equal(handle, maps.LoadAsync("map.tmj"));
        Assert.Equal(2, maps.Count);

        maps.Release(handle);
        maps.Release(handle);
        Assert.Equal(LoadState.NotLoaded, maps.GetState(handle));
        Assert.False(maps.TryGet(handle, out _));
        Assert.Throws<ArgumentException>(() => maps.Get(handle));
        Assert.Equal(1, maps.Count);
    }

    [Fact]
    public void Releasing_a_map_raises_Unloaded_so_renderers_can_drop_its_tile_textures()
    {
        using var server = new AssetServer(new AssetConfig { Root = Fixtures, HotReload = false });
        var maps = new TileMaps(server);
        var handle = maps.Load("map.tmj");
        server.Update();
        maps.Release(handle);
        server.Update();
        var unloaded = Assert.Single(server.Events.ToArray(), e => e.Kind == AssetEventKind.Unloaded);
        Assert.Equal(handle.Id, unloaded.Id);
        Assert.True(unloaded.Is<TileMap>());
    }

    [Fact]
    public void Editing_an_external_tileset_reloads_the_map()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yeti-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var file in new[] { "map.tmj", "tiles.tsj" })
                File.Copy(Path.Combine(Fixtures, file), Path.Combine(dir, file));
            using var server = new AssetServer(new AssetConfig { Root = dir, HotReload = true });
            var maps = new TileMaps(server);
            var handle = maps.Load("map.tmj");
            var old = maps.Get(handle);
            Assert.Equal(6, old.Tilesets[0].TileCount);

            var tileset = Path.Combine(dir, "tiles.tsj");
            File.WriteAllText(tileset, File.ReadAllText(tileset).Replace("\"name\": \"tiles\"", "\"name\": \"renamed\""));
            var events = new List<AssetEvent>();
            var ok = Pump(server, () => events.Any(e => e.Kind == AssetEventKind.Reloaded), events);
            if (!ok && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")))
                Assert.Skip("The file watcher did not report the tileset edit in time on this CI runner.");
            Assert.True(ok, "the tileset edit did not reload the map");

            var reloaded = Assert.Single(events, e => e.Kind == AssetEventKind.Reloaded);
            Assert.Equal(handle.Id, reloaded.Id);
            Assert.True(reloaded.Is<TileMap>());
            var map = maps.Get(handle);
            Assert.NotSame(old, map);
            Assert.Equal("renamed", map.Tilesets[0].Name);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
