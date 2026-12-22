using System.Globalization;
using Platformer;
using Yeti;
using Yeti.Assets;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Physics2D;
using Yeti.Scenes;
using Yeti.Transforms;
using Yeti.UI;

// Hidden smoke flags (see Smoke.cs) keep their saves and settings in a temp folder, away from the player's.
var smoke = Array.Find(args, a => a.StartsWith("--smoke", StringComparison.Ordinal));
string? dataDirectory = null;
if (smoke != null)
{
    dataDirectory = Path.Combine(Path.GetTempPath(), "yeti-platformer-smoke");
    if (Directory.Exists(dataDirectory)) Directory.Delete(dataDirectory, recursive: true);
}

// --import-tiled: regenerate the level scenes in the source assets folder from the Tiled maps, then exit (TiledLevelImport.cs).
var import = args.Contains(TiledLevelImport.Flag);
var app = new App(new AppConfig
{
    Name = "Platformer",
    DataDirectory = dataDirectory,
    Assets = import ? new AssetConfig { Root = Path.GetFullPath("assets"), HotReload = false } : new AssetConfig(),
});

// Input. UiPlugin (added by ClientPlugin) only adds its default "ui.submit" (Enter, Space, gamepad A) if the game hasn't
// defined it, so define it first without Space: Space is jump, and a focused button must not eat it. Escape and the
// gamepad's Start button pause.
var actions = app.Resources.Get<InputActions>();
actions.Button(UiPlugin.Submit).Bind(Key.Enter).Bind(Key.KeypadEnter).Bind(GamepadButton.RightFaceDown);
var pause = actions.Button("pause").Bind(Key.Escape).Bind(GamepadButton.MiddleRight);

app.AddPlugin(new ClientPlugin(Yeti.Samples.WindowArgs.Apply(new WindowConfig { Width = 1280, Height = 720 }, args))) // --window WxH, --backend vulkan|sdl3|raylib
#if DEBUG
    .AddPlugin<Yeti.Editor.EditorPlugin>() // F2: edit mode; --editor starts in it
    .AddPlugin<Yeti.Editor.Checks.EditorChecksPlugin>() // editor self-checks, only with an --editor-*test flag
#endif
    .AddPlugin<PlatformerPlugin>()
    .AddSettings<GameSettings>(); // <DataDirectory>/settings.json, loaded now
if (import) app.AddPlugin(new Yeti.Tiled.TiledPlugin());
SteamHooks.Add(app, args); // --steam: achievements and rich presence on Steam (app 480); see SteamHooks.cs

#if DEBUG
// --open <scene>: with --editor, open a scene to edit (e.g. level1.scene.json) instead of starting at the main menu.
var openAt = Array.IndexOf(args, "--open");
var open = openAt >= 0 && openAt + 1 < args.Length ? args[openAt + 1] : null;
#else
string? open = null;
#endif

var level = app.Resources.Get<Level>();
var window = app.Resources.Get<Window>();
var art = new PlayerArt();
GameFlow flow = null!;

app.OnStartup(a =>
{
    if (import)
    {
        TiledLevelImport.Run(a);
        a.RequestExit();
        return;
    }
    var sheet = new SpriteSheet(a.Resources.Get<Textures>().Load("player.png"), 16, 16);
    var clips = a.Resources.Get<SpriteAnimations>();
    art.Sheet = sheet;
    art.Idle = clips.Add(sheet, first: 0, count: 2, fps: 2);
    art.Run = clips.Add(sheet, first: 2, count: 4, fps: 12);
    // Frame events: the run cycle's two contact frames are footsteps (GameAudio plays a soft step on each).
    clips.AddEvent(art.Run, 0, "footstep");
    clips.AddEvent(art.Run, 2, "footstep");
    art.Jump = clips.Add(sheet, first: 6, count: 1, fps: 1);

#if DEBUG
    // Opening a scene to edit replaces every root entity, so it comes first; the menus and game flow aren't started.
    if (open != null)
    {
        var editor = a.Resources.Get<Yeti.Editor.EditorState>();
        editor.ScenePath = open; // what the toolbar's Save writes
        editor.OpenScene(open);
    }
#endif

    SteamHooks.Connect(a);
    var audio = new GameAudio(a);
    GameSettings.Bind(a.Resources.Get<Settings<GameSettings>>(), audio.Player, window);

    // The camera outlives every scene switch; levels and the menu move it and set its sky.
    var camera = a.World.CreateEntity(new Transform2D(), new Camera2D { Zoom = 3, ClearColor = CameraFollowSystem.MenuSky });
    camera.AddTag<Persistent>();
    _ = new LevelDressing(a, camera);
    _ = new Effects(a); // dust and coin particles
#if DEBUG
    a.Resources.Get<GameEvents>().LevelStarted += l => a.Resources.Get<Yeti.Editor.EditorState>().Selected = l.Player;
#endif

    if (open != null) return;
    flow = new GameFlow(a, audio, pause);
    a.AddSystem(Phase.Update, flow);
    flow.Start();
    Smoke.Run(a, args, flow, audio);
});

app.AddSystem(Phase.Update, new AttachVisualsSystem(art));
app.AddSystem(Phase.Update, new HotReloadLogSystem(app.Resources.Get<AssetServer>(), app.Log));
app.AddSystem(Phase.Update, new PlayerAnimationSystem(art, app.Resources.Get<PhysicsWorld2D>()));
app.AddSystem(Phase.Update, new CoinBobSystem(app.Time));
app.AddSystem(Phase.Update, new FlickerSystem(app.Time));
app.AddSystem(Phase.Update, new CameraFollowSystem(level, window), SystemOrder.Late);

// --smoke <seconds>: save platformer-smoke.png (the main menu) and exit (CI / quick checks).
var smokeAt = Array.IndexOf(args, "--smoke");
if (smokeAt >= 0 && smokeAt + 1 < args.Length)
{
    var after = double.Parse(args[smokeAt + 1], CultureInfo.InvariantCulture);
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.RealElapsed < after) return;
        window.Screenshot("platformer-smoke.png");
        app.RequestExit();
    }));
}

// --smoke-frames N: a golden screenshot, platformer-smoke.png at frame N with a fixed frame time (samples/Shared/SmokeFrames.cs).
Yeti.Samples.SmokeFrames.Add(app, args, "platformer-smoke.png");

app.Run();
