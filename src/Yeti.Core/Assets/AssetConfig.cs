using System.Diagnostics;
using System.Reflection;

namespace Yeti.Assets;

/// <summary>Settings for the <see cref="AssetServer"/>. Set through <see cref="AppConfig.Assets"/>.</summary>
public sealed record AssetConfig
{
    /// <summary>
    /// The directory relative asset paths resolve against. <c>null</c> (the default) means
    /// <c>&lt;AppContext.BaseDirectory&gt;/assets</c> if that directory exists, otherwise the base directory.
    /// </summary>
    public string? Root { get; init; }

    /// <summary>
    /// Whether changed files are reloaded while the app runs. <c>null</c> (the default) means off in a build published
    /// with Yeti.Build (it records that in runtimeconfig.json; <c>-p:YetiHotReload=true</c> keeps it on), and otherwise
    /// on when a debugger is attached or the game's entry assembly is a Debug build, and off otherwise.
    /// </summary>
    public bool? HotReload { get; init; }

    /// <summary>The most loads that run on thread-pool workers at once. At least 1. Default 4.</summary>
    public int MaxConcurrentLoads { get; init; } = 4;

    /// <summary>
    /// Milliseconds per frame spent on main-thread finishing work (<see cref="IAssetLoader{TAsset}.FinishOnMainThread"/>,
    /// e.g. GPU uploads). At least one asset is finished per frame even if it takes longer. Default 4.
    /// </summary>
    public double MainThreadBudgetMs { get; init; } = 4;

    /// <summary>
    /// How long a changed file must stay unchanged before hot reload reloads it, in milliseconds, so an editor that saves
    /// in several writes triggers one reload. Default 100. Tests that drive hot reload through a provider's
    /// <see cref="IFileProvider.Watch"/> set 0, so a change is applied at the next <see cref="AssetServer.Update"/>.
    /// </summary>
    public double HotReloadDelayMs { get; init; } = 100;

    /// <summary>
    /// Where asset files are read from. <c>null</c> (the default) means the asset pack when one exists (see
    /// <see cref="PackFile"/>), else the disk (<see cref="DiskFileProvider"/>).
    /// Use a <see cref="ZipFileProvider"/> for a packed build, a <see cref="LayeredFileProvider"/> to let loose files
    /// or mods override it, or any other <see cref="IFileProvider"/>. Hot reload works only with providers that
    /// support <see cref="IFileProvider.Watch"/>. If the provider is <see cref="IDisposable"/>, the asset server
    /// disposes it when it is disposed.
    /// </summary>
    /// <remarks>With a non-disk provider set <see cref="Root"/> explicitly: its default checks the disk for an
    /// <c>assets</c> folder.</remarks>
    public IFileProvider? Files { get; init; }

    /// <summary>
    /// The most samples (and splat texels) per side a <c>.terrain</c> asset may declare; larger files fail to load
    /// before anything is allocated. Default <see cref="Terrains.TerrainFile.DefaultMaxLoadSamples"/> (4097); raise it,
    /// up to <see cref="Terrains.TerrainData.MaxSamples"/>, when the game ships bigger terrains.
    /// </summary>
    public int MaxTerrainSamples { get; init; } = Terrains.TerrainFile.DefaultMaxLoadSamples;

    /// <summary>The asset pack file name the build writes by default (<c>-p:YetiAssetPack=zip</c>, Yeti.Build).</summary>
    public const string DefaultPackFile = "assets.yetipak";

    /// <summary>The runtime option (runtimeconfig.json) through which Yeti.Build records a non-default pack file name.</summary>
    internal const string PackFileOption = "Yeti.Assets.PackFile";

    /// <summary>The runtime switch through which Yeti.Build turns hot reload off (or on) in published builds.</summary>
    internal const string HotReloadSwitch = "Yeti.Assets.HotReload";

    /// <summary>
    /// The asset pack used automatically when <see cref="Files"/> isn't set: a zip archive of the asset folder, relative
    /// to <see cref="AppContext.BaseDirectory"/>. Yeti.Build writes it when a game is published with
    /// <c>-p:YetiAssetPack=zip</c>. <c>null</c> (the default) means the name the build recorded, else
    /// <see cref="DefaultPackFile"/>; an empty string turns the detection off.
    /// </summary>
    /// <remarks>
    /// When the file exists, assets are read through a <see cref="ZipFileProvider"/> over it, mounted at
    /// <see cref="Root"/> (by default <c>&lt;AppContext.BaseDirectory&gt;/assets</c>, whether or not that folder
    /// exists). In a Debug build (a debugger is attached or the entry assembly isn't optimized) with that folder
    /// present, loose files win: the disk is layered over the pack (<see cref="LayeredFileProvider"/>). To choose
    /// anything else, set <see cref="Files"/>.
    /// </remarks>
    public string? PackFile { get; init; }

    /// <summary>The root directory after applying the default (an absolute path).</summary>
    internal string ResolveRoot()
    {
        if (!string.IsNullOrEmpty(Root))
            return Path.GetFullPath(Root, AppContext.BaseDirectory);
        var assets = Path.Combine(AppContext.BaseDirectory, "assets");
        return Path.GetFullPath(Directory.Exists(assets) ? assets : AppContext.BaseDirectory);
    }

    /// <summary>
    /// The root and file provider after applying the defaults: <see cref="Files"/> when set, else the asset pack when
    /// one exists (see <see cref="PackFile"/>), else the disk. <c>Pack</c> is the pack's path when one is used.
    /// </summary>
    /// <exception cref="InvalidDataException">The pack exists but isn't a zip archive.</exception>
    internal (string Root, IFileProvider Files, string? Pack) ResolveSource()
    {
        if (Files is not null) return (ResolveRoot(), Files, null);
        var name = PackFile ?? (AppContext.GetData(PackFileOption) as string is { Length: > 0 } recorded ? recorded : DefaultPackFile);
        var pack = name.Length > 0 ? Path.GetFullPath(name, AppContext.BaseDirectory) : null;
        if (pack is null || !File.Exists(pack)) return (ResolveRoot(), DiskFileProvider.Instance, null);

        var root = Path.GetFullPath(string.IsNullOrEmpty(Root) ? "assets" : Root, AppContext.BaseDirectory);
        ZipFileProvider zip;
        try { zip = new ZipFileProvider(pack, root); }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException($"The asset pack {pack} isn't a zip archive ({e.Message}). Delete it, or set AssetConfig.PackFile = \"\" to ignore it.", e);
        }
        return IsDebugBuild() && Directory.Exists(root)
            ? (root, new LayeredFileProvider(DiskFileProvider.Instance, zip), pack) // Debug: loose files win
            : (root, zip, pack);
    }

    /// <summary>Whether hot reload is on, after applying the default.</summary>
    internal bool ResolveHotReload()
    {
        if (HotReload is { } explicitValue) return explicitValue;
        if (AppContext.TryGetSwitch(HotReloadSwitch, out var published)) return published; // a published build (Yeti.Build)
        return IsDebugBuild();
    }

    /// <summary>A debugger is attached, or the game's entry assembly is a Debug (unoptimized) build.</summary>
    private static bool IsDebugBuild()
    {
        if (Debugger.IsAttached) return true;
        var debuggable = Assembly.GetEntryAssembly()?.GetCustomAttribute<DebuggableAttribute>();
        return debuggable?.IsJITOptimizerDisabled ?? false;
    }
}
