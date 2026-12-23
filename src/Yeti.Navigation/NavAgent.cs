using System.Numerics;

namespace Yeti.Navigation;

/// <summary>What a <see cref="NavAgent"/> is doing.</summary>
[Flags]
public enum NavAgentStatus
{
    /// <summary>No destination.</summary>
    None = 0,

    /// <summary>The agent has a path and is following it.</summary>
    HasPath = 1,

    /// <summary>A path was requested and is waiting for its turn (see <see cref="NavigationConfig.MaxPathRequestsPerStep"/>).</summary>
    PathPending = 2,

    /// <summary>The agent is within <see cref="NavAgent.StoppingDistance"/> of the end of its path.</summary>
    Arrived = 4,

    /// <summary>No path: the agent or its destination is off the navmesh or grid, or there is no navmesh yet.</summary>
    PathFailed = 8,

    /// <summary>The destination is unreachable; the path leads as close as it can (with <see cref="Arrived"/> once there).</summary>
    PartialPath = 16,

    /// <summary>The agent is crossing an off-mesh link (a jump or ladder), 3D only.</summary>
    OnOffMeshLink = 32,
}

/// <summary>
/// Makes an entity a navigation agent: set a destination and every fixed step the agent plans a path (3D navmesh for
/// <see cref="Transforms.Transform3D"/> entities, 2D grid for <see cref="Transforms.Transform2D"/> ones), follows its
/// corners, avoids other agents, and writes the velocity it wants to <see cref="DesiredVelocity"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Moving:</b> the agent only steers. Apply <see cref="DesiredVelocity"/> yourself (a character controller, a
/// kinematic body, your own code) in a fixed system at <see cref="SystemOrder.BeforePhysics"/>, which runs after the
/// navigation system; or set <see cref="MovesTransform"/> and the agent moves its transform itself.
/// </para>
/// <para>
/// <b>Units</b> follow the world: meters in 3D, world units (pixels) in 2D, so a 2D agent needs a 2D-sized
/// <see cref="Speed"/>, <see cref="Acceleration"/>, <see cref="Radius"/> and <see cref="StoppingDistance"/>. 2D agents
/// use X and Y of <see cref="Destination"/>, <see cref="DesiredVelocity"/> and <see cref="SteeringTarget"/>; 3D
/// <see cref="DesiredVelocity"/> is horizontal (Y is 0), since gravity and slopes are the mover's business.
/// </para>
/// <para>
/// Agents work in world space. An agent may be a child (such as prefab content under its linked instance's root): its
/// position is read through the parent chain (<see cref="Transforms.WorldTransforms"/>), and with <see cref="MovesTransform"/> the
/// result is written back relative to the parent. AI behaviour (when to go where) stays in your code; navigation only
/// answers "how".
/// </para>
/// </remarks>
public struct NavAgent : IComponent
{
    /// <summary>Where to go (2D: X and Y). Set it with <see cref="SetDestination(Vector3)"/>.</summary>
    public Vector3 Destination;

    /// <summary>Whether the agent has a destination. <see cref="Stop"/> clears it.</summary>
    public bool HasDestination;

    /// <summary>Top speed, units per second. Defaults to 3.5.</summary>
    [Range(0)]
    public float Speed;

    /// <summary>How fast the velocity may change, units per second². Defaults to 8.</summary>
    [Range(0)]
    public float Acceleration;

    /// <summary>How fast <see cref="Facing"/> turns toward the direction of travel, radians per second. Defaults to 2π.</summary>
    [Range(0), Unit(FieldUnit.RadiansPerSecond)]
    public float AngularSpeed;

    /// <summary>How close to the end of the path counts as arrived, in units. Defaults to 0.1.</summary>
    [Range(0)]
    public float StoppingDistance;

    /// <summary>The agent's radius for avoiding other agents, in units. Defaults to 0.5.</summary>
    [Range(0)]
    public float Radius;

    /// <summary>The agent's height (3D), used to find the navmesh under it. Defaults to 2.</summary>
    [Range(0)]
    public float Height;

    /// <summary>
    /// Avoidance priority, 0 (most important) to 99. An agent gives way to agents with the same or a lower number and
    /// ignores those with a higher one, so important agents keep their line. Defaults to 50.
    /// </summary>
    [Range(0, 99)]
    public int AvoidancePriority;

    /// <summary>
    /// Whether the agent avoids other agents. Defaults to true. False only turns off this agent's own avoidance: the
    /// others still see it and avoid it.
    /// </summary>
    public bool Avoidance;

    /// <summary>
    /// Whether the agent moves its own transform by <see cref="DesiredVelocity"/> (3D: kept on the navmesh surface; 2D:
    /// kept out of blocked cells). Defaults to false: the game moves it.
    /// </summary>
    public bool MovesTransform;

    /// <summary>With <see cref="MovesTransform"/>, also turn the transform to <see cref="Facing"/>. Defaults to true.</summary>
    public bool RotatesTransform;

    /// <summary>
    /// Which <see cref="NavAgents.Filters"/> entry prices the 3D navmesh for this agent; an index without an entry uses
    /// the default filter. Defaults to 0.
    /// </summary>
    public int Filter;

    /// <summary>Output: what the agent is doing.</summary>
    public NavAgentStatus Status;

    /// <summary>Output: the velocity the agent wants this step, after avoidance and acceleration (units per second).</summary>
    public Vector3 DesiredVelocity;

    /// <summary>Output: the corner the agent is heading for.</summary>
    public Vector3 SteeringTarget;

    /// <summary>Output: the distance left along the path, in units.</summary>
    public float RemainingDistance;

    /// <summary>
    /// Output: the direction the agent faces, in radians, turned toward the direction of travel at
    /// <see cref="AngularSpeed"/>. 3D: yaw about +Y, 0 facing +Z. 2D: the angle from +X (like <see cref="Transforms.Transform2D.Rotation"/>).
    /// </summary>
    [Unit(FieldUnit.Radians)]
    public float Facing;

    /// <summary>An agent with default settings and no destination.</summary>
    public NavAgent()
    {
        Speed = 3.5f;
        Acceleration = 8f;
        AngularSpeed = MathF.Tau;
        StoppingDistance = 0.1f;
        Radius = 0.5f;
        Height = 2f;
        AvoidancePriority = 50;
        Avoidance = true;
        RotatesTransform = true;
    }

    /// <summary>An agent with a speed and radius (handy in 2D, where units are pixels).</summary>
    public NavAgent(float speed, float radius) : this()
    {
        Speed = speed;
        Acceleration = speed * 4;
        Radius = radius;
        StoppingDistance = radius * 0.2f;
    }

    /// <summary>Sends the agent to <paramref name="destination"/>; the path is planned on the next fixed step.</summary>
    public void SetDestination(Vector3 destination)
    {
        Destination = destination;
        HasDestination = true;
    }

    /// <summary>Sends a 2D agent to <paramref name="destination"/>.</summary>
    public void SetDestination(Vector2 destination) => SetDestination(new Vector3(destination, 0));

    /// <summary>Drops the destination; the agent slows to a stop.</summary>
    public void Stop() => HasDestination = false;

    /// <summary>Whether <paramref name="flag"/> is set in <see cref="Status"/>.</summary>
    public readonly bool Is(NavAgentStatus flag) => (Status & flag) == flag;
}

/// <summary>An agent's state for debug drawing (<see cref="NavAgents.GetDebugAgents"/>).</summary>
public struct NavAgentDebugInfo
{
    /// <summary>The agent's entity.</summary>
    public Entity Entity;

    /// <summary>Whether it steers on the 3D navmesh (else the 2D grid).</summary>
    public bool Is3D;

    /// <summary>Its position (2D: X and Y).</summary>
    public Vector3 Position;

    /// <summary>Its avoidance radius.</summary>
    public float Radius;

    /// <summary>The velocity it wants.</summary>
    public Vector3 DesiredVelocity;

    /// <summary>The corner it heads for.</summary>
    public Vector3 SteeringTarget;

    /// <summary>What it is doing.</summary>
    public NavAgentStatus Status;
}
