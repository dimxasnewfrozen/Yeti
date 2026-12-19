using System.Globalization;
using static Yeti.Dialogue.Tests.Kit;

namespace Yeti.Dialogue.Tests;

/// <summary>M18 review: events raised late in a frame reach readers, and parameters survive a growing buffer.</summary>
public class EventReadingTests
{
    private static DialogueAsset Lines() => Asset(
        Line("a", "npc", "One.", "b"),
        Line("b", "npc", "Two.", "c"),
        Line("c", "npc", "Three.", "d"),
        Line("d", "npc", "Four.", "end"),
        End("end"));

    /// <summary>Advances the session when <see cref="Due"/> is set; added to a late phase.</summary>
    private sealed class Advancer(Func<DialogueSession?> session) : GameSystem
    {
        public bool Due;

        protected override void OnUpdate()
        {
            if (!Due) return;
            Due = false;
            session()!.Advance();
        }
    }

    /// <summary>An Update reader with a cursor, recording what it sees each frame.</summary>
    private sealed class CursorReader(DialogueRunner runner) : GameSystem
    {
        private DialogueEventCursor _cursor;
        public readonly List<string> Seen = [];

        protected override void OnUpdate()
        {
            foreach (var e in runner.ReadEvents(ref _cursor))
                Seen.Add(e.Kind == DialogueEventKind.LineShown ? e.Session.Line.NodeId! : e.Kind.ToString());
        }
    }

    [Fact]
    public void Advances_in_PostUpdate_and_RenderUI_reach_an_Update_reader_next_frame_exactly_once()
    {
        DialogueSession? session = null;
        var late = new Advancer(() => session);
        var ui = new Advancer(() => session);
        CursorReader? reader = null;
        using var t = TestApp.Create(app =>
        {
            app.AddPlugin(new DialoguePlugin());
            reader = new CursorReader(app.Resources.Get<DialogueRunner>());
            app.AddSystem(Phase.Update, reader);
            app.AddSystem(Phase.PostUpdate, late);
            app.AddSystem(Phase.RenderUI, ui);
        });
        var runner = t.Get<DialogueRunner>();
        t.Step();
        session = runner.Start(Lines());              // between frames: "a" is shown
        t.Step();
        Assert.Equal(["a"], reader!.Seen);

        late.Due = true;                              // "b" is shown in PostUpdate, after the reader ran
        t.Step();
        Assert.Equal(["a"], reader.Seen);
        t.Step();
        Assert.Equal(["a", "b"], reader.Seen);       // next frame, once
        t.Step(3);
        Assert.Equal(["a", "b"], reader.Seen);

        ui.Due = true;                                // "c" is shown in RenderUI
        t.App.Render();
        t.Step();
        Assert.Equal(["a", "b", "c"], reader.Seen);
        Assert.Equal(0, runner.Events.Length);        // Events itself holds only this frame's
        t.Step(2);
        t.App.Render();
        Assert.Equal(["a", "b", "c"], reader.Seen);

        // Raised during Update itself (after the reader, in the same phase), then two in one frame.
        late.Due = true;
        t.Step();
        session.Advance();                            // "end" between frames: Ended
        t.Step();
        Assert.Equal(["a", "b", "c", "d", "Ended"], reader.Seen);
        t.Step(3);
        Assert.Equal(["a", "b", "c", "d", "Ended"], reader.Seen);
    }

    [Fact]
    public void A_cursor_misses_nothing_and_repeats_nothing_across_ClearEvents_and_Update()
    {
        var runner = new DialogueRunner();
        var cursor = default(DialogueEventCursor);
        var s = runner.Start(Lines());
        Assert.Equal(1, runner.ReadEvents(ref cursor).Length);
        Assert.Equal(0, runner.ReadEvents(ref cursor).Length);
        s.Advance();
        runner.Update();                              // "b" becomes last frame's: still readable
        Assert.Equal(0, runner.Events.Length);
        Assert.Equal("b", runner.ReadEvents(ref cursor)[0].Session.Line.NodeId);
        runner.Update();
        s.Advance();
        runner.ClearEvents();
        Assert.Equal(0, runner.ReadEvents(ref cursor).Length);
        s.Advance();
        Assert.Equal(1, runner.ReadEvents(ref cursor).Length);
    }

    [Fact]
    public void Event_parameters_survive_a_function_that_starts_another_session_and_grows_the_buffer()
    {
        var runner = new DialogueRunner();
        // The inner conversation raises an event with 40 parameters: more than the runner's 16-value buffer holds.
        var many = Enumerable.Range(0, 40).Select(i => (100 + i).ToString(CultureInfo.InvariantCulture)).ToArray();
        var inner = Asset(Event("big", "inner", "line", many), Line("line", "npc", "Inner.", null));
        runner.Functions.Register("side", (args, _) =>
        {
            runner.Start(inner);
            return DialogueValue.Int(7);
        }, 0, 0);
        var outer = Asset(Event("e", "outer", "line", "1", "side()", "3"), Line("line", "npc", "Outer.", null));

        // Each Update swaps buffers; run it on both so the growth is hit whichever is current.
        for (var frame = 0; frame < 2; frame++)
        {
            runner.Update();
            runner.Start(outer);
            DialogueEvent? found = null, innerEvent = null;
            foreach (var e in runner.Events)
                if (e.Name == "outer") found = e;
                else if (e.Name == "inner") innerEvent = e;
            Assert.Equal(["1", "7", "3"], found!.Value.Parameters.ToArray().Select(p => p.ToString(CultureInfo.InvariantCulture)));
            Assert.Equal(many, innerEvent!.Value.Parameters.ToArray().Select(p => p.ToString(CultureInfo.InvariantCulture)));
        }
    }
}
