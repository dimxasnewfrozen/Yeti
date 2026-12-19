using System.Globalization;
using Yeti.Scripting;
using static Yeti.Dialogue.Tests.Kit;

namespace Yeti.Dialogue.Tests;

public class RunnerTests
{
    private static DialogueRunner Runner() => new();

    private static DialogueParticipants People() => new DialogueParticipants().Add("player", "hero").Add("npc", "robot");

    [Fact]
    public void Lines_choices_branches_events_and_sets_run_in_order()
    {
        var runner = Runner();
        runner.Variables.SetActor("hero", "name", "Ada");
        var s = runner.Start(Robot(), participants: People());

        Assert.Equal(DialogueState.Line, s.State);
        Assert.Equal("hello", s.Line.NodeId);
        Assert.Equal("Hello, Ada.", s.Line.Text);                 // {player.name}: the hero's actor variable
        Assert.Equal(("npc", "robot"), (s.Line.Speaker, s.Line.Actor));
        Assert.Equal([DialogueEventKind.LineShown], runner.Events.ToArray().Select(e => e.Kind));

        Assert.True(s.Advance());                                // -> check (helped is false: default) -> ask
        Assert.Equal(DialogueState.Choices, s.State);
        Assert.Equal("Hello, Ada.", s.Line.Text);                 // the line before the choices stays shown
        var choices = s.Choices.ToArray();
        Assert.Equal(["Who are you?", "I'll help.", "Give me gold.", "Bye."], choices.Select(c => c.Text));
        Assert.Equal([true, true, false, true], choices.Select(c => c.IsAvailable));
        Assert.False(s.Advance());                               // choosing, not advancing
        Assert.False(s.Choose(2));                               // unavailable
        Assert.False(s.Choose(9));

        Assert.True(s.Choose(0));                                // who -> back to ask
        Assert.Equal("A robot.", s.Line.Text);
        s.Advance();
        Assert.Equal(DialogueState.Choices, s.State);
        Assert.Equal(2, s.Visits("ask"));

        runner.ClearEvents();
        Assert.True(s.Choose(1));                                // sets, raises give_quest, shows "Thank you!"
        Assert.True(runner.Variables.GetGlobal("helped").AsBool);
        Assert.Equal(1, runner.Variables.GetActor("robot", "trust").AsInt); // npc.trust: 0 (default) + 1
        var events = runner.Events.ToArray();
        Assert.Equal([DialogueEventKind.Event, DialogueEventKind.LineShown], events.Select(e => e.Kind));
        Assert.Equal("give_quest", events[0].Name);
        Assert.Equal(["gear", "2"], events[0].Parameters.ToArray().Select(p => p.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal("Thank you!", s.Line.Text);

        s.Advance();                                             // -> end
        Assert.Equal(DialogueState.Ended, s.State);
        Assert.Equal(DialogueEndReason.Finished, s.EndReason);
        Assert.Equal(DialogueEventKind.Ended, runner.Events[^1].Kind);
        Assert.False(s.Advance());
        Assert.False(s.Stop());

        // The flag is global: the next conversation branches past the question.
        var again = runner.Start(Robot(), participants: People());
        again.Advance();
        Assert.Equal("Thanks again.", again.Line.Text);
    }

    [Fact]
    public void Options_without_targets_go_to_the_choice_s_next_and_no_available_option_falls_through()
    {
        var asset = Asset(
            Choice("c", Option("Only if rich", "rich", condition: "global.gold > 100"), Option("Fine", null)) with { Next = "after" },
            Line("after", null, "After."),
            Line("rich", null, "Rich."));
        var runner = Runner();
        var s = runner.Start(asset);
        Assert.Equal(1, s.Choices.Length);
        s.Choose(0);
        Assert.Equal("After.", s.Line.Text);
        Assert.Null(s.Line.Speaker);                             // narration

        var none = runner.Start(Asset(Choice("c", Option("Never", "x", condition: "false")) with { Next = "after" }, Line("after", null, "Skipped.")));
        Assert.Equal(DialogueState.Line, none.State);
        Assert.Equal("Skipped.", none.Line.Text);
    }

    [Fact]
    public void Waiting_events_hold_until_advance_and_stop_ends_with_its_reason()
    {
        var runner = Runner();
        var s = runner.Start(Asset(
            Event("cut", "cutscene", "after") with { Wait = true },
            Line("after", "npc", "Done.")));
        Assert.Equal(DialogueState.Waiting, s.State);
        Assert.Equal("cutscene", s.WaitingEvent);
        Assert.Empty(s.Choices.ToArray());
        Assert.True(s.Advance());
        Assert.Equal("Done.", s.Line.Text);
        Assert.True(s.Stop());
        Assert.Equal(DialogueEndReason.Stopped, s.EndReason);
        Assert.Equal(DialogueEndReason.Stopped, runner.Events[^1].EndReason);
        Assert.Equal(1, runner.Sessions.Length);
        runner.Update();
        Assert.Equal(0, runner.Sessions.Length);                 // ended sessions go at the next update
        Assert.Equal(0, runner.Events.Length);
    }

    [Fact]
    public void Graph_errors_end_the_conversation_and_expression_errors_do_not()
    {
        var runner = Runner();
        var dangling = runner.Start(Asset(Line("a", null, "A", "missing")));
        dangling.Advance();
        Assert.Equal(DialogueEndReason.Error, dangling.EndReason);
        Assert.Contains("missing", dangling.LastError);

        var loop = runner.Start(Asset(Jump("a", "b"), Jump("b", "a")));
        Assert.Equal(DialogueEndReason.Error, loop.EndReason);
        Assert.Contains("a loop?", loop.LastError);

        var badStart = runner.Start(Asset(Line("a", null, "A")), "nowhere");
        Assert.Equal(DialogueEndReason.Error, badStart.EndReason);

        // A condition that fails to evaluate is false; a broken assignment is skipped; the conversation goes on.
        var soft = runner.Start(Asset(
            Branch("b", "fallback", ("1 / 0 == 1", "never"), ("syntax error here ((", "never")),
            Line("fallback", null, "Still here.", "s"),
            Set("s", "local.x = \"a\" - 1", "t"),
            Line("t", null, "And here."),
            Line("never", null, "No.")));
        Assert.Equal("Still here.", soft.Line.Text);
        Assert.Contains("Division by zero", soft.LastError);
        soft.Advance();
        Assert.Equal("And here.", soft.Line.Text);
        Assert.Contains("needs numbers", soft.LastError);
        Assert.True(soft.GetLocal("x").IsNone);
    }

    [Fact]
    public void Variable_scopes_are_kept_apart()
    {
        var runner = Runner();
        var asset = new DialogueAsset
        {
            Variables = [new DialogueVariable { Name = "count", Scope = DialogueVariableScope.Conversation, Default = "10" }],
            Nodes =
            [
                Set("s", "count += 1; global.count = 5; npc.count = 7; speaker.mood = \"x\"", "l"),
                Line("l", "npc", "{count} {global.count} {npc.count} {robot.count} {speaker.count} {nobody.count} {{braces}} {not a var}", "m"),
                Set("m", "speaker.mood = \"happy\"", "n"),
                Line("n", null, "{local.count}"),
            ],
        };
        var a = runner.Start(asset, participants: People());
        Assert.Equal(11, a.GetLocal("count").AsInt);             // declared default 10, + 1
        Assert.Equal("11 5 7 7 7  {braces} {not a var}", a.Line.Text);
        Assert.Contains("'speaker' has no actor", a.LastError);  // before any line, speaker means nobody
        a.Advance();
        Assert.Equal("happy", runner.Variables.GetActor("robot", "mood").AsString); // speaker = the npc's actor
        var b = runner.Start(asset, participants: People());
        Assert.Equal(11, b.GetLocal("count").AsInt);             // locals are per conversation
        Assert.Equal(7, runner.Variables.GetActor("robot", "count").AsInt);
        Assert.True(runner.Variables.GetActor("npc", "count").IsNone); // roles map to actors
    }

    [Fact]
    public void Several_sessions_run_side_by_side_and_deterministically()
    {
        var asset = Asset(
            Set("r", "local.a = random(1, 1000); local.b = random(1, 1000)", "l"),
            Line("l", "guard", "{local.a} {local.b}", "l2"),
            Line("l2", "guard", "again", "l"));
        string Run(int seed, out DialogueSession session)
        {
            var runner = Runner();
            session = runner.Start(asset, seed: seed);
            var bark = runner.Start(Asset(Line("x", "crow", "Caw.", "x")));
            for (var i = 0; i < 5; i++)
            {
                session.Advance();
                bark.Advance();
            }
            Assert.Equal(2, runner.Sessions.Length);
            Assert.Equal(6, bark.Visits("x"));
            return session.Capture().Random + ":" + session.Visits("l");
        }
        Assert.Equal(Run(42, out var s1), Run(42, out var s2));
        Assert.NotEqual(Run(42, out _), Run(7, out _));
        Assert.Equal(s1.GetLocal("a"), s2.GetLocal("a"));
        Assert.InRange(s1.GetLocal("a").AsInt, 1, 1000);
    }

    [Fact]
    public void Capture_and_resume_restore_a_conversation_without_running_it()
    {
        var server = Runner();
        var s = server.Start(Robot(), participants: People());
        s.SetLocal("mood", "grumpy");
        s.Advance();                                             // at the choices
        var state = s.Capture();
        Assert.Equal("ask", state.Node);
        Assert.Equal([0, 1, 2, 3], state.Options!);
        Assert.Equal([true, true, false, true], state.Available!);

        // A client with the same asset shows it, without side effects and without events.
        var client = Runner();
        var mirror = client.Resume(Robot(), state, People());
        Assert.Equal(DialogueState.Choices, mirror.State);
        Assert.Equal(["Who are you?", "I'll help.", "Give me gold.", "Bye."], mirror.Choices.ToArray().Select(c => c.Text));
        Assert.Equal("hello", mirror.Line.NodeId);
        Assert.Equal("grumpy", mirror.GetLocal("mood").AsString);
        Assert.Equal(1, mirror.Visits("hello"));
        Assert.Equal(0, client.Events.Length);
        // The client sends the choice; the server applies it and sends the new state.
        s.Choose(0);
        var next = client.Resume(Robot(), s.Capture(), People());
        Assert.Equal("A robot.", next.Line.Text);
    }

    [Fact]
    public void Scripts_on_participant_entities_receive_the_events()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new DialoguePlugin()));
        var npc = t.World.CreateEntity();
        var player = t.World.CreateEntity();
        var listener = t.Get<ScriptRunner>().Add<Listener>(npc);
        t.Step();
        var runner = t.Get<DialogueRunner>();
        var s = runner.Start(Robot(), participants: new DialogueParticipants().Add("player", "hero", player).Add("npc", "robot", npc));
        s.Advance();
        s.Choose(1);
        Assert.Equal(["LineShown", "ChoicesShown", "Event:give_quest", "LineShown"], listener.Seen);
        t.Step();
        Assert.Equal(0, runner.Events.Length);                   // cleared each frame
    }

    private sealed class Listener : Script, IScriptHandler<DialogueEvent>
    {
        public readonly List<string> Seen = [];

        public void OnEvent(in DialogueEvent e) => Seen.Add(e.Kind == DialogueEventKind.Event ? "Event:" + e.Name : e.Kind.ToString());
    }

    [Fact]
    public void Advancing_lines_allocates_nothing_in_steady_state()
    {
        var runner = Runner();
        var asset = new DialogueAsset
        {
            Variables = [new DialogueVariable { Name = "n", Scope = DialogueVariableScope.Global, Default = "0" }],
            Nodes =
            [
                Line("a", "npc", "<b>One</b> line.", "count"),
                Set("count", "n += 1", "check"),
                Branch("check", "b", ("n > 1000000 && visited(\"a\") > 0", "a")),
                Line("b", "player", "Another line.", "c"),
                Choice("c", Option("Go on", "a", condition: "n >= 0"), Option("Never", "a", condition: "false")),
            ],
        };
        var s = runner.Start(asset, participants: People());
        void Step()
        {
            for (var i = 0; i < 50; i++)
            {
                if (s.State == DialogueState.Choices) s.Choose(0);
                else s.Advance();
                _ = s.Line.Text;
            }
            runner.ClearEvents();
        }
        for (var i = 0; i < 20; i++) Step(); // warm up
        var step = (Action)Step;
        Allocations.AssertNone(step);
        Assert.True(runner.Variables.GetGlobal("n").AsInt > 300); // about 16 loops per step: line, line, choice
    }
}
