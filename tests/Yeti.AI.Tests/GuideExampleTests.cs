using System.Numerics;
using Yeti.AI.Navigation;
using Yeti.Assets;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.AI.Tests.Guide;

// ---------------------------------------------------------------- the code from docs/guides/ai.md, compiled

/// <summary>Picks a random patrol point into a Vector3 key.</summary>
public sealed class PickPatrolPoint : IBehaviourAction
{
    public BlackboardKeyRef Key;   // a key name in the asset; resolved to the agent's blackboard
    public float Radius = 10f;     // "Radius": "6" in the asset overrides it

    public BtStatus OnTick(AIContext context)
    {
        var angle = context.Random.NextFloat() * MathF.Tau;   // seeded per agent
        var home = context.Entity.WorldPosition();
        context.Blackboard.SetVector3(Key, home + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * Radius);
        return BtStatus.Success;
    }
}

/// <summary>Plays the attack and succeeds when its cooldown ends; cancels the swing if aborted.</summary>
public sealed class Attack : IBehaviourAction
{
    public float Duration = 0.8f;
    private double _until;

    public void OnEnter(AIContext context) => _until = context.Time + Duration;

    public BtStatus OnTick(AIContext context) => context.Time >= _until ? BtStatus.Success : BtStatus.Running;

    public void OnExit(AIContext context, ExitReason reason)
    {
        if (reason == ExitReason.Aborted) { /* stop the swing, drop the hitbox */ }
    }
}

/// <summary>A condition: whether the agent has ammo left.</summary>
public sealed class HasAmmo : ICondition
{
    public int AtLeast = 1;
    public bool Evaluate(AIContext context) => context.Entity.Get<Ammo>().Count >= AtLeast;
}

public struct Ammo : IComponent { public int Count; }

/// <summary>The agent's health as a fraction, 0..1.</summary>
public sealed class HealthFraction : IUtilityInput
{
    public float Evaluate(AIContext context)
    {
        var health = context.Entity.Get<Health>();
        return health.Max > 0 ? health.Current / health.Max : 0f;
    }
}

public struct Health : IComponent { public float Current, Max; }

/// <summary>Flies straight at the destination.</summary>
public sealed class FlyingMover : IMover
{
    public MoveStatus Move(Entity agent, in MoveRequest request)
    {
        ref var t = ref agent.Get<Transform3D>();
        var to = request.Destination - t.Position;
        if (to.Length() <= request.AcceptanceRadius) return MoveStatus.Arrived;
        t.Position += Vector3.Normalize(to) * MathF.Min(to.Length(), (request.Speed > 0 ? request.Speed : 5f) / 60f);
        return MoveStatus.Moving;
    }

    public void Stop(Entity agent) { }
}

public sealed class Flee : IBehaviourAction
{
    public BtStatus OnTick(AIContext context) => BtStatus.Running;
}

public sealed class Idle : IBehaviourAction
{
    public BtStatus OnTick(AIContext context) => BtStatus.Running;
}

/// <summary>The guide's snippets and JSON, run so the guide stays correct.</summary>
public class GuideExampleTests
{
    private const uint CharacterCategory = 2;

    private const string GuardJson = """
        {
          "type": "yeti.behaviour-tree",
          "version": 1,
          "data": {
            "Root": "root",
            "Keys": [
              { "Name": "target", "Type": "Entity" },
              { "Name": "targetVisible", "Type": "Bool" },
              { "Name": "patrolPoint", "Type": "Vector3" }
            ],
            "Nodes": [
              { "Id": "root", "Kind": "Selector", "Children": [ "seen", "patrol" ] },
              { "Id": "seen", "Kind": "BlackboardCondition", "Key": "targetVisible", "Abort": "Both", "Children": [ "chase" ] },
              { "Id": "chase", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "target" }, { "Name": "Speed", "Value": "4" } ] },
              { "Id": "patrol", "Kind": "Sequence", "Children": [ "pick", "walk", "rest" ] },
              { "Id": "pick", "Kind": "Action", "Name": "PickPatrolPoint", "Params": [ { "Name": "Key", "Value": "patrolPoint" } ] },
              { "Id": "walk", "Kind": "Action", "Name": "MoveTo", "Params": [ { "Name": "Target", "Value": "patrolPoint" } ] },
              { "Id": "rest", "Kind": "Wait", "Seconds": 2, "RandomDeviation": 1 }
            ]
          }
        }
        """;

    private const string BrainJson = """
        {
          "type": "yeti.utility-brain",
          "version": 1,
          "data": {
            "Options": [
              { "Name": "flee", "Action": "Flee",
                "Considerations": [
                  { "Input": "Health", "Curve": { "Type": "Linear", "Slope": -1, "Exponent": 1, "YShift": 1 } },
                  { "Key": "threat", "Max": 10, "Curve": { "Type": "Logistic", "Slope": 12, "Exponent": 1, "XShift": 0.5 } } ] },
              { "Name": "work", "Weight": 0.6, "Tree": "ai/work.bt.data.json" },
              { "Name": "idle", "Weight": 0.1, "Action": "Idle" }
            ],
            "Selection": "Best",
            "Momentum": 0.25,
            "MinCommitSeconds": 1,
            "WeightedThreshold": 0.5
          }
        }
        """;

    private static void Setup(App app)
    {
        app.AddPlugin(new Physics3DPlugin());
        app.AddPlugin(new NavigationPlugin());         // if you use navigation
        app.AddPlugin(new AIPlugin(new AIConfig
        {
            TreeTickRate = 10,                         // trees tick 10 times a second (0, the default: every fixed step)
        }));
        app.AddPlugin(new AINavigationPlugin());       // MoveTo drives NavAgents

        var behaviours = app.Resources.Get<BehaviourRegistry>();
        behaviours.RegisterAction<PickPatrolPoint>("PickPatrolPoint");
        behaviours.RegisterCondition<HasAmmo>("HasAmmo");
        behaviours.RegisterInput<HealthFraction>("Health");
        behaviours.RegisterAction<Flee>("Flee");
        behaviours.RegisterAction<Idle>("Idle");

        var physics = app.Resources.Get<PhysicsWorld3D>();
        app.Resources.Get<AIPerception>().LineOfSight = (from, to, target) =>
            !physics.Raycast(from, to - from, Vector3.Distance(from, to), ~CharacterCategory, out _);
    }

    [Fact]
    public void The_guide_s_setup_assets_and_behaviours_work()
    {
        var files = new MemoryFileProvider(Path.Combine(Path.GetTempPath(), "yeti-ai-guide", Guid.NewGuid().ToString("N")));
        files.Write("ai/guard.bt.data.json", GuardJson);
        files.Write("ai/work.bt.data.json", GuardJson.Replace("\"Root\": \"root\"", "\"Root\": \"rest\""));
        files.Write("ai/villager.utility.data.json", BrainJson);
        using var t = TestApp.Create(new TestAppOptions { Files = files }, Setup);
        var app = t.App;
        var world = t.World;
        var spawn = new Vector3(2, 0, 2);

        var tree = app.Resources.Get<DataAssets>().LoadNow<BehaviourTree>("ai/guard.bt.data.json");
        var guard = world.CreateEntity(new Transform3D(spawn), new NavAgent(), new Perception(), new BehaviourTreeRunner(tree));
        Assert.Empty(t.Get<DataAssets>().Get(tree).Validate(t.Get<BehaviourRegistry>()));

        var player = world.CreateEntity(new Transform3D(new Vector3(2, 0, 30)));
        var sentry = world.CreateEntity(new Transform3D(spawn), new Perception
        {
            SightRange = 15, SightAngle = 110, EyeOffset = new Vector3(0, 1.6f, 0),
            HearingRadius = 12, Team = 1, MemorySeconds = 6,
        });
        player.Add(new PerceptionSource(team: 0, offset: new Vector3(0, 1.2f, 0)));
        var muzzle = player.Get<Transform3D>().Position;
        // A gunshot: heard within each agent's hearing radius × 3.
        app.Resources.Get<AIPerception>().EmitNoise(muzzle, loudness: 3f, source: player, team: 0);

        var agents = app.Resources.Get<AIAgents>();
        var bb = agents.GetBlackboard(guard);
        bb.SetVector3("home", spawn);            // by name: adds the key if missing
        var alert = bb.Find("alert");            // or by index, no lookup
        if (alert >= 0 && bb.GetBool(alert)) { /* ... */ }

        t.StepFixed(30);
        Assert.True(agents.GetTree(guard)!.IsValid);
        Assert.True(bb.IsSet("patrolPoint"));    // PickPatrolPoint ran
        // The team-1 sentry heard the gunshot (28 m away, radius 12 × 3); the guard is on the shooter's team 0, so it didn't.
        Assert.Equal(player, agents.GetBlackboard(sentry).GetEntity("target"));
        Assert.False(bb.IsSet("target"));

        var brain = t.Get<DataAssets>().LoadNow<UtilityBrain>("ai/villager.utility.data.json");
        var loaded = t.Get<DataAssets>().Get(brain);
        Assert.Empty(loaded.Validate(t.Get<BehaviourRegistry>()));
        Assert.True(loaded.Options![1].Tree.IsValid);   // the tree path loaded with the brain
        Assert.Equal(1f, loaded.Options[0].Considerations![1].Min + 1); // Min defaulted to 0
        var villager = world.CreateEntity(new Health { Current = 1, Max = 10 }, new UtilityBrainRunner(brain));
        agents.GetBlackboard(villager).SetFloat("threat", 9f);
        t.StepFixed(12);
        Assert.Equal("flee", agents.GetBrain(villager)!.CurrentName);
        agents.GetBlackboard(villager).SetFloat("threat", 0f);
        villager.Get<Health>().Current = 10;
        t.StepFixed(80);
        Assert.Equal("work", agents.GetBrain(villager)!.CurrentName);
        Assert.NotNull(agents.GetBrain(villager)!.GetTree(1));

        app.Resources.Get<AIAgents>().Mover = new FlyingMover();
        Assert.IsType<FlyingMover>(agents.Mover);
    }

    [Fact]
    public void Guide_actions_and_conditions_behave_as_described()
    {
        using var t = TestApp.Create(a => a.AddPlugin(new AIPlugin()));
        var e = t.World.CreateEntity(new Transform3D(new Vector3(1, 0, 1)), new Ammo { Count = 2 });
        var context = new AIContext(e, new Blackboard(), 3);
        Assert.True(new HasAmmo { AtLeast = 2 }.Evaluate(context));
        Assert.False(new HasAmmo { AtLeast = 3 }.Evaluate(context));
        var pick = new PickPatrolPoint { Key = new BlackboardKeyRef("p", context.Blackboard.Add("p", BlackboardType.Vector3)), Radius = 6 };
        pick.OnTick(context);
        Assert.Equal(6f, Vector3.Distance(context.Blackboard.GetVector3("p"), new Vector3(1, 0, 1)), 3);
        var attack = new Attack();
        attack.OnEnter(context);
        Assert.Equal(BtStatus.Running, attack.OnTick(context));
        var flyer = t.World.CreateEntity(new Transform3D());
        var mover = new FlyingMover();
        var request = new MoveRequest { Destination = new Vector3(0, 0, 1), AcceptanceRadius = 0.1f, Speed = 60 };
        Assert.Equal(MoveStatus.Moving, mover.Move(flyer, request));
        Assert.Equal(MoveStatus.Arrived, mover.Move(flyer, request));
    }
}
