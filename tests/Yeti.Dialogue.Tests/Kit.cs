using Yeti.Dialogue;

namespace Yeti.Dialogue.Tests;

/// <summary>Short builders for dialogue assets in tests.</summary>
internal static class Kit
{
    public static DialogueNode Line(string id, string? speaker, string text, string? next = null, string? key = null) =>
        new() { Id = id, Kind = DialogueNodeKind.Line, Speaker = speaker, Text = text, Next = next, Key = key };

    public static DialogueNode Choice(string id, params DialogueOption[] options) =>
        new() { Id = id, Kind = DialogueNodeKind.Choice, Options = options };

    public static DialogueOption Option(string text, string? target, string? condition = null, string? set = null, bool showUnavailable = false) =>
        new() { Text = text, Target = target, Condition = condition, Set = set, ShowUnavailable = showUnavailable };

    public static DialogueNode Branch(string id, string? otherwise, params (string Condition, string Target)[] cases) =>
        new() { Id = id, Kind = DialogueNodeKind.Branch, Next = otherwise, Cases = cases.Select(c => new DialogueCase { Condition = c.Condition, Target = c.Target }).ToArray() };

    public static DialogueNode Event(string id, string name, string? next, params string[] parameters) =>
        new() { Id = id, Kind = DialogueNodeKind.Event, Event = name, Next = next, Parameters = parameters };

    public static DialogueNode Set(string id, string assignments, string? next) =>
        new() { Id = id, Kind = DialogueNodeKind.SetVariable, Set = assignments, Next = next };

    public static DialogueNode Jump(string id, string target) => new() { Id = id, Kind = DialogueNodeKind.Jump, Next = target };

    public static DialogueNode End(string id) => new() { Id = id, Kind = DialogueNodeKind.End };

    public static DialogueAsset Asset(params DialogueNode[] nodes) => new() { Nodes = nodes };

    /// <summary>The quest-giver conversation most tests use.</summary>
    public static DialogueAsset Robot() => new()
    {
        Start = "hello",
        Variables =
        [
            new DialogueVariable { Name = "helped", Scope = DialogueVariableScope.Global, Default = "false" },
            new DialogueVariable { Name = "trust", Scope = DialogueVariableScope.Actor, Default = "0" },
        ],
        Nodes =
        [
            Line("hello", "npc", "Hello, {player.name}.", "check"),
            Branch("check", "ask", ("helped", "thanks")),
            Choice("ask",
                Option("Who are you?", "who"),
                Option("I'll help.", "accept", set: "helped = true; npc.trust += 1"),
                Option("Give me gold.", "gold", condition: "npc.trust > 2", showUnavailable: true),
                Option("Bye.", null)),
            Line("who", "npc", "A robot.", "ask"),
            Event("accept", "give_quest", "accepted", "\"gear\"", "1 + 1"),
            Line("accepted", "npc", "Thank you!", "end"),
            Line("gold", "npc", "Here.", "end"),
            Line("thanks", "npc", "Thanks again.", "end"),
            End("end"),
        ],
    };
}
