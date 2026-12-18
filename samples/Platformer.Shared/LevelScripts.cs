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
        joint.AnchorB = Entity.LocalToWorld(joint.AnchorA);
    }
}
