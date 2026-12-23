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
    [Header("World"), Unit("px/s²"), Step(10)]
    public Vector2 Gravity { get; set; } = new(0, 980);

    /// <summary>How many pixels make one simulation meter. Must be positive. Defaults to 32.</summary>
    [Range(0.01), Step(1)]
    public float PixelsPerMeter { get; set; } = 32f;

    /// <summary>Solver sub-steps per fixed step. Must be at least 1. Defaults to 4.</summary>
    [Range(1, SoftMax = 16)]
    public int SubSteps { get; set; } = 4;

    /// <summary>Whether resting bodies may fall asleep (stop simulating until touched). Defaults to true.</summary>
    public bool EnableSleep { get; set; } = true;

    /// <summary>
    /// Whether dynamic bodies use continuous collision against static ones, so fast bodies don't tunnel through walls.
    /// Defaults to true. (<see cref="RigidBody2D.Bullet"/> adds it against dynamic bodies.)
    /// </summary>
    public bool EnableContinuous { get; set; } = true;

    /// <summary>How friction values of two colliders combine. Defaults to <see cref="CombineMode2D.GeometricMean"/>.</summary>
    [Header("Contacts")]
    public CombineMode2D FrictionCombine { get; set; } = CombineMode2D.GeometricMean;

    /// <summary>How restitution values of two colliders combine. Defaults to <see cref="CombineMode2D.Maximum"/>.</summary>
    public CombineMode2D RestitutionCombine { get; set; } = CombineMode2D.Maximum;

    /// <summary>
    /// Contact stiffness in Hz: higher resolves overlap faster but can jitter. Must be positive. Defaults to 30.
    /// </summary>
    [Range(0.01, SoftMin = 1, SoftMax = 120), Unit(FieldUnit.Hertz)]
    public float ContactHertz { get; set; } = 30f;

    /// <summary>Contact damping ratio (how bouncy overlap recovery is). Must be non-negative. Defaults to 10.</summary>
    [Range(0, SoftMax = 20)]
    public float ContactDampingRatio { get; set; } = 10f;

    /// <summary>
    /// The most speed, in px/s, at which overlapping bodies are pushed apart. Null (the default) uses 3 m/s
    /// (3 × <see cref="PixelsPerMeter"/> px/s).
    /// </summary>
    [Range(0.01), Unit("px/s"), Step(1)]
    public float? ContactPushSpeed { get; set; }

    /// <summary>
    /// Impacts slower than this (px/s) don't bounce, whatever the restitution. Null (the default) uses 1 m/s
    /// (<see cref="PixelsPerMeter"/> px/s).
    /// </summary>
    [Range(0), Unit("px/s"), Step(1)]
    public float? RestitutionThreshold { get; set; }

    /// <summary>
    /// A safety cap on body speed, in px/s. Null (the default) uses 400 m/s (400 × <see cref="PixelsPerMeter"/> px/s);
    /// raise it for very fast projectiles.
    /// </summary>
    [Range(0.01), Unit("px/s"), Step(10)]
    public float? MaxLinearSpeed { get; set; }

    /// <summary>
    /// Whether <see cref="Tilemaps.TileMap2D"/> layers marked <see cref="Tilemaps.TileMapLayer.Collision"/> get static
    /// collision bodies automatically (see <see cref="TileCollider2D"/>). Defaults to true; turn it off to build tile
    /// collision yourself (for example with <see cref="Tilemaps.TileCollision.BuildRects"/>).
    /// </summary>
    [Header("Tile maps")]
    public bool TileCollision { get; set; } = true;

    internal Physics2DConfig Copy() => (Physics2DConfig)MemberwiseClone();
}
