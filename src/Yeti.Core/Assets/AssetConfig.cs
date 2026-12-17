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
    /// Whether changed files are reloaded while the app runs. <c>null</c> (the default) means on when a debugger is
    /// attached or the game's entry assembly is a Debug build, and off otherwise.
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
    /// Where asset files are read from. <c>null</c> (the default) means the disk (<see cref="DiskFileProvider"/>).
    /// Use a <see cref="ZipFileProvider"/> for a packed build, a <see cref="LayeredFileProvider"/> to let loose files
    /// or mods override it, or any other <see cref="IFileProvider"/>. Hot reload works only with providers that
    /// support <see cref="IFileProvider.Watch"/>. If the provider is <see cref="IDisposable"/>, the asset server
    /// disposes it when it is disposed.
    /// </summary>
    /// <remarks>With a non-disk provider set <see cref="Root"/> explicitly: its default checks the disk for an
    /// <c>assets</c> folder.</remarks>
    public IFileProvider? Files { get; init; }

    /// <summary>The root directory after applying the default (an absolute path).</summary>
    internal string ResolveRoot()
    {
        if (!string.IsNullOrEmpty(Root))
            return Path.GetFullPath(Root, AppContext.BaseDirectory);
        var assets = Path.Combine(AppContext.BaseDirectory, "assets");
        return Path.GetFullPath(Directory.Exists(assets) ? assets : AppContext.BaseDirectory);
    }

    /// <summary>Whether hot reload is on, after applying the default.</summary>
    internal bool ResolveHotReload()
    {
        if (HotReload is { } explicitValue) return explicitValue;
        if (Debugger.IsAttached) return true;
        var debuggable = Assembly.GetEntryAssembly()?.GetCustomAttribute<DebuggableAttribute>();
        return debuggable?.IsJITOptimizerDisabled ?? false;
    }
}
