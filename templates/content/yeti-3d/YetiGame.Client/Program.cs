using System.Globalization;
using Yeti;
using Yeti.Client;
using Yeti.Scenes;
using YetiGame;

// The windowed game. Debug builds: F2 opens the in-game editor (--editor starts in it), F1 the stats overlay.
// --smoke <seconds>: save yetigame-smoke.png in the working folder and exit (quick checks).
var app = new App(new AppConfig { Name = "YetiGame" })
    // SDL3 + Vulkan instead of raylib + OpenGL: reference Yeti.Backend.Sdl3 (see the .csproj) and add
    // Backend = Yeti.Backend.Sdl3.Sdl3Backend.Create() to the WindowConfig.
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
    .AddPlugin<YetiGamePlugin>()
#if DEBUG
    .AddPlugin(new Yeti.Editor.EditorPlugin(new Yeti.Editor.EditorConfig { ScenePath = GameInfo.StartupScene }))
#endif
    ;
app.OnStartup(a => a.Resources.Get<SceneManager>().Load(GameInfo.StartupScene));

var smoke = Array.IndexOf(args, "--smoke");
if (smoke >= 0 && smoke + 1 < args.Length)
{
    var after = double.Parse(args[smoke + 1], CultureInfo.InvariantCulture);
    var window = app.Resources.Get<Yeti.Graphics.Window>();
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.RealElapsed < after) return;
        window.Screenshot("yetigame-smoke.png");
        app.RequestExit();
    }));
}

app.Run();
