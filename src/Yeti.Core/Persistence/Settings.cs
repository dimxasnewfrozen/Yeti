using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.Persistence;

/// <summary>
/// A game-defined settings object (volume, resolution, key bindings, ...) persisted as plain JSON in
/// <c>&lt;DataDirectory&gt;/settings.json</c>, next to the <c>saves</c> folder. Add it with
/// <see cref="PersistenceAppExtensions.AddSettings{T}"/>, which loads it at once, and get it from
/// <see cref="App.Resources"/>. Headless.
/// </summary>
/// <remarks>
/// <para>
/// Change <see cref="Value"/> in place, then call <see cref="Save"/> (or <see cref="NotifyChanged"/> to apply without
/// writing, e.g. while a slider moves). Both bump <see cref="Version"/> and raise <see cref="Changed"/>; systems that
/// apply settings (window, audio) can poll <see cref="Version"/> or subscribe.
/// </para>
/// <para>
/// The file is written atomically, with the options of <see cref="SaveGames.JsonOptions"/> (public fields, enums as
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
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Path = System.IO.Path.GetFullPath(path);
        _options = options ?? SaveGames.CreateJsonOptions();
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>The settings file.</summary>
    public string Path { get; }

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
        if (File.Exists(Path))
        {
            try
            {
                loaded = JsonSerializer.Deserialize<T>(File.ReadAllBytes(Path), _options);
                if (loaded == null) _log.LogWarning("Settings file {Path} is empty; using defaults", Path);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
                _log.LogWarning("Settings file {Path} could not be read ({Reason}); using defaults", Path, e.Message);
            }
        }
        Value = loaded ?? new T();
        NotifyChanged();
        return Value;
    }

    /// <summary>Writes <see cref="Value"/> to the file atomically, then raises <see cref="Changed"/>.</summary>
    /// <exception cref="IOException">The file couldn't be written.</exception>
    public void Save()
    {
        AtomicFile.Write(Path, JsonSerializer.SerializeToUtf8Bytes(Value, _options));
        NotifyChanged();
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
    /// Adds a <see cref="Settings{T}"/> resource stored in <see cref="SaveGames.DataDirectory"/>/<c>settings.json</c> and
    /// loads it now, so plugins added later can read it while building.
    /// </summary>
    public static App AddSettings<T>(this App app) where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Resources.Contains<Settings<T>>()) return app;
        var saves = app.Resources.Get<SaveGames>();
        var settings = new Settings<T>(System.IO.Path.Combine(saves.DataDirectory, "settings.json"), saves.JsonOptions, app.CreateLogger<Settings<T>>());
        settings.Load();
        app.Resources.Insert(settings);
        return app;
    }
}
