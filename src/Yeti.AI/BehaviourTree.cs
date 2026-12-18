using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.AI;

/// <summary>What a behaviour tree node does.</summary>
public enum BtNodeKind
{
    // ---- composites (one or more children)

    /// <summary>Runs its children in order until one fails (then fails) or all succeed (then succeeds).</summary>
    Sequence,

    /// <summary>Runs its children in order until one succeeds (then succeeds) or all fail (then fails). Lower-priority aborts apply under it.</summary>
    Selector,

    /// <summary>Ticks all its children every tick; <see cref="BtNode.Policy"/> decides when it finishes. Children still running are aborted then.</summary>
    Parallel,

    /// <summary>A selector that tries its children in a random order, weighted by <see cref="BtNode.Weights"/>, drawn on entry from the agent's seeded generator.</summary>
    RandomSelector,

    // ---- decorators (exactly one child)

    /// <summary>Swaps its child's success and failure.</summary>
    Inverter,

    /// <summary>Succeeds when its child finishes, whatever the result.</summary>
    Succeeder,

    /// <summary>Restarts its child after each success, <see cref="BtNode.Count"/> times (0: forever); fails when the child fails. One run per tick.</summary>
    Repeat,

    /// <summary>Fails without running its child for <see cref="BtNode.Seconds"/> after the child last finished or was aborted.</summary>
    Cooldown,

    /// <summary>Aborts its child and fails once the child has run for <see cref="BtNode.Seconds"/>.</summary>
    TimeLimit,

    // ---- conditions: a leaf without a child, a guard (decorator) with one

    /// <summary>Compares blackboard key <see cref="BtNode.Key"/> with <see cref="BtNode.Value"/> by <see cref="BtNode.Op"/>; may abort (<see cref="BtNode.Abort"/>).</summary>
    BlackboardCondition,

    /// <summary>Evaluates the game's <see cref="ICondition"/> named <see cref="BtNode.Name"/>; may abort (<see cref="BtNode.Abort"/>).</summary>
    Condition,

    // ---- leaves (no children)

    /// <summary>Runs for <see cref="BtNode.Seconds"/> ± a random <see cref="BtNode.RandomDeviation"/>, then succeeds.</summary>
    Wait,

    /// <summary>Sets key <see cref="BtNode.Key"/> to <see cref="BtNode.Value"/> (empty unsets it) and succeeds.</summary>
    SetBlackboard,

    /// <summary>Logs <see cref="BtNode.Value"/> at information level and succeeds (formats a message: for debugging, not shipping hot paths).</summary>
    Log,

    /// <summary>Runs the game's <see cref="IBehaviourAction"/> named <see cref="BtNode.Name"/> with <see cref="BtNode.Params"/>.</summary>
    Action,
}

/// <summary>How a <see cref="BtNodeKind.Parallel"/> node finishes.</summary>
public enum BtParallelPolicy
{
    /// <summary>Succeeds when every child has succeeded; fails as soon as one fails. The default.</summary>
    AllSucceed,

    /// <summary>Succeeds as soon as one child succeeds; fails when every child has failed.</summary>
    OneSucceeds,

    /// <summary>Finishes with its first child's result; the other children run in the background (restarting when they finish) until then.</summary>
    FirstChild,
}

/// <summary>When a condition re-checks while the tree runs elsewhere (Unreal's observer aborts).</summary>
public enum BtAbort
{
    /// <summary>Checked only when the node starts. The default.</summary>
    None,

    /// <summary>While its child runs, re-checked every tick (a blackboard condition: when its key changes); turning false aborts the child and the guard fails.</summary>
    Self,

    /// <summary>
    /// While a later sibling under the same <see cref="BtNodeKind.Selector"/> runs, re-checked every tick (a blackboard
    /// condition: when its key changes); turning true aborts that sibling and the selector restarts at this node.
    /// </summary>
    LowerPriority,

    /// <summary><see cref="Self"/> and <see cref="LowerPriority"/>.</summary>
    Both,
}

/// <summary>How a <see cref="BtNodeKind.BlackboardCondition"/> compares its key.</summary>
public enum BtCompare
{
    /// <summary>The key is set (a bool: set and true; an entity: set and alive). The default.</summary>
    IsSet,

    /// <summary>The negation of <see cref="IsSet"/>.</summary>
    IsNotSet,

    /// <summary>Set and equal to the value.</summary>
    Equal,

    /// <summary>Not <see cref="Equal"/>.</summary>
    NotEqual,

    /// <summary>A number below the value.</summary>
    Less,

    /// <summary>A number at most the value.</summary>
    LessOrEqual,

    /// <summary>A number above the value.</summary>
    Greater,

    /// <summary>A number at least the value.</summary>
    GreaterOrEqual,
}

/// <summary>One parameter of an action or condition node: a field name and its value as text (invariant culture).</summary>
public struct BtParam
{
    /// <summary>The behaviour's public field.</summary>
    public string? Name;

    /// <summary>The value: <c>true</c>, <c>3.5</c>, <c>"1, 0, 2"</c> for a vector, an enum name, or a blackboard key's name.</summary>
    public string? Value;

    /// <summary>A parameter.</summary>
    public BtParam(string? name, string? value)
    {
        Name = name;
        Value = value;
    }
}

/// <summary>A blackboard key a tree declares (its editor's key list).</summary>
public struct BlackboardKeyDef
{
    /// <summary>The key's name, unique in the tree.</summary>
    public string? Name;

    /// <summary>The key's type.</summary>
    public BlackboardType Type;

    /// <summary>Whether the key lives on the agent's group board (<see cref="BehaviourTreeRunner.Group"/>).</summary>
    [OmitDefault] public bool Shared;

    /// <summary>The value the key starts with, as text (see <see cref="Blackboard.TrySetText"/>); empty starts it unset.</summary>
    [OmitDefault] public string? Default;

    /// <summary>A key.</summary>
    public BlackboardKeyDef(string? name, BlackboardType type, string? @default = null, bool shared = false)
    {
        Name = name;
        Type = type;
        Default = @default;
        Shared = shared;
    }
}

/// <summary>
/// One node of a <see cref="BehaviourTree"/>: its id, its <see cref="Kind"/>, its children by id, and the settings its
/// kind reads (the others are left out of the file).
/// </summary>
public struct BtNode
{
    /// <summary>The node's id, unique in the tree; children and the root refer to it.</summary>
    public string? Id;

    /// <summary>What the node does.</summary>
    public BtNodeKind Kind;

    /// <summary>The children's ids, in priority order (composites: one or more; decorators and guards: one; leaves: none).</summary>
    [OmitDefault] public string[]? Children;

    /// <summary>An action or condition: its registered or type name (<see cref="BehaviourRegistry"/>).</summary>
    [OmitDefault] public string? Name;

    /// <summary>An action or condition: its parameters.</summary>
    [OmitDefault] public BtParam[]? Params;

    /// <summary>A blackboard condition or SetBlackboard: the key.</summary>
    [OmitDefault] public string? Key;

    /// <summary>A blackboard condition: the comparison.</summary>
    [OmitDefault] public BtCompare Op;

    /// <summary>A blackboard condition's comparand, SetBlackboard's value, or Log's message (text, invariant culture).</summary>
    [OmitDefault] public string? Value;

    /// <summary>Wait, Cooldown and TimeLimit: seconds.</summary>
    [OmitDefault] public float Seconds;

    /// <summary>Wait: up to this many seconds more or fewer, at random.</summary>
    [OmitDefault] public float RandomDeviation;

    /// <summary>Repeat: how many successful runs (0: forever).</summary>
    [OmitDefault] public int Count;

    /// <summary>Conditions: when they re-check (conditional aborts).</summary>
    [OmitDefault] public BtAbort Abort;

    /// <summary>Parallel: when it finishes.</summary>
    [OmitDefault] public BtParallelPolicy Policy;

    /// <summary>RandomSelector: each child's weight (missing or non-positive: 1).</summary>
    [OmitDefault] public float[]? Weights;

    /// <summary>A note for the editor; ignored at run time.</summary>
    [OmitDefault] public string? Comment;

    /// <summary>A node of a kind.</summary>
    public BtNode(string id, BtNodeKind kind, params string[] children)
    {
        Id = id;
        Kind = kind;
        Children = children.Length == 0 ? null : children;
    }

    /// <summary>Whether a kind is a composite (one or more children).</summary>
    public static bool IsComposite(BtNodeKind kind) => kind is BtNodeKind.Sequence or BtNodeKind.Selector or BtNodeKind.Parallel or BtNodeKind.RandomSelector;

    /// <summary>Whether a kind is a decorator (exactly one child).</summary>
    public static bool IsDecorator(BtNodeKind kind) => kind is BtNodeKind.Inverter or BtNodeKind.Succeeder or BtNodeKind.Repeat or BtNodeKind.Cooldown or BtNodeKind.TimeLimit;

    /// <summary>Whether a kind is a condition (a leaf without a child, a guard with one).</summary>
    public static bool IsCondition(BtNodeKind kind) => kind is BtNodeKind.BlackboardCondition or BtNodeKind.Condition;

    /// <summary>The most children a kind takes (<see cref="int.MaxValue"/> for composites).</summary>
    public static int MaxChildren(BtNodeKind kind) => IsComposite(kind) ? int.MaxValue : IsDecorator(kind) || IsCondition(kind) ? 1 : 0;
}

/// <summary>
/// A behaviour tree: a data asset (<c>&lt;name&gt;.bt.data.json</c>) of nodes, a root and the blackboard keys it uses,
/// run per agent by a <see cref="BehaviourTreeRunner"/>. Hot-reloaded: agents running it restart with the new version
/// (running actions are aborted first). The tree only arranges; actions and conditions are the game's classes.
/// </summary>
/// <remarks>
/// <code>
/// {
///   "type": "yeti.behaviour-tree",
///   "version": 1,
///   "data": {
///     "Root": "root",
///     "Keys": [ { "Name": "target", "Type": "Entity" }, { "Name": "home", "Type": "Vector3", "Default": "0, 0, 0" } ],
///     "Nodes": [
///       { "Id": "root", "Kind": "Selector", "Children": [ "chase", "idle" ] },
///       { "Id": "chase", "Kind": "BlackboardCondition", "Key": "target", "Abort": "Both", "Children": [ "go" ] },
///       { "Id": "go", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "target" } ] },
///       { "Id": "idle", "Kind": "Wait", "Seconds": 1 }
///     ]
///   }
/// }
/// </code>
/// <see cref="Validate"/> lists what's wrong with a tree; a tree with errors doesn't run (the runner logs them once).
/// </remarks>
[DataAsset, SceneName("yeti.behaviour-tree")]
public sealed class BehaviourTree
{
    /// <summary>The file suffix behaviour trees use.</summary>
    public const string Suffix = ".bt.data.json";

    /// <summary>The root node's id.</summary>
    public string? Root;

    /// <summary>The blackboard keys the tree uses, with their types and defaults.</summary>
    public BlackboardKeyDef[]? Keys;

    /// <summary>The nodes, in any order. Nodes no path from the root reaches are kept (the editor's loose nodes) but never run.</summary>
    public BtNode[]? Nodes;

    /// <summary>The index of the node with <paramref name="id"/>, or -1.</summary>
    public int FindNode(string? id)
    {
        if (id == null || Nodes == null) return -1;
        for (var i = 0; i < Nodes.Length; i++)
            if (string.Equals(Nodes[i].Id, id, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>The index of the key named <paramref name="name"/>, or -1.</summary>
    public int FindKey(string? name)
    {
        if (name == null || Keys == null) return -1;
        for (var i = 0; i < Keys.Length; i++)
            if (string.Equals(Keys[i].Name, name, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>
    /// What's wrong with the tree: missing or duplicate ids, a missing root, wrong child counts, a node with two parents
    /// or in a cycle, a path deeper than <see cref="BehaviourRegistry.MaxTreeDepth"/>, unknown keys, actions or conditions
    /// (resolved through <paramref name="registry"/>), and parameters that don't fit. Empty when it can run.
    /// </summary>
    public IReadOnlyList<string> Validate(BehaviourRegistry? registry = null)
    {
        var errors = new List<string>();
        BehaviourTreeCompiler.Check(this, registry ?? new BehaviourRegistry(), errors);
        return errors;
    }
}
