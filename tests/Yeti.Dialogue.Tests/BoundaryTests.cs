namespace Yeti.Dialogue.Tests;

public class BoundaryTests
{
    [Fact]
    public void The_dialogue_packages_expose_no_third_party_types()
    {
        Assert.Empty(SdkBoundary.FindViolations(typeof(DialogueRunner).Assembly));
        Assert.Empty(SdkBoundary.FindViolations(typeof(DialogueBox).Assembly));
        Assert.Empty(SdkBoundary.FindViolations(typeof(Editor.DialogueEditorPlugin).Assembly));
    }

    [Fact]
    public void The_runtime_references_only_core()
    {
        var references = typeof(DialogueRunner).Assembly.GetReferencedAssemblies().Select(a => a.Name!).Where(n => n.StartsWith("Yeti", StringComparison.Ordinal) || n.Contains("raylib", StringComparison.OrdinalIgnoreCase) || n.Contains("ImGui"));
        Assert.Equal(["Yeti.Core"], references);
    }

    [Fact]
    public void Defaults_match_the_guide()
    {
        var config = new DialogueConfig();
        Assert.Equal((1000, true, true, SystemOrder.Engine + 60), (config.MaxStepsPerAdvance, config.RaiseToScripts, config.FollowHotReload, config.UpdateOrder));
        var box = new DialogueBoxStyle();
        Assert.Equal((45f, 100, true, true), (box.CharactersPerSecond, box.CanvasOrder, box.UseUnscaledTime, box.CloseWhenEnded));
        var bubbles = new SpeechBubbleStyle();
        Assert.Equal((1.5f, 0.06f, 10, false), (bubbles.MinSeconds, bubbles.SecondsPerCharacter, bubbles.CanvasOrder, bubbles.UseUnscaledTime));
        Assert.Equal((4096, 64, 16), (DialogueExpression.MaxLength, DialogueExpression.MaxDepth, DialogueExpression.MaxArguments));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DialoguePlugin(new DialogueConfig { MaxStepsPerAdvance = 0 }));
    }
}
