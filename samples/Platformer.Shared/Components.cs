using System.Numerics;
using Yeti;

namespace Platformer;

/// <summary>Per-player movement state, updated by <see cref="PlayerMovementSystem"/>.</summary>
public struct Player : IComponent
{
    public bool Grounded;
    /// <summary>Seconds left in which a jump still counts as from the ground (coyote time).</summary>
    public float Coyote;
    /// <summary>Seconds left in which an early jump press is remembered (jump buffering).</summary>
    public float JumpBuffer;
    /// <summary>-1 facing left, 1 facing right.</summary>
    public float Facing;
}

/// <summary>Marks a collectible coin (a trigger collider).</summary>
public struct Coin : ITag;

/// <summary>Coins collected so far. A resource.</summary>
public sealed class Score
{
    public int Collected;
    public int Total;
}

/// <summary>The loaded level. A resource, filled at startup.</summary>
public sealed class Level
{
    public Vector2 Size;
    public Vector2 Spawn;
    public Entity Map;    // the spawned map's root
    public Entity Player;
}
