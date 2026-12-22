using Microsoft.Extensions.Logging;

namespace Yeti.AI;

/// <summary>What a behaviour tree node did last, for debugging (<see cref="BehaviourTreeInstance.GetState(int)"/>).</summary>
public enum BtNodeState
{
    /// <summary>Not run since the tree (re)started.</summary>
    Inactive,

    /// <summary>Running now.</summary>
    Running,

    /// <summary>Last finished with success.</summary>
    Success,

    /// <summary>Last finished with failure.</summary>
    Failure,

    /// <summary>Last stopped by an abort.</summary>
    Aborted,
}

/// <summary>
/// One agent running one <see cref="BehaviourTree"/>: the per-agent state (running nodes, timers, counters, the game's
/// action and condition instances) over a compiled tree shared by every agent. <see cref="AIAgents"/> makes one per
/// <see cref="BehaviourTreeRunner"/>; tests and tools can make their own and drive <see cref="Tick"/> with any clock.
/// </summary>
/// <remarks>
/// <para><b>A tick</b> first checks lower-priority aborts along the running path, then ticks from the root, re-entering
/// the running path (composites remember their current child). When the root finishes the tree restarts on the next
/// tick, unless <see cref="Loop"/> is off.</para>
/// <para><b>Aborts</b> stop the running subtree deepest node first: each running action gets
/// <see cref="IBehaviourAction.OnExit"/> with <see cref="ExitReason.Aborted"/> before its parents stop.</para>
/// <para>Ticking doesn't allocate (apart from what game actions do and <see cref="BtNodeKind.Log"/> nodes); building
/// one allocates its state arrays and behaviour instances.</para>
/// </remarks>
public sealed class BehaviourTreeInstance
{
    private static readonly Action<ILogger, string, string, Exception?> LogNode =
        LoggerMessage.Define<string, string>(LogLevel.Information, new EventId(1, "BehaviourTreeLog"), "BT {Node}: {Message}");
    private static readonly Action<ILogger, string, string, Exception?> LogThrew =
        LoggerMessage.Define<string, string>(LogLevel.Error, new EventId(2, "BehaviourTreeThrew"), "BT node {Node} ({Name}) threw; it fails");

    private readonly CompiledTree _tree;
    private readonly BtNodeState[] _state;
    private readonly long[] _lastTick;
    private readonly int[] _cursor;
    private readonly int[] _count;
    private readonly double[] _time;
    private readonly int[] _key;
    private readonly int[] _seenVersion;
    private readonly bool[] _cached;
    private readonly object?[] _behaviours;
    private readonly int[] _order;     // per child slot: RandomSelector's order
    private readonly sbyte[] _result;  // per child slot: Parallel's finished children (1 success, 2 failure)
    private double _lastTime;
    private bool _started;

    /// <summary>
    /// Builds an instance of <paramref name="tree"/> on <paramref name="context"/>'s blackboard: the tree's keys are added
    /// (an existing key of another type is retyped) and unset keys take their defaults; actions and conditions are created
    /// through <paramref name="registry"/> and get their parameters.
    /// </summary>
    /// <param name="tree">The tree.</param>
    /// <param name="context">The agent's context.</param>
    /// <param name="registry">Where action and condition names resolve; null for the built-ins only.</param>
    public BehaviourTreeInstance(BehaviourTree tree, AIContext context, BehaviourRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(context);
        Tree = tree;
        Context = context;
        Registry = registry ?? new BehaviourRegistry();
        _tree = BehaviourTreeCompiler.Compile(tree, Registry);
        var n = _tree.Nodes.Length;
        _state = new BtNodeState[n];
        _lastTick = new long[n];
        _cursor = new int[n];
        _count = new int[n];
        _time = new double[n];
        _key = new int[n];
        _seenVersion = new int[n];
        _cached = new bool[n];
        _behaviours = new object?[n];
        _order = new int[_tree.Children.Length];
        _result = new sbyte[_tree.Children.Length];
        Array.Fill(_time, double.NegativeInfinity);
        Array.Fill(_seenVersion, -1);
        Array.Fill(_lastTick, -1);
        if (!_tree.IsValid) return;
        AddKeys(context.Blackboard, _tree.Keys);
        for (var i = 0; i < n; i++)
        {
            ref readonly var node = ref _tree.Nodes[i];
            _key[i] = node.Key != null ? context.Blackboard.Find(node.Key) : -1;
            if (node.Kind is not (BtNodeKind.Action or BtNodeKind.Condition)) continue;
            var behaviour = Registry.Create(node.Kind == BtNodeKind.Action ? BehaviourKind.Action : BehaviourKind.Condition, node.Name)!;
            ParamBinder.For(behaviour.GetType()).Apply(behaviour, node.Params, context.Blackboard);
            _behaviours[i] = behaviour;
        }
    }

    /// <summary>Adds a tree's keys to <paramref name="blackboard"/>: retypes mismatches, and sets defaults on unset keys.</summary>
    internal static void AddKeys(Blackboard blackboard, BlackboardKeyDef[] keys)
    {
        foreach (var def in keys)
        {
            var i = blackboard.Find(def.Name);
            if (i >= 0 && blackboard.TypeOf(i) != def.Type) blackboard.Retype(i, def.Type);
            i = blackboard.Add(def.Name!, def.Type, def.Shared);
            if (!blackboard.IsSet(i) && !string.IsNullOrEmpty(def.Default)) blackboard.TrySetText(i, def.Default);
        }
    }

    /// <summary>The tree this instance runs.</summary>
    public BehaviourTree Tree { get; }

    /// <summary>The agent's context (its blackboard, clock and random generator).</summary>
    public AIContext Context { get; }

    /// <summary>Where action and condition names resolved.</summary>
    public BehaviourRegistry Registry { get; }

    /// <summary>Whether the tree passed <see cref="BehaviourTree.Validate"/>; an invalid tree never runs.</summary>
    public bool IsValid => _tree.IsValid;

    /// <summary>What's wrong with the tree (empty when valid).</summary>
    public IReadOnlyList<string> Errors => _tree.Errors;

    /// <summary>The root's status after the last tick (<see cref="BtStatus.Failure"/> for an invalid tree).</summary>
    public BtStatus Status { get; private set; } = BtStatus.Running;

    /// <summary>Whether the tree restarts on the tick after its root finishes. True by default.</summary>
    public bool Loop { get; set; } = true;

    /// <summary>How many times <see cref="Tick"/> ran the tree.</summary>
    public long TickCount { get; private set; }

    /// <summary>The number of nodes the root reaches (the ones that run).</summary>
    public int NodeCount => _tree.Nodes.Length;

    /// <summary>A node's id.</summary>
    public string NodeId(int node) => _tree.Nodes[node].Id;

    /// <summary>The index of the running node with <paramref name="id"/>, or -1 (also for nodes the root doesn't reach).</summary>
    public int IndexOf(string? id) => id != null && _tree.ById.TryGetValue(id, out var i) ? i : -1;

    /// <summary>What a node did last.</summary>
    public BtNodeState GetState(int node) => _state[node];

    /// <summary>What the node with <paramref name="id"/> did last (<see cref="BtNodeState.Inactive"/> for unknown ids).</summary>
    public BtNodeState GetState(string? id) => IndexOf(id) is var i && i >= 0 ? _state[i] : BtNodeState.Inactive;

    /// <summary>The <see cref="TickCount"/> of the tick that last ran a node (-1: never).</summary>
    public long LastTicked(int node) => _lastTick[node];

    /// <summary>The game behaviour (action or condition) instance of a node, or null.</summary>
    public object? GetBehaviour(int node) => _behaviours[node];

    /// <summary>
    /// Runs one tick at AI time <paramref name="now"/> (seconds; must not go backwards). <see cref="AIContext.Delta"/>
    /// becomes the time since the previous tick (0 on the first).
    /// </summary>
    public BtStatus Tick(double now)
    {
        if (!_tree.IsValid) return Status = BtStatus.Failure;
        Context.Delta = TickCount == 0 ? 0f : (float)(now - _lastTime);
        Context.Time = now;
        _lastTime = now;
        if (_started && Status != BtStatus.Running && !Loop) return Status;
        TickCount++;
        CheckLowerPriority(0);
        Status = TickNode(0);
        _started = true;
        return Status;
    }

    /// <summary>
    /// Stops the tree: aborts the running path deepest first (actions get <see cref="ExitReason.Aborted"/>). The next
    /// <see cref="Tick"/> starts from the root.
    /// </summary>
    public void Abort()
    {
        if (!_tree.IsValid || _state.Length == 0) return;
        Abort(0);
        Status = BtStatus.Running;
        _started = false;
    }

    /// <summary>Aborts and forgets every node's state, timers and cooldowns, as if new.</summary>
    public void Reset()
    {
        Abort();
        Array.Clear(_state);
        Array.Fill(_time, double.NegativeInfinity);
        Array.Fill(_seenVersion, -1);
        Array.Fill(_lastTick, -1);
    }

    // ---------------------------------------------------------------- ticking

    private int Child(int n, int i) => _tree.Children[_tree.Nodes[n].First + i];

    private BtStatus TickNode(int n)
    {
        var entering = _state[n] != BtNodeState.Running;
        if (entering) Enter(n);
        var result = Run(n, entering);
        _lastTick[n] = TickCount;
        if (result == BtStatus.Running)
        {
            _state[n] = BtNodeState.Running;
            return result;
        }
        _state[n] = result == BtStatus.Success ? BtNodeState.Success : BtNodeState.Failure;
        if (_tree.Nodes[n].Kind == BtNodeKind.Action)
            Exit(n, result == BtStatus.Success ? ExitReason.Success : ExitReason.Failure);
        return result;
    }

    private void Enter(int n)
    {
        ref readonly var node = ref _tree.Nodes[n];
        switch (node.Kind)
        {
            case BtNodeKind.Sequence:
            case BtNodeKind.Selector:
                _cursor[n] = 0;
                break;
            case BtNodeKind.RandomSelector:
                _cursor[n] = 0;
                Shuffle(n);
                break;
            case BtNodeKind.Parallel:
                Array.Clear(_result, node.First, node.Count);
                break;
            case BtNodeKind.Repeat:
                _count[n] = 0;
                break;
            case BtNodeKind.TimeLimit:
                _time[n] = Context.Time;
                break;
            case BtNodeKind.Wait:
                var seconds = node.Seconds + (node.Deviation > 0 ? node.Deviation * (2f * Context.Random.NextFloat() - 1f) : 0f);
                _time[n] = Context.Time + Math.Max(0f, seconds);
                break;
            case BtNodeKind.Action:
                try { ((IBehaviourAction)_behaviours[n]!).OnEnter(Context); }
                catch (Exception e) { LogThrew(Context.Log, node.Id, node.Name ?? "", e); }
                break;
        }
    }

    private void Exit(int n, ExitReason reason)
    {
        ref readonly var node = ref _tree.Nodes[n];
        try { ((IBehaviourAction)_behaviours[n]!).OnExit(Context, reason); }
        catch (Exception e) { LogThrew(Context.Log, node.Id, node.Name ?? "", e); }
    }

    // Stops a running subtree, children first, so actions exit from the leaf up. An aborted cooldown still starts its wait.
    private void Abort(int n)
    {
        if (_state[n] != BtNodeState.Running) return;
        ref readonly var node = ref _tree.Nodes[n];
        for (var i = 0; i < node.Count; i++) Abort(_tree.Children[node.First + i]);
        _state[n] = BtNodeState.Aborted;
        if (node.Kind == BtNodeKind.Action) Exit(n, ExitReason.Aborted);
        else if (node.Kind == BtNodeKind.Cooldown) _time[n] = Context.Time + node.Seconds;
    }

    // One tick of a node by kind. A composite's cursor is the child that was running, so the tick resumes there.
    private BtStatus Run(int n, bool entering)
    {
        ref readonly var node = ref _tree.Nodes[n];
        switch (node.Kind)
        {
            case BtNodeKind.Sequence:
                for (var i = _cursor[n]; i < node.Count; i++)
                {
                    var r = TickNode(Child(n, i));
                    if (r == BtStatus.Running) { _cursor[n] = i; return r; }
                    if (r == BtStatus.Failure) return r;
                }
                return BtStatus.Success;

            case BtNodeKind.Selector:
                for (var i = _cursor[n]; i < node.Count; i++)
                {
                    var r = TickNode(Child(n, i));
                    if (r == BtStatus.Running) { _cursor[n] = i; return r; }
                    if (r == BtStatus.Success) return r;
                }
                return BtStatus.Failure;

            case BtNodeKind.RandomSelector:
                for (var i = _cursor[n]; i < node.Count; i++)
                {
                    var r = TickNode(Child(n, _order[node.First + i]));
                    if (r == BtStatus.Running) { _cursor[n] = i; return r; }
                    if (r == BtStatus.Success) return r;
                }
                return BtStatus.Failure;

            case BtNodeKind.Parallel:
                return RunParallel(node);

            case BtNodeKind.Inverter:
            {
                var r = TickNode(Child(n, 0));
                return r == BtStatus.Running ? r : r == BtStatus.Success ? BtStatus.Failure : BtStatus.Success;
            }

            case BtNodeKind.Succeeder:
                return TickNode(Child(n, 0)) == BtStatus.Running ? BtStatus.Running : BtStatus.Success;

            case BtNodeKind.Repeat:
            {
                var r = TickNode(Child(n, 0));
                if (r == BtStatus.Failure) return r;
                if (r == BtStatus.Success && node.Repeat > 0 && ++_count[n] >= node.Repeat) return r;
                return BtStatus.Running; // a success restarts the child on the next tick
            }

            case BtNodeKind.Cooldown:
            {
                if (entering && Context.Time < _time[n]) return BtStatus.Failure;
                var r = TickNode(Child(n, 0));
                if (r != BtStatus.Running) _time[n] = Context.Time + node.Seconds;
                return r;
            }

            case BtNodeKind.TimeLimit:
                if (!entering && Context.Time - _time[n] >= node.Seconds)
                {
                    Abort(Child(n, 0));
                    return BtStatus.Failure;
                }
                return TickNode(Child(n, 0));

            case BtNodeKind.BlackboardCondition:
            case BtNodeKind.Condition:
            {
                // Without a self-abort the condition only guards the way in; once the child runs it isn't tested again.
                var ok = entering ? Evaluate(n, fresh: true) : !node.AbortsSelf || Evaluate(n, fresh: false);
                if (node.Count == 0) return ok ? BtStatus.Success : BtStatus.Failure;
                if (!ok)
                {
                    if (!entering) Abort(Child(n, 0));
                    return BtStatus.Failure;
                }
                return TickNode(Child(n, 0));
            }

            case BtNodeKind.Wait:
                return Context.Time >= _time[n] ? BtStatus.Success : BtStatus.Running;

            case BtNodeKind.SetBlackboard:
                Set(n, node);
                return BtStatus.Success;

            case BtNodeKind.Log:
                LogNode(Context.Log, node.Id, node.Message ?? "", null);
                return BtStatus.Success;

            case BtNodeKind.Action:
                try { return ((IBehaviourAction)_behaviours[n]!).OnTick(Context); }
                catch (Exception e)
                {
                    LogThrew(Context.Log, node.Id, node.Name ?? "", e);
                    return BtStatus.Failure;
                }

            default:
                return BtStatus.Failure;
        }
    }

    // Ticks every child that hasn't finished: _result per child slot is 0 (running), 1 (succeeded) or 2 (failed). Under
    // FirstChild the others are background work: their result stays 0, so a finished one starts again next tick.
    private BtStatus RunParallel(in CompiledNode node)
    {
        int succeeded = 0, failed = 0;
        for (var i = 0; i < node.Count; i++)
        {
            var slot = node.First + i;
            if (_result[slot] == 0)
            {
                var r = TickNode(_tree.Children[slot]);
                if (r != BtStatus.Running)
                    _result[slot] = node.Policy == BtParallelPolicy.FirstChild && i > 0 ? (sbyte)0 : r == BtStatus.Success ? (sbyte)1 : (sbyte)2;
            }
            if (_result[slot] == 1) succeeded++;
            else if (_result[slot] == 2) failed++;
        }
        BtStatus result;
        switch (node.Policy)
        {
            case BtParallelPolicy.OneSucceeds:
                if (succeeded > 0) result = BtStatus.Success;
                else if (failed == node.Count) result = BtStatus.Failure;
                else return BtStatus.Running;
                break;
            case BtParallelPolicy.FirstChild:
                if (_result[node.First] == 0) return BtStatus.Running;
                result = _result[node.First] == 1 ? BtStatus.Success : BtStatus.Failure;
                break;
            default:
                if (failed > 0) result = BtStatus.Failure;
                else if (succeeded == node.Count) result = BtStatus.Success;
                else return BtStatus.Running;
                break;
        }
        for (var i = 0; i < node.Count; i++) Abort(_tree.Children[node.First + i]);
        return result;
    }

    // Lower-priority aborts: along the running path, an earlier sibling under a selector whose condition now holds
    // aborts the running child; the selector then resumes from that sibling in this tick.
    private void CheckLowerPriority(int n)
    {
        if (_state[n] != BtNodeState.Running) return;
        ref readonly var node = ref _tree.Nodes[n];
        if (node.Kind == BtNodeKind.Selector)
        {
            var current = _cursor[n];
            for (var i = 0; i < current; i++)
            {
                var c = Child(n, i);
                ref readonly var candidate = ref _tree.Nodes[c];
                if (!BtNode.IsCondition(candidate.Kind) || !candidate.AbortsLower || !Evaluate(c, fresh: false)) continue;
                Abort(Child(n, current));
                _cursor[n] = i;
                return;
            }
        }
        for (var i = 0; i < node.Count; i++) CheckLowerPriority(_tree.Children[node.First + i]);
    }

    private bool Evaluate(int n, bool fresh)
    {
        ref readonly var node = ref _tree.Nodes[n];
        if (node.Kind == BtNodeKind.Condition)
        {
            try { return ((ICondition)_behaviours[n]!).Evaluate(Context); }
            catch (Exception e)
            {
                LogThrew(Context.Log, node.Id, node.Name ?? "", e);
                return false;
            }
        }
        // A blackboard condition re-checks only when its key changed since it last looked (observer aborts).
        var bb = Context.Blackboard;
        var version = bb.VersionOf(_key[n]);
        if (!fresh && version == _seenVersion[n]) return _cached[n];
        _seenVersion[n] = version;
        return _cached[n] = Compare(bb, _key[n], node);
    }

    private static bool Compare(Blackboard bb, int key, in CompiledNode node)
    {
        var set = bb.IsSet(key);
        switch (node.Op)
        {
            case BtCompare.IsSet: return IsSet(bb, key, node.KeyType, set);
            case BtCompare.IsNotSet: return !IsSet(bb, key, node.KeyType, set);
            case BtCompare.Equal: return Equal(bb, key, node, set);
            case BtCompare.NotEqual: return !Equal(bb, key, node, set);
        }
        if (!set) return false;
        var value = bb.GetNumber(key);
        var other = node.Value.Float;
        return node.Op switch
        {
            BtCompare.Less => value < other,
            BtCompare.LessOrEqual => value <= other,
            BtCompare.Greater => value > other,
            _ => value >= other,
        };
    }

    private static bool IsSet(Blackboard bb, int key, BlackboardType type, bool set) => set && type switch
    {
        BlackboardType.Bool => bb.GetBool(key),
        BlackboardType.Entity => bb.GetEntity(key).IsAlive,
        _ => true,
    };

    private static bool Equal(Blackboard bb, int key, in CompiledNode node, bool set)
    {
        if (!node.Value.HasValue) return !set;
        if (!set) return false;
        return node.KeyType switch
        {
            BlackboardType.Bool => bb.GetBool(key) == (node.Value.Int != 0),
            BlackboardType.Int => bb.GetInt(key) == node.Value.Int,
            BlackboardType.Float => bb.GetFloat(key).Equals(node.Value.Float),
            BlackboardType.Vector3 => bb.GetVector3(key) == node.Value.Vector,
            BlackboardType.String => string.Equals(bb.GetString(key), node.Value.String, StringComparison.Ordinal),
            _ => false,
        };
    }

    private void Set(int n, in CompiledNode node)
    {
        var bb = Context.Blackboard;
        var key = _key[n];
        if (!node.Value.HasValue)
        {
            bb.Clear(key);
            return;
        }
        switch (node.KeyType)
        {
            case BlackboardType.Bool: bb.SetBool(key, node.Value.Int != 0); break;
            case BlackboardType.Int: bb.SetInt(key, node.Value.Int); break;
            case BlackboardType.Float: bb.SetFloat(key, node.Value.Float); break;
            case BlackboardType.Vector3: bb.SetVector3(key, node.Value.Vector); break;
            case BlackboardType.String: bb.SetString(key, node.Value.String); break;
        }
    }

    // A weighted order without replacement, drawn from the agent's generator.
    private void Shuffle(int n)
    {
        ref readonly var node = ref _tree.Nodes[n];
        var first = node.First;
        for (var i = 0; i < node.Count; i++) _order[first + i] = i;
        for (var k = 0; k < node.Count; k++)
        {
            var total = 0f;
            for (var i = k; i < node.Count; i++) total += Weight(node, _order[first + i]);
            var pick = Context.Random.NextFloat() * total;
            var chosen = node.Count - 1;
            for (var i = k; i < node.Count; i++)
            {
                pick -= Weight(node, _order[first + i]);
                if (pick < 0) { chosen = i; break; }
            }
            (_order[first + k], _order[first + chosen]) = (_order[first + chosen], _order[first + k]);
        }
    }

    private static float Weight(in CompiledNode node, int child) =>
        node.Weights is { } w && child < w.Length && w[child] > 0 && float.IsFinite(w[child]) ? w[child] : 1f;
}
