using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuUtilities;
using BepuUtilities.Memory;
using Yeti.Assets;
using Yeti.Transforms;

namespace Yeti.Physics3D;

/// <summary>
/// The 3D physics world: velocities, forces, raycasts and overlap queries. A resource added by
/// <see cref="Physics3DPlugin"/>; get it with <c>app.Resources.Get&lt;PhysicsWorld3D&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// Units are SI: meters, kilograms (from <see cref="Collider3D.Density"/>, kg/m³), seconds and radians. The world is
/// right-handed with +Y up. Forces are in newtons, impulses in N·s, torques in N·m. A body's velocity is the velocity
/// of its collider's center (its center of mass).
/// </para>
/// <para>
/// Each fixed step the plugin's system: (1) creates/destroys bodies for entities that gained/lost
/// <see cref="RigidBody3D"/> + <see cref="Collider3D"/> + <see cref="Transform3D"/>, and applies changed settings;
/// (2) pushes edited <see cref="Transform3D"/>s into the simulation (a teleport, for every body type), and
/// re-pushes static and kinematic children whose parent chain moved (the parent pose is composed from the
/// ancestors' current transforms; dynamic bodies should be roots);
/// (3) steps with the fixed delta; (4) writes awake dynamic and kinematic bodies back to <see cref="Transform3D"/>,
/// then re-pushes static and kinematic children of the bodies that moved, so they follow in the same step;
/// (5) fills <see cref="CollisionEvents3D"/>.
/// </para>
/// <para>
/// Call these methods from systems (not from another thread). An entity whose body doesn't exist yet (spawned
/// since the last step) gets its body created on first use, so spawning and immediately setting a velocity works.
/// Methods taking an entity throw <see cref="InvalidOperationException"/> if it isn't alive or lacks any of the
/// three components.
/// </para>
/// </remarks>
public sealed partial class PhysicsWorld3D : IDisposable
{
    private const float MinExtent = 0.001f; // meters; keeps shapes non-degenerate

    private readonly World _world;
    private readonly Time _time;
    private readonly Query<RigidBody3D, Collider3D, Transform3D> _query;
    private readonly CollisionEvents3D _events;
    private readonly float _sleepThreshold;
    private readonly BufferPool _pool;
    private readonly ThreadDispatcher? _dispatcher;
    private readonly BepuState _state;
    private Simulation _sim;
    private bool _disposed;

    private BodyRecord[] _records = new BodyRecord[64];
    private int _recordCount;
    private readonly Dictionary<int, int> _recordByEntityId = new();
    private readonly Dictionary<MeshShapeKey, MeshShapeEntry> _meshShapes = new();
    private AssetServer? _assets;
    private int _lastSerial;
    private int _stamp;
    private int _placementSerial;

    // Serial -> entity. Retired serials stay until the step's events are collected, so end/exit events still
    // resolve deleted entities.
    private readonly Dictionary<int, SerialEntry> _entityBySerial = new();
    private readonly List<int> _retiredSerials = new();
    private Dictionary<ulong, PairInfo> _touching = new();     // pairs touching after the last step
    private Dictionary<ulong, PairInfo> _touchingNext = new(); // scratch for this step
    private readonly HashSet<ulong> _separated = new();          // previously touching pairs tested apart this step

    // Query scratch (queries are not reentrant).
    private readonly List<CollidableReference> _candidates = new();
    private bool[] _candidateHits = new bool[64];
    private readonly List<Entity> _overlapScratch = new();

    /// <summary>The entity behind a body serial, kept after the body is gone so end events can still name it.</summary>
    private struct SerialEntry
    {
        public Entity Entity;
        public bool Live;
    }

    /// <summary>A body and the components it was built from.</summary>
    private struct BodyRecord
    {
        public Entity Entity;
        public int Serial;
        public bool IsStatic;
        public BodyHandle Body;
        public StaticHandle Static;
        public TypedIndex Shape;
        public RigidBody3D RigidBody;
        public Collider3D Collider;
        public Vector3 SyncedPosition;
        public Quaternion SyncedRotation;
        public int Stamp;
        // World matrix of the parent chain at the last push (static/kinematic children only).
        public bool Parented;
        public Matrix4x4 ParentWorld;
        // A shapeless kinematic body mirroring a static, created when a joint attaches to it (Bepu constraints need bodies).
        public bool HasAnchor;
        public BodyHandle Anchor;
        // Changes whenever something other than the simulation places the body (creation, rebuild, push): world-anchored
        // joints in AnchorSpace3D.Local re-read the entity's placement then.
        public int Placements;
        // ConvexHull and Mesh shapes: the shared shape's key and the mesh revision it was built from; the hull's
        // center in collider space (Bepu recenters hulls on their center).
        public bool MeshShape;
        public MeshShapeKey MeshKey;
        public Vector3 ShapeCenter;
        // A CharacterController3D's body: posed at the entity position plus the controller offset, never rotated with the
        // entity, and never written back (the controller moves it). State is the fallback until the entity has a
        // CharacterControllerState3D component.
        public bool IsController;
        public CharacterControllerState3D State;
    }

    /// <summary>A shape built from a mesh asset, shared by every collider with the same mesh, revision, scale and kind.</summary>
    internal record struct MeshShapeKey(int AssetId, int Revision, Vector3 Scale, bool Hull);

    /// <summary>A mesh or hull shape shared by the bodies that use it.</summary>
    private sealed class MeshShapeEntry
    {
        public TypedIndex Shape;
        public Vector3 Center;
        public float Volume;
        public BodyInertia UnitInertia; // for a mass of 1; scaled by the body's mass
        public int Refs;
    }

    internal PhysicsWorld3D(World world, Time time, Physics3DConfig config, CollisionEvents3D events)
    {
        _world = world;
        _time = time;
        _events = events;
        _query = world.Query<RigidBody3D, Collider3D, Transform3D>();
        _jointQuery = world.Query<Joint3D>();
        _controllerQuery = world.Query<CharacterController3D, Transform3D>().Without<RigidBody3D>();
        _sleepThreshold = config.EnableSleep ? config.SleepThreshold : -1f;
        _subSteps = config.SubSteps;
        _jointSpring = new BepuPhysics.Constraints.SpringSettings(config.JointFrequency, config.JointDampingRatio);

        _pool = new BufferPool();
        var workers = config.WorkerCount;
        if (workers > 1)
            _dispatcher = new ThreadDispatcher(workers);
        _state = new BepuState(_pool, workers, config.Gravity)
        {
            BeginSlop = config.ContactBeginDistance,
            StaySlop = config.ContactEndDistance,
            FrictionCombine = config.FrictionCombine,
            RestitutionCombine = config.RestitutionCombine,
            ContactFrequency = config.ContactFrequency,
            ContactDampingRatio = config.ContactDampingRatio,
            MaxRecoveryVelocity = config.MaxRecoveryVelocity,
        };
        _state.World = this;
        _state.Touching = _touching;
        _sim = Simulation.Create(_pool, new NarrowPhaseCallbacks(_state), new PoseIntegratorCallbacks(_state),
            new SolveDescription(config.SolverIterations, config.SubSteps));
        if (workers > 1)
            _sim.Deterministic = true;
    }

    /// <summary>Where <see cref="Collider3D.Mesh"/> data comes from; null leaves mesh-based colliders without bodies.</summary>
    internal void ConfigureAssets(AssetServer? assets) => _assets = assets;

    /// <summary>World gravity in m/s² (+Y up). Setting a new value wakes every dynamic body.</summary>
    public Vector3 Gravity
    {
        get
        {
            ThrowIfDisposed();
            return _state.Gravity;
        }
        set
        {
            ThrowIfDisposed();
            if (_state.Gravity == value) return;
            _state.Gravity = value;
            for (var i = 0; i < _recordCount; i++)
            {
                if (!IsDynamic(_records[i])) continue;
                var body = _sim.Bodies[_records[i].Body];
                body.Awake = true;
            }
        }
    }

    /// <summary>The number of live bodies.</summary>
    public int BodyCount => _recordCount;

    /// <summary>
    /// An extra test for whether two solid colliders may collide, run after their category and mask allow it; null
    /// (the default) allows every such pair. Use it for rules masks can't express (same team, ...).
    /// </summary>
    /// <remarks>
    /// It may be asked every step for every nearby pair, so keep it cheap, return a stable answer and don't change the
    /// world from it. With <see cref="Physics3DConfig.WorkerCount"/> above 1 it runs on worker threads, concurrently.
    /// Triggers aren't filtered. Allocation-free as long as the delegate is.
    /// </remarks>
    public ContactFilter3D? ContactFilter
    {
        get => _state.Filter;
        set => _state.Filter = value;
    }

    /// <summary>
    /// The number of awake (simulated) dynamic and kinematic bodies. Resting bodies fall asleep after a short while
    /// (see <see cref="Physics3DConfig.EnableSleep"/>) and cost almost nothing until touched.
    /// </summary>
    public int AwakeBodyCount => _disposed ? 0 : _sim.Bodies.ActiveSet.Count;

    /// <summary>Whether <paramref name="entity"/> currently has a physics body.</summary>
    public bool HasBody(Entity entity) =>
        _recordByEntityId.TryGetValue(entity.Id, out var i) && IsSame(_records[i].Entity, entity);

    /// <summary>Whether the entity's body is awake (being simulated). Always false for static bodies.</summary>
    public bool IsAwake(Entity entity)
    {
        ref var rec = ref RecordOf(entity);
        return !rec.IsStatic && _sim.Bodies[rec.Body].Awake;
    }

    /// <summary>The body's linear velocity in m/s. Zero for static bodies.</summary>
    public Vector3 GetVelocity(Entity entity)
    {
        ref var rec = ref RecordOf(entity);
        return rec.IsStatic ? Vector3.Zero : _sim.Bodies[rec.Body].Velocity.Linear;
    }

    /// <summary>Sets the body's linear velocity in m/s. Wakes the body. Ignored for static bodies.</summary>
    public void SetVelocity(Entity entity, Vector3 velocity)
    {
        if (!TryGetMoving(entity, out var body) || !IsFinite(velocity)) return;
        body.Awake = true;
        body.Velocity.Linear = velocity;
    }

    /// <summary>The body's angular velocity in world space, radians/s about each axis (right-hand rule).</summary>
    public Vector3 GetAngularVelocity(Entity entity)
    {
        ref var rec = ref RecordOf(entity);
        return rec.IsStatic ? Vector3.Zero : _sim.Bodies[rec.Body].Velocity.Angular;
    }

    /// <summary>Sets the body's world-space angular velocity in radians/s. Wakes the body. Ignored for static bodies.</summary>
    public void SetAngularVelocity(Entity entity, Vector3 radiansPerSecond)
    {
        if (!TryGetMoving(entity, out var body) || !IsFinite(radiansPerSecond)) return;
        body.Awake = true;
        body.Velocity.Angular = radiansPerSecond;
    }

    /// <summary>
    /// Applies an instant impulse (N·s) at a world <paramref name="point"/>, or at the center of mass if null.
    /// Wakes the body. Only affects dynamic bodies.
    /// </summary>
    public void ApplyImpulse(Entity entity, Vector3 impulse, Vector3? point = null)
    {
        if (!TryGetDynamic(entity, out var body) || !IsFinite(impulse)) return;
        body.Awake = true;
        if (point is { } p)
            body.ApplyImpulse(impulse, p - body.Pose.Position);
        else
            body.ApplyLinearImpulse(impulse);
    }

    /// <summary>
    /// Applies a force (N) for the next step, at a world <paramref name="point"/>, or at the center of mass if null.
    /// Call it every fixed step for a continuous force. Wakes the body. Only affects dynamic bodies.
    /// </summary>
    /// <remarks>Applied as an impulse of <c>force * FixedDelta</c>, so it acts over exactly one fixed step.</remarks>
    public void ApplyForce(Entity entity, Vector3 force, Vector3? point = null) =>
        ApplyImpulse(entity, force * (float)_time.FixedDelta, point);

    /// <summary>
    /// Applies a world-space torque (N·m) for the next step. Call it every fixed step for a continuous torque.
    /// Wakes the body. Only affects dynamic bodies.
    /// </summary>
    public void ApplyTorque(Entity entity, Vector3 torque) =>
        ApplyAngularImpulse(entity, torque * (float)_time.FixedDelta);

    /// <summary>Applies an instant world-space angular impulse (N·m·s). Wakes the body. Only affects dynamic bodies.</summary>
    public void ApplyAngularImpulse(Entity entity, Vector3 impulse)
    {
        if (!TryGetDynamic(entity, out var body) || !IsFinite(impulse)) return;
        body.Awake = true;
        body.ApplyAngularImpulse(impulse);
    }

    /// <summary>Casts a ray against all colliders and returns the closest hit.</summary>
    /// <param name="origin">Ray start in world space.</param>
    /// <param name="direction">Ray direction; need not be normalized.</param>
    /// <param name="distance">Ray length in meters.</param>
    /// <param name="mask">Only colliders whose <see cref="Collider3D.Category"/> intersects this mask are hit.</param>
    /// <param name="hit">The closest hit, if any.</param>
    /// <returns>True if something was hit.</returns>
    /// <remarks>Triggers are ignored. A ray starting inside a collider doesn't hit that collider.</remarks>
    public bool Raycast(Vector3 origin, Vector3 direction, float distance, uint mask, out RaycastHit3D hit) =>
        Raycast(origin, direction, distance, mask, includeTriggers: false, out hit);

    /// <summary>Casts a ray against all colliders, optionally including triggers, and returns the closest hit.</summary>
    /// <param name="origin">Ray start in world space.</param>
    /// <param name="direction">Ray direction; need not be normalized.</param>
    /// <param name="distance">Ray length in meters.</param>
    /// <param name="mask">Only colliders whose <see cref="Collider3D.Category"/> intersects this mask are hit.</param>
    /// <param name="includeTriggers">Whether triggers (<see cref="Collider3D.IsTrigger"/>) can be hit. The other overloads pass false.</param>
    /// <param name="hit">The closest hit, if any.</param>
    /// <returns>True if something was hit.</returns>
    /// <remarks>A ray starting inside a collider doesn't hit that collider.</remarks>
    public bool Raycast(Vector3 origin, Vector3 direction, float distance, uint mask, bool includeTriggers, out RaycastHit3D hit)
    {
        ThrowIfDisposed();
        hit = default;
        var len = direction.Length();
        if (!(len > 0f) || !(distance > 0f) || !float.IsFinite(len) || !float.IsFinite(distance) || !IsFinite(origin))
            return false;

        var handler = new ClosestRayHandler(_state, mask, includeTriggers);
        _sim.RayCast(origin, direction / len, distance, _pool, ref handler);
        if (!handler.Hit || !TryGetEntity(handler.Collidable, out var entity))
            return false;

        var normal = handler.Normal;
        var nlen = normal.Length();
        hit.Entity = entity;
        hit.Distance = handler.T;
        hit.Fraction = handler.T / distance;
        hit.Point = origin + direction / len * handler.T;
        hit.Normal = nlen > 0f ? normal / nlen : Vector3.Zero;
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
    /// <remarks>The test is exact (shape against shape); touching counts as overlapping.</remarks>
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
    /// <remarks>The test is exact (shape against shape); touching counts as overlapping.</remarks>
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

    /// <summary>Destroys the simulation and frees its memory. Called by the plugin on app shutdown.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sim.Dispose();
        _state.Info.Dispose();
        _dispatcher?.Dispose();
        _pool.Clear();
        _sim = null!;
        _recordCount = 0;
        _recordByEntityId.Clear();
        _entityBySerial.Clear();
        _retiredSerials.Clear();
        _touching.Clear();
        _touchingNext.Clear();
        _jointCount = 0;
        _jointByEntityId.Clear();
        _meshShapes.Clear(); // freed with the pool
        _terrains.Clear(); // freed with the pool
    }

    // ---------------------------------------------------------------- step

    /// <summary>Runs one full sync + step. Called by <see cref="Physics3DSystem"/> in FixedUpdate.</summary>
    internal void Step(float dt)
    {
        if (_disposed) return;
        _events.Clear();
        SyncBodies();

        // 3: step.
        for (var w = 0; w < _state.WorkerPairs.Length; w++)
            _state.WorkerPairs[w].Clear();
        _sim.Timestep(dt, _dispatcher);

        // 4: write moving bodies back.
        for (var i = 0; i < _recordCount; i++)
        {
            ref var rec = ref _records[i];
            if (rec.IsStatic || rec.IsController) continue;
            var body = _sim.Bodies[rec.Body];
            if (body.Awake)
                WriteBack(ref rec, body.Pose);
        }
        // Static and kinematic children whose parents physics just moved follow in this step, not the next one.
        FollowParents();

        // 5: events.
        CheckJointBreaks(dt);
        CollectEvents();
        for (var i = 0; i < _retiredSerials.Count; i++)
            _entityBySerial.Remove(_retiredSerials[i]);
        _retiredSerials.Clear();
    }

    /// <summary>
    /// Brings the backend in line with the components without stepping: creates bodies for new entities, applies changed
    /// settings and edited transforms, and removes bodies whose entity is gone. The first part of every step; also run
    /// on <see cref="App.WorldRestored"/> (an editor Stop or undo), so queries made before the next step see the
    /// restored bodies.
    /// </summary>
    internal void SyncBodies()
    {
        if (_disposed) return;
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
                // A mesh-based collider has no body until its mesh has loaded (an existing one goes with the stamp below).
                var meshRevision = 0;
                if (colliders[i].UsesMesh && !TryGetMesh(colliders[i], out _, out meshRevision))
                    continue;
                var index = FindRecord(entity);
                if (index >= 0 && _records[index].IsController)
                {
                    RemoveRecordAt(index); // it was a character controller until now
                    index = -1;
                }
                if (index < 0)
                {
                    index = CreateRecord(entity, bodies[i], colliders[i], transforms[i]);
                }
                else
                {
                    ref var rec = ref _records[index];
                    ref readonly var t = ref transforms[i];
                    var meshChanged = rec.MeshShape && rec.MeshKey.Revision != meshRevision;
                    if (!SyncSettings(ref rec, bodies[i], colliders[i], t, meshChanged)
                        && (t.Position != rec.SyncedPosition || t.Rotation != rec.SyncedRotation || ParentMoved(rec)))
                        PushTransform(ref rec, t);
                }
                _records[index].Stamp = _stamp;
            }
        }

        // 1a: character controllers.
        SyncControllers();
        SyncTerrains(); // terrain chunk colliders (PhysicsWorld3D.Terrain.cs)

        // 1b: destroy bodies whose entity is gone or lost a component.
        for (var i = _recordCount - 1; i >= 0; i--)
        {
            if (_records[i].Stamp != _stamp)
                RemoveRecordAt(i);
        }
        AddMissingControllerStates();

        // 1c: joints, now that their bodies exist.
        SyncJoints();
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

    private ref BodyRecord RecordOf(Entity entity)
    {
        ThrowIfDisposed();
        if (!entity.IsAlive)
            throw new InvalidOperationException("The entity is not alive.");
        var index = FindRecord(entity);
        if (index >= 0)
            return ref _records[index];
        if (!entity.TryGet<RigidBody3D>(out var rb) || !entity.TryGet<Collider3D>(out var col) || !entity.TryGet<Transform3D>(out var t))
            throw new InvalidOperationException(
                $"Entity {entity.Id} has no physics body: it needs RigidBody3D, Collider3D and Transform3D.");
        if (col.UsesMesh && !TryGetMesh(col, out _, out _))
            throw new InvalidOperationException($"Entity {entity.Id} has no physics body yet: its collider's mesh isn't loaded.");
        // Created ahead of the next step; that step's sync will mark it as still present.
        index = CreateRecord(entity, rb, col, t);
        _records[index].Stamp = _stamp;
        return ref _records[index];
    }

    private bool TryGetMoving(Entity entity, out BodyReference body)
    {
        ref var rec = ref RecordOf(entity);
        body = rec.IsStatic ? default : _sim.Bodies[rec.Body];
        return !rec.IsStatic;
    }

    private bool TryGetDynamic(Entity entity, out BodyReference body)
    {
        ref var rec = ref RecordOf(entity);
        var dynamic = IsDynamic(rec);
        body = dynamic ? _sim.Bodies[rec.Body] : default;
        return dynamic;
    }

    private int CreateRecord(Entity entity, in RigidBody3D rb, in Collider3D col, in Transform3D t, bool controller = false)
    {
        if (_recordCount == _records.Length)
            Array.Resize(ref _records, _records.Length * 2);
        var index = _recordCount++;
        ref var rec = ref _records[index];
        rec = new BodyRecord
        {
            Entity = entity,
            RigidBody = rb,
            Collider = col,
            SyncedPosition = t.Position,
            SyncedRotation = t.Rotation,
            IsController = controller,
        };
        rec.Parented = TryGetParentWorld(entity, out rec.ParentWorld);
        LocalToWorld(t, rec.Parented, rec.ParentWorld, out var worldPos, out var worldRot);
        CreateCollidable(ref rec, worldPos, worldRot, default);
        _recordByEntityId[entity.Id] = index;
        return index;
    }

    private void RemoveRecordAt(int index)
    {
        DestroyCollidable(ref _records[index]);
        _recordByEntityId.Remove(_records[index].Entity.Id);

        var last = --_recordCount;
        if (index != last)
        {
            _records[index] = _records[last];
            _recordByEntityId[_records[index].Entity.Id] = index;
        }
        _records[last] = default;
    }

    /// <summary>
    /// Creates the Bepu static or body for a record, with the entity's world pose. <paramref name="serial"/> keeps an
    /// existing identity (a rebuild); 0 assigns a new one.
    /// </summary>
    private void CreateCollidable(ref BodyRecord rec, Vector3 entityPos, Quaternion entityRot, BodyVelocity velocity, int serial = 0)
    {
        ref readonly var col = ref rec.Collider;
        ref readonly var rb = ref rec.RigidBody;
        var info = new ColliderInfo
        {
            Serial = serial != 0 ? serial : ++_lastSerial,
            Category = col.Category,
            Mask = col.Mask,
            Group = col.Group,
            Friction = col.Friction,
            Restitution = col.Restitution,
            IsTrigger = col.IsTrigger,
            GravityScale = rb.GravityScale,
            LinearDamping = rb.LinearDamping,
            AngularDamping = rb.AngularDamping,
        };
        rec.Serial = info.Serial;
        rec.Placements = ++_placementSerial;
        _entityBySerial[info.Serial] = new SerialEntry { Entity = rec.Entity, Live = true };

        BodyInertia inertia;
        rec.ShapeCenter = Vector3.Zero;
        rec.MeshShape = false;
        switch (col.Shape)
        {
            case Shape3D.ConvexHull:
            case Shape3D.Mesh:
            {
                var entry = AcquireMeshShape(col, out rec.MeshKey);
                rec.MeshShape = true;
                rec.Shape = entry.Shape;
                rec.ShapeCenter = entry.Center;
                var unit = entry.UnitInertia;
                var mass = Mass(col.Density, entry.Volume);
                inertia = new BodyInertia { InverseMass = unit.InverseMass / mass, InverseInertiaTensor = Scale(unit.InverseInertiaTensor, 1f / mass) };
                break;
            }
            case Shape3D.Sphere:
            {
                var r = MathF.Max(col.Radius, MinExtent);
                var sphere = new Sphere(r);
                rec.Shape = _sim.Shapes.Add(sphere);
                inertia = sphere.ComputeInertia(Mass(col.Density, 4f / 3f * MathF.PI * r * r * r));
                break;
            }
            case Shape3D.Capsule:
            {
                var r = MathF.Max(col.Radius, MinExtent);
                var length = MathF.Max(col.Height - 2 * r, 0f);
                var volume = MathF.PI * r * r * length + 4f / 3f * MathF.PI * r * r * r;
                if (length > 0f)
                {
                    var capsule = new Capsule(r, length);
                    rec.Shape = _sim.Shapes.Add(capsule);
                    inertia = capsule.ComputeInertia(Mass(col.Density, volume));
                }
                else
                {
                    var sphere = new Sphere(r);
                    rec.Shape = _sim.Shapes.Add(sphere);
                    inertia = sphere.ComputeInertia(Mass(col.Density, volume));
                }
                break;
            }
            default:
            {
                var size = Vector3.Max(Vector3.Abs(col.Size), new Vector3(2 * MinExtent));
                var box = new Box(size.X, size.Y, size.Z);
                rec.Shape = _sim.Shapes.Add(box);
                inertia = box.ComputeInertia(Mass(col.Density, size.X * size.Y * size.Z));
                break;
            }
        }

        var pose = ShapePose(BodyOffset(rec), col.Rotation, entityPos, rec.IsController ? Quaternion.Identity : entityRot);
        // Triangle meshes have no volume: a dynamic body with one is simulated as kinematic (documented on Shape3D.Mesh).
        var type = rb.Type == BodyType3D.Dynamic && col.Shape == Shape3D.Mesh ? BodyType3D.Kinematic : rb.Type;
        rec.IsStatic = type == BodyType3D.Static;
        if (rec.IsStatic)
        {
            var description = new StaticDescription(pose, rec.Shape);
            rec.Static = _sim.Statics.Add(description);
            _state.Info.Allocate(rec.Static) = info;
            return;
        }

        // A minimum speculative margin keeps resting and slowly separating pairs in the narrow phase, so touch
        // tracking (BepuState.StaySlop) sees them.
        var collidable = new CollidableDescription(rec.Shape, _state.StaySlop, float.MaxValue,
            rb.Bullet ? ContinuousDetection.Continuous(1e-3f, 1e-3f) : ContinuousDetection.Passive);
        var activity = new BodyActivityDescription(_sleepThreshold);
        BodyDescription body;
        if (type == BodyType3D.Kinematic)
        {
            body = BodyDescription.CreateKinematic(pose, velocity, collidable, activity);
        }
        else
        {
            LockRotation(ref inertia, rb.LockRotation);
            body = BodyDescription.CreateDynamic(pose, velocity, inertia, collidable, activity);
        }
        rec.Body = _sim.Bodies.Add(body);
        _state.Info.Allocate(rec.Body) = info;
    }

    /// <summary>Removes the Bepu static or body. With <paramref name="retire"/> false the serial lives on (a rebuild).</summary>
    private void DestroyCollidable(ref BodyRecord rec, bool retire = true)
    {
        // Bepu removes a body's constraints with it; take the joints down first so their handles never go stale.
        if (rec.HasAnchor)
        {
            DetachJoints(rec.Anchor);
            _sim.Bodies.Remove(rec.Anchor);
            rec.HasAnchor = false;
        }
        if (rec.IsStatic)
        {
            _sim.Statics.Remove(rec.Static);
        }
        else
        {
            DetachJoints(rec.Body);
            _sim.Bodies.Remove(rec.Body);
        }
        if (rec.MeshShape)
        {
            ReleaseMeshShape(rec.MeshKey);
            rec.MeshShape = false;
        }
        else
        {
            _sim.Shapes.Remove(rec.Shape);
        }
        if (!retire) return;
        // Keep the entity resolvable until this step's events are out.
        ref var entry = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(_entityBySerial, rec.Serial);
        if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref entry))
            entry.Live = false;
        _retiredSerials.Add(rec.Serial);
    }

    private static float Mass(float density, float volume)
    {
        var mass = density * volume;
        return mass > 0f && float.IsFinite(mass) ? mass : 1f;
    }

    /// <summary>Infinite rotational inertia about each locked body axis (zeroes its row and column of the inverse).</summary>
    private static void LockRotation(ref BodyInertia inertia, RotationLock3D locks)
    {
        ref var t = ref inertia.InverseInertiaTensor;
        if ((locks & RotationLock3D.X) != 0) { t.XX = 0; t.YX = 0; t.ZX = 0; }
        if ((locks & RotationLock3D.Y) != 0) { t.YX = 0; t.YY = 0; t.ZY = 0; }
        if ((locks & RotationLock3D.Z) != 0) { t.ZX = 0; t.ZY = 0; t.ZZ = 0; }
    }

    /// <summary>Applies changed settings. Returns true if the collidable was rebuilt (at the current transform).</summary>
    private bool SyncSettings(ref BodyRecord rec, in RigidBody3D rb, in Collider3D col, in Transform3D t, bool meshChanged)
    {
        var bodyChanged = !rec.RigidBody.SameAs(rb);
        var colliderChanged = !rec.Collider.SameAs(col);
        if (!bodyChanged && !colliderChanged && !meshChanged)
            return false;

        if (meshChanged || !SameGeometry(rec.Collider, col) || rec.RigidBody.Type != rb.Type
            || rec.RigidBody.LockRotation != rb.LockRotation || rec.RigidBody.Bullet != rb.Bullet)
        {
            // Rebuild, keeping the velocity of a moving body. The body keeps its identity (serial), so pairs it is
            // touching don't report End + Begin. Toggling IsTrigger is the exception: solid contacts end and trigger
            // overlaps begin (or the reverse), so it gets a new identity.
            var velocity = default(BodyVelocity);
            if (!rec.IsStatic && rb.Type != BodyType3D.Static)
                velocity = _sim.Bodies[rec.Body].Velocity;
            var keep = rec.Collider.IsTrigger == col.IsTrigger;
            var serial = rec.Serial;
            DestroyCollidable(ref rec, retire: !keep);
            rec.RigidBody = rb;
            rec.Collider = col;
            rec.Parented = TryGetParentWorld(rec.Entity, out rec.ParentWorld);
            LocalToWorld(t, rec.Parented, rec.ParentWorld, out var worldPos, out var worldRot);
            CreateCollidable(ref rec, worldPos, worldRot, velocity, keep ? serial : 0);
            rec.SyncedPosition = t.Position;
            rec.SyncedRotation = t.Rotation;
            return true;
        }

        // Only material, filtering or integrator settings changed: update in place.
        ref var info = ref _state.Info[Collidable(rec)];
        var oldCategory = info.Category;
        var oldMask = info.Mask;
        info.Friction = col.Friction;
        info.Restitution = col.Restitution;
        info.Category = col.Category;
        info.Mask = col.Mask;
        info.GravityScale = rb.GravityScale;
        info.LinearDamping = rb.LinearDamping;
        info.AngularDamping = rb.AngularDamping;
        var filterChanged = oldCategory != col.Category || oldMask != col.Mask;
        rec.RigidBody = rb;
        rec.Collider = col;
        if (!rec.IsStatic)
        {
            var body = _sim.Bodies[rec.Body];
            body.Awake = true; // a sleeping body must see the new gravity, damping or filter
        }
        // Bodies sleeping against it must notice a changed filter (a static, or a kinematic, isn't in their island):
        // otherwise a body resting on a floor that stops colliding with it reports End but hangs in the air.
        if (filterChanged)
            WakeOverlapping(Collidable(rec));
        return false;
    }

    /// <summary>Whether two colliders have the same shape, placement, density and trigger flag (no rebuild needed).</summary>
    private static bool SameGeometry(in Collider3D a, in Collider3D b) =>
        a.Shape == b.Shape && a.Size == b.Size && a.Radius.Equals(b.Radius) && a.Height.Equals(b.Height) && a.Mesh == b.Mesh
        && a.Offset == b.Offset && a.Rotation == b.Rotation && a.Density.Equals(b.Density) && a.IsTrigger == b.IsTrigger;

    private CollidableReference Collidable(in BodyRecord rec) =>
        rec.IsStatic ? new CollidableReference(rec.Static) : _sim.Bodies[rec.Body].CollidableReference;

    /// <summary>
    /// Whether a static or kinematic body's parent chain moved (or it was reparented) since the last push.
    /// Dynamic bodies are simulated in world space and only follow their own <see cref="Transform3D"/>.
    /// </summary>
    private static bool ParentMoved(in BodyRecord rec)
    {
        if (IsDynamic(rec))
            return false;
        var parented = TryGetParentWorld(rec.Entity, out var parentWorld);
        return parented != rec.Parented || (parented && parentWorld != rec.ParentWorld);
    }

    private void PushTransform(ref BodyRecord rec, in Transform3D t)
    {
        rec.Parented = TryGetParentWorld(rec.Entity, out rec.ParentWorld);
        LocalToWorld(t, rec.Parented, rec.ParentWorld, out var worldPos, out var worldRot);
        var pose = ShapePose(BodyOffset(rec), rec.Collider.Rotation, worldPos, rec.IsController ? Quaternion.Identity : worldRot);
        if (rec.IsStatic)
        {
            var description = new StaticDescription(pose, rec.Shape);
            _sim.Statics.ApplyDescription(rec.Static, description);
            if (rec.HasAnchor)
                MoveAnchor(rec.Anchor, pose);
        }
        else
        {
            var body = _sim.Bodies[rec.Body];
            body.Awake = true;
            body.Pose = pose;
            body.UpdateBounds();
        }
        rec.SyncedPosition = t.Position;
        rec.SyncedRotation = t.Rotation;
        rec.Placements = ++_placementSerial;
    }

    /// <summary>
    /// Re-pushes the static and kinematic children whose parent chain moved since their last push (the bodies physics
    /// just wrote back), so they follow their parent in the same step.
    /// </summary>
    private void FollowParents()
    {
        for (var i = 0; i < _recordCount; i++)
        {
            ref var rec = ref _records[i];
            if (!rec.Parented || !ParentMoved(rec) || !rec.Entity.IsAlive) continue;
            PushTransform(ref rec, rec.Entity.Get<Transform3D>());
        }
    }

    private void WriteBack(ref BodyRecord rec, in RigidPose pose)
    {
        // The body sits at the collider's center; undo the collider offset/rotation to get the entity's pose.
        var colRot = Normalized(rec.Collider.Rotation);
        var worldRot = Quaternion.Normalize(Quaternion.Concatenate(Quaternion.Conjugate(colRot), pose.Orientation));
        var worldPos = pose.Position - Vector3.Transform(BodyOffset(rec), worldRot);

        // A kinematic child was placed in its parent's pose at its last push: convert back in that same pose (the
        // parent may have moved since; FollowParents then re-places it).
        Vector3 pos;
        Quaternion rot;
        bool parented;
        Matrix4x4 parent;
        if (!IsDynamic(rec))
        {
            parented = rec.Parented;
            parent = rec.ParentWorld;
        }
        else
        {
            parented = TryGetParentWorld(rec.Entity, out parent);
        }
        if (parented && Matrix4x4.Invert(parent, out var inv))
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

    /// <summary>
    /// The collider's world pose (where the Bepu body or static sits) for an entity world pose. <paramref name="offset"/>
    /// is <see cref="BodyOffset"/>.
    /// </summary>
    private static RigidPose ShapePose(Vector3 offset, Quaternion colliderRotation, Vector3 entityPos, Quaternion entityRot)
    {
        entityRot = Normalized(entityRot);
        var position = entityPos + Vector3.Transform(offset, entityRot);
        var orientation = Quaternion.Normalize(Quaternion.Concatenate(Normalized(colliderRotation), entityRot));
        if (!IsFinite(position)) position = Vector3.Zero;
        return new RigidPose(position, orientation);
    }

    /// <summary>
    /// Where the Bepu body sits in entity space: the collider offset, plus a convex hull's center (Bepu recenters hulls),
    /// which is in the collider's rotated frame.
    /// </summary>
    private static Vector3 BodyOffset(in BodyRecord rec) =>
        rec.ShapeCenter == Vector3.Zero
            ? rec.Collider.Offset
            : rec.Collider.Offset + Vector3.Transform(rec.ShapeCenter, Normalized(rec.Collider.Rotation));

    /// <summary>Whether the body is simulated as dynamic (a dynamic body with a triangle mesh is kinematic).</summary>
    private static bool IsDynamic(in BodyRecord rec) =>
        rec.RigidBody.Type == BodyType3D.Dynamic && rec.Collider.Shape != Shape3D.Mesh;

    // ---------------------------------------------------------------- mesh shapes

    private bool TryGetMesh(in Collider3D col, out CollisionMeshData data, out int revision)
    {
        revision = 0;
        data = null!;
        if (_assets == null || !col.Mesh.IsValid || !_assets.TryGet<CollisionMeshData>(col.Mesh.Id, out var loaded))
            return false;
        data = loaded;
        revision = _assets.GetRevision(col.Mesh.Id);
        return true;
    }

    /// <summary>Gets (building on first use) the shared Bepu shape for a ConvexHull or Mesh collider and adds a reference.</summary>
    private MeshShapeEntry AcquireMeshShape(in Collider3D col, out MeshShapeKey key)
    {
        TryGetMesh(col, out var data, out var revision); // the caller checked it is loaded
        var scale = col.Size;
        if (!IsFinite(scale)) scale = Vector3.One;
        // Keep each axis away from zero (degenerate shapes); keep the sign, which mirrors.
        scale = new Vector3(NonZero(scale.X), NonZero(scale.Y), NonZero(scale.Z));
        var hull = col.Shape == Shape3D.ConvexHull;
        key = new MeshShapeKey(col.Mesh.Id, revision, scale, hull);
        if (!_meshShapes.TryGetValue(key, out var entry))
        {
            entry = hull ? BuildHull(data, scale) : BuildMesh(data, scale);
            _meshShapes.Add(key, entry);
        }
        entry.Refs++;
        return entry;
    }

    private void ReleaseMeshShape(in MeshShapeKey key)
    {
        if (!_meshShapes.TryGetValue(key, out var entry) || --entry.Refs > 0) return;
        _sim.Shapes.RemoveAndDispose(entry.Shape, _pool);
        _meshShapes.Remove(key);
    }

    private static float NonZero(float v) => MathF.Abs(v) < MinExtent ? (v < 0 ? -MinExtent : MinExtent) : v;

    private MeshShapeEntry BuildHull(CollisionMeshData data, Vector3 scale)
    {
        var points = new Vector3[data.Vertices.Length];
        for (var i = 0; i < points.Length; i++)
            points[i] = data.Vertices[i] * scale;
        if (points.Length >= 4)
        {
            ConvexHullHelper.CreateShape(points, _pool, out var center, out var hull);
            if (hull.FaceToVertexIndicesStart.Length > 0)
            {
                var volume = HullVolume(hull);
                if (volume > 1e-9f)
                {
                    return new MeshShapeEntry
                    {
                        Shape = _sim.Shapes.Add(hull), Center = center, Volume = volume, UnitInertia = hull.ComputeInertia(1f),
                    };
                }
            }
            hull.Dispose(_pool);
        }
        return BoundsBox(points); // flat or too few points: no solid hull
    }

    private MeshShapeEntry BuildMesh(CollisionMeshData data, Vector3 scale)
    {
        var count = data.TriangleCount;
        if (count == 0)
        {
            var points = new Vector3[data.Vertices.Length];
            for (var i = 0; i < points.Length; i++) points[i] = data.Vertices[i] * scale;
            return BoundsBox(points);
        }
        _pool.Take<Triangle>(count, out var triangles);
        var v = data.Vertices;
        var ix = data.Indices;
        // Bepu's triangles face the side from which they look clockwise; the data is counter-clockwise, so swap.
        // A mirroring scale flips them back.
        var mirrored = scale.X * scale.Y * scale.Z < 0;
        for (var t = 0; t < count; t++)
        {
            var a = v[ix[3 * t]];
            var b = v[ix[3 * t + 1]];
            var c = v[ix[3 * t + 2]];
            triangles[t] = mirrored ? new Triangle(a, b, c) : new Triangle(a, c, b);
        }
        var mesh = new Mesh(triangles, scale, _pool);
        return new MeshShapeEntry { Shape = _sim.Shapes.Add(mesh), Volume = 0f, UnitInertia = default };
    }

    /// <summary>A box around the points, for meshes that can't make a hull or have no triangles.</summary>
    private MeshShapeEntry BoundsBox(Vector3[] points)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var p in points)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        var size = Vector3.Max(max - min, new Vector3(2 * MinExtent));
        var box = new Box(size.X, size.Y, size.Z);
        return new MeshShapeEntry
        {
            Shape = _sim.Shapes.Add(box), Center = (min + max) * 0.5f, Volume = size.X * size.Y * size.Z,
            UnitInertia = box.ComputeInertia(1f),
        };
    }

    /// <summary>The hull's volume, from tetrahedra between its (recentered) origin and each fan-triangulated face.</summary>
    private static float HullVolume(in ConvexHull hull)
    {
        var volume = 0f;
        for (var f = 0; f < hull.FaceToVertexIndicesStart.Length; f++)
        {
            hull.GetVertexIndicesForFace(f, out var face);
            if (face.Length < 3) continue;
            hull.GetPoint(face[0], out var p0);
            for (var k = 1; k + 1 < face.Length; k++)
            {
                hull.GetPoint(face[k], out var p1);
                hull.GetPoint(face[k + 1], out var p2);
                volume += Vector3.Dot(p0, Vector3.Cross(p1, p2)) / 6f;
            }
        }
        return MathF.Abs(volume);
    }

    private static Symmetric3x3 Scale(in Symmetric3x3 m, float s) => new()
    {
        XX = m.XX * s, YX = m.YX * s, YY = m.YY * s, ZX = m.ZX * s, ZY = m.ZY * s, ZZ = m.ZZ * s,
    };

    // ---------------------------------------------------------------- events

    private void CollectEvents()
    {
        var next = _touchingNext;
        next.Clear();
        for (var w = 0; w < _state.WorkerPairs.Length; w++)
        {
            var pairs = _state.WorkerPairs[w];
            for (var i = 0; i < pairs.Count; i++)
            {
                var p = pairs[i];
                if (p.Separated)
                    _separated.Add(p.Key);
                else
                    next.TryAdd(p.Key, p);
            }
        }

        // Pairs the narrow phase didn't test this step: sleeping bodies skip collision detection, and the broad phase
        // drops a pair whose (velocity-expanded) bounds no longer overlap even if it's only millimeters apart. Such a
        // pair keeps touching while all its bodies sleep, or while its bounds are within StaySlop of each other.
        foreach (var (key, p) in _touching)
        {
            if (next.ContainsKey(key) || _separated.Contains(key)
                || !TryGetCollidable(p.SerialA, out var a) || !TryGetCollidable(p.SerialB, out var b))
                continue;
            ref var ia = ref _state.Info[a];
            ref var ib = ref _state.Info[b];
            if ((ia.Category & ib.Mask) == 0 || (ib.Category & ia.Mask) == 0)
                continue; // filtered out since
            if ((!IsAwake(a) && !IsAwake(b)) || (!p.Trigger && BoundsWithin(a, b, _state.StaySlop)))
                next.Add(key, p);
        }
        _separated.Clear();

        foreach (var (key, p) in next)
        {
            if (_touching.ContainsKey(key) || !TryGetSerialEntity(p.SerialA, out var a) || !TryGetSerialEntity(p.SerialB, out var b))
                continue;
            if (p.Trigger)
                _events.EnterBuffer.Add(new TriggerEvent3D(a, b));
            else
                _events.BeginBuffer.Add(new ContactEvent3D(a, b, p.Normal));
        }
        foreach (var (key, p) in _touching)
        {
            if (next.ContainsKey(key) || !TryGetSerialEntity(p.SerialA, out var a) || !TryGetSerialEntity(p.SerialB, out var b))
                continue;
            if (p.Trigger)
                _events.ExitBuffer.Add(new TriggerEvent3D(a, b));
            else
                _events.EndBuffer.Add(new ContactEvent3D(a, b, Vector3.Zero));
        }

        _touchingNext = _touching;
        _touching = next;
        _state.Touching = next;
    }

    /// <summary>Wakes the sleeping bodies whose bounds are within the touch distance of <paramref name="c"/>'s bounds.</summary>
    private void WakeOverlapping(CollidableReference c)
    {
        Bounds(c, out var min, out var max);
        var pad = new Vector3(_state.StaySlop);
        _candidates.Clear();
        var collector = new CandidateCollector(_candidates);
        _sim.BroadPhase.GetOverlaps(min - pad, max + pad, _pool, ref collector);
        for (var i = 0; i < _candidates.Count; i++)
        {
            var other = _candidates[i];
            if (other.Mobility == CollidableMobility.Static) continue;
            var body = _sim.Bodies[other.BodyHandle];
            if (!body.Awake) body.Awake = true;
        }
        _candidates.Clear();
    }

    private bool BoundsWithin(CollidableReference a, CollidableReference b, float distance)
    {
        Bounds(a, out var minA, out var maxA);
        Bounds(b, out var minB, out var maxB);
        var gap = Vector3.Max(minA - maxB, minB - maxA);
        return MathF.Max(gap.X, MathF.Max(gap.Y, gap.Z)) <= distance;
    }

    private void Bounds(CollidableReference c, out Vector3 min, out Vector3 max)
    {
        var box = c.Mobility == CollidableMobility.Static
            ? _sim.Statics[c.StaticHandle].BoundingBox
            : _sim.Bodies[c.BodyHandle].BoundingBox;
        min = box.Min;
        max = box.Max;
    }

    /// <summary>The current Bepu collidable of a live serial.</summary>
    private bool TryGetCollidable(int serial, out CollidableReference collidable)
    {
        collidable = default;
        if (!_entityBySerial.TryGetValue(serial, out var e) || !e.Live
            || !_recordByEntityId.TryGetValue(e.Entity.Id, out var index) || _records[index].Serial != serial)
            return false;
        collidable = Collidable(_records[index]);
        return true;
    }

    private bool IsAwake(CollidableReference c) =>
        c.Mobility != CollidableMobility.Static && _sim.Bodies[c.BodyHandle].Awake;

    private bool TryGetSerialEntity(int serial, out Entity entity)
    {
        if (_entityBySerial.TryGetValue(serial, out var e))
        {
            entity = e.Entity;
            return true;
        }
        entity = default;
        return false;
    }

    /// <summary>Serial to entity for <see cref="ContactFilter"/>; read-only, so safe from worker threads during a step.</summary>
    internal bool TryGetSerialEntityForFilter(int serial, out Entity entity) => TryGetSerialEntity(serial, out entity);

    private bool TryGetEntity(CollidableReference c, out Entity entity) =>
        TryGetSerialEntity(_state.Info[c].Serial, out entity);

    // ---------------------------------------------------------------- queries

    private void RunOverlapBox(Vector3 center, Vector3 size, Quaternion rotation, uint mask, List<Entity> target)
    {
        ThrowIfDisposed();
        if (!IsFinite(center) || !IsFinite(size)) return;
        size = Vector3.Max(Vector3.Abs(size), new Vector3(2 * MinExtent));
        var box = new Box(size.X, size.Y, size.Z);
        RunOverlap(box, center, Normalized(rotation), mask, target);
    }

    private void RunOverlapSphere(Vector3 center, float radius, uint mask, List<Entity> target)
    {
        ThrowIfDisposed();
        if (!IsFinite(center) || !float.IsFinite(radius)) return;
        RunOverlap(new Sphere(MathF.Max(radius, MinExtent)), center, Quaternion.Identity, mask, target);
    }

    /// <summary>Broad-phase bounding-box candidates, then an exact shape test for each.</summary>
    private void RunOverlap<TShape>(TShape shape, Vector3 center, Quaternion rotation, uint mask, List<Entity> target)
        where TShape : unmanaged, IConvexShape
    {
        shape.ComputeBounds(rotation, out var min, out var max);
        _candidates.Clear();
        var collector = new CandidateCollector(_candidates);
        _sim.BroadPhase.GetOverlaps(center + min, center + max, _pool, ref collector);
        if (_candidates.Count == 0) return;

        if (_candidateHits.Length < _candidates.Count)
            _candidateHits = new bool[Math.Max(_candidates.Count, _candidateHits.Length * 2)];
        Array.Clear(_candidateHits, 0, _candidates.Count);

        // The query shape goes in the shape registry for the length of the query, so the batcher can pair it with any
        // shape kind (convex hulls and triangle meshes included) by index.
        var query = _sim.Shapes.Add(shape);
        try
        {
            var batcher = new CollisionBatcher<OverlapTestCallbacks>(_pool, _sim.Shapes,
                _sim.NarrowPhase.CollisionTaskRegistry, 0f, new OverlapTestCallbacks(_candidateHits));
            for (var i = 0; i < _candidates.Count; i++)
            {
                var c = _candidates[i];
                ref var info = ref _state.Info[c];
                if ((info.Category & mask) == 0) continue;
                RigidPose pose;
                TypedIndex other;
                if (c.Mobility == CollidableMobility.Static)
                {
                    var s = _sim.Statics[c.StaticHandle];
                    pose = s.Pose;
                    other = s.Shape;
                }
                else
                {
                    var b = _sim.Bodies[c.BodyHandle];
                    pose = b.Pose;
                    other = b.Collidable.Shape;
                }
                if (!other.Exists) continue;
                batcher.Add(query, other, pose.Position - center, rotation, pose.Orientation, 0f, new PairContinuation(i));
            }
            batcher.Flush();
        }
        finally
        {
            _sim.Shapes.Remove(query);
        }

        for (var i = 0; i < _candidates.Count; i++)
        {
            if (_candidateHits[i] && TryGetEntity(_candidates[i], out var entity))
                target.Add(entity);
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

    // ---------------------------------------------------------------- helpers

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    /// <summary>A unit quaternion; identity for a zero or non-finite one.</summary>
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
            rotation = Normalized(t.Rotation);
        }
    }
}
