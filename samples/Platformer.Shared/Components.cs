using System.Numerics;
using Yeti;

namespace Platformer;

/// <summary>Per-player movement state, updated by <see cref="PlayerMovementSystem"/>.</summary>
public struct Player : IComponent
{
    /// <summary>Whether the player stood on the ground after the last fixed step.</summary>
    public bool Grounded;
    /// <summary>Seconds left in which a jump still counts as from the ground (coyote time).</summary>
    public float Coyote;
    /// <summary>Seconds left in which an early jump press is remembered (jump buffering).</summary>
    public float JumpBuffer;
    /// <summary>-1 facing left, 1 facing right.</summary>
    public float Facing;
}

/// <summary>Marks a collectible coin (the trigger in <c>coin.prefab.json</c>, collected by <see cref="CoinPickup"/>).</summary>
public struct Coin : ITag;

/// <summary>Marks the level exit (the trigger in <c>goal.prefab.json</c>, handled by <see cref="GoalTrigger"/>).</summary>
public struct Goal : ITag;

/// <summary>Marks a wobbly plank over a pit (the dynamic board in <c>plank.prefab.json</c>, on a <see cref="Yeti.Physics2D.Joint2D"/> hinge).</summary>
public struct Plank : ITag;

/// <summary>
/// On a level scene's root, next to its <see cref="Yeti.Tilemaps.TileMap2D"/> (<c>level1.scene.json</c>, ...); edit it in
/// the editor's inspector. When the scene manager switches to that scene, <see cref="LevelStartSystem"/> starts the
/// level from it.
/// </summary>
public struct LevelDef : IComponent
{
    /// <summary>The level's number, from 1.</summary>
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

/// <summary>The current level. A resource, filled by <see cref="LevelStartSystem"/> when a level scene switches in.</summary>
public sealed class Level
{
    /// <summary>Whether a level is being played; false in the menu.</summary>
    public bool Active;
    /// <summary>The level's number, from 1.</summary>
    public int Number;
    /// <summary>The level scene's asset path.</summary>
    public string ScenePath = "";
    /// <summary>The next level's scene, or empty for the last level.</summary>
    public string Next = "";
    /// <summary>The background color.</summary>
    public Color Sky = Color.Black;
    /// <summary>The tile map's extent, in pixels.</summary>
    public Vector2 Size;
    /// <summary>The player's starting point, in world pixels.</summary>
    public Vector2 Spawn;
    /// <summary>The level's root: the <c>TileMap2D</c> with the <see cref="LevelDef"/>.</summary>
    public Entity Map;
    /// <summary>The player entity. <see cref="PlayerTrackSystem"/> finds it again when a reload of the player prefab recreates it.</summary>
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
    /// <summary>The player jumped, landed, or reached the goal.</summary>
    public event Action? Jumped, Landed, GoalReached;
    /// <summary>A coin was collected, at this world position.</summary>
    public event Action<Vector2>? CoinCollected;
    /// <summary>A level scene switched in and started.</summary>
    public event Action<Level>? LevelStarted;
    /// <summary>A level scene switched in but couldn't start (it has no player): the scene path and why.</summary>
    public event Action<string, string>? LevelFailed;

    internal void RaiseJumped() => Jumped?.Invoke();
    internal void RaiseLanded() => Landed?.Invoke();
    internal void RaiseGoalReached() => GoalReached?.Invoke();
    internal void RaiseCoinCollected(Vector2 at) => CoinCollected?.Invoke(at);
    internal void RaiseLevelStarted(Level level) => LevelStarted?.Invoke(level);
    internal void RaiseLevelFailed(string scene, string reason) => LevelFailed?.Invoke(scene, reason);
}
