using System.Numerics;

namespace Yeti.Physics3D;

/// <summary>How a <see cref="RigidBody3D"/> moves.</summary>
public enum BodyType3D
{
    /// <summary>Never moves on its own (zero mass). Move it by writing its <see cref="Transforms.Transform3D"/>.</summary>
    Static,

    /// <summary>
    /// Moved by its velocity (<see cref="PhysicsWorld3D.SetVelocity"/>), not by forces or collisions. Pushes dynamic
    /// bodies. Writing its <see cref="Transforms.Transform3D"/> teleports it.
    /// </summary>
    Kinematic,

    /// <summary>Fully simulated: gravity, forces, collisions.</summary>
    Dynamic,
}

/// <summary>Axes a dynamic <see cref="RigidBody3D"/> may not rotate about (bit flags).</summary>
/// <remarks>
/// Every combination is supported and exact: a locked axis gets infinite rotational inertia. The axes are the body's
/// own (the entity's rotation combined with <see cref="Collider3D.Rotation"/>), so for a body spawned unrotated they
/// are the world axes. With two axes locked the body only spins about the third, which keeps its world direction
/// (for example <c>X | Z</c> for an upright character that can turn). With one axis locked, the locked axis turns
/// with the body.
/// </remarks>
[Flags]
public enum RotationLock3D
{
    /// <summary>Rotates freely.</summary>
    None = 0,

    /// <summary>Lock rotation about world X.</summary>
    X = 1,

    /// <summary>Lock rotation about world Y.</summary>
    Y = 2,

    /// <summary>Lock rotation about world Z.</summary>
    Z = 4,

    /// <summary>Never rotates.</summary>
    All = X | Y | Z,
}

/// <summary>The geometry of a <see cref="Collider3D"/>.</summary>
public enum Shape3D
{
    /// <summary>A box of <see cref="Collider3D.Size"/> (full size).</summary>
    Box,

    /// <summary>A sphere of <see cref="Collider3D.Radius"/>.</summary>
    Sphere,

    /// <summary>
    /// A capsule along the collider's local Y axis, <see cref="Collider3D.Height"/> tall in total (caps included)
    /// with a <see cref="Collider3D.Radius"/>. If the height is below twice the radius it is a sphere.
    /// </summary>
    Capsule,

    /// <summary>
    /// The convex hull of <see cref="Collider3D.Mesh"/>'s vertices, scaled per axis by <see cref="Collider3D.Size"/>: a
    /// solid that works for every body type, including dynamic. "Convex hull from a model": point
    /// <see cref="Collider3D.Mesh"/> at the model file the client draws. Its mass comes from the hull's volume.
    /// </summary>
    ConvexHull,

    /// <summary>
    /// <see cref="Collider3D.Mesh"/>'s triangles, scaled per axis by <see cref="Collider3D.Size"/>: level geometry and
    /// other concave shapes. <b>Static or kinematic only</b>: triangle meshes have no volume, so a dynamic body with a
    /// mesh collider is simulated as kinematic (use <see cref="ConvexHull"/>, or several bodies, for moving parts).
    /// Triangles are one-sided: they collide and are hit by rays from their front, where the vertices run
    /// counter-clockwise (the glTF and OBJ convention). Mesh colliders don't collide with each other.
    /// </summary>
    Mesh,
}

/// <summary>
/// Makes an entity a physics body. The entity also needs a <see cref="Collider3D"/> and a
/// <see cref="Transforms.Transform3D"/>; the body is created on the next fixed step after all three are present,
/// and destroyed when any of them is removed or the entity is deleted.
/// </summary>
/// <remarks>
/// <para>
/// The body's pose is the entity's <see cref="Transforms.Transform3D"/>, converted to world space by walking
/// its ancestors. <b>Dynamic</b> bodies should be root entities. Static and kinematic children follow their
/// parent's current world pose, and are re-pushed whenever the parent moves, in the same step when physics moves
/// it. Scale is ignored.
/// </para>
/// <para>
/// Changing fields at runtime is supported; changes apply on the next fixed step.
/// <c>new RigidBody3D()</c> gives a dynamic body with a gravity scale of 1; <c>default(RigidBody3D)</c> is a
/// static body with a gravity scale of 0.
/// </para>
/// </remarks>
public struct RigidBody3D : IComponent
{
    /// <summary>How the body moves.</summary>
    public BodyType3D Type;

    /// <summary>Multiplier on world gravity for this body. 1 by default.</summary>
    public float GravityScale;

    /// <summary>Axes the body may not rotate about. See <see cref="RotationLock3D"/>.</summary>
    public RotationLock3D LockRotation;

    /// <summary>Linear velocity damping, per second. 0 by default.</summary>
    [Range(0)]
    public float LinearDamping;

    /// <summary>Angular velocity damping, per second. 0 by default.</summary>
    [Range(0)]
    public float AngularDamping;

    /// <summary>
    /// Enables continuous collision (swept tests), for small fast objects such as projectiles. Other bodies rely on
    /// speculative contacts, which catch most fast motion but not thin geometry.
    /// </summary>
    public bool Bullet;

    /// <summary>Creates a dynamic body with a gravity scale of 1.</summary>
    public RigidBody3D() : this(BodyType3D.Dynamic) { }

    /// <summary>Creates a body of the given type with a gravity scale of 1.</summary>
    public RigidBody3D(BodyType3D type)
    {
        Type = type;
        GravityScale = 1f;
    }

    /// <summary>A dynamic body with default settings.</summary>
    public static RigidBody3D Dynamic => new(BodyType3D.Dynamic);

    /// <summary>A kinematic body with default settings.</summary>
    public static RigidBody3D Kinematic => new(BodyType3D.Kinematic);

    /// <summary>A static body with default settings.</summary>
    public static RigidBody3D Static => new(BodyType3D.Static);

    internal readonly bool SameAs(in RigidBody3D o) =>
        Type == o.Type && GravityScale.Equals(o.GravityScale) && LockRotation == o.LockRotation
        && LinearDamping.Equals(o.LinearDamping) && AngularDamping.Equals(o.AngularDamping) && Bullet == o.Bullet;
}

/// <summary>
/// The collision shape of a <see cref="RigidBody3D"/> entity. One collider per entity. All lengths are in meters.
/// </summary>
/// <remarks>
/// Prefer the factories (<see cref="Box"/>, <see cref="Sphere"/>, <see cref="Capsule"/>, <see cref="ConvexHull"/>,
/// <see cref="TriangleMesh"/>) and <c>with</c>:
/// <c>Collider3D.Box(new(1, 2, 1)) with { Friction = 0, IsTrigger = true }</c>.
/// <c>default(Collider3D)</c> has a zero size, zero density and a zero <see cref="Mask"/> (collides with
/// nothing). Changing fields at runtime rebuilds the shape on the next fixed step.
/// </remarks>
public struct Collider3D : IComponent
{
    /// <summary>The geometry.</summary>
    public Shape3D Shape;

    /// <summary>
    /// The box's full size (width x height x depth) in meters; for <see cref="Shape3D.ConvexHull"/> and
    /// <see cref="Shape3D.Mesh"/>, a per-axis scale on the mesh (1, 1, 1 from the factories).
    /// </summary>
    [ShowIf(nameof(Shape), Shape3D.Box, Shape3D.ConvexHull, Shape3D.Mesh), Unit(FieldUnit.Meters)]
    public Vector3 Size;

    /// <summary>The sphere's or capsule's radius in meters.</summary>
    [ShowIf(nameof(Shape), Shape3D.Sphere, Shape3D.Capsule), Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>The capsule's total height in meters, caps included, along the collider's local Y axis.</summary>
    [ShowIf(nameof(Shape), Shape3D.Capsule), Range(0), Unit(FieldUnit.Meters)]
    public float Height;

    /// <summary>
    /// The mesh of a <see cref="Shape3D.ConvexHull"/> or <see cref="Shape3D.Mesh"/> collider (ignored by the other
    /// shapes). The body is created once the mesh has loaded, and rebuilt when it hot-reloads; while the handle is
    /// invalid or the load failed, the entity has no body.
    /// </summary>
    public CollisionMesh Mesh;

    /// <summary>The shape's center relative to the body origin, in body space (meters).</summary>
    [Unit(FieldUnit.Meters)]
    public Vector3 Offset;

    /// <summary>
    /// The shape's rotation relative to the body, in body space. Identity from the constructor and factories; a
    /// zero quaternion (as in <c>default</c>) also counts as identity.
    /// </summary>
    public Quaternion Rotation;

    /// <summary>Mass per unit volume, in kg/m³. 1 by default. A dynamic body whose mass works out to zero gets 1 kg.</summary>
    [Range(0)]
    public float Density;

    /// <summary>Coulomb friction, usually 0 to 1. 0.6 by default.</summary>
    [Range(0)]
    public float Friction;

    /// <summary>
    /// Bounciness, 0 (none) to 1 (very bouncy). 0 by default. An approximation: the backend has no restitution
    /// coefficient, so the pair's higher value softens the contact spring and raises its recovery speed; bounce heights
    /// are plausible but not an exact fraction of the impact speed.
    /// </summary>
    [Range(0, 1)]
    public float Restitution;

    /// <summary>
    /// If true, the collider is a trigger: it doesn't collide but reports
    /// <see cref="CollisionEvents3D.TriggerEnter"/>/<see cref="CollisionEvents3D.TriggerExit"/> for overlapping
    /// non-trigger colliders. Triggers don't detect other triggers, and raycasts ignore them unless asked to include
    /// them. Changing it rebuilds the shape.
    /// </summary>
    public bool IsTrigger;

    /// <summary>The collision categories this collider belongs to (bit flags). 1 by default.</summary>
    public uint Category;

    /// <summary>
    /// The categories this collider collides with (bit flags). All by default. Two colliders touch only if each
    /// one's category is in the other's mask.
    /// </summary>
    public uint Mask;

    /// <summary>
    /// A collision group: solid colliders with the same nonzero group never collide with each other (a ragdoll's limbs,
    /// a vehicle's parts), whatever their categories. 0 (the default) is no group. Triggers ignore it.
    /// </summary>
    public int Group;

    /// <summary>Creates a 1 m cube with default material and filtering.</summary>
    public Collider3D()
    {
        Shape = Shape3D.Box;
        Size = Vector3.One;
        Radius = 0.5f;
        Height = 1f;
        Rotation = Quaternion.Identity;
        Density = 1f;
        Friction = 0.6f;
        Category = 1;
        Mask = uint.MaxValue;
    }

    /// <summary>A box of <paramref name="size"/> (full size, meters), centered at <paramref name="offset"/>.</summary>
    public static Collider3D Box(Vector3 size, Vector3 offset = default) =>
        new() { Shape = Shape3D.Box, Size = size, Offset = offset };

    /// <summary>A sphere of <paramref name="radius"/> meters, centered at <paramref name="offset"/>.</summary>
    public static Collider3D Sphere(float radius, Vector3 offset = default) =>
        new() { Shape = Shape3D.Sphere, Radius = radius, Size = new Vector3(radius * 2), Offset = offset };

    /// <summary>
    /// A capsule along local Y, <paramref name="height"/> meters tall in total (caps included) with a
    /// <paramref name="radius"/>, centered at <paramref name="offset"/>.
    /// </summary>
    public static Collider3D Capsule(float radius, float height, Vector3 offset = default) =>
        new()
        {
            Shape = Shape3D.Capsule, Radius = radius, Height = height,
            Size = new Vector3(radius * 2, height, radius * 2), Offset = offset,
        };

    /// <summary>The convex hull of <paramref name="mesh"/>'s vertices (any body type), scaled by <paramref name="scale"/> (default 1).</summary>
    public static Collider3D ConvexHull(CollisionMesh mesh, Vector3? scale = null, Vector3 offset = default) =>
        new() { Shape = Shape3D.ConvexHull, Mesh = mesh, Size = scale ?? Vector3.One, Offset = offset };

    /// <summary>
    /// <paramref name="mesh"/>'s triangles, scaled by <paramref name="scale"/> (default 1). For static and kinematic
    /// bodies; see <see cref="Shape3D.Mesh"/>.
    /// </summary>
    public static Collider3D TriangleMesh(CollisionMesh mesh, Vector3? scale = null, Vector3 offset = default) =>
        new() { Shape = Shape3D.Mesh, Mesh = mesh, Size = scale ?? Vector3.One, Offset = offset };

    /// <summary>Whether the shape is built from <see cref="Mesh"/>.</summary>
    internal readonly bool UsesMesh => Shape is Shape3D.ConvexHull or Shape3D.Mesh;

    internal readonly bool SameAs(in Collider3D o) =>
        Shape == o.Shape && Size == o.Size && Radius.Equals(o.Radius) && Height.Equals(o.Height) && Mesh == o.Mesh
        && Offset == o.Offset && Rotation == o.Rotation
        && Density.Equals(o.Density) && Friction.Equals(o.Friction) && Restitution.Equals(o.Restitution)
        && IsTrigger == o.IsTrigger && Category == o.Category && Mask == o.Mask && Group == o.Group;
}
