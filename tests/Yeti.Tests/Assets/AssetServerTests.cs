using Yeti.Assets;
using static Yeti.Tests.Assets.AssetTestUtil;

namespace Yeti.Tests.Assets;

public class AssetServerTests
{
    [Fact]
    public void Async_load_reaches_Loaded_through_Update()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "hello");
        using var server = Server(dir);
        server.Register(new TextLoader());

        var id = server.Load<TextAsset>("a.txt");
        Assert.True(id > 0);
        Assert.Equal(LoadState.Loading, server.GetState(id));
        Assert.False(server.TryGet<TextAsset>(id, out _));

        var events = new List<AssetEvent>();
        Assert.True(Pump(server, () => server.GetState(id) == LoadState.Loaded, events));
        Assert.True(server.TryGet<TextAsset>(id, out var asset));
        Assert.Equal("hello", asset.Text);
        Assert.Equal(1, server.GetRefCount(id));
        Assert.Equal(0, server.PendingCount);
        var loaded = Assert.Single(events);
        Assert.Equal(new AssetEvent(id, AssetEventKind.Loaded, typeof(TextAsset)), loaded);
        Assert.True(loaded.Is<TextAsset>());

        // The same path (any spelling that resolves to it) is the same asset.
        Assert.Equal(id, server.Load<TextAsset>(dir.File("a.txt")));
        Assert.Equal(id, server.Load<TextAsset>("./sub/../a.txt"));
        Assert.Equal(3, server.GetRefCount(id));
        Assert.Equal(server.ResolvePath("a.txt"), server.GetPath(id));
        Assert.DoesNotContain('\\', server.GetPath(id)!);
    }

    [Fact]
    public void LoadNow_supersedes_an_in_flight_async_load()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "v");
        using var gate = new ManualResetEventSlim();
        var loader = new TextLoader { Gate = gate };
        using var server = Server(dir);
        server.Register(loader);

        var id = server.Load<TextAsset>("a.txt");
        Assert.True(loader.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), "the worker never started");

        Assert.Equal(id, server.LoadNow<TextAsset>("a.txt"));
        Assert.Equal(LoadState.Loaded, server.GetState(id));
        Assert.Equal(2, server.GetRefCount(id));
        Assert.True(server.TryGet<TextAsset>(id, out var current));

        gate.Set();
        var events = new List<AssetEvent>();
        Assert.True(Pump(server, () => server.PendingCount == 0, events));

        // The stale worker result was discarded (unloaded), not swapped in.
        Assert.True(server.TryGet<TextAsset>(id, out var after));
        Assert.Same(current, after);
        Assert.False(after.Unloaded);
        var stale = Assert.Single(loader.Unloaded);
        Assert.NotSame(current, stale);
        Assert.Single(events, e => e.Kind == AssetEventKind.Loaded);
    }

    [Fact]
    public void Refcounts_and_pins_decide_when_an_asset_unloads()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "v");
        var loader = new TextLoader();
        using var server = Server(dir);
        server.Register(loader);

        var id = server.LoadNow<TextAsset>("a.txt");
        Assert.Equal(id, server.LoadNow<TextAsset>("a.txt"));
        server.AddRef(id);
        Assert.Equal(3, server.GetRefCount(id));

        server.Release(id);
        server.Release(id);
        Assert.Equal(LoadState.Loaded, server.GetState(id));
        Assert.Empty(loader.Unloaded);
        server.Release(id);
        Assert.Equal(LoadState.NotLoaded, server.GetState(id));
        Assert.Single(loader.Unloaded);
        Assert.False(server.TryGet<TextAsset>(id, out _));
        server.Release(id); // no references: nothing happens
        Assert.Equal(0, server.GetRefCount(id));

        // Pinned: survives losing its last reference until unpinned. The id is never reused.
        Assert.Equal(id, server.LoadNow<TextAsset>("a.txt"));
        server.Pin(id);
        server.Release(id);
        Assert.Equal(LoadState.Loaded, server.GetState(id));
        server.Unpin(id);
        Assert.Equal(LoadState.NotLoaded, server.GetState(id));
        Assert.Equal(2, loader.Unloaded.Count);

        // Pinned with references: unpinning keeps it while referenced.
        server.LoadNow<TextAsset>("a.txt");
        server.Pin(id);
        server.Unpin(id);
        Assert.Equal(LoadState.Loaded, server.GetState(id));

        // UnloadAll ignores references and pins.
        server.Pin(id);
        server.UnloadAll<TextAsset>();
        Assert.Equal(LoadState.NotLoaded, server.GetState(id));
        Assert.Equal(0, server.GetRefCount(id));

        Assert.Throws<ArgumentException>(() => server.Release(999));
        Assert.Throws<ArgumentException>(() => server.Pin(0));
        Assert.Equal(LoadState.NotLoaded, server.GetState(-1));
        Assert.Null(server.GetPath(999));
    }

    [Fact]
    public void Release_while_loading_cancels_the_load()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "v");
        using var gate = new ManualResetEventSlim();
        var loader = new TextLoader { Gate = gate };
        using var server = Server(dir);
        server.Register(loader);

        var id = server.Load<TextAsset>("a.txt");
        Assert.True(loader.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        server.Release(id);
        Assert.Equal(LoadState.NotLoaded, server.GetState(id));

        gate.Set();
        var events = new List<AssetEvent>();
        Assert.True(Pump(server, () => server.PendingCount == 0, events));
        Assert.Equal(LoadState.NotLoaded, server.GetState(id));
        Assert.False(server.TryGet<TextAsset>(id, out _));
        Assert.Single(loader.Unloaded); // the cancelled result was freed
        Assert.Empty(events);
        Assert.Equal(0, loader.FinishCalls);
    }

    [Fact]
    public void A_failed_load_is_retried_after_the_file_is_fixed()
    {
        using var dir = new TempDir();
        var file = dir.Write("a.txt", "bad");
        var log = new ListLogger();
        using var server = Server(dir, log: log);
        server.Register(new TextLoader());

        // Synchronous: rethrows, leaves it Failed, adds no reference.
        var e = Assert.Throws<InvalidDataException>(() => server.LoadNow<TextAsset>("a.txt"));
        Assert.Equal("bad asset", e.Message);
        Assert.True(server.TryGetId<TextAsset>("a.txt", out var id));
        Assert.Equal(LoadState.Failed, server.GetState(id));
        Assert.Equal("bad asset", server.GetError(id));
        Assert.Equal(0, server.GetRefCount(id));

        // Asynchronous: a Failed event, logged.
        var events = new List<AssetEvent>();
        Assert.Equal(id, server.Load<TextAsset>("a.txt"));
        Assert.True(Pump(server, () => server.GetState(id) == LoadState.Failed && server.PendingCount == 0, events));
        Assert.Contains(events, x => x.Id == id && x.Kind == AssetEventKind.Failed);
        Assert.NotEmpty(log.Errors);

        // Fixed: loading again retries.
        File.WriteAllText(file, "good");
        Assert.Equal(id, server.Load<TextAsset>("a.txt"));
        Assert.True(Pump(server, () => server.GetState(id) == LoadState.Loaded));
        Assert.True(server.TryGet<TextAsset>(id, out var asset));
        Assert.Equal("good", asset.Text);
        Assert.Null(server.GetError(id));
        Assert.Equal(2, server.GetRefCount(id));

        // Missing files and wrong extensions fail too.
        Assert.Throws<FileNotFoundException>(() => server.LoadNow<TextAsset>("missing.txt"));
        dir.Write("a.png", "x");
        Assert.Throws<NotSupportedException>(() => server.LoadNow<TextAsset>("a.png"));
    }

    [Fact]
    public void A_loader_that_returns_false_is_finished_again_next_frame()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "v");
        var loader = new TextLoader { FinishFalseCount = 2 };
        using var server = Server(dir);
        server.Register(loader);

        var id = server.Load<TextAsset>("a.txt");
        Assert.True(Pump(server, () => loader.FinishCalls == 1));
        Assert.Equal(LoadState.Loading, server.GetState(id));
        server.Update();
        Assert.Equal(2, loader.FinishCalls); // one call per frame, not a spin
        Assert.Equal(LoadState.Loading, server.GetState(id));
        server.Update();
        Assert.Equal(3, loader.FinishCalls);
        Assert.Equal(LoadState.Loaded, server.GetState(id));

        // LoadNow drives the finishing stage to the end at once.
        dir.Write("b.txt", "v");
        var b = server.LoadNow<TextAsset>("b.txt");
        Assert.Equal(LoadState.Loaded, server.GetState(b));
    }

    [Fact]
    public void The_main_thread_budget_spreads_finishing_over_frames()
    {
        using var dir = new TempDir();
        for (var i = 0; i < 3; i++) dir.Write($"{i}.txt", "v");
        var loader = new TextLoader();
        using var server = Server(dir, budgetMs: 0); // at least one per frame, never more
        server.Register(loader);

        var ids = Enumerable.Range(0, 3).Select(i => server.Load<TextAsset>($"{i}.txt")).ToArray();
        Assert.True(SpinWait.SpinUntil(() => loader.WorkerCalls == 3, 5000));
        Thread.Sleep(50); // let the workers hand their results over

        var frame = 0;
        Assert.True(Pump(server, () =>
        {
            loader.Frame = ++frame;
            return ids.All(id => server.GetState(id) == LoadState.Loaded);
        }));
        Assert.Equal(3, loader.FinishedFrames.Count);
        Assert.Equal(3, loader.FinishedFrames.Distinct().Count());
    }

    [Fact]
    public void Virtual_paths_are_kept_as_given_and_never_read()
    {
        using var dir = new TempDir();
        var loader = new VirtualLoader();
        using var server = Server(dir);
        server.Register(loader);

        const string path = "yeti:test/thing?size=2";
        Assert.True(AssetServer.IsVirtualPath(path));
        Assert.False(AssetServer.IsVirtualPath("yeti.txt"));
        Assert.Equal(path, server.ResolvePath(path));

        var id = server.LoadNow<VirtualAsset>(path);
        Assert.Equal(path, server.GetPath(id));
        Assert.True(server.TryGet<VirtualAsset>(id, out var asset));
        Assert.Equal(path, asset.Path);
        Assert.True(loader.WasVirtual);
        Assert.IsType<InvalidOperationException>(loader.ReadError);
        Assert.Equal(id, server.Load<VirtualAsset>(path));
    }

    [Fact]
    public void Untyped_Load_uses_the_registered_loader()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "v");
        using var server = Server(dir);
        server.Register(new TextLoader());

        Assert.True(server.HasLoader(typeof(TextAsset)));
        Assert.True(server.HasLoader<TextAsset>());
        Assert.False(server.HasLoader(typeof(VirtualAsset)));

        var id = server.LoadNow(typeof(TextAsset), "a.txt");
        Assert.Equal(LoadState.Loaded, server.GetState(id));
        Assert.Equal(id, server.Load(typeof(TextAsset), "a.txt"));
        Assert.Equal(2, server.GetRefCount(id));

        Assert.Throws<InvalidOperationException>(() => server.Load(typeof(VirtualAsset), "a.txt"));
        Assert.Throws<InvalidOperationException>(() => server.LoadNow<VirtualAsset>("a.txt"));
        Assert.Throws<InvalidOperationException>(() => server.Register(new TextLoader()));
    }

    [Fact]
    public void Update_allocates_nothing_when_idle()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "v");
        using var server = Server(dir, hotReload: true); // with the watcher running, but nothing changing
        server.Register(new TextLoader());
        server.LoadNow<TextAsset>("a.txt");
        for (var i = 0; i < 10; i++) server.Update();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            server.Update();
            foreach (var e in server.Events) _ = e.Id;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Dispose_drops_pending_loads_and_rejects_new_ones()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "v");
        var server = Server(dir);
        server.Register(new TextLoader());
        var id = server.LoadNow<TextAsset>("a.txt");
        server.Dispose();
        server.Dispose(); // twice is fine
        server.Update();  // a no-op
        Assert.True(server.TryGet<TextAsset>(id, out _)); // Dispose doesn't unload
        Assert.Throws<ObjectDisposedException>(() => server.Load<TextAsset>("a.txt"));
    }

    // ---------------------------------------------------------------- hot reload (real file watcher)

    [Fact]
    public void Hot_reload_swaps_in_under_the_same_id()
    {
        using var dir = new TempDir();
        var file = dir.Write("a.txt", "v1");
        var loader = new TextLoader();
        using var server = Server(dir, hotReload: true);
        server.Register(loader);
        var id = server.LoadNow<TextAsset>("a.txt");
        server.TryGet<TextAsset>(id, out var old);

        Rewrite(file, "v2");
        var events = new List<AssetEvent>();
        RequireWatcher(Pump(server, () => events.Any(e => e.Kind == AssetEventKind.Reloaded), events), "the edit");

        Assert.Equal(new AssetEvent(id, AssetEventKind.Reloaded, typeof(TextAsset)), events.Single(e => e.Kind == AssetEventKind.Reloaded));
        Assert.True(server.TryGet<TextAsset>(id, out var current));
        Assert.Equal("v2", current.Text);
        Assert.True(old!.Unloaded);
        Assert.Equal(LoadState.Loaded, server.GetState(id));
        Assert.Equal(1, server.GetRefCount(id));
    }

    [Fact]
    public void Hot_reload_of_a_dependency_reloads_the_dependent()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "a\ndep:sub/b.dat");
        var dep = dir.Write("sub/b.dat", "1");
        using var server = Server(dir, hotReload: true);
        server.Register(new TextLoader());
        var id = server.LoadNow<TextAsset>("a.txt");
        server.TryGet<TextAsset>(id, out var old);

        Rewrite(dep, "2");
        var events = new List<AssetEvent>();
        RequireWatcher(Pump(server, () => events.Any(e => e.Kind == AssetEventKind.Reloaded), events), "the dependency edit");
        Assert.Equal(id, events.Single(e => e.Kind == AssetEventKind.Reloaded).Id);
        Assert.True(server.TryGet<TextAsset>(id, out var current));
        Assert.NotSame(old, current);
    }

    [Fact]
    public void A_failed_hot_reload_keeps_the_old_asset()
    {
        using var dir = new TempDir();
        var file = dir.Write("a.txt", "v1");
        var loader = new TextLoader();
        var log = new ListLogger();
        using var server = Server(dir, hotReload: true, log: log);
        server.Register(loader);
        var id = server.LoadNow<TextAsset>("a.txt");
        server.TryGet<TextAsset>(id, out var old);

        Rewrite(file, "bad");
        var events = new List<AssetEvent>();
        RequireWatcher(Pump(server, () => loader.ReloadCalls > 0 && server.PendingCount == 0 && log.Errors.Length > 0, events), "the broken edit");
        Assert.Equal(LoadState.Loaded, server.GetState(id));
        Assert.True(server.TryGet<TextAsset>(id, out var current));
        Assert.Same(old, current);
        Assert.False(current.Unloaded);
        Assert.DoesNotContain(events, e => e.Kind is AssetEventKind.Reloaded or AssetEventKind.Failed);

        // Fixing the file reloads it.
        Rewrite(file, "v3");
        RequireWatcher(Pump(server, () => events.Any(e => e.Kind == AssetEventKind.Reloaded), events), "the fix");
        Assert.True(server.TryGet<TextAsset>(id, out current));
        Assert.Equal("v3", current.Text);
    }

    [Fact]
    public void Unloading_raises_Unloaded_once_on_the_next_update()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "a");
        dir.Write("b.txt", "b");
        dir.Write("c.txt", "c");
        using var server = Server(dir);
        server.Register(new TextLoader());

        var a = server.LoadNow<TextAsset>("a.txt");
        var b = server.LoadNow<TextAsset>("b.txt");
        var c = server.LoadNow<TextAsset>("c.txt");
        server.Pin(b);
        server.Update();

        server.Release(a);            // last reference
        server.Release(a);            // nothing left: no second event
        server.Release(b);            // pinned: stays
        Assert.DoesNotContain(server.Events.ToArray(), e => e.Kind == AssetEventKind.Unloaded); // published by the next Update
        server.Update();
        Assert.Equal([new AssetEvent(a, AssetEventKind.Unloaded, typeof(TextAsset))], server.Events.ToArray());

        server.Unpin(b);              // no references: unloads now
        server.UnloadAll<TextAsset>(); // c, regardless of its reference; a and b are already unloaded
        server.Update();
        Assert.Equal([b, c], server.Events.ToArray().Where(e => e.Kind == AssetEventKind.Unloaded).Select(e => e.Id).ToArray());
        Assert.Equal(LoadState.NotLoaded, server.GetState(c));
        server.Update();
        Assert.Empty(server.Events.ToArray());
    }
}
