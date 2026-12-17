using System.Globalization;
using Bounce;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Net;

// Dedicated Bounce server (D-023): simulates the balls authoritatively and replicates them to every client.
// --ticks N exits after N fixed ticks (CI smoke tests); --port P listens on UDP port P (default 7777).
// --key K turns on connect tokens (D-024): K is env (the YETI_NET_KEY environment variable), env:NAME, or
// file:PATH (e.g. a Docker secret), the recommended forms; a raw base64 key also works but shows up in the process
// list and shell history, so the server warns. --public host:port is the address tokens must name
// (default 127.0.0.1:<port>; repeat for several). --relevance R sends each client only the balls within R pixels of
// its player ball (interest management demo; every player ball is always sent).
long maxTicks = long.MaxValue;
var port = BounceNet.DefaultPort;
string? keySource = null;
var publicAddresses = new List<string>();
var relevance = 0f;
for (var i = 0; i + 1 < args.Length; i += 2)
{
    if (args[i] == "--ticks") maxTicks = long.Parse(args[i + 1], CultureInfo.InvariantCulture);
    else if (args[i] == "--port") port = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
    else if (args[i] == "--key") keySource = args[i + 1] == "env" ? "env:YETI_NET_KEY" : args[i + 1];
    else if (args[i] == "--public") publicAddresses.Add(args[i + 1]);
    else if (args[i] == "--relevance") relevance = float.Parse(args[i + 1], CultureInfo.InvariantCulture);
    else throw new ArgumentException($"Unknown argument '{args[i]}'. Usage: [--ticks N] [--port P] [--key env|env:NAME|file:PATH|base64] [--public host:port] [--relevance R]");
}
if (publicAddresses.Count == 0) publicAddresses.Add($"127.0.0.1:{port}");
var security = keySource is null ? NetSecurity.None : NetSecurity.Tokens(NetSecurityKey.Load(keySource), publicAddresses);
var rawKeyOnCommandLine = keySource is not null && !keySource.StartsWith("env:", StringComparison.Ordinal) && !keySource.StartsWith("file:", StringComparison.Ordinal);

var app = new App(new AppConfig { Name = "Bounce.Server", FixedHz = 60, HeadlessTickHz = 60 })
    .AddPlugin(new NetServerPlugin(new NetServerConfig
    {
        GameId = BounceNet.GameId,
        ProtocolVersion = BounceNet.ProtocolVersion,
        Port = port,
        Security = security,
    }))
    .AddPlugin<BouncePlugin>()
    .AddPlugin(new BounceServerPlugin(relevance));

if (rawKeyOnCommandLine)
    app.Log.LogWarning("The network key was passed on the command line, where other users can see it (process list, shell history). Prefer --key env:NAME or --key file:PATH.");

var server = app.Resources.Get<NetServer>();
var events = app.Resources.Get<NetEvents>();
var nextReport = 1.0;
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    foreach (var e in events.Connected)
        app.Log.LogInformation("{Client} connected as user {User} ({Count} connected)",
            e.Connection, server.GetUser(e.Connection).UserId, server.ConnectionCount);
    foreach (var e in events.Disconnected)
        app.Log.LogInformation("{Client} disconnected: {Cause} {Reason} ({Count} connected)",
            e.Connection, e.Cause, e.Reason, server.ConnectionCount);
    if (app.Time.Elapsed >= nextReport)
    {
        nextReport += 1.0;
        app.Log.LogInformation("tick {Tick}, {Entities} entities, {Clients} clients, out {Out:0.0} KB/s, in {In:0.0} KB/s, snapshot {Snapshot:0} B avg",
            app.Time.FixedTick, app.World.Count, server.ConnectionCount,
            server.Stats.BytesOutPerSecond / 1024, server.Stats.BytesInPerSecond / 1024, server.Stats.AverageSnapshotBytes);
    }
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));

app.Run();
