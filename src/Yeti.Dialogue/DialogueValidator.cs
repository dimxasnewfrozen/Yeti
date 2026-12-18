using Yeti.Localization;

namespace Yeti.Dialogue;

/// <summary>How bad a <see cref="DialogueIssue"/> is.</summary>
public enum DialogueSeverity
{
    /// <summary>Probably a mistake, but the conversation runs.</summary>
    Warning,

    /// <summary>The conversation will fail or misbehave where this is.</summary>
    Error,
}

/// <summary>What a <see cref="DialogueIssue"/> is about.</summary>
public enum DialogueIssueKind
{
    /// <summary>An expression doesn't parse (or a default isn't a literal).</summary>
    SyntaxError,

    /// <summary>A node has no id, or two nodes share one.</summary>
    BadId,

    /// <summary>A target, next node or start names no node.</summary>
    DanglingTarget,

    /// <summary>No path from the start (or an entry node) reaches the node.</summary>
    UnreachableNode,

    /// <summary>An expression reads a variable that is neither declared, assigned in the asset, known to the game nor set.</summary>
    UnknownVariable,

    /// <summary>An expression calls a function that isn't registered.</summary>
    UnknownFunction,

    /// <summary>A localization key isn't in the string tables checked.</summary>
    MissingLocalizationKey,

    /// <summary>A node lacks what its kind needs (a line without text, a choice without options, an event without a name).</summary>
    Incomplete,
}

/// <summary>A problem <see cref="DialogueValidator"/> found.</summary>
/// <param name="Severity">How bad it is.</param>
/// <param name="Kind">What it is about.</param>
/// <param name="NodeId">The node it is in, or null (the asset's start or variables).</param>
/// <param name="Field">The field (<c>Next</c>, <c>Options[1].Condition</c>, <c>Key</c>), or null.</param>
/// <param name="Message">What's wrong, for writers.</param>
/// <param name="Position">For syntax errors: the offset in the field's text; else -1.</param>
public readonly record struct DialogueIssue(DialogueSeverity Severity, DialogueIssueKind Kind, string? NodeId, string? Field, string Message, int Position = -1)
{
    /// <inheritdoc />
    public override string ToString() => $"{Severity} {Kind} at {NodeId ?? "(asset)"}{(Field != null ? "." + Field : "")}: {Message}";
}

/// <summary>What <see cref="DialogueValidator.Validate"/> checks against. Everything is optional.</summary>
public sealed class DialogueValidationOptions
{
    /// <summary>Functions that exist; null skips the unknown-function check.</summary>
    public DialogueFunctions? Functions { get; init; }

    /// <summary>Variables that are set count as known (the game's current state).</summary>
    public DialogueVariables? Variables { get; init; }

    /// <summary>More variables the game sets, fully qualified: <c>global.gold</c>, <c>local.x</c>, or <c>*.name</c> for an actor variable of anyone.</summary>
    public IReadOnlyCollection<string>? KnownVariables { get; init; }

    /// <summary>Checks keys against its current fallback chain; null skips the check unless <see cref="StringTables"/> are given.</summary>
    public Localizer? Localizer { get; init; }

    /// <summary>Checks keys against each table (one per locale), reporting the locales that lack each key.</summary>
    public IReadOnlyCollection<StringTable>? StringTables { get; init; }

    /// <summary>Whether to report unreachable nodes. Defaults to true.</summary>
    public bool CheckUnreachable { get; init; } = true;
}

/// <summary>
/// Checks a <see cref="DialogueAsset"/> before it runs: syntax errors, bad or duplicate ids, dangling targets,
/// unreachable nodes, unknown variables and functions, missing localization keys and incomplete nodes. The editor's
/// Dialogue panel shows the result; tests and build steps can call it too.
/// </summary>
public static class DialogueValidator
{
    /// <summary>Every issue in <paramref name="asset"/>, in node order.</summary>
    public static List<DialogueIssue> Validate(DialogueAsset asset, DialogueValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        options ??= new DialogueValidationOptions();
        var issues = new List<DialogueIssue>();
        var graph = new DialogueGraph(asset);
        var nodes = asset.Nodes ?? [];

        // Ids and declarations.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (string.IsNullOrEmpty(n.Id)) issues.Add(Error(DialogueIssueKind.BadId, null, "Id", $"A {n.Kind} node has no id."));
            else if (!seen.Add(n.Id)) issues.Add(Error(DialogueIssueKind.BadId, n.Id, "Id", $"Two nodes are called '{n.Id}'; targets go to the first."));
        }
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in asset.Variables ?? [])
        {
            if (!DialogueFunctions.IsIdentifier(v.Name))
                issues.Add(Error(DialogueIssueKind.BadId, null, "Variables", $"'{v.Name}' isn't a variable name (letters, digits and '_')."));
            else if (!declared.Add(v.Name!))
                issues.Add(Warning(DialogueIssueKind.BadId, null, "Variables", $"The variable '{v.Name}' is declared twice."));
        }
        foreach (var e in graph.Errors)
            issues.Add(new DialogueIssue(DialogueSeverity.Error, DialogueIssueKind.SyntaxError, e.NodeId, e.Field, e.Error.Message, e.Error.Position));

        // Start and targets.
        if (asset.Start != null && graph.Start == DialogueGraph.Dangling)
            issues.Add(Error(DialogueIssueKind.DanglingTarget, null, "Start", $"The start node '{asset.Start}' doesn't exist."));
        for (var i = 0; i < nodes.Length; i++)
        {
            ref readonly var s = ref nodes[i];
            ref readonly var n = ref graph.Nodes[i];
            if (n.Next == DialogueGraph.Dangling) issues.Add(Dangling(s.Id, "Next", s.Next));
            for (var o = 0; o < n.Options.Length; o++)
                if (n.Options[o].Target == DialogueGraph.Dangling) issues.Add(Dangling(s.Id, $"Options[{o}].Target", n.Options[o].TargetName));
            for (var c = 0; c < n.Cases.Length; c++)
                if (n.Cases[c].Target == DialogueGraph.Dangling) issues.Add(Dangling(s.Id, $"Cases[{c}].Target", n.Cases[c].TargetName));
            Completeness(s, issues);
        }

        if (options.CheckUnreachable) Reachability(asset, graph, issues);
        Variables(asset, graph, options, issues);
        if (options.Functions != null) Functions(graph, options.Functions, issues);
        if (options.Localizer != null || options.StringTables != null) Keys(asset, options, issues);
        return issues;
    }

    private static DialogueIssue Error(DialogueIssueKind kind, string? node, string? field, string message) => new(DialogueSeverity.Error, kind, node, field, message);
    private static DialogueIssue Warning(DialogueIssueKind kind, string? node, string? field, string message) => new(DialogueSeverity.Warning, kind, node, field, message);

    private static DialogueIssue Dangling(string? node, string field, string? target) =>
        Error(DialogueIssueKind.DanglingTarget, node, field, $"'{target}' names no node.");

    private static void Completeness(in DialogueNode n, List<DialogueIssue> issues)
    {
        switch (n.Kind)
        {
            case DialogueNodeKind.Line when string.IsNullOrEmpty(n.Text) && string.IsNullOrEmpty(n.Key):
                issues.Add(Warning(DialogueIssueKind.Incomplete, n.Id, "Text", "The line has no text or key."));
                break;
            case DialogueNodeKind.Choice when n.Options is not { Length: > 0 }:
                issues.Add(Warning(DialogueIssueKind.Incomplete, n.Id, "Options", "The choice has no options; it goes straight to Next."));
                break;
            case DialogueNodeKind.Choice:
                for (var o = 0; o < n.Options.Length; o++)
                    if (string.IsNullOrEmpty(n.Options[o].Text) && string.IsNullOrEmpty(n.Options[o].Key))
                        issues.Add(Warning(DialogueIssueKind.Incomplete, n.Id, $"Options[{o}].Text", "The option has no text or key."));
                break;
            case DialogueNodeKind.Event when string.IsNullOrEmpty(n.Event):
                issues.Add(Warning(DialogueIssueKind.Incomplete, n.Id, "Event", "The event node has no event name."));
                break;
            case DialogueNodeKind.SetVariable when string.IsNullOrWhiteSpace(n.Set):
                issues.Add(Warning(DialogueIssueKind.Incomplete, n.Id, "Set", "The node sets nothing."));
                break;
            case DialogueNodeKind.Jump when string.IsNullOrEmpty(n.Next):
                issues.Add(Warning(DialogueIssueKind.Incomplete, n.Id, "Next", "The jump has no target; it ends the conversation."));
                break;
            case DialogueNodeKind.Branch when n.Cases is not { Length: > 0 }:
                issues.Add(Warning(DialogueIssueKind.Incomplete, n.Id, "Cases", "The branch has no cases; it always goes to Next."));
                break;
        }
    }

    /// <summary>The nodes reachable from the start and the entry nodes.</summary>
    internal static bool[] Reachable(DialogueAsset asset, DialogueGraph graph)
    {
        var nodes = asset.Nodes ?? [];
        var reached = new bool[nodes.Length];
        var queue = new Queue<int>();
        void Visit(int i)
        {
            if (i < 0 || reached[i]) return;
            reached[i] = true;
            queue.Enqueue(i);
        }
        Visit(graph.Start);
        for (var i = 0; i < nodes.Length; i++)
            if (nodes[i].Entry) Visit(i);
        while (queue.Count > 0)
        {
            ref readonly var n = ref graph.Nodes[queue.Dequeue()];
            // A Line/Event/Set/Jump goes to Next; a Branch falls through to it; a Choice uses it for target-less options
            // and when nothing is available. End nodes go nowhere.
            if (n.Kind != DialogueNodeKind.End) Visit(n.Next);
            foreach (var o in n.Options) Visit(o.Target);
            foreach (var c in n.Cases) Visit(c.Target);
        }
        return reached;
    }

    private static void Reachability(DialogueAsset asset, DialogueGraph graph, List<DialogueIssue> issues)
    {
        var reached = Reachable(asset, graph);
        var nodes = asset.Nodes ?? [];
        for (var i = 0; i < nodes.Length; i++)
            if (!reached[i] && !string.IsNullOrEmpty(nodes[i].Id))
                issues.Add(Warning(DialogueIssueKind.UnreachableNode, nodes[i].Id, null,
                    "Nothing leads here from the start. Mark it Entry if game code starts conversations here."));
    }

    private static void Variables(DialogueAsset asset, DialogueGraph graph, DialogueValidationOptions options, List<DialogueIssue> issues)
    {
        // Known: declared, assigned anywhere in the asset, named by the game, or set right now.
        var assigned = new HashSet<(DialogueVariableScope, string)>();
        foreach (var e in Expressions(graph))
            foreach (var w in e.Expression.Writes)
                assigned.Add((w.Scope, w.Name));
        var known = options.KnownVariables != null ? new HashSet<string>(options.KnownVariables, StringComparer.Ordinal) : [];
        bool Known(in DialogueVariableRef v)
        {
            if (graph.Declared.TryGetValue(v.Name, out var scope) && scope == v.Scope) return true;
            if (assigned.Contains((v.Scope, v.Name))) return true;
            if (known.Contains(v.ToString()) || v.Scope == DialogueVariableScope.Actor && known.Contains("*." + v.Name)) return true;
            var vars = options.Variables;
            if (vars == null) return false;
            if (v.Scope == DialogueVariableScope.Global) return vars.TryGetGlobal(v.Name, out _);
            if (v.Scope != DialogueVariableScope.Actor) return false;
            foreach (var actor in vars.Actors)
                if (vars.TryGetActor(actor, v.Name, out _)) return true;
            return false;
        }
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (node, field, e) in Expressions(graph))
            foreach (var r in e.Reads)
                if (!Known(r) && reported.Add(node + "|" + r))
                    issues.Add(Warning(DialogueIssueKind.UnknownVariable, node, field,
                        $"'{r}' is never declared, assigned here or set by the game: a typo? (It reads as none.)"));
        _ = asset;
    }

    private static void Functions(DialogueGraph graph, DialogueFunctions functions, List<DialogueIssue> issues)
    {
        foreach (var (node, field, e) in Expressions(graph))
            foreach (var f in e.Functions)
                if (!functions.Contains(f))
                    issues.Add(Error(DialogueIssueKind.UnknownFunction, node, field, $"No function '{f}' is registered."));
    }

    private static void Keys(DialogueAsset asset, DialogueValidationOptions options, List<DialogueIssue> issues)
    {
        void Check(string? node, string field, string? key)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (options.Localizer != null && !options.Localizer.Has(key))
                issues.Add(Warning(DialogueIssueKind.MissingLocalizationKey, node, field, $"The key '{key}' isn't in the {options.Localizer.Locale} strings."));
            if (options.StringTables == null) return;
            List<string>? missing = null;
            foreach (var t in options.StringTables)
                if (!t.TryGet(key, out _)) (missing ??= []).Add(t.Locale);
            if (missing != null)
                issues.Add(Warning(DialogueIssueKind.MissingLocalizationKey, node, field, $"The key '{key}' is missing in: {string.Join(", ", missing)}."));
        }
        foreach (var n in asset.Nodes ?? [])
        {
            Check(n.Id, "Key", n.Key);
            if (n.Options == null) continue;
            for (var o = 0; o < n.Options.Length; o++) Check(n.Id, $"Options[{o}].Key", n.Options[o].Key);
        }
    }

    private static IEnumerable<(string? Node, string Field, DialogueExpression Expression)> Expressions(DialogueGraph graph)
    {
        foreach (var n in graph.Nodes)
        {
            if (n.Set != null) yield return (n.Id, "Set", n.Set);
            for (var o = 0; o < n.Options.Length; o++)
            {
                if (n.Options[o].Condition is { } c) yield return (n.Id, $"Options[{o}].Condition", c);
                if (n.Options[o].Set is { } s) yield return (n.Id, $"Options[{o}].Set", s);
            }
            for (var c = 0; c < n.Cases.Length; c++)
                if (n.Cases[c].Condition is { } e) yield return (n.Id, $"Cases[{c}].Condition", e);
            for (var p = 0; p < n.Parameters.Length; p++)
                if (n.Parameters[p] is { } e) yield return (n.Id, $"Parameters[{p}]", e);
        }
    }
}
