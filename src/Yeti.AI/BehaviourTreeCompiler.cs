using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Yeti.AI;

/// <summary>A comparand or value parsed from a node's text once, for its key's type.</summary>
internal struct BtValue
{
    public bool HasValue;
    public int Int;
    public float Float;
    public Vector3 Vector;
    public string? String;

    public static bool TryParse(BlackboardType type, string? text, out BtValue value)
    {
        value = default;
        if (string.IsNullOrEmpty(text)) return true; // no value: unset (SetBlackboard) or compare against unset
        value.HasValue = true;
        switch (type)
        {
            case BlackboardType.Bool: { var ok = Blackboard.TryParseBool(text, out var b); value.Int = b ? 1 : 0; value.Float = value.Int; return ok; }
            case BlackboardType.Int: { var ok = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n); value.Int = n; value.Float = n; return ok; }
            case BlackboardType.Float: { var ok = Blackboard.TryParseFloat(text, out var f); value.Float = f; return ok; }
            case BlackboardType.Vector3: { var ok = Blackboard.TryParseVector3(text, out var v); value.Vector = v; return ok; }
            case BlackboardType.String: value.String = text; return true;
            default: return false; // entities can't be written as text
        }
    }
}

/// <summary>One reachable node, flattened.</summary>
internal struct CompiledNode
{
    public string Id;
    public BtNodeKind Kind;
    public int Parent;
    public int First;   // into CompiledTree.Children
    public int Count;
    public float Seconds, Deviation;
    public int Repeat;
    public BtAbort Abort;
    public BtParallelPolicy Policy;
    public BtCompare Op;
    public string? Key;
    public BlackboardType KeyType;
    public BtValue Value;
    public string? Name;
    public BtParam[]? Params;
    public float[]? Weights;
    public string? Message;

    public readonly bool AbortsSelf => Abort is BtAbort.Self or BtAbort.Both;
    public readonly bool AbortsLower => Abort is BtAbort.LowerPriority or BtAbort.Both;
}

/// <summary>A checked, flattened behaviour tree, shared by every agent that runs the same tree object.</summary>
internal sealed class CompiledTree
{
    public required BehaviourTree Source;
    public required string[] Errors;
    public CompiledNode[] Nodes = [];
    public int[] Children = [];
    public BlackboardKeyDef[] Keys = [];
    public int MaxDepth;
    public readonly Dictionary<string, int> ById = new(StringComparer.Ordinal);

    public bool IsValid => Errors.Length == 0;
}

/// <summary>Checks and flattens <see cref="BehaviourTree"/>s.</summary>
internal static class BehaviourTreeCompiler
{
    private static readonly ConditionalWeakTable<BehaviourRegistry, ConditionalWeakTable<BehaviourTree, CompiledTree>> Cache = new();

    /// <summary>The compiled form of <paramref name="tree"/> for <paramref name="registry"/>, cached per tree object.</summary>
    public static CompiledTree Compile(BehaviourTree tree, BehaviourRegistry registry)
    {
        var perRegistry = Cache.GetOrCreateValue(registry);
        lock (perRegistry)
        {
            // A changed depth limit recompiles (the limit is part of what makes a tree valid).
            if (perRegistry.TryGetValue(tree, out var compiled) && compiled.MaxDepth == registry.MaxTreeDepth) return compiled;
            compiled = Build(tree, registry);
            perRegistry.AddOrUpdate(tree, compiled);
            return compiled;
        }
    }

    private static CompiledTree Build(BehaviourTree tree, BehaviourRegistry registry)
    {
        var errors = new List<string>();
        var index = new TreeIndex(tree);
        Check(tree, registry, errors, index);
        var compiled = new CompiledTree { Source = tree, Errors = errors.ToArray(), Keys = tree.Keys ?? [], MaxDepth = registry.MaxTreeDepth };
        if (errors.Count > 0) return compiled;

        // Breadth-first from the root, so a node's children are contiguous in Children.
        var nodes = tree.Nodes!;
        var order = new List<int> { index.Node(tree.Root) };
        var parents = new List<int> { -1 };
        var flat = new List<CompiledNode>();
        var children = new List<int>();
        for (var q = 0; q < order.Count; q++)
        {
            ref readonly var src = ref nodes[order[q]];
            var keyType = index.Key(src.Key) is var k and >= 0 ? tree.Keys![k].Type : BlackboardType.Bool;
            BtValue.TryParse(keyType, src.Value, out var value);
            var node = new CompiledNode
            {
                Id = src.Id!, Kind = src.Kind, Parent = parents[q], Seconds = src.Seconds, Deviation = src.RandomDeviation,
                Repeat = src.Count, Abort = src.Abort, Policy = src.Policy, Op = src.Op, Key = src.Key, KeyType = keyType,
                Value = value, Name = src.Name, Params = src.Params, Weights = src.Weights, Message = src.Value,
                First = children.Count, Count = src.Children?.Length ?? 0,
            };
            // Children get their flat index when dequeued; reserve their slots now.
            if (src.Children != null)
                foreach (var c in src.Children)
                {
                    children.Add(order.Count);
                    order.Add(index.Node(c));
                    parents.Add(q);
                }
            flat.Add(node);
            compiled.ById[node.Id] = q;
        }
        compiled.Nodes = flat.ToArray();
        compiled.Children = children.ToArray();
        return compiled;
    }

    /// <summary>Node ids and key names to their first index, so lookups don't scan (compiling stays linear).</summary>
    internal readonly struct TreeIndex
    {
        private readonly Dictionary<string, int> _nodes;
        private readonly Dictionary<string, int> _keys;

        public TreeIndex(BehaviourTree tree)
        {
            var nodes = tree.Nodes ?? [];
            var keys = tree.Keys ?? [];
            _nodes = new Dictionary<string, int>(nodes.Length, StringComparer.Ordinal);
            _keys = new Dictionary<string, int>(keys.Length, StringComparer.Ordinal);
            for (var i = 0; i < nodes.Length; i++)
                if (nodes[i].Id is { } id) _nodes.TryAdd(id, i); // the first wins, like BehaviourTree.FindNode
            for (var i = 0; i < keys.Length; i++)
                if (keys[i].Name is { } name) _keys.TryAdd(name, i);
        }

        public int Node(string? id) => id != null && _nodes.TryGetValue(id, out var i) ? i : -1;
        public int Key(string? name) => name != null && _keys.TryGetValue(name, out var i) ? i : -1;
    }

    /// <summary>Adds every problem to <paramref name="errors"/>; returns the nodes the root reaches (by asset index).</summary>
    public static HashSet<int> Check(BehaviourTree tree, BehaviourRegistry registry, List<string> errors) =>
        Check(tree, registry, errors, new TreeIndex(tree));

    private static HashSet<int> Check(BehaviourTree tree, BehaviourRegistry registry, List<string> errors, TreeIndex index)
    {
        var reachable = new HashSet<int>();
        var nodes = tree.Nodes ?? [];
        var keys = tree.Keys ?? [];

        var keyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (string.IsNullOrEmpty(key.Name)) { errors.Add("A blackboard key has no name."); continue; }
            if (!keyNames.Add(key.Name)) errors.Add($"Blackboard key '{key.Name}' is declared twice.");
            if (key.Type == BlackboardType.Entity && !string.IsNullOrEmpty(key.Default)) errors.Add($"Blackboard key '{key.Name}': entities have no default.");
            else if (!BtValue.TryParse(key.Type, key.Default, out _)) errors.Add($"Blackboard key '{key.Name}': default '{key.Default}' isn't a {key.Type}.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Length; i++)
        {
            if (string.IsNullOrEmpty(nodes[i].Id)) errors.Add($"Node {i} has no id.");
            else if (!ids.Add(nodes[i].Id!)) errors.Add($"Node id '{nodes[i].Id}' is used twice.");
        }
        if (nodes.Length == 0) { errors.Add("The tree has no nodes."); return reachable; }
        var root = index.Node(tree.Root);
        if (root < 0) { errors.Add(string.IsNullOrEmpty(tree.Root) ? "The tree has no root." : $"The root '{tree.Root}' isn't a node."); return reachable; }

        // Walk from the root: every reached node must have one parent and no cycle, and no path may be deeper than the
        // limit (ticking, aborting and abort checks recurse once per level, and a stack overflow can't be caught).
        var maxDepth = registry.MaxTreeDepth;
        var tooDeep = false;
        var stack = new Stack<(int Node, int Depth)>();
        stack.Push((root, 1));
        reachable.Add(root);
        while (stack.Count > 0)
        {
            var (n, depth) = stack.Pop();
            ref readonly var node = ref nodes[n];
            var where = $"Node '{node.Id}' ({node.Kind})";
            var count = node.Children?.Length ?? 0;
            var max = BtNode.MaxChildren(node.Kind);
            if (BtNode.IsComposite(node.Kind) && count == 0) errors.Add($"{where} needs at least one child.");
            else if (BtNode.IsDecorator(node.Kind) && count != 1) errors.Add($"{where} needs exactly one child.");
            else if (count > max) errors.Add(max == 0 ? $"{where} can't have children." : $"{where} takes at most one child.");
            CheckSettings(tree, registry, index, node, where, keyNames, errors);
            if (node.Children == null || node.Children.Length == 0) continue;
            if (depth >= maxDepth)
            {
                if (!tooDeep) errors.Add($"{where} is at depth {depth}: the tree is deeper than the limit of {maxDepth} levels (BehaviourRegistry.MaxTreeDepth, AIConfig.MaxTreeDepth).");
                tooDeep = true;
                continue; // don't walk further down this path
            }
            foreach (var childId in node.Children)
            {
                var c = index.Node(childId);
                if (c < 0) { errors.Add($"{where}: child '{childId}' isn't a node."); continue; }
                if (!reachable.Add(c)) { errors.Add($"Node '{childId}' has more than one parent, or is in a cycle."); continue; }
                stack.Push((c, depth + 1));
            }
        }
        return reachable;
    }

    private static void CheckSettings(BehaviourTree tree, BehaviourRegistry registry, TreeIndex index, in BtNode node, string where, HashSet<string> keyNames, List<string> errors)
    {
        if (!float.IsFinite(node.Seconds) || node.Seconds < 0 || !float.IsFinite(node.RandomDeviation) || node.RandomDeviation < 0)
            errors.Add($"{where}: Seconds and RandomDeviation must be finite and non-negative.");
        if (node.Count < 0) errors.Add($"{where}: Count must be non-negative.");
        switch (node.Kind)
        {
            case BtNodeKind.BlackboardCondition:
            case BtNodeKind.SetBlackboard:
            {
                var k = index.Key(node.Key);
                if (k < 0) { errors.Add($"{where}: blackboard key '{node.Key}' isn't declared."); break; }
                var type = tree.Keys![k].Type;
                if (node.Kind == BtNodeKind.SetBlackboard && type == BlackboardType.Entity && !string.IsNullOrEmpty(node.Value))
                    errors.Add($"{where}: an entity key can only be unset (empty Value).");
                else if (!BtValue.TryParse(type, node.Value, out var v)) errors.Add($"{where}: '{node.Value}' isn't a {type}.");
                else if (node.Kind == BtNodeKind.BlackboardCondition)
                {
                    var numeric = type is BlackboardType.Int or BlackboardType.Float;
                    if (node.Op is BtCompare.Less or BtCompare.LessOrEqual or BtCompare.Greater or BtCompare.GreaterOrEqual && (!numeric || !v.HasValue))
                        errors.Add($"{where}: {node.Op} needs a number key and a Value.");
                    if (node.Op is BtCompare.Equal or BtCompare.NotEqual && type == BlackboardType.Entity)
                        errors.Add($"{where}: entity keys can only be tested with IsSet/IsNotSet.");
                }
                break;
            }
            case BtNodeKind.Action:
            case BtNodeKind.Condition:
            {
                var kind = node.Kind == BtNodeKind.Action ? BehaviourKind.Action : BehaviourKind.Condition;
                var type = registry.Resolve(kind, node.Name);
                if (type == null) { errors.Add($"{where}: no {kind.ToString().ToLowerInvariant()} named '{node.Name}' (register it with BehaviourRegistry, or give a type name)."); break; }
                ParamBinder.For(type).Validate(node.Params, where, keyNames.Contains, errors);
                break;
            }
        }
        if (node.Kind != BtNodeKind.BlackboardCondition && node.Kind != BtNodeKind.Condition && node.Abort != BtAbort.None)
            errors.Add($"{where}: only conditions can abort.");
    }
}
