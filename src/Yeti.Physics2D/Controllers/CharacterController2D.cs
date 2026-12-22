using System.Numerics;
using Yeti.Scenes;

namespace Yeti.Physics2D;

/// <summary>The shape of a <see cref="CharacterController2D"/>.</summary>
public enum ControllerShape2D
{
    /// <summary>A capsule fitting <see cref="CharacterController2D.Size"/>, its long axis along <see cref="CharacterController2D.Up"/>.</summary>
    Capsule,

    /// <summary>A box of <see cref="CharacterController2D.Size"/>, its height along <see cref="CharacterController2D.Up"/>.</summary>
    Box,
}

/// <summary>Which sides of a <see cref="CharacterController2D"/> touched something during a move.</summary>
[Flags]
public enum CollisionFlags2D
{
    /// <summary>Nothing was touched.</summary>
    None = 0,

    /// <summary>A wall or a slope too steep to walk.</summary>
    Sides = 1,

    /// <summary>A ceiling: a surface facing down at least as steeply as walkable ground faces up.</summary>
    Above = 2,

    /// <summary>Walkable ground (also set while <see cref="CharacterControllerState2D.IsGrounded"/>).</summary>
    Below = 4,
}

/// <summary>
/// A kinematic character controller: a capsule or box moved by <see cref="PhysicsWorld2D.Move(Entity, Vector2, bool)"/>
/// with shape casts, not by forces. It slides along walls, walks up slopes up to <see cref="SlopeLimit"/>, climbs steps
/// up to <see cref="StepHeight"/>, sticks to the ground over small drops, rides moving platforms and pushes dynamic
/// bodies. Plain data, saved in scenes. Needs a <see cref="Transforms.Transform2D"/>. Lengths are in pixels.
/// </summary>
/// <remarks>
/// <para>
/// Gravity, jumping, speeds and acceleration are the game's: compute a velocity, then call <c>Move(entity, velocity *
/// Delta)</c> once per fixed step, even when standing still (that is when platforms carry it and the ground state is
/// refreshed). The result lands in <see cref="CharacterControllerState2D"/>, which the physics step adds if missing.
/// </para>
/// <para>
/// The controller gets a kinematic body of its shape, so raycasts, triggers, other controllers and dynamic bodies see
/// it. Its shape never rotates with the entity. Use it without a <see cref="RigidBody2D"/> or <see cref="Collider2D"/>.
/// It may be a child, such as prefab content under its linked instance's root: it moves in world space and keeps its
/// position relative to the parent; a moving parent carries it unswept, like a teleport (see
/// <see cref="PhysicsWorld2D.Move"/>), so parent it to placement roots and stand on moving platforms instead.
/// </para>
/// <para>
/// <c>new CharacterController2D()</c> has the documented defaults; <c>default(CharacterController2D)</c> is degenerate
/// (zero sizes and a zero mask) and collides with nothing. Changes apply on the next move or physics step.
/// </para>
/// </remarks>
public struct CharacterController2D : IComponent
{
    /// <summary>The shape. <see cref="ControllerShape2D.Capsule"/> by default.</summary>
    public ControllerShape2D Shape;

    /// <summary>Full width x height in pixels, the height along <see cref="Up"/>. 32 x 64 by default (1 x 2 m at the default 32 px per meter).</summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 Size;

    /// <summary>The shape's center relative to the entity position, in world axes (pixels). Zero by default.</summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 Offset;

    /// <summary>Which way is up. (0, -1) by default, because Yeti 2D is +Y down (D-015).</summary>
    public Vector2 Up;

    /// <summary>The steepest walkable slope in degrees (0 to 90). Steeper surfaces are walls: the controller slides down them. 45 by default.</summary>
    [Range(0, 90), Unit(FieldUnit.Degrees)]
    public float SlopeLimit;

    /// <summary>The highest ledge, in pixels, the controller climbs while grounded. 0 turns stepping off. 8 by default.</summary>
    [Range(0), Unit(FieldUnit.Pixels)]
    public float StepHeight;

    /// <summary>
    /// The gap, in pixels, the controller keeps from surfaces so its casts never start inside them. Values below 1 cm
    /// (0.32 px at 32 px per meter) are raised to it, Box2D's tolerance. 0.5 by default.
    /// </summary>
    [Range(0), Unit(FieldUnit.Pixels)]
    public float SkinWidth;

    /// <summary>How far down, in pixels, a grounded controller that isn't moving up looks for ground to stick to. 0 turns snapping off. 8 by default.</summary>
    [Range(0), Unit(FieldUnit.Pixels)]
    public float SnapToGround;

    /// <summary>The most casts per move phase (up, sideways, down): how many surfaces one move can slide along. At least 1. 5 by default.</summary>
    [Range(1)]
    public int MaxIterations;

    /// <summary>The collision categories the controller's body belongs to (bit flags). 1 by default.</summary>
    public uint Category;

    /// <summary>The categories it collides with (bit flags). All by default. As with colliders, both sides' masks must agree.</summary>
    public uint Mask;

    /// <summary>Whether it pushes the dynamic bodies it walks into (not the ones it stands on). True by default.</summary>
    public bool PushDynamicBodies;

    /// <summary>
    /// How hard it pushes, in kilograms: a blocked push hits like a body of this mass moving at the controller's speed.
    /// 1 by default.
    /// </summary>
    [Range(0), Unit(FieldUnit.Kilograms)]
    public float PushStrength;

    /// <summary>Whether standing on a moving body (kinematic or dynamic) carries the controller with it, turning included. True by default.</summary>
    public bool RidePlatforms;

    /// <summary>The default <see cref="MaxPlatformCarry"/>: 64 px per move (3840 px/s at 60 steps a second).</summary>
    public const float DefaultMaxPlatformCarry = 64f;

    /// <summary>
    /// The farthest a platform can carry the controller in one move, in pixels. A platform that moved farther since the
    /// last move (it was teleported, or respawned) is let go of instead: the controller loses its ground and gets no
    /// <see cref="CharacterControllerState2D.PlatformVelocity"/>. Smaller carries are swept like any motion, so a
    /// platform can't push the controller through a wall. Not positive (or NaN): <see cref="DefaultMaxPlatformCarry"/>;
    /// <see cref="float.PositiveInfinity"/> never lets go.
    /// </summary>
    [Range(0), Unit(FieldUnit.Pixels)]
    public float MaxPlatformCarry;

    /// <summary>A capsule controller with the documented defaults.</summary>
    public CharacterController2D()
    {
        Shape = ControllerShape2D.Capsule;
        Size = new Vector2(32, 64);
        Up = new Vector2(0, -1);
        SlopeLimit = 45f;
        StepHeight = 8f;
        SkinWidth = 0.5f;
        SnapToGround = 8f;
        MaxIterations = 5;
        Category = 1;
        Mask = uint.MaxValue;
        PushDynamicBodies = true;
        PushStrength = 1f;
        RidePlatforms = true;
        MaxPlatformCarry = DefaultMaxPlatformCarry;
    }

    /// <summary>A capsule controller fitting <paramref name="size"/> (width x height, px), with the other defaults.</summary>
    public static CharacterController2D Capsule(Vector2 size) => new() { Size = size };

    /// <summary>A box controller of <paramref name="size"/> (width x height, px), with the other defaults.</summary>
    public static CharacterController2D Box(Vector2 size) => new() { Shape = ControllerShape2D.Box, Size = size };
}

/// <summary>
/// What the last <see cref="PhysicsWorld2D.Move(Entity, Vector2, bool)"/> found. Written by the move and added by the
/// physics step to every <see cref="CharacterController2D"/> entity that lacks it; read it, don't write it, except to
/// restore a saved state.
/// </summary>
/// <remarks>
/// <b>Prediction:</b> a predicted controller replays from its <see cref="Transforms.Transform2D"/> position
/// and this component, so replicate both. Nothing else carries over between moves. Platforms aren't rewound: a replay
/// rides them where they are now, so the first replayed move carries the platform's whole motion since the
/// acknowledged state (<see cref="PlatformPosition"/>), and the later replayed moves carry none. Over a long replay on a
/// fast platform that can exceed <see cref="CharacterController2D.MaxPlatformCarry"/>, in which case the replay lets go
/// of the platform; raise the limit if your platforms are fast and your replays long.
/// </remarks>
[Transient]
public struct CharacterControllerState2D : IComponent
{
    /// <summary>Whether it stands on walkable ground (within twice the skin width).</summary>
    public bool IsGrounded;

    /// <summary>The ground's surface normal (+Y down, so flat ground is (0, -1) with the default up); zero when not grounded.</summary>
    public Vector2 GroundNormal;

    /// <summary>The point where it touches the ground, in pixels; zero when not grounded.</summary>
    public Vector2 GroundPoint;

    /// <summary>The entity it stands on; <c>default</c> when not grounded.</summary>
    public Entity GroundEntity;

    /// <summary>The actual velocity over the last move in px/s (platform motion included): the distance moved over the fixed delta.</summary>
    public Vector2 Velocity;

    /// <summary>The velocity the platform carried it with during the last move, px/s. Add it to a jump to leave a moving platform with its speed.</summary>
    public Vector2 PlatformVelocity;

    /// <summary>Which sides touched something during the last move.</summary>
    public CollisionFlags2D CollisionFlags;

    /// <summary>True for the move that went from airborne to grounded.</summary>
    public bool JustLanded;

    /// <summary>True for the move that went from grounded to airborne (walking off a ledge or jumping).</summary>
    public bool JustLeftGround;

    /// <summary>The ground body's position at the end of the last move (pixels), which the next move compares against to ride it.</summary>
    public Vector2 PlatformPosition;

    /// <summary>The ground body's rotation at the end of the last move, in radians.</summary>
    public float PlatformRotation;
}

/// <summary>
/// A controller touched something during <see cref="PhysicsWorld2D.Move(Entity, Vector2, bool)"/>. Raised on the scripts
/// (<see cref="Scripting.IScriptHandler{TEvent}"/>) of both entities, once per entity pair and move, and listed in
/// <see cref="PhysicsWorld2D.ControllerHits"/>.
/// </summary>
/// <remarks>Raised inside the move call, so in the game system that moves the controller. Not raised when the move passes <c>sideEffects: false</c>.</remarks>
public readonly struct ControllerHit2D
{
    /// <summary>The entity whose scripts receive the event.</summary>
    public readonly Entity Self;

    /// <summary>The other entity: the obstacle when <see cref="SelfIsController"/>, the controller otherwise.</summary>
    public readonly Entity Other;

    /// <summary>True when <see cref="Self"/> is the controller.</summary>
    public readonly bool SelfIsController;

    /// <summary>The contact point in pixels.</summary>
    public readonly Vector2 Point;

    /// <summary>The obstacle's surface normal, pointing towards the controller (+Y down).</summary>
    public readonly Vector2 Normal;

    /// <summary>The direction the controller was moving when it hit.</summary>
    public readonly Vector2 MoveDirection;

    /// <summary>How far it was trying to move in that direction, in pixels.</summary>
    public readonly float MoveLength;

    internal ControllerHit2D(Entity self, Entity other, bool selfIsController, Vector2 point, Vector2 normal, Vector2 moveDirection, float moveLength)
    {
        Self = self;
        Other = other;
        SelfIsController = selfIsController;
        Point = point;
        Normal = normal;
        MoveDirection = moveDirection;
        MoveLength = moveLength;
    }

    internal ControllerHit2D Swapped() => new(Other, Self, !SelfIsController, Point, Normal, MoveDirection, MoveLength);
}

/// <summary>
/// Optional coyote time and jump buffering for game code: a jump still works a moment after walking off a ledge, and a
/// press a moment before landing jumps on landing. Plain data (a component, so it can be saved and replicated with
/// a predicted player); nothing in the engine reads it.
/// </summary>
/// <remarks>
/// <code>
/// ref var assist = ref player.Get&lt;JumpAssist2D&gt;();
/// if (assist.Update(state.IsGrounded, jump.WasPressedFixed, Delta)) velocity.Y = -jumpSpeed;
/// </code>
/// </remarks>
public struct JumpAssist2D : IComponent
{
    /// <summary>Seconds after leaving the ground during which a jump still counts. 0.1 by default.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float CoyoteTime;

    /// <summary>Seconds a jump press is remembered while it can't jump yet. 0.1 by default.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float BufferTime;

    /// <summary>Coyote time left, in seconds (runtime state).</summary>
    public float CoyoteLeft;

    /// <summary>Buffered press time left, in seconds (runtime state).</summary>
    public float BufferLeft;

    /// <summary>Both windows at 0.1 s.</summary>
    public JumpAssist2D()
    {
        CoyoteTime = 0.1f;
        BufferTime = 0.1f;
    }

    /// <summary>
    /// Advances the timers by one step and says whether to jump now: a press (this step or buffered) while grounded or
    /// within coyote time. A jump consumes both windows.
    /// </summary>
    /// <param name="grounded">Whether the character is on the ground this step.</param>
    /// <param name="pressed">Whether jump was pressed this step (use the fixed-step edge).</param>
    /// <param name="delta">The step's length in seconds.</param>
    public bool Update(bool grounded, bool pressed, float delta)
    {
        var want = pressed || BufferLeft > 0f;
        var can = grounded || CoyoteLeft > 0f;
        if (want && can)
        {
            BufferLeft = 0f;
            CoyoteLeft = 0f;
            return true;
        }
        BufferLeft = pressed ? BufferTime : MathF.Max(BufferLeft - delta, 0f);
        CoyoteLeft = grounded ? CoyoteTime : MathF.Max(CoyoteLeft - delta, 0f);
        return false;
    }
}
