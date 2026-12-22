namespace Yeti.Dialogue;

/// <summary>A problem found while compiling an asset's expressions or defaults.</summary>
internal readonly record struct GraphError(string? NodeId, string Field, string Source, DialogueSyntaxError Error);

/// <summary>
/// A <see cref="DialogueAsset"/> compiled for running: targets resolved to indices, every expression parsed once, the
/// declared variables and their defaults. Immutable; shared by every session on the same asset instance.
/// </summary>
internal sealed class DialogueGraph
{
    /// <summary>No target: the conversation ends there.</summary>
    public const int None = -1;

    /// <summary>A target id that names no node.</summary>
    public const int Dangling = -2;

    /// <summary>A choice's option with its expressions compiled and its target as an index.</summary>
    public struct Option
    {
        public DialogueExpression? Condition;
        public bool ConditionBroken;
        public DialogueExpression? Set;
        public int Target;
        public string? TargetName;
    }

    /// <summary>A branch's case with its condition compiled and its target as an index.</summary>
    public struct Case
    {
        public DialogueExpression? Condition;
        public bool ConditionBroken;
        public int Target;
        public string? TargetName;
    }

    /// <summary>A node with its links as indices and its expressions compiled.</summary>
    public struct Node
    {
        public DialogueNodeKind Kind;
        public string Id;
        public int Next;
        public string? NextName;
        public Option[] Options;
        public Case[] Cases;
        public DialogueExpression? Set;
        public DialogueExpression?[] Parameters;
    }

    public readonly DialogueAsset Asset;
    public readonly Node[] Nodes;
    public readonly Dictionary<string, int> Index = new(StringComparer.Ordinal);
    public readonly int Start;
    public readonly Dictionary<string, DialogueVariableScope> Declared = new(StringComparer.Ordinal);
    public readonly Dictionary<string, DialogueValue> LocalDefaults = new(StringComparer.Ordinal);
    public readonly Dictionary<string, DialogueValue> GlobalDefaults = new(StringComparer.Ordinal);
    public readonly Dictionary<string, DialogueValue> ActorDefaults = new(StringComparer.Ordinal);
    public readonly List<GraphError> Errors = [];
    public readonly int MaxStack;

    public DialogueGraph(DialogueAsset asset)
    {
        Asset = asset;
        var source = asset.Nodes ?? [];
        Nodes = new Node[source.Length];
        for (var i = 0; i < source.Length; i++)
            if (source[i].Id is { Length: > 0 } id) Index.TryAdd(id, i);

        // Declarations first: they decide what unprefixed names mean.
        foreach (var v in asset.Variables ?? [])
            if (DialogueFunctions.IsIdentifier(v.Name)) Declared.TryAdd(v.Name!, v.Scope);
        var maxStack = 1;
        foreach (var v in asset.Variables ?? [])
        {
            if (!DialogueFunctions.IsIdentifier(v.Name) || string.IsNullOrWhiteSpace(v.Default)) continue;
            if (!TryCompile(null, "Default of " + v.Name, v.Default, DialogueExpressionKind.Value, ref maxStack, out var e)) continue;
            if (!ConstantValue(e!, out var value, out var problem))
            {
                Errors.Add(new GraphError(null, "Default of " + v.Name, v.Default, new DialogueSyntaxError(problem!, 0, v.Default.Length)));
                continue;
            }
            (v.Scope switch
            {
                DialogueVariableScope.Global => GlobalDefaults,
                DialogueVariableScope.Actor => ActorDefaults,
                _ => LocalDefaults,
            }).TryAdd(v.Name!, value);
        }

        for (var i = 0; i < source.Length; i++)
        {
            ref readonly var s = ref source[i];
            var id = s.Id ?? "";
            ref var n = ref Nodes[i];
            n.Kind = s.Kind;
            n.Id = id;
            n.Next = Resolve(s.Next);
            n.NextName = s.Next;
            n.Options = [];
            n.Cases = [];
            n.Parameters = [];
            switch (s.Kind)
            {
                case DialogueNodeKind.Choice when s.Options is { Length: > 0 } options:
                    n.Options = new Option[options.Length];
                    for (var o = 0; o < options.Length; o++)
                    {
                        ref readonly var so = ref options[o];
                        ref var co = ref n.Options[o];
                        co.Target = Resolve(so.Target);
                        co.TargetName = so.Target;
                        if (!string.IsNullOrWhiteSpace(so.Condition))
                            co.ConditionBroken = !TryCompile(id, $"Options[{o}].Condition", so.Condition, DialogueExpressionKind.Value, ref maxStack, out co.Condition);
                        if (!string.IsNullOrWhiteSpace(so.Set))
                            TryCompile(id, $"Options[{o}].Set", so.Set, DialogueExpressionKind.Assignments, ref maxStack, out co.Set);
                    }
                    break;
                case DialogueNodeKind.Branch when s.Cases is { Length: > 0 } cases:
                    n.Cases = new Case[cases.Length];
                    for (var c = 0; c < cases.Length; c++)
                    {
                        ref readonly var sc = ref cases[c];
                        ref var cc = ref n.Cases[c];
                        cc.Target = Resolve(sc.Target);
                        cc.TargetName = sc.Target;
                        if (!string.IsNullOrWhiteSpace(sc.Condition))
                            cc.ConditionBroken = !TryCompile(id, $"Cases[{c}].Condition", sc.Condition, DialogueExpressionKind.Value, ref maxStack, out cc.Condition);
                    }
                    break;
                case DialogueNodeKind.Event when s.Parameters is { Length: > 0 } parameters:
                    n.Parameters = new DialogueExpression?[parameters.Length];
                    for (var p = 0; p < parameters.Length; p++)
                        if (!string.IsNullOrWhiteSpace(parameters[p]))
                            TryCompile(id, $"Parameters[{p}]", parameters[p], DialogueExpressionKind.Value, ref maxStack, out n.Parameters[p]);
                    break;
                case DialogueNodeKind.SetVariable when !string.IsNullOrWhiteSpace(s.Set):
                    TryCompile(id, "Set", s.Set, DialogueExpressionKind.Assignments, ref maxStack, out n.Set);
                    break;
            }
        }
        Start = asset.Start != null ? Resolve(asset.Start) : Nodes.Length > 0 ? 0 : None;
        MaxStack = maxStack;
    }

    /// <summary>The index of the node with <paramref name="id"/>: <see cref="None"/> for null or empty, <see cref="Dangling"/> if no node has it.</summary>
    public int Resolve(string? id) =>
        string.IsNullOrEmpty(id) ? None : Index.TryGetValue(id, out var i) ? i : Dangling;

    /// <summary>Resolves names the way this asset's expressions do: unprefixed names by their declaration, else conversation-local.</summary>
    public string? Resolver(string? prefix, string name, out DialogueVariableRef variable)
    {
        if (prefix == null && Declared.TryGetValue(name, out var scope))
        {
            variable = new DialogueVariableRef(scope, null, name);
            return scope == DialogueVariableScope.Actor
                ? $"'{name}' is an actor variable: say whose, speaker.{name} or <role>.{name}."
                : null;
        }
        return DialogueExpression.DefaultResolver(prefix, name, out variable);
    }

    private bool TryCompile(string? nodeId, string field, string text, DialogueExpressionKind kind, ref int maxStack, out DialogueExpression? expression)
    {
        if (DialogueExpression.TryParse(text, kind, Resolver, out expression, out var error))
        {
            maxStack = Math.Max(maxStack, expression.MaxStack);
            return true;
        }
        Errors.Add(new GraphError(nodeId, field, text, error));
        return false;
    }

    /// <summary>The value of a variable default: a constant expression (literals and operators, no variables or calls).</summary>
    private static bool ConstantValue(DialogueExpression e, out DialogueValue value, out string? problem)
    {
        if (e.Vars.Length > 0 || e.FunctionNames.Length > 0)
        {
            value = default;
            problem = "A default must be a literal (true, 3, 1.5, \"text\"), without variables or calls.";
            return false;
        }
        return Evaluator.Run(e, NoScope.Instance, new DialogueValue[e.MaxStack], out value, out problem);
    }

    /// <summary>A scope for compile-time constants: it has no variables or functions.</summary>
    private sealed class NoScope : IDialogueScope
    {
        public static readonly NoScope Instance = new();
        public DialogueFunctions? Functions => null;
        public DialogueSession? Session => null;

        public bool Read(in DialogueVariableRef v, out DialogueValue value, out string? error)
        {
            value = default;
            error = "No variables here.";
            return false;
        }

        public bool Write(in DialogueVariableRef v, DialogueValue value, out string? error)
        {
            error = "No variables here.";
            return false;
        }
    }
}
