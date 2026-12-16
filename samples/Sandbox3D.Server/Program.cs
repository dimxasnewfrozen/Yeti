using Microsoft.Extensions.Logging;
using Sandbox3D;
using Yeti;

// Optional: --ticks N exits after N fixed ticks (used by CI smoke tests).
var maxTicks = args.Length == 2 && args[0] == "--ticks" ? long.Parse(args[1]) : long.MaxValue;

var app = new App(new AppConfig { Name = "Sandbox3D.Server", FixedHz = 60, HeadlessTickHz = 60 })
    .AddPlugin<SandboxPlugin>();

var goal = app.Resources.Get<GoalCount>();
var props = app.World.Query<Prop>();
var nextReport = 1.0;
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    if (app.Time.Elapsed >= nextReport || app.Time.FixedTick >= maxTicks)
    {
        nextReport += 1.0;
        app.Log.LogInformation("tick {Tick}, bodies {Bodies}, in goal {Goal}", app.Time.FixedTick, props.Count, goal.Value);
    }
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));

app.Run();
