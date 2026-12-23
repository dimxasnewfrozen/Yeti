using System.Numerics;

namespace Yeti.Physics2D;

/// <summary>What a <see cref="Joint2D"/> constrains.</summary>
public enum JointType2D
{
    /// <summary>
    /// A hinge: the anchors stay together and the bodies rotate freely about them. Supports an angle limit
    /// (<see cref="Joint2D.Lower"/>/<see cref="Joint2D.Upper"/> in radians), a motor (rad/s) and a spring that pulls
    /// the angle back to 0.
    /// </summary>
    Revolute,

    /// <summary>
    /// Keeps the anchors <see cref="Joint2D.Length"/> apart. With <see cref="Joint2D.EnableSpring"/> the length is a
    /// spring's rest length (a frequency of 0 makes it slack); the limit clamps the length to
    /// <see cref="Joint2D.Lower"/>..<see cref="Joint2D.Upper"/> px. A rope is a slack spring with a limit of 0..length
    /// (<see cref="Joint2D.Rope"/>). The motor drives the length (px/s).
    /// </summary>
    Distance,

    /// <summary>
    /// A slider: body A moves along <see cref="Joint2D.Axis"/> (in body B's space) and the bodies keep their relative
    /// rotation (<see cref="Joint2D.ReferenceAngle"/>). Supports a translation limit (px), a motor (px/s) and a spring
    /// that pulls the translation back to 0.
    /// </summary>
    Prismatic,

    /// <summary>
    /// A wheel on a suspension: body A (the wheel) slides along <see cref="Joint2D.Axis"/> (in body B's space, the
    /// chassis) on a spring and rotates freely. Supports a translation limit (px) and a motor that turns the wheel (rad/s).
    /// </summary>
    Wheel,

    /// <summary>
    /// Glues the bodies together at the anchors, keeping <see cref="Joint2D.ReferenceAngle"/>. With
    /// <see cref="Joint2D.EnableSpring"/> the weld is soft (<see cref="Joint2D.Frequency"/>, 0 = rigid).
    /// </summary>
    Weld,

    /// <summary>
    /// Pulls body A's anchor towards the world point <see cref="Joint2D.Target"/> with a spring
    /// (<see cref="Joint2D.Frequency"/>, <see cref="Joint2D.DampingRatio"/>) capped at <see cref="Joint2D.MaxForce"/>:
    /// mouse dragging, grabbing, or steering a body. <see cref="Joint2D.BodyB"/> is ignored.
    /// </summary>
    Target,
}

/// <summary>
/// What a world-side joint anchor is relative to: <see cref="Joint2D.AnchorB"/>, <see cref="Joint2D.Axis"/> and
/// <see cref="Joint2D.ReferenceAngle"/> of a joint whose <see cref="Joint2D.BodyB"/> is the world.
/// </summary>
public enum AnchorSpace2D
{
    /// <summary>A world point, axis and angle (the default).</summary>
    World,

    /// <summary>
    /// The joint entity's own space at its placement: the anchor is a point relative to where the entity was put, the
    /// axis turns with its rotation, and the reference angle adds to it. For prefabs, whose instances can't know their
    /// world position. The placement is taken from the entity's world pose when the joint is built, and again whenever
    /// something other than the simulation moves the entity (a scene edit, a teleport, a restore).
    /// </summary>
    Local,
}

/// <summary>Why a joint stopped acting (see <see cref="CollisionEvents2D.JointBroken"/>).</summary>
public enum JointBreakReason2D
{
    /// <summary>Its constraint force exceeded <see cref="Joint2D.BreakForce"/>.</summary>
    Force,

    /// <summary>Its constraint torque exceeded <see cref="Joint2D.BreakTorque"/>.</summary>
    Torque,

    /// <summary>One of its bodies was deleted or lost its body components.</summary>
    BodyRemoved,
}

/// <summary>
/// Connects two physics bodies. Put it on any entity: the joint lives while that entity has it, and is removed
/// with it. To give a body several joints, put each on its own entity (a child, for example).
/// </summary>
/// <remarks>
/// <para>
/// <b>Bodies:</b> <see cref="BodyA"/> and <see cref="BodyB"/> are entities with <see cref="RigidBody2D"/>,
/// <see cref="Collider2D"/> and a transform. A null (<c>default</c>) <see cref="BodyA"/> means the joint's own
/// entity; a null <see cref="BodyB"/> means the world, a fixed point. The joint is created on the next fixed step
/// once both bodies exist, and rebuilt after a world restore (editor Stop, undo, snapshot). If a body goes away
/// the joint stops acting, reports <see cref="JointBreakReason2D.BodyRemoved"/> once, and comes back if the body
/// does (a component re-added). Bodies of any type work; a joint between two non-dynamic bodies does nothing.
/// </para>
/// <para>
/// <b>Roles:</b> body A is the moving part and body B its base. Angles, translations and motor speeds are body A's
/// motion relative to body B (for a body hinged to the world: its own rotation), and <see cref="Axis"/> is in body
/// B's space (world space for the world). So the joint usually goes on the moving entity, naming what it hangs from.
/// </para>
/// <para>
/// <b>Units</b> follow the rest of the 2D API: pixels (+Y down), radians, seconds. Anchors are in each body's
/// local space (relative to its entity's origin, unscaled); for the world (null <see cref="BodyB"/>)
/// <see cref="AnchorB"/> is a world point. Angles turn +X towards +Y.
/// </para>
/// <para>
/// <b>Runtime changes:</b> edit the component (for example in a <see cref="SystemOrder.BeforePhysics"/> fixed
/// system) and the next step applies it. Motor, limit, spring, length, target and break settings update the live
/// joint; changing the type, bodies, anchors, axis, reference angle or <see cref="CollideConnected"/> rebuilds it.
/// </para>
/// <para>
/// <b>Breaking:</b> a positive <see cref="BreakForce"/> or <see cref="BreakTorque"/> breaks the joint when the
/// constraint needs more than that. A broken joint sets <see cref="Broken"/> and reports
/// <see cref="CollisionEvents2D.JointBroken"/>; set <see cref="Broken"/> back to false to restore it.
/// </para>
/// <para>
/// Prefer the factories (<see cref="Revolute"/>, <see cref="Distance"/>, <see cref="Rope"/>, ...) and <c>with</c>:
/// <c>Joint2D.Revolute(default, Vector2.Zero, pivot) with { EnableLimit = true, Lower = -0.5f, Upper = 0.5f }</c>.
/// Scenes save joints, including the body references.
/// </para>
/// </remarks>
public struct Joint2D : IComponent
{
    /// <summary>What the joint constrains.</summary>
    public JointType2D Type;

    /// <summary>The first body; null (default) for the joint's own entity.</summary>
    public Entity BodyA;

    /// <summary>The second body; null (default) for the world. Ignored by <see cref="JointType2D.Target"/>.</summary>
    public Entity BodyB;

    /// <summary>The anchor on body A, in its local space (px).</summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 AnchorA;

    /// <summary>
    /// The anchor on body B, in its local space (px); a world point when <see cref="BodyB"/> is the world (or relative
    /// to the joint entity's placement, see <see cref="AnchorSpace"/>).
    /// </summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 AnchorB;

    /// <summary>
    /// What <see cref="AnchorB"/>, <see cref="Axis"/> and <see cref="ReferenceAngle"/> are relative to when
    /// <see cref="BodyB"/> is the world. <see cref="AnchorSpace2D.World"/> by default; ignored when BodyB is a body.
    /// </summary>
    public AnchorSpace2D AnchorSpace;

    /// <summary>
    /// The slide axis of <see cref="JointType2D.Prismatic"/> and <see cref="JointType2D.Wheel"/> joints, in body B's
    /// local space (world space when <see cref="BodyB"/> is the world). Need not be normalized; zero means +X. (1, 0)
    /// by default.
    /// </summary>
    public Vector2 Axis;

    /// <summary>
    /// Body A's rotation relative to body B at joint angle 0, in radians. Revolute angles and limits are measured from
    /// it, and prismatic and weld joints hold it. 0 by default (both bodies rotated the same).
    /// </summary>
    [Unit(FieldUnit.Radians)]
    public float ReferenceAngle;

    /// <summary>Whether the two bodies still collide with each other. False by default.</summary>
    public bool CollideConnected;

    /// <summary>The distance joint's length, or its spring's rest length, in px.</summary>
    [Range(0), Unit(FieldUnit.Pixels)]
    public float Length;

    /// <summary>Whether <see cref="Lower"/>/<see cref="Upper"/> limit the joint.</summary>
    public bool EnableLimit;

    /// <summary>The lower limit: radians (revolute), px along the axis (prismatic, wheel) or the minimum length (distance).</summary>
    public float Lower;

    /// <summary>The upper limit: radians (revolute), px along the axis (prismatic, wheel) or the maximum length (distance).</summary>
    public float Upper;

    /// <summary>Whether the motor drives the joint.</summary>
    public bool EnableMotor;

    /// <summary>The motor's target speed: rad/s (revolute, wheel) or px/s (prismatic, distance).</summary>
    public float MotorSpeed;

    /// <summary>
    /// The most the motor may apply: a torque in kg·px²/s² (revolute, wheel) or a force in kg·px/s² (prismatic,
    /// distance). Mass comes from <see cref="Collider2D.Density"/>.
    /// </summary>
    public float MaxMotorForce;

    /// <summary>
    /// Whether the joint is springy: revolute and prismatic joints spring back to 0; distance joints spring to
    /// <see cref="Length"/>; wheel joints use it as the suspension; weld joints become soft.
    /// </summary>
    public bool EnableSpring;

    /// <summary>The spring's frequency in Hz (stiffness). 0 makes a distance spring slack and a weld rigid.</summary>
    [Range(0), Unit(FieldUnit.Hertz)]
    public float Frequency;

    /// <summary>The spring's damping ratio: 0 bounces forever, 1 settles without overshoot. 0.7 by default.</summary>
    [Range(0)]
    public float DampingRatio;

    /// <summary>The world point (px) a <see cref="JointType2D.Target"/> joint pulls <see cref="AnchorA"/> towards.</summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 Target;

    /// <summary>The most force (kg·px/s²) a <see cref="JointType2D.Target"/> joint may apply.</summary>
    public float MaxForce;

    /// <summary>Breaks the joint when its constraint force exceeds this (kg·px/s²). 0 (default) never breaks.</summary>
    [Range(0)]
    public float BreakForce;

    /// <summary>Breaks the joint when its constraint torque exceeds this (kg·px²/s²). 0 (default) never breaks.</summary>
    [Range(0)]
    public float BreakTorque;

    /// <summary>
    /// Set by the engine when the joint breaks; a broken joint doesn't act. Set it back to false to restore the joint.
    /// </summary>
    public bool Broken;

    /// <summary>Creates a revolute joint at both entities' origins, with a +X axis and a damping ratio of 0.7.</summary>
    public Joint2D()
    {
        Type = JointType2D.Revolute;
        Axis = Vector2.UnitX;
        DampingRatio = 0.7f;
    }

    /// <summary>A hinge between this entity's <paramref name="anchorA"/> and <paramref name="bodyB"/>'s <paramref name="anchorB"/> (null = world point).</summary>
    public static Joint2D Revolute(Entity bodyB, Vector2 anchorA, Vector2 anchorB) =>
        new() { Type = JointType2D.Revolute, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB };

    /// <summary>A rigid rod of <paramref name="length"/> px between the anchors.</summary>
    public static Joint2D Distance(Entity bodyB, Vector2 anchorA, Vector2 anchorB, float length) =>
        new() { Type = JointType2D.Distance, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, Length = length };

    /// <summary>A rope: the anchors stay at most <paramref name="maxLength"/> px apart but may come closer.</summary>
    public static Joint2D Rope(Entity bodyB, Vector2 anchorA, Vector2 anchorB, float maxLength) =>
        new()
        {
            Type = JointType2D.Distance, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, Length = maxLength,
            EnableSpring = true, Frequency = 0, EnableLimit = true, Lower = 0, Upper = maxLength,
        };

    /// <summary>A spring of rest <paramref name="length"/> px between the anchors.</summary>
    public static Joint2D Spring(Entity bodyB, Vector2 anchorA, Vector2 anchorB, float length, float frequency, float dampingRatio = 0.7f) =>
        new()
        {
            Type = JointType2D.Distance, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, Length = length,
            EnableSpring = true, Frequency = frequency, DampingRatio = dampingRatio,
        };

    /// <summary>A slider along <paramref name="axis"/> (in <paramref name="bodyB"/>'s local space, or world space).</summary>
    public static Joint2D Prismatic(Entity bodyB, Vector2 anchorA, Vector2 anchorB, Vector2 axis) =>
        new() { Type = JointType2D.Prismatic, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, Axis = axis };

    /// <summary>
    /// This entity as a wheel on <paramref name="bodyB"/> (the chassis), with a suspension along <paramref name="axis"/>
    /// (in the chassis' local space) and a 4 Hz spring.
    /// </summary>
    public static Joint2D Wheel(Entity bodyB, Vector2 anchorA, Vector2 anchorB, Vector2 axis) =>
        new()
        {
            Type = JointType2D.Wheel, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, Axis = axis,
            EnableSpring = true, Frequency = 4f,
        };

    /// <summary>Glues this entity to <paramref name="bodyB"/> at the anchors, holding this entity's rotation relative to it at <paramref name="referenceAngle"/>.</summary>
    public static Joint2D Weld(Entity bodyB, Vector2 anchorA, Vector2 anchorB, float referenceAngle = 0f) =>
        new() { Type = JointType2D.Weld, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, ReferenceAngle = referenceAngle };

    /// <summary>Pulls this entity's <paramref name="anchorA"/> towards the world point <paramref name="target"/> with a 5 Hz spring.</summary>
    public static Joint2D TargetJoint(Vector2 target, float maxForce, Vector2 anchorA = default) =>
        new()
        {
            Type = JointType2D.Target, AnchorA = anchorA, Target = target, MaxForce = maxForce,
            EnableSpring = true, Frequency = 5f,
        };

    /// <summary>Whether a change from <paramref name="o"/> needs the backend joint rebuilt.</summary>
    internal readonly bool SameStructure(in Joint2D o) =>
        Type == o.Type && BodyA == o.BodyA && BodyB == o.BodyB && AnchorA == o.AnchorA && AnchorB == o.AnchorB
        && AnchorSpace == o.AnchorSpace && Axis == o.Axis && ReferenceAngle.Equals(o.ReferenceAngle) && CollideConnected == o.CollideConnected;

    internal readonly bool SameAs(in Joint2D o) =>
        SameStructure(o) && Length.Equals(o.Length) && EnableLimit == o.EnableLimit && Lower.Equals(o.Lower)
        && Upper.Equals(o.Upper) && EnableMotor == o.EnableMotor && MotorSpeed.Equals(o.MotorSpeed)
        && MaxMotorForce.Equals(o.MaxMotorForce) && EnableSpring == o.EnableSpring && Frequency.Equals(o.Frequency)
        && DampingRatio.Equals(o.DampingRatio) && Target == o.Target && MaxForce.Equals(o.MaxForce)
        && BreakForce.Equals(o.BreakForce) && BreakTorque.Equals(o.BreakTorque) && Broken == o.Broken;
}

/// <summary>
/// The world-space geometry of one acting joint, for debug drawing (see <see cref="PhysicsWorld2D.GetJointDebugShapes"/>).
/// Pixels and radians, like the rest of the 2D API. Physics doesn't draw; a client or tool draws these with its own API.
/// </summary>
/// <remarks>
/// A suggested drawing: a line from <see cref="AnchorB"/> to <see cref="AnchorA"/> and a dot at each anchor; for a
/// revolute joint with a limit, an arc around <see cref="AnchorB"/> from <c>ZeroAngle + Lower</c> to
/// <c>ZeroAngle + Upper</c> and a tick at <c>ZeroAngle + Angle</c>; for prismatic and wheel joints, the segment from
/// <c>AnchorB + Axis * Lower</c> to <c>AnchorB + Axis * Upper</c> (or a long line along <see cref="Axis"/> without a
/// limit); for a distance joint with a limit, circles of radius <see cref="Lower"/> and <see cref="Upper"/> around
/// <see cref="AnchorB"/>.
/// </remarks>
public struct JointDebugShape2D
{
    /// <summary>The entity with the <see cref="Joint2D"/>.</summary>
    public Entity Joint;

    /// <summary>The joint's type.</summary>
    public JointType2D Type;

    /// <summary>Body A's anchor (the moving part) in world pixels.</summary>
    public Vector2 AnchorA;

    /// <summary>Body B's anchor (the base) in world pixels: the world point for a world joint, the target for a <see cref="JointType2D.Target"/> joint.</summary>
    public Vector2 AnchorB;

    /// <summary>The unit slide axis in world space (prismatic and wheel joints; zero for others).</summary>
    public Vector2 Axis;

    /// <summary>Whether the limit is enabled (<see cref="Joint2D.EnableLimit"/>).</summary>
    public bool LimitEnabled;

    /// <summary>The lower limit: radians (revolute), px along <see cref="Axis"/> (prismatic, wheel) or the minimum length (distance).</summary>
    public float Lower;

    /// <summary>The upper limit, in the same units as <see cref="Lower"/>.</summary>
    public float Upper;

    /// <summary>Revolute joints: the world angle (radians, +X towards +Y) at which the joint angle is 0. Body B's rotation plus the reference angle.</summary>
    public float ZeroAngle;

    /// <summary>Revolute joints: the current joint angle in radians.</summary>
    public float Angle;

    /// <summary>Distance joints: the length or rest length in px (<see cref="Joint2D.Length"/>).</summary>
    public float Length;
}

/// <summary>A joint broke or lost a body (see <see cref="CollisionEvents2D.JointBroken"/>).</summary>
public readonly struct JointBrokenEvent2D
{
    /// <summary>The entity with the <see cref="Joint2D"/>.</summary>
    public readonly Entity Joint;

    /// <summary>Why it stopped acting.</summary>
    public readonly JointBreakReason2D Reason;

    /// <summary>The force (kg·px/s²) or torque (kg·px²/s²) that broke it; 0 for <see cref="JointBreakReason2D.BodyRemoved"/>.</summary>
    public readonly float Magnitude;

    internal JointBrokenEvent2D(Entity joint, JointBreakReason2D reason, float magnitude)
    {
        Joint = joint;
        Reason = reason;
        Magnitude = magnitude;
    }
}

/// <summary>How the two colliders' friction or restitution combine into the pair's value.</summary>
public enum CombineMode2D
{
    /// <summary>sqrt(a · b).</summary>
    GeometricMean,

    /// <summary>(a + b) / 2.</summary>
    Average,

    /// <summary>The smaller of the two.</summary>
    Minimum,

    /// <summary>The larger of the two.</summary>
    Maximum,

    /// <summary>a · b.</summary>
    Multiply,
}

/// <summary>
/// Decides whether two solid colliders may collide, after their category and mask allow it (see
/// <see cref="PhysicsWorld2D.ContactFilter"/>). Return false to let them pass through each other.
/// </summary>
/// <param name="a">One entity of the pair.</param>
/// <param name="b">The other entity.</param>
public delegate bool ContactFilter2D(Entity a, Entity b);
