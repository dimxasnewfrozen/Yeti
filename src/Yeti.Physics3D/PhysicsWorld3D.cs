using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Box3D;
using Yeti.Transforms;
using static Box3D.Box3D;

// The Box3D bindings are built with runtime marshalling disabled (bool is one byte). Match that so the query
// callbacks below can use the bindings' exact function-pointer signatures. Yeti.Physics3D declares no P/Invokes.
[assembly: DisableRuntimeMarshalling]

namespace Yeti.Physics3D;

/// <summary>
/// The 3D physics world: velocities, forces, raycasts and overlap queries. A resource added by
/// <see cref="Physics3DPlugin"/>; get it with <c>app.Resources.Get&lt;PhysicsWorld3D&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// Units are SI: meters, kilograms (from <see cref="Collider3D.Density"/>, kg/m³), seconds and radians. The world is
/// right-handed with +Y up. Forces are in newtons, impulses in N·s, torques in N·m.
/// </para>
/// <para>
/// Each fixed step the plugin's system: (1) creates/destroys bodies for entities that gained/lost
/// <see cref="RigidBody3D"/> + <see cref="Collider3D"/> + <see cref="Transform3D"/>, and applies changed settings;
/// (2) pushes edited <see cref="Transform3D"/>s into the simulation (a teleport, for every body type), and
/// re-pushes static and kinematic children whose parent chain moved (the parent pose is composed from the
/// ancestors' current transforms; dynamic bodies should be roots);
/// (3) steps with the fixed delta; (4) writes dynamic and kinematic bodies back to <see cref="Transform3D"/>;
/// (5) fills <see cref="CollisionEvents3D"/>.
/// </para>
/// <para>
/// Call these methods from systems (not from another thread). An entity whose body doesn't exist yet (spawned
/// since the last step) gets its body created on first use, so spawning and immediately setting a velocity works.
/// Methods taking an entity throw <see cref="InvalidOperationException"/> if it isn't alive or lacks any of the
/// three components.
/// </para>
/// </remarks>
public sealed unsafe class PhysicsWorld3D : IDisposable
{
    private const float MinExtent = 0.001f; // meters; Box3D asserts on degenerate shapes

    private readonly World _world;
    private readonly Query<RigidBody3D, Collider3D, Transform3D> _query;
    private readonly CollisionEvents3D _events;
    private readonly int _subSteps;
    private GCHandle _self; // passed to Box3D as the query callback context
    private b3WorldId _worldId;
    private b3BodyId _anchor; // static body that rotation-lock joints attach to; created on first use
    private bool _disposed;

    private BodyRecord[] _records = new BodyRecord[64];
    private int _recordCount;
    private readonly Dictionary<int, int> _recordByEntityId = new();
    private readonly Dictionary<ulong, Entity> _entityByShape = new();
    private readonly List<ulong> _retiredShapes = new();
    private int _stamp;

    // Query scratch state (queries are not reentrant).
    private bool _rayHit;
    private b3ShapeId _rayShape;
    private b3Vec3 _rayPoint, _rayNormal;
    private float _rayFraction;
    private List<Entity>? _overlapTarget;
    private readonly List<Entity> _overlapScratch = new();

    private struct BodyRecord
    {
        public Entity Entity;
        public b3BodyId Body;
        public b3ShapeId Shape;
        public b3JointId LockJoint; // null unless a dynamic body locks exactly two axes
        public RigidBody3D RigidBody;
        public Collider3D Collider;
        public Vector3 SyncedPosition;
        public Quaternion SyncedRotation;
        public int Stamp;
        // World matrix of the parent chain at the last push (static/kinematic children only).
        public bool Parented;
        public Matrix4x4 ParentWorld;
    }

    internal PhysicsWorld3D(World world, Physics3DConfig config, CollisionEvents3D events)
    {
        _world = world;
        _events = events;
        _subSteps = config.SubSteps;
        _query = world.Query<RigidBody3D, Collider3D, Transform3D>();

        var def = b3DefaultWorldDef();
        def.gravity = ToB3(config.Gravity);
        def.workerCount = (uint)config.WorkerCount;
        def.enableSleep = config.EnableSleep;
        _worldId = b3CreateWorld(&def);
        _self = GCHandle.Alloc(this, GCHandleType.Normal);
    }

    /// <summary>World gravity in m/s² (+Y up).</summary>
    public Vector3 Gravity
    {
        get => ToVector(b3World_GetGravity(WorldId));
        set => b3World_SetGravity(WorldId, ToB3(value));
    }

    /// <summary>The number of live bodies.</summary>
    public int BodyCount => _recordCount;

    /// <summary>Whether <paramref name="entity"/> currently has a physics body.</summary>
    public bool HasBody(Entity entity) =>
        _recordByEntityId.TryGetValue(entity.Id, out var i) && IsSame(_records[i].Entity, entity);

    /// <summary>The body's linear velocity in m/s.</summary>
    public Vector3 GetVelocity(Entity entity) => ToVector(b3Body_GetLinearVelocity(BodyOf(entity)));

    /// <summary>Sets the body's linear velocity in m/s. Ignored for static bodies.</summary>
    public void SetVelocity(Entity entity, Vector3 velocity) =>
        b3Body_SetLinearVelocity(BodyOf(entity), ToB3(velocity));

    /// <summary>The body's angular velocity in world space, radians/s about each axis (right-hand rule).</summary>
    public Vector3 GetAngularVelocity(Entity entity) => ToVector(b3Body_GetAngularVelocity(BodyOf(entity)));

    /// <summary>Sets the body's world-space angular velocity in radians/s. Ignored for static bodies.</summary>
    public void SetAngularVelocity(Entity entity, Vector3 radiansPerSecond) =>
        b3Body_SetAngularVelocity(BodyOf(entity), ToB3(radiansPerSecond));

    /// <summary>
    /// Applies an instant impulse (N·s) at a world <paramref name="point"/>, or at the center of mass if null.
    /// Wakes the body. Only affects dynamic bodies.
    /// </summary>
    public void ApplyImpulse(Entity entity, Vector3 impulse, Vector3? point = null)
    {
        var body = BodyOf(entity);
        if (point is { } p)
            b3Body_ApplyLinearImpulse(body, ToB3(impulse), ToB3(p), true);
        else
            b3Body_ApplyLinearImpulseToCenter(body, ToB3(impulse), true);
    }

    /// <summary>
    /// Applies a force (N) for the next step, at a world <paramref name="point"/>, or at the center of mass if null.
    /// Call it every fixed step for a continuous force. Wakes the body. Only affects dynamic bodies.
    /// </summary>
    public void ApplyForce(Entity entity, Vector3 force, Vector3? point = null)
    {
        var body = BodyOf(entity);
        if (point is { } p)
            b3Body_ApplyForce(body, ToB3(force), ToB3(p), true);
        else
            b3Body_ApplyForceToCenter(body, ToB3(force), true);
    }

    /// <summary>
    /// Applies a world-space torque (N·m) for the next step. Call it every fixed step for a continuous torque.
    /// Wakes the body. Only affects dynamic bodies.
    /// </summary>
    public void ApplyTorque(Entity entity, Vector3 torque) =>
        b3Body_ApplyTorque(BodyOf(entity), ToB3(torque), true);

    /// <summary>Applies an instant world-space angular impulse (N·m·s). Wakes the body. Only affects dynamic bodies.</summary>
    public void ApplyAngularImpulse(Entity entity, Vector3 impulse) =>
        b3Body_ApplyAngularImpulse(BodyOf(entity), ToB3(impulse), true);

    /// <summary>Casts a ray against all colliders and returns the closest hit.</summary>
    /// <param name="origin">Ray start in world space.</param>
    /// <param name="direction">Ray direction; need not be normalized.</param>
    /// <param name="distance">Ray length in meters.</param>
    /// <param name="mask">Only colliders whose <see cref="Collider3D.Category"/> intersects this mask are hit.</param>
    /// <param name="hit">The closest hit, if any.</param>
    /// <returns>True if something was hit.</returns>
    /// <remarks>Triggers are ignored. A ray starting inside a collider doesn't hit that collider.</remarks>
    public bool Raycast(Vector3 origin, Vector3 direction, float distance, uint mask, out RaycastHit3D hit)
    {
        hit = default;
        var len = direction.Length();
        if (!(len > 0f) || !(distance > 0f) || !float.IsFinite(len) || !float.IsFinite(distance) || !IsFinite(origin))
            return false;

        _rayHit = false;
        var translation = ToB3(direction * (distance / len));
        b3World_CastRay(WorldId, ToB3(origin), translation, QueryFilter(mask), &RayCallback, Context);
        if (!_rayHit || !_entityByShape.TryGetValue(ShapeKey(_rayShape), out var entity))
            return false;

        hit.Entity = entity;
        hit.Point = ToVector(_rayPoint);
        hit.Normal = ToVector(_rayNormal);
        hit.Fraction = _rayFraction;
        hit.Distance = _rayFraction * distance;
        return true;
    }

    /// <summary>Casts a ray against colliders in every category. See <see cref="Raycast(Vector3, Vector3, float, uint, out RaycastHit3D)"/>.</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float distance, out RaycastHit3D hit) =>
        Raycast(origin, direction, distance, uint.MaxValue, out hit);

    /// <summary>
    /// Finds the entities whose colliders (triggers included) overlap a box, writing up to <c>results.Length</c> of them.
    /// </summary>
    /// <param name="center">Box center in world space.</param>
    /// <param name="size">Box full size in meters.</param>
    /// <param name="results">Receives the entities, in no particular order.</param>
    /// <param name="rotation">Box rotation; null for identity.</param>
    /// <param name="mask">Only colliders whose category intersects this mask are reported.</param>
    /// <returns>The number of entities written.</returns>
    public int OverlapBox(Vector3 center, Vector3 size, Span<Entity> results, Quaternion? rotation = null, uint mask = uint.MaxValue)
    {
        _overlapScratch.Clear();
        RunOverlapBox(center, size, rotation ?? Quaternion.Identity, mask, _overlapScratch);
        return CopyScratch(results);
    }

    /// <summary>
    /// Clears <paramref name="results"/> and fills it with the entities whose colliders (triggers included) overlap a box.
    /// See <see cref="OverlapBox(Vector3, Vector3, Span{Entity}, Quaternion?, uint)"/>.
    /// </summary>
    /// <returns>The number of entities found.</returns>
    public int OverlapBox(Vector3 center, Vector3 size, List<Entity> results, Quaternion? rotation = null, uint mask = uint.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        RunOverlapBox(center, size, rotation ?? Quaternion.Identity, mask, results);
        return results.Count;
    }

    /// <summary>
    /// Finds the entities whose colliders (triggers included) overlap a sphere, writing up to <c>results.Length</c> of them.
    /// </summary>
    /// <param name="center">Sphere center in world space.</param>
    /// <param name="radius">Radius in meters.</param>
    /// <param name="results">Receives the entities, in no particular order.</param>
    /// <param name="mask">Only colliders whose category intersects this mask are reported.</param>
    /// <returns>The number of entities written.</returns>
    public int OverlapSphere(Vector3 center, float radius, Span<Entity> results, uint mask = uint.MaxValue)
    {
        _overlapScratch.Clear();
        RunOverlapSphere(center, radius, mask, _overlapScratch);
        return CopyScratch(results);
    }

    /// <summary>
    /// Clears <paramref name="results"/> and fills it with the entities whose colliders (triggers included) overlap a sphere.
    /// See <see cref="OverlapSphere(Vector3, float, Span{Entity}, uint)"/>.
    /// </summary>
    /// <returns>The number of entities found.</returns>
    public int OverlapSphere(Vector3 center, float radius, List<Entity> results, uint mask = uint.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        RunOverlapSphere(center, radius, mask, results);
        return results.Count;
    }

    /// <summary>Destroys the simulation world. Called by the plugin on app shutdown.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        b3DestroyWorld(_worldId);
        _worldId = default;
        _anchor = default;
        if (_self.IsAllocated) _self.Free();
        _recordCount = 0;
        _recordByEntityId.Clear();
        _entityByShape.Clear();
        _retiredShapes.Clear();
    }

    // ---------------------------------------------------------------- step

    /// <summary>Runs one full sync + step. Called by <see cref="Physics3DSystem"/> in FixedUpdate.</summary>
    internal void Step(float dt)
    {
        if (_disposed) return;
        _events.Clear();
        _stamp++;

        // 1 + 2: create bodies, apply changed settings, push edited transforms.
        foreach (var chunk in _query.Chunks)
        {
            var bodies = chunk.Span1;
            var colliders = chunk.Span2;
            var transforms = chunk.Span3;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = entities[i];
                var index = FindRecord(entity);
                if (index < 0)
                {
                    index = CreateRecord(entity, bodies[i], colliders[i], transforms[i]);
                }
                else
                {
                    ref var rec = ref _records[index];
                    SyncSettings(ref rec, bodies[i], colliders[i]);
                    ref readonly var t = ref transforms[i];
                    if (t.Position != rec.SyncedPosition || t.Rotation != rec.SyncedRotation || ParentMoved(rec))
                        PushTransform(ref rec, t);
                }
                _records[index].Stamp = _stamp;
            }
        }

        // 1b: destroy bodies whose entity is gone or lost a component.
        for (var i = _recordCount - 1; i >= 0; i--)
        {
            if (_records[i].Stamp != _stamp)
                RemoveRecordAt(i);
        }

        // 3: step.
        b3World_Step(_worldId, dt, _subSteps);

        // 4: write moving bodies back.
        for (var i = 0; i < _recordCount; i++)
        {
            ref var rec = ref _records[i];
            if (rec.RigidBody.Type == BodyType3D.Static) continue;
            WriteBack(ref rec);
        }

        // 5: events.
        CollectEvents();
        for (var i = 0; i < _retiredShapes.Count; i++)
            _entityByShape.Remove(_retiredShapes[i]);
        _retiredShapes.Clear();
    }

    private int FindRecord(Entity entity)
    {
        if (!_recordByEntityId.TryGetValue(entity.Id, out var index))
            return -1;
        if (IsSame(_records[index].Entity, entity))
            return index;
        // The id was recycled by a new entity before we noticed the old one was deleted.
        RemoveRecordAt(index);
        return -1;
    }

    private static bool IsSame(Entity a, Entity b) =>
        a.Id == b.Id && a.Handle.Revision == b.Handle.Revision && a.Handle.Store == b.Handle.Store;

    private b3BodyId BodyOf(Entity entity)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PhysicsWorld3D));
        if (!entity.IsAlive)
            throw new InvalidOperationException("The entity is not alive.");
        var index = FindRecord(entity);
        if (index >= 0)
            return _records[index].Body;
        if (!entity.TryGet<RigidBody3D>(out var rb) || !entity.TryGet<Collider3D>(out var col) || !entity.TryGet<Transform3D>(out var t))
            throw new InvalidOperationException(
                $"Entity {entity.Id} has no physics body: it needs RigidBody3D, Collider3D and Transform3D.");
        // Created ahead of the next step; that step's sync will mark it as still present.
        index = CreateRecord(entity, rb, col, t);
        _records[index].Stamp = _stamp;
        return _records[index].Body;
    }

    private int CreateRecord(Entity entity, in RigidBody3D rb, in Collider3D col, in Transform3D t)
    {
        var parented = TryGetParentWorld(entity, out var parentWorld);
        LocalToWorld(t, parented, parentWorld, out var worldPos, out var worldRot);

        var def = b3DefaultBodyDef();
        def.type = ToB3(rb.Type);
        def.position = ToB3(worldPos);
        def.rotation = ToB3(worldRot);
        def.gravityScale = rb.GravityScale;
        def.linearDamping = rb.LinearDamping;
        def.angularDamping = rb.AngularDamping;
        def.isBullet = rb.Bullet;
        def.fixedRotation = rb.LockRotation == RotationLock3D.All;
        var body = b3CreateBody(_worldId, &def);

        if (_recordCount == _records.Length)
            Array.Resize(ref _records, _records.Length * 2);
        var index = _recordCount++;
        ref var rec = ref _records[index];
        rec = new BodyRecord
        {
            Entity = entity,
            Body = body,
            RigidBody = rb,
            Collider = col,
            SyncedPosition = t.Position,
            SyncedRotation = t.Rotation,
            Parented = parented,
            ParentWorld = parentWorld,
        };
        rec.Shape = CreateShape(body, col, entity);
        RebuildLockJoint(ref rec);
        _recordByEntityId[entity.Id] = index;
        return index;
    }

    private void RemoveRecordAt(int index)
    {
        ref var rec = ref _records[index];
        _retiredShapes.Add(ShapeKey(rec.Shape));
        if (b3Body_IsValid(rec.Body))
            b3DestroyBody(rec.Body); // also destroys its shape and lock joint
        _recordByEntityId.Remove(rec.Entity.Id);

        var last = --_recordCount;
        if (index != last)
        {
            _records[index] = _records[last];
            _recordByEntityId[_records[index].Entity.Id] = index;
        }
        _records[last] = default;
    }

    private void SyncSettings(ref BodyRecord rec, in RigidBody3D rb, in Collider3D col)
    {
        if (!rec.RigidBody.SameAs(rb))
        {
            var old = rec.RigidBody;
            if (old.Type != rb.Type) b3Body_SetType(rec.Body, ToB3(rb.Type));
            if (!old.GravityScale.Equals(rb.GravityScale)) b3Body_SetGravityScale(rec.Body, rb.GravityScale);
            if (!old.LinearDamping.Equals(rb.LinearDamping)) b3Body_SetLinearDamping(rec.Body, rb.LinearDamping);
            if (!old.AngularDamping.Equals(rb.AngularDamping)) b3Body_SetAngularDamping(rec.Body, rb.AngularDamping);
            if (old.Bullet != rb.Bullet) b3Body_SetBullet(rec.Body, rb.Bullet);
            if ((old.LockRotation == RotationLock3D.All) != (rb.LockRotation == RotationLock3D.All))
                b3Body_SetFixedRotation(rec.Body, rb.LockRotation == RotationLock3D.All);
            rec.RigidBody = rb;
            if (old.Type != rb.Type || old.LockRotation != rb.LockRotation)
                RebuildLockJoint(ref rec);
        }
        if (!rec.Collider.SameAs(col))
        {
            _retiredShapes.Add(ShapeKey(rec.Shape));
            b3DestroyShape(rec.Shape, true);
            rec.Shape = CreateShape(rec.Body, col, rec.Entity);
            rec.Collider = col;
        }
    }

    private b3ShapeId CreateShape(b3BodyId body, in Collider3D col, Entity entity)
    {
        var def = b3DefaultShapeDef();
        def.density = col.Density;
        def.baseMaterial.friction = col.Friction;
        def.baseMaterial.restitution = col.Restitution;
        def.isSensor = col.IsTrigger;
        def.enableSensorEvents = true;
        def.enableContactEvents = true;
        def.filter.categoryBits = col.Category;
        def.filter.maskBits = col.Mask;

        var rotation = Normalized(col.Rotation);
        b3ShapeId shape;
        switch (col.Shape)
        {
            case Shape3D.Sphere:
            {
                var sphere = new b3Sphere { center = ToB3(col.Offset), radius = MathF.Max(col.Radius, MinExtent) };
                shape = b3CreateSphereShape(body, &def, &sphere);
                break;
            }
            case Shape3D.Capsule:
            {
                var r = MathF.Max(col.Radius, MinExtent);
                var half = MathF.Max(col.Height * 0.5f - r, 0f);
                var axis = Vector3.Transform(new Vector3(0, half, 0), rotation);
                if (half > 0f)
                {
                    var capsule = new b3Capsule { center1 = ToB3(col.Offset - axis), center2 = ToB3(col.Offset + axis), radius = r };
                    shape = b3CreateCapsuleShape(body, &def, &capsule);
                }
                else
                {
                    var sphere = new b3Sphere { center = ToB3(col.Offset), radius = r };
                    shape = b3CreateSphereShape(body, &def, &sphere);
                }
                break;
            }
            default:
            {
                var hx = MathF.Max(MathF.Abs(col.Size.X) * 0.5f, MinExtent);
                var hy = MathF.Max(MathF.Abs(col.Size.Y) * 0.5f, MinExtent);
                var hz = MathF.Max(MathF.Abs(col.Size.Z) * 0.5f, MinExtent);
                var xf = new b3Transform { p = ToB3(col.Offset), q = ToB3(rotation) };
                var box = b3MakeTransformedBoxHull(hx, hy, hz, xf);
                shape = b3CreateHullShape(body, &def, &box.@base);
                break;
            }
        }
        _entityByShape[ShapeKey(shape)] = entity;
        return shape;
    }

    /// <summary>
    /// Creates (or removes) the motion-lock joint that restricts a dynamic body locking exactly two world axes to
    /// spinning about the third. The joint keeps the body's current orientation about the locked axes.
    /// </summary>
    private void RebuildLockJoint(ref BodyRecord rec)
    {
        if (B3_IS_NON_NULL(rec.LockJoint) && b3Joint_IsValid(rec.LockJoint))
            b3DestroyJoint(rec.LockJoint, false);
        rec.LockJoint = default;

        if (rec.RigidBody.Type != BodyType3D.Dynamic)
            return;
        Vector3 freeAxis;
        switch (rec.RigidBody.LockRotation)
        {
            case RotationLock3D.Y | RotationLock3D.Z: freeAxis = Vector3.UnitX; break;
            case RotationLock3D.X | RotationLock3D.Z: freeAxis = Vector3.UnitY; break;
            case RotationLock3D.X | RotationLock3D.Y: freeAxis = Vector3.UnitZ; break;
            default: return; // None, All (fixedRotation) or a single axis (unsupported)
        }

        if (B3_IS_NULL(_anchor))
        {
            var anchorDef = b3DefaultBodyDef();
            _anchor = b3CreateBody(_worldId, &anchorDef);
        }

        // Frame A (world, on the static anchor) has its z-axis on the free axis; frame B is the same frame
        // expressed in the body's current local space, so the joint starts satisfied.
        var frameRot = freeAxis == Vector3.UnitZ
            ? Quaternion.Identity
            : freeAxis == Vector3.UnitX
                ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)   // z -> x
                : Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2); // z -> y
        var bodyRot = ToQuaternion(b3Body_GetRotation(rec.Body));
        var localB = Quaternion.Normalize(Quaternion.Concatenate(frameRot, Quaternion.Conjugate(bodyRot)));

        var def = b3DefaultMotionLockJointDef();
        def.@base.bodyIdA = _anchor;
        def.@base.bodyIdB = rec.Body;
        def.@base.localFrameA = new b3Transform { p = b3Body_GetPosition(rec.Body), q = ToB3(frameRot) };
        def.@base.localFrameB = new b3Transform { p = default, q = ToB3(localB) };
        def.@base.collideConnected = false;
        def.lockLinearX = false;
        def.lockLinearY = false;
        def.lockLinearZ = false;
        def.lockAngularXY = true;
        rec.LockJoint = b3CreateMotionLockJoint(_worldId, &def);
    }

    /// <summary>
    /// Whether a static or kinematic body's parent chain moved (or it was reparented) since the last push.
    /// Dynamic bodies are simulated in world space and only follow their own <see cref="Transform3D"/>.
    /// </summary>
    private static bool ParentMoved(in BodyRecord rec)
    {
        if (rec.RigidBody.Type == BodyType3D.Dynamic)
            return false;
        var parented = TryGetParentWorld(rec.Entity, out var parentWorld);
        return parented != rec.Parented || (parented && parentWorld != rec.ParentWorld);
    }

    private void PushTransform(ref BodyRecord rec, in Transform3D t)
    {
        var parented = TryGetParentWorld(rec.Entity, out var parentWorld);
        rec.Parented = parented;
        rec.ParentWorld = parentWorld;
        LocalToWorld(t, parented, parentWorld, out var worldPos, out var worldRot);
        b3Body_SetTransform(rec.Body, ToB3(worldPos), ToB3(worldRot));
        if (rec.RigidBody.Type != BodyType3D.Static)
            b3Body_SetAwake(rec.Body, true);
        var rotated = t.Rotation != rec.SyncedRotation;
        rec.SyncedPosition = t.Position;
        rec.SyncedRotation = t.Rotation;
        // A teleport to a new orientation re-anchors the lock at the new orientation.
        if (rotated && B3_IS_NON_NULL(rec.LockJoint))
            RebuildLockJoint(ref rec);
    }

    private void WriteBack(ref BodyRecord rec)
    {
        var xf = b3Body_GetTransform(rec.Body);
        var worldPos = ToVector(xf.p);
        var worldRot = ToQuaternion(xf.q);

        Vector3 pos;
        Quaternion rot;
        if (TryGetParentWorld(rec.Entity, out var parent) && Matrix4x4.Invert(parent, out var inv))
        {
            pos = Vector3.Transform(worldPos, inv);
            rot = Quaternion.Normalize(Quaternion.Concatenate(worldRot, Quaternion.Conjugate(Rotation(parent))));
        }
        else
        {
            pos = worldPos;
            rot = worldRot;
        }
        // q and -q are the same rotation; keep the sign continuous so interpolation takes the short way round.
        if (Quaternion.Dot(rot, rec.SyncedRotation) < 0f)
            rot = Quaternion.Negate(rot);

        ref var t = ref rec.Entity.Get<Transform3D>();
        t.Position = pos;
        t.Rotation = rot;
        rec.SyncedPosition = pos;
        rec.SyncedRotation = rot;
    }

    private void CollectEvents()
    {
        var contacts = b3World_GetContactEvents(_worldId);
        for (var i = 0; i < contacts.beginCount; i++)
        {
            ref readonly var e = ref contacts.beginEvents[i];
            if (!_entityByShape.TryGetValue(ShapeKey(e.shapeIdA), out var a) ||
                !_entityByShape.TryGetValue(ShapeKey(e.shapeIdB), out var b))
                continue;
            var normal = Vector3.Zero;
            if (b3Contact_IsValid(e.contactId))
            {
                var data = b3Contact_GetData(e.contactId);
                if (data.manifoldCount > 0 && data.manifolds != null)
                    normal = ToVector(data.manifolds[0].normal);
            }
            _events.BeginBuffer.Add(new ContactEvent3D(a, b, normal));
        }
        for (var i = 0; i < contacts.endCount; i++)
        {
            ref readonly var e = ref contacts.endEvents[i];
            if (_entityByShape.TryGetValue(ShapeKey(e.shapeIdA), out var a) &&
                _entityByShape.TryGetValue(ShapeKey(e.shapeIdB), out var b))
                _events.EndBuffer.Add(new ContactEvent3D(a, b, Vector3.Zero));
        }

        var sensors = b3World_GetSensorEvents(_worldId);
        for (var i = 0; i < sensors.beginCount; i++)
        {
            ref readonly var e = ref sensors.beginEvents[i];
            if (_entityByShape.TryGetValue(ShapeKey(e.sensorShapeId), out var trigger) &&
                _entityByShape.TryGetValue(ShapeKey(e.visitorShapeId), out var other))
                _events.EnterBuffer.Add(new TriggerEvent3D(trigger, other));
        }
        for (var i = 0; i < sensors.endCount; i++)
        {
            ref readonly var e = ref sensors.endEvents[i];
            if (_entityByShape.TryGetValue(ShapeKey(e.sensorShapeId), out var trigger) &&
                _entityByShape.TryGetValue(ShapeKey(e.visitorShapeId), out var other))
                _events.ExitBuffer.Add(new TriggerEvent3D(trigger, other));
        }
    }

    // ---------------------------------------------------------------- queries

    private void RunOverlapBox(Vector3 center, Vector3 size, Quaternion rotation, uint mask, List<Entity> target)
    {
        if (!IsFinite(center)) return;
        var q = Normalized(rotation);
        var hx = MathF.Max(MathF.Abs(size.X) * 0.5f, MinExtent);
        var hy = MathF.Max(MathF.Abs(size.Y) * 0.5f, MinExtent);
        var hz = MathF.Max(MathF.Abs(size.Z) * 0.5f, MinExtent);
        // Proxy points are relative to the query origin (the box center).
        var corners = stackalloc b3Vec3[8];
        for (var i = 0; i < 8; i++)
        {
            var c = new Vector3((i & 1) != 0 ? hx : -hx, (i & 2) != 0 ? hy : -hy, (i & 4) != 0 ? hz : -hz);
            corners[i] = ToB3(Vector3.Transform(c, q));
        }
        var proxy = new b3ShapeProxy { points = corners, count = 8, radius = 0f };
        RunOverlap(center, &proxy, mask, target);
    }

    private void RunOverlapSphere(Vector3 center, float radius, uint mask, List<Entity> target)
    {
        if (!IsFinite(center) || !float.IsFinite(radius)) return;
        var point = default(b3Vec3);
        var proxy = new b3ShapeProxy { points = &point, count = 1, radius = MathF.Max(radius, MinExtent) };
        RunOverlap(center, &proxy, mask, target);
    }

    private void RunOverlap(Vector3 origin, b3ShapeProxy* proxy, uint mask, List<Entity> target)
    {
        _overlapTarget = target;
        try
        {
            b3World_OverlapShape(WorldId, ToB3(origin), proxy, QueryFilter(mask), &OverlapCallback, Context);
        }
        finally
        {
            _overlapTarget = null;
        }
    }

    private int CopyScratch(Span<Entity> results)
    {
        var n = Math.Min(results.Length, _overlapScratch.Count);
        for (var i = 0; i < n; i++)
            results[i] = _overlapScratch[i];
        _overlapScratch.Clear();
        return n;
    }

    // Native callbacks: must not throw (an exception can't unwind through Box3D).
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static bool OverlapCallback(b3ShapeId shapeId, void* context)
    {
        var self = (PhysicsWorld3D)GCHandle.FromIntPtr((nint)context).Target!;
        if (self._overlapTarget != null && self._entityByShape.TryGetValue(ShapeKey(shapeId), out var entity))
            self._overlapTarget.Add(entity);
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float RayCallback(b3ShapeId shapeId, b3Vec3 point, b3Vec3 normal, float fraction,
        ulong userMaterialId, int triangleIndex, int childIndex, void* context)
    {
        if (b3Shape_IsSensor(shapeId))
            return -1f; // skip triggers
        var self = (PhysicsWorld3D)GCHandle.FromIntPtr((nint)context).Target!;
        self._rayHit = true;
        self._rayShape = shapeId;
        self._rayPoint = point;
        self._rayNormal = normal;
        self._rayFraction = fraction;
        return fraction; // clip to the closest hit so far
    }

    // ---------------------------------------------------------------- helpers

    private b3WorldId WorldId => _disposed ? throw new ObjectDisposedException(nameof(PhysicsWorld3D)) : _worldId;

    private void* Context => (void*)GCHandle.ToIntPtr(_self);

    private static b3QueryFilter QueryFilter(uint mask) =>
        new() { categoryBits = ulong.MaxValue, maskBits = mask };

    private static ulong ShapeKey(b3ShapeId id) =>
        ((ulong)(uint)id.index1 << 32) | ((ulong)id.world0 << 16) | id.generation;

    private static b3BodyType ToB3(BodyType3D type) => type switch
    {
        BodyType3D.Dynamic => b3BodyType.b3_dynamicBody,
        BodyType3D.Kinematic => b3BodyType.b3_kinematicBody,
        _ => b3BodyType.b3_staticBody,
    };

    private static b3Vec3 ToB3(Vector3 v) => new() { x = v.X, y = v.Y, z = v.Z };

    private static Vector3 ToVector(b3Vec3 v) => new(v.x, v.y, v.z);

    private static b3Quat ToB3(Quaternion q)
    {
        q = Normalized(q);
        return new b3Quat { v = new b3Vec3 { x = q.X, y = q.Y, z = q.Z }, s = q.W };
    }

    private static Quaternion ToQuaternion(b3Quat q) => new(q.v.x, q.v.y, q.v.z, q.s);

    /// <summary>A unit quaternion; identity for a zero or non-finite one (Box3D asserts on non-unit rotations).</summary>
    private static Quaternion Normalized(Quaternion q)
    {
        var lenSq = q.LengthSquared();
        if (!(lenSq > 1e-12f) || !float.IsFinite(lenSq))
            return Quaternion.Identity;
        return MathF.Abs(lenSq - 1f) < 1e-6f ? q : Quaternion.Normalize(q);
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>
    /// The current world matrix of the entity's parent chain, composed from the ancestors' own
    /// <see cref="Transform3D"/>/<see cref="Transform2D"/> (like the propagation system: Transform3D wins, and an
    /// ancestor without a transform counts as identity). Doesn't use <see cref="WorldMatrix"/>, which is only
    /// computed in PostUpdate and so is missing or a frame stale during FixedUpdate.
    /// </summary>
    /// <returns>False for a root entity.</returns>
    private static bool TryGetParentWorld(Entity entity, out Matrix4x4 matrix)
    {
        var ancestor = entity.Parent;
        matrix = Matrix4x4.Identity;
        if (!ancestor.IsAlive)
            return false;
        while (ancestor.IsAlive)
        {
            if (ancestor.TryGet<Transform3D>(out var t3))
                matrix *= t3.ToMatrix();
            else if (ancestor.TryGet<Transform2D>(out var t2))
                matrix *= t2.ToMatrix();
            ancestor = ancestor.Parent;
        }
        return true;
    }

    /// <summary>The rotation of a world matrix (scale removed; identity if it can't be decomposed).</summary>
    private static Quaternion Rotation(in Matrix4x4 m) =>
        Matrix4x4.Decompose(m, out _, out var rotation, out _) ? Normalized(rotation) : Quaternion.Identity;

    private static void LocalToWorld(in Transform3D t, bool parented, in Matrix4x4 parent, out Vector3 position, out Quaternion rotation)
    {
        if (parented)
        {
            position = Vector3.Transform(t.Position, parent);
            rotation = Quaternion.Concatenate(Normalized(t.Rotation), Rotation(parent));
        }
        else
        {
            position = t.Position;
            rotation = t.Rotation;
        }
    }
}
