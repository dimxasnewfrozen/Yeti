using System.Text;
using System.Text.Json.Nodes;
using Yeti.Persistence;
using Yeti.Testing;
using Yeti.Tests.Assets;

namespace Yeti.Tests.Persistence;

public sealed class SaveV2 { public string? Name; public int Level; }
public sealed class Prefs { public float Volume = 0.8f; public string Language = "en"; public int Added = 5; }

/// <summary>Save games, settings and save storage (D-027, D-028, D-038).</summary>
public class PersistenceTests
{
    // ---------------------------------------------------------------- FileSaveStorage

    [Fact]
    public void File_storage_writes_reads_lists_and_deletes()
    {
        using var dir = new TempDir();
        var storage = new FileSaveStorage(dir.Path);
        Assert.False(storage.TryRead("saves/a.json", out _));
        Assert.Empty(storage.List("saves"));

        storage.Write("saves/a.json", "one"u8);
        storage.Write("saves/b.json", "two"u8);
        storage.Write("top.json", "t"u8);
        File.WriteAllText(Path.Combine(dir.Path, "saves", "c.json.tmp"), "left over by a crash");

        Assert.True(storage.TryRead("saves/a.json", out var data));
        Assert.Equal("one", Encoding.UTF8.GetString(data));
        Assert.Equal(["saves/a.json", "saves/b.json"], storage.List("saves").Order(StringComparer.Ordinal));
        Assert.Equal(["top.json"], storage.List(""));
        Assert.NotNull(storage.GetLastWriteTime("saves/a.json"));
        Assert.Null(storage.GetLastWriteTime("saves/none.json"));

        storage.Write("saves/a.json", "replaced"u8);
        Assert.True(storage.TryRead("saves/a.json", out data));
        Assert.Equal("replaced", Encoding.UTF8.GetString(data));
        Assert.False(File.Exists(Path.Combine(dir.Path, "saves", "a.json.tmp")));

        Assert.True(storage.Delete("saves/a.json"));
        Assert.False(storage.Delete("saves/a.json"));
        Assert.False(storage.Exists("saves/a.json"));
    }

    [Fact]
    public void A_failed_write_keeps_the_old_value_and_leaves_no_temp_file()
    {
        using var dir = new TempDir();
        var storage = new FileSaveStorage(dir.Path);
        storage.Write("slot.json", "old"u8);
        // The temp file's name is taken by a folder, so the write fails before the old file is touched.
        Directory.CreateDirectory(Path.Combine(dir.Path, "slot.json.tmp"));
        Assert.ThrowsAny<IOException>(() => storage.Write("slot.json", "new"u8));
        Assert.True(storage.TryRead("slot.json", out var data));
        Assert.Equal("old", Encoding.UTF8.GetString(data));
    }

    [Theory]
    [InlineData("../escape.json")]
    [InlineData("saves/../../escape.json")]
    [InlineData("..")]
    [InlineData("")]
    public void Keys_that_reach_outside_the_root_are_refused(string key)
    {
        using var dir = new TempDir();
        var storage = new FileSaveStorage(Path.Combine(dir.Path, "data"));
        Assert.ThrowsAny<ArgumentException>(() => storage.GetPath(key));
    }

    [Fact]
    public void Key_escapes_follow_each_os_path_rules()
    {
        using var dir = new TempDir();
        var root = Path.Combine(dir.Path, "data");
        var storage = new FileSaveStorage(root);
        Assert.Throws<ArgumentException>(() => storage.GetPath("/abs.json"));
        Assert.Throws<ArgumentException>(() => storage.GetPath(Path.Combine(dir.Path, "abs.json")));
        // A sibling folder that only differs in case is the same folder where paths ignore case, another one on Linux.
        var sibling = "../DATA/x.json";
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            Assert.StartsWith(root, storage.GetPath(sibling), StringComparison.OrdinalIgnoreCase);
        else
            Assert.Throws<ArgumentException>(() => storage.GetPath(sibling));
        // Sibling folders that share the root's name as a prefix are outside it.
        Assert.Throws<ArgumentException>(() => storage.GetPath("../data2/x.json"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<ArgumentException>(() => storage.GetPath(@"C:\x.json"));
            Assert.Throws<ArgumentException>(() => storage.GetPath(@"\\server\share\x.json"));
            Assert.Throws<ArgumentException>(() => storage.GetPath(@"saves\..\..\x.json"));
        }
        else
        {
            // A backslash is an ordinary file name character on Linux and macOS: inside the root.
            Assert.StartsWith(root, storage.GetPath(@"..\x.json"), StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------- SaveGames

    [Theory]
    [InlineData("slot1", true)]
    [InlineData("My Save-2_b.v", true)]
    [InlineData("", false)]
    [InlineData(" lead", false)]
    [InlineData("trail.", false)]
    [InlineData("trail ", false)]
    [InlineData("a..b", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("CON", false)]
    [InlineData("nul.txt", false)]
    [InlineData("com1", false)]
    [InlineData("ok:no", false)]
    public void Slot_names_are_validated(string name, bool valid)
    {
        Assert.Equal(valid, SaveGames.IsValidSlotName(name));
        var saves = new SaveGames(new MemorySaveStorage(), "Game");
        if (!valid) Assert.Throws<ArgumentException>(() => saves.Save(name, 1));
        Assert.False(SaveGames.IsValidSlotName(new string('a', 65)));
    }

    [Fact]
    public void Older_saves_are_migrated_once_and_newer_ones_refused()
    {
        var storage = new MemorySaveStorage();
        var log = new ListLogger();
        storage.SetText("saves/old.json", """{ "version": 1, "savedAt": "2026-01-01T00:00:00+00:00", "game": "Game", "data": { "Title": "hero", "Level": 3 } }""");
        storage.SetText("saves/future.json", """{ "version": 9, "game": "Game", "data": {} }""");
        var saves = new SaveGames(storage, "Game", log) { Version = 2 };
        var calls = 0;
        saves.Migrate = (version, node) =>
        {
            calls++;
            Assert.Equal(1, version);
            return new JsonObject { ["Name"] = node["Title"]!.GetValue<string>(), ["Level"] = node["Level"]!.GetValue<int>() };
        };

        Assert.True(saves.TryLoad<SaveV2>("old", out var loaded));
        Assert.Equal(("hero", 3), (loaded.Name, loaded.Level));
        Assert.Equal(1, calls);
        Assert.False(saves.TryLoad<SaveV2>("future", out _));
        Assert.Contains(log.Warnings, w => w.Contains("newer"));

        // Saving writes the current version; loading it back doesn't migrate.
        saves.Save("old", loaded);
        Assert.Contains("\"version\": 2", storage.GetText("saves/old.json"));
        Assert.True(saves.TryLoad<SaveV2>("old", out _));
        Assert.Equal(1, calls);
        Assert.Throws<ArgumentOutOfRangeException>(() => saves.Version = 0);
    }

    [Fact]
    public void Corrupt_saves_and_failing_migrations_fail_the_load_with_a_warning()
    {
        var storage = new MemorySaveStorage();
        var log = new ListLogger();
        var saves = new SaveGames(storage, "Game", log) { Version = 2 };
        storage.SetText("saves/garbage.json", "{ not json");
        storage.SetText("saves/array.json", "[1]");
        storage.SetText("saves/noversion.json", """{ "data": {} }""");
        storage.SetText("saves/throws.json", """{ "version": 1, "data": {} }""");
        storage.SetText("saves/other.json", """{ "version": 2, "game": "Other", "data": { "Level": 4 } }""");
        saves.Migrate = (_, _) => throw new InvalidCastException("bad");

        Assert.False(saves.TryLoad<SaveV2>("garbage", out _));
        Assert.False(saves.TryLoad<SaveV2>("array", out _));
        Assert.False(saves.TryLoad<SaveV2>("noversion", out _));
        Assert.False(saves.TryLoad<SaveV2>("throws", out _));
        Assert.Contains(log.Warnings, w => w.Contains("InvalidCastException"));
        Assert.False(saves.TryLoad<SaveV2>("missing", out _));

        saves.Migrate = (_, _) => null!;
        Assert.False(saves.TryLoad<SaveV2>("throws", out _));

        Assert.True(saves.TryLoad<SaveV2>("other", out var other)); // another game's save loads, with a warning
        Assert.Equal(4, other.Level);
        Assert.Contains(log.Warnings, w => w.Contains("Other"));
    }

    [Fact]
    public void Slots_list_newest_first_and_unreadable_ones_fall_back_to_the_write_time()
    {
        var storage = new MemorySaveStorage();
        var saves = new SaveGames(storage, "Game");
        storage.SetText("saves/a.json", """{ "version": 1, "savedAt": "2026-03-01T00:00:00+00:00", "data": {} }""");
        storage.SetText("saves/b.json", """{ "version": 3, "savedAt": "2026-05-01T00:00:00+00:00", "data": {} }""");
        storage.SetText("saves/broken.json", "{");
        storage.SetText("saves/bad name!.json", "{}");
        storage.SetText("saves/notes.txt", "x");

        var list = saves.List();
        Assert.Equal(["b", "a", "broken"], list.Select(s => s.Name));
        Assert.Equal(3, list[0].Version);
        Assert.Equal(0, list[2].Version);
        Assert.Equal(storage.GetLastWriteTime("saves/broken.json"), list[2].SavedAt);

        Assert.True(saves.Delete("a"));
        Assert.False(saves.Exists("a"));
        Assert.Equal("saves/b.json", saves.GetSlotKey("b"));
        Assert.Equal("saves/b.json", saves.GetSlotPath("b")); // not a file storage: the key
    }

    [Fact]
    public void The_default_storage_is_atomic_files_in_the_data_directory()
    {
        using var dir = new TempDir();
        var app = new App(new AppConfig { DataDirectory = dir.Path, DefaultPlugins = DefaultPlugins.Persistence });
        var saves = app.Resources.Get<SaveGames>();
        Assert.IsType<FileSaveStorage>(saves.Storage);
        saves.Save("one", new SaveV2 { Level = 2 });
        Assert.True(File.Exists(Path.Combine(dir.Path, "saves", "one.json")));
        Assert.Equal(Path.Combine(dir.Path, "saves", "one.json"), saves.GetSlotPath("one"));
        Assert.Empty(Directory.GetFiles(Path.Combine(dir.Path, "saves"), "*.tmp"));
        Assert.Equal(Path.Combine(dir.Path, "saves"), saves.SlotDirectory);
    }

    [Fact]
    public void A_failing_storage_surfaces_as_IOException()
    {
        var storage = new MemorySaveStorage { FailWrites = true };
        var saves = new SaveGames(storage, "Game");
        Assert.Throws<IOException>(() => saves.Save("a", 1));
        Assert.False(saves.Exists("a"));
    }

    // ---------------------------------------------------------------- Settings

    [Fact]
    public void Settings_load_defaults_save_and_survive_corruption()
    {
        var storage = new MemorySaveStorage();
        var log = new ListLogger();
        var settings = new Settings<Prefs>(storage, "settings.json", log: log);
        var changes = 0;
        settings.Changed += _ => changes++;

        Assert.Equal(0.8f, settings.Load().Volume); // no file: defaults
        settings.Value.Volume = 0.3f;
        settings.Save();
        Assert.Equal(2, settings.Version);
        Assert.Equal(2, changes);
        Assert.DoesNotContain("\"version\"", storage.GetText("settings.json")); // no envelope: players may edit it

        // An older file without the new field keeps the field's default.
        storage.SetText("settings.json", """{ "Volume": 0.5, "Language": "fr" }""");
        settings.Load();
        Assert.Equal((0.5f, "fr", 5), (settings.Value.Volume, settings.Value.Language, settings.Value.Added));

        storage.SetText("settings.json", "{ corrupt");
        Assert.Equal(0.8f, settings.Load().Volume);
        Assert.Contains(log.Warnings, w => w.Contains("settings.json"));

        settings.Value.Volume = 1;
        settings.Reset();
        Assert.Equal(0.8f, settings.Value.Volume);
    }

    [Fact]
    public void Settings_by_path_use_file_storage()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "prefs.json");
        var settings = new Settings<Prefs>(path);
        Assert.Equal(path, settings.Path);
        settings.Save();
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AddSettings_without_persistence_explains_the_fix()
    {
        var app = new App(new AppConfig { DefaultPlugins = DefaultPlugins.None });
        var e = Assert.Throws<InvalidOperationException>(() => app.AddSettings<Prefs>());
        Assert.Contains("DefaultPlugins.Persistence", e.Message);
    }
}
