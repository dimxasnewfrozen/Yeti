using System.Globalization;
using Bounce;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Net;

// Dedicated Bounce server (D-023): simulates the balls authoritatively and replicates them to every client.
// --ticks N exits after N fixed ticks (CI smoke tests); --port P listens on UDP port P (default 7777).
long maxTicks = long.MaxValue;
var port = BounceNet.DefaultPort;
for (var i = 0; i + 1 < args.Length; i += 2)
{
    if (args[i] == "--ticks") maxTicks = long.Parse(args[i + 1], CultureInfo.InvariantCulture);
    else if (args[i] == "--port") port = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
    else throw new ArgumentException($"Unknown argument '{args[i]}'. Usage: [--ticks N] [--port P]");
}

var app = new App(new AppConfig { Name = "Bounce.Server", FixedHz = 60, HeadlessTickHz = 60 })
    .AddPlugin(new NetServerPlugin(new NetServerConfig
    {
        GameId = BounceNet.GameId,
        ProtocolVersion = BounceNet.ProtocolVersion,
        Port = port,
    }))
    .AddPlugin<BouncePlugin>()
    .AddPlugin<BounceServerPlugin>();

var server = app.Resources.Get<NetServer>();
var events = app.Resources.Get<NetEvents>();
var nextReport = 1.0;
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    foreach (var e in events.Connected)
        app.Log.LogInformation("{Client} connected ({Count} connected)", e.Connection, server.ConnectionCount);
    foreach (var e in events.Disconnected)
        app.Log.LogInformation("{Client} disconnected: {Cause} {Reason} ({Count} connected)",
            e.Connection, e.Cause, e.Reason, server.ConnectionCount);
    if (app.Time.Elapsed >= nextReport)
    {
        nextReport += 1.0;
        app.Log.LogInformation("tick {Tick}, {Entities} entities, {Clients} clients, out {Out:0.0} KB/s, in {In:0.0} KB/s",
            app.Time.FixedTick, app.World.Count, server.ConnectionCount,
            server.Stats.BytesOutPerSecond / 1024, server.Stats.BytesInPerSecond / 1024);
    }
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));

app.Run();
