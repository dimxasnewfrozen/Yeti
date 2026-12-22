using System.Globalization;
using Yeti;
using Yeti.Client;
using Yeti.Scenes;
using YetiGame;

// The windowed game. Debug builds: F2 opens the in-game editor (--editor starts in it), F1 the stats overlay.
// --smoke <seconds>: save yetigame-smoke.png in the working folder and exit (quick checks).
var app = new App(new AppConfig { Name = "YetiGame" })
    // The window renders with Yeti's default backend, the best this machine runs: native Vulkan on Windows and Linux, else
    // SDL3 (below native's baseline, and on macOS), else raylib (OpenGL 3.3, no Vulkan driver). To pick one yourself, reference its package (see the .csproj) and set Backend in the WindowConfig, e.g.
    // Backend = Yeti.Backend.Raylib.RaylibBackend.Create() for OpenGL 3.3 (docs: Choosing a backend).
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
