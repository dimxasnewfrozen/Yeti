using System.Globalization;
using Forest;
using Yeti;
using Yeti.Client;
using Yeti.Dialogue;
using Yeti.Input;
using Yeti.UI;

// The Forest vertical slice: a third-person action RPG in a big forest, built only from Yeti's packages.
// Gameplay is Forest.Shared (headless); this adds what a player sees, hears and presses.
//
//   (no flags)               play: WASD, Shift, Space, left click, E, C, I, T, L, Esc (see the README)
//   --smoke N                save forest-smoke.png after N seconds and exit
//   --smoke-frames N         save forest-smoke.png at frame N with a fixed frame time (golden screenshots) and exit
//   --smoke-flow             the scripted check: talk, quest, gear, fight, turn in, save, reload; PASS/FAIL per step
//   --view overview|forest   start the camera high over the forest, or the player out in the woods (screenshots, --bench)
//   --bench                  with --smoke N: log the average frame time from second 2 on
//   --top-down               start in the top-down camera
//   --hour H                 start at hour H (e.g. 21 for night: the campfire lights the clearing)
//   --locale de              start in German
//   --settings               start with the pause menu's Settings screen open (with --smoke N: a screenshot of it)
//   --continue               load the last save at startup
//   --prebaked-navmesh       load assets/forest.navmesh (Forest.Server --save-navmesh) instead of baking
//   --build-world <dir>      the code tool: regenerate the terrain, forest, sounds, prefabs and level into <dir>
//   --editor                 (Debug) open the level in the editor; --dialogue-panel opens R-7's conversation,
//                            --bt-panel the Behaviour Tree panel (select an enemy); Window > Animation Graph for the robot's graph
var options = ForestOptions.Parse(args);
var app = new App(new AppConfig { Name = "Forest" });

// UiPlugin keeps a game's own "ui.submit" if it is defined first: Enter, Space and gamepad A advance dialogue and press
// buttons, but not E (interact), so the press that starts a conversation doesn't also skip its first line.
var input = app.Resources.Get<InputActions>();
input.Button(UiPlugin.Submit).Bind(Key.Enter).Bind(Key.KeypadEnter).Bind(Key.Space).Bind(GamepadButton.RightFaceDown);

// M21: the player's settings. Graphics settings first, so the window opens with them; goldens and benches ignore them.
if (!args.Contains("--smoke-frames") && !options.Bench)
    app.AddPlugin(new Yeti.Graphics.GraphicsSettingsPlugin { Backends = { ["sdl3"] = Yeti.Backend.Sdl3.Sdl3Backend.Create } });
app.AddPlugin(new ClientPlugin(Yeti.Samples.WindowArgs.Apply(new WindowConfig { Width = 1280, Height = 720, Title = "Yeti: Forest", VSync = !options.Bench }, args)))
    .AddPlugin(new ForestPlugin(new ForestConfig
    {
        LoadScene = options.BuildWorld == null && !options.Editor,
        Locale = options.Locale,
        PrebakedNavMesh = options.PrebakedNavMesh,
    }))
    .AddPlugin(new DialogueUiPlugin(new DialogueBoxStyle { CharactersPerSecond = 60, CanvasOrder = 50 }))
    .AddPlugin(new Yeti.Audio.AudioSettingsPlugin())
    .AddPlugin(new InputBindingsPlugin())
    .AddPlugin(new Yeti.UI.Settings.SettingsMenuPlugin());
#if DEBUG
// F2: the editor (--editor starts in it, on the level). Window > Behaviour Tree, Window > Dialogue, Window > Animation Graph.
// The F1 stats overlay starts hidden (the default): it would cover the HUD's top-left panel.
app.AddPlugin(new Yeti.Editor.EditorPlugin(new Yeti.Editor.EditorConfig { ScenePath = ForestPlugin.MainScene }))
    .AddPlugin(new Yeti.AI.Editor.AIEditorPlugin { OpenPanel = args.Contains("--bt-panel") })
    .AddPlugin(new Yeti.Dialogue.Editor.DialogueEditorPlugin(open: args.Contains("--dialogue-panel"), asset: args.Contains("--dialogue-panel") ? ForestClient.DialoguePath : null));
#endif

if (options.BuildWorld is { } target)
{
    app.OnStartup(a =>
    {
        WorldBuilder.Build(a, target);
        a.RequestExit();
    });
    app.Run();
    return;
}

ForestClient.Add(app, options);
Yeti.Samples.SmokeFrames.Add(app, args, "forest-smoke.png"); // samples/Shared/SmokeFrames.cs
app.Run();
return;

/// <summary>The client's command-line flags.</summary>
internal sealed class ForestOptions
{
    public string? BuildWorld, Locale, View;
    public float Hour = -1;
    public double Smoke = -1;
    public bool SmokeFlow, Bench, TopDown, Continue, PrebakedNavMesh, Editor, Settings;

    public static ForestOptions Parse(string[] args)
    {
        string? After(string flag) => Array.IndexOf(args, flag) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        return new ForestOptions
        {
            BuildWorld = After("--build-world"),
            Locale = After("--locale"),
            View = After("--view"),
            Hour = After("--hour") is { } h ? float.Parse(h, CultureInfo.InvariantCulture) : -1,
            Smoke = After("--smoke") is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : -1,
            SmokeFlow = args.Contains("--smoke-flow"),
            Bench = args.Contains("--bench"),
            TopDown = args.Contains("--top-down"),
            Continue = args.Contains("--continue"),
            PrebakedNavMesh = args.Contains("--prebaked-navmesh"),
            Settings = args.Contains("--settings"),
            Editor = HasEditor && args.Contains("--editor"),
        };
    }

#if DEBUG
    private const bool HasEditor = true;
#else
    private const bool HasEditor = false; // the editor is in Debug builds only
#endif
}
