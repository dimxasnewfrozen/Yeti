using System.Numerics;
using Yeti.Combat;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>Which button of <see cref="CharacterInput"/> an attack answers to.</summary>
public enum AttackButton
{
    /// <summary><see cref="CharacterInput.Attack"/>.</summary>
    First,

    /// <summary><see cref="CharacterInput.Attack2"/>.</summary>
    Second,
}

/// <summary>What turns a <see cref="MeleeAttack"/>'s hitbox on and off.</summary>
public enum AttackTiming
{
    /// <summary>The times below.</summary>
    Times,

    /// <summary>
    /// The attack animation's events, <c>hitbox_on:name</c> and <c>hitbox_off:name</c>, with <see cref="MeleeAttack.HitboxName"/>
    /// as the name, or <c>melee</c> for the <see cref="MeleeAttack.Shape"/>. Animations only play on clients, so a dedicated server should use times.
    /// </summary>
    AnimationEvents,
}

/// <summary>
/// A blow with a fist, a sword or teeth: pressing attack hurts whoever is in <see cref="Shape"/> for a moment, after a short
/// wind-up. The character stands still meanwhile, unless <see cref="CanMove"/> is on.
/// </summary>
/// <remarks>Announces <see cref="Attacked"/>; what it hits, <see cref="Damaged"/>. Sets the attack trigger of the character's animation graph.</remarks>
[SceneName("yeti.gameplay.melee-attack")]
public struct MeleeAttack : IComponent
{
    /// <summary>Whether it can attack.</summary>
    public bool Enabled;

    /// <summary>The button it answers to.</summary>
    public AttackButton Button;

    /// <summary>How much health a hit takes. 20 by default.</summary>
    [Range(0, SoftMax = 200)]
    public float Damage;

    /// <summary>How hard it pushes the victim away, as a speed. 4 by default.</summary>
    [Range(0, SoftMax = 20)]
    public float Push;

    /// <summary>Where it hits, relative to the character: +Z is forward in 3D, +X in 2D. Not used with a named hitbox.</summary>
    public CombatShape Shape;

    /// <summary>
    /// The name of a <see cref="Hitbox"/> on the character or one of its children to use instead of <see cref="Shape"/>: on a
    /// sword, or following a hand bone.
    /// </summary>
    public string? HitboxName;

    /// <summary>What turns the hitbox on and off: the times below, or the attack animation's events.</summary>
    [Header("Timing")]
    public AttackTiming Timing;

    /// <summary>Seconds from the press until it can hit.</summary>
    [ShowIf(nameof(Timing), AttackTiming.Times), Range(0, SoftMax = 1), Unit(FieldUnit.Seconds)]
    public float WindUp;

    /// <summary>Seconds it can hit for.</summary>
    [ShowIf(nameof(Timing), AttackTiming.Times), Range(0, SoftMax = 1), Unit(FieldUnit.Seconds)]
    public float Active;

    /// <summary>Seconds the whole attack takes, wind-up and recovery included. The next one can start after it.</summary>
    [Range(0, SoftMax = 3), Unit(FieldUnit.Seconds)]
    public float Duration;

    /// <summary>Whether the character can walk while it attacks.</summary>
    public bool CanMove;

    /// <summary>The animation trigger it sets. "attack" by default.</summary>
    [Header("Feel")]
    public string? AnimationTrigger;

    /// <summary>Freezes the game for this long when it hits, for impact. 0 by default; try 0.07. Leave it at 0 in multiplayer.</summary>
    [Range(0, SoftMax = 0.3), Unit(FieldUnit.Seconds)]
    public float HitStop;

    /// <summary>20 damage in front of a person-sized 3D character, 0.15 s after the press, twice a second.</summary>
    public MeleeAttack()
    {
        Enabled = true;
        Damage = 20f;
        Push = 4f;
        Shape = CombatShape.Sphere(0.7f, new Vector3(0, 1f, 0.9f));
        WindUp = 0.15f;
        Active = 0.15f;
        Duration = 0.5f;
        AnimationTrigger = CharacterAnimation.Attack;
    }
}

/// <summary>
/// Shoots or throws <see cref="Projectile"/>s when attack is pressed: an arrow, a fireball, a bullet.
/// </summary>
/// <remarks>Announces <see cref="Attacked"/>, with the new projectile. Give it a prefab for its look; without one it is a small glowing ball.</remarks>
[SceneName("yeti.gameplay.projectile-attack")]
public struct ProjectileAttack : IComponent
{
    /// <summary>Whether it can shoot.</summary>
    public bool Enabled;

    /// <summary>The button it answers to.</summary>
    public AttackButton Button;

    /// <summary>The prefab to shoot, for its look. Its <see cref="Projectile"/>, if it has one, keeps its own damage and size.</summary>
    public SceneHandle Prefab;

    /// <summary>How much health a hit takes. 15 by default.</summary>
    [Range(0, SoftMax = 200)]
    public float Damage;

    /// <summary>How fast it flies, in units per second. 18 by default.</summary>
    [Range(0, SoftMax = 100)]
    public float Speed;

    /// <summary>Seconds between shots.</summary>
    [Range(0, SoftMax = 5), Unit(FieldUnit.Seconds)]
    public float Cooldown;

    /// <summary>Where it leaves the character, relative to it: +Z is forward in 3D, +X in 2D.</summary>
    public Vector3 Muzzle;

    /// <summary>The animation trigger it sets. "attack" by default.</summary>
    public string? AnimationTrigger;

    /// <summary>15 damage at 18 m/s, two shots a second, from the chest of a person-sized 3D character.</summary>
    public ProjectileAttack()
    {
        Enabled = true;
        Damage = 15f;
        Speed = 18f;
        Cooldown = 0.5f;
        Muzzle = new Vector3(0, 1.2f, 0.6f);
        AnimationTrigger = CharacterAnimation.Attack;
    }
}

/// <summary>
/// Something in flight that hurts the first character it touches and stops at walls. Made by <see cref="ProjectileAttack"/>;
/// put it in a prefab to give the shot its own size, damage and gravity.
/// </summary>
/// <remarks>Announces <see cref="ProjectileHit"/>. Never hits its <see cref="Owner"/> or the owner's team.</remarks>
[SceneName("yeti.gameplay.projectile")]
public struct Projectile : IComponent
{
    /// <summary>How much health a hit takes.</summary>
    [Range(0, SoftMax = 200)]
    public float Damage;

    /// <summary>How big it is.</summary>
    [Range(0)]
    public float Radius;

    /// <summary>Seconds until it disappears by itself.</summary>
    [Range(0, SoftMax = 20), Unit(FieldUnit.Seconds)]
    public float Lifetime;

    /// <summary>How strongly it falls, in units per second². 0 flies straight.</summary>
    [Range(0, SoftMax = 30)]
    public float Gravity;

    /// <summary>How hard it pushes the victim, as a speed.</summary>
    [Range(0, SoftMax = 20)]
    public float Push;

    /// <summary>How fast it flies, in world space. Set when it is shot.</summary>
    public Vector3 Velocity;

    /// <summary>Who shot it.</summary>
    public Entity Owner;

    /// <summary>15 damage, a radius of 0.15, for 5 seconds, straight.</summary>
    public Projectile()
    {
        Damage = 15f;
        Radius = 0.15f;
        Lifetime = 5f;
        Push = 2f;
    }
}

/// <summary>Where a character is in its attack. Added by itself; read it to know whether it is attacking.</summary>
[Transient]
public struct AttackState : IComponent
{
    /// <summary>Seconds into the melee attack; negative when it isn't attacking.</summary>
    public float Time;

    /// <summary>Seconds until the next shot.</summary>
    public float Cooldown;

    /// <summary>Whether the attack holds the character in place.</summary>
    public bool Rooted;

    /// <summary>The hitbox the melee attack uses.</summary>
    public Entity Hitbox;

    /// <summary>Not attacking.</summary>
    public AttackState() => Time = -1f;

    /// <summary>Whether a melee attack is going on.</summary>
    public readonly bool IsAttacking => Time >= 0f;
}

/// <summary>Somebody attacked, whether it hits or not.</summary>
/// <param name="Subject">Who.</param>
/// <param name="Other">The projectile that was shot, or a null entity for a melee attack.</param>
public readonly record struct Attacked(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>A projectile hit somebody or a wall, and is gone after this step.</summary>
/// <param name="Subject">The projectile.</param>
/// <param name="Other">Who it hit, or a null entity for a wall.</param>
/// <param name="Point">Where, in world space.</param>
public readonly record struct ProjectileHit(Entity Subject, Entity Other, Vector3 Point) : IGameplayEvent;

/// <summary>Runs <see cref="MeleeAttack"/>s.</summary>
internal sealed class MeleeAttackSystem(GameplayEvents events, Hitboxes hitboxes) : QuerySystem<MeleeAttack, CharacterInput, AttackState>
{
    private const string OwnHitbox = "melee";

    private readonly List<Entity> _new = [];
    private Query<MeleeAttack> _noState = null!, _noInput = null!;

    protected override void OnAttach()
    {
        _noState = World.Query<MeleeAttack>().Without<AttackState>();
        _noInput = World.Query<MeleeAttack>().Without<CharacterInput>();
    }

    protected override void OnUpdate()
    {
        SetUp();
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                Step(chunk.Entities[i], chunk.Span1[i], ref chunk.Span2[i], ref chunk.Span3[i]);
    }

    private void SetUp()
    {
        Fresh.AddMissing(_noInput, _new, new CharacterInput());
        if (_noState.Count == 0) return;
        foreach (var chunk in _noState.Chunks)
            foreach (var entity in chunk.Entities) _new.Add(entity);
        foreach (var entity in _new)
        {
            var name = entity.Get<MeleeAttack>().HitboxName;
            var hitbox = string.IsNullOrEmpty(name) ? default : hitboxes.Find(entity, name);
            if (!hitbox.IsAlive)
            {
                if (!entity.Has<Hitbox>()) entity.Add(new Hitbox { Name = OwnHitbox, Team = Team.Of(entity) });
                hitbox = entity;
            }
            entity.Add(new AttackState { Hitbox = hitbox });
        }
        _new.Clear();
    }

    private void Step(Entity entity, in MeleeAttack attack, ref CharacterInput input, ref AttackState state)
    {
        ref var button = ref attack.Button == AttackButton.First ? ref input.Attack : ref input.Attack2;
        var pressed = button;
        button = false;
        var able = attack.Enabled && !entity.HasTag<Dead>();
        if (!state.IsAttacking)
        {
            if (!pressed || !able) return;
            state.Time = 0f;
            if (state.Hitbox == entity && string.IsNullOrEmpty(attack.HitboxName)) entity.Get<Hitbox>().Shape = attack.Shape;
            state.Rooted = !attack.CanMove;
            Facing.Turn(entity, input.Aim != Vector3.Zero ? input.Aim : new Vector3(input.Move.X, 0, input.Move.Y)); // strike the way the stick points
            CharacterAnimation.SetTrigger(entity, attack.AnimationTrigger);
            events.Raise(new Attacked(entity, default));
        }
        else state.Time += Delta;

        var time = state.Time;
        if (attack.Timing == AttackTiming.Times && state.Hitbox.IsAlive)
        {
            var on = able && time >= attack.WindUp && time < attack.WindUp + attack.Active;
            if (on != state.Hitbox.Get<Hitbox>().Active)
            {
                if (on) hitboxes.Activate(state.Hitbox);
                else hitboxes.Deactivate(state.Hitbox);
            }
        }
        if (able && time < attack.Duration) return;
        state.Time = -1f;
        state.Rooted = false;
        hitboxes.Deactivate(state.Hitbox);
    }
}

/// <summary>Shoots <see cref="ProjectileAttack"/>s.</summary>
internal sealed class ProjectileAttackSystem(GameplayEvents events, Removals removals) : QuerySystem<ProjectileAttack, CharacterInput, AttackState>
{
    private readonly List<Entity> _new = [], _shooters = [];
    private Query<ProjectileAttack> _noState = null!, _noInput = null!;

    protected override void OnAttach()
    {
        _noState = World.Query<ProjectileAttack>().Without<AttackState>().Without<MeleeAttack>(); // a melee attack adds its own
        _noInput = World.Query<ProjectileAttack>().Without<CharacterInput>();
    }

    protected override void OnUpdate()
    {
        Fresh.AddMissing(_noInput, _new, new CharacterInput());
        Fresh.AddMissing(_noState, _new, new AttackState());
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var attack = ref chunk.Span1[i];
                ref var input = ref chunk.Span2[i];
                ref var state = ref chunk.Span3[i];
                state.Cooldown = MathF.Max(0f, state.Cooldown - Delta);
                ref var button = ref attack.Button == AttackButton.First ? ref input.Attack : ref input.Attack2;
                var pressed = button;
                button = false;
                if (!pressed || !attack.Enabled || state.Cooldown > 0f || chunk.Entities[i].HasTag<Dead>()) continue;
                state.Cooldown = attack.Cooldown;
                _shooters.Add(chunk.Entities[i]);
            }
        foreach (var shooter in _shooters) Shoot(shooter);
        _shooters.Clear();
    }

    private void Shoot(Entity shooter)
    {
        var attack = shooter.Get<ProjectileAttack>();
        var aim = shooter.Get<CharacterInput>().Aim;
        var is2D = shooter.Has<Transform2D>();
        if (is2D) aim.Z = 0f;
        else if (aim != Vector3.Zero) Facing.Turn(shooter, aim);
        var direction = aim.LengthSquared() > 1e-8f ? Vector3.Normalize(aim) : Facing.Of(shooter);
        var from = Vector3.Transform(attack.Muzzle, shooter.ComputeWorldMatrix());

        Entity shot = default;
        if (attack.Prefab.IsValid && Resources.TryGet<Scenes.Scenes>(out var scenes) && scenes.TryGet(attack.Prefab, out var scene)) shot = scenes.Spawn(scene, World);
        if (!shot.IsAlive) shot = World.CreateEntity();
        if (!shot.Has<Projectile>()) shot.Add(new Projectile { Damage = attack.Damage });
        if (is2D && !shot.Has<Transform2D>()) shot.Add(Transform2D.Identity);
        if (!is2D && !shot.Has<Transform3D>()) shot.Add(Transform3D.Identity);
        shot.EnableInterpolation();
        shot.TeleportToWorld(from);
        if (is2D) shot.Teleport(shot.Get<Transform2D>() with { Rotation = MathF.Atan2(direction.Y, direction.X) });
        else
        {
            var yaw = MathF.Atan2(direction.X, direction.Z);
            var pitch = MathF.Asin(Math.Clamp(-direction.Y, -1f, 1f));
            shot.Teleport(shot.Get<Transform3D>() with { Rotation = Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0) });
        }
        ref var projectile = ref shot.Get<Projectile>();
        projectile.Owner = shooter;
        projectile.Velocity = direction * attack.Speed;
        if (Placed.RootOf(shooter).TryGet<SceneMember>(out var member)) shot.Add(member); // it goes when the level is unloaded
        CharacterAnimation.SetTrigger(shooter, attack.AnimationTrigger);
        events.Raise(new Attacked(shooter, shot));
        if (!(projectile.Lifetime > 0f)) removals.Add(shot);
    }
}

/// <summary>Moves <see cref="Projectile"/>s and finds what they hit on the way.</summary>
internal sealed class ProjectileSystem(GameplayEvents events, CharacterBodies bodies, GameplaySpace space, Damage damage, Removals removals) : GameSystem
{
    private Query<Projectile> _query = null!;

    protected override void OnAttach() => _query = World.Query<Projectile>();

    protected override void OnUpdate()
    {
        if (_query.Count == 0) return;
        bodies.Refresh();
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var projectile = ref chunk.Span1[i];
                var entity = chunk.Entities[i];
                if (projectile.Velocity == Vector3.Zero || !(projectile.Lifetime > 0f)) continue; // placed by hand, or spent
                Fly(entity, ref projectile);
            }
    }

    private void Fly(Entity entity, ref Projectile projectile)
    {
        var is2D = entity.Has<Transform2D>();
        projectile.Velocity.Y += (is2D ? 1f : -1f) * projectile.Gravity * Delta;
        var from = entity.WorldPosition();
        var to = from + projectile.Velocity * Delta;
        var blocked = space.IsBlocked(is2D, from, to, projectile.Owner, out var wall);
        if (blocked) to = wall;
        var path = new WorldShape { Kind = CombatShapeKind.Capsule, A = from, B = to, Center = (from + to) * 0.5f, Radius = projectile.Radius, Bound = Vector3.Distance(from, to) * 0.5f + projectile.Radius };
        var victim = bodies.Sweep(path, from, projectile.Owner, out var point);
        Move(entity, victim.IsAlive ? point : to);
        projectile.Lifetime -= Delta;
        if (victim.IsAlive)
        {
            damage.Deal(new DamageInfo
            {
                Victim = victim, Source = projectile.Owner, Amount = projectile.Damage, Cause = DamageCause.Projectile, Point = point,
                Push = Vector3.Normalize(projectile.Velocity) * projectile.Push,
            });
            events.Raise(new ProjectileHit(entity, victim, point));
        }
        else if (blocked) events.Raise(new ProjectileHit(entity, default, wall));
        else if (projectile.Lifetime > 0f) return;
        projectile.Lifetime = 0f;
        removals.Add(entity);
    }

    private static void Move(Entity entity, Vector3 world)
    {
        if (entity.Has<Transform2D>()) entity.Get<Transform2D>().Position = new Vector2(world.X, world.Y);
        else if (entity.Has<Transform3D>()) entity.Get<Transform3D>().Position = world; // always a root
    }
}
