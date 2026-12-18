using System.Numerics;
using Yeti;
using Yeti.AI;
using Yeti.Animation;
using Yeti.Combat;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Forest;

/// <summary>
/// A game action for the enemies' tree (<c>enemy.bt.data.json</c>): writes the next point of the enemy's patrol route
/// (<see cref="ForestLayout.PatrolRoutes"/>, on the terrain) into the Vector3 key <see cref="Key"/>, in order, looping.
/// The route is the <see cref="PatrolRoute"/> on the enemy's linked instance (a per-instance value on the link root).
/// Each enemy has its own instance, so <c>_next</c> is per enemy. Always succeeds.
/// </summary>
public sealed class NextWaypoint : IBehaviourAction
{
    /// <summary>Where the point goes.</summary>
    public BlackboardKeyRef Key;

    private int _next;

    /// <inheritdoc />
    public BtStatus OnTick(AIContext context)
    {
        Placement.InstanceOf<PatrolRoute>(context.Entity, out var patrol); // none: route 0
        var route = ForestLayout.PatrolRoutes[Math.Clamp(patrol.Index, 0, ForestLayout.PatrolRoutes.Length - 1)];
        var p = route[_next++ % route.Length];
        var point = new Vector3(p.X, 0, p.Y);
        if (context.Resources?.Get<TerrainQueries>() is { } terrains && terrains.SampleHeight(point, out var ground)) point.Y = ground;
        context.Blackboard.SetVector3(Key, point);
        return BtStatus.Success;
    }
}

/// <summary>
/// A game action: turns to the target (Entity key <see cref="Target"/>) and punches, running for
/// <see cref="Duration"/> seconds. The swing itself is the animation graph's (the <c>attack</c> trigger), and the fist
/// hitbox's window comes from the clip's events (or its timing on a server). Aborted mid-swing, the fist goes off.
/// </summary>
public sealed class Punch : IBehaviourAction
{
    /// <summary>The Entity key of what to punch.</summary>
    public BlackboardKeyRef Target;

    /// <summary>Seconds the punch takes, recovery included.</summary>
    public float Duration = 1.1f;

    private double _until;

    /// <inheritdoc />
    public void OnEnter(AIContext context)
    {
        _until = context.Time + Duration;
        var self = context.Entity;
        if (context.Blackboard.IsSet(Target.Index) && context.Blackboard.GetEntity(Target) is { IsAlive: true } target)
        {
            var to = target.WorldPosition() - self.WorldPosition();
            if (to.X * to.X + to.Z * to.Z > 1e-4f)
                self.Get<Transform3D>().Rotation = Placement.LocalYaw(self, MathF.Atan2(to.X, to.Z));
        }
        self.Get<Enemy>().AttackLeft = Duration;
        self.SetAnimationTrigger("attack");
        if (context.Resources?.TryGet<AttackTiming>(out var timing) == true) timing.Start(self);
    }

    /// <inheritdoc />
    public BtStatus OnTick(AIContext context) => context.Time >= _until ? BtStatus.Success : BtStatus.Running;

    /// <inheritdoc />
    public void OnExit(AIContext context, ExitReason reason)
    {
        if (reason != ExitReason.Aborted || context.Resources == null) return;
        var hitboxes = context.Resources.Get<Hitboxes>();
        var fist = hitboxes.Find(context.Entity, PlayerSystem.Fist);
        if (fist.IsAlive) hitboxes.Deactivate(fist);
        if (context.Entity.Has<Enemy>()) context.Entity.Get<Enemy>().AttackLeft = 0f;
    }
}

/// <summary>
/// Moves each enemy's character controller by what its navigation agent wants (the agent only steers; <c>MoveTo</c>
/// in the tree sets where to), plus gravity. It stands still while punching and once defeated. Writes the animation
/// graph's <c>speed</c> and <c>grounded</c>. After the physics step, like the player.
/// </summary>
public sealed class EnemyMoveSystem(PhysicsWorld3D physics, Hitboxes hitboxes) : QuerySystem<Transform3D, NavAgent, Enemy>
{
    /// <summary>Gravity on the enemies, m/s².</summary>
    public const float Gravity = 20f;

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref readonly var agent = ref chunk.Span2[i];
                ref var enemy = ref chunk.Span3[i];
                var defeated = entity.HasTag<Defeated>();
                var wasAttacking = enemy.AttackLeft > 0f;
                enemy.AttackLeft = MathF.Max(0f, enemy.AttackLeft - Delta);
                if (wasAttacking && enemy.AttackLeft <= 0f && hitboxes.Find(entity, PlayerSystem.Fist) is { IsAlive: true } fist) hitboxes.Deactivate(fist);
                if (defeated) continue; // the client's ragdoll owns the body now
                entity.TryGet<CharacterControllerState3D>(out var state);
                enemy.FallSpeed = state.IsGrounded ? 0f : MathF.Min(enemy.FallSpeed + Gravity * Delta, 30f);
                var walk = enemy.AttackLeft > 0f ? Vector3.Zero : agent.DesiredVelocity with { Y = 0 };
                physics.Move(entity, (walk with { Y = -enemy.FallSpeed }) * Delta);
                if (enemy.AttackLeft <= 0f && walk.LengthSquared() > 0.01f)
                    chunk.Span1[i].Rotation = Placement.LocalYaw(entity, agent.Facing); // Facing is a world yaw
                entity.TryGet<CharacterControllerState3D>(out state);
                ref var anim = ref entity.Get<AnimationParameters>();
                anim.SetFloat("speed", walk.Length());
                anim.SetBool("grounded", state.IsGrounded);
            }
    }
}
