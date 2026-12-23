using System.Numerics;
using Yeti.Combat;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>When a <see cref="Spawner"/> works.</summary>
public enum SpawnsWhen
{
    /// <summary>From the start.</summary>
    Always,

    /// <summary>While a player is near.</summary>
    PlayerNear,

    /// <summary>Only when a script or an event says so (<see cref="Spawner.Spawn"/>).</summary>
    Told,
}

/// <summary>Where a <see cref="Spawner"/> with several points puts the next one.</summary>
public enum SpawnOrder
{
    /// <summary>One point after the other.</summary>
    InTurn,

    /// <summary>A random point.</summary>
    Random,
}

/// <summary>
/// Makes copies of a prefab over time: enemies, asteroids, pickups. They appear at its children, its spawn points, or where it is
/// itself when it has none.
/// </summary>
/// <remarks>Announces <see cref="Spawned"/>, and <see cref="SpawnerFinished"/> once all of them are gone. Change where and what
/// with your own <see cref="SpawnRules"/>.</remarks>
[SceneName("yeti.gameplay.spawner")]
public struct Spawner : IComponent
{
    /// <summary>Whether it spawns.</summary>
    public bool Enabled;

    /// <summary>The prefab to copy.</summary>
    public SceneHandle Prefab;

    /// <summary>When it works: always, while a player is near, or when told.</summary>
    public SpawnsWhen When;

    /// <summary>How near the player must be.</summary>
    [ShowIf(nameof(When), SpawnsWhen.PlayerNear), Range(0, SoftMax = 100)]
    public float Radius;

    /// <summary>Which of its points comes next.</summary>
    public SpawnOrder Order;

    /// <summary>Seconds before the first.</summary>
    [Header("How many")]
    [Range(0, SoftMax = 30), Unit(FieldUnit.Seconds)]
    public float FirstAfter;

    /// <summary>Seconds between them.</summary>
    [Range(0, SoftMax = 30), Unit(FieldUnit.Seconds)]
    public float Interval;

    /// <summary>How many appear at a time.</summary>
    [Range(1, SoftMax = 20)]
    public int AtOnce;

    /// <summary>The most that can be alive at the same time; 0 for no limit.</summary>
    [Range(0, SoftMax = 50)]
    public int Limit;

    /// <summary>How many it makes in all; 0 for no end.</summary>
    [Range(0, SoftMax = 100)]
    public int Total;

    /// <summary>One every 3 seconds, at most 3 alive, without end.</summary>
    public Spawner()
    {
        Enabled = true;
        Radius = 15f;
        Interval = 3f;
        AtOnce = 1;
        Limit = 3;
    }

    /// <summary>Asks a spawner for <paramref name="count"/> more now, whatever its interval. Its limit and total still count. False when it isn't a spawner, or its scene hasn't run a step yet.</summary>
    public static bool Spawn(Entity spawner, int count = 1)
    {
        if (!spawner.IsAlive || !spawner.Has<SpawnerState>()) return false;
        spawner.Get<SpawnerState>().Asked += count;
        return true;
    }
}

/// <summary>What a <see cref="Spawner"/> has done so far. Added by itself.</summary>
[SceneName("yeti.gameplay.spawner-state")]
public struct SpawnerState : IComponent
{
    /// <summary>Seconds until the next.</summary>
    [Unit(FieldUnit.Seconds)]
    public float Left;

    /// <summary>How many it has made.</summary>
    public int Made;

    /// <summary>How many of them are alive.</summary>
    public int Alive;

    /// <summary>How many it was asked for with <see cref="Spawner.Spawn"/>.</summary>
    public int Asked;

    /// <summary>Whether it made its total and all are gone.</summary>
    public bool Finished;
}

/// <summary>Marks what a <see cref="Spawner"/> made.</summary>
[SceneName("yeti.gameplay.spawned-by")]
public struct SpawnedBy : IComponent
{
    /// <summary>The spawner.</summary>
    public Entity Spawner;
}

/// <summary>How a <see cref="Spawner"/> picks a place and makes a copy. Replace one with a subclass in the resources.</summary>
public class SpawnRules
{
    /// <summary>
    /// The object to spawn at: one of the spawner's children, by its <see cref="Spawner.Order"/>, else the spawner. The random
    /// order depends only on the spawner and how many it made, so it is the same on every machine.
    /// </summary>
    public virtual Entity Point(Entity entity, in Spawner spawner, int made)
    {
        var points = entity.ChildCount;
        if (points == 0) return entity;
        return entity.Children[spawner.Order == SpawnOrder.InTurn ? made % points : new Random(HashCode(entity.Id, made)).Next(points)];
    }

    /// <summary>Makes the copy; a null entity for none this time. It is moved to the point afterwards.</summary>
    public virtual Entity Create(Entity entity, in Spawner spawner, Scenes.Scenes scenes, World world)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        return scenes.TryGet(spawner.Prefab, out var scene) ? scenes.Spawn(scene, world) : default;
    }

    private static int HashCode(int a, int b) => unchecked((a * 73856093) ^ (b * 19349663)); // System.HashCode differs between runs
}

/// <summary>A spawner made something.</summary>
/// <param name="Subject">The spawner.</param>
/// <param name="Other">What it made.</param>
public readonly record struct Spawned(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>A spawner made its total, and all of them are gone: a wave is over.</summary>
/// <param name="Subject">The spawner.</param>
public readonly record struct SpawnerFinished(Entity Subject) : IGameplayEvent
{
    /// <inheritdoc />
    public Entity Other => default;
}

/// <summary>Runs <see cref="Spawner"/>s.</summary>
internal sealed class SpawnerSystem(GameplayEvents events, CharacterBodies bodies) : QuerySystem<Spawner, SpawnerState>
{
    private readonly List<Entity> _new = [], _near = [];
    private readonly List<(Entity Spawner, int Count)> _due = [];
    private Query<Spawner> _fresh = null!;
    private Query<SpawnedBy> _made = null!;

    protected override void OnAttach()
    {
        _fresh = World.Query<Spawner>().Without<SpawnerState>();
        _made = World.Query<SpawnedBy>();
    }

    protected override void OnUpdate()
    {
        if (_fresh.Count > 0)
        {
            foreach (var chunk in _fresh.Chunks)
                foreach (var entity in chunk.Entities) _new.Add(entity);
            foreach (var entity in _new) entity.Add(new SpawnerState { Left = entity.Get<Spawner>().FirstAfter });
            _new.Clear();
        }
        if (Query.Count == 0) return;
        CountAlive();
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var count = Due(chunk.Entities[i], chunk.Span1[i], ref chunk.Span2[i]);
                if (count > 0) _due.Add((chunk.Entities[i], count));
            }
        foreach (var (spawner, count) in _due)
            for (var i = 0; i < count && spawner.IsAlive; i++) Make(spawner);
        _due.Clear();
    }

    private void CountAlive()
    {
        foreach (var chunk in Query.Chunks)
            foreach (ref var state in chunk.Span2) state.Alive = 0;
        foreach (var chunk in _made.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var spawner = chunk.Span1[i].Spawner;
                if (spawner.IsAlive && spawner.Has<SpawnerState>() && !chunk.Entities[i].HasTag<Dead>()) spawner.Get<SpawnerState>().Alive++;
            }
    }

    /// <summary>How many to make now.</summary>
    private int Due(Entity entity, in Spawner spawner, ref SpawnerState state)
    {
        if (!spawner.Enabled) return 0;
        if (spawner.Total > 0 && state.Made >= spawner.Total)
        {
            if (state.Alive > 0 || state.Finished) return 0;
            state.Finished = true;
            events.Raise(new SpawnerFinished(entity));
            return 0;
        }
        state.Finished = false;
        var wanted = 0;
        if (state.Asked > 0) (wanted, state.Asked) = (state.Asked, 0);
        else if (spawner.When != SpawnsWhen.Told && (spawner.When == SpawnsWhen.Always || PlayerNear(entity, spawner.Radius)))
        {
            state.Left -= Delta;
            if (state.Left <= 0f)
            {
                // With no room, the next comes a full interval after there is.
                if (spawner.Limit <= 0 || state.Alive < spawner.Limit) wanted = Math.Max(spawner.AtOnce, 1);
                state.Left = spawner.Interval;
            }
        }
        if (spawner.Limit > 0) wanted = Math.Min(wanted, spawner.Limit - state.Alive);
        if (spawner.Total > 0) wanted = Math.Min(wanted, spawner.Total - state.Made);
        return wanted;
    }

    private bool PlayerNear(Entity entity, float radius)
    {
        bodies.Refresh();
        bodies.Overlap(CombatShape.Sphere(radius).ToWorld(Matrix4x4.CreateTranslation(entity.WorldPosition())), _near);
        foreach (var who in _near)
            if (who.Has<PlayerControl>()) return true;
        return false;
    }

    private void Make(Entity entity)
    {
        if (!Resources.TryGet<Scenes.Scenes>(out var scenes)) return;
        var spawner = entity.Get<Spawner>();
        var rules = Resources.Get<SpawnRules>();
        var made = entity.Get<SpawnerState>().Made;
        var copy = rules.Create(entity, spawner, scenes, World);
        if (!copy.IsAlive) return;
        entity.Get<SpawnerState>().Made++;
        var point = rules.Point(entity, spawner, made);
        if (point.IsAlive && (copy.Has<Transform3D>() || copy.Has<Transform2D>()))
        {
            copy.TeleportToWorld(point.WorldPosition());
            Facing.Turn(copy, Facing.Of(point));
        }
        copy.Add(new SpawnedBy { Spawner = entity });
        if (Placed.RootOf(entity).TryGet<SceneMember>(out var member) && !copy.Has<SceneMember>()) copy.Add(member); // it goes when the level is unloaded
        events.Raise(new Spawned(entity, copy));
    }
}
