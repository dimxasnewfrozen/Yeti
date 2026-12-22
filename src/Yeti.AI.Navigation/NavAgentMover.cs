using System.Numerics;
using Yeti.Navigation;
using Yeti.Transforms;

namespace Yeti.AI.Navigation;

/// <summary>
/// An <see cref="IMover"/> over <see cref="NavAgent"/>: <see cref="Move"/> sets the agent's destination (and speed),
/// and reports arrival or failure from the agent's status. The agent only steers; moving the entity by its
/// <see cref="NavAgent.DesiredVelocity"/> stays your mover system's job (or <see cref="NavAgent.MovesTransform"/>).
/// </summary>
/// <remarks>
/// <para>Arrived: within the request's acceptance radius (on 3D agents measured flat, X and Z, since the navmesh sits
/// under the feet; on 2D agents X and Y), or the agent reports <see cref="NavAgentStatus.Arrived"/> on a complete path.
/// Failed: no <see cref="NavAgent"/>, a partial path that has arrived as close as it can, or
/// <see cref="NavAgentStatus.PathFailed"/> while <see cref="FailWithoutNavMesh"/> is on or the navmesh is ready.</para>
/// </remarks>
public sealed class NavAgentMover : IMover
{
    private readonly NavMesh3D? _mesh;

    /// <summary>A mover; <paramref name="mesh"/> tells "no navmesh yet" apart from "no path".</summary>
    public NavAgentMover(NavMesh3D? mesh = null) => _mesh = mesh;

    /// <summary>
    /// Whether a path that fails before the 3D navmesh is ready fails the move. False by default: the move waits for the
    /// navmesh (a bake running in the background).
    /// </summary>
    public bool FailWithoutNavMesh { get; set; }

    /// <summary>A destination closer than this to the agent's current one doesn't re-plan, in world units. 0.05 by default.</summary>
    public float DestinationTolerance { get; set; } = 0.05f;

    /// <inheritdoc />
    public MoveStatus Move(Entity agent, in MoveRequest request)
    {
        if (!agent.IsAlive || !agent.Has<NavAgent>()) return MoveStatus.Failed;
        ref var nav = ref agent.Get<NavAgent>();
        var is2D = agent.Has<Transform2D>();
        var at = agent.WorldPosition();
        var offset = request.Destination - at;
        var flat = is2D ? new Vector2(offset.X, offset.Y) : new Vector2(offset.X, offset.Z);
        if (flat.LengthSquared() <= request.AcceptanceRadius * request.AcceptanceRadius)
        {
            nav.Stop();
            return MoveStatus.Arrived;
        }
        if (request.Speed > 0) nav.Speed = request.Speed;
        if (!nav.HasDestination || Vector3.DistanceSquared(nav.Destination, request.Destination) > DestinationTolerance * DestinationTolerance)
        {
            nav.SetDestination(request.Destination);
            return MoveStatus.Moving; // the status below still describes the old destination
        }
        if (nav.Is(NavAgentStatus.PathFailed))
            return FailWithoutNavMesh || is2D || _mesh == null || _mesh.IsReady ? MoveStatus.Failed : MoveStatus.Moving;
        if (nav.Is(NavAgentStatus.Arrived))
            return nav.Is(NavAgentStatus.PartialPath) ? MoveStatus.Failed : MoveStatus.Arrived;
        return MoveStatus.Moving;
    }

    /// <inheritdoc />
    public void Stop(Entity agent)
    {
        if (agent.IsAlive && agent.Has<NavAgent>()) agent.Get<NavAgent>().Stop();
    }
}

/// <summary>
/// Makes <see cref="MoveTo"/> drive <see cref="NavAgent"/>s: sets <see cref="AIAgents.Mover"/> to a
/// <see cref="NavAgentMover"/>. Add it after <see cref="AIPlugin"/> and <c>NavigationPlugin</c>.
/// </summary>
public sealed class AINavigationPlugin : IPlugin
{
    private readonly Action<NavAgentMover>? _configure;

    /// <summary>Creates the plugin with the mover's default settings.</summary>
    public AINavigationPlugin() : this(null) { }

    /// <summary>Creates the plugin; <paramref name="configure"/> can change the mover's settings.</summary>
    public AINavigationPlugin(Action<NavAgentMover>? configure = null) => _configure = configure;

    /// <inheritdoc />
    public void Build(App app)
    {
        var agents = app.Resources.Require<AIAgents>(nameof(AINavigationPlugin), "add AIPlugin before AINavigationPlugin");
        app.Resources.TryGet<NavMesh3D>(out var mesh);
        var mover = new NavAgentMover(mesh);
        _configure?.Invoke(mover);
        agents.Mover = mover;
    }
}
