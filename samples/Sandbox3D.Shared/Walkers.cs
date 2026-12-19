using System.Numerics;
using Yeti;
using Yeti.Animation;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Transforms;

namespace Sandbox3D;

/// <summary>
/// A walking robot: a <see cref="NavAgent"/> that steers, a <see cref="CharacterController3D"/> that moves, and this
/// little bit of AI state (<see cref="WalkerBrainSystem"/> patrols, <see cref="Walkers.Send"/> gives orders).
/// </summary>
public struct Walker : IComponent
{
    /// <summary>Seconds to wait at the current destination before patrolling on.</summary>
    public float Wait;

    /// <summary>The walker's own vertical speed (gravity), m/s.</summary>
    public float FallSpeed;

    /// <summary>Whether the current destination is an order (it runs there) rather than a patrol point.</summary>
    public bool Ordered;
}

/// <summary>The walking robots: spawning them, the patrol points, and sending them somewhere.</summary>
public static class Walkers
{
    /// <summary>How many walkers spawn.</summary>
    public const int Count = 8;

    /// <summary>
    /// The fixed step the walkers start patrolling on (2 s at 60 Hz), on client and server alike, however long the
    /// navmesh takes to bake or load: their seeded choices then line up step for step on both sides (rule 9).
    /// </summary>
    public const long PatrolStartTick = 120;
    /// <summary>Patrol and ordered walking speeds and gravity (meters per second), and the walker capsule's radius and height (meters).</summary>
    public const float PatrolSpeed = 1.6f, OrderSpeed = 4f, Gravity = 20f, Radius = 0.35f, Height = 1.5f;

    /// <summary>
    /// Where walkers patrol: around the sandbox, up the ramp to the deck, down the steps, and the one-way drop off the
    /// deck's far side (an off-mesh link).
    /// </summary>
    public static readonly Vector3[] PatrolPoints =
    [
        new(11f, 0f, 10f), new(11f, 0f, -9f), new(0f, 0f, 11f), new(-11f, Course.DeckHeight, 3f), new(-6f, 0f, -9f),
        new(-14f, 0f, 8f), new(4f, 0f, -11f), new(-11f, 0f, -3f),
    ];

    /// <summary>Spawns the walkers in two rows on the right of the sandbox.</summary>
    public static void Spawn(World world)
    {
        for (var i = 0; i < Count; i++)
        {
            var at = new Vector3(10f + i % 2 * 1.5f, 0f, -2f + i / 2 * 2f);
            world.CreateEntity(
                new Transform3D(at, Quaternion.CreateFromYawPitchRoll(-MathF.PI / 2, 0, 0), new Vector3(SandboxPlugin.WalkerScale)),
                CharacterController3D.Capsule(Radius, Height) with { Offset = new Vector3(0, Height / 2, 0), Category = SandboxPlugin.CharacterCategory },
                new NavAgent { Speed = PatrolSpeed, Acceleration = 10f, Radius = Radius + 0.05f, Height = Height, StoppingDistance = 0.3f },
                new Walker { Wait = 1f + i * 0.4f },
                new AnimationParameters()).EnableInterpolation();
        }
    }

    /// <summary>
    /// Sends the walkers within <paramref name="radius"/> of <paramref name="point"/> (or the nearest one, if none is)
    /// running there, spread around it so they don't all fight for one spot. Returns how many were sent.
    /// </summary>
    public static int Send(World world, NavMesh3D mesh, Vector3 point, float radius)
    {
        var sent = 0;
        var nearest = default(Entity);
        var nearestDistance = float.MaxValue;
        foreach (var chunk in world.Query<Transform3D, NavAgent, Walker>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var distance = Vector3.Distance(chunk.Span1[i].Position, point);
                if (distance < nearestDistance) (nearest, nearestDistance) = (chunk.Entities[i], distance);
                if (distance > radius) continue;
                Order(mesh, ref chunk.Span2[i], ref chunk.Span3[i], point, sent++);
            }
        if (sent == 0 && nearest.IsAlive)
        {
            Order(mesh, ref nearest.Get<NavAgent>(), ref nearest.Get<Walker>(), point, 0);
            sent = 1;
        }
        return sent;
    }

    private static void Order(NavMesh3D mesh, ref NavAgent agent, ref Walker walker, Vector3 point, int slot)
    {
        // Slot 0 goes to the point itself, the others to a ring around it, kept on the navmesh.
        var angle = slot * 2.4f; // the golden angle, roughly: an even spread for any count
        var spot = slot == 0 ? point : point + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * (0.9f + 0.25f * slot);
        if (mesh.IsReady && mesh.SamplePosition(spot, 1.5f, out var onMesh)) spot = onMesh;
        agent.Speed = OrderSpeed;
        agent.SetDestination(spot);
        walker.Ordered = true;
        walker.Wait = 3f;
    }
}

/// <summary>
/// The walkers' "AI", which is game code, not navigation's (D-057): once a walker has arrived and waited, it picks a
/// patrol point (seeded, so client and server agree). Runs before the navigation system, which plans the path the same
/// step. It starts on a fixed step (<see cref="Walkers.PatrolStartTick"/>), not when the navmesh happens to be ready,
/// because a background bake finishes at a different step on each machine. A walker given a patrol point before the
/// navmesh is there waits for it (its path fails until then, which doesn't count as giving up), then walks there.
/// </summary>
public sealed class WalkerBrainSystem(NavMesh3D mesh, Random rng) : QuerySystem<NavAgent, Walker>
{
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        if (App.Time.FixedTick < Walkers.PatrolStartTick) return;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var agent = ref chunk.Span1[i];
                ref var walker = ref chunk.Span2[i];
                var idle = !agent.HasDestination || agent.Is(NavAgentStatus.Arrived) || agent.Is(NavAgentStatus.PathFailed) && mesh.IsReady;
                if (!idle) continue;
                walker.Wait -= Delta;
                if (walker.Wait > 0) continue;
                agent.Speed = Walkers.PatrolSpeed;
                agent.SetDestination(Walkers.PatrolPoints[rng.Next(Walkers.PatrolPoints.Length)]);
                walker.Ordered = false;
                walker.Wait = 1.5f + rng.NextSingle() * 3f;
            }
    }
}

/// <summary>
/// Moves each walker by its agent's <see cref="NavAgent.DesiredVelocity"/> through its character controller (adding
/// gravity, since the agent's velocity is flat), turns it to the agent's <see cref="NavAgent.Facing"/>, and sets the
/// <c>speed</c> and <c>grounded</c> animation parameters from the desired velocity and the controller. After the
/// physics step, like the hero.
/// </summary>
public sealed class WalkerMoveSystem(PhysicsWorld3D physics) : QuerySystem<Transform3D, NavAgent, Walker>
{
    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                ref readonly var agent = ref chunk.Span2[i];
                ref var walker = ref chunk.Span3[i];
                entity.TryGet<CharacterControllerState3D>(out var state);
                walker.FallSpeed = state.IsGrounded ? 0f : MathF.Min(walker.FallSpeed + Walkers.Gravity * Delta, 25f);
                var velocity = agent.DesiredVelocity with { Y = -walker.FallSpeed };
                physics.Move(entity, velocity * Delta);
                chunk.Span1[i].Rotation = Quaternion.CreateFromYawPitchRoll(agent.Facing, 0, 0);

                entity.TryGet<CharacterControllerState3D>(out state);
                ref var anim = ref entity.Get<AnimationParameters>();
                anim.SetFloat("speed", (agent.DesiredVelocity with { Y = 0 }).Length());
                anim.SetBool("grounded", state.IsGrounded);
            }
    }
}
