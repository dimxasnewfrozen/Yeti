using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.Persistence;

/// <summary>
/// A game-defined settings object (volume, resolution, key bindings, ...) persisted as plain JSON under the key
/// <c>settings.json</c> of the <see cref="SaveGames.Storage"/>: by default the file
/// <c>&lt;DataDirectory&gt;/settings.json</c>, next to the <c>saves</c> folder. Add it with
/// <see cref="PersistenceAppExtensions.AddSettings{T}(App)"/>, which loads it at once, and get it from
/// <see cref="App.Resources"/>. Headless.
/// </summary>
/// <remarks>
/// <para>
/// Change <see cref="Value"/> in place, then call <see cref="Save"/> (or <see cref="NotifyChanged"/> to apply without
/// writing, e.g. while a slider moves). Both bump <see cref="Version"/> and raise <see cref="Changed"/>; systems that
/// apply settings (window, audio) can poll <see cref="Version"/> or subscribe.
/// </para>
/// <para>
/// The value is written atomically (where the storage can), with the options of <see cref="SaveGames.JsonOptions"/> (public fields, enums as
/// strings), and has no envelope so players can edit it. New fields added to <typeparamref name="T"/> keep their
/// defaults when an older file is loaded.
/// </para>
/// </remarks>
/// <typeparam name="T">The settings class; its parameterless constructor gives the defaults.</typeparam>
public sealed class Settings<T> where T : class, new()
{
    private readonly JsonSerializerOptions _options;
    private readonly ILogger _log;

    /// <summary>Creates settings stored at <paramref name="path"/>, holding defaults until <see cref="Load"/>.</summary>
    /// <param name="path">The JSON file.</param>
    /// <param name="options">Serializer options; <c>null</c> uses the same defaults as <see cref="SaveGames"/>.</param>
    /// <param name="log">Where warnings go; <c>null</c> discards them.</param>
    public Settings(string path, JsonSerializerOptions? options = null, ILogger? log = null)
        : this(FileStorageFor(path, out var key), key, options, log)
    {
    }

    /// <summary>Creates settings stored under <paramref name="key"/> in <paramref name="storage"/>, holding defaults until <see cref="Load"/>.</summary>
    /// <param name="storage">Where the settings are kept (e.g. <see cref="SaveGames.Storage"/>).</param>
    /// <param name="key">The storage key, e.g. <c>settings.json</c>.</param>
    /// <param name="options">Serializer options; <c>null</c> uses the same defaults as <see cref="SaveGames"/>.</param>
    /// <param name="log">Where warnings go; <c>null</c> discards them.</param>
    public Settings(ISaveStorage storage, string key, JsonSerializerOptions? options = null, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentException.ThrowIfNullOrEmpty(key);
        Storage = storage;
        Key = key;
        Path = storage is FileSaveStorage files ? files.GetPath(key) : key;
        _options = options ?? SaveGames.CreateJsonOptions();
        _log = log ?? NullLogger.Instance;
    }

    private static FileSaveStorage FileStorageFor(string path, out string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = System.IO.Path.GetFullPath(path);
        key = System.IO.Path.GetFileName(full);
        return new FileSaveStorage(System.IO.Path.GetDirectoryName(full)!);
    }

    /// <summary>The settings file for file storage (<see cref="FileSaveStorage"/>); otherwise the same as <see cref="Key"/>.</summary>
    public string Path { get; }

    /// <summary>Where the settings are kept.</summary>
    public ISaveStorage Storage { get; }

    /// <summary>The key the settings are stored under in <see cref="Storage"/>.</summary>
    public string Key { get; }

    /// <summary>
    /// Whether <see cref="Save"/> writes only the values that differ from the defaults (a new <typeparamref name="T"/>),
    /// so a player's file holds just what they changed and a game that ships new defaults reaches every value the player
    /// never touched. Objects and dictionaries are compared member by member; lists and other values as a whole.
    /// <see cref="Load"/> lays the file over the defaults either way. Default false (the whole value is written).
    /// </summary>
    public bool ChangesOnly { get; init; }

    /// <summary>The current settings. Change fields in place, then <see cref="Save"/> or <see cref="NotifyChanged"/>.</summary>
    public T Value { get; private set; } = new();

    /// <summary>Bumped by every <see cref="Load"/>, <see cref="Save"/>, <see cref="Reset"/> and <see cref="NotifyChanged"/>.</summary>
    public int Version { get; private set; }

    /// <summary>Raised with the new value after <see cref="Version"/> changes.</summary>
    public event Action<T>? Changed;

    /// <summary>
    /// Reads the file into <see cref="Value"/> and returns it. A missing file gives the defaults; an unreadable or corrupt
    /// one gives the defaults with a logged warning (the file is left alone until the next <see cref="Save"/>).
    /// </summary>
    public T Load()
    {
        T? loaded = null;
        try
        {
            if (Storage.TryRead(Key, out var bytes))
            {
                loaded = ChangesOnly ? LoadOverDefaults(bytes) : JsonSerializer.Deserialize<T>(bytes, _options);
                if (loaded == null) _log.LogWarning("Settings file {Path} is empty; using defaults", Path);
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            _log.LogWarning("Settings file {Path} could not be read ({Reason}); using defaults", Path, e.Message);
        }
        Value = loaded ?? new T();
        NotifyChanged();
        return Value;
    }

    /// <summary>Writes <see cref="Value"/> to <see cref="Storage"/> (atomically where it can), then raises <see cref="Changed"/>.</summary>
    /// <exception cref="IOException">The settings couldn't be written.</exception>
    public void Save()
    {
        Storage.Write(Key, Serialize());
        NotifyChanged();
    }

    /// <summary>The bytes <see cref="Save"/> writes: the whole value, or with <see cref="ChangesOnly"/> only what differs from the defaults.</summary>
    public byte[] Serialize()
    {
        if (!ChangesOnly) return JsonSerializer.SerializeToUtf8Bytes(Value, _options);
        var current = JsonSerializer.SerializeToNode(Value, _options) ?? new JsonObject();
        var defaults = JsonSerializer.SerializeToNode(new T(), _options);
        var diff = current is JsonObject c && defaults is JsonObject d ? Diff(c, d) : current;
        return JsonSerializer.SerializeToUtf8Bytes(diff, _options);
    }

    /// <summary>Whether <see cref="Value"/> differs from the defaults (a new <typeparamref name="T"/>).</summary>
    public bool IsDefault
    {
        get
        {
            var current = JsonSerializer.SerializeToNode(Value, _options);
            var defaults = JsonSerializer.SerializeToNode(new T(), _options);
            return JsonNode.DeepEquals(current, defaults);
        }
    }

    private T? LoadOverDefaults(byte[] bytes)
    {
        var file = JsonNode.Parse(bytes);
        if (file is not JsonObject changes) return file == null ? null : file.Deserialize<T>(_options);
        var merged = JsonSerializer.SerializeToNode(new T(), _options) as JsonObject ?? new JsonObject();
        Merge(merged, changes);
        return merged.Deserialize<T>(_options);
    }

    /// <summary>The members of <paramref name="current"/> that differ from <paramref name="defaults"/>, recursing into objects.</summary>
    private static JsonObject Diff(JsonObject current, JsonObject defaults)
    {
        var result = new JsonObject();
        foreach (var (name, value) in current)
        {
            if (!defaults.TryGetPropertyValue(name, out var d)) result[name] = value?.DeepClone();
            else if (value is JsonObject vo && d is JsonObject dobj)
            {
                var sub = Diff(vo, dobj);
                if (sub.Count > 0) result[name] = sub;
            }
            else if (!JsonNode.DeepEquals(value, d)) result[name] = value?.DeepClone();
        }
        return result;
    }

    /// <summary>Lays <paramref name="changes"/> over <paramref name="target"/>, recursing into objects.</summary>
    private static void Merge(JsonObject target, JsonObject changes)
    {
        foreach (var (name, value) in changes)
        {
            if (value is JsonObject vo && target[name] is JsonObject to) Merge(to, vo);
            else target[name] = value?.DeepClone();
        }
    }

    /// <summary>Replaces <see cref="Value"/> with the defaults (not saved) and raises <see cref="Changed"/>.</summary>
    public void Reset()
    {
        Value = new T();
        NotifyChanged();
    }

    /// <summary>Bumps <see cref="Version"/> and raises <see cref="Changed"/> without writing the file.</summary>
    public void NotifyChanged()
    {
        Version++;
        Changed?.Invoke(Value);
    }
}

/// <summary>Fluent <see cref="App"/> setup for persistence.</summary>
public static class PersistenceAppExtensions
{
    /// <summary>
    /// Adds a <see cref="Settings{T}"/> resource stored under the key <c>settings.json</c> of
    /// <see cref="SaveGames.Storage"/> (by default <see cref="SaveGames.DataDirectory"/>/<c>settings.json</c>) and loads
    /// it now, so plugins added later can read it while building.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no <see cref="SaveGames"/> resource (<see cref="DefaultPlugins.Persistence"/> was left out); the message says how to fix it.</exception>
    public static App AddSettings<T>(this App app) where T : class, new() => app.AddSettings<T>("settings.json");

    /// <summary>
    /// Adds a <see cref="Settings{T}"/> resource stored under <paramref name="key"/> of <see cref="SaveGames.Storage"/>
    /// (for example <c>settings/graphics.json</c>, so several settings types never overwrite each other) and loads it
    /// now. With <paramref name="changesOnly"/> it saves only what differs from the defaults
    /// (<see cref="Settings{T}.ChangesOnly"/>). Does nothing if the resource already exists.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no <see cref="SaveGames"/> resource (<see cref="DefaultPlugins.Persistence"/> was left out); the message says how to fix it.</exception>
    public static App AddSettings<T>(this App app, string key, bool changesOnly = false) where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (app.Resources.Contains<Settings<T>>()) return app;
        var saves = app.Resources.Require<SaveGames>($"AddSettings<{typeof(T).Name}>",
            "Keep DefaultPlugins.Persistence, or add PersistencePlugin (or a plugin that inserts a SaveGames resource) before AddSettings.");
        var settings = new Settings<T>(saves.Storage, key, saves.JsonOptions, app.CreateLogger<Settings<T>>()) { ChangesOnly = changesOnly };
        settings.Load();
        app.Resources.Insert(settings);
        return app;
    }
}
