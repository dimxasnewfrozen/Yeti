using System.Numerics;
using Yeti;
using Yeti.Physics2D;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Platformer;

/// <summary>
/// On the coin prefab's trigger (<c>coin.prefab.json</c>): when the player touches it, counts it and removes the coin.
/// Physics raises <see cref="TriggerEnter2D"/> on the coin's scripts right after the step that found the overlap.
/// </summary>
public sealed class CoinPickup : Script, IScriptHandler<TriggerEnter2D>
{
    public void OnEvent(in TriggerEnter2D e)
    {
        if (!e.SelfIsTrigger || !e.Other.Has<Player>()) return;
        var at = Entity.Get<WorldMatrix>().Translation;
        var score = GetResource<Score>();
        score.Collected++;
        score.LevelCollected++;
        // The whole linked instance goes (its root and the visual child clients have under the coin).
        var parent = Entity.Parent;
        (parent.IsAlive && parent.Has<SceneLink>() ? parent : Entity).DeleteTree();
        GetResource<GameEvents>().RaiseCoinCollected(new Vector2(at.X, at.Y));
    }
}

/// <summary>On the goal prefab's trigger (<c>goal.prefab.json</c>): the player touching it completes the level, once.</summary>
public sealed class GoalTrigger : Script, IScriptHandler<TriggerEnter2D>
{
    public void OnEvent(in TriggerEnter2D e)
    {
        if (!e.SelfIsTrigger || !e.Other.Has<Player>()) return;
        var level = GetResource<Level>();
        if (level.Completed) return;
        level.Completed = true;
        GetResource<GameEvents>().RaiseGoalReached();
    }
}

/// <summary>
/// On the plank prefab's board (<c>plank.prefab.json</c>): its <see cref="Joint2D"/> hinges it to the world
/// (<see cref="Joint2D.BodyB"/> unset), whose anchor is a world point, which a prefab can't know. On start this pins
/// that anchor under the board's own anchor, wherever the instance was placed, before the first physics step.
/// </summary>
public sealed class PlankHinge : Script
{
    public override void OnStart()
    {
        ref var joint = ref Entity.Get<Joint2D>();
        if (joint.BodyB.IsAlive) return; // hinged to a body: its anchor is already local
        joint.AnchorB = WorldSpace.ToWorld(Entity, joint.AnchorA);
    }
}

/// <summary>
/// World-space helpers for entities under a parent, such as prefab content under its linked instance's root. They
/// compose the parent chain's <see cref="Transform2D"/>s directly, so they are exact inside the fixed step and on
/// the frame an entity spawned, before <see cref="WorldMatrix"/> is updated.
/// </summary>
public static class WorldSpace
{
    /// <summary>The world matrix of <paramref name="entity"/>'s parent chain (identity for a root).</summary>
    public static Matrix4x4 ParentMatrix(Entity entity)
    {
        var m = Matrix4x4.Identity;
        for (var p = entity.Parent; p.IsAlive; p = p.Parent)
            if (p.TryGet<Transform2D>(out var t)) m *= t.ToMatrix();
        return m;
    }

    /// <summary>The entity's position in world pixels.</summary>
    public static Vector2 Position(Entity entity) => Vector2.Transform(entity.Get<Transform2D>().Position, ParentMatrix(entity));

    /// <summary>A point in the entity's local space, in world pixels.</summary>
    public static Vector2 ToWorld(Entity entity, Vector2 local) =>
        Vector2.Transform(local, entity.Get<Transform2D>().ToMatrix() * ParentMatrix(entity));

    /// <summary>Teleports the entity (<see cref="TransformExtensions.Teleport(Entity, Transform2D)"/>) so it is at <paramref name="world"/>.</summary>
    public static void TeleportTo(Entity entity, Vector2 world)
    {
        Matrix4x4.Invert(ParentMatrix(entity), out var inverse);
        var t = entity.Get<Transform2D>();
        t.Position = Vector2.Transform(world, inverse);
        entity.Teleport(t);
    }
}
