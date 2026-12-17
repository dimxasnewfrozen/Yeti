namespace Yeti.Assets;

/// <summary>
/// A typed handle to an asset managed by <see cref="AssetServer"/> (<c>Texture</c>, <c>Model</c>, <c>Font</c>,
/// <c>Mesh</c>, <c>TileMapHandle</c>, ...). Scenes save a handle field as its asset's path and, when loading, load
/// that path again and rebuild the handle, so handles in components survive save and load.
/// </summary>
/// <typeparam name="TSelf">The handle struct itself.</typeparam>
/// <remarks>
/// A handle whose asset has no path (for example a texture made with <c>Textures.Create</c>) can't be saved; scenes
/// write it as empty and log a warning. Built-in procedural assets use virtual paths
/// (<see cref="AssetServer.VirtualScheme"/>) so they can be saved.
/// </remarks>
public interface IAssetHandle<TSelf> where TSelf : struct, IAssetHandle<TSelf>
{
    /// <summary>The <see cref="AssetServer"/> id this handle refers to; 0 or negative means none.</summary>
    int AssetId { get; }

    /// <summary>The asset type its loader was registered with (<see cref="AssetServer.Register{TAsset}(IAssetLoader{TAsset})"/>).</summary>
    static abstract Type AssetType { get; }

    /// <summary>Builds a handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>.</summary>
    static abstract TSelf FromAssetId(int id);
}
