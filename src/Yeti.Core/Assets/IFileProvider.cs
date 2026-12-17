namespace Yeti.Assets;

/// <summary>
/// Where the <see cref="AssetServer"/> reads asset files from: the disk (the default, <see cref="DiskFileProvider"/>),
/// a packed archive (<see cref="ZipFileProvider"/>), several of these layered (<see cref="LayeredFileProvider"/>), or a
/// game's own source (a custom pack format, embedded resources, a download cache). Set it with
/// <see cref="AssetConfig.Files"/>; loaders read through <see cref="AssetLoadContext"/>, never with <c>File.*</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Paths.</b> Every path passed in is absolute, as the asset server resolves it: relative asset paths are already
/// combined with <see cref="AssetServer.Root"/>. Either directory separator may appear; providers that keep their own
/// index (archives) normalize with <see cref="AssetServer.ResolvePath"/>-style keys (forward slashes). Virtual paths
/// (<see cref="AssetServer.VirtualScheme"/>) never reach a provider.
/// </para>
/// <para>
/// <b>Threading.</b> Loaders run on thread-pool workers, so <see cref="Exists"/>, <see cref="OpenRead"/> and
/// <see cref="ReadAllBytes"/> must be safe to call from several threads at once.
/// </para>
/// </remarks>
public interface IFileProvider
{
    /// <summary>Whether the file exists. Thread-safe.</summary>
    bool Exists(string path);

    /// <summary>Opens the file for reading. The caller disposes the stream. Thread-safe.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    Stream OpenRead(string path);

    /// <summary>Reads the whole file. The default reads <see cref="OpenRead"/> to the end. Thread-safe.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    byte[] ReadAllBytes(string path)
    {
        using var stream = OpenRead(path);
        if (stream.CanSeek)
        {
            var bytes = new byte[stream.Length - stream.Position];
            stream.ReadExactly(bytes);
            return bytes;
        }
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>
    /// The files under <paramref name="directory"/>, as absolute paths with forward slashes. For tools (an editor's
    /// asset browser) and games that discover content (mods, level lists); the asset server itself never enumerates.
    /// A missing directory gives nothing.
    /// </summary>
    /// <param name="directory">An absolute directory.</param>
    /// <param name="recursive">Whether to include files in subdirectories.</param>
    IEnumerable<string> EnumerateFiles(string directory, bool recursive = true);

    /// <summary>
    /// Starts reporting changes to files under <paramref name="directory"/>, for hot reload. The default returns
    /// <c>null</c>: this provider can't notice changes, and hot reload is off for it.
    /// </summary>
    /// <param name="directory">The absolute directory to watch (the asset root).</param>
    /// <param name="changed">Called with the absolute path of a file that was created, changed, deleted, renamed onto or
    /// renamed away (a deleted override in a <see cref="LayeredFileProvider"/> makes the next layer's file current). May
    /// be called from any thread, often several times per save; the asset server debounces.</param>
    /// <param name="error">Called when changes may have been missed. May be called from any thread.</param>
    /// <returns>Dispose it to stop watching; <c>null</c> when watching isn't supported.</returns>
    /// <exception cref="IOException">The directory can't be watched (e.g. it doesn't exist); hot reload stays off.</exception>
    IDisposable? Watch(string directory, Action<string> changed, Action<Exception>? error = null) => null;
}

/// <summary>
/// Reads asset files from the disk with <see cref="File"/>, and watches them with a <see cref="FileSystemWatcher"/>.
/// The default <see cref="IFileProvider"/>.
/// </summary>
public sealed class DiskFileProvider : IFileProvider
{
    /// <summary>The shared instance.</summary>
    public static DiskFileProvider Instance { get; } = new();

    /// <inheritdoc />
    public bool Exists(string path) => File.Exists(path);

    /// <inheritdoc />
    public Stream OpenRead(string path) => File.OpenRead(path);

    /// <inheritdoc />
    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true)
    {
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Select(static p => AssetServer.ToKey(Path.GetFullPath(p)));
    }

    /// <inheritdoc />
    public IDisposable? Watch(string directory, Action<string> changed, Action<Exception>? error = null)
    {
        ArgumentNullException.ThrowIfNull(changed);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"The asset root {directory} doesn't exist; nothing is watched.");
        var watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        FileSystemEventHandler onEvent = (_, e) => changed(e.FullPath);
        watcher.Changed += onEvent;
        watcher.Created += onEvent;
        watcher.Deleted += onEvent; // deleting a loose override reloads the packed version under it (LayeredFileProvider)
        watcher.Renamed += (_, e) =>
        {
            changed(e.OldFullPath); // renamed away: like a delete
            changed(e.FullPath); // editors that save via a temp file end with a rename onto the asset
        };
        if (error != null) watcher.Error += (_, e) => error(e.GetException());
        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
        return watcher;
    }
}
