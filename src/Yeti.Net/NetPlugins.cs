using Yeti.Systems;

namespace Yeti.Net;

/// <summary>
/// Makes the app an authoritative game server (D-023): adds the <see cref="NetServer"/>, <see cref="NetEndpoint"/>
/// and <see cref="NetEvents"/> resources, a receive system in <see cref="Phase.First"/> at
/// <see cref="SystemOrder.Engine"/> and a flush system at the end of <see cref="Phase.PostUpdate"/>
/// (<see cref="SystemOrder.Final"/>). Headless. A dedicated server is <see cref="HeadlessRunner"/> + this plugin.
/// </summary>
/// <remarks>
/// The server starts listening on the first frame, so messages registered while building the app (in any plugin's
/// Build, before or after this one) are included. On app shutdown connected clients are told the server shut down
/// and the socket closes. An app can't be both server and client.
/// </remarks>
public sealed class NetServerPlugin : IPlugin
{
    private readonly NetServerConfig _config;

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
            throw new InvalidOperationException("The app already has a network endpoint; an app is either a server or a client.");
        var server = new NetServer(app, _config);
        app.Resources.Insert(server);
        app.Resources.Insert<NetEndpoint>(server);
        app.Resources.Insert(server.Events);
        app.AddSystem(Phase.First, new NetReceiveSystem(server), SystemOrder.Engine);
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(server.AdvanceInputs), SystemOrder.Engine);
        app.AddSystem(Phase.PostUpdate, new ActionSystem(server.SendSnapshots), SystemOrder.Final - 100);
        app.AddSystem(Phase.PostUpdate, new NetSendSystem(server), SystemOrder.Final);
        app.OnShutdown(_ => server.Shutdown());
    }
}

/// <summary>
/// Makes the app a network client (D-023): adds the <see cref="NetClient"/>, <see cref="NetEndpoint"/> and
/// <see cref="NetEvents"/> resources, a receive system in <see cref="Phase.First"/> at
/// <see cref="SystemOrder.Engine"/> and a flush system at the end of <see cref="Phase.PostUpdate"/>
/// (<see cref="SystemOrder.Final"/>). Headless; works in tools and bots as well as rendered clients.
/// </summary>
/// <remarks>
/// With <see cref="NetClientConfig.Address"/> set, the client connects on the first frame; otherwise call
/// <see cref="NetClient.Connect(string, int)"/>. On app shutdown the client disconnects politely, so the server sees
/// <see cref="DisconnectCause.Remote"/> at once instead of a timeout. An app can't be both server and client.
/// </remarks>
public sealed class NetClientPlugin : IPlugin
{
    private readonly NetClientConfig _config;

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
            throw new InvalidOperationException("The app already has a network endpoint; an app is either a server or a client.");
        var client = new NetClient(app, _config);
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
