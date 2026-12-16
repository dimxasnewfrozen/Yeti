using Microsoft.Extensions.Logging;
using Platformer;
using Yeti;
using Yeti.Transforms;

// Optional: --ticks N exits after N fixed ticks (used by CI smoke tests).
var maxTicks = args.Length == 2 && args[0] == "--ticks" ? long.Parse(args[1]) : long.MaxValue;

var app = new App(new AppConfig { Name = "Platformer.Server", FixedHz = 60, HeadlessTickHz = 60 })
    .AddPlugin<PlatformerPlugin>();

var level = app.Resources.Get<Level>();
var score = app.Resources.Get<Score>();
var nextReport = 1.0;
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    if (app.Time.Elapsed >= nextReport)
    {
        nextReport += 1.0;
        var pos = level.Player.Get<Transform2D>().Position;
        app.Log.LogInformation("tick {Tick}, coins {Collected}/{Total}, player at ({X:0.0}, {Y:0.0})",
            app.Time.FixedTick, score.Collected, score.Total, pos.X, pos.Y);
    }
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));

app.Run();
