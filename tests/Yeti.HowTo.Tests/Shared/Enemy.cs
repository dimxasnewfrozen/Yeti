using System.Numerics;
using Yeti;
using Yeti.AI;
using Yeti.AI.Navigation;
using Yeti.Navigation;
using Yeti.Navigation.Physics3D;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Transforms;

namespace MyGame;

/// <summary>Marks an enemy, and holds its falling speed.</summary>
public struct Enemy : IComponent
{
    [Transient] public float FallSpeed;
}

/// <summary>A tree action: picks a random reachable point around where the enemy started.</summary>
public sealed class PickPatrolPoint : IBehaviourAction
{
    public BlackboardKeyRef Key = default; // set from the tree's Params, by name
    public float Radius = 6f;
    private Vector3? _home;

    public BtStatus OnTick(AIContext context)
    {
        _home ??= context.Entity.WorldPosition();
        var angle = context.Random.NextFloat() * MathF.Tau; // seeded per agent
        var point = _home.Value + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * Radius;
        if (!context.Get<NavMesh3D>().SamplePosition(point, 2f, out point)) return BtStatus.Failure;
        context.Blackboard.SetVector3(Key, point);
        return BtStatus.Success;
    }
}

/// <summary>The agent only says which way it wants to go; this moves the character there, with gravity.</summary>
public sealed class EnemyMoveSystem(PhysicsWorld3D physics) : QuerySystem<Transform3D, NavAgent, Enemy>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref readonly var agent = ref chunk.Span2[i];
                ref var fall = ref chunk.Span3[i].FallSpeed;
                fall = entity.TryGet<CharacterControllerState3D>(out var state) && state.IsGrounded ? 0f : fall + 20f * Delta;
                physics.Move(entity, (agent.DesiredVelocity with { Y = -fall }) * Delta);
                chunk.Span1[i].Rotation = Quaternion.CreateFromYawPitchRoll(agent.Facing, 0, 0);
            }
    }
}

/// <summary>Bakes the navmesh in the background each time a level has loaded and its colliders exist.</summary>
public sealed class BakeNavMeshSystem : GameSystem
{
    private long _bakeAt = long.MaxValue;

    protected override void OnUpdate()
    {
        foreach (ref readonly var e in Resources.Get<SceneManager>().Events)
            if (e.Kind == SceneEventKind.Loaded) _bakeAt = App.Time.FixedTick + 5; // a few steps, so physics has made the bodies
        if (App.Time.FixedTick < _bakeAt) return;
        _bakeAt = long.MaxValue;
        Resources.Get<NavMesh3D>().BakeAsync();
    }
}

/// <summary>Add it in MyGamePlugin.Build, after PlayerPlugin.</summary>
public sealed class EnemyPlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddPlugin(new NavigationPlugin(new NavigationConfig
        {
            NavMesh = new NavMeshSettings { AgentRadius = 0.4f, AgentHeight = 1.8f, AgentMaxClimb = 0.3f },
        }));
        app.AddPlugin(new NavigationPhysics3DPlugin()); // bakes the navmesh from the static colliders
        app.AddPlugin(new AIPlugin());
        app.AddPlugin(new AINavigationPlugin());        // MoveTo drives the NavAgent
        app.Resources.Get<BehaviourRegistry>().RegisterAction<PickPatrolPoint>("PickPatrolPoint");

        // Walls block the view. Characters don't: the ray would stop at the player's own collider.
        var physics = app.Resources.Get<PhysicsWorld3D>();
        app.Resources.Get<AIPerception>().LineOfSight = (from, to, target) =>
            !physics.Raycast(from, to - from, Vector3.Distance(from, to), ~PlayerControls.CharacterCategory, out _);

        app.AddSystem(Phase.PreUpdate, new BakeNavMeshSystem());
        app.AddSystem(Phase.FixedUpdate, new EnemyMoveSystem(physics));
    }
}
