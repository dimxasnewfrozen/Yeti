using System.Numerics;
using Yeti;
using Yeti.Tiled;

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

/// <summary>Marks the level exit (a trigger collider at the map's <c>goal</c> point).</summary>
public struct Goal : ITag;

/// <summary>Marks a wobbly plank over a pit (a dynamic board on a <see cref="Yeti.Physics2D.Joint2D"/> hinge).</summary>
public struct Plank : ITag;

/// <summary>
/// The one entity in a level scene (<c>level1.scene.json</c>, ...). When the scene manager switches to that scene,
/// <see cref="LevelBuilderSystem"/> builds the level from it. The scene holds the map asset for as long as it is loaded.
/// </summary>
public struct LevelDef : IComponent
{
    public TileMapHandle Map;
    public int Number;
    /// <summary>The next level's scene, or empty for the last level.</summary>
    public string Next;
    /// <summary>The camera's clear color (used by clients).</summary>
    public Color Sky;
}

/// <summary>Coins collected. A resource.</summary>
public sealed class Score
{
    /// <summary>Coins over the whole run (carried from level to level, and saved).</summary>
    public int Collected;
    /// <summary>Coins collected in the current level, and how many it has.</summary>
    public int LevelCollected, LevelTotal;
}

/// <summary>The current level. A resource, filled by <see cref="LevelBuilderSystem"/> when a level scene switches in.</summary>
public sealed class Level
{
    public bool Active;   // false in the menu
    public int Number;
    public string ScenePath = "";
    public string Next = "";
    public Color Sky = Color.Black;
    public Vector2 Size;
    public Vector2 Spawn;
    public Entity Map;    // the spawned map's root
    public Entity Player;
    /// <summary>Set when the player reaches the goal; movement input is ignored from then on.</summary>
    public bool Completed;
}

/// <summary>
/// Gameplay events for presentation (sounds, effects, the game flow). A resource. Raised from the fixed step, so a
/// handler runs once per event, never per frame; servers simply don't subscribe.
/// </summary>
public sealed class GameEvents
{
    public event Action? Jumped, Landed, GoalReached;
    public event Action<Vector2>? CoinCollected;
    /// <summary>A level scene switched in and was built.</summary>
    public event Action<Level>? LevelStarted;
    /// <summary>A level scene switched in but couldn't be built (its map failed to load): the scene path and why.</summary>
    public event Action<string, string>? LevelFailed;

    internal void RaiseJumped() => Jumped?.Invoke();
    internal void RaiseLanded() => Landed?.Invoke();
    internal void RaiseGoalReached() => GoalReached?.Invoke();
    internal void RaiseCoinCollected(Vector2 at) => CoinCollected?.Invoke(at);
    internal void RaiseLevelStarted(Level level) => LevelStarted?.Invoke(level);
    internal void RaiseLevelFailed(string scene, string reason) => LevelFailed?.Invoke(scene, reason);
}
