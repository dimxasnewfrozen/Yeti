using System.Numerics;
using Yeti.Combat;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>What happens to a character some time after it died.</summary>
public enum AfterDeath
{
    /// <summary>It stays where it fell. A script or an event decides the rest.</summary>
    Stay,

    /// <summary>It disappears.</summary>
    Disappear,

    /// <summary>It comes back at its last checkpoint, else the nearest respawn point of its team, else where it started.</summary>
    Respawn,
}

/// <summary>
/// How much a character or a thing can take before it dies. Attacks, projectiles and <see cref="ContactDamage"/> hurt it
/// where its <see cref="Hurtbox"/> is (it gets one when it has none); scripts through <see cref="Damage"/>.
/// </summary>
/// <remarks>
/// Announces <see cref="Damaged"/>, <see cref="Healed"/>, <see cref="Died"/> and <see cref="Respawned"/>. A dead character
/// has the <see cref="Dead"/> tag. Change the rules with your own <see cref="DamageRules"/>.
/// </remarks>
[SceneName("yeti.gameplay.health")]
public struct Health : IComponent
{
    /// <summary>Whether it can be hurt. Off, attacks do nothing to it.</summary>
    public bool Enabled;

    /// <summary>The most health it can have. 100 by default.</summary>
    [Range(1, SoftMax = 500)]
    public float Max;

    /// <summary>Its health now, and when the scene starts. At 0 it dies.</summary>
    [Range(0, SoftMax = 500)]
    public float Current;

    /// <summary>After a hit, nothing hurts it for this long. Half a second by default; 0 lets every hit count.</summary>
    [Range(0, SoftMax = 3), Unit(FieldUnit.Seconds)]
    public float InvulnerableTime;

    /// <summary>What happens after it died: it stays, disappears, or comes back.</summary>
    [Header("Death")]
    public AfterDeath AfterDeath;

    /// <summary>How long after its death that happens. 2 seconds by default.</summary>
    [ShowIf(nameof(AfterDeath), AfterDeath.Disappear, AfterDeath.Respawn), Range(0, SoftMax = 10), Unit(FieldUnit.Seconds)]
    public float Delay;

    /// <summary>100 health, half a second of safety after a hit, and it disappears 2 seconds after its death.</summary>
    public Health()
    {
        Enabled = true;
        Max = Current = 100f;
        InvulnerableTime = 0.5f;
        AfterDeath = AfterDeath.Disappear;
        Delay = 2f;
    }

    /// <summary>The defaults with <paramref name="max"/> health.</summary>
    public Health(float max) : this() => Max = Current = max;

    /// <summary>Whether it has died.</summary>
    public readonly bool IsDead => Current <= 0f;
}

/// <summary>Marks a character whose <see cref="Health"/> reached 0, until it comes back or disappears.</summary>
[Transient]
public struct Dead : ITag;

/// <summary>What <see cref="Health"/> keeps between steps. Added by itself; scripts may set <see cref="InvulnerableLeft"/> (a shield).</summary>
[SceneName("yeti.gameplay.health-state")]
public struct HealthState : IComponent
{
    /// <summary>Seconds nothing can hurt it for.</summary>
    [Unit(FieldUnit.Seconds)]
    public float InvulnerableLeft;

    /// <summary>Seconds since it died.</summary>
    [Unit(FieldUnit.Seconds)]
    public float DeadFor;

    /// <summary>Where it started, in world space.</summary>
    public Vector3 Start;

    /// <summary>The last checkpoint it touched, or a null entity.</summary>
    public Entity Checkpoint;
}

/// <summary>
/// Where characters come back after they died: the nearest one of their team, or, with <see cref="Checkpoint"/> on, the last
/// one they touched.
/// </summary>
[SceneName("yeti.gameplay.respawn-point")]
public struct RespawnPoint : IComponent
{
    /// <summary>Whether it is used.</summary>
    public bool Enabled;

    /// <summary>The <see cref="Team"/> it is for; 0 for everyone.</summary>
    [Range(0)]
    public int Team;

    /// <summary>On: only used by characters who touched it, from then on. Off: a starting point for everyone.</summary>
    public bool Checkpoint;

    /// <summary>How near a character must come to a checkpoint for it to count.</summary>
    [ShowIf(nameof(Checkpoint)), Range(0, SoftMax = 10)]
    public float Radius;

    /// <summary>On, for every team, not a checkpoint.</summary>
    public RespawnPoint()
    {
        Enabled = true;
        Radius = 1.5f;
    }
}

/// <summary>
/// Hurts whoever touches it: spikes, lava, a fireball, an enemy's body. It doesn't hurt the character it is on, nor members
/// of its <see cref="Team"/>.
/// </summary>
[SceneName("yeti.gameplay.contact-damage")]
public struct ContactDamage : IComponent
{
    /// <summary>Whether it hurts now.</summary>
    public bool Enabled;

    /// <summary>How much health a touch takes. 10 by default.</summary>
    [Range(0, SoftMax = 200)]
    public float Amount;

    /// <summary>Seconds between hurting while somebody keeps touching it.</summary>
    [Range(0.02, SoftMax = 5), Unit(FieldUnit.Seconds)]
    public float Interval;

    /// <summary>How hard it pushes them away, as a speed. 4 by default.</summary>
    [Range(0, SoftMax = 20)]
    public float Push;

    /// <summary>The part of it that hurts.</summary>
    public CombatShape Shape;

    /// <summary>10 health every half second, in a sphere of 0.75.</summary>
    public ContactDamage()
    {
        Enabled = true;
        Amount = 10f;
        Interval = 0.5f;
        Push = 4f;
        Shape = CombatShape.Sphere(0.75f);
    }
}

/// <summary>Seconds until a <see cref="ContactDamage"/> hurts again. Added by itself.</summary>
[Transient]
public struct ContactDamageState : IComponent
{
    /// <summary>Seconds left.</summary>
    public float Wait;
}

/// <summary>
/// How much damage a <see cref="Hitbox"/> of your own does, on the hitbox's entity: a sword's blade, an explosion.
/// <see cref="MeleeAttack"/> doesn't need it.
/// </summary>
[SceneName("yeti.gameplay.hit-damage")]
public struct HitDamage : IComponent
{
    /// <summary>How much health a hit takes. 10 by default.</summary>
    [Range(0, SoftMax = 200)]
    public float Amount;

    /// <summary>How hard it pushes the victim away, as a speed.</summary>
    [Range(0, SoftMax = 20)]
    public float Push;

    /// <summary>10 damage, no push.</summary>
    public HitDamage() => Amount = 10f;
}

/// <summary>What caused damage.</summary>
public enum DamageCause
{
    /// <summary>Code called <see cref="Damage.Deal(Entity, float, Entity)"/>.</summary>
    Script,

    /// <summary>A hitbox: a <see cref="MeleeAttack"/>, or a hitbox with <see cref="HitDamage"/>.</summary>
    Hit,

    /// <summary>A <see cref="ContactDamage"/>.</summary>
    Contact,

    /// <summary>A <see cref="Projectile"/>.</summary>
    Projectile,

    /// <summary>Falling out of the level (<see cref="GameplayConfig.FallLimit3D"/>).</summary>
    Fall,
}

/// <summary>One time somebody is about to be hurt.</summary>
public struct DamageInfo
{
    /// <summary>Who is hurt.</summary>
    public Entity Victim;

    /// <summary>Who did it (the attacker, the spikes), or a null entity.</summary>
    public Entity Source;

    /// <summary>How much, before the rules.</summary>
    public float Amount;

    /// <summary>What caused it.</summary>
    public DamageCause Cause;

    /// <summary>Where, in world space.</summary>
    public Vector3 Point;

    /// <summary>The push it gives the victim, in units per second.</summary>
    public Vector3 Push;

    /// <summary>The <see cref="Hurtbox.Id"/> that was hit (a head, a weak spot), or 0.</summary>
    public int Part;

    /// <summary>Whether it counts even just after another hit, and between members of a team.</summary>
    public bool Always;
}

/// <summary>
/// Hurts and heals from code. A resource; what you ask for happens in the next damage pass (at the end of this fixed step,
/// or of the next one), so it can be called from anywhere.
/// </summary>
/// <example><code>app.Resources.Get&lt;Damage&gt;().Deal(player, 25);</code></example>
public sealed class Damage
{
    internal enum Request
    {
        Hurt,
        Heal,
        Revive,
    }

    internal readonly List<(Request Kind, DamageInfo Info)> Queue = [];

    internal Damage() { }

    /// <summary>Takes <paramref name="amount"/> health from <paramref name="victim"/>, by the <see cref="DamageRules"/>.</summary>
    public void Deal(Entity victim, float amount, Entity source = default) =>
        Deal(new DamageInfo { Victim = victim, Amount = amount, Source = source, Point = victim.IsAlive ? victim.WorldPosition() : default });

    /// <summary>Hurts <see cref="DamageInfo.Victim"/>, by the <see cref="DamageRules"/>.</summary>
    public void Deal(in DamageInfo info) => Queue.Add((Request.Hurt, info));

    /// <summary>Gives <paramref name="amount"/> health back, up to its <see cref="Health.Max"/>. The dead don't heal.</summary>
    public void Heal(Entity entity, float amount, Entity source = default) =>
        Queue.Add((Request.Heal, new DamageInfo { Victim = entity, Amount = amount, Source = source }));

    /// <summary>Kills <paramref name="entity"/>, whatever its health and however recently it was hit.</summary>
    public void Kill(Entity entity, Entity source = default) =>
        Deal(new DamageInfo { Victim = entity, Amount = float.PositiveInfinity, Source = source, Always = true });

    /// <summary>Brings <paramref name="entity"/> back where it respawns with full health, without waiting. Works on the living too.</summary>
    public void Respawn(Entity entity) => Queue.Add((Request.Revive, new DamageInfo { Victim = entity }));
}

/// <summary>
/// The rules of damage. Replace one with a subclass in the resources; the rest stays as it is:
/// <code>
/// sealed class Criticals : DamageRules
/// {
///     private readonly Random _random = new(1);
///     public override float Amount(in DamageInfo hit, in Health health) => base.Amount(hit, health) * (_random.Next(5) == 0 ? 2f : 1f);
/// }
/// app.Resources.Insert&lt;DamageRules&gt;(new Criticals());
/// </code>
/// </summary>
public class DamageRules
{
    /// <summary>
    /// Whether <paramref name="hit"/> counts at all. By default not when the victim was hit just before
    /// (<paramref name="invulnerable"/>), nor between members of a team unless <paramref name="friendlyFire"/> is on
    /// (<see cref="GameplayConfig.FriendlyFire"/>).
    /// </summary>
    public virtual bool CanHurt(in DamageInfo hit, in Health health, bool invulnerable, bool friendlyFire) =>
        hit.Always || (!invulnerable && (friendlyFire || hit.Source == hit.Victim || !Team.AreAllies(hit.Source, hit.Victim)));

    /// <summary>How much health <paramref name="hit"/> takes: armour, weak spots and critical hits go here. Its own amount by default.</summary>
    public virtual float Amount(in DamageInfo hit, in Health health) => hit.Amount;
}

/// <summary>Somebody lost health.</summary>
/// <param name="Subject">Who.</param>
/// <param name="Other">Who did it, or a null entity.</param>
/// <param name="Amount">How much health it took.</param>
/// <param name="Left">How much health is left.</param>
/// <param name="Cause">What caused it.</param>
/// <param name="Point">Where, in world space.</param>
public readonly record struct Damaged(Entity Subject, Entity Other, float Amount, float Left, DamageCause Cause, Vector3 Point) : IGameplayEvent;

/// <summary>Somebody got health back.</summary>
/// <param name="Subject">Who.</param>
/// <param name="Other">What healed them (a pickup, a friend), or a null entity.</param>
/// <param name="Amount">How much health they got.</param>
/// <param name="Now">Their health now.</param>
public readonly record struct Healed(Entity Subject, Entity Other, float Amount, float Now) : IGameplayEvent;

/// <summary>Somebody's health reached 0.</summary>
/// <param name="Subject">Who died.</param>
/// <param name="Other">Who killed them, or a null entity.</param>
/// <param name="Cause">What caused it.</param>
public readonly record struct Died(Entity Subject, Entity Other, DamageCause Cause) : IGameplayEvent;

/// <summary>Somebody came back.</summary>
/// <param name="Subject">Who.</param>
/// <param name="Other">The respawn point or checkpoint, or a null entity (they came back where they started).</param>
public readonly record struct Respawned(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>Somebody touched a checkpoint that wasn't theirs yet.</summary>
/// <param name="Subject">Who.</param>
/// <param name="Other">The checkpoint.</param>
public readonly record struct CheckpointReached(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>Gives new <see cref="Health"/> its state, and a hurtbox when it has none.</summary>
internal sealed class HealthSetupSystem : GameSystem
{
    private readonly List<Entity> _new = [];
    private Query<Health> _fresh = null!;

    protected override void OnAttach() => _fresh = World.Query<Health>().Without<HealthState>();

    protected override void OnUpdate()
    {
        if (_fresh.Count == 0) return;
        foreach (var chunk in _fresh.Chunks)
            foreach (var entity in chunk.Entities) _new.Add(entity);
        foreach (var entity in _new)
        {
            ref var health = ref entity.Get<Health>();
            health.Current = MathF.Min(health.Current, health.Max);
            entity.Add(new HealthState { Start = entity.WorldPosition() });
            if (!CharacterBodies.HasBody(entity)) entity.Add(new Hurtbox { Team = Team.Of(entity) });
        }
        _new.Clear();
    }
}

/// <summary>Hurts whoever touches a <see cref="ContactDamage"/>.</summary>
internal sealed class ContactDamageSystem(CharacterBodies bodies, Damage damage) : QuerySystem<ContactDamage, ContactDamageState>
{
    private readonly List<Entity> _new = [], _touching = [];
    private Query<ContactDamage> _fresh = null!;

    protected override void OnAttach() => _fresh = World.Query<ContactDamage>().Without<ContactDamageState>();

    protected override void OnUpdate()
    {
        Fresh.AddMissing(_fresh, _new, new ContactDamageState());
        bodies.Refresh(); // characters have moved
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var contact = ref chunk.Span1[i];
                ref var wait = ref chunk.Span2[i].Wait;
                wait = MathF.Max(0f, wait - Delta);
                if (!contact.Enabled || wait > 0f) continue;
                var entity = chunk.Entities[i];
                var owner = OwnerOf(entity);
                if (owner.HasTag<Dead>()) continue;
                var shape = contact.Shape.ToWorld(entity.ComputeWorldMatrix());
                bodies.Overlap(shape, _touching);
                foreach (var victim in _touching)
                {
                    if (!victim.Has<Health>() || Placed.IsWithin(entity, victim) || Team.AreAllies(owner, victim)) continue;
                    damage.Deal(new DamageInfo
                    {
                        Victim = victim, Source = owner, Amount = contact.Amount, Cause = DamageCause.Contact, Point = victim.WorldPosition(),
                        Push = Away(shape.Center, victim, contact.Push),
                    });
                    wait = contact.Interval;
                }
            }
    }

    /// <summary>Who the damage counts as from: the character the part belongs to, else the part itself.</summary>
    private static Entity OwnerOf(Entity entity)
    {
        for (var e = entity; e.IsAlive; e = e.Parent)
            if (e.Has<Health>() || e.Has<Team>()) return e;
        return entity;
    }

    /// <summary>A push away from <paramref name="from"/>: along the ground and a little up in 3D, sideways and up in 2D.</summary>
    internal static Vector3 Away(Vector3 from, Entity victim, float speed)
    {
        if (!(speed > 0f)) return Vector3.Zero;
        var is2D = victim.Has<Transform2D>();
        var away = victim.WorldPosition() - from;
        away = is2D ? new Vector3(away.X, 0, 0) : away with { Y = 0 };
        away = away.LengthSquared() > 1e-8f ? Vector3.Normalize(away) : Vector3.Zero;
        return away * speed + new Vector3(0, (is2D ? -0.5f : 0.5f) * speed, 0);
    }
}

/// <summary>Applies the step's hits and requests, then death, disappearing, respawning and checkpoints.</summary>
internal sealed class HealthSystem(GameplayConfig config, GameplayEvents events, Hitboxes hitboxes, CharacterBodies bodies, Damage damage, Removals removals)
    : QuerySystem<Health, HealthState>
{
    private readonly List<Entity> _respawn = [], _died = [], _touching = [];
    private Query<RespawnPoint> _points = null!;

    protected override void OnAttach() => _points = World.Query<RespawnPoint>();

    protected override void OnUpdate()
    {
        TakeHits();
        Tick();
        for (var i = 0; i < damage.Queue.Count; i++) // a rule may deal more
        {
            var (kind, info) = damage.Queue[i];
            if (!info.Victim.IsAlive || !info.Victim.Has<Health>() || !info.Victim.Has<HealthState>()) continue;
            switch (kind)
            {
                case Damage.Request.Hurt: Hurt(info); break;
                case Damage.Request.Heal: Heal(info); break;
                default: _respawn.Add(info.Victim); break;
            }
        }
        damage.Queue.Clear();
        foreach (var entity in _died)
        {
            entity.AddTag<Dead>();
            SetHurtboxes(entity, false);
        }
        _died.Clear();
        foreach (var entity in _respawn)
            if (entity.IsAlive) Respawn(entity);
        _respawn.Clear();
        Checkpoints();
    }

    /// <summary>The hits that have an amount: from a <see cref="HitDamage"/> on the hitbox, or the attacker's <see cref="MeleeAttack"/>.</summary>
    private void TakeHits()
    {
        foreach (ref readonly var hit in hitboxes.Events)
        {
            if (!hit.Victim.IsAlive) continue;
            float amount, push;
            if (hit.Hitbox.IsAlive && hit.Hitbox.TryGet<HitDamage>(out var own)) (amount, push) = (own.Amount, own.Push);
            else if (hit.Attacker.IsAlive && hit.Attacker.TryGet<MeleeAttack>(out var melee) && hit.Attacker.TryGet<AttackState>(out var attack) && attack.Hitbox == hit.Hitbox)
            {
                (amount, push) = (melee.Damage, melee.Push);
                if (melee.HitStop > 0f && Resources.TryGet<HitStop>(out var stop)) stop.Trigger(melee.HitStop);
            }
            else continue;
            damage.Deal(new DamageInfo
            {
                Victim = hit.Victim, Source = hit.Attacker, Amount = amount, Cause = DamageCause.Hit, Point = hit.Point, Part = hit.HurtboxId,
                Push = hit.Attacker.IsAlive ? ContactDamageSystem.Away(hit.Attacker.WorldPosition(), hit.Victim, push) : Vector3.Zero,
            });
        }
    }

    private void Tick()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var health = ref chunk.Span1[i];
                ref var state = ref chunk.Span2[i];
                var entity = chunk.Entities[i];
                state.InvulnerableLeft = MathF.Max(0f, state.InvulnerableLeft - Delta);
                if (!health.IsDead)
                {
                    if (entity.HasTag<Dead>()) _respawn.Add(entity); // a script gave it health back
                    else if (Fallen(entity))
                        damage.Deal(new DamageInfo { Victim = entity, Amount = float.PositiveInfinity, Cause = DamageCause.Fall, Always = true, Point = entity.WorldPosition() });
                    continue;
                }
                if (!entity.HasTag<Dead>()) // a script took the rest
                {
                    Die(entity, ref state, default, DamageCause.Script);
                    continue;
                }
                state.DeadFor += Delta;
                if (state.DeadFor < health.Delay) continue;
                if (health.AfterDeath == AfterDeath.Disappear) removals.Add(entity);
                else if (health.AfterDeath == AfterDeath.Respawn) _respawn.Add(entity);
            }
    }

    private bool Fallen(Entity entity) =>
        entity.Has<Transform2D>() ? entity.WorldPosition2D().Y > config.FallLimit2D : entity.Has<Transform3D>() && entity.WorldPosition().Y < config.FallLimit3D;

    private void Hurt(in DamageInfo hit)
    {
        ref var health = ref hit.Victim.Get<Health>();
        ref var state = ref hit.Victim.Get<HealthState>();
        if ((!health.Enabled && !hit.Always) || health.IsDead) return;
        var rules = Resources.Get<DamageRules>();
        if (!rules.CanHurt(hit, health, state.InvulnerableLeft > 0f, config.FriendlyFire)) return;
        var amount = rules.Amount(hit, health);
        if (!(amount > 0f)) return;
        amount = MathF.Min(amount, health.Current);
        health.Current -= amount;
        state.InvulnerableLeft = MathF.Max(state.InvulnerableLeft, health.InvulnerableTime);
        if (hit.Push != Vector3.Zero && hit.Victim.Has<CharacterInput>()) hit.Victim.Get<CharacterInput>().Push += hit.Push;
        events.Raise(new Damaged(hit.Victim, hit.Source, amount, health.Current, hit.Cause, hit.Point));
        if (health.IsDead) Die(hit.Victim, ref state, hit.Source, hit.Cause);
        else CharacterAnimation.SetTrigger(hit.Victim, CharacterAnimation.Hurt);
    }

    private void Die(Entity entity, ref HealthState state, Entity source, DamageCause cause)
    {
        if (_died.Contains(entity)) return;
        state.DeadFor = 0f;
        _died.Add(entity);
        CharacterAnimation.SetBool(entity, CharacterAnimation.Dead, true);
        events.Raise(new Died(entity, source, cause));
    }

    private void Heal(in DamageInfo heal)
    {
        ref var health = ref heal.Victim.Get<Health>();
        if (health.IsDead || !(heal.Amount > 0f)) return;
        var before = health.Current;
        health.Current = MathF.Min(health.Max, before + heal.Amount);
        if (health.Current > before) events.Raise(new Healed(heal.Victim, heal.Source, health.Current - before, health.Current));
    }

    private void Respawn(Entity entity)
    {
        ref var state = ref entity.Get<HealthState>();
        var point = state.Checkpoint.IsAlive && state.Checkpoint.TryGet<RespawnPoint>(out var last) && last.Enabled ? state.Checkpoint : Nearest(entity);
        entity.TeleportToWorld(point.IsAlive ? point.WorldPosition() : state.Start);
        if (point.IsAlive) Facing.Turn(entity, Facing.Of(point));
        ref var health = ref entity.Get<Health>();
        health.Current = health.Max;
        state.DeadFor = 0f;
        state.InvulnerableLeft = health.InvulnerableTime;
        if (entity.Has<CharacterInput>()) entity.Get<CharacterInput>() = new CharacterInput { ViewYaw = entity.Get<CharacterInput>().ViewYaw };
        CharacterAnimation.SetBool(entity, CharacterAnimation.Dead, false);
        SetHurtboxes(entity, true);
        if (entity.HasTag<Dead>()) entity.RemoveTag<Dead>();
        events.Raise(new Respawned(entity, point));
    }

    private Entity Nearest(Entity entity)
    {
        var team = Team.Of(entity);
        var from = entity.WorldPosition();
        var best = float.PositiveInfinity;
        Entity found = default;
        foreach (var chunk in _points.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var point = ref chunk.Span1[i];
                if (!point.Enabled || point.Checkpoint || (point.Team != 0 && point.Team != team)) continue;
                var distance = Vector3.DistanceSquared(from, chunk.Entities[i].WorldPosition());
                if (distance < best) (best, found) = (distance, chunk.Entities[i]);
            }
        return found;
    }

    /// <summary>A character that respawns and touches a checkpoint of its team comes back there from now on.</summary>
    private void Checkpoints()
    {
        foreach (var chunk in _points.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var point = ref chunk.Span1[i];
                if (!point.Enabled || !point.Checkpoint) continue;
                var entity = chunk.Entities[i];
                bodies.Overlap(CombatShape.Sphere(point.Radius).ToWorld(entity.ComputeWorldMatrix()), _touching);
                foreach (var who in _touching)
                {
                    if (!who.TryGet<Health>(out var health) || health.AfterDeath != AfterDeath.Respawn || health.IsDead || !who.Has<HealthState>()) continue;
                    if (point.Team != 0 && point.Team != Team.Of(who)) continue;
                    ref var state = ref who.Get<HealthState>();
                    if (state.Checkpoint == entity) continue;
                    state.Checkpoint = entity;
                    events.Raise(new CheckpointReached(who, entity));
                }
            }
    }

    private static void SetHurtboxes(Entity entity, bool enabled)
    {
        if (entity.Has<Hurtbox>()) entity.Get<Hurtbox>().Enabled = enabled;
        foreach (var child in entity.Children) SetHurtboxes(child, enabled);
    }
}
