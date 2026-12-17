using Yeti.Assets;

namespace Yeti.Tiled;

/// <summary>
/// Adds Tiled map support: registers the map loader on the app's <see cref="AssetServer"/> and inserts the
/// <see cref="TileMaps"/> resource. Headless; safe on servers.
/// </summary>
public sealed class TiledPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app) => app.Resources.GetOrInsert(() => new TileMaps(app.Resources.Require<AssetServer>("TiledPlugin",
        "It comes from Core's AssetsPlugin: keep DefaultPlugins.Assets in AppConfig.DefaultPlugins, or add your own AssetsPlugin through AppConfig.EarlyPlugins.")));
}
