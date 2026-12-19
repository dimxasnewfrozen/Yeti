using System.Numerics;
using Microsoft.Extensions.Logging;
using Sandbox3D;
using Yeti;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Dialogue;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Interaction;
using Yeti.Localization;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>
/// M18 phase C dialogue, with <c>--dialogue-demo</c>: R-7, a robot standing in front of the hero, gives a short quest.
/// Walk up to it (the camera follows the hero) and press E (gamepad Y): <see cref="InteractionFinder"/> picks it, and
/// a conversation from <c>assets/robot.dialogue.data.json</c> runs in the default <see cref="DialogueBox"/>. Accepting
/// sets the global flag <c>gear_quest</c> (shown top-left) and raises the <c>quest_started</c> event; talking again
/// takes the other branch. Lines with the <c>wave</c> animation hint make the robot wave.
/// With <c>--smoke</c>, a timeline talks, advances and picks "Sure" on its own, so the screenshot shows the conversation.
/// </summary>
internal static class DialogueDemo
{
    public const string AssetPath = "robot.dialogue.data.json";

    public static void Add(App app, string[] args)
    {
        if (!args.Contains("--dialogue-demo")) return;
        app.AddPlugin(new InteractionPlugin());
        app.AddPlugin(new LocalizationPlugin());
        app.AddPlugin(new DialoguePlugin());
        app.AddPlugin(new DialogueUiPlugin(new DialogueBoxStyle { CharactersPerSecond = 50 }));
        // Speaker names are game data: here, localized strings the default box looks up ("speaker.<role>").
        app.Resources.Get<Localizer>().AddTable(new StringTable("en").Set("speaker.npc", "R-7").Set("speaker.player", "You"));

        var interact = app.Resources.Get<InputActions>().Button("interact").Bind(Key.E).Bind(GamepadButton.RightFaceUp);
        var demo = app.Resources.Insert(new DialogueDemoState { Auto = args.Contains("--smoke") || args.Contains(Yeti.Samples.SmokeFrames.Flag) });
        var view = app.Resources.Get<CharacterView>();
        view.Follow = true; // the camera follows the hero; WASD walks
        app.OnStartup(a => Spawn(a, demo));
        app.AddSystem(Phase.FixedUpdate, new TalkSystem(demo, view, interact, app.Resources.Get<InteractionFinder>(),
            app.Resources.Get<DialogueRunner>(), app.Resources.Get<DialogueBox>()), SystemOrder.BeforePhysics - 50);
        app.AddSystem(Phase.Update, new DialogueDemoHud(demo, view, app.Resources.Get<DialogueRunner>(), app.Resources.Get<InteractionFinder>(),
            app.Resources.Get<Draw>(), app.Resources.Get<Window>()));
        // Before the HUD, so the HUD sees the events the timeline's calls raise this frame (as it does for the box's clicks).
        if (demo.Auto) app.AddSystem(Phase.Update, new DialogueDemoTimeline(demo, app.Resources.Get<DialogueBox>()), SystemOrder.Default - 100);
    }

    /// <summary>Loads the conversation and puts R-7 in front of the hero, facing it.</summary>
    private static void Spawn(App app, DialogueDemoState demo)
    {
        demo.Dialogue = app.Resources.Get<DataAssets>().LoadNow<DialogueAsset>(AssetPath);
        app.Resources.Get<RichText>().SetIcon("gear", Gear(app.Resources.Get<Textures>()));
        var models = app.Resources.Get<Models>();
        Model model;
        ModelAnimations clips;
        DataAsset<AnimationGraph> graph;
        try
        {
            model = models.Load("robot.glb");
            clips = models.LoadAnimations("robot.glb");
            graph = app.Resources.Get<DataAssets>().Load<AnimationGraph>(Characters.GraphPath);
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
        {
            app.Log.LogWarning("Dialogue demo: no robot model ({Message})", e.Message);
            return;
        }
        // 1.6 m in front of the hero's spawn (it faces -X), turned to face it.
        var at = Course.HeroSpawn + new Vector3(-1.6f, 0, 0);
        demo.Npc = app.World.CreateEntity(
            new Transform3D(at, Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0, 0), new Vector3(SandboxPlugin.HeroScale)),
            new ModelRenderer(model), new Animator(clips) { CrossFade = 0.2f }, new AnimationGraphPlayer(graph), new AnimationParameters());
        demo.Npc.Add(new Interactable("prompt.talk", radius: 2.5f));
        demo.Npc.Add(RigidBody3D.Static);
        demo.Npc.Add(Collider3D.Capsule(0.35f, 1.8f, new Vector3(0, 0.9f, 0)) with { Category = SandboxPlugin.CharacterCategory });
        demo.Npc.AddTag<HasVisuals>(); // the model is its look: no generated capsule mesh
    }

    /// <summary>A 32×32 gear-ish gold icon, so the demo needs no image file.</summary>
    private static Texture Gear(Textures textures)
    {
        const int size = 32;
        var pixels = new Color[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size * 2 - 1, v = (y + 0.5f) / size * 2 - 1;
                var r = MathF.Sqrt(u * u + v * v);
                var teeth = 0.78f + 0.14f * MathF.Sign(MathF.Sin(MathF.Atan2(v, u) * 8));
                pixels[y * size + x] = r < teeth && r > 0.3f ? Color.Lerp(new Color(255, 200, 50), Color.White, MathF.Max(0, -v) * 0.3f) : Color.Transparent;
            }
        return textures.Create(size, size, pixels);
    }
}

/// <summary>The demo's state: the robot, the asset, the running conversation. Game code, not engine.</summary>
internal sealed class DialogueDemoState
{
    public bool Auto, InteractRequested;
    public Entity Npc;
    public DataAsset<DialogueAsset> Dialogue;
    public DialogueSession? Talk;
    public float WaveLeft;
    public string Quest = "";
}

/// <summary>
/// In the fixed step: E (or the timeline) uses the best interactable in reach; if that's R-7, a conversation starts
/// with the hero as "player" and the robot as "npc", and the hero stops listening to the keys until it ends.
/// </summary>
internal sealed class TalkSystem(DialogueDemoState demo, CharacterView view, InputAction interact, InteractionFinder finder,
    DialogueRunner runner, DialogueBox box) : GameSystem
{
    protected override void OnUpdate()
    {
        if (demo.Talk is { IsActive: false })
        {
            demo.Talk = null;
            view.Scripted = false; // the keys drive the hero again
        }
        var pressed = interact.WasPressedFixed || demo.InteractRequested;
        demo.InteractRequested = false;
        if (pressed && demo.Talk == null && view.Hero.IsAlive) finder.Interact(view.Hero);
        foreach (var e in finder.Events)
        {
            if (e.Target != demo.Npc || demo.Talk != null) continue;
            var people = new DialogueParticipants().Add("player", "hero", e.Interactor).Add("npc", "robot", e.Target);
            demo.Talk = runner.Start(demo.Dialogue, participants: people);
            box.Show(demo.Talk);
            view.Scripted = true;
            view.Hero.Get<HeroInput>() = default; // stand still while talking
        }
    }
}

/// <summary>The talk prompt, the quest flag, and the game's side of the conversation's events and hints.</summary>
internal sealed class DialogueDemoHud(DialogueDemoState demo, CharacterView view, DialogueRunner runner, InteractionFinder finder, Draw draw, Window window) : GameSystem
{
    private string _flags = "";
    private int _version = -1;

    protected override void OnUpdate()
    {
        foreach (var e in runner.Events)
        {
            if (e.Kind == DialogueEventKind.LineShown && e.Session.Line.Animation == "wave" && demo.Npc.IsAlive)
            {
                demo.Npc.SetAnimationTrigger("wave");
                demo.WaveLeft = HeroSystem.WaveSeconds;
            }
            if (e.Kind == DialogueEventKind.Event && e.Name == "quest_started")
            {
                // What a dialogue event does is the game's: here, note the quest and log it.
                demo.Quest = $"Quest started: {e.Parameters[0].AsString} (trust {e.Parameters[1].AsInt})";
                App.Log.LogInformation("dialogue-demo: {Quest}", demo.Quest);
            }
        }
        if (demo.Npc.IsAlive)
        {
            demo.WaveLeft = MathF.Max(0, demo.WaveLeft - Delta);
            var waved = HeroSystem.WaveSeconds - demo.WaveLeft;
            demo.Npc.SetAnimationFloat("waveWeight", demo.WaveLeft > 0 ? MathF.Min(Math.Clamp(waved / HeroSystem.WaveFade, 0f, 1f), Math.Clamp(demo.WaveLeft / HeroSystem.WaveFade, 0f, 1f)) : 0f);
        }

        var k = window.ContentScale;
        if (_version != runner.Variables.Version)
        {
            _version = runner.Variables.Version;
            // Unset, the flags read as the asset's declared defaults (false, 0).
            var quest = runner.Variables.TryGetGlobal("gear_quest", out var q) ? q.ToLiteral() : "false";
            var trust = runner.Variables.TryGetActor("robot", "trust", out var r) ? r.ToLiteral() : "0";
            _flags = $"gear_quest = {quest}   robot.trust = {trust}";
        }
        // Top center: between the debug overlay (top-left) and the goal counter (top-right).
        var flagsWidth = draw.MeasureText(_flags, 20 * k).X;
        draw.Screen.Text(_flags, new Vector2((window.Width - flagsWidth) / 2, 16 * k), 20 * k, Color.Gold);
        if (demo.Quest.Length > 0)
            draw.Screen.Text(demo.Quest, new Vector2((window.Width - draw.MeasureText(demo.Quest, 20 * k).X) / 2, 44 * k), 20 * k, Color.OffWhite);
        if (demo.Talk == null && view.Hero.IsAlive && finder.TryFind(view.Hero, out var target) && target == demo.Npc)
        {
            const string prompt = "E / gamepad Y: talk to R-7";
            var width = draw.MeasureText(prompt, 26 * k).X;
            draw.Screen.Text(prompt, new Vector2((window.Width - width) / 2, window.Height * 0.62f), 26 * k, Color.White);
        }
    }
}

/// <summary>With --smoke or --smoke-frames: talks, reads, and accepts the quest on a fixed timeline (real time, fixed per frame with --smoke-frames), for the screenshot.</summary>
internal sealed class DialogueDemoTimeline(DialogueDemoState demo, DialogueBox box) : GameSystem
{
    private int _step;

    protected override void OnUpdate()
    {
        var t = App.Time.RealElapsed;
        switch (_step)
        {
            case 0 when t > 1.0: demo.InteractRequested = true; _step++; break;   // E
            case 1 when t > 1.7: box.Submit(); box.Submit(); _step++; break;      // finish the greeting, advance
            case 2 when t > 2.3: box.Submit(); box.Submit(); _step++; break;      // finish the request, show the choices
            case 3 when t > 3.6: box.Choose(0); _step++; break;                   // "Sure, I'll look for it." sets gear_quest
        }
    }
}
