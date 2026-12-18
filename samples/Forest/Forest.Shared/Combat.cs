using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.AI;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Combat;
using Yeti.Navigation;
using Yeti.Scenes;

namespace Forest;

/// <summary>One landed hit, for the client's damage numbers and effects.</summary>
public readonly record struct HitRecord(long Sequence, Vector3 Point, float Damage, Entity Attacker, Entity Victim, bool Critical, bool Killed);

/// <summary>
/// The hits landed so far, as a ring of the last <see cref="Capacity"/>: the fixed step writes, the client reads what's
/// new since it last looked (<see cref="Count"/> only grows), so a frame with several fixed steps loses nothing.
/// </summary>
public sealed class CombatFeed
{
    /// <summary>How many records are kept.</summary>
    public const int Capacity = 64;

    private readonly HitRecord[] _ring = new HitRecord[Capacity];

    /// <summary>How many hits were ever recorded.</summary>
    public long Count { get; private set; }

    /// <summary>Records a hit.</summary>
    public void Add(Vector3 point, float damage, Entity attacker, Entity victim, bool critical, bool killed)
    {
        _ring[Count % Capacity] = new HitRecord(Count, point, damage, attacker, victim, critical, killed);
        Count++;
    }

    /// <summary>Hit number <paramref name="sequence"/>, if it's still kept.</summary>
    public bool TryGet(long sequence, out HitRecord hit)
    {
        hit = _ring[sequence % Capacity];
        return sequence < Count && sequence >= Count - Capacity && hit.Sequence == sequence;
    }
}

/// <summary>
/// Health and damage are game rules: each hit takes the attacker's damage off the victim (the player's punches vary a
/// little and one in five is critical, from a seeded generator). A hit the player lands freezes the game for a moment
/// (<see cref="HitStop"/>). An enemy at 0 is <see cref="Defeated"/>: its brain, senses, hurtbox and agent stop, and the
/// client turns it into a ragdoll. A player at 0 goes down and gets up at the spawn point. Being hit tells an enemy
/// where the attacker is (a loud noise), even from behind.
/// </summary>
public sealed class DamageSystem(ForestGame game, CombatFeed feed, Hitboxes hitboxes, HitStop hitStop, ForestConfig config) : GameSystem
{
    /// <summary>The player's punch damage.</summary>
    public const float PlayerDamage = 24f;

    private readonly Random _rng = new(42);

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        foreach (ref readonly var hit in hitboxes.Events)
        {
            var victim = hit.Victim;
            if (!victim.IsAlive || !victim.TryGet<Health>(out var health) || health.Current <= 0f) continue;
            var byPlayer = hit.Attacker.IsAlive && hit.Attacker.Has<Player>();
            var critical = byPlayer && _rng.Next(5) == 0;
            var damage = byPlayer ? MathF.Round(PlayerDamage * (0.85f + 0.3f * _rng.NextSingle()) * (critical ? 1.6f : 1f))
                : hit.Attacker.IsAlive && hit.Attacker.TryGet<Enemy>(out var e) ? e.Damage : 10f;
            ref var h = ref victim.Get<Health>();
            h.Current = MathF.Max(0f, h.Current - damage);
            var killed = h.Current <= 0f;
            feed.Add(hit.Point, damage, hit.Attacker, victim, critical, killed);
            if (byPlayer && config.HitStopSeconds > 0f) hitStop.Trigger(critical ? config.HitStopSeconds * 1.6f : config.HitStopSeconds);
            if (victim.Has<Enemy>())
            {
                if (killed) Defeat(victim);
                else Resources.Get<AIPerception>().EmitNoise(hit.Attacker.IsAlive ? hit.Point : victim.WorldPositionOrZero(), 3f, hit.Attacker, ForestPlugin.PlayerTeam);
            }
            else if (killed && victim.Has<Player>())
                victim.Get<Player>().RespawnIn = PlayerSystem.RespawnSeconds;
        }
    }

    /// <summary>Stops a defeated enemy: no brain, senses, hurtbox, agent or attack. Allocation-free; no structural change but a tag.</summary>
    private void Defeat(Entity enemy)
    {
        enemy.AddTag<Defeated>();
        game.Defeats++;
        if (enemy.Has<BehaviourTreeRunner>()) enemy.Get<BehaviourTreeRunner>().Enabled = false;
        if (enemy.Has<Perception>()) enemy.Get<Perception>().Enabled = false;
        if (enemy.Has<Hurtbox>()) enemy.Get<Hurtbox>().Enabled = false;
        if (enemy.Has<NavAgent>()) enemy.Get<NavAgent>().Stop();
        var fist = hitboxes.Find(enemy, PlayerSystem.Fist);
        if (fist.IsAlive) hitboxes.Deactivate(fist);
        App.Log.LogInformation("Forest: {Enemy} defeated", enemy.TryGet<SpawnedFrom>(out var from) ? from.Name : enemy.ToString());
    }
}

/// <summary>Small helpers on entities.</summary>
public static class EntityExtensions
{
    /// <summary>The entity's world position, or zero if it has no transform.</summary>
    public static Vector3 WorldPositionOrZero(this Entity entity) =>
        entity.IsAlive && entity.Has<Yeti.Transforms.Transform3D>() ? Yeti.Transforms.WorldTransforms.WorldPosition(entity) : Vector3.Zero;
}

/// <summary>
/// An attack in progress on a server: the punch clip's playhead, stepped by <see cref="AttackTimingSystem"/>. On
/// clients the animation events do this instead.
/// </summary>
[SceneName("forest.attack-clock")]
public struct AttackClock : IComponent
{
    /// <summary>The playhead over the punch clip's timing.</summary>
    public ClipPlayhead Playhead;
}

/// <summary>The robot's clip timing, read headless from the model and its event sidecar (<c>robot.anim.data.json</c>).</summary>
public sealed class AttackTiming
{
    /// <summary>The punch clip.</summary>
    public const string PunchClip = "Robot_Punch";

    /// <summary>The timing data, once loaded.</summary>
    public AnimationTiming? Timing { get; private set; }

    /// <summary>The punch clip's index in <see cref="Timing"/>, or -1.</summary>
    public int Punch { get; private set; } = -1;

    /// <summary>Starts a punch on <paramref name="attacker"/>'s clock, if it has one and the timing loaded.</summary>
    public void Start(Entity attacker)
    {
        if (Punch < 0 || !attacker.Has<AttackClock>()) return;
        attacker.Get<AttackClock>().Playhead = new ClipPlayhead(Punch);
    }

    /// <summary>Reads the model's timing.</summary>
    public void Load(AssetServer assets, ILogger log)
    {
        try
        {
            Timing = AnimationTiming.LoadNow(assets, ForestPlugin.RobotModel);
            Punch = Timing.FindClip(PunchClip);
            if (Timing.TryGetWindow(Punch, "hitbox_on:fist", "hitbox_off:fist", out var start, out var end))
                log.LogInformation("Forest: timed attacks, punch {Length:0.00} s, fist active {Start:0.00}..{End:0.00} s", Timing.Duration(Punch), start, end);
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
        {
            log.LogWarning("Forest: no attack timing ({Message}); attacks won't hit on this server", e.Message);
        }
    }
}

/// <summary>
/// Server only (<see cref="ForestConfig.TimedAttacks"/>): steps each attacker's punch playhead and turns its fist on and
/// off where the clip's events are, with the client animator's clock and event rule, so both agree tick for tick.
/// </summary>
public sealed class AttackTimingSystem(AttackTiming timing, Hitboxes hitboxes) : QuerySystem<AttackClock>
{
    private readonly List<int> _crossed = [];

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        if (timing.Timing is not { } data) return;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var clock = ref chunk.Span1[i];
                if (!clock.Playhead.Playing || clock.Playhead.Clip < 0) continue;
                _crossed.Clear();
                clock.Playhead.Advance(data, Delta, _crossed);
                foreach (var e in _crossed) hitboxes.HandleAnimationEvent(chunk.Entities[i], data.EventName(clock.Playhead.Clip, e));
            }
    }
}
