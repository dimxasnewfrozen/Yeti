using System.Numerics;
using Yeti.AI.Navigation;
using Yeti.Navigation;
using Yeti.Testing;
using Yeti.Transforms;
using static Yeti.AI.Tests.Kit;

namespace Yeti.AI.Tests;

public class PerceptionTests
{
    private static TestApp App(PerceptionSettings? settings = null) =>
        TestApp.Create(a => a.AddPlugin(new AIPlugin(new AIConfig { Perception = settings ?? new PerceptionSettings() })));

    private static Entity Guard(TestApp t, Vector3 at, int team = 0) =>
        t.World.CreateEntity(new Transform3D(at), new Perception { Team = team, UpdateInterval = 0, MemorySeconds = 1 });

    private static Entity Target(TestApp t, Vector3 at, int team = 1) => t.World.CreateEntity(new Transform3D(at), new PerceptionSource(team));

    [Fact]
    public void Sight_covers_the_cone_and_range_only()
    {
        using var t = App();
        var guard = Guard(t, Vector3.Zero);
        var ahead = Target(t, new Vector3(0, 0, 5));
        var side = Target(t, new Vector3(5, 0, 0));     // 90° off a 120° cone
        var behind = Target(t, new Vector3(0, 0, -5));
        var far = Target(t, new Vector3(0, 0, 20));     // beyond 15
        var edge = Target(t, new Vector3(4, 0, 5));     // ~39° off: inside
        t.StepFixed(1);
        var known = t.Get<AIPerception>().GetKnownTargets(guard).ToArray().Select(k => k.Entity).ToList();
        Assert.Contains(ahead, known);
        Assert.Contains(edge, known);
        Assert.DoesNotContain(side, known);
        Assert.DoesNotContain(behind, known);
        Assert.DoesNotContain(far, known);
        // The primary target is the nearest visible one, written to the blackboard.
        var bb = t.Get<AIAgents>().GetBlackboard(guard);
        Assert.Equal(ahead, bb.GetEntity("target"));
        Assert.True(bb.GetBool("targetVisible"));
        Assert.Equal(new Vector3(0, 0, 5), bb.GetVector3("targetPosition"));
    }

    [Fact]
    public void Turning_the_agent_turns_its_cone()
    {
        using var t = App();
        var guard = Guard(t, Vector3.Zero);
        guard.Get<Transform3D>().Rotation = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0, 0); // +Z turns to +X
        var side = Target(t, new Vector3(5, 0, 0));
        t.StepFixed(1);
        Assert.Equal(side, t.Get<AIPerception>().GetKnownTargets(guard)[0].Entity);
    }

    [Fact]
    public void Line_of_sight_goes_through_the_game_hook()
    {
        using var t = App();
        var guard = Guard(t, Vector3.Zero);
        var hidden = Target(t, new Vector3(0, 0, 5));
        var calls = new List<(Vector3, Vector3, Entity)>();
        t.Get<AIPerception>().LineOfSight = (from, to, target) =>
        {
            calls.Add((from, to, target));
            return false; // a wall
        };
        t.StepFixed(1);
        Assert.Empty(t.Get<AIPerception>().GetKnownTargets(guard).ToArray());
        Assert.Equal((Vector3.Zero, new Vector3(0, 0, 5), hidden), Assert.Single(calls));
        t.Get<AIPerception>().LineOfSight = null;
        t.StepFixed(1);
        Assert.Single(t.Get<AIPerception>().GetKnownTargets(guard).ToArray());
    }

    [Fact]
    public void Memory_keeps_the_last_seen_position_then_decays()
    {
        using var t = App();
        var guard = Guard(t, Vector3.Zero);
        var target = Target(t, new Vector3(0, 0, 5));
        t.StepFixed(1);
        target.Get<Transform3D>().Position = new Vector3(0, 0, -5); // ducks behind
        t.StepFixed(1);
        var bb = t.Get<AIAgents>().GetBlackboard(guard);
        var k = t.Get<AIPerception>().GetKnownTargets(guard)[0];
        Assert.False(k.Visible);
        Assert.Equal(new Vector3(0, 0, 5), k.LastPosition);
        Assert.Equal(target, bb.GetEntity("target"));
        Assert.False(bb.GetBool("targetVisible"));
        t.StepFixed(70); // memory 1 s at 60 Hz
        Assert.Empty(t.Get<AIPerception>().GetKnownTargets(guard).ToArray());
        Assert.False(bb.IsSet("target"));
        Assert.False(bb.IsSet("targetPosition"));
    }

    [Fact]
    public void Noises_are_heard_within_radius_times_loudness()
    {
        using var t = App();
        var guard = Guard(t, Vector3.Zero);
        var thrower = Target(t, new Vector3(0, 0, -30)); // far behind, unseen
        var perception = t.Get<AIPerception>();
        perception.EmitNoise(new Vector3(0, 0, -15), loudness: 1f, thrower); // radius 10: too far
        t.StepFixed(1);
        Assert.Empty(perception.GetKnownTargets(guard).ToArray());
        perception.EmitNoise(new Vector3(0, 0, -15), loudness: 2f, thrower); // 20 reaches
        t.StepFixed(1);
        var k = Assert.Single(perception.GetKnownTargets(guard).ToArray());
        Assert.Equal(thrower, k.Entity);
        Assert.True(k.Heard);
        Assert.Equal(new Vector3(0, 0, -15), t.Get<AIAgents>().GetBlackboard(guard).GetVector3("noisePosition"));
        perception.EmitNoise(new Vector3(1, 0, 1)); // no source: only the noise key
        t.StepFixed(1);
        Assert.Equal(new Vector3(1, 0, 1), t.Get<AIAgents>().GetBlackboard(guard).GetVector3("noisePosition"));
    }

    [Fact]
    public void Team_filters_apply_to_sight_and_noises()
    {
        using var t = App();
        var guard = Guard(t, Vector3.Zero, team: 2);
        var friend = Target(t, new Vector3(0, 0, 5), team: 2);
        var foe = Target(t, new Vector3(1, 0, 5), team: 3);
        t.StepFixed(1);
        Assert.Equal(foe, Assert.Single(t.Get<AIPerception>().GetKnownTargets(guard).ToArray()).Entity);
        guard.Get<Perception>().Teams = PerceptionTeams.Same;
        t.Get<AIPerception>().Forget(guard);
        t.StepFixed(1);
        Assert.Equal(friend, Assert.Single(t.Get<AIPerception>().GetKnownTargets(guard).ToArray()).Entity);
        Assert.True(AIPerception.TeamPasses(PerceptionTeams.All, 1, 1));
        Assert.False(AIPerception.TeamPasses(PerceptionTeams.Others, 1, 1));
    }

    [Fact]
    public void Updates_are_budgeted_round_robin()
    {
        using var t = App(new PerceptionSettings { MaxUpdatesPerStep = 3 });
        var guards = Enumerable.Range(0, 10).Select(i => Guard(t, new Vector3(i * 3, 0, 0))).ToList();
        Target(t, new Vector3(0, 0, 5));
        t.StepFixed(1);
        Assert.Equal(3, t.Get<AIPerception>().UpdatedLastStep);
        t.StepFixed(3);
        Assert.All(guards, g => Assert.True(t.Get<AIAgents>().TryGetBlackboard(g, out _)));
    }

    [Fact]
    public void Many_sources_are_found_through_the_grid()
    {
        using var t = App(new PerceptionSettings { CellSize = 4 });
        var guard = Guard(t, Vector3.Zero);
        guard.Get<Perception>().SightAngle = 360;
        guard.Get<Perception>().SightRange = 6;
        var near = new List<Entity>();
        for (var x = -20; x <= 20; x += 2)
            for (var z = -20; z <= 20; z += 2)
            {
                var e = Target(t, new Vector3(x, 0, z));
                if (x * x + z * z <= 36) near.Add(e);
            }
        t.StepFixed(1);
        var known = t.Get<AIPerception>().GetKnownTargets(guard).ToArray();
        Assert.Equal(Math.Min(near.Count, 8), known.Length); // remembers at most MaxKnownTargets
        Assert.All(known, k => Assert.Contains(k.Entity, near));
    }
}

public class MoveToTests
{
    [Fact]
    public void Move_to_a_position_succeeds_on_arrival_and_stops_the_mover()
    {
        var keys = new[] { new BlackboardKeyDef("goal", BlackboardType.Vector3, "1, 0, 2") };
        var bt = Run(Tree("m", keys, new BtNode("m", BtNodeKind.Action) { Name = "MoveTo", Params = [new("Target", "goal"), new("Speed", "3")] }));
        var mover = new FakeMover();
        bt.Context.Mover = mover;
        Assert.Equal(BtStatus.Running, bt.Tick(0));
        Assert.Equal(BtStatus.Running, bt.Tick(1));
        Assert.Equal(BtStatus.Success, bt.Tick(2));
        Assert.All(mover.Destinations, d => Assert.Equal(new Vector3(1, 0, 2), d));
        Assert.Equal(1, mover.Stops);
    }

    [Fact]
    public void Move_fails_without_a_mover_a_key_or_a_way()
    {
        var keys = new[] { new BlackboardKeyDef("goal", BlackboardType.Vector3) };
        var tree = Tree("m", keys, new BtNode("m", BtNodeKind.Action) { Name = "MoveTo", Params = [new("Target", "goal")] });
        var bt = Run(tree);
        bt.Context.Blackboard.SetVector3("goal", Vector3.One);
        Assert.Equal(BtStatus.Failure, bt.Tick(0)); // no mover
        bt = Run(tree);
        bt.Context.Mover = new FakeMover();
        Assert.Equal(BtStatus.Failure, bt.Tick(0)); // key unset
        bt = Run(tree);
        bt.Context.Blackboard.SetVector3("goal", Vector3.One);
        var failing = new FakeMover { Fail = true };
        bt.Context.Mover = failing;
        Assert.Equal(BtStatus.Failure, bt.Tick(0));
        Assert.Equal(1, failing.Stops);
    }

    [Fact]
    public void An_aborted_move_stops_the_mover()
    {
        var keys = new[] { new BlackboardKeyDef("goal", BlackboardType.Vector3, "5,0,5") };
        var bt = Run(Tree("t", keys, new BtNode("t", BtNodeKind.TimeLimit, "m") { Seconds = 1 },
            new BtNode("m", BtNodeKind.Action) { Name = "MoveTo", Params = [new("Target", "goal")] }));
        var mover = new FakeMover { TicksToArrive = 1000 };
        bt.Context.Mover = mover;
        bt.Tick(0);
        Assert.Equal(BtStatus.Failure, bt.Tick(2));
        Assert.Equal(1, mover.Stops);
    }

    [Fact]
    public void An_entity_target_is_followed_once_it_moves_past_the_repath_distance()
    {
        using var t = TestApp.Create(a => a.AddPlugin(new AIPlugin()));
        var target = t.World.CreateEntity(new Transform3D(new Vector3(10, 0, 0)));
        var keys = new[] { new BlackboardKeyDef("prey", BlackboardType.Entity) };
        var bb = new Blackboard();
        var bt = Run(Tree("m", keys, new BtNode("m", BtNodeKind.Action) { Name = "MoveTo", Params = [new("Target", "prey"), new("RepathDistance", "1")] }), blackboard: bb);
        var mover = new FakeMover { TicksToArrive = 1000 };
        bt.Context.Mover = mover;
        bb.SetEntity("prey", target);
        bt.Tick(0);
        target.Get<Transform3D>().Position = new Vector3(10.5f, 0, 0); // within 1: keeps the old destination
        bt.Tick(1);
        target.Get<Transform3D>().Position = new Vector3(12, 0, 0);
        bt.Tick(2);
        Assert.Equal([new Vector3(10, 0, 0), new Vector3(10, 0, 0), new Vector3(12, 0, 0)], mover.Destinations);
        target.Delete();
        Assert.Equal(BtStatus.Failure, bt.Tick(3));
    }

    [Fact]
    public void Move_to_drives_a_nav_agent_through_the_bridge()
    {
        const string treeJson = """
            {
              "type": "yeti.behaviour-tree",
              "version": 1,
              "data": {
                "Root": "go",
                "Keys": [ { "Name": "goal", "Type": "Vector3" } ],
                "Nodes": [ { "Id": "go", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "goal" }, { "Name": "AcceptanceRadius", "Value": "4" } ] } ]
              }
            }
            """;
        var files = new MemoryFileProvider(Path.Combine(Path.GetTempPath(), "yeti-ai-nav", Guid.NewGuid().ToString("N")));
        files.Write("walk.bt.data.json", treeJson);
        using var t = TestApp.Create(new TestAppOptions { Files = files }, a =>
        {
            a.AddPlugin(new NavigationPlugin());
            a.AddPlugin(new AIPlugin());
            a.AddPlugin(new AINavigationPlugin());
        });
        Assert.IsType<NavAgentMover>(t.Get<AIAgents>().Mover);
        var grid = t.Get<NavGrid2D>();
        grid.Resize(20, 20, new Vector2(16, 16));
        var goal = grid.CellCenter(15, 12);
        var tree = t.Get<Yeti.Assets.DataAssets>().LoadNow<BehaviourTree>("walk.bt.data.json");
        var e = t.World.CreateEntity(new Transform2D(grid.CellCenter(2, 2)), new NavAgent(speed: 150, radius: 5) { MovesTransform = true },
            new BehaviourTreeRunner(tree) { RunOnce = true });
        t.Get<AIAgents>().GetBlackboard(e).SetVector3("goal", new Vector3(goal, 0));
        for (var i = 0; i < 600 && t.Get<AIAgents>().GetTree(e)?.Status != BtStatus.Success; i++) t.StepFixed(1);
        Assert.Equal(BtStatus.Success, t.Get<AIAgents>().GetTree(e)!.Status);
        Assert.True(Vector2.Distance(e.Get<Transform2D>().Position, goal) <= 4.5f);
        Assert.False(e.Get<NavAgent>().HasDestination); // stopped on exit
    }
}
