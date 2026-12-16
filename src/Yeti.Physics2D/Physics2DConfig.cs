using System.Numerics;

namespace Yeti.Physics2D;

/// <summary>Settings for <see cref="Physics2DPlugin"/>.</summary>
/// <remarks>
/// The public API works in <b>pixels</b> (+Y down, like <see cref="Transforms.Transform2D"/>). Internally the
/// simulation runs in meters; <see cref="PixelsPerMeter"/> converts at the boundary. Pick it so typical
/// moving objects are 0.1 to 10 meters: with the default of 32, a 32 px tile is one meter.
/// </remarks>
public sealed class Physics2DConfig
{
    /// <summary>Gravity in px/s², +Y down. Defaults to (0, 980).</summary>
    public Vector2 Gravity { get; set; } = new(0, 980);

    /// <summary>How many pixels make one simulation meter. Must be positive. Defaults to 32.</summary>
    public float PixelsPerMeter { get; set; } = 32f;

    /// <summary>Solver sub-steps per fixed step. Must be at least 1. Defaults to 4.</summary>
    public int SubSteps { get; set; } = 4;
}
