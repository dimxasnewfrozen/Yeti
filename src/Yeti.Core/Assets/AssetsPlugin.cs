namespace Yeti.Assets;

/// <summary>
/// Adds the <see cref="AssetServer"/> and <see cref="DataAssets"/> resources, configured from <see cref="AppConfig.Assets"/>, and the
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
        if (!server.TryGetLoader<Scatter.ScatterData>(out _)) server.Register(new Scatter.ScatterDataLoader()); // M18: .scatter files (headless)
        app.AddSystem(Phase.First, new AssetUpdateSystem(server), SystemOrder.Engine);
        app.OnShutdown(_ => server.Dispose());
    }

    private sealed class AssetUpdateSystem(AssetServer server) : GameSystem
    {
        protected override void OnUpdate() => server.Update();
    }
}
