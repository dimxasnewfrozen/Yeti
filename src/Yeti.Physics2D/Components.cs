using System.Numerics;

namespace Yeti.Physics2D;

/// <summary>How a <see cref="RigidBody2D"/> moves.</summary>
public enum BodyType2D
{
    /// <summary>Never moves on its own (zero mass). Move it by writing its <see cref="Transforms.Transform2D"/>.</summary>
    Static,

    /// <summary>
    /// Moved by its velocity (<see cref="PhysicsWorld2D.SetVelocity"/>), not by forces or collisions. Pushes dynamic
    /// bodies. Writing its <see cref="Transforms.Transform2D"/> teleports it.
    /// </summary>
    Kinematic,

    /// <summary>Fully simulated: gravity, forces, collisions.</summary>
    Dynamic,
}

/// <summary>The geometry of a <see cref="Collider2D"/>.</summary>
public enum Shape2D
{
    /// <summary>An axis-aligned (in body space) box of <see cref="Collider2D.Size"/>.</summary>
    Box,

    /// <summary>A circle of <see cref="Collider2D.Radius"/>.</summary>
    Circle,

    /// <summary>
    /// A capsule fitting <see cref="Collider2D.Size"/> (width x height): vertical if taller than wide,
    /// horizontal otherwise. Its radius is half the smaller side.
    /// </summary>
    Capsule,
}

/// <summary>
/// Makes an entity a physics body. The entity also needs a <see cref="Collider2D"/> and a
/// <see cref="Transforms.Transform2D"/>; the body is created on the next fixed step after all three are present,
/// and destroyed when any of them is removed or the entity is deleted.
/// </summary>
/// <remarks>
/// <para>
/// The body's pose is the entity's <see cref="Transforms.Transform2D"/>, converted to world space by walking
/// its ancestors. <b>Dynamic</b> bodies should be root entities. Static and kinematic children follow their
/// parent's current world pose, and are re-pushed whenever the parent moves, in the same step when physics moves
/// it. Scale is ignored.
/// </para>
/// <para>
/// Changing fields at runtime is supported; changes apply on the next fixed step.
/// <c>new RigidBody2D()</c> gives a dynamic body with a gravity scale of 1; <c>default(RigidBody2D)</c> is a
/// static body with a gravity scale of 0.
/// </para>
/// </remarks>
public struct RigidBody2D : IComponent
{
    /// <summary>How the body moves.</summary>
    public BodyType2D Type;

    /// <summary>Multiplier on world gravity for this body. 1 by default.</summary>
    public float GravityScale;

    /// <summary>If true, the body never rotates.</summary>
    public bool FixedRotation;

    /// <summary>Linear velocity damping, per second. 0 by default.</summary>
    [Range(0)]
    public float LinearDamping;

    /// <summary>Angular velocity damping, per second. 0 by default.</summary>
    [Range(0)]
    public float AngularDamping;

    /// <summary>
    /// Enables continuous collision against other dynamic bodies, for small fast objects such as projectiles.
    /// (Continuous collision against static bodies is always on.)
    /// </summary>
    public bool Bullet;

    /// <summary>Creates a dynamic body with a gravity scale of 1.</summary>
    public RigidBody2D() : this(BodyType2D.Dynamic) { }

    /// <summary>Creates a body of the given type with a gravity scale of 1.</summary>
    public RigidBody2D(BodyType2D type)
    {
        Type = type;
        GravityScale = 1f;
    }

    /// <summary>A dynamic body with default settings.</summary>
    public static RigidBody2D Dynamic => new(BodyType2D.Dynamic);

    /// <summary>A kinematic body with default settings.</summary>
    public static RigidBody2D Kinematic => new(BodyType2D.Kinematic);

    /// <summary>A static body with default settings.</summary>
    public static RigidBody2D Static => new(BodyType2D.Static);

    internal readonly bool SameAs(in RigidBody2D o) =>
        Type == o.Type && GravityScale.Equals(o.GravityScale) && FixedRotation == o.FixedRotation
        && LinearDamping.Equals(o.LinearDamping) && AngularDamping.Equals(o.AngularDamping) && Bullet == o.Bullet;
}

/// <summary>
/// The collision shape of a <see cref="RigidBody2D"/> entity. One collider per entity. All lengths are in pixels.
/// </summary>
/// <remarks>
/// Prefer the factories (<see cref="Box"/>, <see cref="Circle"/>, <see cref="Capsule"/>) and <c>with</c>:
/// <c>Collider2D.Box(new(32, 32)) with { Friction = 0, IsTrigger = true }</c>.
/// <c>default(Collider2D)</c> has a zero size, zero density and a zero <see cref="Mask"/> (collides with
/// nothing). Changing fields at runtime rebuilds the shape on the next fixed step.
/// </remarks>
public struct Collider2D : IComponent
{
    /// <summary>The geometry.</summary>
    public Shape2D Shape;

    /// <summary>Full size in pixels: the box's width x height, or the capsule's width x height.</summary>
    [ShowIf(nameof(Shape), Shape2D.Box, Shape2D.Capsule), Unit(FieldUnit.Pixels)]
    public Vector2 Size;

    /// <summary>The circle's radius in pixels.</summary>
    [ShowIf(nameof(Shape), Shape2D.Circle), Range(0), Unit(FieldUnit.Pixels)]
    public float Radius;

    /// <summary>The shape's center relative to the body origin, in pixels (body space, +Y down).</summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 Offset;

    /// <summary>Mass per unit area, in kg/m² (simulation meters). 1 by default.</summary>
    [Range(0)]
    public float Density;

    /// <summary>Coulomb friction, usually 0 to 1. 0.6 by default.</summary>
    [Range(0)]
    public float Friction;

    /// <summary>Bounciness, 0 (none) to 1 (fully elastic). 0 by default.</summary>
    [Range(0, 1)]
    public float Restitution;

    /// <summary>
    /// If true, the collider is a trigger: it doesn't collide but reports
    /// <see cref="CollisionEvents2D.TriggerEnter"/>/<see cref="CollisionEvents2D.TriggerExit"/> for overlapping
    /// non-trigger colliders. Triggers don't detect other triggers. Can't be toggled on a live collider
    /// cheaply: changing it rebuilds the shape.
    /// </summary>
    public bool IsTrigger;

    /// <summary>The collision categories this collider belongs to (bit flags). 1 by default.</summary>
    public uint Category;

    /// <summary>
    /// The categories this collider collides with (bit flags). All by default. Two colliders touch only if each
    /// one's category is in the other's mask.
    /// </summary>
    public uint Mask;

    /// <summary>Creates a 32 x 32 px box with default material and filtering.</summary>
    public Collider2D()
    {
        Shape = Shape2D.Box;
        Size = new Vector2(32, 32);
        Density = 1f;
        Friction = 0.6f;
        Category = 1;
        Mask = uint.MaxValue;
    }

    /// <summary>A box of <paramref name="size"/> (full width x height, px), centered at <paramref name="offset"/>.</summary>
    public static Collider2D Box(Vector2 size, Vector2 offset = default) =>
        new() { Shape = Shape2D.Box, Size = size, Offset = offset };

    /// <summary>A circle of <paramref name="radius"/> px, centered at <paramref name="offset"/>.</summary>
    public static Collider2D Circle(float radius, Vector2 offset = default) =>
        new() { Shape = Shape2D.Circle, Radius = radius, Size = new Vector2(radius * 2), Offset = offset };

    /// <summary>A capsule fitting <paramref name="size"/> (width x height, px), centered at <paramref name="offset"/>.</summary>
    public static Collider2D Capsule(Vector2 size, Vector2 offset = default) =>
        new() { Shape = Shape2D.Capsule, Size = size, Offset = offset };

    internal readonly bool SameAs(in Collider2D o) =>
        Shape == o.Shape && Size == o.Size && Radius.Equals(o.Radius) && Offset == o.Offset
        && Density.Equals(o.Density) && Friction.Equals(o.Friction) && Restitution.Equals(o.Restitution)
        && IsTrigger == o.IsTrigger && Category == o.Category && Mask == o.Mask;
}
