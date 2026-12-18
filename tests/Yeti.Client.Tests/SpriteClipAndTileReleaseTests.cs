using System.Numerics;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Testing;
using Yeti.Tiled;

namespace Yeti.Client.Tests;

/// <summary>
/// Sprite clips saved by name in scenes (named ids, <see cref="SpriteClipConverter"/>, a saved <see cref="SpriteAnimator"/>),
/// and Tiled map caches released when their map unloads.
/// </summary>
public sealed class SpriteClipAndTileReleaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yeti-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static readonly Rect[] Frames = [new(0, 0, 8, 8), new(8, 0, 8, 8)];

    [Fact]
    public void Named_clips_have_one_process_wide_id_per_name_and_resolve_once_registered()
    {
        var name = "walk-" + Guid.NewGuid().ToString("N");
        var early = SpriteClip.Named(name); // e.g. read from a scene before the game registered it
        Assert.True(early.IsValid);
        Assert.Equal(name, early.Name);
        Assert.Equal(early, SpriteClip.Named(name));

        var clips = new SpriteAnimations();
        Assert.False(clips.Contains(early));
        var added = clips.Add(name, Frames, 10f);
        Assert.Equal(early, added);
        Assert.True(clips.Contains(early));
        Assert.Equal(2, clips.FrameCount(early));

        var other = new SpriteAnimations(); // another app in the same process: same id for the same name
        Assert.Equal(early, other.Add(name, Frames[..1], 5f));
        Assert.Equal(1, other.FrameCount(early));
        clips.Add(name, Frames[..1], 5f); // registering a name again replaces its clip
        Assert.Equal(1, clips.FrameCount(early));

        var unnamed = clips.Add(Frames, 10f);
        Assert.Null(unnamed.Name);
        Assert.NotEqual(unnamed, clips.Add(Frames, 10f));
        Assert.Throws<ArgumentException>(() => SpriteClip.Named(""));
    }

    [Fact]
    public void The_process_wide_name_table_is_capped_and_known_names_still_resolve_past_the_cap()
    {
        var known = SpriteClip.Named("cap-test-known");
        var cap = SpriteClip.NameCount; // other tests may add names concurrently: a cap at or below the count refuses new ones
        var e = Assert.Throws<InvalidOperationException>(() => SpriteClip.NamedWithin("cap-test-new-" + Guid.NewGuid().ToString("N"), cap));
        Assert.Contains("MaxNames", e.Message);
        Assert.Equal(known, SpriteClip.NamedWithin("cap-test-known", cap)); // an existing name needs no new entry
        Assert.Equal(65536, SpriteClip.MaxNames);
        Assert.Throws<ArgumentOutOfRangeException>(() => SpriteClip.MaxNames = 0);
    }

    [Fact]
    public void An_animator_saves_its_clip_by_name_and_not_its_runtime_state()
    {
        var name = "run-" + Guid.NewGuid().ToString("N");
        using var test = TestApp.Create();
        var clips = new SpriteAnimations();
        var run = clips.Add(name, Frames, 12f);
        var unnamed = clips.Add(Frames, 12f);
        test.World.CreateEntity(new SpriteAnimator(run) { Time = 0.5f, Speed = 2f, Frame = 1, Finished = true });
        test.World.CreateEntity(new SpriteAnimator(unnamed));

        var json = test.SceneJson();
        Assert.Contains($"\"{name}\"", json);
        Assert.DoesNotContain("Finished", json);

        var spawned = test.Spawn(test.LoadScene("anim.scene.json", json));
        var animators = new List<SpriteAnimator>();
        foreach (var chunk in test.World.Query<SpriteAnimator>().Chunks)
            foreach (ref readonly var a in chunk.Span1) animators.Add(a);
        // The originals are still there (Frame 1, Finished); the loaded copy has the saved values and fresh runtime state.
        Assert.Equal(2, animators.Count(a => a.Clip == run));
        var loaded = animators.Single(a => a.Clip == run && !a.Finished);
        Assert.Equal((0.5f, 2f, true, 0), (loaded.Time, loaded.Speed, loaded.Playing, loaded.Frame));
        Assert.Contains(animators, a => a.Clip == default && a.Speed == 1f); // an unnamed clip comes back as none
        Assert.True(spawned.IsAlive);
    }

    [Fact]
    public void An_unloaded_tiled_map_drops_its_tile_cache_but_one_loading_again_keeps_it()
    {
        Directory.CreateDirectory(_dir);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "tiled-fixtures")))
            File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        using var assets = new AssetServer(new AssetConfig { Root = _dir, HotReload = false });
        var maps = new TileMaps(assets);
        var window = new Window("t", 800, 600);
        var kind = new TileLayerKind();
        kind.AttachForTest(new Textures(window, assets));

        var a = maps.Load("map.tmj");
        var b = maps.Load("multi.tmj");
        kind.CacheForTest(maps.Get(a), a.Id);
        kind.CacheForTest(maps.Get(b), b.Id);
        Assert.Equal(2, kind.CachedMapCount);

        maps.Release(a);
        maps.Release(b);
        var again = maps.Load("multi.tmj"); // back before the events are seen: still in use
        assets.Update();
        kind.ReleaseUnloadedMaps();
        Assert.Equal(1, kind.CachedMapCount);
        assets.Update(); // events are per update: nothing more to drop
        kind.ReleaseUnloadedMaps();
        Assert.Equal(1, kind.CachedMapCount);
        Assert.Equal(b.Id, again.Id);
    }
}
