using System.Text;
using Yeti.Assets;
using Yeti.Dialogue;
using Yeti.Localization;
using Yeti.Persistence;
using static Yeti.Dialogue.Tests.Kit;

namespace Yeti.Dialogue.Tests;

public class AssetAndStateTests
{
    private static TestApp App(MemoryFileProvider? files = null) =>
        TestApp.Create(new TestAppOptions { Files = files }, app => app.AddPlugin(new DialoguePlugin()));

    private static MemoryFileProvider Files() => new(Path.Combine(Path.GetTempPath(), "yeti-dialogue-tests", Guid.NewGuid().ToString("N")));

    [Fact]
    public void Variables_save_and_load_through_save_games_keeping_their_types()
    {
        using var t = App();
        var vars = t.Get<DialogueVariables>();
        vars.SetGlobal("robot_quest", true);
        vars.SetGlobal("gold", 12);
        vars.SetGlobal("ratio", 2f);              // a float that looks like an int
        vars.SetGlobal("name", "Ada \"the\" bold");
        vars.SetActor("robot", "trust", 3);
        vars.SetActor("robot", "mood", 0.5f);
        var saves = t.Get<SaveGames>();
        vars.Save(saves, "dialogue");

        var json = Encoding.UTF8.GetString(((MemorySaveStorage)t.Saves).TryRead(saves.GetSlotKey("dialogue"), out var bytes) ? bytes : []);
        Assert.Contains("\"ratio\": 2.0", json);
        Assert.Contains("\"robot_quest\": true", json);

        vars.Clear();
        Assert.True(vars.GetGlobal("gold").IsNone);
        Assert.True(vars.Load(saves, "dialogue"));
        Assert.Equal(DialogueValue.Bool(true), vars.GetGlobal("robot_quest"));
        Assert.Equal(DialogueValueType.Int, vars.GetGlobal("gold").Type);
        Assert.Equal(DialogueValueType.Float, vars.GetGlobal("ratio").Type);
        Assert.Equal("Ada \"the\" bold", vars.GetGlobal("name").AsString);
        Assert.Equal(3, vars.GetActor("robot", "trust").AsInt);
        Assert.Equal(0.5f, vars.GetActor("robot", "mood").AsFloat);
        Assert.False(vars.Load(saves, "missing"));

        // As a field of the game's own save object.
        saves.Save("game", new GameSave { Level = 2, Dialogue = vars.Capture() });
        vars.Clear();
        Assert.True(saves.TryLoad<GameSave>("game", out var game));
        vars.Restore(game.Dialogue!);
        Assert.Equal(12, vars.GetGlobal("gold").AsInt);
        Assert.Equal(["gold", "name", "ratio", "robot_quest"], vars.Capture().Globals.Keys); // ordinal order: same state, same bytes
    }

    public sealed class GameSave
    {
        public int Level;
        public DialogueSaveData? Dialogue;
    }

    [Fact]
    public void Setting_none_removes_and_versions_count_changes()
    {
        var vars = new DialogueVariables();
        var v0 = vars.Version;
        vars.SetGlobal("a", 1);
        vars.SetGlobal("a", 1); // unchanged
        Assert.Equal(v0 + 1, vars.Version);
        vars.SetGlobal("a", DialogueValue.None);
        Assert.False(vars.TryGetGlobal("a", out _));
        vars.SetActor("x", "y", true);
        Assert.True(vars.ClearActor("x"));
        Assert.Empty(vars.GetActorVariables("x"));
    }

    [Fact]
    public void Localization_keys_resolve_and_follow_the_locale()
    {
        using var t = TestApp.Create(app =>
        {
            app.AddPlugin(new LocalizationPlugin());
            app.AddPlugin(new DialoguePlugin());
        });
        var loc = t.Get<Localizer>();
        loc.AddTable(new StringTable("en").Set("robot.hello", "Hello, <b>{player.name}</b>!").Set("robot.who", "Who are you?").Set("speaker.npc", "Robot"));
        loc.AddTable(new StringTable("de").Set("robot.hello", "Hallo, <b>{player.name}</b>!").Set("robot.who", "Wer bist du?"));
        t.Step();
        var runner = t.Get<DialogueRunner>();
        Assert.Same(loc, runner.Localizer);
        runner.Variables.SetActor("hero", "name", "Ada");
        var asset = Asset(
            Line("hello", "npc", "Hello (fallback)", "ask", key: "robot.hello"),
            Choice("ask", new DialogueOption { Text = "Who?", Key = "robot.who" }, new DialogueOption { Text = "Bye", Key = "robot.missing" }),
            Line("plain", "npc", "No key here."));
        var s = runner.Start(asset, participants: new DialogueParticipants().Add("player", "hero").Add("npc", "robot"));
        Assert.Equal("Hello, <b>Ada</b>!", s.Line.Text);    // the key's string, placeholders filled, markup kept
        Assert.Equal("robot.hello", s.Line.Key);

        var version = s.Version;
        loc.SetLocale("de");
        Assert.Equal("Hallo, <b>Ada</b>!", s.Line.Text);    // re-read on access after the switch
        Assert.True(s.Version > version);
        s.Advance();
        Assert.Equal(["Wer bist du?", "Bye"], s.Choices.ToArray().Select(c => c.Text)); // a missing key falls back to the text
        loc.SetLocale("en");
        t.Step();                                           // the runner's update refreshes running sessions too
        Assert.Equal("Who are you?", s.Choices[0].Text);

        var issues = DialogueValidator.Validate(asset, new DialogueValidationOptions { Localizer = loc, StringTables = [new StringTable("fr").Set("robot.who", "Qui ?")] });
        Assert.Contains(issues, i => i.Kind == DialogueIssueKind.MissingLocalizationKey && i.Field == "Options[1].Key" && i.Message.Contains("en strings"));
        Assert.Contains(issues, i => i.Kind == DialogueIssueKind.MissingLocalizationKey && i.Field == "Key" && i.Message.Contains("fr"));
    }

    [Fact]
    public void The_file_round_trips_one_node_per_line_and_the_data_asset_loader_reads_it()
    {
        var asset = Robot();
        asset.Nodes![0].Audio = "voice/hello.ogg";
        asset.Nodes[0].Comment = "Greets the player";
        asset.Nodes[1].Entry = true;
        var json = asset.ToJson();
        Assert.Equal(json, asset.Clone().ToJson());          // deterministic
        Assert.StartsWith("{\n  \"type\": \"yeti.dialogue\",\n  \"version\": 1,\n  \"data\": {\n    \"Start\": \"hello\",", json);
        Assert.Contains("\n      { \"Id\": \"hello\", \"Kind\": \"Line\", \"Speaker\": \"npc\", \"Text\": \"Hello, {player.name}.\", \"Audio\": \"voice/hello.ogg\", \"Next\": \"check\", \"Comment\": \"Greets the player\" },\n", json);
        Assert.DoesNotContain("null", json);                  // defaults are left out

        var files = Files();
        files.Write("talk/robot.dialogue.data.json", json);
        using var t = App(files);
        var data = t.Get<DataAssets>();
        var handle = data.LoadNow<DialogueAsset>("talk/robot.dialogue.data.json");
        var loaded = data.Get(handle);
        Assert.Equal(json, loaded.ToJson());

        // DataAssets.Save's own (verbose) layout loads too.
        using var stream = new MemoryStream();
        data.Write(stream, typeof(DialogueAsset), asset);
        files.Write("talk/verbose.dialogue.data.json", stream.ToArray());
        var verbose = data.Get(data.LoadNow<DialogueAsset>("talk/verbose.dialogue.data.json"));
        Assert.Equal(json, verbose.ToJson());

        // And a session runs from the handle.
        var s = t.Get<DialogueRunner>().Start(handle);
        Assert.Equal("hello", s.NodeId);
    }

    [Fact]
    public void A_hot_reload_mid_conversation_keeps_the_place_and_shows_the_new_version()
    {
        var files = Files();
        var v1 = Asset(Line("a", "npc", "First.", "b"), Line("b", "npc", "Second.", "c"), Line("c", "npc", "Third."));
        files.Write("r.dialogue.data.json", v1.ToJson());
        using var t = App(files);
        var data = t.Get<DataAssets>();
        var handle = data.LoadNow<DialogueAsset>("r.dialogue.data.json");
        var runner = t.Get<DialogueRunner>();
        var s = runner.Start(handle);
        var other = runner.Start(handle);
        s.Advance();
        Assert.Equal("Second.", s.Line.Text);

        // Edit the text of the current line and re-link b to a new node.
        var v2 = Asset(Line("a", "npc", "First.", "b"), Line("b", "npc", "Second, rewritten.", "new"), Line("new", "npc", "New!"), Line("c", "npc", "Third."));
        Reload(t, files, "r.dialogue.data.json", v2.ToJson());
        Assert.NotSame(v1, data.Get(handle));
        Assert.Equal("b", s.NodeId);
        Assert.Equal("Second, rewritten.", s.Line.Text);    // re-read at once
        s.Advance();
        Assert.Equal("New!", s.Line.Text);                  // the new link
        Assert.Equal("First.", other.Line.Text);

        // Removing the node a session stands on ends it with an error.
        Reload(t, files, "r.dialogue.data.json", Asset(Line("b", "npc", "Only b.")).ToJson());
        Assert.Equal(DialogueEndReason.Error, s.EndReason);
        Assert.Contains("removed the current node 'new'", s.LastError);
        Assert.Equal(DialogueEndReason.Error, other.EndReason);
    }

    private static void Reload(TestApp t, MemoryFileProvider files, string path, string json)
    {
        files.Write(path, json);
        t.Step();
        t.WaitForAssets();
        t.Step();
    }

    [Fact]
    public void Validation_finds_the_documented_problems()
    {
        var asset = new DialogueAsset
        {
            Start = "start",
            Variables =
            [
                new DialogueVariable { Name = "met", Scope = DialogueVariableScope.Global, Default = "false" },
                new DialogueVariable { Name = "bad name", Scope = DialogueVariableScope.Global },
                new DialogueVariable { Name = "d", Scope = DialogueVariableScope.Global, Default = "global.met" },
            ],
            Nodes =
            [
                Line("start", "npc", "Hi.", "ask"),
                Choice("ask",
                    Option("Ok", "nowhere", condition: "met && global.typo"),
                    Option("Hm", "set", condition: "(1 +"),
                    Option("Call", "end", condition: "unknown_fn(1)")),
                Set("set", "global.assigned = 1", "end"),
                Branch("br", "end", ("global.assigned > 0 && local.never", "end")),
                Line("start", "npc", "Duplicate id."),
                Line("orphan", "npc", "Nobody comes here.", "end"),
                Line("entry", "npc", "Code starts here.", "end") with { Entry = true },
                Line("empty", null, "", "end"),
                End("end"),
            ],
        };
        var issues = DialogueValidator.Validate(asset, new DialogueValidationOptions
        {
            Functions = new DialogueFunctions(),
            KnownVariables = ["global.from_game"],
        });
        void Has(DialogueIssueKind kind, string? node, string? field = null) =>
            Assert.True(issues.Any(i => i.Kind == kind && i.NodeId == node && (field == null || i.Field == field)),
                $"Missing {kind} at {node}.{field} in:\n{string.Join("\n", issues)}");
        Has(DialogueIssueKind.DanglingTarget, "ask", "Options[0].Target");
        Has(DialogueIssueKind.SyntaxError, "ask", "Options[1].Condition");
        Has(DialogueIssueKind.SyntaxError, null, "Default of d");            // a default must be a literal
        Has(DialogueIssueKind.UnknownFunction, "ask", "Options[2].Condition");
        Has(DialogueIssueKind.UnknownVariable, "ask", "Options[0].Condition"); // global.typo
        Has(DialogueIssueKind.UnknownVariable, "br", "Cases[0].Condition");    // local.never
        Has(DialogueIssueKind.BadId, "start", "Id");                            // duplicate
        Has(DialogueIssueKind.BadId, null, "Variables");                       // "bad name"
        Has(DialogueIssueKind.UnreachableNode, "orphan");
        Has(DialogueIssueKind.UnreachableNode, "br");
        Has(DialogueIssueKind.Incomplete, "empty", "Text");
        Assert.DoesNotContain(issues, i => i.Kind == DialogueIssueKind.UnreachableNode && i.NodeId == "entry");
        Assert.DoesNotContain(issues, i => i.Message.Contains("global.met") || i.Message.Contains("global.assigned"));
        Assert.Equal(DialogueSeverity.Error, issues.First(i => i.Kind == DialogueIssueKind.DanglingTarget).Severity);
        Assert.Equal(DialogueSeverity.Warning, issues.First(i => i.Kind == DialogueIssueKind.UnreachableNode).Severity);

        // The runner validates against its own functions and current variables.
        var runner = new DialogueRunner();
        runner.Variables.SetGlobal("typo", 1);
        Assert.DoesNotContain(runner.Validate(asset), i => i.Kind == DialogueIssueKind.UnknownVariable && i.NodeId == "ask");
    }

    [Fact]
    public void The_text_format_imports_into_an_equivalent_asset()
    {
        const string script = """
            # The robot.
            <<declare global.met_robot = false>>
            == start
            robot: Hello there! #robot.hello
            robot: You're new here, aren't you?
            * Who are you? -> who
            * I can help. -> help <<if !global.met_robot>> <<set global.met_robot = true>>
            * Bye. #robot.bye
            robot: Safe travels.
            <<end>>
            == who
            robot: A robot. Obviously.
            -> start
            == help entry
            <<event give_quest "gear", 1 + 1>>
            <<if global.met_robot -> thanks>>
            <<else -> start>>
            == thanks
            Narration: it beeps \# happily.
            """;
        var asset = DialogueScript.Import(script);
        Assert.Equal("start", asset.Start);
        Assert.Equal(DialogueVariableScope.Global, asset.Variables![0].Scope);
        Assert.Equal(["start", "start.2", "start.3", "start.4", "start.5", "who", "who.2", "help", "help.2", "thanks"], asset.Nodes!.Select(n => n.Id));
        var choice = asset.Nodes![2];
        Assert.Equal(DialogueNodeKind.Choice, choice.Kind);
        Assert.Equal("start.4", choice.Next);
        Assert.Equal("!global.met_robot", choice.Options![1].Condition);
        Assert.Equal("global.met_robot = true", choice.Options[1].Set);
        Assert.Equal("robot.bye", choice.Options[2].Key);
        Assert.Null(choice.Options[2].Target);
        Assert.Equal("robot.hello", asset.Nodes[0].Key);
        Assert.True(asset.Nodes[7].Entry);
        Assert.Equal(["\"gear\"", "1 + 1"], asset.Nodes[7].Parameters!);
        Assert.Equal("start", asset.Nodes[8].Next);
        Assert.Equal("Narration", asset.Nodes[9].Speaker); // "word:" is a speaker
        Assert.Equal("it beeps # happily.", asset.Nodes[9].Text);
        Assert.DoesNotContain(DialogueValidator.Validate(asset), i => i.Severity == DialogueSeverity.Error);

        var runner = new DialogueRunner();
        var s = runner.Start(asset);
        s.Advance();
        s.Advance();
        Assert.True(s.Choose(1));
        Assert.Equal("thanks", s.NodeId);
        Assert.True(runner.Variables.GetGlobal("met_robot").AsBool);

        var e = Assert.Throws<DialogueScriptException>(() => DialogueScript.Import("== a\n<<set x == 1>>"));
        Assert.Equal(2, e.LineNumber);
        Assert.Throws<DialogueScriptException>(() => DialogueScript.Import("<<else -> a>>"));
        Assert.Throws<DialogueScriptException>(() => DialogueScript.Import("<<launch>>"));
    }

    [Theory]
    [InlineData("Hello", 5)]
    [InlineData("<b>Hi</b> <color=gold>you</color>", 6)]
    [InlineData("a << b", 5)]
    [InlineData("x <icon=coin> y", 5)]
    [InlineData("a < b <nope> c", 14)]
    [InlineData("😀!", 2)]
    public void Visible_length_counts_what_a_reader_sees(string markup, int expected) =>
        Assert.Equal(expected, DialogueText.VisibleLength(markup));

    [Fact]
    public void Reveal_cuts_after_visible_characters_keeping_tags()
    {
        const string text = "<b>Hi</b> <color=gold>you</color>";
        Assert.Equal("<b>", DialogueText.Reveal(text, 0));
        Assert.Equal("<b>H", DialogueText.Reveal(text, 1));
        Assert.Equal("<b>Hi", DialogueText.Reveal(text, 2));
        Assert.Equal("<b>Hi</b> <color=gold>y", DialogueText.Reveal(text, 4));
        Assert.Same(text, DialogueText.Reveal(text, 6));
        Assert.Same(text, DialogueText.Reveal(text, 100));
        Assert.Equal("a <<", DialogueText.Reveal("a << b", 3));
        Assert.Equal("", DialogueText.Reveal(null, 3));
    }
}
