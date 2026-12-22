using System.Numerics;

namespace Yeti.Physics3D;

/// <summary>Settings for <see cref="Physics3DPlugin"/>.</summary>
/// <remarks>
/// Units are SI (D-018): meters, kilograms, seconds, radians. The world is right-handed and <b>+Y is up</b>.
/// Keep typical moving objects between 0.1 and 10 meters.
/// </remarks>
public sealed class Physics3DConfig
{
    /// <summary>Gravity in m/s². Defaults to (0, -9.81, 0).</summary>
    [Header("World"), Unit(FieldUnit.MetersPerSecondSquared)]
    public Vector3 Gravity { get; set; } = new(0, -9.81f, 0);

    /// <summary>Solver sub-steps per fixed step. Must be at least 1. Defaults to 4.</summary>
    [Range(1, SoftMax = 16)]
    public int SubSteps { get; set; } = 4;

    /// <summary>
    /// Threads used by the simulation. Must be at least 1. Defaults to 1 (single-threaded, on the calling thread).
    /// Above 1, a dedicated pool of that many worker threads steps the simulation; use the physical core count at most.
    /// Results stay deterministic, but the order of events within a step may vary.
    /// </summary>
    [Range(1, SoftMax = 32)]
    public int WorkerCount { get; set; } = 1;

    /// <summary>Whether resting bodies may fall asleep (stop simulating until touched). Defaults to true.</summary>
    [Header("Sleep")]
    public bool EnableSleep { get; set; } = true;

    /// <summary>
    /// How slow a body must move to start falling asleep (a squared-speed-like energy measure, see BepuPhysics). Must be
    /// non-negative. Defaults to 0.01. Only used with <see cref="EnableSleep"/>.
    /// </summary>
    [ShowIf(nameof(EnableSleep)), Range(0), Step(0.01)]
    public float SleepThreshold { get; set; } = 0.01f;

    /// <summary>
    /// Solver velocity iterations per sub-step. Must be at least 1. Defaults to 2; raise it (or <see cref="SubSteps"/>)
    /// for tall stacks and long joint chains.
    /// </summary>
    [Header("Solver"), Range(1, SoftMax = 16)]
    public int SolverIterations { get; set; } = 2;

    /// <summary>How friction values of two colliders combine. Defaults to <see cref="CombineMode3D.GeometricMean"/>.</summary>
    public CombineMode3D FrictionCombine { get; set; } = CombineMode3D.GeometricMean;

    /// <summary>How restitution values of two colliders combine. Defaults to <see cref="CombineMode3D.Maximum"/>.</summary>
    public CombineMode3D RestitutionCombine { get; set; } = CombineMode3D.Maximum;

    /// <summary>Contact stiffness in Hz. Must be positive. Defaults to 30.</summary>
    [Range(0.01, SoftMin = 1, SoftMax = 120), Unit(FieldUnit.Hertz)]
    public float ContactFrequency { get; set; } = 30f;

    /// <summary>Contact damping ratio for non-bouncy pairs. Must be non-negative. Defaults to 1.</summary>
    [Range(0, SoftMax = 10)]
    public float ContactDampingRatio { get; set; } = 1f;

    /// <summary>The most speed (m/s) at which overlapping non-bouncy bodies are pushed apart. Must be positive. Defaults to 2.</summary>
    [Range(0.01), Unit(FieldUnit.MetersPerSecond)]
    public float MaxRecoveryVelocity { get; set; } = 2f;

    /// <summary>
    /// A solid pair reports <see cref="CollisionEvents3D.Begin"/> once its gap drops to this many meters. Must be
    /// non-negative. Defaults to 0.005.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.001)]
    public float ContactBeginDistance { get; set; } = 0.005f;

    /// <summary>
    /// A touching solid pair reports <see cref="CollisionEvents3D.End"/> once its gap exceeds this many meters; the
    /// hysteresis stops a settling body from flickering End/Begin. Must be at least
    /// <see cref="ContactBeginDistance"/>. Defaults to 0.05.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.01)]
    public float ContactEndDistance { get; set; } = 0.05f;

    /// <summary>Joint stiffness in Hz (how rigidly joints hold). Must be positive. Defaults to 30.</summary>
    [Range(0.01, SoftMin = 1, SoftMax = 120), Unit(FieldUnit.Hertz)]
    public float JointFrequency { get; set; } = 30f;

    /// <summary>Joint damping ratio. Must be non-negative. Defaults to 1.</summary>
    [Range(0, SoftMax = 10)]
    public float JointDampingRatio { get; set; } = 1f;

    /// <summary>
    /// The most vertices the built-in <see cref="CollisionMesh"/> loader produces from one file (after glTF node
    /// instancing), checked before anything is allocated. A file over it fails to load with a clear error, so a
    /// malformed or hostile model can't exhaust memory. Must be at least 1. Defaults to 4,194,304 (2²²).
    /// </summary>
    [Header("Limits"), Range(1)]
    public int CollisionMeshMaxVertices { get; set; } = 1 << 22;

    /// <summary>
    /// The most triangles the built-in <see cref="CollisionMesh"/> loader produces from one file. Must be at least 1.
    /// Defaults to 4,194,304 (2²²).
    /// </summary>
    [Range(1)]
    public int CollisionMeshMaxTriangles { get; set; } = 1 << 22;

    /// <summary>
    /// The most glTF scene nodes the built-in <see cref="CollisionMesh"/> loader visits in one file. glTF nodes may be
    /// shared (a node listed as the child of several parents is instanced under each), so a small file can describe an
    /// exponential number of instances; past this budget the load fails. Must be at least 1. Defaults to 65,536.
    /// </summary>
    [Range(1)]
    public int CollisionMeshMaxNodeVisits { get; set; } = 1 << 16;

    /// <summary>
    /// The most static bodies <see cref="ScatterColliders"/> make per fixed step, over every scatter field, chunks
    /// nearest a <see cref="ScatterFocus"/> first; the rest follow on later steps. It spreads the cost of a focus
    /// arriving among dense scatter (or a teleport) over several steps. 0 means no limit. Must be non-negative.
    /// Defaults to 512.
    /// </summary>
    [Range(0)]
    public int ScatterSpawnBudget { get; set; } = 512;

    internal Physics3DConfig Copy() => (Physics3DConfig)MemberwiseClone();
}
