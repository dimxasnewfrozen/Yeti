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
/// On an enemy's linked prefab instance (its link root, in <c>forest.scene.json</c>): which of
/// <see cref="ForestLayout.PatrolRoutes"/> that enemy walks. Linked prefabs have no per-instance overrides (D-043), so a
/// per-instance value lives in a small component on the link root, which the scene saves per instance, and the
/// prefab's code reads it from there (<see cref="Placement.InstanceOf{T}"/>).
/// </summary>
[SceneName("forest.patrol-route")]
public struct PatrolRoute : IComponent
{
    /// <summary>The route's index in <see cref="ForestLayout.PatrolRoutes"/>.</summary>
    public int Index;
}

/// <summary>
/// World-space helpers for the characters, which stay inside their linked prefab instances: each is the content of a
/// link root placed (moved and turned) in the level, so its <c>Transform3D</c> is relative to that root.
/// </summary>
public static class Placement
{
    /// <summary>The rotation for facing world yaw <paramref name="yaw"/> (radians about +Y), relative to the entity's parent.</summary>
    public static Quaternion LocalYaw(Entity entity, float yaw)
    {
        var world = Quaternion.CreateFromYawPitchRoll(yaw, 0, 0);
        return Quaternion.Normalize(Quaternion.Concatenate(world, Quaternion.Conjugate(ParentRotation(entity))));
    }

    /// <summary>The entity's facing in world space, as a yaw about +Y.</summary>
    public static float WorldYaw(Entity entity)
    {
        var rotation = Quaternion.Concatenate(entity.Get<Yeti.Transforms.Transform3D>().Rotation, ParentRotation(entity));
        var forward = Vector3.Transform(Vector3.UnitZ, rotation);
        return MathF.Atan2(forward.X, forward.Z);
    }

    /// <summary>Teleports the entity to world <paramref name="position"/>, facing world <paramref name="yaw"/>.</summary>
    public static void TeleportTo(Entity entity, Vector3 position, float yaw)
    {
        Matrix4x4.Invert(Yeti.Transforms.WorldTransforms.ParentWorldMatrix(entity), out var toLocal);
        Yeti.Transforms.TransformExtensions.Teleport(entity, entity.Get<Yeti.Transforms.Transform3D>() with
        {
            Position = Vector3.Transform(position, toLocal),
            Rotation = LocalYaw(entity, yaw),
        });
    }

    /// <summary>The link root of the prefab instance the entity belongs to (itself when it isn't linked content).</summary>
    public static Entity InstanceRoot(Entity entity)
    {
        for (var e = entity; e.IsAlive; e = e.Parent)
            if (e.Has<SceneLink>()) return e;
        return entity;
    }

    /// <summary>The instance's name in the level (the link root's <c>Name</c>): saves use it as the character's identity.</summary>
    public static string? InstanceName(Entity entity) => InstanceRoot(entity).TryGet<Name>(out var name) ? name.Value : null;

    /// <summary>A per-instance component on the entity's link root, if it has one.</summary>
    public static bool InstanceOf<T>(Entity entity, out T value) where T : struct, IComponent => InstanceRoot(entity).TryGet(out value);

    private static Quaternion ParentRotation(Entity entity) =>
        entity.Parent.IsAlive && Matrix4x4.Decompose(Yeti.Transforms.WorldTransforms.ParentWorldMatrix(entity), out _, out var r, out _)
            ? r : Quaternion.Identity;
}
