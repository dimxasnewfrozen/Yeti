using Yeti.Input;
using Yeti.UI;
using static Yeti.Dialogue.Tests.Kit;

namespace Yeti.Dialogue.Tests;

/// <summary>The client helpers' logic, driven directly (no window): the dialogue box and speech bubbles.</summary>
public class PresentationTests
{
    private static (TestApp App, DialogueRunner Runner) Setup()
    {
        var t = TestApp.Create(app =>
        {
            app.AddPlugin(new DialoguePlugin());
            app.Resources.Insert(new UiEvents());
            app.Resources.Insert(new UiFocus());
        });
        return (t, t.Get<DialogueRunner>());
    }

    [Fact]
    public void The_button_that_started_the_conversation_leads_through_its_lines()
    {
        var (t, runner) = Setup();
        using var _ = t;
        t.Get<InputActions>().Button("interact").Bind(Key.E);
        var box = new DialogueBox(t.World, t.Resources, new DialogueBoxStyle { CharactersPerSecond = 0 });
        runner.Presenter = box.Show;
        t.Input.Press(Key.E);
        t.Step();
        var s = runner.Start(Robot(), participants: new DialogueParticipants().Add("player", "hero").Add("npc", "robot"));
        Assert.True(runner.Present(s));
        box.Update(0);                                               // still the press that started it
        Assert.Equal("hello", s.NodeId);
        t.Input.Release(Key.E);
        t.Step();
        box.Update(0);
        t.Input.Press(Key.E);
        t.Step();
        box.Update(0);
        Assert.Equal(DialogueState.Choices, s.State);
    }

    [Fact]
    public void The_box_types_lines_out_shows_choices_as_buttons_and_closes_at_the_end()
    {
        var (t, runner) = Setup();
        using var _ = t;
        var box = new DialogueBox(t.World, t.Resources, new DialogueBoxStyle { CharactersPerSecond = 10 });
        var s = runner.Start(Robot(), participants: new DialogueParticipants().Add("player", "hero").Add("npc", "robot"));
        box.Show(s);
        Assert.True(box.IsOpen);
        Assert.Equal("npc", box.SpeakerLabel.Get<UiText>().Text);    // no "speaker.npc" string: the id as written
        Assert.False(box.Panel.HasTag<UiHidden>());
        Assert.Equal(0, box.VisibleCharacters);

        box.Update(0.35f);                                           // 3.5 characters at 10/s
        Assert.Equal(3, box.VisibleCharacters);
        var label = box.TextLabel.Get<UiText>();
        Assert.Equal("Hello, .", label.Text);                        // the whole line, laid out once (no string per character)
        Assert.Equal(3, label.MaxVisibleCharacters);                 // only "Hel" draws
        var whole = label.Text;
        box.Update(0.1f);
        Assert.Same(whole, box.TextLabel.Get<UiText>().Text);        // revealing more doesn't allocate a new string
        Assert.Equal(4, box.TextLabel.Get<UiText>().MaxVisibleCharacters);
        Assert.True(box.IsRevealing);
        Assert.True(box.Submit());                                   // the first submit finishes the line
        Assert.Equal("Hello, .", box.TextLabel.Get<UiText>().Text);
        Assert.Null(box.TextLabel.Get<UiText>().MaxVisibleCharacters); // all of it
        Assert.Equal("hello", s.NodeId);
        Assert.True(box.Submit());                                   // the second advances
        box.Update(0);
        Assert.Equal(DialogueState.Choices, s.State);
        Assert.False(box.ChoiceList.HasTag<UiHidden>());             // the line was already shown: choices at once
        var buttons = box.ChoiceButtons.ToArray();
        Assert.Equal(4, buttons.Length);
        Assert.Equal("Who are you?", buttons[0].Get<UiText>().Text);
        Assert.False(buttons[2].Get<UiButton>().Interactable);       // "Give me gold." is unavailable
        Assert.Equal(box.Style.UnavailableColor, buttons[2].Get<UiText>().Color);
        Assert.Equal(buttons[0], t.Get<UiFocus>().Focused);          // gamepad and keys land on the first choice
        Assert.False(box.Panel.Get<UiButton>().Interactable);

        Assert.False(box.Choose(2));
        Assert.True(box.Choose(3));                                  // "Bye." ends it
        box.Update(0);
        Assert.False(box.IsOpen);
        Assert.True(box.Panel.HasTag<UiHidden>());
    }

    [Fact]
    public void Speech_bubbles_follow_a_bark_conversation_over_its_speakers()
    {
        var (t, runner) = Setup();
        using var _ = t;
        var crow = t.World.CreateEntity();
        var guard = t.World.CreateEntity();
        var bubbles = new SpeechBubbles(t.World, t.Resources, new SpeechBubbleStyle { MinSeconds = 1, SecondsPerCharacter = 0 });
        var bark = runner.Start(Asset(
                Line("a", "crow", "Caw!", "b"),
                Line("b", "guard", "Quiet, bird.", "c"),
                Choice("c", Option("Never", null, condition: "false"), Option("Auto", "d")),
                Line("d", "nobody", "No entity: skipped.")),
            participants: new DialogueParticipants().Add("crow", "crow", crow).Add("guard", "guard", guard));
        bubbles.Play(bark);
        bubbles.Update(0.1f);
        Assert.Equal(1, bubbles.ActiveCount);
        var first = bubbles.Show(crow, "Caw!");                        // the same bubble, reused for the same speaker
        Assert.Equal(crow, first.Get<UiWorldAnchor>().Target);
        bubbles.Update(1f);                                             // the crow's line times out: on to the guard
        Assert.Equal("b", bark.NodeId);
        bubbles.Update(0.1f);
        Assert.Equal(1, bubbles.ActiveCount);                         // the crow's timed-out bubble was reused
        bubbles.Update(1f);                                             // -> choice: the first available is picked -> d
        bubbles.Update(0.1f);
        Assert.Equal("d", bark.NodeId);
        bubbles.Update(1.1f);
        Assert.False(bark.IsActive);
        bubbles.Update(0);
        Assert.Equal(0, bubbles.PlayingCount);
        Assert.Equal(0, bubbles.ActiveCount);
        Assert.True(bubbles.Hide(crow) == false);
    }
}
