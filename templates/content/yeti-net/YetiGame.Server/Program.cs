using System.Globalization;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Net;
using Yeti.Scenes;
using YetiGame;

// The dedicated server: simulates everything and replicates it to the clients. Headless; runs on Windows and Linux.
// --port P listens on UDP port P (default 7777). --ticks N exits after N fixed ticks.
var port = GameNet.DefaultPort;
long maxTicks = long.MaxValue;
for (var i = 0; i + 1 < args.Length; i += 2)
{
    if (args[i] == "--port") port = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
    else if (args[i] == "--ticks") maxTicks = long.Parse(args[i + 1], CultureInfo.InvariantCulture);
    else throw new ArgumentException($"Unknown argument '{args[i]}'. Usage: [--port P] [--ticks N]");
}

var app = new App(new AppConfig { Name = "YetiGame.Server" })
    .AddPlugin(new NetServerPlugin(new NetServerConfig { GameId = GameNet.GameId, ProtocolVersion = GameNet.ProtocolVersion, Port = port }))
    .AddPlugin<YetiGamePlugin>()
    .AddPlugin<GameServerPlugin>();
app.OnStartup(a =>
{
    a.Resources.Get<SceneManager>().Load(GameInfo.StartupScene);
    a.Log.LogInformation("Listening on UDP port {Port}", port);
});

var server = app.Resources.Get<NetServer>();
var events = app.Resources.Get<NetEvents>();
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    foreach (var e in events.Connected)
        app.Log.LogInformation("{Client} connected ({Count} connected)", e.Connection, server.ConnectionCount);
    foreach (var e in events.Disconnected)
        app.Log.LogInformation("{Client} disconnected: {Reason} ({Count} connected)", e.Connection, e.Reason, server.ConnectionCount);
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));
app.Run();
