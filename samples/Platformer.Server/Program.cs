using Microsoft.Extensions.Logging;
using Platformer;
using Yeti;
using Yeti.Scenes;
using Yeti.Transforms;

// Optional: --ticks N exits after N fixed ticks (used by CI smoke tests).
var maxTicks = args.Length == 2 && args[0] == "--ticks" ? long.Parse(args[1]) : long.MaxValue;

var app = new App(new AppConfig { Name = "Platformer.Server", FixedHz = 60, HeadlessTickHz = 60 })
    .AddPlugin<PlatformerPlugin>();

// The same level scene the client plays; no menus, UI or audio here. The scene manager switches it in at a frame
// boundary (skipping the client-only components in its prefabs) and PlatformerPlugin starts it.
app.OnStartup(a => a.Resources.Get<SceneManager>().Load(PlatformerPlugin.Level1));

var level = app.Resources.Get<Level>();
var score = app.Resources.Get<Score>();
app.Resources.Get<GameEvents>().GoalReached += () => app.Log.LogInformation("level {Number} complete", level.Number);
var nextReport = 1.0;
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    if (app.Time.Elapsed >= nextReport)
    {
        nextReport += 1.0;
        if (level.Player.IsAlive)
        {
            var pos = level.Player.WorldPosition2D();
            app.Log.LogInformation("tick {Tick}, level {Level}, coins {Collected}/{Total}, player at ({X:0.0}, {Y:0.0})",
                app.Time.FixedTick, level.Number, score.LevelCollected, score.LevelTotal, pos.X, pos.Y);
        }
        else app.Log.LogInformation("tick {Tick}, loading", app.Time.FixedTick);
    }
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));

app.Run();
