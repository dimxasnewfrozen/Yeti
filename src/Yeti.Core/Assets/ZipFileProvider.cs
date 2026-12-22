using System.IO.Compression;

namespace Yeti.Assets;

/// <summary>
/// Reads asset files from a zip archive (a packed build's <c>assets.zip</c>), mounted at a directory: the file
/// <c>&lt;MountPoint&gt;/textures/hero.png</c> is the entry <c>textures/hero.png</c>. Uses
/// <see cref="System.IO.Compression"/>; no hot reload.
/// </summary>
/// <remarks>
/// <para>
/// Set it as <see cref="AssetConfig.Files"/> and mount it where <see cref="AssetConfig.Root"/> points, e.g.
/// <c>new AssetConfig { Root = "assets", Files = new ZipFileProvider("assets.zip", "assets") }</c>. To let loose files
/// override packed ones (patches, mods), layer it under the disk with <see cref="LayeredFileProvider"/>.
/// </para>
/// <para>
/// The archive is opened once and indexed; entries are decompressed on demand. Reads are serialized on one lock, so
/// concurrent loads are safe but don't decompress in parallel. An <see cref="AssetServer"/> disposes its provider when
/// it is disposed (at app shutdown), which closes the file. Entry names compare ignoring case on Windows and macOS, and
/// exactly on Linux, like asset paths.
/// </para>
/// </remarks>
public sealed class ZipFileProvider : IFileProvider, IDisposable
{
    private readonly ZipArchive _archive;
    private readonly Dictionary<string, ZipArchiveEntry> _entries;
    private readonly string _mount; // key form, ending with '/'
    private readonly object _lock = new();

    /// <summary>Opens <paramref name="archivePath"/> and mounts it at <paramref name="mountPoint"/>.</summary>
    /// <param name="archivePath">The zip file. Relative paths resolve against <see cref="AppContext.BaseDirectory"/>.</param>
    /// <param name="mountPoint">The directory the archive's root appears as. Relative paths resolve against
    /// <see cref="AppContext.BaseDirectory"/>, the same way <see cref="AssetConfig.Root"/> does.</param>
    /// <exception cref="FileNotFoundException">The archive doesn't exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a zip archive.</exception>
    public ZipFileProvider(string archivePath, string mountPoint)
        : this(OpenArchive(archivePath), mountPoint)
    {
    }

    private static FileStream OpenArchive(string archivePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        var full = Path.GetFullPath(archivePath, AppContext.BaseDirectory);
        try
        {
            return File.OpenRead(full);
        }
        catch (DirectoryNotFoundException e) // as documented: a missing folder is a missing archive
        {
            throw new FileNotFoundException($"The asset archive {full} doesn't exist.", full, e);
        }
    }

    /// <summary>Reads a zip archive from <paramref name="archive"/> (seekable) and mounts it at <paramref name="mountPoint"/>.</summary>
    /// <param name="archive">The archive; owned by the provider from now on and disposed with it.</param>
    /// <param name="mountPoint">The directory the archive's root appears as (see the other constructor).</param>
    /// <exception cref="InvalidDataException">The stream isn't a zip archive.</exception>
    public ZipFileProvider(Stream archive, string mountPoint)
    {
        ArgumentNullException.ThrowIfNull(archive);
        try
        {
            ArgumentException.ThrowIfNullOrEmpty(mountPoint);
            MountPoint = Path.GetFullPath(mountPoint, AppContext.BaseDirectory);
            _mount = AssetServer.ToKey(MountPoint).TrimEnd('/') + "/";
            _archive = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch
        {
            archive.Dispose(); // owned from the start: a bad mount point or a file that isn't a zip doesn't leak it
            throw;
        }
        _entries = new Dictionary<string, ZipArchiveEntry>(AssetServer.FilePathsIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in _archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/') || !IsSafeEntryName(name)) continue; // a directory, or a name that escapes the mount point
            _entries[name] = entry;
        }
    }

    /// <summary>
    /// Whether an entry name stays under the mount point: relative (no leading slash, drive or UNC root) with no empty,
    /// <c>.</c> or <c>..</c> segments. Other entries are left out of lookup and enumeration.
    /// </summary>
    private static bool IsSafeEntryName(string name)
    {
        if (name.Length == 0 || name.Contains(':') || Path.IsPathRooted(name)) return false;
        foreach (var segment in name.Split('/'))
            if (segment is "" or "." or "..") return false;
        return true;
    }

    /// <summary>The absolute directory the archive is mounted at.</summary>
    public string MountPoint { get; }

    /// <inheritdoc />
    public bool Exists(string path) => TryGetEntry(path, out _);

    /// <inheritdoc />
    /// <remarks>
    /// An entry stored without compression (packs store KTX2 files that way) opens as a seekable stream over its bytes
    /// in the archive, so a reader can read just a range (texture streaming reads single mip levels); each read takes
    /// the provider's lock. A compressed entry is decompressed whole into memory.
    /// </remarks>
    public Stream OpenRead(string path)
    {
        if (!TryGetEntry(path, out var entry))
            throw new FileNotFoundException($"'{path}' is not in the archive mounted at {MountPoint}.", path);
        lock (_lock)
        {
            var stream = entry.Open();
            if (stream.CanSeek) return new LockedStream(stream, _lock); // stored: a window onto the archive
            using (stream)
            {
                var bytes = new byte[entry.Length];
                stream.ReadExactly(bytes);
                return new MemoryStream(bytes, writable: false);
            }
        }
    }

    /// <summary>A stored entry's stream, read under the provider's lock: every entry shares the archive's file position.</summary>
    private sealed class LockedStream(Stream inner, object gate) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get
            {
                lock (gate) return inner.Position;
            }
            set
            {
                lock (gate) inner.Position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (gate) return inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            lock (gate) return inner.Read(buffer);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            lock (gate) return inner.Seek(offset, origin);
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                lock (gate) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <inheritdoc />
    public byte[] ReadAllBytes(string path)
    {
        if (!TryGetEntry(path, out var entry))
            throw new FileNotFoundException($"'{path}' is not in the archive mounted at {MountPoint}.", path);
        lock (_lock)
        {
            using var stream = entry.Open();
            var bytes = new byte[entry.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true)
    {
        var key = AssetServer.ToKey(Path.GetFullPath(directory)).TrimEnd('/') + "/";
        var comparison = AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var results = new List<string>();
        foreach (var name in _entries.Keys)
        {
            var full = _mount + name;
            if (!full.StartsWith(key, comparison)) continue;
            if (!recursive && full.IndexOf('/', key.Length) >= 0) continue;
            results.Add(full);
        }
        return results;
    }

    /// <summary>Closes the archive.</summary>
    public void Dispose()
    {
        lock (_lock) _archive.Dispose();
    }

    private bool TryGetEntry(string path, out ZipArchiveEntry entry)
    {
        entry = null!;
        if (string.IsNullOrEmpty(path) || AssetServer.IsVirtualPath(path)) return false;
        var key = AssetServer.ToKey(Path.GetFullPath(path));
        var comparison = AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return key.StartsWith(_mount, comparison) && _entries.TryGetValue(key[_mount.Length..], out entry!);
    }
}

/// <summary>
/// Combines file providers: a file is read from the first layer that has it, so earlier layers override later ones
/// (loose files over a packed archive, a mod over the base game). Hot reload watches every layer that supports it.
/// </summary>
/// <param name="layers">The providers, highest priority first.</param>
/// <remarks>It owns its layers: disposing it (an <see cref="AssetServer"/> disposes its provider at shutdown) disposes
/// every layer that is <see cref="IDisposable"/>, such as a <see cref="ZipFileProvider"/>'s file.</remarks>
public sealed class LayeredFileProvider(params IFileProvider[] layers) : IFileProvider, IDisposable
{
    private readonly IFileProvider[] _layers = layers ?? throw new ArgumentNullException(nameof(layers));
    private bool _disposed;

    /// <summary>The providers, highest priority first.</summary>
    public IReadOnlyList<IFileProvider> Layers => _layers;

    /// <inheritdoc />
    public bool Exists(string path)
    {
        foreach (var layer in _layers)
            if (layer.Exists(path)) return true;
        return false;
    }

    /// <inheritdoc />
    public Stream OpenRead(string path) => Find(path).OpenRead(path);

    /// <inheritdoc />
    public byte[] ReadAllBytes(string path) => Find(path).ReadAllBytes(path);

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true)
    {
        var seen = new HashSet<string>(AssetServer.PathComparer);
        foreach (var layer in _layers)
            foreach (var file in layer.EnumerateFiles(directory, recursive))
                if (seen.Add(file)) yield return file;
    }

    /// <inheritdoc />
    public IDisposable? Watch(string directory, Action<string> changed, Action<Exception>? error = null)
    {
        var watches = new List<IDisposable>();
        try
        {
            foreach (var layer in _layers)
            {
                try
                {
                    if (layer.Watch(directory, changed, error) is { } watch) watches.Add(watch);
                }
                catch (IOException) when (_layers.Length > 1)
                {
                    // A layer that can't watch (e.g. no loose folder in a packed build) leaves the others watching.
                }
            }
        }
        catch
        {
            foreach (var w in watches) w.Dispose(); // a later layer failed: stop the watchers already started
            throw;
        }
        return watches.Count == 0 ? null : new Watches(watches);
    }

    /// <summary>Disposes every layer that is <see cref="IDisposable"/> (an archive's file, say), highest priority first.</summary>
    /// <exception cref="AggregateException">One or more layers threw; the others were still disposed.</exception>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        List<Exception>? errors = null;
        foreach (var layer in _layers)
        {
            try
            {
                (layer as IDisposable)?.Dispose();
            }
            catch (Exception e)
            {
                (errors ??= []).Add(e);
            }
        }
        if (errors != null) throw new AggregateException("A file provider layer failed to dispose.", errors);
    }

    private IFileProvider Find(string path)
    {
        foreach (var layer in _layers)
            if (layer.Exists(path)) return layer;
        throw new FileNotFoundException($"'{path}' was not found in any layer.", path);
    }

    /// <summary>Several file watches disposed as one.</summary>
    private sealed class Watches(List<IDisposable> watches) : IDisposable
    {
        public void Dispose()
        {
            foreach (var w in watches) w.Dispose();
        }
    }
}
