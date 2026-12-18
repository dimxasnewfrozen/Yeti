using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Testing;
using Yeti.Tests.Authoring;

namespace Yeti.Tests.Assets;

[DataAsset, SceneName("m14.data-ref")]
public sealed class M14DataRef { public DataAsset<M14Data> Other; public string? Plain; public List<DataAsset<M14Data>> Many = []; }

/// <summary>Safe renames: rewriting references in files (D-043, D-044) and re-keying loaded assets (D-047 review notes).</summary>
public class RenameTests
{
    private const string Scene = """
        {
          "version": 1,
          "entities": [
            { "id": 1, "parent": 0, "components": {
              "Yeti.Name": { "Value": "data/d.data.json" },
              "m14.slots": { "Array": [ { "Target": null, "Data": "data/d.data.json", "N": 1 }, { "Target": null, "Data": "other.data.json", "N": 2 } ] },
              "yeti.scripts": { "Items": [ { "Type": "Some.Script", "Fields": [ { "Name": "Icon", "Asset": "data/d.data.json" }, { "Name": "Text", "Value": "\"data/d.data.json\"" } ] } ] } } }
          ]
        }
        """;

    [Fact]
    public void Rewrite_changes_only_real_references_in_scenes_and_keeps_plain_strings()
    {
        using var dir = new TempDir();
        var scene = dir.Write("level.scene.json", Scene);
        var untouched = dir.Write("plain.scene.json", Scene.Replace("data/d.data.json", "nothing.json"));
        var before = File.GetLastWriteTimeUtc(untouched);

        var result = AssetReferences.Rewrite(dir.Path, "data/d.data.json", "data/e.data.json", AssetReferences.FindFiles(dir.Path));

        Assert.Equal([Path.GetFullPath(scene)], result.ChangedFiles);
        Assert.Equal(2, result.References); // the slot's handle and the script's asset field
        var text = File.ReadAllText(scene);
        Assert.Contains("\"Data\":\"data/e.data.json\"", text.Replace(" ", ""));
        Assert.Contains("\"Asset\":\"data/e.data.json\"", text.Replace(" ", ""));
        Assert.Contains("\"Value\":\"data/d.data.json\"", text.Replace(" ", "")); // the Name is just a string
        Assert.Contains("\\\"data/d.data.json\\\"", text); // and so is the script's plain string field
        Assert.Contains("other.data.json", text);
        Assert.Equal(before, File.GetLastWriteTimeUtc(untouched));
        Assert.Empty(result.Warnings);

        // The result is in the canonical layout: rewriting again changes nothing, saving it gives the same bytes.
        var again = AssetReferences.Rewrite(dir.Path, "data/d.data.json", "data/f.data.json", [scene]);
        Assert.Empty(again.ChangedFiles);
    }

    [Fact]
    public void Renaming_a_folder_rewrites_everything_under_it_and_keeps_absolute_references_absolute()
    {
        using var dir = new TempDir();
        var absolute = Path.Combine(dir.Path, "data", "x.data.json").Replace('\\', '/');
        var scene = dir.Write("level.scene.json", Scene.Replace("other.data.json", absolute));
        var result = AssetReferences.Rewrite(dir.Path, "data", "stuff", [scene]);
        Assert.Equal(3, result.References);
        var text = File.ReadAllText(scene);
        Assert.Contains("\"stuff/d.data.json\"", text);
        Assert.Contains(Path.Combine(dir.Path, "stuff", "x.data.json").Replace('\\', '/'), text);
        Assert.DoesNotContain("\"Data\": \"data/", text);
    }

    [Fact]
    public void Data_assets_are_rewritten_by_their_type_and_unknown_types_are_reported()
    {
        using var dir = new TempDir();
        var data = dir.Write("ref.data.json", """
            {
              "type": "m14.data-ref",
              "version": 1,
              "data": {
                "Other": "a.data.json",
                "Plain": "a.data.json",
                "Many": ["b.data.json", "a.data.json"]
              }
            }
            """);
        var unknown = dir.Write("unknown.data.json", """{ "type": "m14.not-a-type", "version": 1, "data": { "X": "a.data.json" } }""");
        var unknownComponent = dir.Write("unknown.scene.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "m14.not-a-component": { "X": "a.data.json" } } } ] }""");
        dir.Write("notes.json", """{ "a.data.json": true }""");

        var result = AssetReferences.Rewrite(dir.Path, "a.data.json", "z.data.json", AssetReferences.FindFiles(dir.Path));

        Assert.Equal([Path.GetFullPath(data)], result.ChangedFiles);
        Assert.Equal(2, result.References);
        var text = File.ReadAllText(data);
        Assert.Contains("\"Other\": \"z.data.json\"", text);
        Assert.Contains("\"Plain\": \"a.data.json\"", text);
        Assert.Contains("\"Many\": [\"b.data.json\",\"z.data.json\"]", text.Replace(", ", ","));
        Assert.Contains(result.Warnings, w => w.Contains(Path.GetFileName(unknown)) && w.Contains("m14.not-a-type"));
        Assert.Contains(result.Warnings, w => w.Contains(Path.GetFileName(unknownComponent)) && w.Contains("m14.not-a-component"));
    }

    [Fact]
    public void Files_with_comments_are_skipped_with_a_warning()
    {
        using var dir = new TempDir();
        var commented = Scene.Replace("\"version\": 1,", "\"version\": 1, // hand-written\n");
        var file = dir.Write("commented.scene.json", commented);
        var result = AssetReferences.Rewrite(dir.Path, "data/d.data.json", "data/e.data.json", [file]);
        Assert.Empty(result.ChangedFiles);
        Assert.Equal(0, result.References);
        Assert.Contains(result.Warnings, w => w.Contains("comments"));
        Assert.Equal(commented, File.ReadAllText(file));
    }

    [Fact]
    public void Unreadable_and_foreign_files_are_left_alone()
    {
        using var dir = new TempDir();
        var broken = dir.Write("broken.scene.json", "{ not json");
        var array = dir.Write("array.json", "[1, 2]");
        var result = AssetReferences.Rewrite(dir.Path, "a", "b", [broken, array, Path.Combine(dir.Path, "missing.json")]);
        Assert.Empty(result.ChangedFiles);
        Assert.Contains(result.Warnings, w => w.Contains("missing.json"));
    }

    // ---------------------------------------------------------------- AssetServer.Rename

    private static (AssetServer Server, MemoryFileProvider Files) Server()
    {
        var files = new MemoryFileProvider(Path.Combine(Path.GetTempPath(), "yeti-rename-tests"));
        var server = new AssetServer(new AssetConfig { Root = files.Root, Files = files, HotReload = false });
        server.Register(new TextLoader());
        return (server, files);
    }

    /// <summary>Updates until nothing is loading; waits on the thread pool, never sleeps.</summary>
    internal static void Drain(AssetServer server)
    {
        var deadline = Environment.TickCount64 + 10_000;
        do
        {
            server.Update();
            Thread.Yield();
        } while (server.PendingCount > 0 && Environment.TickCount64 < deadline);
        server.Update();
        Assert.Equal(0, server.PendingCount);
    }

    [Fact]
    public void Rename_rekeys_files_and_folders_keeping_ids_references_and_versions()
    {
        var (server, files) = Server();
        using var owner = server;
        files.Write("dir/a.txt", "A").Write("dir/sub/b.txt", "B").Write("c.txt", "C");
        var a = server.LoadNow<TextAsset>("dir/a.txt");
        var b = server.LoadNow<TextAsset>("dir/sub/b.txt");
        server.TryGet<TextAsset>(a, out var asset);

        Assert.Equal(2, server.Rename("dir", "moved"));
        Assert.Equal(server.ResolvePath("moved/a.txt"), server.GetPath(a));
        Assert.Equal(server.ResolvePath("moved/sub/b.txt"), server.GetPath(b));
        Assert.True(server.TryGetId<TextAsset>("moved/a.txt", out var found) && found == a);
        Assert.False(server.TryGetId<TextAsset>("dir/a.txt", out _));
        Assert.True(server.TryGet<TextAsset>(a, out var same) && ReferenceEquals(asset, same));
        Assert.Equal(1, server.GetRefCount(a));

        server.LoadNow<TextAsset>("c.txt");
        Assert.Equal(1, server.Rename("c.txt", "d.txt"));
        Assert.Equal(0, server.Rename("nothing.txt", "else.txt"));
        Assert.Equal(0, server.Rename("d.txt", "d.txt"));
        Assert.Throws<ArgumentException>(() => server.Rename("yeti:x", "y.txt"));
    }

    [Fact]
    public void A_case_only_rename_rekeys()
    {
        var (server, files) = Server();
        using var owner = server;
        files.Write("lower.txt", "x");
        var id = server.LoadNow<TextAsset>("lower.txt");
        Assert.Equal(1, server.Rename("lower.txt", "Lower.txt"));
        Assert.EndsWith("/Lower.txt", server.GetPath(id), StringComparison.Ordinal);
    }

    [Fact]
    public void Rename_evicts_an_unused_or_failed_asset_at_the_target()
    {
        var (server, files) = Server();
        using var owner = server;
        files.Write("a.txt", "A").Write("b.txt", "B");
        var a = server.LoadNow<TextAsset>("a.txt");
        var unused = server.LoadNow<TextAsset>("b.txt");
        server.Release(unused);

        Assert.Equal(1, server.Rename("a.txt", "b.txt"));
        Assert.True(server.TryGetId<TextAsset>("b.txt", out var now) && now == a);
        Assert.Equal(LoadState.NotLoaded, server.GetState(unused));

        // A failed load (its file wasn't there) is in the way too, even with references.
        var failed = server.Load<TextAsset>("c.txt");
        Drain(server);
        Assert.Equal(LoadState.Failed, server.GetState(failed));
        Assert.Equal(1, server.Rename("b.txt", "c.txt"));
        Assert.True(server.TryGetId<TextAsset>("c.txt", out now) && now == a);
    }

    [Fact]
    public void Rename_onto_an_asset_in_use_throws_and_changes_nothing()
    {
        var (server, files) = Server();
        using var owner = server;
        files.Write("dir/a.txt", "A").Write("dir/b.txt", "B").Write("other/b.txt", "in use");
        var a = server.LoadNow<TextAsset>("dir/a.txt");
        var b = server.LoadNow<TextAsset>("dir/b.txt");
        var inUse = server.LoadNow<TextAsset>("other/b.txt");

        var e = Assert.Throws<InvalidOperationException>(() => server.Rename("dir", "other"));
        Assert.Contains("in use", e.Message);
        Assert.Equal(server.ResolvePath("dir/a.txt"), server.GetPath(a)); // not even the non-conflicting one moved
        Assert.Equal(server.ResolvePath("dir/b.txt"), server.GetPath(b));
        Assert.Equal(server.ResolvePath("other/b.txt"), server.GetPath(inUse));
        Assert.NotNull(server.CheckRename("dir", "other"));
        Assert.Null(server.CheckRename("dir", "fresh"));

        server.Pin(inUse);
        server.Release(inUse);
        Assert.Throws<InvalidOperationException>(() => server.Rename("dir", "other")); // pinned counts as in use
    }

    [Fact]
    public void Rename_moves_dependencies_so_hot_reload_still_follows_them()
    {
        var (server, files) = Server();
        using var owner = server;
        files.Write("main.txt", "main\ndep:part.txt").Write("part.txt", "p");
        var main = server.LoadNow<TextAsset>("main.txt");
        files.Move("part.txt", "piece.txt");
        server.Rename("part.txt", "piece.txt");
        Assert.Equal(1, server.ReloadFile("piece.txt"));
        Assert.Equal(0, server.ReloadFile("part.txt"));
        Drain(server);
        Assert.Equal(LoadState.Loaded, server.GetState(main));
    }
}
