using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.Assets;

/// <summary>
/// The shared asset pipeline under every per-kind cache (textures, tile maps, ...): path resolution, loaders, async
/// loading on the thread pool, load states, reference counts, events and hot reload. A resource added by
/// <see cref="AssetsPlugin"/>; headless, so it runs on servers with whatever data loaders are registered.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ids.</b> Each (path, asset type) pair gets a stable <c>int</c> id, 1-based (0 is invalid). Ids are never reused:
/// unloading an asset keeps its id, and loading the same path again brings it back under that id. Per-kind resources
/// wrap the id in their own handle struct.
/// </para>
/// <para>
/// <b>Paths.</b> Relative paths resolve against <see cref="Root"/>; absolute paths are used as they are. Paths are
/// normalized to absolute form with forward slashes and keep their case. They compare ignoring case on Windows and
/// macOS, and exactly on Linux.
/// </para>
/// <para>
/// <b>References.</b> <see cref="Load{TAsset}"/> and <see cref="LoadNow{TAsset}"/> each add one reference and
/// <see cref="Release"/> drops one. When the count reaches 0 and the asset isn't <see cref="Pin">pinned</see>, it is
/// unloaded at once (its loader's <see cref="IAssetLoader{TAsset}.Unload"/> runs), its state goes back to
/// <see cref="LoadState.NotLoaded"/>, and an <see cref="AssetEventKind.Unloaded"/> event is raised.
/// </para>
/// <para>
/// <b>Files.</b> Asset files are read through <see cref="Files"/> (<see cref="AssetConfig.Files"/>): the disk by
/// default, or an archive or a game's own <see cref="IFileProvider"/>.
/// </para>
/// <para>
/// <b>Hot reload</b> (<see cref="HotReload"/>). The provider's watcher on <see cref="Root"/> notices changed files; after 100 ms
/// without further changes, every loaded asset built from that file (its own file or a declared
/// <see cref="AssetLoadContext.Dependency"/>) is loaded again in the background. On success the new version is swapped
/// in under the same id, the old one is unloaded, and a <see cref="AssetEventKind.Reloaded"/> event is raised. On
/// failure the old version stays and the error is logged. A failed asset that still has references is retried. Files
/// outside <see cref="Root"/> are not watched.
/// </para>
/// <para>
/// <b>Threading.</b> Call every member from the main thread. Loaders run on the thread pool, at most
/// <see cref="AssetConfig.MaxConcurrentLoads"/> at a time; their results are finished and published in
/// <see cref="Update"/>. When nothing is loading, <see cref="Update"/> allocates nothing.
/// </para>
/// </remarks>
public sealed class AssetServer : IDisposable
{
    /// <summary>
    /// How asset keys compare: file paths ignore case on Windows and macOS and match exactly on Linux; virtual paths
    /// (<see cref="VirtualScheme"/>) always match exactly, on every OS.
    /// </summary>
    internal static readonly StringComparer PathComparer = new KeyComparer(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Whether file paths compare ignoring case on this platform.</summary>
    internal static readonly bool FilePathsIgnoreCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>Compares asset keys: file paths by the file system's case rules, virtual ones exactly.</summary>
    private sealed class KeyComparer(StringComparer files) : StringComparer
    {
        public override int Compare(string? x, string? y)
        {
            if (x == null || y == null) return string.CompareOrdinal(x, y);
            return IsVirtualPath(x) || IsVirtualPath(y) ? string.CompareOrdinal(x, y) : files.Compare(x, y);
        }

        public override bool Equals(string? x, string? y)
        {
            if (x == null || y == null) return x == y;
            var vx = IsVirtualPath(x);
            if (vx != IsVirtualPath(y)) return false;
            return vx ? string.Equals(x, y, StringComparison.Ordinal) : files.Equals(x, y);
        }

        public override int GetHashCode(string obj) =>
            IsVirtualPath(obj) ? StringComparer.Ordinal.GetHashCode(obj) : files.GetHashCode(obj);
    }

    private readonly ILogger _log;
    private readonly int _maxConcurrent;
    private readonly long _budgetTicks;
    private readonly long _debounceTicks;
    private readonly Dictionary<Type, object> _loaders = new();
    private readonly Dictionary<Type, (Func<string, int> Load, Func<string, int> LoadNow)> _untyped = new();
    private readonly List<Slot> _slots = [null!]; // index 0 = invalid id
    private readonly Dictionary<Type, Dictionary<string, int>> _ids = new();
    private readonly Dictionary<string, List<int>> _dependents = new(PathComparer); // file key -> ids built from it

    private readonly Queue<Request> _pending = new();                     // main thread: waiting for a worker slot
    private readonly ConcurrentQueue<Request> _completed = new();         // workers -> main thread
    private readonly Queue<Request> _finishing = new();                   // main thread: waiting for FinishOnMainThread
    private int _inFlight;                                                // main thread: dispatched, not yet drained

    private List<AssetEvent> _events = [];     // published this frame
    private List<AssetEvent> _nextEvents = []; // raised since the last Update

    private IDisposable? _watcher;
    private bool _watcherTried;
    private readonly object _changeLock = new();
    private readonly Dictionary<string, long> _changes = new(PathComparer); // key -> last change timestamp
    private int _hasChanges;
    private readonly List<string> _readyChanges = [];
    private bool _disposed;

    /// <summary>Creates an asset server. Apps get one from <see cref="AssetsPlugin"/>; create your own for tools.</summary>
    /// <param name="config">Settings; <c>null</c> uses the defaults.</param>
    /// <param name="log">Where load failures and reloads are logged; <c>null</c> discards them.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="AssetConfig.MaxConcurrentLoads"/> is below 1.</exception>
    public AssetServer(AssetConfig? config = null, ILogger? log = null)
    {
        config ??= new AssetConfig();
        ArgumentOutOfRangeException.ThrowIfLessThan(config.MaxConcurrentLoads, 1, nameof(config));
        _log = log ?? NullLogger.Instance;
        _maxConcurrent = config.MaxConcurrentLoads;
        _budgetTicks = (long)(Math.Max(0, config.MainThreadBudgetMs) * Stopwatch.Frequency / 1000.0);
        _debounceTicks = (long)(Math.Max(0, config.HotReloadDelayMs) * Stopwatch.Frequency / 1000.0);
        (Root, Files, var pack) = config.ResolveSource();
        HotReload = config.ResolveHotReload();
        if (pack != null) _log.LogInformation("Reading assets from the pack {Pack}", pack);
        AddLoaderProvider(DataAssets.ProvideLoader);
    }

    /// <summary>
    /// Where asset files are read from (see <see cref="AssetConfig.Files"/>; by default a published asset pack if there is one, see
    /// <see cref="AssetConfig.PackFile"/>, else the disk). Loaders read through
    /// <see cref="AssetLoadContext"/>, which uses it; tools may use it directly, e.g. to list files.
    /// </summary>
    public IFileProvider Files { get; }

    private ImportRedirects? _redirects;

    /// <summary>
    /// The import redirects (<c>.yeti/imports.json</c> under <see cref="Root"/>, written by <c>yeti-import</c> for
    /// published games): a source asset is read from its import product, under the source's key. Read on first use.
    /// </summary>
    internal ImportRedirects Redirects => _redirects ??= LoadRedirects();

    private ImportRedirects LoadRedirects()
    {
        var redirects = ImportRedirects.Load(Files, Root, message => _log.LogWarning("{Message}", message));
        if (redirects.Count > 0) _log.LogInformation("Loading {Count} assets from their import products ({Manifest})", redirects.Count, ImportRedirects.ManifestPath);
        return redirects;
    }

    /// <summary>The absolute directory relative paths resolve against (see <see cref="AssetConfig.Root"/>).</summary>
    public string Root { get; }

    /// <summary>Whether changed files under <see cref="Root"/> are reloaded (see <see cref="AssetConfig.HotReload"/>).</summary>
    public bool HotReload { get; }

    /// <summary>
    /// Loads, failures and reloads published by the last <see cref="Update"/> (for an app: this frame's
    /// <see cref="Phase.First"/>), in the order they happened. Valid until the next <see cref="Update"/>; read it
    /// from any system after <see cref="Phase.First"/>'s engine systems. Allocation-free.
    /// </summary>
    public ReadOnlySpan<AssetEvent> Events => CollectionsMarshal.AsSpan(_events);

    /// <summary>The number of loads queued, running, or waiting to finish on the main thread (including reloads).</summary>
    public int PendingCount => _pending.Count + _inFlight + _finishing.Count;

    // ---------------------------------------------------------------- loaders and paths

    /// <summary>Registers the loader for <typeparamref name="TAsset"/>. Each asset type has one loader.</summary>
    /// <exception cref="InvalidOperationException">A loader for <typeparamref name="TAsset"/> is already registered;
    /// use <see cref="Register{TAsset}(IAssetLoader{TAsset}, bool)"/> with <c>replace: true</c> to swap it.</exception>
    public void Register<TAsset>(IAssetLoader<TAsset> loader) where TAsset : class => Register(loader, replace: false);

    /// <summary>
    /// Registers the loader for <typeparamref name="TAsset"/>, replacing the current one when
    /// <paramref name="replace"/> is true. Each asset type has one loader. Games use this to swap an engine loader for
    /// their own (another file format, a decrypting or decompressing wrapper around the old loader from
    /// <see cref="TryGetLoader{TAsset}"/>).
    /// </summary>
    /// <remarks>
    /// A replacement is used by every load that starts afterwards, including hot reloads. Assets already loaded stay
    /// as their old loader made them, and that loader still unloads them; reload or release them to switch. Replace
    /// loaders while configuring the app, after the plugin that registered the original.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A loader is already registered and <paramref name="replace"/> is false.</exception>
    public void Register<TAsset>(IAssetLoader<TAsset> loader, bool replace) where TAsset : class
    {
        ArgumentNullException.ThrowIfNull(loader);
        if (replace)
            _loaders[typeof(TAsset)] = loader;
        else if (!_loaders.TryAdd(typeof(TAsset), loader))
            throw new InvalidOperationException(
                $"A loader for {typeof(TAsset).Name} is already registered; pass replace: true to replace it.");
        _untyped[typeof(TAsset)] = (Load<TAsset>, LoadNow<TAsset>);
    }

    /// <summary>The loader registered for <typeparamref name="TAsset"/>, if any (e.g. to wrap it in a replacement).</summary>
    public bool TryGetLoader<TAsset>([NotNullWhen(true)] out IAssetLoader<TAsset>? loader) where TAsset : class
    {
        loader = _loaders.TryGetValue(typeof(TAsset), out var l) ? (IAssetLoader<TAsset>)l : null;
        return loader != null;
    }

    /// <summary>Whether a loader for <typeparamref name="TAsset"/> is registered (or a provider registers one now).</summary>
    public bool HasLoader<TAsset>() where TAsset : class => HasLoader(typeof(TAsset));

    /// <summary>Whether a loader for <paramref name="assetType"/> is registered (or a provider registers one now).</summary>
    public bool HasLoader(Type assetType) => _loaders.ContainsKey(assetType) || TryProvideLoader(assetType);

    /// <summary>The file extensions the loader of <paramref name="assetType"/> reads, with their dots; empty without one. For the editor's pickers.</summary>
    internal IReadOnlyList<string> ExtensionsOf(Type assetType) =>
        HasLoader(assetType) && _loaders.TryGetValue(assetType, out var loader)
            ? (IReadOnlyList<string>?)typeof(IAssetLoader<>).MakeGenericType(assetType).GetProperty(nameof(IAssetLoader<object>.Extensions))!.GetValue(loader) ?? []
            : [];

    /// <summary>Whether some loader reads files with <paramref name="extension"/> (with its dot).</summary>
    internal bool ReadsExtension(string extension)
    {
        foreach (var type in _loaders.Keys)
            foreach (var known in ExtensionsOf(type))
                if (known.Equals(extension, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private readonly List<Func<AssetServer, Type, bool>> _providers = [];

    /// <summary>
    /// Adds a loader provider: asked, newest first, whenever an asset type without a loader is used (loaded, looked up,
    /// or named by a scene). It may <see cref="Register{TAsset}(IAssetLoader{TAsset})"/> a loader for that type and return
    /// true. For open families of asset types, such as one loader per data asset type (<see cref="DataAsset{T}"/>, whose
    /// built-in provider is added by the constructor).
    /// </summary>
    /// <remarks>A loader registered directly always wins over providers; providers only fill gaps.</remarks>
    public void AddLoaderProvider(Func<AssetServer, Type, bool> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _providers.Add(provider);
    }

    private bool TryProvideLoader(Type assetType)
    {
        for (var i = _providers.Count - 1; i >= 0; i--)
            if (_providers[i](this, assetType) && _loaders.ContainsKey(assetType))
                return true;
        return false;
    }

    /// <summary>
    /// <see cref="Load{TAsset}"/> for an asset type known only at run time, e.g. an <see cref="IAssetHandle{TSelf}.AssetType"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">No loader is registered for <paramref name="assetType"/>.</exception>
    public int Load(Type assetType, string path) => Untyped(assetType).Load(path);

    /// <summary>
    /// <see cref="LoadNow{TAsset}"/> for an asset type known only at run time, e.g. an <see cref="IAssetHandle{TSelf}.AssetType"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">No loader is registered for <paramref name="assetType"/>.</exception>
    public int LoadNow(Type assetType, string path) => Untyped(assetType).LoadNow(path);

    private (Func<string, int> Load, Func<string, int> LoadNow) Untyped(Type assetType)
    {
        ArgumentNullException.ThrowIfNull(assetType);
        if (!_untyped.ContainsKey(assetType)) TryProvideLoader(assetType);
        return _untyped.TryGetValue(assetType, out var ops)
            ? ops
            : throw new InvalidOperationException($"No asset loader is registered for {assetType.Name}. Is its plugin added?");
    }

    /// <summary>
    /// Resolves <paramref name="path"/> to the key assets are cached under: absolute (relative paths resolve against
    /// <see cref="Root"/>), normalized, with forward slashes.
    /// </summary>
    public string ResolvePath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return IsVirtualPath(path) ? path : ToKey(Path.GetFullPath(path, Root));
    }

    /// <summary>
    /// Prefix of virtual asset paths: assets a loader builds from the path itself rather than a file, such as
    /// <c>yeti:mesh/cube?size=1</c>. They are kept exactly as given, never read from disk and never hot-reloaded.
    /// </summary>
    public const string VirtualScheme = "yeti:";

    /// <summary>Whether <paramref name="path"/> is a virtual asset path (starts with <see cref="VirtualScheme"/>).</summary>
    public static bool IsVirtualPath(string path) => path.StartsWith(VirtualScheme, StringComparison.Ordinal);

    /// <summary>Turns an absolute, normalized platform path into a key.</summary>
    internal static string ToKey(string fullPath) =>
        Path.DirectorySeparatorChar == '\\' ? fullPath.Replace('\\', '/') : fullPath;

    // ---------------------------------------------------------------- loading

    /// <summary>
    /// Starts loading <paramref name="path"/> as <typeparamref name="TAsset"/> in the background and returns its id at
    /// once. Adds a reference. If the asset is already loaded or loading, this only adds the reference; if it failed
    /// before, the load is retried.
    /// </summary>
    /// <remarks>Watch <see cref="GetState"/> or <see cref="Events"/> for the result; <see cref="TryGet{TAsset}"/> returns it once loaded.</remarks>
    /// <exception cref="InvalidOperationException">No loader is registered for <typeparamref name="TAsset"/>.</exception>
    public int Load<TAsset>(string path) where TAsset : class
    {
        var slot = GetOrCreateSlot<TAsset>(path);
        slot.RefCount++;
        if (slot.State is LoadState.NotLoaded or LoadState.Failed)
            StartLoad(slot, reload: false);
        return slot.Id;
    }

    /// <summary>
    /// Loads <paramref name="path"/> as <typeparamref name="TAsset"/> on the calling thread, including the main-thread
    /// finishing stage, and returns its id. Adds a reference. Uses the same cache as <see cref="Load{TAsset}"/>: an
    /// already loaded asset is returned at once, and a background load in progress is superseded.
    /// For startup code and tools.
    /// </summary>
    /// <remarks>On failure the asset is left <see cref="LoadState.Failed"/>, no reference is added, and the loader's exception is rethrown.</remarks>
    /// <exception cref="InvalidOperationException">No loader is registered for <typeparamref name="TAsset"/>.</exception>
    /// <exception cref="NotSupportedException">The file's extension isn't one of the loader's <see cref="IAssetLoader{TAsset}.Extensions"/>.</exception>
    public int LoadNow<TAsset>(string path) where TAsset : class
    {
        var slot = GetOrCreateSlot<TAsset>(path);
        if (slot.State == LoadState.Loaded || slot.LoadingNow)
        {
            // Loaded, or requested again from inside its own LoadNow (e.g. a scene that refers to itself, directly or
            // through other assets): add the reference and return the id; recursing would never end. The id resolves
            // once the outer LoadNow commits.
            slot.RefCount++;
            return slot.Id;
        }

        slot.Generation++; // any queued or running load of this asset is now stale
        slot.State = LoadState.Loading;
        var request = new Request<TAsset>(this, slot, reload: false);
        request.Context.IsSynchronous = true;
        slot.LoadingNow = true;
        try
        {
            request.Run();
            if (request.Error == null)
                while (!request.Finish()) { }
        }
        finally
        {
            slot.LoadingNow = false;
        }
        if (request.Error is { } error)
        {
            request.Discard();
            slot.State = LoadState.Failed;
            slot.Error = error.Message;
            Raise(slot, AssetEventKind.Failed);
            ExceptionDispatchInfo.Throw(error);
        }
        slot.RefCount++;
        request.Commit();
        return slot.Id;
    }

    /// <summary>The id <paramref name="path"/> has as <typeparamref name="TAsset"/>, if it was ever loaded.</summary>
    public bool TryGetId<TAsset>(string path, out int id) where TAsset : class
    {
        id = 0;
        return _ids.TryGetValue(typeof(TAsset), out var byPath) && byPath.TryGetValue(ResolvePath(path), out id);
    }

    /// <summary>The id <paramref name="path"/> has as <paramref name="assetType"/>, if it was ever loaded.</summary>
    public bool TryGetId(Type assetType, string path, out int id)
    {
        id = 0;
        return _ids.TryGetValue(assetType, out var byPath) && byPath.TryGetValue(ResolvePath(path), out id);
    }

    /// <summary>The asset type <paramref name="id"/> was loaded as, or null for invalid ids.</summary>
    public Type? GetAssetType(int id) => TryGetSlot(id, out var slot) ? slot.AssetType : null;

    /// <summary>
    /// Reloads a loaded asset from its file now (in the background), as a hot reload would: on success it is swapped in
    /// under the same id and <see cref="AssetEventKind.Reloaded"/> is raised. For tools that change files while
    /// <see cref="HotReload"/> is off, e.g. an editor saving a scene or data asset. A failed asset is retried; one that
    /// isn't loaded is left alone.
    /// </summary>
    /// <returns>False if the asset isn't loaded, loading or failed (nothing to reload).</returns>
    /// <exception cref="ArgumentException">The id is invalid.</exception>
    public bool Reload(int id)
    {
        var slot = GetSlot(id);
        if (slot.State == LoadState.NotLoaded || IsVirtualPath(slot.Key)) return false;
        if (slot.State == LoadState.Failed && slot.RefCount == 0 && !slot.Pinned) return false;
        Reload(slot);
        return true;
    }

    /// <summary>
    /// Reloads <paramref name="id"/> from its file on the calling thread, including the main-thread finishing stage,
    /// and swaps the result in under the same id (<see cref="AssetEventKind.Reloaded"/> is raised). The synchronous
    /// counterpart of <see cref="Reload(int)"/>, for tools that need the file's current contents right away, e.g. an
    /// editor opening a scene it saved or renamed. A background load or reload in progress is superseded; an asset
    /// that is loading or failed is loaded fresh. References are unchanged.
    /// </summary>
    /// <returns>False if the asset isn't loaded, loading or failed, or has a virtual path (nothing to reload).</returns>
    /// <exception cref="ArgumentException">The id is invalid.</exception>
    /// <remarks>If the loader throws, the exception is rethrown; a loaded asset keeps its previous version.</remarks>
    public bool ReloadNow(int id)
    {
        var slot = GetSlot(id);
        if (slot.State == LoadState.NotLoaded || IsVirtualPath(slot.Key) || slot.LoadingNow) return false;
        var reload = slot.State == LoadState.Loaded;
        slot.Generation++; // queued and running loads of this asset are now stale
        slot.ReloadQueued = false;
        slot.Reloading = reload;
        if (!reload)
        {
            slot.State = LoadState.Loading;
            slot.Error = null;
        }
        var request = slot.CreateRequest(this, reload);
        request.Context.IsSynchronous = true;
        slot.LoadingNow = true;
        try
        {
            request.Run();
            if (request.Error == null)
                while (!request.Finish()) { }
        }
        finally
        {
            slot.LoadingNow = false;
        }
        if (request.Error is { } error)
        {
            request.Discard();
            if (reload)
            {
                slot.Reloading = false;
            }
            else
            {
                slot.State = LoadState.Failed;
                slot.Error = error.Message;
                Raise(slot, AssetEventKind.Failed);
            }
            ExceptionDispatchInfo.Throw(error);
        }
        request.Commit();
        return true;
    }

    /// <summary>
    /// <see cref="Reload(int)"/> for every loaded asset built from <paramref name="path"/> (its own file or a declared
    /// dependency), whatever its type. Returns how many reloads started.
    /// </summary>
    public int ReloadFile(string path)
    {
        if (!_dependents.TryGetValue(ResolvePath(path), out var ids)) return 0;
        var n = 0;
        foreach (var id in ids.ToArray())
            if (Reload(id)) n++;
        return n;
    }

    /// <summary>
    /// Tells the server that the file or folder <paramref name="oldPath"/> was renamed to <paramref name="newPath"/>:
    /// every asset loaded from it (or from a file inside the folder) is re-keyed to the new path and keeps its id,
    /// references and loaded version, so handles stay valid and <see cref="GetPath"/>, saves and later loads use the
    /// new path. Recorded dependencies on the old paths move too. Call it after moving the file; it doesn't touch disk
    /// or rewrite references in other files (see <see cref="AssetReferences.Rewrite(AssetServer, string, string, IEnumerable{string})"/>).
    /// A load or reload in progress is restarted from the new path.
    /// </summary>
    /// <param name="oldPath">The old file or folder path; relative paths resolve against <see cref="Root"/>.</param>
    /// <param name="newPath">The new path.</param>
    /// <returns>How many assets were re-keyed (0 if none was loaded from <paramref name="oldPath"/>).</returns>
    /// <exception cref="ArgumentException">A path is empty or virtual.</exception>
    /// <remarks>
    /// An asset of the same type already cached under a new path is evicted when nothing uses it: it has no
    /// references and isn't pinned, or it failed to load (its file wasn't there). It is unloaded and forgotten by
    /// path, so the renamed asset takes its place; its id stays valid but no longer resolves from the path.
    /// </remarks>
    /// <exception cref="InvalidOperationException">An asset of the same type that is in use (referenced or pinned, and not failed) is already cached under one of the new paths; nothing is changed.</exception>
    public int Rename(string oldPath, string newPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsVirtualPath(oldPath) || IsVirtualPath(newPath))
            throw new ArgumentException("Virtual asset paths can't be renamed.");
        var from = ResolvePath(oldPath).TrimEnd('/');
        var to = ResolvePath(newPath).TrimEnd('/');
        if (string.Equals(from, to, StringComparison.Ordinal)) return 0; // a case-only rename still re-keys

        string? Map(string key) => MapRenamed(key, from, to);

        // Check every type's cache first, so a conflict changes nothing.
        if (PlanRename(from, to, out var moves, out var evict) is { } conflict)
            throw new InvalidOperationException(conflict);

        foreach (var (byPath, id) in evict)
        {
            var slot = _slots[id];
            Unload(slot);
            if (_dependents.TryGetValue(slot.Key, out var own)) own.Remove(id);
            byPath.Remove(slot.Key);
        }
        foreach (var (byPath, key, _, _) in moves) byPath.Remove(key);
        foreach (var (byPath, _, mapped, id) in moves)
        {
            byPath[mapped] = id;
            var slot = _slots[id];
            slot.Key = mapped;
            slot.FullPath = mapped.Replace('/', Path.DirectorySeparatorChar);
        }

        // Dependents: file key -> ids. Move the lists and remap each slot's recorded dependencies.
        var keys = new List<string>();
        foreach (var key in _dependents.Keys)
            if (Map(key) != null) keys.Add(key);
        foreach (var key in keys)
        {
            var ids = _dependents[key];
            _dependents.Remove(key);
            foreach (var id in ids) AddDependent(Map(key)!, id);
        }
        foreach (var slot in _slots)
        {
            if (slot == null) continue;
            for (var i = 0; i < slot.Dependencies.Length; i++)
                if (Map(slot.Dependencies[i]) is { } mapped)
                    slot.Dependencies[i] = mapped;
        }

        // Loads in flight read the old path; start them again from the new one.
        foreach (var (_, _, _, id) in moves)
        {
            var slot = _slots[id];
            if (slot.LoadingNow) continue;
            if (slot.State == LoadState.Loading) StartLoad(slot, reload: false);
            else if (slot.Reloading) StartLoad(slot, reload: true);
        }
        return moves.Count;
    }

    /// <summary>
    /// Why <see cref="Rename"/> from <paramref name="oldPath"/> to <paramref name="newPath"/> would throw (an asset in
    /// use is cached under a new path), or null if it wouldn't. Changes nothing; tools ask before touching any file.
    /// </summary>
    internal string? CheckRename(string oldPath, string newPath)
    {
        if (IsVirtualPath(oldPath) || IsVirtualPath(newPath)) return "Virtual asset paths can't be renamed.";
        var from = ResolvePath(oldPath).TrimEnd('/');
        var to = ResolvePath(newPath).TrimEnd('/');
        return string.Equals(from, to, StringComparison.Ordinal) ? null : PlanRename(from, to, out _, out _);
    }

    private static string? MapRenamed(string key, string from, string to) =>
        PathComparer.Equals(key, from) ? to
        : key.Length > from.Length && key[from.Length] == '/' && PathComparer.Equals(key[..from.Length], from) ? to + key[from.Length..]
        : null;

    /// <summary>The re-keys a rename makes and the unused slots it evicts; a message when an asset in use is in the way.</summary>
    private string? PlanRename(string from, string to, out List<(Dictionary<string, int> ByPath, string Old, string New, int Id)> moves,
        out List<(Dictionary<string, int> ByPath, int Id)> evict)
    {
        moves = [];
        evict = [];
        foreach (var byPath in _ids.Values)
            foreach (var (key, id) in byPath)
                if (MapRenamed(key, from, to) is { } mapped)
                {
                    if (byPath.TryGetValue(mapped, out var existing) && existing != id)
                    {
                        var other = _slots[existing];
                        var unused = other.State == LoadState.Failed || (other.RefCount == 0 && !other.Pinned);
                        if (!unused) return $"Can't rename {key} to {mapped}: an asset in use is already cached under {mapped}.";
                        evict.Add((byPath, existing));
                    }
                    moves.Add((byPath, key, mapped, id));
                }
        return null;
    }

    /// <summary>Gets the asset behind <paramref name="id"/> if it is loaded as <typeparamref name="TAsset"/>.</summary>
    /// <returns>False for invalid ids, ids of another asset type, and assets that aren't loaded (yet).</returns>
    public bool TryGet<TAsset>(int id, [MaybeNullWhen(false)] out TAsset asset) where TAsset : class
    {
        if (id > 0 && id < _slots.Count && _slots[id] is Slot<TAsset> { Asset: { } loaded })
        {
            asset = loaded;
            return true;
        }
        asset = null;
        return false;
    }

    /// <summary>Gets the asset behind <paramref name="id"/> if it is loaded, whatever its type (for tools).</summary>
    public bool TryGetAsset(int id, [NotNullWhen(true)] out object? asset)
    {
        asset = TryGetSlot(id, out var slot) ? slot.AssetObject : null;
        return asset != null;
    }

    internal ILogger Log => _log;

    /// <summary>The asset's load state; <see cref="LoadState.NotLoaded"/> for invalid ids.</summary>
    public LoadState GetState(int id) => TryGetSlot(id, out var slot) ? slot.State : LoadState.NotLoaded;

    /// <summary>Why the asset's last load failed, or <c>null</c> if it isn't <see cref="LoadState.Failed"/>.</summary>
    public string? GetError(int id) => TryGetSlot(id, out var slot) && slot.State == LoadState.Failed ? slot.Error : null;

    /// <summary>The asset's resolved path (see <see cref="ResolvePath"/>), or <c>null</c> for invalid ids.</summary>
    public string? GetPath(int id) => TryGetSlot(id, out var slot) ? slot.Key : null;

    /// <summary>The asset's current reference count; 0 for invalid ids.</summary>
    public int GetRefCount(int id) => TryGetSlot(id, out var slot) ? slot.RefCount : 0;

    // ---------------------------------------------------------------- references

    /// <summary>
    /// Counts the versions of the asset behind <paramref name="id"/>: it goes up by one each time a load or a reload
    /// makes a new version current, and never goes down (also not on unload). Compare two values to tell whether the
    /// asset changed in between, e.g. whether data copied from it (such as spawned scene content) is stale. 0 for an
    /// invalid id or an asset that never finished loading.
    /// </summary>
    public int GetRevision(int id) => TryGetSlot(id, out var slot) ? slot.Revision : 0;

    /// <summary>Adds a reference, e.g. when a second owner keeps the id. It doesn't start a load.</summary>
    /// <exception cref="ArgumentException">The id is invalid.</exception>
    public void AddRef(int id) => GetSlot(id).RefCount++;

    /// <summary>
    /// Drops a reference. At 0, unless pinned, the asset is unloaded and a load in progress is cancelled (its result
    /// is discarded). Releasing an asset with no references does nothing.
    /// </summary>
    /// <exception cref="ArgumentException">The id is invalid.</exception>
    public void Release(int id)
    {
        var slot = GetSlot(id);
        if (slot.RefCount == 0) return;
        slot.RefCount--;
        if (slot.RefCount == 0 && !slot.Pinned)
            Unload(slot);
    }

    /// <summary>Keeps the asset loaded even with no references, e.g. for engine defaults.</summary>
    /// <exception cref="ArgumentException">The id is invalid.</exception>
    public void Pin(int id) => GetSlot(id).Pinned = true;

    /// <summary>Undoes <see cref="Pin"/>. An asset with no references is unloaded at once.</summary>
    /// <exception cref="ArgumentException">The id is invalid.</exception>
    public void Unpin(int id)
    {
        var slot = GetSlot(id);
        slot.Pinned = false;
        if (slot.RefCount == 0)
            Unload(slot);
    }

    /// <summary>
    /// Unloads every <typeparamref name="TAsset"/> regardless of references and pins, and cancels their loads. For a
    /// package's shutdown, e.g. freeing GPU assets before the window closes. Their ids stay valid for loading again.
    /// </summary>
    public void UnloadAll<TAsset>() where TAsset : class
    {
        for (var i = 1; i < _slots.Count; i++)
        {
            if (_slots[i] is not Slot<TAsset> slot) continue;
            slot.RefCount = 0;
            slot.Pinned = false;
            Unload(slot);
        }
    }

    // ---------------------------------------------------------------- per frame

    /// <summary>
    /// Applies hot reloads that have settled, takes finished worker loads, runs main-thread finishing under the budget,
    /// starts queued loads, and publishes this frame's <see cref="Events"/>. <see cref="AssetsPlugin"/> calls it
    /// every frame in <see cref="Phase.First"/>; call it yourself only for a server you created.
    /// </summary>
    public void Update()
    {
        if (_disposed) return;
        if (Volatile.Read(ref _hasChanges) != 0)
            ApplyFileChanges();

        while (_completed.TryDequeue(out var done))
        {
            _inFlight--;
            if (done.IsStale) done.Discard();
            else if (done.Error != null) Fail(done);
            else _finishing.Enqueue(done);
        }

        if (_finishing.Count > 0)
            RunFinishing();

        Dispatch();

        // Publish what was raised since the last update (loads, failures, reloads, and LoadNow results).
        (_events, _nextEvents) = (_nextEvents, _events);
        _nextEvents.Clear();
    }

    /// <summary>
    /// Stops the file watcher and drops loads that haven't finished: their partial results are passed to their loader's
    /// <see cref="IAssetLoader{TAsset}.Unload"/>, waiting briefly for loads still running on workers. Loaded assets are
    /// not unloaded. Call from the main thread.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher?.Dispose();
        _watcher = null;
        _pending.Clear(); // never started: nothing to free

        while (_finishing.TryDequeue(out var waiting))
            waiting.Discard();
        // Workers still running enqueue their results when done; free them here, on the main thread, so decoded CPU
        // data isn't leaked. Bounded, so a stuck loader can't hang shutdown.
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
        while (true)
        {
            while (_completed.TryDequeue(out var late))
            {
                _inFlight--;
                late.Discard();
            }
            if (_inFlight <= 0) break;
            if (Stopwatch.GetTimestamp() > deadline)
            {
                _log.LogWarning("{Count} asset loads were still running at shutdown; their results are left to the GC", _inFlight);
                break;
            }
            Thread.Sleep(1);
        }
        (Files as IDisposable)?.Dispose();
    }

    private void RunFinishing()
    {
        var start = Stopwatch.GetTimestamp();
        // Each request gets at most one call per frame, so a loader that keeps returning false can't spin here.
        for (var n = _finishing.Count; n > 0; n--)
        {
            var request = _finishing.Dequeue();
            if (request.IsStale)
            {
                request.Discard();
                continue;
            }
            if (!request.Finish())
                _finishing.Enqueue(request); // more work next frame
            else if (request.Error != null)
                Fail(request);
            else
                request.Commit();

            if (Stopwatch.GetTimestamp() - start >= _budgetTicks)
                break;
        }
    }

    private void Dispatch()
    {
        while (_inFlight < _maxConcurrent && _pending.TryDequeue(out var request))
        {
            if (request.IsStale) continue; // nothing ran yet, so nothing to discard
            _inFlight++;
            ThreadPool.UnsafeQueueUserWorkItem(request, preferLocal: false);
        }
    }

    private void StartLoad(Slot slot, bool reload)
    {
        EnsureWatcher();
        slot.Generation++;
        if (reload)
        {
            slot.Reloading = true;
        }
        else
        {
            slot.State = LoadState.Loading;
            slot.Error = null;
        }
        slot.ReloadQueued = false;
        _pending.Enqueue(slot.CreateRequest(this, reload));
        Dispatch();
    }

    private void Fail(Request request)
    {
        request.Discard();
        var slot = request.Slot;
        var error = request.Error!;
        if (request.IsReload)
        {
            slot.Reloading = false;
            _log.LogError("Reloading {Path} failed; keeping the previous version: {Reason}", slot.Key, error.Message);
        }
        else
        {
            slot.State = LoadState.Failed;
            slot.Error = error.Message;
            // Still watch what it read, so fixing a dependency retries it.
            SetDependencies(slot, request.Context.Dependencies);
            _log.LogError(error, "Loading {Path} as {Type} failed: {Reason}", slot.Key, slot.AssetType.Name, error.Message);
            Raise(slot, AssetEventKind.Failed);
        }
        if (slot.ReloadQueued)
            Reload(slot);
    }

    /// <summary>Called by a request once its result is the asset's current version.</summary>
    private void Committed(Slot slot, bool replaced, List<string> dependencies)
    {
        slot.State = LoadState.Loaded;
        slot.Error = null;
        slot.Reloading = false;
        slot.Revision++;
        SetDependencies(slot, dependencies);
        Raise(slot, replaced ? AssetEventKind.Reloaded : AssetEventKind.Loaded);
        if (replaced) _log.LogInformation("Reloaded {Path}", slot.Key);
        if (slot.ReloadQueued)
            Reload(slot);
    }

    private void Unload(Slot slot)
    {
        slot.Generation++; // cancels queued and running loads
        slot.Reloading = false;
        slot.ReloadQueued = false;
        slot.Error = null;
        if (slot.State == LoadState.NotLoaded) return;
        var published = slot.State is LoadState.Loaded or LoadState.Failed; // a cancelled load was never announced
        slot.State = LoadState.NotLoaded;
        slot.UnloadAsset();
        SetDependencies(slot, null);
        if (published) Raise(slot, AssetEventKind.Unloaded);
    }

    private void Raise(Slot slot, AssetEventKind kind) => _nextEvents.Add(new AssetEvent(slot.Id, kind, slot.AssetType));

    // ---------------------------------------------------------------- hot reload

    private void EnsureWatcher()
    {
        if (!HotReload || _watcherTried || _disposed) return;
        _watcherTried = true;
        try
        {
            _watcher = Files.Watch(Root, OnFileChanged, OnWatcherError);
            if (_watcher == null)
                _log.LogInformation("Hot reload is on but {Provider} can't watch files; nothing is watched", Files.GetType().Name);
            else
                _log.LogInformation("Hot reload watching {Root}", Root);
        }
        catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            _log.LogWarning("Hot reload is off: could not watch {Root}: {Reason}", Root, e.Message);
            _watcher = null;
        }
    }

    // Watcher thread: record the change; the main thread picks it up after the debounce.
    private void OnFileChanged(string path)
    {
        string key;
        try { key = ToKey(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException) { return; }
        lock (_changeLock)
        {
            _changes[key] = Stopwatch.GetTimestamp();
            _hasChanges = 1;
        }
    }

    private void OnWatcherError(Exception e) =>
        _log.LogWarning("Hot reload watcher error (some changes may be missed): {Reason}", e.Message);

    private void ApplyFileChanges()
    {
        var now = Stopwatch.GetTimestamp();
        var debounce = _debounceTicks;
        lock (_changeLock)
        {
            foreach (var (key, time) in _changes)
                if (now - time >= debounce)
                    _readyChanges.Add(key);
            foreach (var key in _readyChanges)
                _changes.Remove(key);
            if (_changes.Count == 0)
                _hasChanges = 0;
        }

        foreach (var key in _readyChanges)
        {
            if (!_dependents.TryGetValue(key, out var ids)) continue;
            foreach (var id in ids)
            {
                var slot = _slots[id];
                switch (slot.State)
                {
                    case LoadState.Loaded:
                    case LoadState.Loading:
                        Reload(slot);
                        break;
                    case LoadState.Failed when slot.RefCount > 0 || slot.Pinned:
                        _log.LogInformation("{Path} changed; retrying its load", slot.Key);
                        StartLoad(slot, reload: false);
                        break;
                }
            }
        }
        _readyChanges.Clear();
    }

    private void Reload(Slot slot)
    {
        slot.ReloadQueued = false;
        switch (slot.State)
        {
            case LoadState.Loaded when !slot.Reloading:
                StartLoad(slot, reload: true);
                break;
            case LoadState.Loaded:  // a reload is running and may have read the old file
            case LoadState.Loading: // the first load may have read the old file
                slot.ReloadQueued = true;
                break;
            case LoadState.Failed:
                StartLoad(slot, reload: false);
                break;
        }
    }

    private void SetDependencies(Slot slot, List<string>? dependencies)
    {
        foreach (var old in slot.Dependencies)
            if (_dependents.TryGetValue(old, out var ids))
                ids.Remove(slot.Id);
        // The asset's own file is always a dependent entry (added with the slot) and must never be removed here, so a
        // loader declaring it as a dependency is ignored; duplicates are dropped too.
        slot.Dependencies = dependencies is { Count: > 0 }
            ? dependencies.Where(d => !PathComparer.Equals(d, slot.Key)).Distinct(PathComparer).ToArray()
            : [];
        foreach (var dep in slot.Dependencies)
            AddDependent(dep, slot.Id);
    }

    private void AddDependent(string key, int id)
    {
        if (!_dependents.TryGetValue(key, out var ids))
            _dependents[key] = ids = [];
        if (!ids.Contains(id)) ids.Add(id);
    }

    // ---------------------------------------------------------------- slots

    private Slot<TAsset> GetOrCreateSlot<TAsset>(string path) where TAsset : class
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_loaders.ContainsKey(typeof(TAsset))) TryProvideLoader(typeof(TAsset));
        if (!_loaders.TryGetValue(typeof(TAsset), out var loader))
            throw new InvalidOperationException($"No asset loader is registered for {typeof(TAsset).Name}. Is its plugin added?");
        var key = ResolvePath(path);
        if (!_ids.TryGetValue(typeof(TAsset), out var byPath))
            _ids[typeof(TAsset)] = byPath = new Dictionary<string, int>(PathComparer);
        if (byPath.TryGetValue(key, out var id))
            return (Slot<TAsset>)_slots[id];

        var slot = new Slot<TAsset>((IAssetLoader<TAsset>)loader, _slots.Count, key, IsVirtualPath(path) ? path : Path.GetFullPath(path, Root));
        _slots.Add(slot);
        byPath[key] = slot.Id;
        AddDependent(key, slot.Id); // its own file
        EnsureWatcher();
        return slot;
    }

    private bool TryGetSlot(int id, [NotNullWhen(true)] out Slot? slot)
    {
        slot = id > 0 && id < _slots.Count ? _slots[id] : null;
        return slot != null;
    }

    private Slot GetSlot(int id) =>
        TryGetSlot(id, out var slot) ? slot : throw new ArgumentException($"Invalid asset id {id}.", nameof(id));

    /// <summary>One (path, type) pair: its state, references and current version.</summary>
    private abstract class Slot(int id, string key, string fullPath, Type assetType)
    {
        public readonly int Id = id;
        public string Key = key;           // changed only by Rename
        public string FullPath = fullPath;  // changed only by Rename
        public readonly Type AssetType = assetType;
        public LoadState State;
        public string? Error;
        public int RefCount;
        public bool Pinned;
        public int Generation;   // bumped by every new load and by unloading; older requests are stale
        public int Revision;     // bumped each time a version is committed (load or reload); see GetRevision
        public bool Reloading;   // a hot reload of a Loaded asset is in progress
        public bool ReloadQueued; // a change arrived while loading/reloading; reload again when done
        public bool LoadingNow;   // inside LoadNow's Run/Finish; a nested LoadNow of it returns the id instead of recursing
        public string[] Dependencies = [];

        public abstract Request CreateRequest(AssetServer server, bool reload);
        public abstract void UnloadAsset();
        public abstract object? AssetObject { get; }
    }

    /// <summary>A loaded (or loading) <typeparamref name="TAsset"/> and the loader that made it.</summary>
    private sealed class Slot<TAsset>(IAssetLoader<TAsset> loader, int id, string key, string fullPath)
        : Slot(id, key, fullPath, typeof(TAsset)) where TAsset : class
    {
        public IAssetLoader<TAsset> Loader = loader; // the loader that made Asset; unloads it
        public TAsset? Asset;
        public override object? AssetObject => Asset;

        public override Request CreateRequest(AssetServer server, bool reload) => new Request<TAsset>(server, this, reload);

        public override void UnloadAsset()
        {
            var asset = Asset;
            Asset = null;
            if (asset != null) Loader.Unload(asset);
        }
    }

    /// <summary>One load attempt. Runs on a worker, then finishes and commits on the main thread.</summary>
    private abstract class Request(AssetServer server, Slot slot, bool reload) : IThreadPoolWorkItem
    {
        protected readonly AssetServer Server = server;
        public readonly Slot Slot = slot;
        public readonly int Generation = slot.Generation;
        public readonly bool IsReload = reload;
        // The file read may be an import product (.yeti/imports.json); the slot's key and path stay the source's.
        public readonly AssetLoadContext Context = new(server.Redirects.Resolve(slot.FullPath), reload, server.Files, server.Root);
        public Exception? Error;

        public bool IsStale => Generation != Slot.Generation || Server._disposed;

        public void Execute()
        {
            Run();
            Server._completed.Enqueue(this);
        }

        public abstract void Run();
        public abstract bool Finish();
        public abstract void Commit();
        public abstract void Discard();
    }

    /// <summary>A load of a <typeparamref name="TAsset"/>: read on a worker, finished on the main thread.</summary>
    private sealed class Request<TAsset>(AssetServer server, Slot<TAsset> slot, bool reload)
        : Request(server, slot, reload) where TAsset : class
    {
        private readonly Slot<TAsset> _slot = slot;
        // The loader registered now: a replacement (Register with replace) applies from the next load on.
        private readonly IAssetLoader<TAsset> _loader =
            server._loaders.TryGetValue(typeof(TAsset), out var current) ? (IAssetLoader<TAsset>)current : slot.Loader;
        private TAsset? _result;

        public override void Run()
        {
            try
            {
                var extensions = _loader.Extensions;
                if (extensions.Count > 0)
                {
                    var ext = Path.GetExtension(Context.Path);
                    var ok = false;
                    for (var i = 0; i < extensions.Count && !ok; i++)
                        ok = string.Equals(extensions[i], ext, StringComparison.OrdinalIgnoreCase);
                    if (!ok)
                        throw new NotSupportedException(
                            $"Can't load '{ext}' files as {typeof(TAsset).Name} ({Context.Path}); expected {string.Join(", ", extensions)}.");
                }
                _result = _loader.LoadOnWorker(Context)
                    ?? throw new InvalidDataException($"The {typeof(TAsset).Name} loader returned nothing for {Context.Path}.");
            }
            catch (Exception e)
            {
                Error = e;
            }
        }

        public override bool Finish()
        {
            try
            {
                return _loader.FinishOnMainThread(_result!, Context);
            }
            catch (Exception e)
            {
                Error = e;
                return true;
            }
        }

        public override void Commit()
        {
            var old = _slot.Asset;
            var oldLoader = _slot.Loader;
            _slot.Asset = _result;
            _slot.Loader = _loader;
            _result = null;
            if (old != null && !ReferenceEquals(old, _slot.Asset))
                oldLoader.Unload(old);
            Server.Committed(_slot, replaced: IsReload && old != null, Context.Dependencies);
        }

        public override void Discard()
        {
            var result = _result;
            _result = null;
            if (result == null) return;
            try
            {
                _loader.Unload(result);
            }
            catch (Exception e)
            {
                Server._log.LogWarning("Unloading a discarded {Type} ({Path}) failed: {Reason}", typeof(TAsset).Name, _slot.Key, e.Message);
            }
        }
    }
}
