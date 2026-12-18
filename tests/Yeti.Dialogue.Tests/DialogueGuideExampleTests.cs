using Yeti.Animation;
using Yeti.Assets;
using Yeti.Dialogue;
using Yeti.Interaction;
using Yeti.Scripting;

namespace Yeti.Dialogue.Tests;

/// <summary>The code and files from docs/guides/dialogue.md, compiled (and the headless parts run) so the guide stays correct.</summary>
public class DialogueGuideExampleTests
{
    // ---- "The asset": the JSON example, loaded and checked.
    private const string GuideAsset = """
        {
          "type": "yeti.dialogue",
          "version": 1,
          "data": {
            "Start": "start",
            "Variables": [
              { "Name": "gear_quest", "Scope": "Global", "Default": "false", "Description": "Agreed to find the gear." }
            ],
            "Nodes": [
              { "Id": "start", "Kind": "Branch", "Cases": [ { "Condition": "gear_quest", "Target": "again" } ], "Next": "hello" },
              { "Id": "hello", "Kind": "Line", "Speaker": "npc", "Text": "I lost my <color=gold>golden gear</color>. Help?", "Animation": "wave", "Next": "ask" },
              { "Id": "ask", "Kind": "Choice", "Options": [ { "Text": "Sure.", "Set": "gear_quest = true", "Target": "thanks" }, { "Text": "Not now." } ], "Next": "bye" },
              { "Id": "thanks", "Kind": "Event", "Event": "quest_started", "Parameters": [ "\"golden_gear\"" ], "Next": "end" },
              { "Id": "bye", "Kind": "Line", "Speaker": "npc", "Text": "Beep.", "Next": "end" },
              { "Id": "again", "Kind": "Line", "Speaker": "npc", "Key": "robot.again", "Text": "Any luck?", "Next": "end" },
              { "Id": "end", "Kind": "End" }
            ]
          }
        }
        """;

    private const string GuideScript = """
        <<declare global.met_robot = false>>
        == start
        robot: Hello there! #robot.hello
        * Who are you? -> who
        * I can help. -> help <<if !global.met_robot>> <<set global.met_robot = true>>
        * Bye.
        robot: Safe travels.
        <<end>>
        == who
        robot: A robot. Obviously.
        -> start
        == help entry
        <<event give_quest "gear", 1>>
        <<if global.gold > 10 -> rich>>
        <<else -> start>>
        """;

    [Fact]
    public void The_guide_s_asset_loads_runs_and_validates()
    {
        var files = new MemoryFileProvider(Path.Combine(Path.GetTempPath(), "yeti-dialogue-guide", Guid.NewGuid().ToString("N")));
        files.Write("talk/robot.dialogue.data.json", GuideAsset);
        using var t = TestApp.Create(new TestAppOptions { Files = files }, app => app.AddPlugin(new DialoguePlugin()));
        var talk = t.Get<DataAssets>().LoadNow<DialogueAsset>("talk/robot.dialogue.data.json");
        var runner = t.Get<DialogueRunner>();
        Assert.DoesNotContain(runner.Validate(t.Get<DataAssets>().Get(talk)), i => i.Severity == DialogueSeverity.Error);
        var s = runner.Start(talk);
        Assert.Equal("I lost my <color=gold>golden gear</color>. Help?", s.Line.Text);
        s.Advance();
        s.Choose(0);
        Assert.Equal("quest_started", runner.Events[^2].Name);
        Assert.True(runner.Variables.GetGlobal("gear_quest").AsBool);
        Assert.Equal("Any luck?", runner.Start(talk).Line.Text);  // the flag takes the other branch; no localizer: the fallback

        // The text format: the guide's sample imports, and only the missing "rich" target is an error.
        var imported = DialogueScript.Import(GuideScript);
        var errors = DialogueValidator.Validate(imported).Where(i => i.Severity == DialogueSeverity.Error).ToList();
        Assert.Equal(DialogueIssueKind.DanglingTarget, Assert.Single(errors).Kind);
    }

    [Fact]
    public void The_guide_defaults_match_the_code()
    {
        var bubbles = new SpeechBubbleStyle();
        Assert.Equal(1.5f, bubbles.Duration("Hi"));
        Assert.Equal(new System.Numerics.Vector2(900, 200), new DialogueBoxStyle().Size);
        Assert.Equal((26f, 24f, 22f), (new DialogueBoxStyle().TextSize, new DialogueBoxStyle().SpeakerSize, new DialogueBoxStyle().ChoiceTextSize));
    }

    // ---- "Quick start" (compiled; it needs a client).
    internal static void QuickStart(App app, Entity player, Entity robot)
    {
        app.AddPlugin(new DialoguePlugin());     // the runner, variables and functions (headless)
        app.AddPlugin(new DialogueUiPlugin());   // client only: the dialogue box and speech bubbles
#if DEBUG
        app.AddPlugin(new Yeti.Dialogue.Editor.DialogueEditorPlugin()); // after EditorPlugin: Window > Dialogue
#endif

        // Later, when the player talks to the robot (an InteractEvent, say):
        var talk = app.Resources.Get<DataAssets>().LoadNow<DialogueAsset>("talk/robot.dialogue.data.json");
        var people = new DialogueParticipants().Add("player", "hero", player).Add("npc", "robot", robot);
        var session = app.Resources.Get<DialogueRunner>().Start(talk, participants: people);
        app.Resources.Get<DialogueBox>().Show(session);
        _ = typeof(InteractEvent);
    }

    // ---- "Expressions": registering functions.
    private sealed class Inventory
    {
        public bool Contains(string item) => item == "key";
    }

    private sealed class Player
    {
        public int Gold = 12;
    }

    [Fact]
    public void Registered_functions_from_the_guide_work_in_conditions()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new DialoguePlugin()));
        var app = t.App;
        var inventory = new Inventory();
        var player = new Player();
        var functions = app.Resources.Get<DialogueFunctions>();
        functions.Register("has_item", (args, session) => inventory.Contains(args[0].AsString ?? ""), minArgs: 1, maxArgs: 1);
        functions.Register("gold", (args, session) => player.Gold, minArgs: 0, maxArgs: 0);
        // In the asset: "Condition": "has_item(\"key\") && gold() >= 10"
        Assert.True(DialogueExpression.Parse("has_item(\"key\") && gold() >= 10").Evaluate(t.Get<DialogueVariables>(), functions).AsBool);
    }

    // ---- "Variables and saves".
    public sealed class MySave
    {
        public DialogueSaveData? Dialogue;
    }

    [Fact]
    public void Variables_and_saves_as_in_the_guide()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new DialoguePlugin()));
        var app = t.App;
        var vars = app.Resources.Get<DialogueVariables>();
        vars.SetGlobal("gear_found", true);
        if (vars.GetGlobal("gear_quest").AsBool) { /* the player accepted */ }
        var trust = vars.GetActor("robot", "trust").AsInt;

        // Its own save slot...
        var saves = app.Resources.Get<Yeti.Persistence.SaveGames>();
        vars.Save(saves, "dialogue");
        vars.Load(saves, "dialogue");
        // ...or a field of your save object (DialogueSaveData is plain JSON).
        saves.Save("slot1", new MySave { Dialogue = vars.Capture() });
        if (saves.TryLoad<MySave>("slot1", out var save)) vars.Restore(save.Dialogue!);

        Assert.Equal(0, trust);
        Assert.True(vars.GetGlobal("gear_found").AsBool);
    }

    // ---- "The runner" (compiled).
    internal static void RunnerLoop(App app, DataAsset<DialogueAsset> talk, DialogueParticipants people, bool submitPressed, int picked, bool cutsceneDone)
    {
        static void Show(string? speaker, string text) { }
        static void ShowOption(string text, bool available) { }

        var runner = app.Resources.Get<DialogueRunner>();
        var session = runner.Start(talk, participants: people);

        switch (session.State)
        {
            case DialogueState.Line:
                Show(session.Line.Speaker, session.Line.Text); // also .Actor, .Entity, .Audio, .Portrait, .Animation, .Key
                if (submitPressed) session.Advance();
                break;
            case DialogueState.Choices:
                foreach (var choice in session.Choices) ShowOption(choice.Text, choice.IsAvailable);
                if (picked >= 0) session.Choose(picked);
                break;
            case DialogueState.Waiting: // an event node with Wait: the game says when to go on
                if (cutsceneDone) session.Advance();
                break;
            case DialogueState.Ended:   // session.EndReason: Finished, Stopped or Error
                break;
        }
    }

    // ---- "Events" (compiled).
    private sealed class Quests
    {
        public void Start(string id) { }
    }

    internal static void EventsSystem(DialogueRunner runner, ref DialogueEventCursor cursor)
    {
        var quests = new Quests();
        // A system (keep the cursor in a field):
        foreach (var e in runner.ReadEvents(ref cursor))
        {
            if (e.Kind == DialogueEventKind.Event && e.Name == "quest_started")
                quests.Start(e.Parameters[0].AsString!);              // what an event does is your game's
            if (e.Kind == DialogueEventKind.LineShown && e.Session.Line.Animation == "wave")
                e.Session.Line.Entity.SetAnimationTrigger("wave");
        }
    }

    // A script on the NPC:
    public sealed class RobotVoice : Script, IScriptHandler<DialogueEvent>
    {
        public void OnEvent(in DialogueEvent e)
        {
            if (e.Kind == DialogueEventKind.LineShown && e.Session.Line.Audio is { } clip) { /* play the voice line */ }
        }
    }

    // ---- "Speech bubbles" (compiled).
    internal static void Bubbles(App app, DialogueRunner runner, DataAsset<DialogueAsset> barkAsset, Entity guard)
    {
        var bubbles = app.Resources.Get<SpeechBubbles>();
        bubbles.Show(guard, "Halt!");                      // for SpeechBubbleStyle.Duration("Halt!") seconds
        var bark = runner.Start(barkAsset, participants: new DialogueParticipants().Add("guard", "guard", guard));
        bubbles.Play(bark);                                // each line over its speaker, advancing on its own
    }

    // ---- "Servers and multiplayer": the pattern, run with both sides in one process.
    [Fact]
    public void The_server_and_client_pattern_mirrors_a_conversation()
    {
        var asset = DialogueScript.Import(GuideScript);
        var serverRunner = new DialogueRunner();
        var clientRunner = new DialogueRunner();
        DialogueSessionState? inbox = null;
        int? choiceToServer = null;
        var advances = 0;
        void Send(int clientId, DialogueSessionState state) => inbox = state;
        void SendChoice(int index) => choiceToServer = index;
        void SendAdvance() => advances++;
        var people = new DialogueParticipants().Add("player", "hero");
        const int clientId = 7;

        // Server: run the session; after each change, send its state to the client that talks.
        var session = serverRunner.Start(asset, participants: people);
        session.Tag = clientId;
        Send(clientId, session.Capture());              // a DialogueSessionState: plain data (node, choices, locals)

        // Client: one mirror session, moved to each state the server sends, shown in the box.
        var mirror = clientRunner.Resume(asset, inbox!, people);
        using var t = TestApp.Create();
        t.App.Resources.Insert(new Yeti.UI.UiEvents());
        var box = new DialogueBox(t.World, t.Resources, new DialogueBoxStyle { CharactersPerSecond = 0 });
        box.Show(mirror);
        box.AdvanceHandler = s => { SendAdvance(); return true; };          // the server calls session.Advance()
        box.ChooseHandler = (s, index) => { SendChoice(index); return true; }; // the server calls session.Choose(index)

        Assert.Equal("Hello there!", mirror.Line.Text);
        Assert.True(box.Submit());
        Assert.Equal(1, advances);
        Assert.Equal("start", mirror.NodeId);                // the client didn't move on its own
        session.Advance();                                    // the server did
        mirror.Apply(session.Capture());                      // no nodes run, no events; the box redraws
        Assert.Equal(DialogueState.Choices, mirror.State);
        Assert.Equal(0, clientRunner.Events.Length);
        box.Update(0);
        Assert.True(box.Choose(1));
        Assert.Equal(1, choiceToServer);
        Assert.False(clientRunner.Variables.GetGlobal("met_robot").AsBool); // no side effects on the client
        session.Choose(choiceToServer!.Value);
        Assert.True(serverRunner.Variables.GetGlobal("met_robot").AsBool);
        mirror.Apply(session.Capture());
        Assert.Equal(session.NodeId, mirror.NodeId);
    }
}
