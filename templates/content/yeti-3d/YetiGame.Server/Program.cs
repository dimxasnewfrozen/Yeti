using System.Globalization;
using Yeti;
using Yeti.Scenes;
using YetiGame;

// The gameplay without a window: a dedicated server starts from here (add Yeti.Net, see the yeti-net template), and
// it is handy for checking the simulation. --ticks N exits after N fixed ticks.
long maxTicks = long.MaxValue;
for (var i = 0; i + 1 < args.Length; i += 2)
    if (args[i] == "--ticks") maxTicks = long.Parse(args[i + 1], CultureInfo.InvariantCulture);

var app = new App(new AppConfig { Name = "YetiGame.Server" })
    .AddPlugin<YetiGamePlugin>();
app.OnStartup(a => a.Resources.Get<SceneManager>().Load(GameInfo.StartupScene));
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));
app.Run();
