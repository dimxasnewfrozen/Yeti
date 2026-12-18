using System.Numerics;
using Yeti.Transforms;

namespace Yeti.AI;

/// <summary>What an <see cref="IMover"/> reports for a move.</summary>
public enum MoveStatus
{
    /// <summary>On the way (or waiting for a path).</summary>
    Moving,

    /// <summary>Within the acceptance radius of the destination.</summary>
    Arrived,

    /// <summary>The destination can't be reached (no path, off the navmesh, no mover component).</summary>
    Failed,
}

/// <summary>One move an <see cref="IMover"/> is asked for.</summary>
public struct MoveRequest
{
    /// <summary>Where to go, in world space.</summary>
    public Vector3 Destination;

    /// <summary>How close counts as arrived.</summary>
    public float AcceptanceRadius;

    /// <summary>The speed to move at; 0 keeps the mover's own.</summary>
    public float Speed;
}

/// <summary>
/// How AI moves an agent: the seam between <see cref="MoveTo"/> and whatever moves things in the game. Yeti.AI doesn't
/// know about navigation; the optional <c>Yeti.AI.Navigation</c> bridge implements this with a <c>NavAgent</c>, and a
/// game can supply its own (a flying mover, a grid mover, a test double). Set it as <see cref="AIAgents.Mover"/>.
/// </summary>
public interface IMover
{
    /// <summary>
    /// Moves <paramref name="agent"/> toward the request's destination (called every tick while a move runs, with the
    /// same or an updated destination) and reports progress. Called in <see cref="Phase.FixedUpdate"/>.
    /// </summary>
    MoveStatus Move(Entity agent, in MoveRequest request);

    /// <summary>Stops <paramref name="agent"/> (the move finished or was aborted).</summary>
    void Stop(Entity agent);
}

/// <summary>
/// The built-in action that moves the agent to a blackboard position or entity through <see cref="AIContext.Mover"/>
/// (registered as <c>"MoveTo"</c>). Succeeds on arrival; fails when the key is unset, the target entity is gone, there
/// is no mover, or the mover fails. Stops the mover when it exits for any reason.
/// </summary>
public sealed class MoveTo : IBehaviourAction
{
    /// <summary>The destination: a Vector3 key, or an Entity key (followed as it moves).</summary>
    public BlackboardKeyRef Target;

    /// <summary>How close counts as arrived, in world units. Defaults to 0.5.</summary>
    public float AcceptanceRadius = 0.5f;

    /// <summary>The speed to move at; 0 (the default) keeps the mover's.</summary>
    public float Speed;

    /// <summary>An entity target must move this far before the destination is updated, in world units. Defaults to 0.5.</summary>
    public float RepathDistance = 0.5f;

    private Vector3 _destination;
    private bool _hasDestination;

    /// <inheritdoc />
    public void OnEnter(AIContext context) => _hasDestination = false;

    /// <inheritdoc />
    public BtStatus OnTick(AIContext context)
    {
        if (context.Mover is not { } mover || !Target.IsValid || !context.Blackboard.IsSet(Target.Index)) return BtStatus.Failure;
        Vector3 goal;
        switch (context.Blackboard.TypeOf(Target.Index))
        {
            case BlackboardType.Vector3:
                goal = context.Blackboard.GetVector3(Target.Index);
                break;
            case BlackboardType.Entity:
                var target = context.Blackboard.GetEntity(Target.Index);
                if (!target.IsAlive) return BtStatus.Failure;
                goal = target.WorldPosition();
                break;
            default:
                return BtStatus.Failure;
        }
        if (!_hasDestination || Vector3.DistanceSquared(goal, _destination) > RepathDistance * RepathDistance)
        {
            _destination = goal;
            _hasDestination = true;
        }
        var request = new MoveRequest { Destination = _destination, AcceptanceRadius = AcceptanceRadius, Speed = Speed };
        return mover.Move(context.Entity, request) switch
        {
            MoveStatus.Arrived => BtStatus.Success,
            MoveStatus.Failed => BtStatus.Failure,
            _ => BtStatus.Running,
        };
    }

    /// <inheritdoc />
    public void OnExit(AIContext context, ExitReason reason) => context.Mover?.Stop(context.Entity);
}
