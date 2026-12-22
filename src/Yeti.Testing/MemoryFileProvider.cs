using System.Text;
using Yeti.Assets;

namespace Yeti.Testing;

/// <summary>
/// An <see cref="IFileProvider"/> that keeps asset files in memory, mounted at <see cref="Root"/>, so tests never touch
/// the disk. Writing or deleting a file notifies watchers at once, which drives the <see cref="AssetServer"/>'s hot
/// reload deterministically (set <see cref="AssetConfig.HotReloadDelayMs"/> to 0; <see cref="TestApp"/> does).
/// </summary>
/// <remarks>
/// Paths may be relative to <see cref="Root"/> or absolute, with either separator; they compare like asset paths
/// (ignoring case on Windows and macOS). Thread-safe: the asset server reads from worker threads.
/// </remarks>
public sealed class MemoryFileProvider : IFileProvider
{
    private static readonly StringComparer Comparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly object _lock = new();
    private readonly Dictionary<string, byte[]> _files = new(Comparer);
    private readonly List<Watcher> _watchers = [];
    private int _reads;

    /// <summary>Creates an empty provider mounted at <paramref name="root"/>.</summary>
    /// <param name="root">The directory files appear under; made absolute. It doesn't have to exist on disk.</param>
    public MemoryFileProvider(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        Root = Path.GetFullPath(root);
    }

    /// <summary>The absolute directory relative paths resolve against (use it as <see cref="AssetConfig.Root"/>).</summary>
    public string Root { get; }

    /// <summary>How many times a file was read (<see cref="OpenRead"/> or <see cref="ReadAllBytes"/>), for tests that check caching.</summary>
    public int ReadCount => Volatile.Read(ref _reads);

    /// <summary>The absolute paths of every file, with forward slashes, sorted.</summary>
    public IReadOnlyList<string> Files
    {
        get
        {
            lock (_lock) return _files.Keys.Order(StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>Adds or replaces a file and notifies watchers.</summary>
    /// <param name="path">Relative to <see cref="Root"/>, or absolute.</param>
    /// <param name="content">The file's bytes (copied).</param>
    /// <returns>This provider, for chaining.</returns>
    public MemoryFileProvider Write(string path, ReadOnlySpan<byte> content) => Write(path, content, notify: true);

    /// <summary>
    /// Adds or replaces a file, notifying watchers only when <paramref name="notify"/> is true. Pass false when the
    /// caller reloads the file itself, so hot reload doesn't reload it a second time.
    /// </summary>
    /// <param name="path">Relative to <see cref="Root"/>, or absolute.</param>
    /// <param name="content">The file's bytes (copied).</param>
    /// <param name="notify">Whether watchers hear about it.</param>
    /// <returns>This provider, for chaining.</returns>
    public MemoryFileProvider Write(string path, ReadOnlySpan<byte> content, bool notify)
    {
        var key = Key(path);
        lock (_lock) _files[key] = content.ToArray();
        if (notify) Notify(key);
        return this;
    }

    /// <summary>Adds or replaces a text file (UTF-8) and notifies watchers.</summary>
    /// <param name="path">Relative to <see cref="Root"/>, or absolute.</param>
    /// <param name="text">The file's text.</param>
    /// <returns>This provider, for chaining.</returns>
    public MemoryFileProvider Write(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Write(path, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>
    /// Copies a file from the disk into memory under <paramref name="path"/> (by default its file name), e.g. a scene
    /// from the game's asset folder.
    /// </summary>
    /// <param name="diskFile">The file on disk.</param>
    /// <param name="path">Where it appears, relative to <see cref="Root"/>; <c>null</c> uses its file name.</param>
    /// <returns>The path it was written to.</returns>
    /// <exception cref="FileNotFoundException">The disk file doesn't exist.</exception>
    public string CopyFromDisk(string diskFile, string? path = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(diskFile);
        var bytes = File.ReadAllBytes(diskFile);
        path ??= Path.GetFileName(diskFile);
        Write(path, bytes);
        return path;
    }

    /// <summary>Removes a file and notifies watchers. Returns false if there was none.</summary>
    /// <param name="path">Relative to <see cref="Root"/>, or absolute.</param>
    public bool Delete(string path)
    {
        var key = Key(path);
        bool removed;
        lock (_lock) removed = _files.Remove(key);
        if (removed) Notify(key);
        return removed;
    }

    /// <summary>Moves a file (notifying watchers of both paths), as an editor's rename does on disk.</summary>
    /// <exception cref="FileNotFoundException"><paramref name="from"/> doesn't exist.</exception>
    public void Move(string from, string to)
    {
        var a = Key(from);
        var b = Key(to);
        lock (_lock)
        {
            if (!_files.Remove(a, out var bytes)) throw new FileNotFoundException($"'{from}' is not in memory.", from);
            _files[b] = bytes;
        }
        Notify(a);
        Notify(b);
    }

    /// <summary>The text of a file (UTF-8).</summary>
    /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
    public string ReadText(string path) => Encoding.UTF8.GetString(ReadAllBytes(Key(path)));

    /// <inheritdoc />
    public bool Exists(string path)
    {
        if (string.IsNullOrEmpty(path) || AssetServer.IsVirtualPath(path)) return false;
        var key = Key(path);
        lock (_lock) return _files.ContainsKey(key);
    }

    /// <inheritdoc />
    public Stream OpenRead(string path) => new MemoryStream(ReadAllBytes(path), writable: false);

    /// <inheritdoc />
    public byte[] ReadAllBytes(string path)
    {
        var key = Key(path);
        lock (_lock)
        {
            if (!_files.TryGetValue(key, out var bytes))
                throw new FileNotFoundException($"'{path}' is not in memory (root {Root}).", path);
            Interlocked.Increment(ref _reads);
            return (byte[])bytes.Clone();
        }
    }

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true)
    {
        var prefix = Key(directory).TrimEnd('/') + "/";
        var comparison = Comparer == StringComparer.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        lock (_lock)
        {
            return _files.Keys
                .Where(k => k.StartsWith(prefix, comparison) && (recursive || k.IndexOf('/', prefix.Length) < 0))
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <inheritdoc />
    /// <remarks>Notifications are made synchronously, on the thread that writes or deletes the file.</remarks>
    public IDisposable? Watch(string directory, Action<string> changed, Action<Exception>? error = null)
    {
        ArgumentNullException.ThrowIfNull(changed);
        var watcher = new Watcher(this, Key(directory).TrimEnd('/') + "/", changed);
        lock (_lock) _watchers.Add(watcher);
        return watcher;
    }

    /// <summary>The number of active watchers (the asset server starts one when hot reload is on).</summary>
    public int WatcherCount
    {
        get
        {
            lock (_lock) return _watchers.Count;
        }
    }

    private string Key(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Path.GetFullPath(path, Root).Replace('\\', '/');
    }

    private void Notify(string key)
    {
        Watcher[] watchers;
        lock (_lock) watchers = _watchers.ToArray();
        var comparison = Comparer == StringComparer.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var w in watchers)
            if (key.StartsWith(w.Prefix, comparison))
                w.Changed(key);
    }

    /// <summary>A watch on the paths under a prefix.</summary>
    private sealed class Watcher(MemoryFileProvider owner, string prefix, Action<string> changed) : IDisposable
    {
        public readonly string Prefix = prefix;
        public readonly Action<string> Changed = changed;

        public void Dispose()
        {
            lock (owner._lock) owner._watchers.Remove(this);
        }
    }
}
