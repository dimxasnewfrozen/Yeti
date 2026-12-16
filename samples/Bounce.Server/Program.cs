using Bounce;
using Microsoft.Extensions.Logging;
using Yeti;

// Optional: --ticks N exits after N fixed ticks (used by CI smoke tests).
var maxTicks = args.Length == 2 && args[0] == "--ticks" ? long.Parse(args[1]) : long.MaxValue;

var app = new App(new AppConfig { Name = "Bounce.Server", FixedHz = 60, HeadlessTickHz = 60 })
    .AddPlugin<BouncePlugin>();

var nextReport = 1.0;
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    if (app.Time.Elapsed >= nextReport)
    {
        nextReport += 1.0;
        app.Log.LogInformation("tick {Tick}, {Entities} entities", app.Time.FixedTick, app.World.Count);
    }
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));

app.Run();
