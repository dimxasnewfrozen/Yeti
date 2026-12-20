using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Yeti.Persistence;

namespace Yeti.Steam;

/// <summary>
/// Cloud saves through Steam Remote Storage (docs/design/shipping-essentials.md 5.3), as an <see cref="ISaveStorage"/>
/// that wraps a local one. Set it as <see cref="AppConfig.SaveStorage"/> and add <see cref="SteamPlugin"/>; until
/// Steam is available (and whenever it isn't) it behaves exactly as its inner storage.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Writes</b> go to the local storage first, then to Steam Cloud for the keys <see cref="CloudKeyFilter"/> accepts.
/// When Steam refuses (the app's quota is full), <see cref="Write"/> throws <see cref="IOException"/> after the local
/// write has succeeded.</item>
/// <item><b>Reads</b> prefer the local copy. When Steam connects, cloud files that are newer than the local ones (or
/// missing locally) are copied down once, so a save made on another machine wins.</item>
/// <item><b>Deletes</b> remove both copies; <see cref="List"/> merges them.</item>
/// </list>
/// Games that need no API control can use Steam Auto-Cloud instead (configured on the partner site, no code).
/// </remarks>
public sealed class SteamCloudStorage : ISaveStorage
{
    private ISteamApi? _api;

    /// <summary>Wraps <paramref name="local"/>.</summary>
    /// <param name="local">The local storage, usually a <see cref="FileSaveStorage"/> on the data directory.</param>
    /// <param name="cloudKeyFilter">Which keys go to the cloud; null uses <see cref="DefaultCloudKeyFilter"/>.</param>
    public SteamCloudStorage(ISaveStorage local, Func<string, bool>? cloudKeyFilter = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        Local = local;
        CloudKeyFilter = cloudKeyFilter ?? DefaultCloudKeyFilter;
    }

    /// <summary>The local storage every value is kept in.</summary>
    public ISaveStorage Local { get; }

    /// <summary>Which keys are also stored in Steam Cloud.</summary>
    public Func<string, bool> CloudKeyFilter { get; }

    /// <summary>Whether Steam Cloud is connected (Steam is available and cloud is on for the account and the app).</summary>
    public bool IsCloudActive => _api is not null;

    /// <summary>
    /// The default filter: saves (<c>saves/</c>), input bindings (<c>settings/input/</c>) and audio settings
    /// (<c>settings/audio.json</c>) follow the player; graphics settings describe the machine and stay local.
    /// </summary>
    public static bool DefaultCloudKeyFilter(string key) =>
        key.StartsWith("saves/", StringComparison.Ordinal)
        || key.StartsWith("settings/input/", StringComparison.Ordinal)
        || key == "settings/audio.json";

    /// <summary>Connects to Steam (called by <see cref="SteamPlugin"/>), and copies newer cloud files down.</summary>
    internal void Attach(ISteamApi api, ILogger? log = null)
    {
        if (!api.IsCloudEnabled())
        {
            log?.LogInformation("Steam Cloud is off for this account or app; saves stay local");
            return;
        }
        _api = api;
        var count = api.GetFileCount();
        for (var i = 0; i < count; i++)
        {
            var name = api.GetFileName(i);
            if (string.IsNullOrEmpty(name) || !CloudKeyFilter(name) || !IsSafeKey(name)) continue;
            var cloudTime = DateTimeOffset.FromUnixTimeSeconds(Math.Max(0, api.GetFileTimestamp(name)));
            var localTime = Local.Exists(name) ? Local.GetLastWriteTime(name) : null;
            if (localTime is { } t && t >= cloudTime) continue;
            if (api.FileRead(name) is { } data)
            {
                Local.Write(name, data);
                log?.LogInformation("Steam Cloud: {Key} is newer in the cloud; copied down", name);
            }
        }
    }

    // Cloud names are untrusted text: only relative keys without '..' or backslashes reach the local storage.
    private static bool IsSafeKey(string key) =>
        !key.StartsWith('/') && !key.Contains('\\') && !key.Contains(':') && !key.Split('/').Contains("..");

    /// <inheritdoc/>
    public bool Exists(string key) => Local.Exists(key) || (_api is not null && CloudKeyFilter(key) && _api.FileExists(key));

    /// <inheritdoc/>
    public bool TryRead(string key, [NotNullWhen(true)] out byte[]? data)
    {
        if (Local.TryRead(key, out data)) return true;
        if (_api is null || !CloudKeyFilter(key)) return false;
        data = _api.FileRead(key);
        if (data is null) return false;
        Local.Write(key, data);
        return true;
    }

    /// <inheritdoc/>
    public void Write(string key, ReadOnlySpan<byte> data)
    {
        Local.Write(key, data);
        if (_api is null || !CloudKeyFilter(key)) return;
        if (!_api.FileWrite(key, data))
            throw new IOException($"Steam Cloud refused '{key}' ({data.Length} bytes), probably over the app's cloud quota; the local copy was saved.");
    }

    /// <inheritdoc/>
    public bool Delete(string key)
    {
        var local = Local.Delete(key);
        var cloud = _api is not null && CloudKeyFilter(key) && _api.FileExists(key) && _api.FileDelete(key);
        return local || cloud;
    }

    /// <inheritdoc/>
    public IEnumerable<string> List(string folder)
    {
        var keys = new SortedSet<string>(Local.List(folder), StringComparer.Ordinal);
        if (_api is null) return keys;
        var prefix = string.IsNullOrEmpty(folder) ? "" : folder.TrimEnd('/') + "/";
        var count = _api.GetFileCount();
        for (var i = 0; i < count; i++)
        {
            var name = _api.GetFileName(i);
            if (name is null || !name.StartsWith(prefix, StringComparison.Ordinal) || name.AsSpan(prefix.Length).Contains('/')) continue;
            if (CloudKeyFilter(name) && IsSafeKey(name)) keys.Add(name);
        }
        return keys;
    }

    /// <inheritdoc/>
    public DateTimeOffset? GetLastWriteTime(string key) => Local.GetLastWriteTime(key);
}
