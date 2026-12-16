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
    public Vector3 Gravity { get; set; } = new(0, -9.81f, 0);

    /// <summary>Solver sub-steps per fixed step. Must be at least 1. Defaults to 4.</summary>
    public int SubSteps { get; set; } = 4;

    /// <summary>
    /// Threads used by the simulation. Must be at least 1. Defaults to 1 (single-threaded, on the calling thread).
    /// Above 1, a dedicated pool of that many worker threads steps the simulation; use the physical core count at most.
    /// Results stay deterministic, but the order of events within a step may vary.
    /// </summary>
    public int WorkerCount { get; set; } = 1;

    /// <summary>Whether resting bodies may fall asleep (stop simulating until touched). Defaults to true.</summary>
    public bool EnableSleep { get; set; } = true;
}
