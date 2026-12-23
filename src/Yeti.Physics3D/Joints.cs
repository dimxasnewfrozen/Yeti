using System.Numerics;

namespace Yeti.Physics3D;

/// <summary>What a <see cref="Joint3D"/> constrains.</summary>
public enum JointType3D
{
    /// <summary>The anchors stay together; the bodies rotate freely about them (a shoulder, a chain link).</summary>
    BallSocket,

    /// <summary>
    /// A door hinge: the anchors stay together and the bodies only rotate about <see cref="Joint3D.AxisA"/>/
    /// <see cref="Joint3D.AxisB"/>. Supports an angle limit (<see cref="Joint3D.Lower"/>/<see cref="Joint3D.Upper"/> in
    /// radians) and a motor (rad/s).
    /// </summary>
    Hinge,

    /// <summary>
    /// Keeps the anchors <see cref="Joint3D.Length"/> apart. With <see cref="Joint3D.EnableSpring"/> the length is a
    /// spring's rest length (a frequency of 0 makes it slack); the limit clamps the length to
    /// <see cref="Joint3D.Lower"/>..<see cref="Joint3D.Upper"/> m. A rope is a slack spring with a limit of 0..length
    /// (<see cref="Joint3D.Rope"/>).
    /// </summary>
    Distance,

    /// <summary>
    /// Glues the bodies together at the anchors, holding <see cref="Joint3D.ReferenceRotation"/>. With
    /// <see cref="Joint3D.EnableSpring"/> the weld is soft.
    /// </summary>
    Weld,

    /// <summary>
    /// A slider: body A's anchor moves along <see cref="Joint3D.AxisB"/> (in body B's space, world space for the world)
    /// through body B's anchor, and the bodies hold <see cref="Joint3D.ReferenceRotation"/>. Supports a translation limit (m) and a motor (m/s).
    /// </summary>
    Slider,

    /// <summary>
    /// A ragdoll joint: a ball socket whose twist axes (<see cref="Joint3D.AxisA"/>/<see cref="Joint3D.AxisB"/>) may
    /// swing apart by at most <see cref="Joint3D.MaxSwingAngle"/>, with the twist about them limited to
    /// <see cref="Joint3D.Lower"/>..<see cref="Joint3D.Upper"/> when <see cref="Joint3D.EnableLimit"/> is set.
    /// </summary>
    SwingTwist,

    /// <summary>
    /// Pulls body A's anchor towards the world point <see cref="Joint3D.Target"/> with a spring
    /// (<see cref="Joint3D.Frequency"/>, <see cref="Joint3D.DampingRatio"/>) capped at <see cref="Joint3D.MaxForce"/>:
    /// grabbing or dragging a body. <see cref="Joint3D.BodyB"/> is ignored.
    /// </summary>
    Target,
}

/// <summary>
/// What a world-side joint anchor is relative to: <see cref="Joint3D.AnchorB"/>, <see cref="Joint3D.AxisB"/> and
/// <see cref="Joint3D.ReferenceRotation"/> of a joint whose <see cref="Joint3D.BodyB"/> is the world.
/// </summary>
public enum AnchorSpace3D
{
    /// <summary>A world point, axis and rotation (the default).</summary>
    World,

    /// <summary>
    /// The joint entity's own space at its placement: the anchor is a point relative to where the entity was put, the
    /// axis and the hinge's zero angle turn with its rotation, and the reference rotation is relative to it. For
    /// prefabs, whose instances can't know their world position. The placement is taken from the entity's world pose
    /// when the joint is built, and again whenever something other than the simulation moves the entity (a scene edit,
    /// a teleport, a restore).
    /// </summary>
    Local,
}

/// <summary>Why a joint stopped acting (see <see cref="CollisionEvents3D.JointBroken"/>).</summary>
public enum JointBreakReason3D
{
    /// <summary>Its linear constraint force exceeded <see cref="Joint3D.BreakForce"/>.</summary>
    Force,

    /// <summary>Its angular constraint torque exceeded <see cref="Joint3D.BreakTorque"/>.</summary>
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
/// <b>Bodies:</b> <see cref="BodyA"/> and <see cref="BodyB"/> are entities with <see cref="RigidBody3D"/>,
/// <see cref="Collider3D"/> and a transform. A null (<c>default</c>) <see cref="BodyA"/> means the joint's own
/// entity; a null <see cref="BodyB"/> means the world, a fixed point. The joint is created on the next fixed step
/// once both bodies exist, and rebuilt after a world restore (editor Stop, undo, snapshot) or when a body is rebuilt
/// (a changed shape or body type). If a body goes away the joint stops acting, reports
/// <see cref="JointBreakReason3D.BodyRemoved"/> once, and comes back if the body does. A static body works as a
/// fixed anchor (and joints follow it when it is moved); a joint between two non-dynamic bodies does nothing.
/// </para>
/// <para>
/// <b>Roles:</b> body A is the moving part and body B its base. Angles, translations and motor speeds are body A's
/// motion relative to body B (for a body hinged to the world: its own rotation). So the joint usually goes on the
/// moving entity, naming what it hangs from.
/// </para>
/// <para>
/// <b>Units</b> are SI: meters, radians, seconds, newtons. Anchors and axes are in each entity's local space
/// (unscaled); for the world (null <see cref="BodyB"/>) <see cref="AnchorB"/> and <see cref="AxisB"/> are in world
/// space. Angles follow the right-hand rule about the axis.
/// </para>
/// <para>
/// <b>Angles:</b> hinge and twist angles are 0 when the bodies' axis frames line up: each side's frame is the
/// rotation taking +Z to its axis (by the shortest arc), so two bodies with the same rotation and the same axis
/// start at 0.
/// </para>
/// <para>
/// <b>Runtime changes:</b> edit the component and the next step applies it. Anchors, axes, motor, limit, spring,
/// length and target settings update the live constraints; changing the type, bodies, <see cref="CollideConnected"/>
/// or which of the limit, motor and spring are enabled rebuilds them.
/// </para>
/// <para>
/// <b>Breaking:</b> a positive <see cref="BreakForce"/> or <see cref="BreakTorque"/> breaks the joint when its
/// linear or angular constraints need more than that (estimated from the last step's impulses). A broken joint sets
/// <see cref="Broken"/> and reports <see cref="CollisionEvents3D.JointBroken"/>; set <see cref="Broken"/> back to
/// false to restore it.
/// </para>
/// <para>
/// Prefer the factories (<see cref="Hinge"/>, <see cref="BallSocket"/>, <see cref="Rope"/>, ...) and <c>with</c>.
/// Scenes save joints, including the body references. Joint stiffness comes from
/// <see cref="Physics3DConfig.JointFrequency"/>.
/// </para>
/// </remarks>
public struct Joint3D : IComponent
{
    /// <summary>What the joint constrains.</summary>
    public JointType3D Type;

    /// <summary>The first body; null (default) for the joint's own entity.</summary>
    public Entity BodyA;

    /// <summary>The second body; null (default) for the world. Ignored by <see cref="JointType3D.Target"/>.</summary>
    public Entity BodyB;

    /// <summary>The anchor on body A, in its local space (m).</summary>
    [Unit(FieldUnit.Meters)]
    public Vector3 AnchorA;

    /// <summary>
    /// The anchor on body B, in its local space (m); a world point when <see cref="BodyB"/> is the world (or relative
    /// to the joint entity's placement, see <see cref="AnchorSpace"/>).
    /// </summary>
    [Unit(FieldUnit.Meters)]
    public Vector3 AnchorB;

    /// <summary>
    /// What <see cref="AnchorB"/>, <see cref="AxisB"/> and <see cref="ReferenceRotation"/> are relative to when
    /// <see cref="BodyB"/> is the world. <see cref="AnchorSpace3D.World"/> by default; ignored when BodyB is a body.
    /// </summary>
    public AnchorSpace3D AnchorSpace;

    /// <summary>
    /// The hinge or twist axis in body A's local space. Need not be normalized; zero means +Y. +Y by default.
    /// </summary>
    public Vector3 AxisA;

    /// <summary>
    /// The hinge, twist or slide axis in body B's local space (world space for the world). Need not be normalized; zero
    /// means +Y. +Y by default.
    /// </summary>
    public Vector3 AxisB;

    /// <summary>
    /// Body A's rotation relative to body B that weld and slider joints hold. Identity by default; a zero quaternion
    /// also counts as identity.
    /// </summary>
    public Quaternion ReferenceRotation;

    /// <summary>Whether the two bodies still collide with each other. False by default.</summary>
    public bool CollideConnected;

    /// <summary>The distance joint's length, or its spring's rest length, in meters.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Length;

    /// <summary>Whether <see cref="Lower"/>/<see cref="Upper"/> limit the joint.</summary>
    public bool EnableLimit;

    /// <summary>
    /// The lower limit: radians (hinge angle, swing-twist twist), meters along the axis (slider) or the minimum length
    /// (distance).
    /// </summary>
    public float Lower;

    /// <summary>
    /// The upper limit: radians (hinge angle, swing-twist twist), meters along the axis (slider) or the maximum length
    /// (distance).
    /// </summary>
    public float Upper;

    /// <summary>The largest angle (radians) a <see cref="JointType3D.SwingTwist"/> joint's axes may swing apart. π/4 from the factory.</summary>
    [Range(0, 180), Unit(FieldUnit.Radians)]
    public float MaxSwingAngle;

    /// <summary>Whether the motor drives the joint (hinge and slider).</summary>
    public bool EnableMotor;

    /// <summary>The motor's target speed: rad/s (hinge) or m/s (slider).</summary>
    public float MotorSpeed;

    /// <summary>The most the motor may apply: a torque in N·m (hinge) or a force in N (slider).</summary>
    public float MaxMotorForce;

    /// <summary>Whether the joint is springy: distance joints spring to <see cref="Length"/>; weld joints become soft.</summary>
    public bool EnableSpring;

    /// <summary>The spring's frequency in Hz (stiffness). 0 makes a distance spring slack.</summary>
    [Range(0), Unit(FieldUnit.Hertz)]
    public float Frequency;

    /// <summary>The spring's damping ratio: 0 bounces forever, 1 settles without overshoot. 1 by default.</summary>
    [Range(0)]
    public float DampingRatio;

    /// <summary>The world point a <see cref="JointType3D.Target"/> joint pulls <see cref="AnchorA"/> towards.</summary>
    [Unit(FieldUnit.Meters)]
    public Vector3 Target;

    /// <summary>The most force (N) a <see cref="JointType3D.Target"/> joint may apply.</summary>
    [Range(0)]
    public float MaxForce;

    /// <summary>Breaks the joint when its linear constraint force exceeds this (N). 0 (default) never breaks.</summary>
    [Range(0)]
    public float BreakForce;

    /// <summary>Breaks the joint when its angular constraint torque exceeds this (N·m). 0 (default) never breaks.</summary>
    [Range(0)]
    public float BreakTorque;

    /// <summary>
    /// Set by the engine when the joint breaks; a broken joint doesn't act. Set it back to false to restore the joint.
    /// </summary>
    public bool Broken;

    /// <summary>Creates a ball-socket joint at both entities' origins, with +Y axes and a damping ratio of 1.</summary>
    public Joint3D()
    {
        Type = JointType3D.BallSocket;
        AxisA = Vector3.UnitY;
        AxisB = Vector3.UnitY;
        ReferenceRotation = Quaternion.Identity;
        DampingRatio = 1f;
        MaxSwingAngle = MathF.PI / 4;
    }

    /// <summary>A ball socket between this entity's <paramref name="anchorA"/> and <paramref name="bodyB"/>'s <paramref name="anchorB"/> (null = world point).</summary>
    public static Joint3D BallSocket(Entity bodyB, Vector3 anchorA, Vector3 anchorB) =>
        new() { Type = JointType3D.BallSocket, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB };

    /// <summary>A hinge about <paramref name="axisA"/> (this entity's space) and <paramref name="axisB"/> (<paramref name="bodyB"/>'s space, or world).</summary>
    public static Joint3D Hinge(Entity bodyB, Vector3 anchorA, Vector3 anchorB, Vector3 axisA, Vector3 axisB) =>
        new() { Type = JointType3D.Hinge, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, AxisA = axisA, AxisB = axisB };

    /// <summary>A rigid rod of <paramref name="length"/> m between the anchors.</summary>
    public static Joint3D Distance(Entity bodyB, Vector3 anchorA, Vector3 anchorB, float length) =>
        new() { Type = JointType3D.Distance, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, Length = length };

    /// <summary>A rope: the anchors stay at most <paramref name="maxLength"/> m apart but may come closer.</summary>
    public static Joint3D Rope(Entity bodyB, Vector3 anchorA, Vector3 anchorB, float maxLength) =>
        new()
        {
            Type = JointType3D.Distance, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, Length = maxLength,
            EnableSpring = true, Frequency = 0, EnableLimit = true, Lower = 0, Upper = maxLength,
        };

    /// <summary>A spring of rest <paramref name="length"/> m between the anchors.</summary>
    public static Joint3D Spring(Entity bodyB, Vector3 anchorA, Vector3 anchorB, float length, float frequency, float dampingRatio = 0.7f) =>
        new()
        {
            Type = JointType3D.Distance, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, Length = length,
            EnableSpring = true, Frequency = frequency, DampingRatio = dampingRatio,
        };

    /// <summary>Glues this entity to <paramref name="bodyB"/> at the anchors, holding <paramref name="referenceRotation"/> (this entity relative to B; null = identity).</summary>
    public static Joint3D Weld(Entity bodyB, Vector3 anchorA, Vector3 anchorB, Quaternion? referenceRotation = null) =>
        new()
        {
            Type = JointType3D.Weld, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB,
            ReferenceRotation = referenceRotation ?? Quaternion.Identity,
        };

    /// <summary>A slider along <paramref name="axisB"/> (<paramref name="bodyB"/>'s local space, or world space).</summary>
    public static Joint3D Slider(Entity bodyB, Vector3 anchorA, Vector3 anchorB, Vector3 axisB) =>
        new() { Type = JointType3D.Slider, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, AxisB = axisB };

    /// <summary>
    /// A ragdoll joint: the twist axes may swing apart by <paramref name="maxSwingAngle"/> radians and twist between
    /// <paramref name="minTwist"/> and <paramref name="maxTwist"/>.
    /// </summary>
    public static Joint3D SwingTwist(Entity bodyB, Vector3 anchorA, Vector3 anchorB, Vector3 axisA, Vector3 axisB,
        float maxSwingAngle, float minTwist, float maxTwist) =>
        new()
        {
            Type = JointType3D.SwingTwist, BodyB = bodyB, AnchorA = anchorA, AnchorB = anchorB, AxisA = axisA, AxisB = axisB,
            MaxSwingAngle = maxSwingAngle, EnableLimit = true, Lower = minTwist, Upper = maxTwist,
        };

    /// <summary>Pulls this entity's <paramref name="anchorA"/> towards the world point <paramref name="target"/> with a 5 Hz spring.</summary>
    public static Joint3D TargetJoint(Vector3 target, float maxForce, Vector3 anchorA = default) =>
        new() { Type = JointType3D.Target, AnchorA = anchorA, Target = target, MaxForce = maxForce, EnableSpring = true, Frequency = 5f };

    /// <summary>Whether a change from <paramref name="o"/> needs the constraints rebuilt (a different set of them).</summary>
    internal readonly bool SameStructure(in Joint3D o) =>
        Type == o.Type && BodyA == o.BodyA && BodyB == o.BodyB && CollideConnected == o.CollideConnected
        && EnableLimit == o.EnableLimit && EnableMotor == o.EnableMotor && EnableSpring == o.EnableSpring
        && Frequency > 0 == o.Frequency > 0 && Length > 0 == o.Length > 0;

    internal readonly bool SameAs(in Joint3D o) =>
        SameStructure(o) && AnchorA == o.AnchorA && AnchorB == o.AnchorB && AnchorSpace == o.AnchorSpace && AxisA == o.AxisA && AxisB == o.AxisB
        && ReferenceRotation == o.ReferenceRotation && Length.Equals(o.Length) && Lower.Equals(o.Lower)
        && Upper.Equals(o.Upper) && MaxSwingAngle.Equals(o.MaxSwingAngle) && MotorSpeed.Equals(o.MotorSpeed)
        && MaxMotorForce.Equals(o.MaxMotorForce) && Frequency.Equals(o.Frequency) && DampingRatio.Equals(o.DampingRatio)
        && Target == o.Target && MaxForce.Equals(o.MaxForce) && BreakForce.Equals(o.BreakForce)
        && BreakTorque.Equals(o.BreakTorque) && Broken == o.Broken;
}

/// <summary>
/// The world-space geometry of one acting joint, for debug drawing (see <see cref="PhysicsWorld3D.GetJointDebugShapes"/>).
/// Meters and radians. Physics doesn't draw; a client or tool draws these with its own API.
/// </summary>
/// <remarks>
/// A suggested drawing: a line from <see cref="AnchorB"/> to <see cref="AnchorA"/> and a small sphere at each anchor;
/// for hinges and swing-twist joints, <see cref="AxisB"/> and <see cref="AxisA"/> as short lines from the anchors; for a
/// limited hinge or twist, an arc around <see cref="AxisB"/> at <see cref="AnchorB"/> starting from
/// <see cref="ZeroDirection"/> rotated by <see cref="Lower"/> to <see cref="Upper"/> (right-hand rule) with a tick at
/// <see cref="Angle"/>; for a swing-twist joint, a cone of half-angle <see cref="MaxSwingAngle"/> around
/// <see cref="AxisB"/>; for a slider, the segment from <c>AnchorB + AxisB * Lower</c> to <c>AnchorB + AxisB * Upper</c>;
/// for a limited distance joint, spheres of radius <see cref="Lower"/> and <see cref="Upper"/> around <see cref="AnchorB"/>.
/// </remarks>
public struct JointDebugShape3D
{
    /// <summary>The entity with the <see cref="Joint3D"/>.</summary>
    public Entity Joint;

    /// <summary>The joint's type.</summary>
    public JointType3D Type;

    /// <summary>Body A's anchor (the moving part) in world space.</summary>
    public Vector3 AnchorA;

    /// <summary>Body B's anchor (the base) in world space: the world point for a world joint, the target for a <see cref="JointType3D.Target"/> joint.</summary>
    public Vector3 AnchorB;

    /// <summary>Body A's hinge or twist axis in world space (unit length).</summary>
    public Vector3 AxisA;

    /// <summary>Body B's hinge, twist or slide axis in world space (unit length).</summary>
    public Vector3 AxisB;

    /// <summary>
    /// Hinges and swing-twist joints: a unit vector perpendicular to <see cref="AxisB"/> pointing where the joint angle
    /// is 0, measured on body B's side.
    /// </summary>
    public Vector3 ZeroDirection;

    /// <summary>Hinges and swing-twist joints: the current hinge or twist angle in radians, right-handed about <see cref="AxisB"/>.</summary>
    public float Angle;

    /// <summary>Whether the limit is enabled (<see cref="Joint3D.EnableLimit"/>).</summary>
    public bool LimitEnabled;

    /// <summary>The lower limit: radians (hinge, twist), meters along <see cref="AxisB"/> (slider) or the minimum length (distance).</summary>
    public float Lower;

    /// <summary>The upper limit, in the same units as <see cref="Lower"/>.</summary>
    public float Upper;

    /// <summary>Swing-twist joints: the largest swing angle in radians.</summary>
    public float MaxSwingAngle;

    /// <summary>Distance joints: the length or rest length in meters (<see cref="Joint3D.Length"/>).</summary>
    public float Length;
}

/// <summary>A joint broke or lost a body (see <see cref="CollisionEvents3D.JointBroken"/>).</summary>
public readonly struct JointBrokenEvent3D
{
    /// <summary>The entity with the <see cref="Joint3D"/>.</summary>
    public readonly Entity Joint;

    /// <summary>Why it stopped acting.</summary>
    public readonly JointBreakReason3D Reason;

    /// <summary>The estimated force (N) or torque (N·m) that broke it; 0 for <see cref="JointBreakReason3D.BodyRemoved"/>.</summary>
    public readonly float Magnitude;

    internal JointBrokenEvent3D(Entity joint, JointBreakReason3D reason, float magnitude)
    {
        Joint = joint;
        Reason = reason;
        Magnitude = magnitude;
    }
}

/// <summary>How the two colliders' friction or restitution combine into the pair's value.</summary>
public enum CombineMode3D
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
/// <see cref="PhysicsWorld3D.ContactFilter"/>). Return false to let them pass through each other.
/// </summary>
/// <param name="a">One entity of the pair.</param>
/// <param name="b">The other entity.</param>
public delegate bool ContactFilter3D(Entity a, Entity b);
