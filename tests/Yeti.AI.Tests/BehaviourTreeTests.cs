using System.Numerics;
using static Yeti.AI.Tests.Kit;

namespace Yeti.AI.Tests;

/// <summary>Composite and decorator semantics, aborts and cleanup order, timers on a fake clock, parameters.</summary>
public class BehaviourTreeTests
{
    [Fact]
    public void Sequence_runs_children_in_order_and_stops_at_a_failure()
    {
        var bt = Run(Tree("s", null, new BtNode("s", BtNodeKind.Sequence, "a", "b", "c"), Probe("a"), Probe("b", result: BtStatus.Failure), Probe("c")));
        Assert.Equal(BtStatus.Failure, bt.Tick(0));
        Assert.Equal("enter a, tick a, exit a Success, enter b, tick b, exit b Failure", Journal.ToString());
        Assert.Equal(BtNodeState.Inactive, bt.GetState("c"));
    }

    [Fact]
    public void Selector_stops_at_the_first_success_and_remembers_the_running_child()
    {
        var bt = Run(Tree("s", null, new BtNode("s", BtNodeKind.Selector, "a", "b", "c"), Probe("a", result: BtStatus.Failure), Probe("b", ticks: 1), Probe("c")));
        Assert.Equal(BtStatus.Running, bt.Tick(0));
        Assert.Equal(BtStatus.Success, bt.Tick(0.1));
        // a isn't re-run while b is running: the selector resumes at its current child.
        Assert.Equal("enter a, tick a, exit a Failure, enter b, tick b, tick b, exit b Success", Journal.ToString());
    }

    [Fact]
    public void A_finished_tree_restarts_unless_it_runs_once()
    {
        var tree = Tree("a", null, Probe("a"));
        var bt = Run(tree);
        bt.Tick(0);
        bt.Tick(1);
        Assert.Equal(2, Journal.Lines.Count(l => l == "enter a"));
        bt = Run(tree);
        bt.Loop = false;
        bt.Tick(0);
        Assert.Equal(BtStatus.Success, bt.Tick(1));
        Assert.Single(Journal.Lines, l => l == "enter a");
    }

    [Theory]
    [InlineData(BtParallelPolicy.AllSucceed, BtStatus.Failure, "exit a Aborted")]
    [InlineData(BtParallelPolicy.OneSucceeds, BtStatus.Success, "exit a Aborted")]
    public void Parallel_finishes_by_policy_and_aborts_the_rest(BtParallelPolicy policy, BtStatus expected, string abort)
    {
        // a runs for a while; b finishes on its first tick: failing (AllSucceed fails) or succeeding (OneSucceeds succeeds).
        var bResult = policy == BtParallelPolicy.AllSucceed ? BtStatus.Failure : BtStatus.Success;
        var bt = Run(Tree("p", null, new BtNode("p", BtNodeKind.Parallel, "a", "b") { Policy = policy }, Probe("a", ticks: 10), Probe("b", result: bResult)));
        Assert.Equal(expected, bt.Tick(0));
        Assert.Contains(abort, Journal.Lines);
    }

    [Fact]
    public void Parallel_first_child_restarts_background_children_until_the_main_one_finishes()
    {
        var bt = Run(Tree("p", null, new BtNode("p", BtNodeKind.Parallel, "main", "bg") { Policy = BtParallelPolicy.FirstChild }, Probe("main", ticks: 2), Probe("bg")));
        Assert.Equal(BtStatus.Running, bt.Tick(0));
        Assert.Equal(BtStatus.Running, bt.Tick(1));
        Assert.Equal(BtStatus.Success, bt.Tick(2));
        Assert.Equal(3, Journal.Lines.Count(l => l == "enter bg"));
        Assert.Equal(1, Journal.Lines.Count(l => l == "enter main"));
    }

    [Fact]
    public void Inverter_and_succeeder_change_results()
    {
        var bt = Run(Tree("i", null, new BtNode("i", BtNodeKind.Inverter, "a"), Probe("a")));
        Assert.Equal(BtStatus.Failure, bt.Tick(0));
        bt = Run(Tree("s", null, new BtNode("s", BtNodeKind.Succeeder, "a"), Probe("a", result: BtStatus.Failure)));
        Assert.Equal(BtStatus.Success, bt.Tick(0));
    }

    [Fact]
    public void Repeat_runs_its_child_count_times_one_per_tick()
    {
        var bt = Run(Tree("r", null, new BtNode("r", BtNodeKind.Repeat, "a") { Count = 3 }, Probe("a")));
        Assert.Equal(BtStatus.Running, bt.Tick(0));
        Assert.Equal(BtStatus.Running, bt.Tick(1));
        Assert.Equal(BtStatus.Success, bt.Tick(2));
        Assert.Equal(3, Journal.Lines.Count(l => l == "enter a"));
    }

    [Fact]
    public void Cooldown_blocks_its_child_for_its_seconds_on_a_fake_clock()
    {
        var bt = Run(Tree("c", null, new BtNode("c", BtNodeKind.Cooldown, "a") { Seconds = 2 }, Probe("a")));
        Assert.Equal(BtStatus.Success, bt.Tick(10));
        Assert.Equal(BtStatus.Failure, bt.Tick(11));   // cooling down
        Assert.Equal(BtStatus.Failure, bt.Tick(11.9));
        Assert.Equal(BtStatus.Success, bt.Tick(12));   // 2 s after the child finished
        Assert.Equal(2, Journal.Lines.Count(l => l == "enter a"));
    }

    [Fact]
    public void Time_limit_aborts_its_child_and_fails()
    {
        var bt = Run(Tree("t", null, new BtNode("t", BtNodeKind.TimeLimit, "a") { Seconds = 1 }, Probe("a", ticks: 100)));
        Assert.Equal(BtStatus.Running, bt.Tick(0));
        Assert.Equal(BtStatus.Running, bt.Tick(0.99));
        Assert.Equal(BtStatus.Failure, bt.Tick(1.0));
        Assert.Equal("exit a Aborted", Journal.Lines[^1]);
    }

    [Fact]
    public void Wait_runs_for_its_seconds_with_a_seeded_deviation()
    {
        var bt = Run(Tree("w", null, new BtNode("w", BtNodeKind.Wait) { Seconds = 1 }));
        Assert.Equal(BtStatus.Running, bt.Tick(5));
        Assert.Equal(BtStatus.Running, bt.Tick(5.9));
        Assert.Equal(BtStatus.Success, bt.Tick(6));

        double Finish(ulong seed)
        {
            var w = Run(Tree("w", null, new BtNode("w", BtNodeKind.Wait) { Seconds = 1, RandomDeviation = 0.5f }), seed);
            var t = 0.0;
            while (w.Tick(t) == BtStatus.Running) t += 0.01;
            return t;
        }
        Assert.Equal(Finish(42), Finish(42));
        Assert.InRange(Finish(42), 0.5, 1.51);
    }

    [Fact]
    public void Blackboard_condition_and_set_blackboard_use_typed_values()
    {
        var keys = new[] { new BlackboardKeyDef("hp", BlackboardType.Int, "10"), new BlackboardKeyDef("state", BlackboardType.String) };
        var bt = Run(Tree("s", keys,
            new BtNode("s", BtNodeKind.Sequence, "low", "mark"),
            new BtNode("low", BtNodeKind.BlackboardCondition) { Key = "hp", Op = BtCompare.Less, Value = "20" },
            new BtNode("mark", BtNodeKind.SetBlackboard) { Key = "state", Value = "fleeing" }));
        Assert.Equal(BtStatus.Success, bt.Tick(0));
        Assert.Equal("fleeing", bt.Context.Blackboard.GetString("state"));
        bt.Context.Blackboard.SetInt("hp", 50);
        Assert.Equal(BtStatus.Failure, bt.Tick(1));
    }

    [Fact]
    public void Self_abort_stops_the_guarded_branch_when_its_key_changes()
    {
        var keys = new[] { new BlackboardKeyDef("alert", BlackboardType.Bool, "true") };
        var bt = Run(Tree("sel", keys,
            new BtNode("sel", BtNodeKind.Selector, "guard", "idle"),
            new BtNode("guard", BtNodeKind.BlackboardCondition, "seq") { Key = "alert", Abort = BtAbort.Self },
            new BtNode("seq", BtNodeKind.Sequence, "chase"),
            Probe("chase", ticks: 100),
            Probe("idle", ticks: 100)));
        bt.Tick(0);
        Assert.Equal(BtNodeState.Running, bt.GetState("chase"));
        bt.Context.Blackboard.SetBool("alert", false);
        Journal.Lines.Clear();
        bt.Tick(1);
        // Deepest first: the action exits before anything else runs; then the selector falls through to idle.
        Assert.Equal("exit chase Aborted, enter idle, tick idle", Journal.ToString());
        Assert.Equal(BtNodeState.Aborted, bt.GetState("seq"));
        Assert.Equal(BtNodeState.Failure, bt.GetState("guard"));
    }

    [Fact]
    public void Lower_priority_abort_interrupts_a_later_branch_and_restarts_at_the_guard()
    {
        var keys = new[] { new BlackboardKeyDef("seen", BlackboardType.Bool) };
        var bt = Run(Tree("sel", keys,
            new BtNode("sel", BtNodeKind.Selector, "guard", "patrol"),
            new BtNode("guard", BtNodeKind.BlackboardCondition, "chase") { Key = "seen", Abort = BtAbort.LowerPriority },
            Probe("chase", ticks: 100),
            new BtNode("patrol", BtNodeKind.Sequence, "walk", "look"),
            Probe("walk", ticks: 100),
            Probe("look")));
        bt.Tick(0);
        bt.Tick(1);
        Assert.Equal(BtNodeState.Running, bt.GetState("walk"));
        Journal.Lines.Clear();
        bt.Tick(2); // nothing changed: the guard isn't re-evaluated into an abort
        Assert.Equal("tick walk", Journal.ToString());
        bt.Context.Blackboard.SetBool("seen", true);
        Journal.Lines.Clear();
        bt.Tick(3);
        Assert.Equal("exit walk Aborted, enter chase, tick chase", Journal.ToString());
        Assert.Equal(BtNodeState.Aborted, bt.GetState("patrol"));
    }

    [Fact]
    public void Game_condition_guards_with_self_abort_are_checked_every_tick()
    {
        var keys = new[] { new BlackboardKeyDef("ok", BlackboardType.Bool, "true") };
        var bt = Run(Tree("g", keys,
            new BtNode("g", BtNodeKind.Condition, "a") { Name = "Flag", Params = [new("Key", "ok")], Abort = BtAbort.Both },
            Probe("a", ticks: 100)));
        Assert.Equal(BtStatus.Running, bt.Tick(0));
        bt.Context.Blackboard.SetBool("ok", false);
        Assert.Equal(BtStatus.Failure, bt.Tick(1));
        Assert.Equal("exit a Aborted", Journal.Lines[^1]);
    }

    [Fact]
    public void Abort_cleans_up_parallel_branches_deepest_first_in_child_order()
    {
        var bt = Run(Tree("p", null,
            new BtNode("p", BtNodeKind.Parallel, "s1", "s2"),
            new BtNode("s1", BtNodeKind.Sequence, "a"),
            new BtNode("s2", BtNodeKind.Succeeder, "b"),
            Probe("a", ticks: 10), Probe("b", ticks: 10)));
        bt.Tick(0);
        Journal.Lines.Clear();
        bt.Abort();
        Assert.Equal("exit a Aborted, exit b Aborted", Journal.ToString());
        Assert.Equal(BtNodeState.Aborted, bt.GetState("p"));
        bt.Tick(1);
        Assert.Contains("enter a", Journal.Lines);
    }

    [Fact]
    public void Random_selector_order_is_weighted_and_deterministic_per_seed()
    {
        var tree = Tree("r", null, new BtNode("r", BtNodeKind.RandomSelector, "a", "b", "c") { Weights = [1, 0.0001f, 50] },
            Probe("a", result: BtStatus.Failure), Probe("b", result: BtStatus.Failure), Probe("c", result: BtStatus.Failure));
        string Order(ulong seed)
        {
            var bt = Run(tree, seed);
            bt.Tick(0);
            return string.Join("", Journal.Lines.Where(l => l.StartsWith("enter ", StringComparison.Ordinal)).Select(l => l[^1]));
        }
        Assert.Equal(Order(7), Order(7));
        var firsts = Enumerable.Range(1, 40).Select(s => Order((ulong)s)[0]).ToList();
        Assert.True(firsts.Count(c => c == 'c') > 30, string.Join("", firsts)); // weight 50 of 51
        Assert.All(Enumerable.Range(1, 40), s => Assert.Equal(3, Order((ulong)s).Length));
    }

    [Fact]
    public void Game_actions_get_typed_parameters_from_the_asset()
    {
        var keys = new[] { new BlackboardKeyDef("goal", BlackboardType.Vector3) };
        var bt = Run(Tree("t", keys, new BtNode("t", BtNodeKind.Action)
        {
            Name = "Typed",
            Params = [new("B", "true"), new("F", "2.25"), new("D", "1e3"), new("S", "hi"), new("M", "Fast"), new("V2", "1, 2"), new("V3", "1 2 3"), new("K", "goal")],
        }));
        bt.Tick(0);
        var t = Typed.Last!;
        Assert.True(t.B);
        Assert.Equal(7, t.I); // the field initializer is the default
        Assert.Equal(2.25f, t.F);
        Assert.Equal(1000.0, t.D);
        Assert.Equal("hi", t.S);
        Assert.Equal(Typed.Mode.Fast, t.M);
        Assert.Equal(new Vector2(1, 2), t.V2);
        Assert.Equal(new Vector3(1, 2, 3), t.V3);
        Assert.True(t.K.IsValid);
        Assert.Equal("goal", bt.Context.Blackboard.NameOf(t.K.Index));
        Assert.Contains(BehaviourRegistry.ParametersOf(typeof(Typed)), p => p is { Name: "K", IsKey: true });
        Assert.Contains(BehaviourRegistry.ParametersOf(typeof(Typed)), p => p is { Name: "I", Default: "7" });
    }

    [Fact]
    public void Unregistered_game_types_resolve_by_type_name()
    {
        var bt = new BehaviourTreeInstance(Tree("a", null, new BtNode("a", BtNodeKind.Action) { Name = typeof(Typed).FullName }),
            new AIContext(default, new Blackboard()));
        Assert.True(bt.IsValid, string.Join("\n", bt.Errors));
        Assert.Equal(BtStatus.Success, bt.Tick(0));
    }

    [Fact]
    public void Validation_reports_structural_and_reference_errors()
    {
        var tree = Tree("root", [new BlackboardKeyDef("k", BlackboardType.Entity, "3")],
            new BtNode("root", BtNodeKind.Sequence, "x", "dup", "inv"),
            new BtNode("dup", BtNodeKind.Wait),
            new BtNode("dup", BtNodeKind.Wait),
            new BtNode("inv", BtNodeKind.Inverter),
            new BtNode("cond", BtNodeKind.BlackboardCondition) { Key = "nope" },
            new BtNode("act", BtNodeKind.Action) { Name = "Probe", Params = [new("Ticks", "many"), new("Bogus", "1")] },
            new BtNode("wait", BtNodeKind.Wait) { Abort = BtAbort.Self });
        tree.Nodes![0].Children = ["x", "dup", "inv", "cond", "act", "wait"];
        var errors = string.Join("\n", tree.Validate(Registry()));
        Assert.Contains("child 'x' isn't a node", errors);
        Assert.Contains("'dup' is used twice", errors);
        Assert.Contains("needs exactly one child", errors);
        Assert.Contains("'nope' isn't declared", errors);
        Assert.Contains("parameter Ticks can't be 'many'", errors);
        Assert.Contains("no parameter 'Bogus'", errors);
        Assert.Contains("only conditions can abort", errors);
        Assert.Contains("entities have no default", errors);

        var cycle = Tree("a", null, new BtNode("a", BtNodeKind.Sequence, "b"), new BtNode("b", BtNodeKind.Sequence, "a"));
        Assert.Contains(cycle.Validate(), e => e.Contains("cycle"));
        var bt = new BehaviourTreeInstance(cycle, new AIContext(default, new Blackboard()));
        Assert.False(bt.IsValid);
        Assert.Equal(BtStatus.Failure, bt.Tick(0));
    }

    [Fact]
    public void A_throwing_action_fails_its_node_and_is_logged()
    {
        var registry = Registry();
        registry.RegisterAction("Boom", () => new Boom());
        var log = new ListLogger();
        var bt = new BehaviourTreeInstance(Tree("b", null, new BtNode("b", BtNodeKind.Action) { Name = "Boom" }),
            new AIContext(default, new Blackboard(), log: log), registry);
        Assert.Equal(BtStatus.Failure, bt.Tick(0));
        Assert.Contains(log.Messages, m => m.Contains("threw"));
    }

    // A chain of Succeeders (each a decorator with one child) ending in an action: depth levels in all.
    private static BehaviourTree Chain(int depth)
    {
        var nodes = new BtNode[depth];
        for (var i = 0; i < depth - 1; i++) nodes[i] = new BtNode("n" + i, BtNodeKind.Succeeder, "n" + (i + 1));
        nodes[depth - 1] = Probe("n" + (depth - 1));
        Array.Reverse(nodes); // ids are looked up, not scanned in order
        return Tree("n0", null, nodes);
    }

    [Fact]
    public void A_tree_deeper_than_the_limit_is_rejected_instead_of_overflowing_the_stack()
    {
        var registry = Registry();
        Assert.Equal(128, registry.MaxTreeDepth);
        Assert.Empty(Chain(128).Validate(registry)); // exactly at the limit is fine

        // A crafted 100k-deep chain would overflow the stack if ticked; it compiles to an error and never runs.
        var deep = Chain(100_000);
        var errors = deep.Validate(registry);
        var error = Assert.Single(errors);
        Assert.Contains("deeper than the limit of 128", error);
        var bt = new BehaviourTreeInstance(deep, new AIContext(default, new Blackboard()), registry);
        Assert.False(bt.IsValid);
        Assert.Equal(BtStatus.Failure, bt.Tick(0));
        bt.Abort();

        // The limit is a setting: lowering it rejects a tree that used to pass, and the cached compile follows it.
        var tree = Chain(10);
        Assert.True(new BehaviourTreeInstance(tree, new AIContext(default, new Blackboard()), registry).IsValid);
        registry.MaxTreeDepth = 9;
        Assert.False(new BehaviourTreeInstance(tree, new AIContext(default, new Blackboard()), registry).IsValid);
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.MaxTreeDepth = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => new AIPlugin(new AIConfig { MaxTreeDepth = 0 }));
    }

    [Fact]
    public void A_large_tree_compiles_in_linear_time()
    {
        // 40k nodes under 200 sequences under one selector. Looking ids up by scanning made this O(n²) (over a billion
        // string compares across check and build); indexed, it takes milliseconds. The bound is deliberately loose
        // (a slow CI machine passes it by orders of magnitude) and only catches a return to quadratic lookups.
        const int groups = 200, perGroup = 200;
        var nodes = new List<BtNode> { new("root", BtNodeKind.Selector, Enumerable.Range(0, groups).Select(g => "g" + g).ToArray()) };
        for (var g = 0; g < groups; g++)
        {
            nodes.Add(new BtNode("g" + g, BtNodeKind.Sequence, Enumerable.Range(0, perGroup).Select(i => $"a{g}_{i}").ToArray()));
            for (var i = 0; i < perGroup; i++) nodes.Add(new BtNode($"a{g}_{i}", BtNodeKind.SetBlackboard) { Key = "k", Value = "1" });
        }
        nodes.Reverse(); // the root last: the worst case for a front-to-back scan
        var tree = Tree("root", [new BlackboardKeyDef("k", BlackboardType.Int)], nodes.ToArray());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var bt = new BehaviourTreeInstance(tree, new AIContext(default, new Blackboard()), Registry());
        watch.Stop();
        Assert.True(bt.IsValid, string.Join('\n', bt.Errors));
        Assert.Equal(1 + groups + groups * perGroup, bt.NodeCount);
        Assert.Equal(BtStatus.Success, bt.Tick(0));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"compiling 40k nodes took {watch.Elapsed}");
    }

    private sealed class Boom : IBehaviourAction
    {
        public BtStatus OnTick(AIContext context) => throw new InvalidOperationException("boom");
    }
}
