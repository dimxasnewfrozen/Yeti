namespace Yeti.Assets;

/// <summary>
/// Adds the <see cref="AssetServer"/>, <see cref="DataAssets"/> and <see cref="Terrains.TerrainQueries"/> resources (and the <c>.terrain</c> loader), configured from <see cref="AppConfig.Assets"/>, and the
/// <see cref="Phase.First"/> system that finishes loads, applies hot reloads and publishes
/// <see cref="AssetServer.Events"/>. <see cref="App"/> adds it automatically unless <see cref="AppConfig.DefaultPlugins"/> leaves it out; it is headless and runs on servers.
/// </summary>
public sealed class AssetsPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var server = app.Resources.GetOrInsert(() => new AssetServer(app.Config.Assets, app.CreateLogger<AssetServer>()));
        app.Resources.GetOrInsert(() => new DataAssets(server, app.CreateLogger<DataAssets>()));
        // Heightfield terrains (.terrain files and yeti:terrain/flat paths), headless; a loader the game registered first is kept.
        if (!server.HasLoader<Terrains.TerrainData>()) server.Register(new Terrains.TerrainLoader(app.Config.Assets.MaxTerrainSamples));
        app.Resources.GetOrInsert(() => new Terrains.TerrainQueries(app.World, server));
        if (!server.TryGetLoader<Scatter.ScatterData>(out _)) server.Register(new Scatter.ScatterDataLoader()); // .scatter files (headless)
        // Clip lengths and events of .gltf/.glb files without animating them (servers' attack windows), headless.
        if (!server.HasLoader<Animation.AnimationTiming>()) server.Register(new Animation.AnimationTimingLoader(app.CreateLogger<Animation.AnimationTiming>()));
        app.AddSystem(Phase.First, new AssetUpdateSystem(server), SystemOrder.Engine);
        app.OnShutdown(_ => server.Dispose());
    }

    /// <summary>Finishes loads and applies hot reloads each frame.</summary>
    private sealed class AssetUpdateSystem(AssetServer server) : GameSystem
    {
        protected override void OnUpdate() => server.Update();
    }
}
