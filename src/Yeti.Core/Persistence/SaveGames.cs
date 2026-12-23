using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.Persistence;

/// <summary>A save slot, as listed by <see cref="SaveGames.List"/>.</summary>
/// <param name="Name">The slot name.</param>
/// <param name="SavedAt">When it was saved (from the save; the storage's write time if the save is unreadable).</param>
/// <param name="Version">The save's data version, or 0 if the file is unreadable.</param>
public readonly record struct SaveSlotInfo(string Name, DateTimeOffset SavedAt, int Version);

/// <summary>
/// Saves and loads typed game data as JSON in named slots. A resource added by <see cref="PersistencePlugin"/>;
/// headless.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where.</b> Slot <c>name</c> is stored under the key <c>saves/name.json</c> in <see cref="Storage"/>. By default
/// that is a <see cref="FileSaveStorage"/>, so the file <c>&lt;DataDirectory&gt;/saves/name.json</c>, where
/// <see cref="DataDirectory"/> comes from <see cref="AppConfig.DataDirectory"/>, by default
/// <c>ApplicationData/&lt;sanitised AppConfig.Name&gt;</c> (<c>%APPDATA%</c> on Windows, <c>~/.config</c> on Linux).
/// Folders are created on the first save. Set <see cref="AppConfig.SaveStorage"/> to keep saves elsewhere (cloud,
/// encrypted, a console's save API); versioning, migration and the envelope stay the same.
/// </para>
/// <para>
/// <b>Format.</b> An envelope around the game's object, serialized with System.Text.Json and <see cref="JsonOptions"/>
/// (public fields included, enums as strings):
/// <code>{ "version": 2, "savedAt": "2026-12-16T10:00:00+00:00", "game": "My Game", "data": { ... } }</code>
/// </para>
/// <para>
/// <b>Versions.</b> Set <see cref="Version"/> to the current version of your save data and bump it when its shape
/// changes. Loading an older save calls <see cref="Migrate"/> once with the file's version and its <c>data</c> node;
/// return the node upgraded to the current version (step through versions yourself). Without a hook, older data is
/// deserialized as it is. Saves from a newer version are refused.
/// </para>
/// <para>
/// <b>Safety.</b> Writes are atomic where the storage can manage it; with files, the save is written to
/// <c>name.json.tmp</c>, flushed, then moved over the old one, so a crash leaves either the old or the new save. Slot names are validated (<see cref="IsValidSlotName"/>), so no
/// name can reach outside the saves folder. Calls are synchronous I/O on the calling thread; save at checkpoints,
/// not every frame.
/// </para>
/// </remarks>
public sealed class SaveGames
{
    private const string Extension = ".json";
    private const string SlotFolder = "saves";
    private const int MaxSlotLength = 64;
    private static readonly string[] ReservedNames =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    private readonly ILogger _log;
    private int _version = 1;

    /// <summary>Creates the resource for a data folder. Games get it from <see cref="App.Resources"/> instead.</summary>
    /// <param name="dataDirectory">The folder that holds <c>saves/</c> and <c>settings.json</c>.</param>
    /// <param name="game">The game name written to each save (normally <see cref="AppConfig.Name"/>).</param>
    /// <param name="log">Where warnings go; <c>null</c> discards them.</param>
    public SaveGames(string dataDirectory, string game, ILogger? log = null)
        : this(new FileSaveStorage(dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory))), game, log)
    {
    }

    /// <summary>Creates the resource on any <see cref="ISaveStorage"/>. Games get it from <see cref="App.Resources"/> instead.</summary>
    /// <param name="storage">Where saves (and settings added with <see cref="PersistenceAppExtensions.AddSettings{T}(App)"/>) are kept.</param>
    /// <param name="game">The game name written to each save (normally <see cref="AppConfig.Name"/>).</param>
    /// <param name="log">Where warnings go; <c>null</c> discards them.</param>
    public SaveGames(ISaveStorage storage, string game, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        Storage = storage;
        DataDirectory = storage is FileSaveStorage files ? files.Root : "";
        SlotDirectory = DataDirectory.Length > 0 ? Path.Combine(DataDirectory, SlotFolder) : "";
        Game = game ?? "";
        _log = log ?? NullLogger.Instance;
        JsonOptions = CreateJsonOptions();
    }

    /// <summary>Where saves are kept (see <see cref="AppConfig.SaveStorage"/>).</summary>
    public ISaveStorage Storage { get; }

    /// <summary>
    /// The per-user data folder when <see cref="Storage"/> is a <see cref="FileSaveStorage"/> (its root): saves live
    /// in <see cref="SlotDirectory"/>, settings next to it. Empty for other storage.
    /// </summary>
    public string DataDirectory { get; }

    /// <summary>The folder holding the slot files, <c>DataDirectory/saves</c>; empty when <see cref="DataDirectory"/> is.</summary>
    public string SlotDirectory { get; }

    /// <summary>The game name written into each save. A save from another game still loads, with a warning.</summary>
    public string Game { get; }

    /// <summary>The current version of the game's save data, written into new saves. Starts at 1.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int Version
    {
        get => _version;
        set => _version = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Versions start at 1.");
    }

    /// <summary>
    /// Upgrades the <c>data</c> node of a save written by an older <see cref="Version"/>: called with the file's
    /// version and the node, returns the node in the current shape. Exceptions make the load fail with a warning.
    /// </summary>
    public Func<int, JsonNode, JsonNode>? Migrate { get; set; }

    /// <summary>The serializer options for save data and settings. Change them before the first save or load.</summary>
    public JsonSerializerOptions JsonOptions { get; }

    /// <summary>
    /// The default data folder for an app name: <c>&lt;root&gt;/&lt;sanitised name&gt;</c>, where the root is
    /// <c>%APPDATA%</c> on Windows, <c>~/Library/Application Support</c> on macOS (Apple's convention; .NET's
    /// <c>ApplicationData</c> there is <c>~/.config</c>), and <c>$XDG_CONFIG_HOME</c> or <c>~/.config</c> on Linux.
    /// </summary>
    /// <remarks>
    /// The environment variable <c>YETI_DATA</c>, when set, is the root instead: for tests that run the real game without touching
    /// a player's saves, or a game that runs from a USB stick.
    /// </remarks>
    public static string GetDefaultDataDirectory(string appName) =>
        Path.Combine(Environment.GetEnvironmentVariable("YETI_DATA") is { Length: > 0 } root ? root : DataRoot(OperatingSystem.IsMacOS(),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify)),
            SanitizeFolderName(appName));

    /// <summary>The folder data folders go in, from the OS and its special folders (testable on any OS).</summary>
    internal static string DataRoot(bool macOS, string? applicationData, string? home)
    {
        if (macOS && !string.IsNullOrEmpty(home)) return Path.Combine(home, "Library", "Application Support");
        return string.IsNullOrEmpty(applicationData) ? Path.Combine(AppContext.BaseDirectory, "data") : applicationData;
    }

    /// <summary>
    /// Whether <paramref name="slot"/> is a valid slot name: 1–64 characters of letters, digits, space, <c>-</c>,
    /// <c>_</c> and <c>.</c>, starting with a letter or digit, not ending with a space or dot, without <c>..</c>, and
    /// not a reserved device name (<c>CON</c>, <c>NUL</c>, <c>COM1</c>, ...).
    /// </summary>
    public static bool IsValidSlotName([NotNullWhen(true)] string? slot)
    {
        if (string.IsNullOrEmpty(slot) || slot.Length > MaxSlotLength) return false;
        if (!char.IsAsciiLetterOrDigit(slot[0]) || slot[^1] is ' ' or '.' || slot.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (var c in slot)
            if (!char.IsAsciiLetterOrDigit(c) && c is not (' ' or '-' or '_' or '.'))
                return false;
        var stem = slot.Split('.')[0].TrimEnd();
        foreach (var reserved in ReservedNames)
            if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// <summary>Writes <paramref name="data"/> to <paramref name="slot"/>, replacing it atomically.</summary>
    /// <exception cref="ArgumentException">The slot name is invalid.</exception>
    /// <exception cref="IOException">The save couldn't be written.</exception>
    /// <exception cref="NotSupportedException">System.Text.Json can't serialize <typeparamref name="T"/>.</exception>
    public void Save<T>(string slot, T data)
    {
        var key = GetSlotKey(slot);
        var envelope = new JsonObject
        {
            ["version"] = _version,
            ["savedAt"] = DateTimeOffset.UtcNow,
            ["game"] = Game,
            ["data"] = JsonSerializer.SerializeToNode(data, JsonOptions),
        };
        Storage.Write(key, Encoding.UTF8.GetBytes(envelope.ToJsonString(JsonOptions)));
    }

    /// <summary>
    /// Loads <paramref name="slot"/>, migrating it if it is older. Returns false if the slot doesn't exist, or (with a
    /// logged warning) if it is unreadable, corrupt, from a newer version, or fails to migrate.
    /// </summary>
    /// <exception cref="ArgumentException">The slot name is invalid.</exception>
    public bool TryLoad<T>(string slot, [NotNullWhen(true)] out T? data)
    {
        data = default;
        var key = GetSlotKey(slot);
        try
        {
            if (!Storage.TryRead(key, out var bytes)) return false;
            if (JsonNode.Parse(bytes) is not JsonObject envelope)
                return Warn(slot, "it is not a JSON object");
            var version = envelope["version"]?.GetValue<int>() ?? 0;
            var node = envelope["data"];
            if (version < 1 || node == null)
                return Warn(slot, "it has no version or data");
            if (version > _version)
                return Warn(slot, $"it was saved by a newer version ({version}; this game is at {_version})");
            var game = envelope["game"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(Game) && !string.IsNullOrEmpty(game) && game != Game)
                _log.LogWarning("Save slot {Slot} belongs to '{Other}', not '{Game}'; loading it anyway", slot, game, Game);
            if (version < _version && Migrate != null)
            {
                envelope.Remove("data"); // detach, so the hook may return it or a new node
                JsonNode? migrated;
                try
                {
                    migrated = Migrate(version, node);
                }
                catch (Exception e)
                {
                    // The game's hook can throw anything (a bad cast, a missing field): it's a failed load, not a crash.
                    return Warn(slot, $"its migration from version {version} threw {e.GetType().Name}: {e.Message}");
                }
                node = migrated ?? throw new InvalidDataException("The migration returned null.");
            }
            data = node.Deserialize<T>(JsonOptions);
            return data != null || Warn(slot, "its data is null");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException
                                      or InvalidDataException or IOException or UnauthorizedAccessException
                                      or NotSupportedException or ArgumentException)
        {
            data = default;
            return Warn(slot, e.Message);
        }
    }

    /// <summary>Whether the slot has a save.</summary>
    /// <exception cref="ArgumentException">The slot name is invalid.</exception>
    public bool Exists(string slot) => Storage.Exists(GetSlotKey(slot));

    /// <summary>Deletes the slot's save. Returns false if there was none.</summary>
    /// <exception cref="ArgumentException">The slot name is invalid.</exception>
    public bool Delete(string slot) => Storage.Delete(GetSlotKey(slot));

    /// <summary>Lists the saved slots, most recent first. Reads each save's header; call it for menus, not per frame.</summary>
    public IReadOnlyList<SaveSlotInfo> List()
    {
        var slots = new List<SaveSlotInfo>();
        foreach (var key in Storage.List(SlotFolder))
        {
            if (!key.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) continue;
            var file = key[(key.LastIndexOf('/') + 1)..];
            var name = file[..^Extension.Length];
            if (!IsValidSlotName(name)) continue;
            var savedAt = Storage.GetLastWriteTime(key) ?? DateTimeOffset.MinValue;
            var version = 0;
            try
            {
                if (!Storage.TryRead(key, out var bytes)) continue; // deleted meanwhile
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                if (root.TryGetProperty("savedAt", out var at) && at.TryGetDateTimeOffset(out var parsed)) savedAt = parsed;
                if (root.TryGetProperty("version", out var v) && v.TryGetInt32(out var parsedVersion)) version = parsedVersion;
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Listed with its file time; TryLoad reports the problem.
            }
            slots.Add(new SaveSlotInfo(name, savedAt, version));
        }
        slots.Sort(static (a, b) => b.SavedAt.CompareTo(a.SavedAt));
        return slots;
    }

    /// <summary>
    /// The file a slot is stored in, when <see cref="Storage"/> is a <see cref="FileSaveStorage"/>; otherwise its
    /// storage key (<see cref="GetSlotKey"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The slot name is invalid.</exception>
    public string GetSlotPath(string slot)
    {
        var key = GetSlotKey(slot);
        return Storage is FileSaveStorage files ? files.GetPath(key) : key;
    }

    /// <summary>The <see cref="Storage"/> key a slot is stored under: <c>saves/&lt;slot&gt;.json</c>.</summary>
    /// <exception cref="ArgumentException">The slot name is invalid.</exception>
    public string GetSlotKey(string slot)
    {
        if (!IsValidSlotName(slot))
            throw new ArgumentException($"'{slot}' is not a valid save slot name (letters, digits, space, '-', '_' and '.', at most {MaxSlotLength}).", nameof(slot));
        return SlotFolder + "/" + slot + Extension;
    }

    private bool Warn(string slot, string reason)
    {
        _log.LogWarning("Could not load save slot {Slot}: {Reason}", slot, reason);
        return false;
    }

    internal static JsonSerializerOptions CreateJsonOptions() => new()
    {
        IncludeFields = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Turns an app name into a safe folder name: unsafe characters become <c>_</c>.</summary>
    internal static string SanitizeFolderName(string? name)
    {
        var builder = new StringBuilder();
        foreach (var c in (name ?? "").Trim())
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' ? c : '_');
        var result = builder.ToString().Trim(' ', '.');
        return result.Length == 0 || result.Contains("..", StringComparison.Ordinal) ? "Yeti App" : result;
    }
}

/// <summary>Writes files so a crash leaves either the old or the new content.</summary>
internal static class AtomicFile
{
    public const string TempSuffix = ".tmp";

    public static void Write(string path, ReadOnlySpan<byte> bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + TempSuffix;
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}

/// <summary>
/// Adds the <see cref="SaveGames"/> resource on <see cref="AppConfig.SaveStorage"/>, or by default on files in
/// <see cref="AppConfig.DataDirectory"/> (or the default per-user folder). <see cref="App"/> adds it automatically
/// (<see cref="DefaultPlugins.Persistence"/>); it is headless and touches storage only when a game saves or loads.
/// It also inserts the no-op platform services (<see cref="Platform.NoAchievements"/>, <see cref="Platform.NoRichPresence"/>)
/// that a platform plugin such as <c>Yeti.Steam</c> replaces.
/// </summary>
public sealed class PersistencePlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        app.Resources.GetOrInsert(() => new SaveGames(
            app.Config.SaveStorage ?? new FileSaveStorage(app.Config.DataDirectory ?? SaveGames.GetDefaultDataDirectory(app.Config.Name)),
            app.Config.Name,
            app.CreateLogger<SaveGames>()));
        app.Resources.GetOrInsert<Platform.IAchievements>(() => new Platform.NoAchievements(app.CreateLogger<Platform.NoAchievements>()));
        app.Resources.GetOrInsert<Platform.IRichPresence>(() => new Platform.NoRichPresence(app.CreateLogger<Platform.NoRichPresence>()));
    }
}
