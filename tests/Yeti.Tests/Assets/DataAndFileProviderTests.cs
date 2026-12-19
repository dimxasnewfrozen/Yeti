using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Testing;
using Yeti.Tests.Authoring;

namespace Yeti.Tests.Assets;

[DataAsset, SceneName("m14.stats")]
public sealed class M14Stats { public int Health = 10; public float Speed = 2; public DataAsset<M14Data> Extra; }

[SceneName("m14.bad-data")]
public sealed class M14BadData { public Entity Target; }

/// <summary>The disk, with a watcher the test fires by hand: hot reload through <see cref="IFileProvider.Watch"/>, deterministically.</summary>
internal sealed class ManualWatchDisk : IFileProvider
{
    private readonly List<Action<string>> _watchers = [];
    public bool Exists(string path) => File.Exists(path);
    public Stream OpenRead(string path) => File.OpenRead(path);
    public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true) => DiskFileProvider.Instance.EnumerateFiles(directory, recursive);
    public IDisposable? Watch(string directory, Action<string> changed, Action<Exception>? error = null)
    {
        _watchers.Add(changed);
        return new Stop(() => _watchers.Remove(changed));
    }
    private sealed class Stop(Action stop) : IDisposable { public void Dispose() => stop(); }
    public void Changed(string path)
    {
        foreach (var w in _watchers) w(path);
    }
}

/// <summary>Data assets (D-044) and file providers: disk, zip, layered, pack detection (D-038, D-049).</summary>
public class DataAndFileProviderTests
{
    private static (TempDir Dir, AssetServer Server, DataAssets Data, ManualWatchDisk Disk, ListLogger Log) Setup()
    {
        var dir = new TempDir();
        var disk = new ManualWatchDisk();
        var log = new ListLogger();
        var server = new AssetServer(new AssetConfig { Root = dir.Path, Files = disk, HotReload = true, HotReloadDelayMs = 0 }, log);
        return (dir, server, new DataAssets(server, log), disk, log);
    }

    // ---------------------------------------------------------------- data assets

    [Fact]
    public void Create_edit_save_and_reload_a_data_asset()
    {
        var (dir, server, data, _, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        File.WriteAllText(dir.File("extra.data.json"), """{ "type": "m14.data", "version": 1, "data": { "V": 3 } }""");

        var stats = data.Create("stats/goblin.data.json", new M14Stats { Health = 5 });
        Assert.True(File.Exists(dir.File("stats/goblin.data.json")));
        Assert.Equal(5, data.Get(stats).Health);
        Assert.Equal(1, server.GetRefCount(stats.Id));

        data.GetRef(stats).Speed = 4.5f;
        data.Get(stats).Extra = data.LoadNow<M14Data>("extra.data.json");
        data.Save(stats);
        var text = File.ReadAllText(dir.File("stats/goblin.data.json"));
        Assert.Contains("\"type\": \"m14.stats\"", text);
        Assert.Contains("\"Speed\": 4.5", text);
        Assert.Contains("\"Extra\": \"extra.data.json\"", text);

        Assert.True(server.ReloadNow(stats.Id));
        var reloaded = data.Get(stats);
        Assert.Equal(4.5f, reloaded.Speed);
        Assert.Equal(3, data.Get(reloaded.Extra).V);

        // Create over a loaded asset updates it in place and adds a reference.
        var again = data.Create("stats/goblin.data.json", new M14Stats { Health = 1 });
        Assert.Equal(stats, again);
        Assert.Equal(2, server.GetRefCount(stats.Id));
        Assert.Equal(1, data.Get(stats).Health);
    }

    [Fact]
    public void Untyped_editing_reads_the_type_from_the_file()
    {
        var (dir, server, data, _, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("s.data.json", """{ "type": "m14.stats", "version": 1, "data": { "Health": 7, "Unknown": 1 } }""");
        var id = data.LoadNow("s.data.json");
        Assert.True(data.TryGetValue(id, out var value));
        Assert.Equal(typeof(M14Stats), value.DataType);
        var stats = (M14Stats)data.GetData(id)!;
        Assert.Equal(7, stats.Health);
        data.SetData(id, new M14Stats { Health = 8 });
        data.Save(id);
        Assert.Contains("\"Health\": 8", File.ReadAllText(dir.File("s.data.json")));
        Assert.DoesNotContain("Unknown", File.ReadAllText(dir.File("s.data.json")));
        Assert.Throws<ArgumentException>(() => data.GetData(9999));
    }

    [Fact]
    public void Bad_data_asset_files_are_rejected_with_where()
    {
        var (dir, server, data, _, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("wrong.data.json", """{ "type": "m14.data", "version": 1, "data": {} }""");
        dir.Write("future.data.json", """{ "type": "m14.stats", "version": 99, "data": {} }""");
        dir.Write("broken.data.json", "{ \"type\": ");
        dir.Write("missing-type.data.json", """{ "type": "m14.nope", "data": {} }""");

        Assert.Contains("wrong.data.json", Assert.Throws<InvalidDataException>(() => data.LoadNow<M14Stats>("wrong.data.json")).Message);
        Assert.Throws<NotSupportedException>(() => data.LoadNow<M14Stats>("future.data.json"));
        Assert.Throws<InvalidDataException>(() => data.LoadNow<M14Stats>("broken.data.json"));
        Assert.Throws<InvalidDataException>(() => data.LoadNow("missing-type.data.json"));
        Assert.Throws<NotSupportedException>(() => data.Create("bad.data.json", new M14BadData()));
    }

    [Fact]
    public void A_data_asset_hot_reloads_through_the_provider_watcher()
    {
        var (dir, server, data, disk, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var file = dir.Write("s.data.json", """{ "type": "m14.stats", "version": 1, "data": { "Health": 1 } }""");
        var stats = data.LoadNow<M14Stats>("s.data.json");
        var first = data.Get(stats);

        File.WriteAllText(file, """{ "type": "m14.stats", "version": 1, "data": { "Health": 2 } }""");
        disk.Changed(file);
        var events = Drain(server);

        Assert.Equal(2, data.Get(stats).Health);
        Assert.NotSame(first, data.Get(stats)); // a new object under the same handle
        Assert.Contains(events, e => e.Id == stats.Id && e.Kind == AssetEventKind.Reloaded);

        // A broken edit keeps the previous version.
        File.WriteAllText(file, "{ broken");
        disk.Changed(file);
        Drain(server);
        Assert.Equal(2, data.Get(stats).Health);
        Assert.Equal(LoadState.Loaded, server.GetState(stats.Id));
    }

    [Fact]
    public void Releasing_a_data_asset_releases_the_assets_it_names()
    {
        var (dir, server, data, _, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("extra.data.json", """{ "type": "m14.data", "version": 1, "data": { "V": 1 } }""");
        dir.Write("s.data.json", """{ "type": "m14.stats", "version": 1, "data": { "Extra": "extra.data.json" } }""");
        var stats = data.LoadNow<M14Stats>("s.data.json");
        var extra = data.Get(stats).Extra;
        Assert.Equal(1, server.GetRefCount(extra.Id));
        data.Release(stats);
        Assert.Equal(LoadState.NotLoaded, server.GetState(extra.Id));
    }

    // ---------------------------------------------------------------- disk

    [Fact]
    public void The_disk_provider_reads_enumerates_with_forward_slashes_and_refuses_to_watch_a_missing_folder()
    {
        using var dir = new TempDir();
        dir.Write("a.txt", "a");
        dir.Write("sub/b.txt", "b");
        var disk = DiskFileProvider.Instance;
        Assert.True(disk.Exists(dir.File("a.txt")));
        Assert.Equal("b", Encoding.UTF8.GetString(disk.ReadAllBytes(dir.File("sub/b.txt"))));
        var all = disk.EnumerateFiles(dir.Path).ToList();
        Assert.Equal(2, all.Count);
        Assert.All(all, f => Assert.DoesNotContain('\\', f));
        Assert.Single(disk.EnumerateFiles(dir.Path, recursive: false));
        Assert.Empty(disk.EnumerateFiles(dir.File("missing")));
        Assert.Throws<DirectoryNotFoundException>(() => disk.Watch(dir.File("missing"), _ => { }));
        using var watch = disk.Watch(dir.Path, _ => { });
        Assert.NotNull(watch);
    }

    // ---------------------------------------------------------------- zip

    internal static MemoryStream Zip(params (string Name, string Text)[] entries)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var w = new StreamWriter(entry.Open());
                w.Write(text);
            }
        stream.Position = 0;
        return stream;
    }

    private static string Mount => Path.Combine(Path.GetTempPath(), "yeti-zip-mount");

    [Fact]
    public void A_zip_mounts_its_entries_and_drops_names_that_escape_the_mount_point()
    {
        using var zip = new ZipFileProvider(Zip(
            ("a.txt", "A"), ("sub/b.txt", "B"), ("sub/deeper/c.txt", "C"), ("dir/", ""),
            ("../evil.txt", "x"), ("/rooted.txt", "x"), ("C:/drive.txt", "x"), ("./dot.txt", "x"), ("a//b.txt", "x"),
            ("sub\\back.txt", "back")), Mount);
        string F(string name) => Path.Combine(Mount, name);

        Assert.True(zip.Exists(F("a.txt")));
        Assert.Equal("B", Encoding.UTF8.GetString(zip.ReadAllBytes(F("sub/b.txt"))));
        Assert.Equal("back", new StreamReader(zip.OpenRead(F("sub/back.txt"))).ReadToEnd());
        Assert.False(zip.Exists(Path.Combine(Path.GetTempPath(), "evil.txt")));
        Assert.False(zip.Exists(F("rooted.txt")));
        Assert.False(zip.Exists(F("dot.txt")));
        Assert.False(zip.Exists("yeti:virtual"));
        Assert.Throws<FileNotFoundException>(() => zip.ReadAllBytes(F("nope.txt")));

        var all = zip.EnumerateFiles(Mount).Select(p => p[(AssetKey(Mount).Length + 1)..]).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "a.txt", "sub/b.txt", "sub/back.txt", "sub/deeper/c.txt" }.Order(StringComparer.Ordinal), all);
        Assert.Equal(2, zip.EnumerateFiles(F("sub"), recursive: false).Count());
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), zip.Exists(F("A.TXT")));
        Assert.Null(((IFileProvider)zip).Watch(Mount, _ => { }));
    }

    private static string AssetKey(string path) => Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');

    [Fact]
    public void A_corrupt_archive_is_refused_and_disposed()
    {
        var bytes = new MemoryStream(Encoding.UTF8.GetBytes("not a zip at all"));
        Assert.Throws<InvalidDataException>(() => new ZipFileProvider(bytes, Mount));
        Assert.False(bytes.CanRead); // owned from the start: disposed on failure
        Assert.Throws<FileNotFoundException>(() => new ZipFileProvider(Path.Combine(Mount, "missing.zip"), Mount));
    }

    [Fact]
    public void Scenes_and_data_assets_load_from_a_zip_and_a_corrupt_entry_fails_cleanly()
    {
        var stream = Zip(
            ("s.data.json", """{ "type": "m14.stats", "version": 1, "data": { "Health": 4 } }"""),
            ("level.scene.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "m14.n": { "N": 6 } } } ] }"""),
            ("bad.scene.json", "{ \"version\": 1, \"entities\": [ { \"id\": "));
        // Corrupt one entry's compressed bytes in place: the archive opens, the entry fails to read.
        var noise = string.Concat(Enumerable.Range(0, 200).Select(i => new Random(i).Next().ToString("x8", CultureInfo.InvariantCulture)));
        var corrupt = CorruptEntry(Zip(("broken.data.json", noise)), "broken.data.json");
        var log = new ListLogger();
        using var server = new AssetServer(new AssetConfig
        {
            Root = Mount,
            HotReload = false,
            Files = new LayeredFileProvider(new ZipFileProvider(stream, Mount), new ZipFileProvider(corrupt, Mount)),
        }, log);
        var data = new DataAssets(server);
        var scenes = new global::Yeti.Scenes.Scenes(server, log);

        Assert.Equal(4, data.Get(data.LoadNow<M14Stats>("s.data.json")).Health);
        Assert.Equal(6, scenes.Spawn(scenes.Load("level.scene.json"), new World()).Get<M14N>().N);
        Assert.Throws<InvalidDataException>(() => scenes.Load("bad.scene.json"));

        var broken = data.Load<M14Stats>("broken.data.json");
        Drain(server);
        Assert.Equal(LoadState.Failed, server.GetState(broken.Id));
        Assert.NotNull(server.GetError(broken.Id));
    }

    private static MemoryStream CorruptEntry(MemoryStream zip, string name)
    {
        var bytes = zip.ToArray();
        var header = Encoding.ASCII.GetBytes(name);
        var at = bytes.AsSpan().IndexOf(header) + header.Length; // the local header's name, then the data
        for (var i = at + 8; i < at + 40; i++) bytes[i] ^= 0x5A;
        return new MemoryStream(bytes);
    }

    // ---------------------------------------------------------------- layered

    [Fact]
    public void A_loose_override_wins_and_deleting_it_hot_reloads_the_packed_version()
    {
        var root = Path.Combine(Path.GetTempPath(), "yeti-layered");
        var loose = new MemoryFileProvider(root);
        loose.Write("s.data.json", """{ "type": "m14.stats", "version": 1, "data": { "Health": 99 } }""");
        var packed = new ZipFileProvider(Zip(("s.data.json", """{ "type": "m14.stats", "version": 1, "data": { "Health": 1 } }""")), root);
        using var server = new AssetServer(new AssetConfig { Root = root, Files = new LayeredFileProvider(loose, packed), HotReload = true, HotReloadDelayMs = 0 });
        var data = new DataAssets(server);

        var stats = data.LoadNow<M14Stats>("s.data.json");
        Assert.Equal(99, data.Get(stats).Health);
        Assert.Single(server.Files.EnumerateFiles(root)); // the same file in two layers is listed once

        loose.Write("s.data.json", """{ "type": "m14.stats", "version": 1, "data": { "Health": 50 } }""");
        Drain(server);
        Assert.Equal(50, data.Get(stats).Health);

        loose.Delete("s.data.json");
        Drain(server);
        Assert.Equal(1, data.Get(stats).Health);

        loose.Write("s.data.json", """{ "type": "m14.stats", "version": 1, "data": { "Health": 7 } }""");
        Drain(server);
        Assert.Equal(7, data.Get(stats).Health);
        Assert.Throws<FileNotFoundException>(() => server.Files.ReadAllBytes(Path.Combine(root, "none.json")));
    }

    [Fact]
    public void Disposing_layers_disposes_each_and_reports_failures()
    {
        var good = new DisposeProbe();
        var bad = new DisposeProbe { Throw = true };
        var layered = new LayeredFileProvider(bad, good);
        Assert.Throws<AggregateException>(layered.Dispose);
        Assert.True(good.Disposed && bad.Disposed);
        layered.Dispose(); // once only
    }

    private sealed class DisposeProbe : IFileProvider, IDisposable
    {
        public bool Throw, Disposed;
        public bool Exists(string path) => false;
        public Stream OpenRead(string path) => throw new FileNotFoundException();
        public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true) => [];
        public void Dispose()
        {
            Disposed = true;
            if (Throw) throw new IOException("boom");
        }
    }

    // ---------------------------------------------------------------- pack detection

    private static bool IsDebugBuild() =>
        Debugger.IsAttached || (Assembly.GetEntryAssembly()?.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled ?? false);

    [Fact]
    public void Pack_detection_follows_Files_then_PackFile_then_disk_with_Debug_layering()
    {
        var name = $"m14-{Guid.NewGuid():N}.yetipak";
        var pack = Path.Combine(AppContext.BaseDirectory, name);
        using var root = new TempDir();
        try
        {
            File.WriteAllBytes(pack, Zip(("x.txt", "packed")).ToArray());

            // An explicit provider wins over everything.
            var memory = new MemoryFileProvider(root.Path);
            var (_, files, found) = new AssetConfig { Root = root.Path, Files = memory, PackFile = name }.ResolveSource();
            Assert.Same(memory, files);
            Assert.Null(found);

            // The pack, layered under the disk in a Debug build when the root exists; the pack alone otherwise.
            (_, files, found) = new AssetConfig { Root = root.Path, PackFile = name }.ResolveSource();
            Assert.Equal(pack, found);
            if (IsDebugBuild())
            {
                var layered = Assert.IsType<LayeredFileProvider>(files);
                Assert.Same(DiskFileProvider.Instance, layered.Layers[0]);
                Assert.IsType<ZipFileProvider>(layered.Layers[1]);
            }
            else
            {
                Assert.IsType<ZipFileProvider>(files);
            }
            (files as IDisposable)?.Dispose();

            var missingRoot = Path.Combine(root.Path, "not-there");
            (_, files, _) = new AssetConfig { Root = missingRoot, PackFile = name }.ResolveSource();
            Assert.Equal("packed", Encoding.UTF8.GetString(Assert.IsType<ZipFileProvider>(files).ReadAllBytes(Path.Combine(missingRoot, "x.txt"))));
            (files as IDisposable)?.Dispose();

            // An empty name turns detection off; a missing pack means the disk.
            Assert.Same(DiskFileProvider.Instance, new AssetConfig { Root = root.Path, PackFile = "" }.ResolveSource().Files);
            Assert.Same(DiskFileProvider.Instance, new AssetConfig { Root = root.Path, PackFile = "none.yetipak" }.ResolveSource().Files);

            // A pack that isn't a zip says how to get past it.
            File.WriteAllText(pack, "garbage");
            var e = Assert.Throws<InvalidDataException>(() => new AssetConfig { Root = root.Path, PackFile = name }.ResolveSource());
            Assert.Contains("PackFile", e.Message);
        }
        finally
        {
            File.Delete(pack);
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Updates until nothing is loading, collecting events; waits on the thread pool, never sleeps.</summary>
    internal static List<AssetEvent> Drain(AssetServer server)
    {
        var events = new List<AssetEvent>();
        var deadline = Environment.TickCount64 + 10_000;
        do
        {
            server.Update();
            foreach (var e in server.Events) events.Add(e);
            Thread.Yield();
        } while (server.PendingCount > 0 && Environment.TickCount64 < deadline);
        server.Update();
        foreach (var e in server.Events) events.Add(e);
        Assert.Equal(0, server.PendingCount);
        return events;
    }
}
