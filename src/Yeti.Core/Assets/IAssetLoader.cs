namespace Yeti.Assets;

/// <summary>
/// Loads one kind of asset for the <see cref="AssetServer"/>, in two stages: <see cref="LoadOnWorker"/> reads and
/// decodes the file on a thread-pool worker, then <see cref="FinishOnMainThread"/> does main-thread-only work such as
/// a GPU upload. Register it with <see cref="AssetServer.Register{TAsset}"/>.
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

/// <summary>What a loader gets for one load: the file to read, and a place to declare dependencies.</summary>
/// <remarks>Used by one load only, from one thread at a time; it is not thread-safe.</remarks>
public sealed class AssetLoadContext
{
    private readonly List<string> _dependencies = [];

    internal AssetLoadContext(string path, bool isReload)
    {
        Path = path;
        IsVirtual = AssetServer.IsVirtualPath(path);
        Directory = IsVirtual ? "" : System.IO.Path.GetDirectoryName(path) ?? "";
        IsReload = isReload;
    }

    /// <summary>The asset's absolute file path, in the platform's own form. Pass it to file APIs.</summary>
    public string Path { get; }

    /// <summary>The directory holding the asset file.</summary>
    public string Directory { get; }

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

    /// <summary>Reads the whole asset file.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public byte[] ReadAllBytes() => IsVirtual ? throw new InvalidOperationException($"'{Path}' is a virtual asset path; there is no file to read.") : File.ReadAllBytes(Path);

    /// <summary>Opens the asset file for reading. Dispose the stream.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public Stream OpenRead() => IsVirtual ? throw new InvalidOperationException($"'{Path}' is a virtual asset path; there is no file to read.") : File.OpenRead(Path);

    /// <summary>
    /// Declares that the asset is built from another file too (a map's tilesets, a model's textures). With hot reload
    /// on, a change to that file reloads this asset.
    /// </summary>
    /// <param name="path">The file, absolute or relative to <see cref="Directory"/>.</param>
    /// <returns>The dependency's absolute path, ready to open.</returns>
    public string Dependency(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = System.IO.Path.GetFullPath(path, Directory);
        _dependencies.Add(AssetServer.ToKey(full));
        return full;
    }

    /// <summary>The dependency keys declared so far.</summary>
    internal List<string> Dependencies => _dependencies;
}
