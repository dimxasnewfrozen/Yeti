using Yeti.Assets;

namespace Yeti.Tiled;

/// <summary>
/// Loads Tiled maps for the <see cref="AssetServer"/>. Pure data, so it runs entirely on the worker; external tilesets
/// are declared as dependencies, so editing one hot-reloads the maps that use it.
/// </summary>
internal sealed class TileMapLoader : IAssetLoader<TileMap>
{
    private static readonly string[] MapExtensions = [".tmx", ".tmj", ".json"];

    public IReadOnlyList<string> Extensions => MapExtensions;

    public TileMap? LoadOnWorker(AssetLoadContext context) => TiledLoader.Load(context.Path, context);
}
