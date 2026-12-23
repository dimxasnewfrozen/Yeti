using System.Numerics;
using Yeti.Scenes;

namespace Yeti.Physics3D;

/// <summary>The shape of a <see cref="CharacterController3D"/>.</summary>
public enum ControllerShape3D
{
    /// <summary>A capsule of <see cref="CharacterController3D.Radius"/> and <see cref="CharacterController3D.Height"/>, its axis along <see cref="CharacterController3D.Up"/>.</summary>
    Capsule,

    /// <summary>A box of <see cref="CharacterController3D.Size"/>, its Y axis along <see cref="CharacterController3D.Up"/>.</summary>
    Box,
}

/// <summary>Which sides of a <see cref="CharacterController3D"/> touched something during a move.</summary>
[Flags]
public enum CollisionFlags3D
{
    /// <summary>Nothing was touched.</summary>
    None = 0,

    /// <summary>A wall or a slope too steep to walk.</summary>
    Sides = 1,

    /// <summary>A ceiling: a surface facing down at least as steeply as walkable ground faces up.</summary>
    Above = 2,

    /// <summary>Walkable ground (also set while <see cref="CharacterControllerState3D.IsGrounded"/>).</summary>
    Below = 4,
}

/// <summary>
/// A kinematic character controller: a capsule or box moved by <see cref="PhysicsWorld3D.Move(Entity, Vector3, bool)"/>
/// with shape casts, not by forces. It slides along walls, walks up slopes up to <see cref="SlopeLimit"/>, climbs steps
/// up to <see cref="StepHeight"/>, sticks to the ground over small drops, rides moving platforms and pushes dynamic
/// bodies. Plain data, saved in scenes. Needs a <see cref="Transforms.Transform3D"/>.
/// </summary>
/// <remarks>
/// <para>
/// Gravity, jumping, speeds and acceleration are the game's: compute a velocity, then call <c>Move(entity, velocity *
/// Delta)</c> once per fixed step, even when standing still (that is when platforms carry it and the ground state is
/// refreshed). The result lands in <see cref="CharacterControllerState3D"/>, which the physics step adds if missing.
/// </para>
/// <para>
/// The controller gets a kinematic body of its shape, so raycasts, triggers, other controllers and dynamic bodies see
/// it. Its shape never rotates with the entity: <see cref="Transforms.Transform3D.Rotation"/> is free for facing.
/// Use it without a <see cref="RigidBody3D"/> or <see cref="Collider3D"/>. It may be a child, such as prefab content
/// under its linked instance's root: it moves in world space and keeps its position relative to the parent; a moving
/// parent carries it unswept, like a teleport (see <see cref="PhysicsWorld3D.Move"/>), so parent it to placement roots
/// and stand on moving platforms instead.
/// </para>
/// <para>
/// <c>new CharacterController3D()</c> has the documented defaults; <c>default(CharacterController3D)</c> is degenerate
/// (zero sizes and a zero mask) and collides with nothing. Changes apply on the next move or physics step.
/// </para>
/// </remarks>
public struct CharacterController3D : IComponent
{
    /// <summary>The shape. <see cref="ControllerShape3D.Capsule"/> by default.</summary>
    public ControllerShape3D Shape;

    /// <summary>The capsule's radius in meters. 0.5 by default.</summary>
    [ShowIf(nameof(Shape), ControllerShape3D.Capsule), Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>The capsule's total height in meters, caps included (at least twice the radius). 2 by default.</summary>
    [ShowIf(nameof(Shape), ControllerShape3D.Capsule), Range(0), Unit(FieldUnit.Meters)]
    public float Height;

    /// <summary>The box's full size in meters, Y along <see cref="Up"/>. 1 x 2 x 1 by default.</summary>
    [ShowIf(nameof(Shape), ControllerShape3D.Box), Unit(FieldUnit.Meters)]
    public Vector3 Size;

    /// <summary>The shape's center relative to the entity position, in world axes (e.g. half the height for an origin at the feet). Zero by default.</summary>
    [Unit(FieldUnit.Meters)]
    public Vector3 Offset;

    /// <summary>Which way is up: walkable ground faces this way, and steps and snapping go along it. +Y by default.</summary>
    public Vector3 Up;

    /// <summary>The steepest walkable slope in degrees (0 to 90). Steeper surfaces are walls: the controller slides down them. 45 by default.</summary>
    [Range(0, 90), Unit(FieldUnit.Degrees)]
    public float SlopeLimit;

    /// <summary>The highest ledge, in meters, the controller climbs while grounded. 0 turns stepping off. 0.3 by default.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float StepHeight;

    /// <summary>
    /// The gap, in meters, the controller keeps from surfaces so its casts never start inside them. Small, but above
    /// the backend's tolerance (values below 0.002 m are raised to it). 0.01 by default.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.005)]
    public float SkinWidth;

    /// <summary>How far down, in meters, a grounded controller that isn't moving up looks for ground to stick to. 0 turns snapping off. 0.3 by default.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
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
    /// 1 by default (a 1 kg body is pushed at about walking speed).
    /// </summary>
    [Range(0), Unit(FieldUnit.Kilograms)]
    public float PushStrength;

    /// <summary>Whether standing on a moving body (kinematic or dynamic) carries the controller with it. True by default.</summary>
    public bool RidePlatforms;

    /// <summary>Whether a platform turning about <see cref="Up"/> also turns the entity's <see cref="Transforms.Transform3D.Rotation"/>. True by default.</summary>
    public bool RotateWithPlatform;

    /// <summary>The default <see cref="MaxPlatformCarry"/>: 1 m per move (60 m/s at 60 steps a second).</summary>
    public const float DefaultMaxPlatformCarry = 1f;

    /// <summary>
    /// The farthest a platform can carry the controller in one move, in meters. A platform that moved farther since the
    /// last move (it was teleported, or respawned) is let go of instead: the controller loses its ground and gets no
    /// <see cref="CharacterControllerState3D.PlatformVelocity"/>. Smaller carries are swept like any motion, so a
    /// platform can't push the controller through a wall. Not positive (or NaN): <see cref="DefaultMaxPlatformCarry"/>;
    /// <see cref="float.PositiveInfinity"/> never lets go.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float MaxPlatformCarry;

    /// <summary>A capsule controller with the documented defaults.</summary>
    public CharacterController3D()
    {
        Shape = ControllerShape3D.Capsule;
        Radius = 0.5f;
        Height = 2f;
        Size = new Vector3(1, 2, 1);
        Up = Vector3.UnitY;
        SlopeLimit = 45f;
        StepHeight = 0.3f;
        SkinWidth = 0.01f;
        SnapToGround = 0.3f;
        MaxIterations = 5;
        Category = 1;
        Mask = uint.MaxValue;
        PushDynamicBodies = true;
        PushStrength = 1f;
        RidePlatforms = true;
        RotateWithPlatform = true;
        MaxPlatformCarry = DefaultMaxPlatformCarry;
    }

    /// <summary>A capsule controller of <paramref name="radius"/> and <paramref name="height"/> (meters), with the other defaults.</summary>
    public static CharacterController3D Capsule(float radius, float height) => new() { Radius = radius, Height = height };

    /// <summary>A box controller of <paramref name="size"/> (meters), with the other defaults.</summary>
    public static CharacterController3D Box(Vector3 size) => new() { Shape = ControllerShape3D.Box, Size = size };
}

/// <summary>
/// What the last <see cref="PhysicsWorld3D.Move(Entity, Vector3, bool)"/> found. Written by the move and added by the
/// physics step to every <see cref="CharacterController3D"/> entity that lacks it; read it, don't write it, except to
/// restore a saved state.
/// </summary>
/// <remarks>
/// <b>Prediction:</b> a predicted controller replays from its <see cref="Transforms.Transform3D"/> position
/// and this component, so replicate both. Nothing else carries over between moves. Platforms aren't rewound: a replay
/// rides them where they are now, so the first replayed move carries the platform's whole motion since the
/// acknowledged state (<see cref="PlatformPosition"/>), and the later replayed moves carry none. Over a long replay on a
/// fast platform that can exceed <see cref="CharacterController3D.MaxPlatformCarry"/>, in which case the replay lets go
/// of the platform; raise the limit if your platforms are fast and your replays long.
/// </remarks>
[Transient]
public struct CharacterControllerState3D : IComponent
{
    /// <summary>Whether it stands on walkable ground (within twice the skin width).</summary>
    public bool IsGrounded;

    /// <summary>The ground's surface normal; zero when not grounded.</summary>
    public Vector3 GroundNormal;

    /// <summary>The point where it touches the ground; zero when not grounded.</summary>
    public Vector3 GroundPoint;

    /// <summary>The entity it stands on; <c>default</c> when not grounded.</summary>
    public Entity GroundEntity;

    /// <summary>The actual velocity over the last move in m/s (platform motion included): the distance moved over the fixed delta.</summary>
    public Vector3 Velocity;

    /// <summary>The velocity the platform carried it with during the last move, m/s. Add it to a jump to leave a moving platform with its speed.</summary>
    public Vector3 PlatformVelocity;

    /// <summary>Which sides touched something during the last move.</summary>
    public CollisionFlags3D CollisionFlags;

    /// <summary>True for the move that went from airborne to grounded.</summary>
    public bool JustLanded;

    /// <summary>True for the move that went from grounded to airborne (walking off a ledge or jumping).</summary>
    public bool JustLeftGround;

    /// <summary>The ground body's pose at the end of the last move, which the next move compares against to ride it.</summary>
    public Vector3 PlatformPosition;

    /// <summary>The ground body's rotation at the end of the last move.</summary>
    public Quaternion PlatformRotation;
}

/// <summary>
/// A controller touched something during <see cref="PhysicsWorld3D.Move(Entity, Vector3, bool)"/>. Raised on the scripts
/// (<see cref="Scripting.IScriptHandler{TEvent}"/>) of both entities, once per entity pair and move, and listed in
/// <see cref="PhysicsWorld3D.ControllerHits"/>.
/// </summary>
/// <remarks>Raised inside the move call, so in the game system that moves the controller. Not raised when the move passes <c>sideEffects: false</c>.</remarks>
public readonly struct ControllerHit3D
{
    /// <summary>The entity whose scripts receive the event.</summary>
    public readonly Entity Self;

    /// <summary>The other entity: the obstacle when <see cref="SelfIsController"/>, the controller otherwise.</summary>
    public readonly Entity Other;

    /// <summary>True when <see cref="Self"/> is the controller.</summary>
    public readonly bool SelfIsController;

    /// <summary>The contact point in world space.</summary>
    public readonly Vector3 Point;

    /// <summary>The obstacle's surface normal, pointing towards the controller.</summary>
    public readonly Vector3 Normal;

    /// <summary>The direction the controller was moving when it hit.</summary>
    public readonly Vector3 MoveDirection;

    /// <summary>How far it was trying to move in that direction, in meters.</summary>
    public readonly float MoveLength;

    internal ControllerHit3D(Entity self, Entity other, bool selfIsController, Vector3 point, Vector3 normal, Vector3 moveDirection, float moveLength)
    {
        Self = self;
        Other = other;
        SelfIsController = selfIsController;
        Point = point;
        Normal = normal;
        MoveDirection = moveDirection;
        MoveLength = moveLength;
    }

    internal ControllerHit3D Swapped() => new(Other, Self, !SelfIsController, Point, Normal, MoveDirection, MoveLength);
}

/// <summary>
/// Optional coyote time and jump buffering for game code: a jump still works a moment after walking off a ledge, and a
/// press a moment before landing jumps on landing. Plain data (a component, so it can be saved and replicated with
/// a predicted player); nothing in the engine reads it.
/// </summary>
/// <remarks>
/// <code>
/// ref var assist = ref player.Get&lt;JumpAssist3D&gt;();
/// if (assist.Update(state.IsGrounded, jump.WasPressedFixed, Delta)) velocity.Y = jumpSpeed;
/// </code>
/// </remarks>
public struct JumpAssist3D : IComponent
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
    public JumpAssist3D()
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
