using Yeti.Systems;

namespace Yeti.Net;

/// <summary>
/// Makes the app an authoritative game server: adds the <see cref="NetServer"/>, <see cref="NetEndpoint"/>
/// and <see cref="NetEvents"/> resources, a receive system in <see cref="Phase.First"/> at
/// <see cref="SystemOrder.Engine"/> and a flush system at the end of <see cref="Phase.PostUpdate"/>
/// (<see cref="SystemOrder.Final"/>). Headless. A dedicated server is <see cref="HeadlessRunner"/> + this plugin.
/// </summary>
/// <remarks>
/// The server starts listening on the first frame, so messages registered while building the app (in any plugin's
/// Build, before or after this one) are included. On app shutdown connected clients are told the server shut down
/// and the socket closes. For an app that is the server and also plays (a listen server, "host mode"), set
/// <see cref="NetServerConfig.LocalPlayer"/>: the local player joins as a client with no socket, and the plugin also
/// tags the entities it owns <see cref="LocallyOwned"/> in <see cref="Phase.PreUpdate"/> (at
/// <see cref="SystemOrder.Final"/>), after every fixed step (<see cref="Phase.FixedUpdate"/> at
/// <see cref="SystemOrder.Final"/>) and in <see cref="Phase.PostUpdate"/> (at <see cref="SystemOrder.Engine"/>). Don't
/// add <see cref="NetClientPlugin"/> to the same app: both would own the one world.
/// </remarks>
public sealed class NetServerPlugin : IPlugin
{
    private readonly NetServerConfig? _config; // null: the project's

    /// <summary>
    /// Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), which must name the
    /// <see cref="NetServerConfig.GameId"/>.
    /// </summary>
    public NetServerPlugin() { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Server settings. A copy is taken, so later edits to it don't apply.</param>
    public NetServerPlugin(NetServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config with { };
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The app already has a network endpoint.</exception>
    /// <exception cref="ArgumentException">A config value is out of range.</exception>
    public void Build(App app)
    {
        if (app.Resources.Contains<NetEndpoint>())
            throw new InvalidOperationException(
                "The app already has a network endpoint. An app is a server or a client; for a server that also plays (a listen server), set NetServerConfig.LocalPlayer instead of adding NetClientPlugin.");
        var config = ProjectPackages.Settings(app, _config, static () => new NetServerConfig { GameId = "" });
        var server = new NetServer(app, config);
        app.Resources.Insert(server);
        app.Resources.Insert<NetEndpoint>(server);
        app.Resources.Insert(server.Events);
        app.AddSystem(Phase.First, new NetReceiveSystem(server), SystemOrder.Engine);
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(server.AdvanceInputs), SystemOrder.Engine);
        app.AddSystem(Phase.PostUpdate, new ActionSystem(server.SendSnapshots), SystemOrder.Final - 100);
        app.AddSystem(Phase.PostUpdate, new NetSendSystem(server), SystemOrder.Final);
        if (config.LocalPlayer)
        {
            // Ownership changes made by gameplay in PreUpdate (spawning players) show in this frame's fixed steps;
            // later ones before rendering.
            app.AddSystem(Phase.PreUpdate, new ActionSystem(server.TagLocalOwnership), SystemOrder.Final);
            // After each fixed step's gameplay, so entities a step spawns are tagged for the next step of this frame.
            app.AddSystem(Phase.FixedUpdate, new ActionSystem(server.TagLocalOwnership), SystemOrder.Final);
            app.AddSystem(Phase.PostUpdate, new ActionSystem(server.TagLocalOwnership), SystemOrder.Engine);
        }
        app.OnShutdown(_ => server.Shutdown());
    }
}

/// <summary>
/// Makes the app a network client: adds the <see cref="NetClient"/>, <see cref="NetEndpoint"/> and
/// <see cref="NetEvents"/> resources, a receive system in <see cref="Phase.First"/> at
/// <see cref="SystemOrder.Engine"/> and a flush system at the end of <see cref="Phase.PostUpdate"/>
/// (<see cref="SystemOrder.Final"/>). Headless; works in tools and bots as well as rendered clients.
/// </summary>
/// <remarks>
/// With <see cref="NetClientConfig.Address"/> set, the client connects on the first frame; otherwise call
/// <see cref="NetClient.Connect(string, int)"/>. On app shutdown the client disconnects politely, so the server sees
/// <see cref="DisconnectCause.Remote"/> at once instead of a timeout. An app is a server or a client; for a server
/// that also plays, see <see cref="NetServerConfig.LocalPlayer"/>.
/// </remarks>
public sealed class NetClientPlugin : IPlugin
{
    private readonly NetClientConfig? _config; // null: the project's

    /// <summary>
    /// Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), which must name the
    /// <see cref="NetClientConfig.GameId"/>.
    /// </summary>
    public NetClientPlugin() { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Client settings. A copy is taken, so later edits to it don't apply.</param>
    public NetClientPlugin(NetClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config with { };
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The app already has a network endpoint.</exception>
    /// <exception cref="ArgumentException">A config value is out of range.</exception>
    public void Build(App app)
    {
        if (app.Resources.Contains<NetEndpoint>())
            throw new InvalidOperationException(
                "The app already has a network endpoint. An app is a server or a client; for a server that also plays (a listen server), set NetServerConfig.LocalPlayer on the server instead of adding NetClientPlugin.");
        var config = ProjectPackages.Settings(app, _config, static () => new NetClientConfig { GameId = "" });
        var client = new NetClient(app, config);
        app.Resources.Insert(client);
        app.Resources.Insert<NetEndpoint>(client);
        app.Resources.Insert(client.Events);
        app.AddSystem(Phase.First, new NetReceiveSystem(client), SystemOrder.Engine);
        app.AddSystem(Phase.PreUpdate, new ActionSystem(client.ApplySnapshots), SystemOrder.Engine);
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(client.SendInputs), SystemOrder.Final);
        app.AddSystem(Phase.PostUpdate, new ActionSystem(client.SmoothCorrections), SystemOrder.Engine + 1); // after propagation
        app.AddSystem(Phase.PostUpdate, new NetSendSystem(client), SystemOrder.Final);
        app.OnShutdown(_ => client.Shutdown());
    }
}
