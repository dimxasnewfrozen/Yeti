using System.Diagnostics.CodeAnalysis;

namespace Yeti.Persistence;

/// <summary>
/// Where <see cref="SaveGames"/> and <see cref="Settings{T}"/> keep their bytes: local files by default
/// (<see cref="FileSaveStorage"/>), or a game's own backend (cloud saves, encrypted files, a console's save API, memory
/// for tests). Set it with <see cref="AppConfig.SaveStorage"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Keys</b> are relative, <c>/</c>-separated names such as <c>saves/slot1.json</c> and <c>settings.json</c>. Callers
/// pass only names built from validated parts (<see cref="SaveGames.IsValidSlotName"/>), so a backend may map them to
/// file names directly.
/// </para>
/// <para>
/// <b>Writes</b> should be atomic where the backend can manage it: a failed or interrupted write leaves the old value
/// or the new one, never a mix. Calls are synchronous and made from the main thread at checkpoints; a backend with slow
/// I/O can cache, and sync in the background.
/// </para>
/// </remarks>
public interface ISaveStorage
{
    /// <summary>Whether a value is stored under <paramref name="key"/>.</summary>
    bool Exists(string key);

    /// <summary>Reads the value stored under <paramref name="key"/>; false if there is none.</summary>
    /// <exception cref="IOException">The value exists but couldn't be read.</exception>
    bool TryRead(string key, [NotNullWhen(true)] out byte[]? data);

    /// <summary>Stores <paramref name="data"/> under <paramref name="key"/>, replacing any old value, atomically where possible.</summary>
    /// <exception cref="IOException">The value couldn't be written.</exception>
    void Write(string key, ReadOnlySpan<byte> data);

    /// <summary>Removes the value under <paramref name="key"/>; false if there was none.</summary>
    bool Delete(string key);

    /// <summary>
    /// The keys directly inside <paramref name="folder"/> (e.g. <c>"saves"</c>; <c>""</c> for the top level), as full
    /// keys (<c>saves/slot1.json</c>). Not recursive; a missing folder gives nothing.
    /// </summary>
    IEnumerable<string> List(string folder);

    /// <summary>When the value was last written, if the backend knows; used when a save's own timestamp is unreadable.
    /// The default returns <c>null</c>.</summary>
    DateTimeOffset? GetLastWriteTime(string key) => null;
}

/// <summary>
/// Stores values as files under a root folder: key <c>saves/slot1.json</c> is <c>&lt;Root&gt;/saves/slot1.json</c>.
/// Writes are atomic (a temporary file, flushed, then moved over the old one) and create folders as needed. The
/// default <see cref="ISaveStorage"/>, rooted at <see cref="AppConfig.DataDirectory"/>.
/// </summary>
public sealed class FileSaveStorage : ISaveStorage
{
    /// <summary>Creates storage rooted at <paramref name="root"/> (made absolute; created on the first write).</summary>
    public FileSaveStorage(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        Root = Path.GetFullPath(root);
    }

    /// <summary>The absolute root folder.</summary>
    public string Root { get; }

    /// <summary>The file a key is stored in.</summary>
    /// <exception cref="ArgumentException">The key is empty, rooted, or reaches outside <see cref="Root"/>.</exception>
    public string GetPath(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (Path.IsPathRooted(key)) throw new ArgumentException($"Save key '{key}' must be relative.", nameof(key));
        var full = Path.GetFullPath(Path.Combine(Root, key));
        var root = Path.TrimEndingDirectorySeparator(Root) + Path.DirectorySeparatorChar;
        // Case-insensitive only where the file system is (Windows, macOS): on Linux "/saves" and "/Saves" are different folders.
        if (!full.StartsWith(root, Assets.AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException($"Save key '{key}' reaches outside {Root}.", nameof(key));
        return full;
    }

    /// <inheritdoc />
    public bool Exists(string key) => File.Exists(GetPath(key));

    /// <inheritdoc />
    public bool TryRead(string key, [NotNullWhen(true)] out byte[]? data)
    {
        var path = GetPath(key);
        try
        {
            data = File.ReadAllBytes(path);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            data = null;
            return false;
        }
    }

    /// <inheritdoc />
    /// <remarks>A permission error (read-only file or folder) is reported as <see cref="IOException"/>, as the interface documents.</remarks>
    public void Write(string key, ReadOnlySpan<byte> data)
    {
        var path = GetPath(key);
        try
        {
            AtomicFile.Write(path, data);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new IOException($"Can't write {path}: {e.Message}", e);
        }
    }

    /// <inheritdoc />
    public bool Delete(string key)
    {
        var path = GetPath(key);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    /// <inheritdoc />
    public IEnumerable<string> List(string folder)
    {
        var directory = string.IsNullOrEmpty(folder) ? Root : GetPath(folder);
        if (!Directory.Exists(directory)) return [];
        var prefix = string.IsNullOrEmpty(folder) ? "" : folder.TrimEnd('/') + "/";
        return Directory.EnumerateFiles(directory)
            .Where(static p => !p.EndsWith(AtomicFile.TempSuffix, StringComparison.OrdinalIgnoreCase))
            .Select(p => prefix + Path.GetFileName(p));
    }

    /// <inheritdoc />
    public DateTimeOffset? GetLastWriteTime(string key)
    {
        var path = GetPath(key);
        return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
    }
}
