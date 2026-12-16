namespace Yeti.Client;

/// <summary>
/// Opens a raylib window and makes it drive the app with <see cref="RaylibRunner"/>.
/// Do not add this plugin to dedicated-server builds.
/// </summary>
public sealed class ClientPlugin(WindowConfig? window = null) : IPlugin
{
    /// <summary>Creates the plugin with default window settings.</summary>
    public ClientPlugin() : this(null) { }

    /// <inheritdoc />
    public void Build(App app)
    {
        var config = window ?? new WindowConfig();
        app.Resources.Insert(config);
        app.Runner = new RaylibRunner(config);
    }
}
