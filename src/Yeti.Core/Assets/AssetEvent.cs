namespace Yeti.Assets;

/// <summary>Where an asset is in its life, as reported by <see cref="AssetServer.GetState"/>.</summary>
public enum LoadState
{
    /// <summary>Never loaded, or unloaded after its last reference was released. Also returned for unknown ids.</summary>
    NotLoaded,

    /// <summary>A load is queued or running. <see cref="AssetServer.TryGet{TAsset}"/> returns false.</summary>
    Loading,

    /// <summary>Ready. It stays in this state while a hot reload runs; the old version is served until the new one is ready.</summary>
    Loaded,

    /// <summary>The load failed; see <see cref="AssetServer.GetError"/>. Loading it again retries.</summary>
    Failed,
}

/// <summary>What happened to an asset, in an <see cref="AssetEvent"/>.</summary>
public enum AssetEventKind
{
    /// <summary>The asset finished loading and <see cref="AssetServer.TryGet{TAsset}"/> now returns it.</summary>
    Loaded,

    /// <summary>The load failed. The asset is in <see cref="LoadState.Failed"/>.</summary>
    Failed,

    /// <summary>
    /// A hot reload replaced the asset under the same id. Anything derived from the old version (spawned entities,
    /// cached lookups) is the game's to refresh.
    /// </summary>
    Reloaded,
}

/// <summary>A load, failure or hot reload, read from <see cref="AssetServer.Events"/>.</summary>
/// <param name="Id">The asset's id.</param>
/// <param name="Kind">What happened.</param>
/// <param name="AssetType">The asset type it was loaded as (the <c>TAsset</c> of its loader).</param>
public readonly record struct AssetEvent(int Id, AssetEventKind Kind, Type AssetType)
{
    /// <summary>Whether the event is about an asset loaded as <typeparamref name="TAsset"/>.</summary>
    public bool Is<TAsset>() where TAsset : class => AssetType == typeof(TAsset);
}
