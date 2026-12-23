using System.Numerics;
using Yeti.Animation;
using Yeti.Combat;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>Which way a <see cref="CharacterMover3D"/> turns.</summary>
public enum MoverFacing
{
    /// <summary>The way it walks.</summary>
    Movement,

    /// <summary>The way its camera looks, for first person and strafing.</summary>
    View,

    /// <summary>It doesn't turn by itself.</summary>
    Nothing,
}

/// <summary>
/// Walks, runs, jumps and falls: moves a 3D character where its <see cref="CharacterInput"/> says, on slopes, steps and
/// moving platforms, through its <see cref="CharacterController3D"/> (which has the body's size, and is added when missing).
/// </summary>
/// <remarks>
/// With <see cref="PlayerControl"/> the player drives it; with <c>PatrolChase</c> it is an enemy. It sets "speed", "grounded"
/// and "jump" for the animation graph (<see cref="CharacterAnimation"/>). Change how it steers, jumps or falls with your own
/// <see cref="MoveRules3D"/>. Announces <see cref="Jumped"/> and <see cref="Landed"/>.
/// </remarks>
[SceneName("yeti.gameplay.character-mover-3d")]
public struct CharacterMover3D : IComponent
{
    /// <summary>Whether it moves. Off, it is left exactly where it is.</summary>
    public bool Enabled;

    /// <summary>Walking speed. 2 by default.</summary>
    [Header("Ground")]
    [Range(0, SoftMax = 15), Unit(FieldUnit.MetersPerSecond)]
    public float WalkSpeed;

    /// <summary>Running speed. 5 by default.</summary>
    [Range(0, SoftMax = 20), Unit(FieldUnit.MetersPerSecond)]
    public float RunSpeed;

    /// <summary>When it runs: while the run button is held, or always except then.</summary>
    public RunsWhen Runs;

    /// <summary>How fast it speeds up and slows down on the ground. Higher feels snappier. 40 by default.</summary>
    [Range(0, SoftMax = 100), Unit(FieldUnit.MetersPerSecondSquared)]
    public float Acceleration;

    /// <summary>How much of that it has in the air: 0% can't steer a jump, 100% steers as on the ground. 30% by default.</summary>
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float AirControl;

    /// <summary>Which way it turns: where it walks, where its camera looks, or not at all.</summary>
    [Header("Turning")]
    public MoverFacing Faces;

    /// <summary>How fast it turns. 720° a second by default.</summary>
    [ShowIf(nameof(Faces), MoverFacing.Movement), Range(0, SoftMax = 1440), Unit(FieldUnit.DegreesPerSecond)]
    public float TurnSpeed;

    /// <summary>How high it jumps; 0 for not at all. 1.2 by default.</summary>
    [Header("Jumping and falling")]
    [Range(0, SoftMax = 10), Unit(FieldUnit.Meters)]
    public float JumpHeight;

    /// <summary>How strongly it is pulled down. Games feel better with more than the real 9.8. 20 by default.</summary>
    [Range(0, SoftMax = 60), Unit(FieldUnit.MetersPerSecondSquared)]
    public float Gravity;

    /// <summary>The fastest it falls. 30 by default.</summary>
    [Range(0, SoftMax = 100), Unit(FieldUnit.MetersPerSecond)]
    public float MaxFallSpeed;

    /// <summary>For how long after walking off a ledge it can still jump ("coyote time").</summary>
    [Range(0, SoftMax = 0.5), Unit(FieldUnit.Seconds)]
    public float LateJump;

    /// <summary>A jump pressed this long before landing still counts.</summary>
    [Range(0, SoftMax = 0.5), Unit(FieldUnit.Seconds)]
    public float EarlyJump;

    /// <summary>A person: walks at 2 and runs at 5 m/s, and jumps 1.2 m high.</summary>
    public CharacterMover3D()
    {
        Enabled = true;
        WalkSpeed = 2f;
        RunSpeed = 5f;
        Acceleration = 40f;
        AirControl = 0.3f;
        TurnSpeed = 720f;
        JumpHeight = 1.2f;
        Gravity = 20f;
        MaxFallSpeed = 30f;
        LateJump = 0.1f;
        EarlyJump = 0.1f;
    }

    /// <summary>The speed to leave the ground with to jump <see cref="JumpHeight"/> high.</summary>
    public readonly float JumpSpeed => MathF.Sqrt(2f * MathF.Max(Gravity, 0f) * MathF.Max(JumpHeight, 0f));
}

/// <summary>How a character moves now. Added by the mover; for prediction, it is all the mover remembers besides the controller's state.</summary>
[Transient]
public struct CharacterMotion3D : IComponent
{
    /// <summary>Its velocity, without the platform's, in m/s.</summary>
    [Unit(FieldUnit.MetersPerSecond)]
    public Vector3 Velocity;

    /// <summary>Seconds left to jump after leaving the ground.</summary>
    public float LateLeft;

    /// <summary>Seconds left for an early jump press to count.</summary>
    public float EarlyLeft;

    /// <summary>How many jumps it made since it last stood on the ground, for double jumps.</summary>
    public int Jumps;
}

/// <summary>What the <see cref="MoveRules3D"/> know about a character's step.</summary>
/// <param name="Entity">The character.</param>
/// <param name="Mover">Its settings.</param>
/// <param name="Input">What it wants. A jump pressed this step is in <see cref="CharacterInput.Jump"/>.</param>
/// <param name="Ground">What it stands on, from the end of the last step.</param>
/// <param name="Delta">The step's length in seconds.</param>
public readonly record struct MoveStep3D(Entity Entity, CharacterMover3D Mover, CharacterInput Input, CharacterControllerState3D Ground, float Delta);

/// <summary>
/// How <see cref="CharacterMover3D"/> steers, jumps and falls. Replace a part with a subclass in the resources; the mover keeps
/// doing the rest:
/// <code>
/// sealed class DoubleJump : MoveRules3D
/// {
///     public override bool Jumps(in MoveStep3D step, ref CharacterMotion3D motion) =>
///         base.Jumps(step, ref motion) || (step.Input.Jump &amp;&amp; !step.Ground.IsGrounded &amp;&amp; motion.Jumps &lt; 2);
/// }
/// app.Resources.Insert&lt;MoveRules3D&gt;(new DoubleJump());
/// </code>
/// The rules serve every mover; look at <see cref="MoveStep3D.Entity"/> to treat one differently.
/// </summary>
public class MoveRules3D
{
    /// <summary>The horizontal velocity after this step: towards where the stick points, at the mover's acceleration.</summary>
    public virtual Vector3 Steer(in MoveStep3D step, in CharacterMotion3D motion)
    {
        var mover = step.Mover;
        var stick = step.Input.Move;
        if (stick.LengthSquared() > 1f) stick = Vector2.Normalize(stick);
        var run = mover.Runs == RunsWhen.Always || step.Input.Run == (mover.Runs == RunsWhen.Held);
        var change = new Vector3(stick.X, 0, stick.Y) * (run ? mover.RunSpeed : mover.WalkSpeed) - motion.Velocity with { Y = 0 };
        var most = mover.Acceleration * (step.Ground.IsGrounded ? 1f : mover.AirControl) * step.Delta;
        var length = change.Length();
        return motion.Velocity with { Y = 0 } + (length > most ? change * (most / length) : change);
    }

    /// <summary>Whether it jumps now: pressed on the ground, just after leaving it, or just before landing.</summary>
    public virtual bool Jumps(in MoveStep3D step, ref CharacterMotion3D motion)
    {
        var grounded = step.Ground.IsGrounded;
        if ((step.Input.Jump || motion.EarlyLeft > 0f) && (grounded || motion.LateLeft > 0f))
        {
            motion.EarlyLeft = motion.LateLeft = 0f;
            return true;
        }
        motion.EarlyLeft = step.Input.Jump ? step.Mover.EarlyJump : MathF.Max(motion.EarlyLeft - step.Delta, 0f);
        motion.LateLeft = grounded ? step.Mover.LateJump : MathF.Max(motion.LateLeft - step.Delta, 0f);
        return false;
    }

    /// <summary>The upward speed of a jump. By default enough for the mover's jump height.</summary>
    public virtual float JumpSpeed(in MoveStep3D step, in CharacterMotion3D motion) => step.Mover.JumpSpeed;

    /// <summary>The vertical speed after this step without a jump: gravity in the air, 0 on the ground.</summary>
    public virtual float Fall(in MoveStep3D step, in CharacterMotion3D motion) =>
        step.Ground.IsGrounded && motion.Velocity.Y <= 0f ? 0f : MathF.Max(motion.Velocity.Y - step.Mover.Gravity * step.Delta, -step.Mover.MaxFallSpeed);
}

/// <summary>Moves every <see cref="CharacterMover3D"/>, after the physics step.</summary>
internal sealed class CharacterMoverSystem3D(PhysicsWorld3D physics, GameplayEvents events) : GameSystem
{
    private readonly List<Entity> _movers = [];
    private Query<CharacterMover3D, Transform3D> _query = null!;
    private Query<CharacterMover3D, Transform3D> _fresh = null!;

    protected override void OnAttach()
    {
        _query = World.Query<CharacterMover3D, Transform3D>();
        _fresh = World.Query<CharacterMover3D, Transform3D>().Without<CharacterMotion3D>();
    }

    protected override void OnUpdate()
    {
        var rules = Resources.Get<MoveRules3D>();
        // Moving raises controller hits on scripts, which may change the world: not while iterating.
        _movers.Clear();
        foreach (var chunk in _query.Chunks)
            foreach (var entity in chunk.Entities) _movers.Add(entity);
        foreach (var entity in _movers)
            if (entity.IsAlive && entity.TryGet<CharacterMover3D>(out var mover) && mover.Enabled && entity.Has<CharacterMotion3D>() && entity.Has<CharacterController3D>() && !entity.Has<RigidBody3D>())
                Step(entity, mover, rules);
    }

    /// <summary>Gives new characters a controller, input, motion, and a body for things to touch.</summary>
    public void SetUp()
    {
        if (_fresh.Count == 0) return;
        _movers.Clear();
        foreach (var chunk in _fresh.Chunks)
            foreach (var entity in chunk.Entities) _movers.Add(entity);
        foreach (var entity in _movers)
        {
            if (!entity.Has<CharacterController3D>()) entity.Add(new CharacterController3D { Radius = 0.4f, Height = 1.8f, Offset = new Vector3(0, 0.9f, 0) });
            if (!entity.Has<CharacterInput>()) entity.Add(new CharacterInput());
            if (!CharacterBodies.HasBody(entity))
            {
                var controller = entity.Get<CharacterController3D>();
                // The controller ignores the entity's scale; the hurtbox doesn't.
                var scale = MathF.Max(MathF.Abs(entity.Get<Transform3D>().Scale.Y), 1e-3f);
                var center = controller.Offset / scale;
                entity.Add(new Hurtbox(controller.Shape == ControllerShape3D.Box
                    ? CombatShape.Box(controller.Size / scale, center)
                    : CombatShape.Capsule(controller.Radius / scale, controller.Height / scale, center))
                { Team = Team.Of(entity) });
            }
            entity.Add(new CharacterSpeed());
            entity.Add(new CharacterMotion3D());
        }
    }

    private void Step(Entity entity, in CharacterMover3D mover, MoveRules3D rules)
    {
        ref var input = ref entity.Get<CharacterInput>();
        var wants = input;
        input.Jump = false;
        input.Push = Vector3.Zero;
        entity.TryGet<CharacterControllerState3D>(out var ground);
        if (entity.HasTag<Dead>() || (entity.TryGet<AttackState>(out var attack) && attack.Rooted)) wants = new CharacterInput { ViewYaw = wants.ViewYaw, Push = wants.Push };

        var motion = entity.Get<CharacterMotion3D>();
        if (ground.IsGrounded && motion.Velocity.Y <= 0f) motion.Jumps = 0;
        var step = new MoveStep3D(entity, mover, wants, ground, Delta);
        var across = rules.Steer(step, motion) with { Y = 0 };
        var jumped = mover.JumpHeight > 0f && rules.Jumps(step, ref motion);
        float up;
        if (jumped)
        {
            up = rules.JumpSpeed(step, motion);
            motion.Jumps++;
            if (ground.IsGrounded) (across, up) = (across + ground.PlatformVelocity with { Y = 0 }, up + MathF.Max(ground.PlatformVelocity.Y, 0f)); // leave with the platform's speed
        }
        else up = rules.Fall(step, motion);
        motion.Velocity = across with { Y = up } + wants.Push;

        var flags = physics.Move(entity, motion.Velocity * Delta);
        if (!entity.IsAlive || !entity.Has<CharacterMotion3D>()) return; // a hit's script removed it
        if ((flags & CollisionFlags3D.Above) != 0 && motion.Velocity.Y > 0f) motion.Velocity.Y = 0f;
        entity.Get<CharacterMotion3D>() = motion;
        entity.TryGet<CharacterControllerState3D>(out var after);

        if (after.IsGrounded && after.GroundEntity.IsAlive && after.GroundEntity.Has<MovingPlatformState>()) after.GroundEntity.Get<MovingPlatformState>().Ridden = true;
        if (mover.Faces == MoverFacing.Movement) Facing.Turn(entity, new Vector3(wants.Move.X, 0, wants.Move.Y), mover.TurnSpeed * Delta);
        else if (mover.Faces == MoverFacing.View)
        {
            var (sin, cos) = MathF.SinCos(wants.ViewYaw * (MathF.PI / 180f));
            Facing.Turn(entity, new Vector3(-sin, 0, -cos));
        }

        if (jumped) events.Raise(new Jumped(entity));
        if (after.IsGrounded && !ground.IsGrounded && motion.Velocity.Y < 0f) events.Raise(new Landed(entity, after.GroundEntity, -motion.Velocity.Y));
        var speed = new CharacterSpeed { Value = ((after.Velocity - after.PlatformVelocity) with { Y = 0 }).Length(), OnGround = after.IsGrounded };
        entity.Set(speed);
        if (CharacterAnimation.Find(entity) is not { IsAlive: true } animated) return;
        ref var parameters = ref animated.Get<AnimationParameters>();
        parameters.SetFloat(CharacterAnimation.Speed, speed.Value);
        parameters.SetBool(CharacterAnimation.Grounded, after.IsGrounded);
        if (jumped) parameters.SetTrigger(CharacterAnimation.Jump);
    }
}

/// <summary>Sets new movers up at the start of the step.</summary>
internal sealed class CharacterMoverSetup3D(CharacterMoverSystem3D movers) : GameSystem
{
    protected override void OnUpdate() => movers.SetUp();
}

/// <summary>
/// The 3D part of <see cref="GameplayPlugin"/>: <see cref="CharacterMover3D"/>, and walls that stop projectiles and sight. Add it
/// after <see cref="GameplayPlugin"/> and <see cref="Physics3DPlugin"/>.
/// </summary>
public sealed class GameplayPhysics3DPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var events = app.Resources.Require<GameplayEvents>(nameof(GameplayPhysics3DPlugin), "Add GameplayPlugin before it.");
        var physics = app.Resources.Require<PhysicsWorld3D>(nameof(GameplayPhysics3DPlugin), "Add Physics3DPlugin before it.");
        app.Resources.GetOrInsert(static () => new MoveRules3D());
        app.Resources.Get<GameplaySpace>().Solid3D ??= (Vector3 from, Vector3 to, Entity ignore, out Vector3 point) => IsSolid(physics, from, to, out point);
        app.Resources.Get<GameplaySpace>().Sweep3D ??= (Vector3 from, Vector3 direction, float distance, float radius, uint mask, out float free) =>
            IsInTheWay(physics, app.Resources.Get<GameplaySpace>(), from, direction, distance, radius, mask, out free);
        app.Resources.Get<GameplaySpace>().Surface3D ??= at => SurfaceUnder(physics, at);
        if (!app.Resources.Get<GameplayConfig>().Movement) return;
        var movers = new CharacterMoverSystem3D(physics, events);
        app.AddSystem(Phase.FixedUpdate, new CharacterMoverSetup3D(movers), GameplayOrder.Setup + 1);
        app.AddSystem(Phase.FixedUpdate, movers, GameplayOrder.Movement);
    }

    /// <summary>What the ground under a character's feet is made of.</summary>
    private static Surfaces.SurfaceMaterial SurfaceUnder(PhysicsWorld3D physics, Vector3 feet)
    {
        var from = feet + new Vector3(0, 0.5f, 0);
        for (var (i, left) = (0, 1.5f); i < 8 && left > 0f; i++)
        {
            if (!physics.Raycast(from, -Vector3.UnitY, left, out var hit)) return default;
            if (!hit.Entity.IsAlive || !IsCharacter(hit.Entity)) return physics.SurfaceOf(hit);
            from.Y -= hit.Distance + 0.05f;
            left -= hit.Distance + 0.05f;
        }
        return default;
    }

    /// <summary>The first thing between two points that isn't a character.</summary>
    private static bool IsSolid(PhysicsWorld3D physics, Vector3 from, Vector3 to, out Vector3 point)
    {
        point = default;
        var way = to - from;
        var length = way.Length();
        if (length < 1e-5f) return false;
        way /= length;
        for (var i = 0; i < 16 && length > 0f; i++)
        {
            if (!physics.Raycast(from, way, length, out var hit)) return false;
            if (!hit.Entity.IsAlive || !IsCharacter(hit.Entity))
            {
                point = hit.Point;
                return true;
            }
            var past = hit.Distance + 0.05f; // go on inside or behind the character
            from += way * past;
            length -= past;
        }
        return false;
    }

    /// <summary>Whether a wall is in the camera's way: anything solid but characters and scattered things.</summary>
    private static bool IsInTheWay(PhysicsWorld3D physics, GameplaySpace space, Vector3 from, Vector3 direction, float distance, float radius, uint mask, out float free)
    {
        free = distance;
        var gone = 0f;
        for (var i = 0; i < 16 && gone < distance; i++)
        {
            if (!physics.SphereCast(from + direction * gone, direction, distance - gone, radius, mask, out var hit)) return false;
            free = gone + hit.Distance;
            // Trees and rocks of a scatter set are no walls: a camera that jumps in front of every trunk can't be watched.
            if (!hit.Entity.IsAlive || (!IsCharacter(hit.Entity) && !hit.Entity.Has<ScatterCollider>() && space.CameraSeesThrough?.Invoke(hit.Entity) != true)) return true;
            gone = free + 0.05f;
        }
        return false;
    }

    private static bool IsCharacter(Entity entity) => entity.Has<CharacterController3D>() || entity.Has<Projectile>() || (entity.Has<Hurtbox>() && entity.Has<Health>());
}
