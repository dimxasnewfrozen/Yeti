namespace Yeti.Tiled;

/// <summary>Adds Tiled map support: inserts the <see cref="TileMaps"/> resource. Headless; safe on servers.</summary>
public sealed class TiledPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app) => app.Resources.GetOrInsert(() => new TileMaps());
}
