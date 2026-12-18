using System.Numerics;
using System.Text;
using Yeti.Assets;
using Yeti.Testing;
using Yeti.Transforms;
using static Yeti.AI.Tests.Kit;

namespace Yeti.AI.Tests;

/// <summary>Runners in an app: assets, hot reload, rates, lifecycle, determinism and allocations.</summary>
public class RunnerTests
{
    private static MemoryFileProvider Files() => new(Path.Combine(Path.GetTempPath(), "yeti-ai-tests", Guid.NewGuid().ToString("N")));

    private static TestApp App(MemoryFileProvider files, AIConfig? config = null) =>
        TestApp.Create(new TestAppOptions { Files = files }, a =>
        {
            a.AddPlugin(new AIPlugin(config));
            var registry = a.Resources.Get<BehaviourRegistry>();
            registry.RegisterAction<Probe>("Probe");
            registry.RegisterCondition<Flag>("Flag");
            registry.RegisterInput<Reading>("Reading");
        });

    private static string Json(BehaviourTree tree)
    {
        using var t = TestApp.Create();
        using var stream = new MemoryStream();
        t.Get<DataAssets>().Write(stream, typeof(BehaviourTree), tree);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [Fact]
    public void A_tree_round_trips_through_its_data_asset_file()
    {
        var tree = Tree("root", [new BlackboardKeyDef("hp", BlackboardType.Float, "1.5", shared: true)],
            new BtNode("root", BtNodeKind.RandomSelector, "a", "w") { Weights = [2, 1], Comment = "hi" },
            Probe("a", ticks: 2, result: BtStatus.Failure),
            new BtNode("w", BtNodeKind.Wait) { Seconds = 0.5f, RandomDeviation = 0.1f });
        var json = Json(tree);
        Assert.Contains("\"type\": \"yeti.behaviour-tree\"", json);
        Assert.DoesNotContain("\"Abort\"", json); // defaults are left out
        var files = Files();
        files.Write("t" + BehaviourTree.Suffix, json);
        using var t = App(files);
        var loaded = t.Get<DataAssets>().Get(t.Get<DataAssets>().LoadNow<BehaviourTree>("t" + BehaviourTree.Suffix));
        Assert.Equal(json, Json(loaded));
        Assert.Equal(BtNodeKind.RandomSelector, loaded.Nodes![0].Kind);
        Assert.Equal([2f, 1f], loaded.Nodes[0].Weights!);
        Assert.True(loaded.Keys![0].Shared);
        Assert.Equal("Tag", loaded.Nodes[1].Params![0].Name);
    }

    [Fact]
    public void Hot_reload_aborts_the_running_tree_and_starts_the_new_one_keeping_the_blackboard()
    {
        var keys = new[] { new BlackboardKeyDef("n", BlackboardType.Int) };
        var files = Files();
        files.Write("ai.bt.data.json", Json(Tree("a", keys, Probe("a", ticks: 1000))));
        using var t = App(files);
        NewJournal();
        var tree = t.Get<DataAssets>().LoadNow<BehaviourTree>("ai.bt.data.json");
        var e = t.World.CreateEntity(new BehaviourTreeRunner(tree));
        t.StepFixed(3);
        var agents = t.Get<AIAgents>();
        var first = agents.GetTree(e)!;
        agents.GetBlackboard(e).SetInt("n", 42);

        files.Write("ai.bt.data.json", Json(Tree("b", keys, Probe("b", ticks: 1000))));
        t.WaitForAssets();
        t.StepFixed(1);
        Assert.NotSame(first, agents.GetTree(e));
        Assert.Contains("exit a Aborted", Journal.Lines);
        Assert.Equal("tick b", Journal.Lines[^1]);
        Assert.Equal(42, agents.GetBlackboard(e).GetInt("n"));
    }

    [Fact]
    public void A_broken_tree_is_reported_once_and_does_not_run()
    {
        var files = Files();
        files.Write("bad.bt.data.json", Json(Tree("x", null, new BtNode("x", BtNodeKind.Sequence))));
        using var t = App(files);
        var e = t.World.CreateEntity(new BehaviourTreeRunner(t.Get<DataAssets>().LoadNow<BehaviourTree>("bad.bt.data.json")));
        t.StepFixed(5);
        Assert.False(t.Get<AIAgents>().GetTree(e)!.IsValid);
        Assert.Single(t.Log.Errors, m => m.Contains("bad.bt.data.json") && m.Contains("needs at least one child"));
    }

    [Fact]
    public void Tick_rate_spreads_ticks_and_disabling_or_removing_aborts()
    {
        var files = Files();
        files.Write("a.bt.data.json", Json(Tree("a", null, Probe("a", ticks: 100000))));
        using var t = App(files, new AIConfig { TreeTickRate = 10 });
        NewJournal();
        var tree = t.Get<DataAssets>().LoadNow<BehaviourTree>("a.bt.data.json");
        var e = t.World.CreateEntity(new BehaviourTreeRunner(tree));
        t.StepFixed(60); // one second at 60 Hz
        Assert.InRange(t.Get<AIAgents>().GetTree(e)!.TickCount, 9, 11);
        e.Get<BehaviourTreeRunner>().Enabled = false;
        t.StepFixed(1);
        Assert.Equal("exit a Aborted", Journal.Lines[^1]);
        Assert.Null(t.Get<AIAgents>().GetTree(e));
        e.Get<BehaviourTreeRunner>().Enabled = true;
        e.Get<BehaviourTreeRunner>().TickRate = 60;
        t.StepFixed(2);
        Assert.Equal("tick a", Journal.Lines[^1]);
        e.Delete();
        t.StepFixed(1);
        Assert.Equal("exit a Aborted", Journal.Lines[^1]);
        Assert.Equal(0, t.Get<AIAgents>().Count);
    }

    [Fact]
    public void Runners_of_a_group_share_their_shared_keys()
    {
        var keys = new[] { new BlackboardKeyDef("alarm", BlackboardType.Bool, shared: true), new BlackboardKeyDef("me", BlackboardType.Bool) };
        var files = Files();
        files.Write("g.bt.data.json", Json(Tree("w", keys, new BtNode("w", BtNodeKind.Wait) { Seconds = 100 })));
        using var t = App(files);
        var tree = t.Get<DataAssets>().LoadNow<BehaviourTree>("g.bt.data.json");
        var a = t.World.CreateEntity(new BehaviourTreeRunner(tree) { Group = 7 });
        var b = t.World.CreateEntity(new BehaviourTreeRunner(tree) { Group = 7 });
        var c = t.World.CreateEntity(new BehaviourTreeRunner(tree) { Group = 8 });
        t.StepFixed(1);
        var agents = t.Get<AIAgents>();
        agents.GetBlackboard(a).SetBool("alarm", true);
        agents.GetBlackboard(a).SetBool("me", true);
        Assert.True(agents.GetBlackboard(b).GetBool("alarm"));
        Assert.False(agents.GetBlackboard(b).IsSet("me"));
        Assert.False(agents.GetBlackboard(c).IsSet("alarm"));
        Assert.True(agents.GetSharedBlackboard(7).GetBool("alarm"));
    }

    [Fact]
    public void A_utility_brain_runner_runs_its_options()
    {
        var brain = new UtilityBrain
        {
            Keys = [new BlackboardKeyDef("hunger", BlackboardType.Float, "0.9")],
            Options =
            [
                new UtilityOption { Name = "eat", Action = "Probe", Params = [new("Tag", "eat"), new("Ticks", "100")], Considerations = [new() { Key = "hunger" }] },
                new UtilityOption { Name = "idle", Weight = 0.1f, Action = "Probe", Params = [new("Tag", "idle"), new("Ticks", "100")] },
            ],
        };
        var files = Files();
        using (var w = TestApp.Create())
        using (var s = new MemoryStream())
        {
            w.Get<DataAssets>().Write(s, typeof(UtilityBrain), brain);
            files.Write("b" + UtilityBrain.Suffix, s.ToArray());
        }
        using var t = App(files);
        NewJournal();
        var e = t.World.CreateEntity(new UtilityBrainRunner(t.Get<DataAssets>().LoadNow<UtilityBrain>("b" + UtilityBrain.Suffix)));
        t.StepFixed(10);
        Assert.Equal("eat", t.Get<AIAgents>().GetBrain(e)!.CurrentName);
        t.Get<AIAgents>().GetBlackboard(e).SetFloat("hunger", 0f);
        t.StepFixed(10); // 10 Hz by default
        Assert.Equal("idle", t.Get<AIAgents>().GetBrain(e)!.CurrentName);
        Assert.Contains("exit eat Aborted", Journal.Lines);
    }

    // ---------------------------------------------------------------- determinism and allocations

    /// <summary>A patrol, chase and search tree like a game's, over a fake mover.</summary>
    private static BehaviourTree Guard() => Tree("root",
        [
            new BlackboardKeyDef("target", BlackboardType.Entity),
            new BlackboardKeyDef("targetVisible", BlackboardType.Bool),
            new BlackboardKeyDef("targetPosition", BlackboardType.Vector3),
            new BlackboardKeyDef("post", BlackboardType.Int),
            new BlackboardKeyDef("spot", BlackboardType.Vector3, "0, 0, 0"),
        ],
        new BtNode("root", BtNodeKind.Selector, "seen", "search", "patrol"),
        new BtNode("seen", BtNodeKind.BlackboardCondition, "chase") { Key = "targetVisible", Abort = BtAbort.Both },
        new BtNode("chase", BtNodeKind.Action) { Name = "MoveTo", Params = [new("Target", "target"), new("AcceptanceRadius", "1")] },
        new BtNode("search", BtNodeKind.BlackboardCondition, "look") { Key = "targetPosition", Abort = BtAbort.LowerPriority },
        new BtNode("look", BtNodeKind.Sequence, "goLook", "pause"),
        new BtNode("goLook", BtNodeKind.Action) { Name = "MoveTo", Params = [new("Target", "targetPosition")] },
        new BtNode("pause", BtNodeKind.Wait) { Seconds = 0.5f, RandomDeviation = 0.3f },
        new BtNode("patrol", BtNodeKind.Sequence, "pick", "go", "rest"),
        new BtNode("pick", BtNodeKind.RandomSelector, "p1", "p2", "p3"),
        new BtNode("p1", BtNodeKind.SetBlackboard) { Key = "post", Value = "1" },
        new BtNode("p2", BtNodeKind.SetBlackboard) { Key = "post", Value = "2" },
        new BtNode("p3", BtNodeKind.SetBlackboard) { Key = "post", Value = "3" },
        new BtNode("go", BtNodeKind.Action) { Name = "MoveTo", Params = [new("Target", "spot")] },
        new BtNode("rest", BtNodeKind.Wait) { Seconds = 0.3f, RandomDeviation = 0.2f });

    /// <summary>Arrives after a few moves; never allocates.</summary>
    private sealed class CountingMover : IMover
    {
        private readonly Dictionary<int, int> _moves = new();
        public MoveStatus Move(Entity agent, in MoveRequest request)
        {
            _moves.TryGetValue(agent.Id, out var n);
            _moves[agent.Id] = n + 1;
            return n >= 4 ? MoveStatus.Arrived : MoveStatus.Moving;
        }

        public void Stop(Entity agent) => _moves[agent.Id] = 0;
    }

    private static (TestApp App, List<Entity> Agents) Crowd(int count, ulong seed)
    {
        var files = Files();
        files.Write("guard.bt.data.json", Json(Guard()));
        var t = App(files, new AIConfig { Seed = seed });
        t.Get<AIAgents>().Mover = new CountingMover();
        var tree = t.Get<DataAssets>().LoadNow<BehaviourTree>("guard.bt.data.json");
        var agents = new List<Entity>();
        for (var i = 0; i < count; i++)
        {
            var at = new Vector3(i % 20 * 3f, 0, i / 20 * 3f);
            agents.Add(t.World.CreateEntity(new Transform3D(at), new BehaviourTreeRunner(tree),
                new Perception { SightRange = 8, UpdateInterval = 0.1f, MemorySeconds = 0.5f }));
        }
        // Wanderers that come into sight and leave again.
        for (var i = 0; i < 10; i++) t.World.CreateEntity(new Transform3D(new Vector3(i * 6f, 0, 2f)), new PerceptionSource(1));
        return (t, agents);
    }

    private static void Wander(Query<Transform3D, PerceptionSource> wanderers, int step)
    {
        foreach (var chunk in wanderers.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                chunk.Span1[i].Position.Z = 2f + 20f * MathF.Sin(step * 0.05f + i);
    }

    private static string Trace(TestApp t, List<Entity> agents, int steps)
    {
        var sb = new StringBuilder();
        var bbs = agents.Select(a => t.Get<AIAgents>().GetBlackboard(a)).ToList();
        var wanderers = t.World.Query<Transform3D, PerceptionSource>();
        for (var s = 0; s < steps; s++)
        {
            Wander(wanderers, s);
            t.StepFixed(1);
            foreach (var bb in bbs) sb.Append(bb.IsSet("post") ? bb.GetInt("post") : 0).Append(bb.GetBool("targetVisible") ? 'v' : '.');
        }
        return sb.ToString();
    }

    [Fact]
    public void The_same_seed_gives_the_same_decisions()
    {
        var (a, agentsA) = Crowd(30, seed: 5);
        var (b, agentsB) = Crowd(30, seed: 5);
        var (c, agentsC) = Crowd(30, seed: 6);
        using (a) using (b) using (c)
        {
            var ta = Trace(a, agentsA, 240);
            Assert.Equal(ta, Trace(b, agentsB, 240));
            Assert.NotEqual(ta, Trace(c, agentsC, 240));
            Assert.Contains('v', ta); // somebody saw a wanderer
        }
    }

    [Fact]
    public void Two_hundred_agents_tick_without_allocating()
    {
        var (t, agents) = Crowd(200, seed: 1);
        using (t)
        {
            var step = 0;
            var wanderers = t.World.Query<Transform3D, PerceptionSource>();
            void Run()
            {
                for (var i = 0; i < 30; i++)
                {
                    Wander(wanderers, step++);
                    t.StepFixed(1);
                }
            }
            for (var i = 0; i < 8; i++) Run(); // warm up: instances, perception states, buffers
            Assert.Equal(200, agents.Count(a => t.Get<AIAgents>().GetTree(a) is { IsValid: true }));
            Allocations.AssertNone(Run);
        }
    }

    /// <summary>Draws one number from its context's generator every tick and journals it with its tag.</summary>
    public sealed class Roll : IBehaviourAction
    {
        public string Tag = "?";
        public BtStatus OnTick(AIContext context)
        {
            Kit.Journal.Add(Tag + ":" + context.Random.NextULong());
            return BtStatus.Running;
        }
    }

    private static List<string> RollTrace(bool withBrain, uint seed)
    {
        var files = Files();
        files.Write("r" + BehaviourTree.Suffix, Json(Tree("r", null, new BtNode("r", BtNodeKind.Action) { Name = "Roll", Params = [new("Tag", "tree")] })));
        using (var w = TestApp.Create())
        using (var stream = new MemoryStream())
        {
            var brain = new UtilityBrain { Options = [new UtilityOption { Name = "roll", Action = "Roll", Params = [new("Tag", "brain")] }] };
            w.Get<DataAssets>().Write(stream, typeof(UtilityBrain), brain);
            files.Write("b" + UtilityBrain.Suffix, Encoding.UTF8.GetString(stream.ToArray()));
        }
        using var t = App(files);
        t.Get<BehaviourRegistry>().RegisterAction<Roll>("Roll");
        var data = t.Get<DataAssets>();
        var e = t.World.CreateEntity(new BehaviourTreeRunner(data.LoadNow<BehaviourTree>("r" + BehaviourTree.Suffix)) { Seed = seed });
        if (withBrain) e.Add(new UtilityBrainRunner(data.LoadNow<UtilityBrain>("b" + UtilityBrain.Suffix)) { Seed = seed, TickRate = 60 });
        NewJournal();
        t.StepFixed(20);
        return [.. Journal.Lines];
    }

    [Fact]
    public void A_tree_and_a_brain_on_one_agent_draw_from_separate_random_streams()
    {
        var alone = RollTrace(withBrain: false, seed: 7);
        var both = RollTrace(withBrain: true, seed: 7);
        var treeOnly = both.Where(l => l.StartsWith("tree:", StringComparison.Ordinal)).ToList();
        var brainOnly = both.Where(l => l.StartsWith("brain:", StringComparison.Ordinal)).ToList();
        Assert.Equal(20, alone.Count);
        Assert.NotEmpty(brainOnly);
        // Adding the brain doesn't change the tree's sequence...
        Assert.Equal(alone, treeOnly);
        // ...and the two streams differ although the agent has one seed.
        Assert.NotEqual(treeOnly.Take(brainOnly.Count).Select(l => l[5..]), brainOnly.Select(l => l[6..]));
    }

    [Fact]
    public void Public_api_exposes_no_third_party_types()
    {
        Assert.Empty(SdkBoundary.FindViolations(typeof(AIPlugin).Assembly));
        Assert.Empty(SdkBoundary.FindViolations(typeof(Yeti.AI.Navigation.AINavigationPlugin).Assembly));
        Assert.Empty(SdkBoundary.FindViolations(typeof(Yeti.AI.Editor.AIEditorPlugin).Assembly));
    }
}
