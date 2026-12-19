using System.Numerics;
using static Yeti.AI.Tests.Kit;

namespace Yeti.AI.Tests;

public class BlackboardTests
{
    private sealed class Watcher : IBlackboardObserver
    {
        public readonly List<string> Changes = [];
        public void OnBlackboardChanged(Blackboard blackboard, int key) => Changes.Add(blackboard.NameOf(key) + "=" + blackboard.FormatValue(key));
    }

    [Fact]
    public void Keys_are_typed_and_start_unset()
    {
        var bb = new Blackboard();
        var hp = bb.Add("hp", BlackboardType.Int);
        Assert.False(bb.IsSet(hp));
        bb.SetInt(hp, 3);
        Assert.Equal(3, bb.GetInt("hp"));
        Assert.Throws<InvalidOperationException>(() => bb.GetFloat(hp));
        Assert.Throws<InvalidOperationException>(() => bb.Add("hp", BlackboardType.Float));
        Assert.Equal(hp, bb.Add("hp", BlackboardType.Int));
        bb.SetVector3("at", new Vector3(1, 2, 3));
        Assert.Equal("1, 2, 3", bb.FormatValue(bb.Find("at")));
        Assert.True(bb.TrySetText(bb.Find("at"), "4,5,6"));
        Assert.Equal(new Vector3(4, 5, 6), bb.GetVector3("at"));
        Assert.False(bb.TrySetText(hp, "lots"));
        bb.SetString("s", null);
        Assert.False(bb.IsSet("s"));
    }

    [Fact]
    public void Observers_hear_real_changes_only_and_versions_count_them()
    {
        var bb = new Blackboard();
        var k = bb.Add("alert", BlackboardType.Bool);
        var w = new Watcher();
        bb.Observe(k, w);
        var v0 = bb.VersionOf(k);
        bb.SetBool(k, true);
        bb.SetBool(k, true); // same value: nothing
        bb.Clear(k);
        bb.Clear(k);         // already unset: nothing
        Assert.Equal(["alert=true", "alert=(unset)"], w.Changes);
        Assert.Equal(v0 + 2, bb.VersionOf(k));
        Assert.True(bb.Unobserve(k, w));
        bb.SetBool(k, false);
        Assert.Equal(2, w.Changes.Count);
    }

    [Fact]
    public void Shared_keys_live_on_the_group_board()
    {
        var group = new Blackboard();
        var a = new Blackboard();
        var b = new Blackboard();
        var ka = a.Add("alarm", BlackboardType.Vector3, shared: true);
        var kb = b.Add("alarm", BlackboardType.Vector3, shared: true);
        var own = a.Add("mine", BlackboardType.Int);
        a.Shared = group;
        b.Shared = group;
        var w = new Watcher();
        b.Observe(kb, w);
        a.SetVector3(ka, new Vector3(5, 0, 5));
        Assert.Equal(new Vector3(5, 0, 5), b.GetVector3(kb));
        Assert.Equal(new Vector3(5, 0, 5), group.GetVector3("alarm"));
        Assert.Single(w.Changes);
        a.SetInt(own, 1);
        Assert.Equal(-1, group.Find("mine"));
        a.Shared = null;
        Assert.False(a.IsSet(ka)); // unbound: back to its own (unset) value
    }

    [Fact]
    public void Shared_keys_in_a_tree_are_shared_between_agents_of_a_group()
    {
        var keys = new[] { new BlackboardKeyDef("alarm", BlackboardType.Bool, shared: true) };
        var raise = Tree("set", keys, new BtNode("set", BtNodeKind.SetBlackboard) { Key = "alarm", Value = "true" });
        var group = new Blackboard();
        var a = new Blackboard { Shared = group };
        var b = new Blackboard { Shared = group };
        new BehaviourTreeInstance(raise, new AIContext(default, a)).Tick(0);
        _ = new BehaviourTreeInstance(Tree("w", keys, new BtNode("w", BtNodeKind.Wait)), new AIContext(default, b)); // binds b to the shared keys
        Assert.True(b.GetBool("alarm"));
    }
}

public class UtilityTests
{
    private static readonly BlackboardKeyDef[] Keys =
    [
        new("hunger", BlackboardType.Float, "0"),
        new("threat", BlackboardType.Float, "0"),
    ];

    private static UtilityBrain Brain(float momentum = 0f) => new()
    {
        Keys = Keys,
        Momentum = momentum,
        Options =
        [
            new UtilityOption { Name = "eat", Action = "Probe", Params = [new("Tag", "eat"), new("Ticks", "1000")], Considerations = [new UtilityConsideration { Key = "hunger" }] },
            new UtilityOption { Name = "flee", Action = "Probe", Params = [new("Tag", "flee"), new("Ticks", "1000")], Considerations = [new UtilityConsideration { Input = "Reading", Params = [new("Key", "threat")], Max = 10 }] },
            new UtilityOption { Name = "idle", Weight = 0.2f, Action = "Probe", Params = [new("Tag", "idle"), new("Ticks", "1000")] },
        ],
    };

    private static UtilityBrainInstance Make(UtilityBrain brain, ulong seed = 1)
    {
        NewJournal();
        var u = new UtilityBrainInstance(brain, new AIContext(default, new Blackboard(), seed), Registry());
        Assert.Empty(u.Errors);
        return u;
    }

    [Fact]
    public void Curves_map_inputs_to_scores()
    {
        Assert.Equal(0.25f, new ResponseCurve().Evaluate(0.25f));
        Assert.Equal(0.25f, new ResponseCurve(CurveType.Polynomial, exponent: 2).Evaluate(0.5f), 4);
        Assert.Equal(0.5f, new ResponseCurve(CurveType.Logistic, slope: 10, xShift: 0.5f).Evaluate(0.5f), 4);
        Assert.Equal(1f, new ResponseCurve(CurveType.Step, xShift: 0.3f).Evaluate(0.3f));
        Assert.Equal(0f, new ResponseCurve(CurveType.Step, xShift: 0.3f).Evaluate(0.29f));
        Assert.Equal(1f, new ResponseCurve(CurveType.Linear, slope: -1, yShift: 1).Evaluate(0f)); // inverted
        Assert.Equal(1f, new ResponseCurve(CurveType.Linear, slope: 5).Evaluate(1f));            // clamped
    }

    [Fact]
    public void The_best_option_runs_and_game_inputs_score_with_their_range()
    {
        var u = Make(Brain());
        var bb = u.Context.Blackboard;
        bb.SetFloat("hunger", 0.6f);
        bb.SetFloat("threat", 2f); // 0.2 of its range
        u.Tick(0);
        Assert.Equal("eat", u.CurrentName);
        Assert.Equal(0.6f, u.GetScore(0), 4);
        Assert.Equal(0.2f, u.GetScore(1), 4);
        Assert.Equal(0.2f, u.GetScore(2), 4); // no considerations: its weight
        bb.SetFloat("threat", 9f);
        u.Tick(0.1);
        Assert.Equal("flee", u.CurrentName);
        Assert.Contains("exit eat Aborted", Journal.Lines);
    }

    [Fact]
    public void Momentum_keeps_the_running_option_until_another_is_clearly_better()
    {
        var u = Make(Brain(momentum: 0.25f));
        var bb = u.Context.Blackboard;
        bb.SetFloat("hunger", 0.5f);
        u.Tick(0);
        Assert.Equal("eat", u.CurrentName);
        bb.SetFloat("threat", 6f); // 0.6 > 0.5, but eat counts 0.5 × 1.25 = 0.625
        u.Tick(1);
        Assert.Equal("eat", u.CurrentName);
        bb.SetFloat("threat", 6.5f); // 0.65 > 0.625
        u.Tick(2);
        Assert.Equal("flee", u.CurrentName);
        // Without momentum it would flicker straight away.
        var plain = Make(Brain());
        plain.Context.Blackboard.SetFloat("hunger", 0.5f);
        plain.Tick(0);
        plain.Context.Blackboard.SetFloat("threat", 6f);
        plain.Tick(1);
        Assert.Equal("flee", plain.CurrentName);
    }

    [Fact]
    public void Commit_time_holds_an_option_and_finished_options_are_rescored()
    {
        var brain = Brain();
        brain.MinCommitSeconds = 1;
        brain.Options![0].Params = [new("Tag", "eat"), new("Ticks", "0")]; // eat finishes on its first tick
        var u = Make(brain);
        u.Context.Blackboard.SetFloat("hunger", 0.5f);
        u.Tick(0);
        Assert.Equal(1, Journal.Lines.Count(l => l == "exit eat Success"));
        u.Tick(0.1); // finished: chosen again at once despite the commit time
        Assert.Equal(2, Journal.Lines.Count(l => l == "enter eat"));
    }

    [Fact]
    public void Compensation_keeps_many_considerations_from_sinking_a_score()
    {
        var brain = new UtilityBrain
        {
            Keys = Keys,
            Options = [new UtilityOption { Name = "a", Action = "Probe", Considerations = [new() { Key = "hunger" }, new() { Key = "hunger" }] }],
        };
        var u = Make(brain);
        u.Context.Blackboard.SetFloat("hunger", 0.5f);
        u.Evaluate();
        // Each 0.5 factor is raised to 0.5 + 0.5 × 0.5 × 0.5 = 0.625: 0.390625 rather than 0.25.
        Assert.Equal(0.390625f, u.GetScore(0), 4);
    }

    [Fact]
    public void Weighted_selection_is_deterministic_per_seed()
    {
        var brain = Brain();
        brain.Selection = UtilitySelection.WeightedRandom;
        brain.WeightedThreshold = 0f;
        string Picks(ulong seed)
        {
            var u = Make(brain, seed);
            u.Context.Blackboard.SetFloat("hunger", 0.5f);
            u.Context.Blackboard.SetFloat("threat", 5f);
            var picks = "";
            for (var i = 0; i < 20; i++)
            {
                u.Stop();
                u.Tick(i);
                picks += u.CurrentName![0];
            }
            return picks;
        }
        Assert.Equal(Picks(3), Picks(3));
        Assert.Contains('e', Picks(3));
        Assert.Contains('f', Picks(3));
    }

    [Fact]
    public void An_option_can_run_a_behaviour_tree()
    {
        var tree = Tree("p", null, Probe("p", ticks: 1));
        var brain = new UtilityBrain { Options = [new UtilityOption { Name = "tree", Tree = default }] };
        NewJournal();
        var u = new UtilityBrainInstance(brain, new AIContext(default, new Blackboard()), Registry(), _ => tree);
        Assert.Contains(u.Errors, e => e.Contains("neither a tree nor an action")); // an invalid handle
        // With a (fake) valid handle, the resolver supplies the tree.
        brain.Options[0].Tree = Yeti.Assets.DataAsset<BehaviourTree>.FromAssetId(1);
        u = new UtilityBrainInstance(brain, new AIContext(default, new Blackboard()), Registry(), _ => tree);
        u.Tick(0);
        Assert.Equal("tree", u.CurrentName);
        Assert.Equal(BtStatus.Running, u.GetTree(0)!.Status);
        u.Tick(0.1);
        Assert.Contains("exit p Success", Journal.Lines);
        u.Tick(0.2); // finished: re-chosen, the tree restarts
        Assert.Equal(2, Journal.Lines.Count(l => l == "enter p"));
    }

    [Fact]
    public void Validation_reports_unknown_inputs_and_actions()
    {
        var brain = new UtilityBrain { Options = [new UtilityOption { Name = "x", Action = "Nope", Considerations = [new() { Input = "Missing" }] }] };
        var errors = string.Join("\n", brain.Validate(Registry()));
        Assert.Contains("no action named 'Nope'", errors);
        Assert.Contains("no input named 'Missing'", errors);
        Assert.Contains("no options", string.Join("\n", new UtilityBrain().Validate()));
    }
}
