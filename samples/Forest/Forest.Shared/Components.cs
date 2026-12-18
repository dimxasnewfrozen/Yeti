using System.Numerics;
using Yeti;
using Yeti.Scenes;

namespace Forest;

/// <summary>The player robot's own state: a character controller moved by <see cref="PlayerSystem"/>.</summary>
[SceneName("forest.player")]
public struct Player : IComponent
{
    /// <summary>The player's own velocity in m/s.</summary>
    public Vector3 Velocity;

    /// <summary>Seconds left of the current attack (it can't move or start another meanwhile).</summary>
    public float AttackLeft;

    /// <summary>Seconds until the next footstep noise the enemies can hear.</summary>
    public float NoiseIn;

    /// <summary>Seconds until a defeated player gets up at the spawn point again.</summary>
    public float RespawnIn;
}

/// <summary>
/// One fixed step of the player's controls. The client fills it from its input actions and camera; the smoke flow and
/// tests write it directly. Presses are consumed by <see cref="PlayerSystem"/> and <see cref="InteractSystem"/>.
/// </summary>
[SceneName("forest.player-input")]
public struct PlayerInput : IComponent
{
    /// <summary>The direction to move on the ground, world X and Z, length 0..1.</summary>
    public Vector2 Move;

    /// <summary>Walk instead of run.</summary>
    public bool Walk;

    /// <summary>Jump was pressed this step.</summary>
    public bool Jump;

    /// <summary>Attack was pressed this step.</summary>
    public bool Attack;

    /// <summary>Interact was pressed this step.</summary>
    public bool Interact;
}

/// <summary>Health of anything that can be hurt. The rules (damage, death) are <see cref="DamageSystem"/>'s.</summary>
[SceneName("forest.health")]
public struct Health : IComponent
{
    /// <summary>Current health; 0 is defeated.</summary>
    public float Current;

    /// <summary>Full health.</summary>
    public float Max;

    /// <summary>Full health of <paramref name="max"/>.</summary>
    public Health(float max) => Current = Max = max;

    /// <summary>0..1.</summary>
    public readonly float Fraction => Max > 0 ? Math.Clamp(Current / Max, 0f, 1f) : 0f;
}

/// <summary>An enemy robot: behaviour tree, perception, navigation agent and its own fist.</summary>
[SceneName("forest.enemy")]
public struct Enemy : IComponent
{
    /// <summary>How much one of its punches takes off.</summary>
    public float Damage;

    /// <summary>Seconds left of the current attack (it stands still meanwhile).</summary>
    public float AttackLeft;

    /// <summary>Its vertical speed (gravity), m/s.</summary>
    public float FallSpeed;

    /// <summary>Which of <see cref="ForestLayout.PatrolRoutes"/> it walks (found from where it was placed).</summary>
    public int Route;
}

/// <summary>Tag: an enemy whose health ran out. The client turns it into a ragdoll; saves remember it.</summary>
[SceneName("forest.defeated")]
public struct Defeated : ITag;

/// <summary>The friendly robot at the hut who gives the quest. Talk to it through its <c>Interactable</c>.</summary>
[SceneName("forest.npc")]
public struct Npc : IComponent
{
    /// <summary>The conversation it has, relative to the asset root.</summary>
    public string? Dialogue;
}

/// <summary>The golden gear: picked up through its <c>Interactable</c> while the quest is on.</summary>
[SceneName("forest.gear-pickup")]
public struct GearPickup : IComponent
{
    /// <summary>The item it becomes in the inventory.</summary>
    public string? Item;
}

/// <summary>A campfire's light: the client flickers the point light around <see cref="Intensity"/>.</summary>
[SceneName("forest.campfire")]
public struct Campfire : IComponent
{
    /// <summary>The light's average intensity.</summary>
    public float Intensity;
}

/// <summary>Tag: the forest scatter entity (its <c>ScatterColliders</c>); the client adds the renderer beside it.</summary>
[SceneName("forest.woods")]
public struct Woods : ITag;

/// <summary>
/// Set on a character taken out of its linked prefab instance at load (see <see cref="WorldSetupSystem"/>): the
/// instance's name in the scene, which saves use as its identity.
/// </summary>
public struct SpawnedFrom : IComponent
{
    /// <summary>The linked instance's name.</summary>
    public string? Name;
}
