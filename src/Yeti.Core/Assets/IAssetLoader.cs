namespace Yeti.Assets;

/// <summary>
/// Loads one kind of asset for the <see cref="AssetServer"/>, in two stages: <see cref="LoadOnWorker"/> reads and
/// decodes the file on a thread-pool worker, then <see cref="FinishOnMainThread"/> does main-thread-only work such as
/// a GPU upload. Register it with <see cref="AssetServer.Register{TAsset}(IAssetLoader{TAsset})"/>.
/// </summary>
/// <typeparam name="TAsset">The loaded asset. A class, because the server swaps instances in and out on hot reload;
/// engine packages usually keep it internal and give games a handle struct instead.</typeparam>
public interface IAssetLoader<TAsset> where TAsset : class
{
    /// <summary>
    /// The file extensions this loader accepts, lower-case and with the dot (e.g. <c>".png"</c>). Matching ignores
    /// case. Loading another extension fails with <see cref="NotSupportedException"/>. Empty accepts any file.
    /// </summary>
    IReadOnlyList<string> Extensions { get; }

    /// <summary>
    /// Reads and decodes the asset. Runs on a thread-pool worker (or on the calling thread for
    /// <see cref="AssetServer.LoadNow{TAsset}"/>), so it must not touch the world, resources or the GPU.
    /// </summary>
    /// <remarks>
    /// Throw to fail the load; the exception message becomes the asset's error. Declare every other file the result
    /// was built from with <see cref="AssetLoadContext.Dependency"/>, so hot reload reloads this asset when they
    /// change.
    /// </remarks>
    /// <returns>The asset. Returning <c>null</c> fails the load.</returns>
    TAsset? LoadOnWorker(AssetLoadContext context);

    /// <summary>
    /// Completes the asset on the main thread during <see cref="Phase.First"/>, under the per-frame budget
    /// <see cref="AssetConfig.MainThreadBudgetMs"/>. The default does nothing.
    /// </summary>
    /// <remarks>
    /// Return <c>false</c> to be called again on a later frame (e.g. to upload a large asset in slices);
    /// <see cref="AssetServer.LoadNow{TAsset}"/> calls it until it returns <c>true</c>. Throw to fail the load; the
    /// server then passes the asset to <see cref="Unload"/>.
    /// </remarks>
    /// <returns><c>true</c> when the asset is ready.</returns>
    bool FinishOnMainThread(TAsset asset, AssetLoadContext context) => true;

    /// <summary>
    /// Frees what the asset holds (native memory, GPU objects). Called on the main thread when the asset's last
    /// reference is released, when a hot reload replaces it, and for results that are discarded, which may not have
    /// finished <see cref="FinishOnMainThread"/>. The default does nothing, which suits plain managed data.
    /// </summary>
    void Unload(TAsset asset) { }
}

/// <summary>
/// What a loader gets for one load: the file to read, a way to read the files next to it, and a place to declare
/// dependencies.
/// </summary>
/// <remarks>
/// <para>
/// <b>Reading.</b> Loaders read only through this context (<see cref="ReadAllBytes()"/>, <see cref="OpenRead()"/>,
/// <see cref="ReadAllBytes(string)"/>, <see cref="OpenRead(string)"/>, <see cref="Exists"/>), never with
/// <c>File.*</c> or a native library's own file loading, so assets load the same from the disk, a packed archive or a
/// game's own <see cref="IFileProvider"/> (<see cref="AssetConfig.Files"/>). A native decoder that only takes a file
/// name gets the bytes from <see cref="ReadAllBytes()"/> and its from-memory entry point instead.
/// </para>
/// <para>
/// <b>Containment.</b> Every other file a load reads or declares (<see cref="Resolve"/>, so also
/// <see cref="Dependency"/>, <see cref="ReadAllBytes(string)"/>, <see cref="OpenRead(string)"/> and <see cref="Exists"/>)
/// must resolve inside <see cref="ContainmentRoot"/>: the asset root (<see cref="AssetServer.Root"/>) for assets inside
/// it and for virtual paths, else the folder of an asset the game loaded from outside the root by its absolute path.
/// Relative paths with <c>..</c> that stay inside work; paths that leave it (<c>../../secret</c>, another drive, a UNC
/// share) are refused, so a file's contents (a glTF buffer URI, a tileset path, a material's texture) can't make a
/// load read files the game never pointed at. This holds for every <see cref="IFileProvider"/>: the check runs on the
/// resolved path before the provider sees it.
/// </para>
/// <para>Used by one load only, from one thread at a time; it is not thread-safe.</para>
/// </remarks>
public sealed class AssetLoadContext
{
    private readonly List<string> _dependencies = [];

    internal AssetLoadContext(string path, bool isReload, IFileProvider? files = null, string? root = null)
    {
        Files = files ?? DiskFileProvider.Instance;
        Path = path;
        IsVirtual = AssetServer.IsVirtualPath(path);
        Directory = IsVirtual ? "" : System.IO.Path.GetDirectoryName(path) ?? "";
        IsReload = isReload;
        var fullRoot = root != null ? System.IO.Path.GetFullPath(root) : null;
        ContainmentRoot = IsVirtual ? fullRoot ?? AppContext.BaseDirectory
            : fullRoot != null && IsInside(path, fullRoot) ? fullRoot
            : Directory;
    }

    /// <summary>
    /// The folder every file this load reads or declares must resolve inside (see the remarks): the asset root, or, for
    /// an asset loaded from outside the root, its own folder. Relative paths of a virtual asset resolve against it too.
    /// </summary>
    public string ContainmentRoot { get; }

    /// <summary>Whether <paramref name="fullPath"/> is <paramref name="folder"/> or inside it (both absolute).</summary>
    internal static bool IsInside(string fullPath, string folder)
    {
        var comparison = AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var key = AssetServer.ToKey(fullPath);
        var dir = AssetServer.ToKey(folder).TrimEnd('/');
        return dir.Length > 0 && (key.Equals(dir, comparison) || key.StartsWith(dir + "/", comparison));
    }

    /// <summary>
    /// The asset's absolute file path, in the platform's own form: its name in <see cref="Files"/>. Read it with the
    /// context's methods rather than file APIs, and use it for messages and for format detection.
    /// </summary>
    public string Path { get; }

    /// <summary>The directory holding the asset file. Relative paths given to this context resolve against it.</summary>
    public string Directory { get; }

    /// <summary>The provider this load reads from (<see cref="AssetServer.Files"/>).</summary>
    public IFileProvider Files { get; }

    /// <summary>
    /// True for a virtual path (<see cref="AssetServer.VirtualScheme"/>): the loader builds the asset from
    /// <see cref="Path"/> itself; there is no file to read.
    /// </summary>
    public bool IsVirtual { get; }

    /// <summary>True when this load is a hot reload replacing an already loaded asset.</summary>
    public bool IsReload { get; }

    /// <summary>
    /// True when the load runs inside <see cref="AssetServer.LoadNow{TAsset}"/>. A loader that loads other assets in
    /// <see cref="IAssetLoader{TAsset}.FinishOnMainThread"/> should then load them with <c>LoadNow</c> too, so they are
    /// ready together; otherwise <c>Load</c> keeps the frame from stalling.
    /// </summary>
    public bool IsSynchronous { get; internal set; }

    /// <summary>Reads the whole asset file from <see cref="Files"/>.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidOperationException">The path is virtual; there is no file.</exception>
    public byte[] ReadAllBytes() => IsVirtual ? throw NoFile() : Files.ReadAllBytes(Path);

    /// <summary>Opens the asset file from <see cref="Files"/> for reading. Dispose the stream.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidOperationException">The path is virtual; there is no file.</exception>
    public Stream OpenRead() => IsVirtual ? throw NoFile() : Files.OpenRead(Path);

    /// <summary>
    /// Reads another file whole, e.g. a texture a model names, from <see cref="Files"/>. It does <b>not</b> declare a
    /// dependency; call <see cref="Dependency"/> for files the asset is built from.
    /// </summary>
    /// <param name="path">The file, absolute or relative to <see cref="Directory"/>.</param>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public byte[] ReadAllBytes(string path) => Files.ReadAllBytes(Resolve(path));

    /// <summary>Opens another file for reading from <see cref="Files"/>; see <see cref="ReadAllBytes(string)"/>. Dispose the stream.</summary>
    /// <param name="path">The file, absolute or relative to <see cref="Directory"/>.</param>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public Stream OpenRead(string path) => Files.OpenRead(Resolve(path));

    /// <summary>Whether a file exists in <see cref="Files"/>. False for a path outside <see cref="ContainmentRoot"/>.</summary>
    /// <param name="path">The file, absolute or relative to <see cref="Directory"/>.</param>
    public bool Exists(string path) => !string.IsNullOrEmpty(path) && TryResolve(path, out var full) && Files.Exists(full);

    /// <summary>
    /// Resolves a path the way this context's methods do: absolute, relative to <see cref="Directory"/> (for a virtual
    /// asset, to <see cref="ContainmentRoot"/>), and checks that it stays inside <see cref="ContainmentRoot"/>.
    /// </summary>
    /// <param name="path">The file, absolute or relative to <see cref="Directory"/>.</param>
    /// <returns>The absolute path, in the platform's own form.</returns>
    /// <exception cref="ArgumentException">The path is empty, or resolves outside <see cref="ContainmentRoot"/> (an
    /// absolute path elsewhere, a UNC share, or <c>..</c> leading out).</exception>
    public string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!TryResolve(path, out var full))
            throw new ArgumentException($"'{path}' (named by {Path}) resolves to {full}, outside the asset folder {ContainmentRoot}; it isn't read.", nameof(path));
        return full;
    }

    private bool TryResolve(string path, out string full)
    {
        full = System.IO.Path.GetFullPath(path, IsVirtual ? ContainmentRoot : Directory);
        return IsInside(full, ContainmentRoot);
    }

    private InvalidOperationException NoFile() => new($"'{Path}' is a virtual asset path; there is no file to read.");

    /// <summary>
    /// Declares that the asset is built from another file too (a map's tilesets, a model's textures). With hot reload
    /// on, a change to that file reloads this asset.
    /// </summary>
    /// <param name="path">The file, absolute or relative to <see cref="Directory"/>.</param>
    /// <returns>The dependency's absolute path, ready for <see cref="ReadAllBytes(string)"/> or <see cref="OpenRead(string)"/>.</returns>
    public string Dependency(string path)
    {
        var full = Resolve(path);
        _dependencies.Add(AssetServer.ToKey(full));
        return full;
    }

    /// <summary>The dependency keys declared so far.</summary>
    internal List<string> Dependencies => _dependencies;
}
