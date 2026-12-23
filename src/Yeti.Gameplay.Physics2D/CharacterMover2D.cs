using System.Numerics;
using Yeti.Animation;
using Yeti.Combat;
using Yeti.Physics2D;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>How a <see cref="CharacterMover2D"/> gets around.</summary>
public enum MoveStyle2D
{
    /// <summary>Seen from the side: left and right, jumping and falling.</summary>
    Platformer,

    /// <summary>Seen from above: every direction, without gravity.</summary>
    TopDown,
}

/// <summary>How a <see cref="CharacterMover2D"/> shows which way it goes.</summary>
public enum MoverFacing2D
{
    /// <summary>It is mirrored when it goes left (its scale's X turns negative), with its children and attacks.</summary>
    Flip,

    /// <summary>It turns to point its +X where it goes.</summary>
    Rotate,

    /// <summary>It doesn't.</summary>
    Nothing,
}

/// <summary>
/// Walks, runs, jumps and falls in 2D: moves a character where its <see cref="CharacterInput"/> says, as a platformer or from
/// above, through its <see cref="CharacterController2D"/> (which has the body's size, and is added when missing).
/// </summary>
/// <remarks>
/// Speeds and lengths are in pixels. It sets "speed", "grounded" and "jump" for animation (<see cref="CharacterAnimation"/>).
/// Change how it steers, jumps or falls with your own <see cref="MoveRules2D"/>. Announces <see cref="Jumped"/> and
/// <see cref="Landed"/>.
/// </remarks>
[SceneName("yeti.gameplay.character-mover-2d")]
public struct CharacterMover2D : IComponent
{
    /// <summary>Whether it moves. Off, it is left exactly where it is.</summary>
    public bool Enabled;

    /// <summary>Seen from the side, with gravity and jumps, or from above, without.</summary>
    public MoveStyle2D Style;

    /// <summary>Walking speed. 120 by default.</summary>
    [Header("Ground")]
    [Range(0, SoftMax = 600), Unit("px/s")]
    public float WalkSpeed;

    /// <summary>Running speed. 260 by default.</summary>
    [Range(0, SoftMax = 1000), Unit("px/s")]
    public float RunSpeed;

    /// <summary>When it runs: while the run button is held, or always except then.</summary>
    public RunsWhen Runs;

    /// <summary>How fast it speeds up and slows down on the ground. Higher feels snappier. 2000 by default.</summary>
    [Range(0, SoftMax = 6000), Unit("px/s²")]
    public float Acceleration;

    /// <summary>How much of that it has in the air: 0% can't steer a jump, 100% steers as on the ground. 60% by default.</summary>
    [ShowIf(nameof(Style), MoveStyle2D.Platformer), Range(0, 100), Unit(FieldUnit.Percent)]
    public float AirControl;

    /// <summary>How it shows which way it goes: mirrored, turned, or not at all.</summary>
    public MoverFacing2D Faces;

    /// <summary>How high it jumps; 0 for not at all. 100 by default.</summary>
    [Header("Jumping and falling")]
    [ShowIf(nameof(Style), MoveStyle2D.Platformer), Range(0, SoftMax = 400), Unit(FieldUnit.Pixels)]
    public float JumpHeight;

    /// <summary>How strongly it is pulled down. 1400 by default.</summary>
    [ShowIf(nameof(Style), MoveStyle2D.Platformer), Range(0, SoftMax = 5000), Unit("px/s²")]
    public float Gravity;

    /// <summary>The fastest it falls. 900 by default.</summary>
    [ShowIf(nameof(Style), MoveStyle2D.Platformer), Range(0, SoftMax = 3000), Unit("px/s")]
    public float MaxFallSpeed;

    /// <summary>For how long after walking off a ledge it can still jump ("coyote time").</summary>
    [ShowIf(nameof(Style), MoveStyle2D.Platformer), Range(0, SoftMax = 0.5), Unit(FieldUnit.Seconds)]
    public float LateJump;

    /// <summary>A jump pressed this long before landing still counts.</summary>
    [ShowIf(nameof(Style), MoveStyle2D.Platformer), Range(0, SoftMax = 0.5), Unit(FieldUnit.Seconds)]
    public float EarlyJump;

    /// <summary>A platformer character about 64 pixels tall, that always runs.</summary>
    public CharacterMover2D()
    {
        Enabled = true;
        WalkSpeed = 120f;
        RunSpeed = 260f;
        Runs = RunsWhen.NotHeld;
        Acceleration = 2000f;
        AirControl = 0.6f;
        JumpHeight = 100f;
        Gravity = 1400f;
        MaxFallSpeed = 900f;
        LateJump = 0.1f;
        EarlyJump = 0.1f;
    }

    /// <summary>The speed to leave the ground with to jump <see cref="JumpHeight"/> high.</summary>
    public readonly float JumpSpeed => MathF.Sqrt(2f * MathF.Max(Gravity, 0f) * MathF.Max(JumpHeight, 0f));
}

/// <summary>How a character moves now. Added by the mover; for prediction, it is all the mover remembers besides the controller's state.</summary>
[Transient]
public struct CharacterMotion2D : IComponent
{
    /// <summary>Its velocity, without the platform's, in pixels per second (Y down).</summary>
    [Unit("px/s")]
    public Vector2 Velocity;

    /// <summary>Seconds left to jump after leaving the ground.</summary>
    public float LateLeft;

    /// <summary>Seconds left for an early jump press to count.</summary>
    public float EarlyLeft;

    /// <summary>How many jumps it made since it last stood on the ground, for double jumps.</summary>
    public int Jumps;
}

/// <summary>What the <see cref="MoveRules2D"/> know about a character's step.</summary>
/// <param name="Entity">The character.</param>
/// <param name="Mover">Its settings.</param>
/// <param name="Input">What it wants. A jump pressed this step is in <see cref="CharacterInput.Jump"/>.</param>
/// <param name="Ground">What it stands on, from the end of the last step.</param>
/// <param name="Delta">The step's length in seconds.</param>
public readonly record struct MoveStep2D(Entity Entity, CharacterMover2D Mover, CharacterInput Input, CharacterControllerState2D Ground, float Delta);

/// <summary>
/// How <see cref="CharacterMover2D"/> steers, jumps and falls. Replace a part with a subclass in the resources; the mover keeps
/// doing the rest. The rules serve every mover; look at <see cref="MoveStep2D.Entity"/> to treat one differently.
/// </summary>
public class MoveRules2D
{
    /// <summary>
    /// The velocity after this step that the stick controls: sideways for a platformer (Y is ignored), both ways from above.
    /// </summary>
    public virtual Vector2 Steer(in MoveStep2D step, in CharacterMotion2D motion)
    {
        var mover = step.Mover;
        var platformer = mover.Style == MoveStyle2D.Platformer;
        var stick = step.Input.Move;
        var now = motion.Velocity;
        if (platformer) stick.Y = now.Y = 0f;
        if (stick.LengthSquared() > 1f) stick = Vector2.Normalize(stick);
        var run = mover.Runs == RunsWhen.Always || step.Input.Run == (mover.Runs == RunsWhen.Held);
        var change = stick * (run ? mover.RunSpeed : mover.WalkSpeed) - now;
        var most = mover.Acceleration * (!platformer || step.Ground.IsGrounded ? 1f : mover.AirControl) * step.Delta;
        var length = change.Length();
        return now + (length > most ? change * (most / length) : change);
    }

    /// <summary>Whether it jumps now: pressed on the ground, just after leaving it, or just before landing.</summary>
    public virtual bool Jumps(in MoveStep2D step, ref CharacterMotion2D motion)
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

    /// <summary>The upward speed of a jump (a positive number). By default enough for the mover's jump height.</summary>
    public virtual float JumpSpeed(in MoveStep2D step, in CharacterMotion2D motion) => step.Mover.JumpSpeed;

    /// <summary>The speed down after this step without a jump: gravity in the air, 0 on the ground.</summary>
    public virtual float Fall(in MoveStep2D step, in CharacterMotion2D motion) =>
        step.Ground.IsGrounded && motion.Velocity.Y >= 0f ? 0f : MathF.Min(motion.Velocity.Y + step.Mover.Gravity * step.Delta, step.Mover.MaxFallSpeed);
}

/// <summary>Moves every <see cref="CharacterMover2D"/>, after the physics step.</summary>
internal sealed class CharacterMoverSystem2D(PhysicsWorld2D physics, GameplayEvents events) : GameSystem
{
    private readonly List<Entity> _movers = [];
    private Query<CharacterMover2D, Transform2D> _query = null!;
    private Query<CharacterMover2D, Transform2D> _fresh = null!;

    protected override void OnAttach()
    {
        _query = World.Query<CharacterMover2D, Transform2D>();
        _fresh = World.Query<CharacterMover2D, Transform2D>().Without<CharacterMotion2D>();
    }

    protected override void OnUpdate()
    {
        var rules = Resources.Get<MoveRules2D>();
        // Moving raises controller hits on scripts, which may change the world: not while iterating.
        _movers.Clear();
        foreach (var chunk in _query.Chunks)
            foreach (var entity in chunk.Entities) _movers.Add(entity);
        foreach (var entity in _movers)
            if (entity.IsAlive && entity.TryGet<CharacterMover2D>(out var mover) && mover.Enabled && entity.Has<CharacterMotion2D>() && entity.Has<CharacterController2D>() && !entity.Has<RigidBody2D>())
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
            var topDown = entity.Get<CharacterMover2D>().Style == MoveStyle2D.TopDown;
            if (!entity.Has<CharacterController2D>())
                entity.Add(topDown ? new CharacterController2D { Size = new Vector2(40, 40), StepHeight = 0f, SnapToGround = 0f } : new CharacterController2D());
            if (!entity.Has<CharacterInput>()) entity.Add(new CharacterInput());
            if (!CharacterBodies.HasBody(entity))
            {
                var controller = entity.Get<CharacterController2D>();
                // The controller ignores the entity's scale; the hurtbox doesn't.
                var scale = Vector2.Max(Vector2.Abs(entity.Get<Transform2D>().Scale), new Vector2(1e-3f));
                entity.Add(new Hurtbox(CombatShape.Box(new Vector3(controller.Size / scale, 1f), new Vector3(controller.Offset / scale, 0))) { Team = Team.Of(entity) });
            }
            entity.Add(new CharacterSpeed());
            entity.Add(new CharacterMotion2D());
        }
    }

    private void Step(Entity entity, in CharacterMover2D mover, MoveRules2D rules)
    {
        ref var input = ref entity.Get<CharacterInput>();
        var wants = input;
        input.Jump = false;
        input.Push = Vector3.Zero;
        entity.TryGet<CharacterControllerState2D>(out var ground);
        if (entity.HasTag<Dead>() || (entity.TryGet<AttackState>(out var attack) && attack.Rooted)) wants = new CharacterInput { Push = wants.Push };

        var motion = entity.Get<CharacterMotion2D>();
        if (ground.IsGrounded && motion.Velocity.Y >= 0f) motion.Jumps = 0;
        var step = new MoveStep2D(entity, mover, wants, ground, Delta);
        var velocity = rules.Steer(step, motion);
        var jumped = false;
        if (mover.Style == MoveStyle2D.Platformer)
        {
            jumped = mover.JumpHeight > 0f && rules.Jumps(step, ref motion);
            if (jumped)
            {
                velocity.Y = -rules.JumpSpeed(step, motion);
                motion.Jumps++;
                if (ground.IsGrounded) velocity += new Vector2(ground.PlatformVelocity.X, MathF.Min(ground.PlatformVelocity.Y, 0f)); // leave with the platform's speed
            }
            else velocity.Y = rules.Fall(step, motion);
        }
        motion.Velocity = velocity + new Vector2(wants.Push.X, wants.Push.Y);

        var flags = physics.Move(entity, motion.Velocity * Delta);
        if (!entity.IsAlive || !entity.Has<CharacterMotion2D>()) return; // a hit's script removed it
        if ((flags & CollisionFlags2D.Above) != 0 && motion.Velocity.Y < 0f) motion.Velocity.Y = 0f;
        entity.Get<CharacterMotion2D>() = motion;
        entity.TryGet<CharacterControllerState2D>(out var after);

        if (after.IsGrounded && after.GroundEntity.IsAlive && after.GroundEntity.Has<MovingPlatformState>()) after.GroundEntity.Get<MovingPlatformState>().Ridden = true;
        Face(entity, mover, wants.Move);
        if (jumped) events.Raise(new Jumped(entity));
        if (mover.Style == MoveStyle2D.Platformer && after.IsGrounded && !ground.IsGrounded && motion.Velocity.Y > 0f) events.Raise(new Landed(entity, after.GroundEntity, motion.Velocity.Y));
        var platformer = mover.Style == MoveStyle2D.Platformer;
        var moved = after.Velocity - after.PlatformVelocity;
        var speed = new CharacterSpeed { Value = platformer ? MathF.Abs(moved.X) : moved.Length(), OnGround = after.IsGrounded || !platformer, Sideways = platformer };
        entity.Set(speed);
        if (CharacterAnimation.Find(entity) is not { IsAlive: true } animated) return;
        ref var parameters = ref animated.Get<AnimationParameters>();
        parameters.SetFloat(CharacterAnimation.Speed, speed.Value);
        parameters.SetBool(CharacterAnimation.Grounded, speed.OnGround);
        if (jumped) parameters.SetTrigger(CharacterAnimation.Jump);
    }

    private static void Face(Entity entity, in CharacterMover2D mover, Vector2 way)
    {
        ref var transform = ref entity.Get<Transform2D>();
        if (mover.Faces == MoverFacing2D.Flip && MathF.Abs(way.X) > 0.01f) transform.Scale.X = MathF.CopySign(transform.Scale.X, way.X);
        else if (mover.Faces == MoverFacing2D.Rotate && way.LengthSquared() > 1e-4f) transform.Rotation = MathF.Atan2(way.Y, way.X);
    }
}

/// <summary>Sets new movers up at the start of the step.</summary>
internal sealed class CharacterMoverSetup2D(CharacterMoverSystem2D movers) : GameSystem
{
    protected override void OnUpdate() => movers.SetUp();
}

/// <summary>
/// The 2D part of <see cref="GameplayPlugin"/>: <see cref="CharacterMover2D"/>, and walls that stop projectiles and sight. Add it
/// after <see cref="GameplayPlugin"/> and <see cref="Physics2DPlugin"/>.
/// </summary>
public sealed class GameplayPhysics2DPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var events = app.Resources.Require<GameplayEvents>(nameof(GameplayPhysics2DPlugin), "Add GameplayPlugin before it.");
        var physics = app.Resources.Require<PhysicsWorld2D>(nameof(GameplayPhysics2DPlugin), "Add Physics2DPlugin before it.");
        app.Resources.GetOrInsert(static () => new MoveRules2D());
        app.Resources.Get<GameplaySpace>().Solid2D ??= (Vector3 from, Vector3 to, Entity ignore, out Vector3 point) => IsSolid(physics, from, to, out point);
        if (!app.Resources.Get<GameplayConfig>().Movement) return;
        var movers = new CharacterMoverSystem2D(physics, events);
        app.AddSystem(Phase.FixedUpdate, new CharacterMoverSetup2D(movers), GameplayOrder.Setup + 1);
        app.AddSystem(Phase.FixedUpdate, movers, GameplayOrder.Movement);
    }

    /// <summary>The first thing between two points that isn't a character.</summary>
    private static bool IsSolid(PhysicsWorld2D physics, Vector3 from, Vector3 to, out Vector3 point)
    {
        point = default;
        var at = new Vector2(from.X, from.Y);
        var way = new Vector2(to.X, to.Y) - at;
        var length = way.Length();
        if (length < 1e-3f) return false;
        way /= length;
        for (var i = 0; i < 16 && length > 0f; i++)
        {
            if (!physics.Raycast(at, way, length, out var hit)) return false;
            if (!hit.Entity.IsAlive || !IsCharacter(hit.Entity))
            {
                point = new Vector3(hit.Point, 0);
                return true;
            }
            var past = hit.Fraction * length + 1f; // go on inside or behind the character
            at += way * past;
            length -= past;
        }
        return false;
    }

    private static bool IsCharacter(Entity entity) => entity.Has<CharacterController2D>() || entity.Has<Projectile>() || (entity.Has<Hurtbox>() && entity.Has<Health>());
}
