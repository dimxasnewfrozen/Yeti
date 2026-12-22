using System.Numerics;
using Box2D.NET;
using Yeti.Transforms;
using static Box2D.NET.B2Bodies;
using static Box2D.NET.B2Contacts;
using static Box2D.NET.B2Distances;
using static Box2D.NET.B2Geometries;
using static Box2D.NET.B2MathFunction;
using static Box2D.NET.B2Shapes;
using static Box2D.NET.B2Types;
using static Box2D.NET.B2Worlds;

namespace Yeti.Physics2D;

/// <summary>
/// The 2D physics world: velocities, forces, raycasts and overlap queries. A resource added by
/// <see cref="Physics2DPlugin"/>; get it with <c>app.Resources.Get&lt;PhysicsWorld2D&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// All positions, sizes and velocities are in <b>pixels</b> (+Y down) and radians. Forces are in kg·px/s² and
/// impulses in kg·px/s, where mass comes from <see cref="Collider2D.Density"/> (kg per square simulation meter).
/// </para>
/// <para>
/// Each fixed step the plugin's system: (1) creates/destroys bodies for entities that gained/lost
/// <see cref="RigidBody2D"/> + <see cref="Collider2D"/> + <see cref="Transform2D"/>, and applies changed settings;
/// (2) pushes edited <see cref="Transform2D"/>s into the simulation (a teleport, for every body type), and
/// re-pushes static and kinematic children whose parent chain moved (the parent pose is composed from the
/// ancestors' current transforms; dynamic bodies should be roots);
/// (3) steps with the fixed delta; (4) writes dynamic and kinematic bodies back to <see cref="Transform2D"/>, then
/// re-pushes static and kinematic children of the bodies that moved, so they follow in the same step;
/// (5) fills <see cref="CollisionEvents2D"/>.
/// </para>
/// <para>
/// Call these methods from systems (not from another thread). An entity whose body doesn't exist yet (spawned
/// since the last step) gets its body created on first use, so spawning and immediately setting a velocity works.
/// Methods taking an entity throw <see cref="InvalidOperationException"/> if it isn't alive or lacks any of the
/// three components.
/// </para>
/// </remarks>
public sealed partial class PhysicsWorld2D : IDisposable
{
    private const float MinExtent = 0.001f; // meters; Box2D asserts on degenerate shapes

    private static readonly b2CastResultFcn RayFcn = RayCallback;
    private static readonly b2OverlapResultFcn OverlapFcn = OverlapCallback;
    private static readonly b2CustomFilterFcn FilterFcn = FilterCallback;

    // Box2D.NET keeps its worlds in a process-wide table that b2CreateWorld/b2DestroyWorld change without locking, so
    // apps creating or destroying worlds on different threads at once (parallel servers, tests) would share a slot.
    private static readonly Lock WorldTableLock = new();

    private readonly World _world;
    private readonly Query<RigidBody2D, Collider2D, Transform2D> _query;
    private readonly CollisionEvents2D _events;
    private readonly float _ppm;
    private readonly float _mpp;
    private readonly int _subSteps;
    private B2WorldId _worldId;
    private readonly B2BodyId _ground; // a shapeless static body at the origin: the "world" side of joints
    private bool _disposed;
    private ContactFilter2D? _contactFilter;

    private BodyRecord[] _records = new BodyRecord[64];
    private int _recordCount;
    private readonly Dictionary<int, int> _recordByEntityId = new();
    private readonly Dictionary<ulong, Entity> _entityByShape = new();
    private readonly List<ulong> _retiredShapes = new();
    private int _stamp;
    private int _placementSerial;

    // Query scratch state (queries are not reentrant).
    private bool _rayHit;
    private bool _rayTriggers;
    private B2ShapeId _rayShape;
    private B2Vec2 _rayPoint, _rayNormal;
    private float _rayFraction;
    private List<Entity>? _overlapTarget;
    private readonly List<Entity> _overlapScratch = new();

    /// <summary>A body, the components it was built from, and the placement last written to its entity (a different one means the game moved it).</summary>
    private struct BodyRecord
    {
        public Entity Entity;
        public B2BodyId Body;
        public B2ShapeId Shape;
        public RigidBody2D RigidBody;
        public Collider2D Collider;
        public Vector2 SyncedPosition;
        public float SyncedRotation;
        public int Stamp;
        // World matrix of the parent chain at the last push (static/kinematic children only).
        public bool Parented;
        public Matrix4x4 ParentWorld;
        // Counts placements by something other than the simulation (creation and every push): world-anchored joints
        // in AnchorSpace2D.Local re-read the entity's placement when it changes.
        public int Placements;
        // A CharacterController2D's body: rotated to the controller's up (ControllerAngle) rather than the entity's
        // rotation, and never written back (the controller moves it). State is the fallback until the entity has a
        // CharacterControllerState2D component.
        public bool IsController;
        public float ControllerAngle;
        public CharacterControllerState2D State;
    }

    internal PhysicsWorld2D(World world, Time time, Physics2DConfig config, CollisionEvents2D events)
    {
        _world = world;
        _time = time;
        _events = events;
        _ppm = config.PixelsPerMeter;
        _mpp = 1f / _ppm;
        _subSteps = config.SubSteps;
        _query = world.Query<RigidBody2D, Collider2D, Transform2D>();
        _jointQuery = world.Query<Joint2D>();
        _controllerQuery = world.Query<CharacterController2D, Transform2D>().Without<RigidBody2D>();

        var def = b2DefaultWorldDef();
        def.gravity = ToMeters(config.Gravity);
        def.enableSleep = config.EnableSleep;
        def.enableContinuous = config.EnableContinuous;
        def.contactHertz = config.ContactHertz;
        def.contactDampingRatio = config.ContactDampingRatio;
        if (config.ContactPushSpeed is { } push) def.contactSpeed = push * _mpp;
        if (config.RestitutionThreshold is { } rt) def.restitutionThreshold = rt * _mpp;
        if (config.MaxLinearSpeed is { } maxSpeed) def.maximumLinearSpeed = maxSpeed * _mpp;
        // Box2D's defaults are geometric mean and maximum; skip the callback for those.
        var friction = config.FrictionCombine;
        if (friction != CombineMode2D.GeometricMean)
            def.frictionCallback = (a, _, b, _) => Combine(friction, a, b);
        var restitution = config.RestitutionCombine;
        if (restitution != CombineMode2D.Maximum)
            def.restitutionCallback = (a, _, b, _) => Combine(restitution, a, b);
        var ground = b2DefaultBodyDef();
        ground.type = B2BodyType.b2_staticBody;
        lock (WorldTableLock)
        {
            _worldId = b2CreateWorld(def);
            _ground = b2CreateBody(_worldId, ground);
        }
    }

    /// <summary>
    /// An extra test for whether two solid colliders may collide, run after their category and mask allow it; null
    /// (the default) allows every such pair. Use it for rules masks can't express (same team, one-way platforms decided
    /// per pair, ...).
    /// </summary>
    /// <remarks>
    /// It is asked when a pair's bounding boxes start to overlap, and the answer holds until they separate, so return a
    /// stable answer, and don't change the world from it. Triggers aren't filtered. Allocation-free as long as the
    /// delegate is.
    /// </remarks>
    public ContactFilter2D? ContactFilter
    {
        get => _contactFilter;
        set
        {
            _contactFilter = value;
            b2World_SetCustomFilterCallback(WorldId, value == null ? null! : FilterFcn, this);
        }
    }

    /// <summary>World gravity in px/s², +Y down. Setting a new value wakes every dynamic body, so sleeping bodies feel it.</summary>
    public Vector2 Gravity
    {
        get => ToPixels(b2World_GetGravity(WorldId));
        set
        {
            var meters = ToMeters(value);
            var old = b2World_GetGravity(WorldId);
            if (old.X == meters.X && old.Y == meters.Y) return;
            b2World_SetGravity(_worldId, meters);
            for (var i = 0; i < _recordCount; i++)
            {
                if (_records[i].RigidBody.Type == BodyType2D.Dynamic)
                    b2Body_SetAwake(_records[i].Body, true);
            }
        }
    }

    /// <summary>The pixels-per-meter scale from <see cref="Physics2DConfig.PixelsPerMeter"/>.</summary>
    public float PixelsPerMeter => _ppm;

    /// <summary>The number of live bodies.</summary>
    public int BodyCount => _recordCount;

    /// <summary>Whether <paramref name="entity"/> currently has a physics body.</summary>
    public bool HasBody(Entity entity) =>
        _recordByEntityId.TryGetValue(entity.Id, out var i) && IsSame(_records[i].Entity, entity);

    /// <summary>The body's linear velocity in px/s.</summary>
    public Vector2 GetVelocity(Entity entity) => ToPixels(b2Body_GetLinearVelocity(BodyOf(entity)));

    /// <summary>Sets the body's linear velocity in px/s. Ignored for static bodies.</summary>
    public void SetVelocity(Entity entity, Vector2 velocity) =>
        b2Body_SetLinearVelocity(BodyOf(entity), ToMeters(velocity));

    /// <summary>The body's angular velocity in radians/s (positive turns +X towards +Y, clockwise on screen).</summary>
    public float GetAngularVelocity(Entity entity) => b2Body_GetAngularVelocity(BodyOf(entity));

    /// <summary>Sets the body's angular velocity in radians/s. Ignored for static and fixed-rotation bodies.</summary>
    public void SetAngularVelocity(Entity entity, float radiansPerSecond) =>
        b2Body_SetAngularVelocity(BodyOf(entity), radiansPerSecond);

    /// <summary>
    /// Applies an instant impulse (kg·px/s) at a world <paramref name="point"/> in pixels, or at the center of
    /// mass if null. Wakes the body. Only affects dynamic bodies.
    /// </summary>
    public void ApplyImpulse(Entity entity, Vector2 impulse, Vector2? point = null)
    {
        var body = BodyOf(entity);
        if (point is { } p)
            b2Body_ApplyLinearImpulse(body, ToMeters(impulse), ToMeters(p), true);
        else
            b2Body_ApplyLinearImpulseToCenter(body, ToMeters(impulse), true);
    }

    /// <summary>
    /// Applies a force (kg·px/s²) for the next step, at a world <paramref name="point"/> in pixels, or at the center
    /// of mass if null. Call it every fixed step for a continuous force. Wakes the body. Only affects dynamic bodies.
    /// </summary>
    public void ApplyForce(Entity entity, Vector2 force, Vector2? point = null)
    {
        var body = BodyOf(entity);
        if (point is { } p)
            b2Body_ApplyForce(body, ToMeters(force), ToMeters(p), true);
        else
            b2Body_ApplyForceToCenter(body, ToMeters(force), true);
    }

    /// <summary>Casts a ray against all colliders and returns the closest hit.</summary>
    /// <param name="origin">Ray start in world pixels.</param>
    /// <param name="direction">Ray direction; need not be normalized.</param>
    /// <param name="distance">Ray length in pixels.</param>
    /// <param name="mask">Only colliders whose <see cref="Collider2D.Category"/> intersects this mask are hit.</param>
    /// <param name="hit">The closest hit, if any.</param>
    /// <returns>True if something was hit.</returns>
    /// <remarks>Triggers are ignored. A ray starting inside a collider doesn't hit that collider.</remarks>
    public bool Raycast(Vector2 origin, Vector2 direction, float distance, uint mask, out RaycastHit2D hit) =>
        Raycast(origin, direction, distance, mask, includeTriggers: false, out hit);

    /// <summary>Casts a ray against all colliders, optionally including triggers, and returns the closest hit.</summary>
    /// <param name="origin">Ray start in world pixels.</param>
    /// <param name="direction">Ray direction; need not be normalized.</param>
    /// <param name="distance">Ray length in pixels.</param>
    /// <param name="mask">Only colliders whose <see cref="Collider2D.Category"/> intersects this mask are hit.</param>
    /// <param name="includeTriggers">Whether triggers (<see cref="Collider2D.IsTrigger"/>) can be hit. The other overloads pass false.</param>
    /// <param name="hit">The closest hit, if any.</param>
    /// <returns>True if something was hit.</returns>
    /// <remarks>A ray starting inside a collider doesn't hit that collider.</remarks>
    public bool Raycast(Vector2 origin, Vector2 direction, float distance, uint mask, bool includeTriggers, out RaycastHit2D hit)
    {
        hit = default;
        var len = direction.Length();
        if (!(len > 0f) || !(distance > 0f) || !float.IsFinite(len) || !float.IsFinite(distance))
            return false;

        _rayHit = false;
        _rayTriggers = includeTriggers;
        var translation = ToMeters(direction * (distance / len));
        b2World_CastRay(WorldId, ToMeters(origin), translation, QueryFilter(mask), RayFcn, this);
        if (!_rayHit || !_entityByShape.TryGetValue(ShapeKey(_rayShape), out var entity))
            return false;

        hit.Entity = entity;
        hit.Point = ToPixels(_rayPoint);
        hit.Normal = new Vector2(_rayNormal.X, _rayNormal.Y);
        hit.Fraction = _rayFraction;
        return true;
    }

    /// <summary>Casts a ray against colliders in every category. See <see cref="Raycast(Vector2, Vector2, float, uint, out RaycastHit2D)"/>.</summary>
    public bool Raycast(Vector2 origin, Vector2 direction, float distance, out RaycastHit2D hit) =>
        Raycast(origin, direction, distance, uint.MaxValue, out hit);

    /// <summary>
    /// Finds the entities whose colliders (triggers included) overlap a box, writing up to
    /// <c>results.Length</c> of them.
    /// </summary>
    /// <param name="center">Box center in world pixels.</param>
    /// <param name="size">Box full width x height in pixels.</param>
    /// <param name="results">Receives the entities, in no particular order.</param>
    /// <param name="rotation">Box rotation in radians.</param>
    /// <param name="mask">Only colliders whose category intersects this mask are reported.</param>
    /// <returns>The number of entities written.</returns>
    public int OverlapBox(Vector2 center, Vector2 size, Span<Entity> results, float rotation = 0, uint mask = uint.MaxValue)
    {
        _overlapScratch.Clear();
        RunOverlapBox(center, size, rotation, mask, _overlapScratch);
        return CopyScratch(results);
    }

    /// <summary>
    /// Clears <paramref name="results"/> and fills it with the entities whose colliders (triggers included)
    /// overlap a box. See <see cref="OverlapBox(Vector2, Vector2, Span{Entity}, float, uint)"/>.
    /// </summary>
    /// <returns>The number of entities found.</returns>
    public int OverlapBox(Vector2 center, Vector2 size, List<Entity> results, float rotation = 0, uint mask = uint.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        RunOverlapBox(center, size, rotation, mask, results);
        return results.Count;
    }

    /// <summary>
    /// Finds the entities whose colliders (triggers included) overlap a circle, writing up to
    /// <c>results.Length</c> of them.
    /// </summary>
    /// <param name="center">Circle center in world pixels.</param>
    /// <param name="radius">Radius in pixels.</param>
    /// <param name="results">Receives the entities, in no particular order.</param>
    /// <param name="mask">Only colliders whose category intersects this mask are reported.</param>
    /// <returns>The number of entities written.</returns>
    public int OverlapCircle(Vector2 center, float radius, Span<Entity> results, uint mask = uint.MaxValue)
    {
        _overlapScratch.Clear();
        RunOverlapCircle(center, radius, mask, _overlapScratch);
        return CopyScratch(results);
    }

    /// <summary>
    /// Clears <paramref name="results"/> and fills it with the entities whose colliders (triggers included)
    /// overlap a circle. See <see cref="OverlapCircle(Vector2, float, Span{Entity}, uint)"/>.
    /// </summary>
    /// <returns>The number of entities found.</returns>
    public int OverlapCircle(Vector2 center, float radius, List<Entity> results, uint mask = uint.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        RunOverlapCircle(center, radius, mask, results);
        return results.Count;
    }

    /// <summary>Destroys the simulation world. Called by the plugin on app shutdown.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (WorldTableLock) b2DestroyWorld(_worldId);
        _worldId = default;
        _recordCount = 0;
        _recordByEntityId.Clear();
        _entityByShape.Clear();
        _retiredShapes.Clear();
        _jointCount = 0;
        _jointByEntityId.Clear();
        _tileBodies.Clear(); // destroyed with the world
        _tileBodyByEntityId.Clear();
    }

    // ---------------------------------------------------------------- step

    /// <summary>Runs one full sync + step. Called by <see cref="Physics2DSystem"/> in FixedUpdate.</summary>
    internal void Step(float dt)
    {
        if (_disposed) return;
        _events.Clear();
        SyncBodies();

        // 3: step.
        b2World_Step(_worldId, dt, _subSteps);

        // 4: write moving bodies back, then move static and kinematic children whose parents physics just moved, so
        // they follow in this step rather than the next one.
        for (var i = 0; i < _recordCount; i++)
        {
            ref var rec = ref _records[i];
            if (rec.RigidBody.Type == BodyType2D.Static || rec.IsController) continue;
            WriteBack(ref rec);
        }
        FollowParents();

        // 5: events.
        CheckJointBreaks();
        CollectEvents();
        for (var i = 0; i < _retiredShapes.Count; i++)
            _entityByShape.Remove(_retiredShapes[i]);
        _retiredShapes.Clear();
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
                    SyncSettings(ref rec, bodies[i], colliders[i]);
                    ref readonly var t = ref transforms[i];
                    if (t.Position != rec.SyncedPosition || t.Rotation != rec.SyncedRotation || ParentMoved(rec))
                        PushTransform(ref rec, t);
                }
                _records[index].Stamp = _stamp;
            }
        }

        // 1a: character controllers.
        SyncControllers();

        // 1b: destroy bodies whose entity is gone or lost a component.
        for (var i = _recordCount - 1; i >= 0; i--)
        {
            if (_records[i].Stamp != _stamp)
                RemoveRecordAt(i);
        }
        AddMissingControllerStates();

        // 1c: tile map bodies.
        SyncTileBodies();

        // 1d: joints, now that their bodies exist.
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

    private B2BodyId BodyOf(Entity entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!entity.IsAlive)
            throw new InvalidOperationException("The entity is not alive.");
        var index = FindRecord(entity);
        if (index >= 0)
            return _records[index].Body;
        if (!entity.TryGet<RigidBody2D>(out var rb) || !entity.TryGet<Collider2D>(out var col) || !entity.TryGet<Transform2D>(out var t))
            throw new InvalidOperationException(
                $"Entity {entity.Id} has no physics body: it needs RigidBody2D, Collider2D and Transform2D.");
        // Created ahead of the next step; that step's sync will mark it as still present.
        index = CreateRecord(entity, rb, col, t);
        _records[index].Stamp = _stamp;
        return _records[index].Body;
    }

    private int CreateRecord(Entity entity, in RigidBody2D rb, in Collider2D col, in Transform2D t, bool controller = false, float controllerAngle = 0f)
    {
        var parented = TryGetParentWorld(entity, out var parentWorld);
        LocalToWorld(t, parented, parentWorld, out var worldPos, out var worldRot);
        if (controller) worldRot = controllerAngle;

        var def = b2DefaultBodyDef();
        def.type = ToB2(rb.Type);
        def.position = ToMeters(worldPos);
        def.rotation = b2MakeRot(worldRot);
        def.gravityScale = rb.GravityScale;
        def.linearDamping = rb.LinearDamping;
        def.angularDamping = rb.AngularDamping;
        def.isBullet = rb.Bullet;
        def.motionLocks = new B2MotionLocks(false, false, rb.FixedRotation);
        def.userData = B2UserData.Signed(entity.Id);
        var body = b2CreateBody(_worldId, def);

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
            Placements = ++_placementSerial,
            IsController = controller,
            ControllerAngle = controllerAngle,
        };
        rec.Shape = CreateShape(body, col, entity);
        _recordByEntityId[entity.Id] = index;
        return index;
    }

    private void RemoveRecordAt(int index)
    {
        ref var rec = ref _records[index];
        _retiredShapes.Add(ShapeKey(rec.Shape));
        if (b2Body_IsValid(rec.Body))
            b2DestroyBody(rec.Body);
        _recordByEntityId.Remove(rec.Entity.Id);

        var last = --_recordCount;
        if (index != last)
        {
            _records[index] = _records[last];
            _recordByEntityId[_records[index].Entity.Id] = index;
        }
        _records[last] = default;
    }

    private void SyncSettings(ref BodyRecord rec, in RigidBody2D rb, in Collider2D col)
    {
        if (!rec.RigidBody.SameAs(rb))
        {
            var old = rec.RigidBody;
            if (old.Type != rb.Type) b2Body_SetType(rec.Body, ToB2(rb.Type));
            if (!old.GravityScale.Equals(rb.GravityScale)) b2Body_SetGravityScale(rec.Body, rb.GravityScale);
            if (!old.LinearDamping.Equals(rb.LinearDamping)) b2Body_SetLinearDamping(rec.Body, rb.LinearDamping);
            if (!old.AngularDamping.Equals(rb.AngularDamping)) b2Body_SetAngularDamping(rec.Body, rb.AngularDamping);
            if (old.Bullet != rb.Bullet) b2Body_SetBullet(rec.Body, rb.Bullet);
            if (old.FixedRotation != rb.FixedRotation)
                b2Body_SetMotionLocks(rec.Body, new B2MotionLocks(false, false, rb.FixedRotation));
            rec.RigidBody = rb;
        }
        if (!rec.Collider.SameAs(col))
        {
            _retiredShapes.Add(ShapeKey(rec.Shape));
            b2DestroyShape(rec.Shape, true);
            rec.Shape = CreateShape(rec.Body, col, rec.Entity);
            rec.Collider = col;
        }
    }

    private B2ShapeId CreateShape(B2BodyId body, in Collider2D col, Entity entity)
    {
        var def = b2DefaultShapeDef();
        def.density = col.Density;
        def.material.friction = col.Friction;
        def.material.restitution = col.Restitution;
        def.isSensor = col.IsTrigger;
        def.enableSensorEvents = true;
        def.enableContactEvents = true;
        def.enableCustomFiltering = true; // only consulted while a ContactFilter is set
        def.filter.categoryBits = col.Category;
        def.filter.maskBits = col.Mask;
        def.userData = B2UserData.Signed(entity.Id);

        var offset = ToMeters(col.Offset);
        B2ShapeId shape;
        switch (col.Shape)
        {
            case Shape2D.Circle:
                shape = b2CreateCircleShape(body, def, new B2Circle(offset, MathF.Max(col.Radius * _mpp, MinExtent)));
                break;
            case Shape2D.Capsule:
            {
                var w = MathF.Max(col.Size.X * _mpp, 2 * MinExtent);
                var h = MathF.Max(col.Size.Y * _mpp, 2 * MinExtent);
                var r = MathF.Min(w, h) * 0.5f;
                var half = MathF.Max(w, h) * 0.5f - r;
                var axis = h > w ? new B2Vec2(0, half) : new B2Vec2(half, 0);
                shape = b2CreateCapsuleShape(body, def, new B2Capsule(offset - axis, offset + axis, r));
                break;
            }
            default:
            {
                var hw = MathF.Max(col.Size.X * 0.5f * _mpp, MinExtent);
                var hh = MathF.Max(col.Size.Y * 0.5f * _mpp, MinExtent);
                var box = b2MakeOffsetBox(hw, hh, offset, b2Rot_identity);
                shape = b2CreatePolygonShape(body, def, box);
                break;
            }
        }
        _entityByShape[ShapeKey(shape)] = entity;
        return shape;
    }

    /// <summary>
    /// Whether a static or kinematic body's parent chain moved (or it was reparented) since the last push.
    /// Dynamic bodies are simulated in world space and only follow their own <see cref="Transform2D"/>.
    /// </summary>
    private static bool ParentMoved(in BodyRecord rec)
    {
        if (rec.RigidBody.Type == BodyType2D.Dynamic)
            return false;
        var parented = TryGetParentWorld(rec.Entity, out var parentWorld);
        return parented != rec.Parented || (parented && parentWorld != rec.ParentWorld);
    }

    private void PushTransform(ref BodyRecord rec, in Transform2D t)
    {
        var parented = TryGetParentWorld(rec.Entity, out var parentWorld);
        rec.Parented = parented;
        rec.ParentWorld = parentWorld;
        LocalToWorld(t, parented, parentWorld, out var worldPos, out var worldRot);
        if (rec.IsController) worldRot = rec.ControllerAngle;
        b2Body_SetTransform(rec.Body, ToMeters(worldPos), b2MakeRot(worldRot));
        if (rec.RigidBody.Type != BodyType2D.Static)
            b2Body_SetAwake(rec.Body, true);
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
            PushTransform(ref rec, rec.Entity.Get<Transform2D>());
        }
    }

    private void WriteBack(ref BodyRecord rec)
    {
        var xf = b2Body_GetTransform(rec.Body);
        var worldPos = ToPixels(xf.p);
        var worldRot = b2Rot_GetAngle(xf.q);

        // A kinematic child was placed in its parent's pose at its last push: convert back in that same pose (the
        // parent may have moved since; FollowParents then re-places it).
        Vector2 pos;
        float rot;
        bool parented;
        Matrix4x4 parent;
        if (rec.RigidBody.Type != BodyType2D.Dynamic)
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
            pos = Vector2.Transform(worldPos, inv);
            rot = worldRot - Rotation(parent);
        }
        else
        {
            pos = worldPos;
            rot = worldRot;
        }
        // Keep rotation continuous (Box2D reports [-pi, pi]) so interpolation doesn't spin the long way round.
        rot = rec.SyncedRotation + WrapPi(rot - rec.SyncedRotation);

        ref var t = ref rec.Entity.Get<Transform2D>();
        t.Position = pos;
        t.Rotation = rot;
        rec.SyncedPosition = pos;
        rec.SyncedRotation = rot;
    }

    // Copies Box2D's events of this step into the buffers games read. A shape destroyed meanwhile has no entity any more, so
    // its events are dropped.
    private void CollectEvents()
    {
        var contacts = b2World_GetContactEvents(_worldId);
        for (var i = 0; i < contacts.beginCount; i++)
        {
            ref readonly var e = ref contacts.beginEvents[i];
            if (!_entityByShape.TryGetValue(ShapeKey(e.shapeIdA), out var a) ||
                !_entityByShape.TryGetValue(ShapeKey(e.shapeIdB), out var b))
                continue;
            var normal = Vector2.Zero;
            if (b2Contact_IsValid(e.contactId))
            {
                var n = b2Contact_GetData(e.contactId).manifold.normal;
                normal = new Vector2(n.X, n.Y);
            }
            _events.BeginBuffer.Add(new ContactEvent2D(a, b, normal));
        }
        for (var i = 0; i < contacts.endCount; i++)
        {
            ref readonly var e = ref contacts.endEvents[i];
            if (_entityByShape.TryGetValue(ShapeKey(e.shapeIdA), out var a) &&
                _entityByShape.TryGetValue(ShapeKey(e.shapeIdB), out var b))
                _events.EndBuffer.Add(new ContactEvent2D(a, b, Vector2.Zero));
        }

        var sensors = b2World_GetSensorEvents(_worldId);
        for (var i = 0; i < sensors.beginCount; i++)
        {
            ref readonly var e = ref sensors.beginEvents[i];
            if (_entityByShape.TryGetValue(ShapeKey(e.sensorShapeId), out var trigger) &&
                _entityByShape.TryGetValue(ShapeKey(e.visitorShapeId), out var other))
                _events.EnterBuffer.Add(new TriggerEvent2D(trigger, other));
        }
        for (var i = 0; i < sensors.endCount; i++)
        {
            ref readonly var e = ref sensors.endEvents[i];
            if (_entityByShape.TryGetValue(ShapeKey(e.sensorShapeId), out var trigger) &&
                _entityByShape.TryGetValue(ShapeKey(e.visitorShapeId), out var other))
                _events.ExitBuffer.Add(new TriggerEvent2D(trigger, other));
        }
    }

    // ---------------------------------------------------------------- queries

    private void RunOverlapBox(Vector2 center, Vector2 size, float rotation, uint mask, List<Entity> target)
    {
        var hw = MathF.Max(MathF.Abs(size.X) * 0.5f * _mpp, MinExtent);
        var hh = MathF.Max(MathF.Abs(size.Y) * 0.5f * _mpp, MinExtent);
        Span<B2Vec2> corners = stackalloc B2Vec2[4];
        corners[0] = new B2Vec2(-hw, -hh);
        corners[1] = new B2Vec2(hw, -hh);
        corners[2] = new B2Vec2(hw, hh);
        corners[3] = new B2Vec2(-hw, hh);
        var proxy = b2MakeOffsetProxy(corners, 4, 0f, ToMeters(center), b2MakeRot(rotation));
        RunOverlap(ref proxy, mask, target);
    }

    private void RunOverlapCircle(Vector2 center, float radius, uint mask, List<Entity> target)
    {
        var proxy = b2MakeProxy(ToMeters(center), 1, MathF.Max(radius * _mpp, MinExtent));
        RunOverlap(ref proxy, mask, target);
    }

    private void RunOverlap(ref B2ShapeProxy proxy, uint mask, List<Entity> target)
    {
        _overlapTarget = target;
        try
        {
            b2World_OverlapShape(WorldId, ref proxy, QueryFilter(mask), OverlapFcn, this);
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

    private static bool OverlapCallback(B2ShapeId shapeId, object context)
    {
        var self = (PhysicsWorld2D)context;
        if (self._entityByShape.TryGetValue(ShapeKey(shapeId), out var entity))
            self._overlapTarget!.Add(entity);
        return true;
    }

    private static bool FilterCallback(B2ShapeId shapeA, B2ShapeId shapeB, object context)
    {
        var self = (PhysicsWorld2D)context;
        var filter = self._contactFilter;
        // Triggers aren't filtered (documented): Box2D also asks the filter for sensor overlaps.
        if (filter == null || b2Shape_IsSensor(shapeA) || b2Shape_IsSensor(shapeB)
            || !self._entityByShape.TryGetValue(ShapeKey(shapeA), out var a)
            || !self._entityByShape.TryGetValue(ShapeKey(shapeB), out var b))
            return true;
        return filter(a, b);
    }

    private static float RayCallback(B2ShapeId shapeId, B2Vec2 point, B2Vec2 normal, float fraction, object context)
    {
        var self = (PhysicsWorld2D)context;
        if (!self._rayTriggers && b2Shape_IsSensor(shapeId))
            return -1f; // skip triggers
        self._rayHit = true;
        self._rayShape = shapeId;
        self._rayPoint = point;
        self._rayNormal = normal;
        self._rayFraction = fraction;
        return fraction; // clip to the closest hit so far
    }

    // ---------------------------------------------------------------- helpers

    private B2WorldId WorldId => _disposed ? throw new ObjectDisposedException(nameof(PhysicsWorld2D)) : _worldId;

    private static B2QueryFilter QueryFilter(uint mask) => new(ulong.MaxValue, mask);

    private static ulong ShapeKey(B2ShapeId id) =>
        ((ulong)(uint)id.index1 << 32) | ((ulong)id.world0 << 16) | id.generation;

    private static B2BodyType ToB2(BodyType2D type) => type switch
    {
        BodyType2D.Dynamic => B2BodyType.b2_dynamicBody,
        BodyType2D.Kinematic => B2BodyType.b2_kinematicBody,
        _ => B2BodyType.b2_staticBody,
    };

    private B2Vec2 ToMeters(Vector2 px) => new(px.X * _mpp, px.Y * _mpp);

    private Vector2 ToPixels(B2Vec2 m) => new(m.X * _ppm, m.Y * _ppm);

    private static float Combine(CombineMode2D mode, float a, float b) => mode switch
    {
        CombineMode2D.Average => (a + b) * 0.5f,
        CombineMode2D.Minimum => MathF.Min(a, b),
        CombineMode2D.Maximum => MathF.Max(a, b),
        CombineMode2D.Multiply => a * b,
        _ => MathF.Sqrt(MathF.Max(a, 0f) * MathF.Max(b, 0f)),
    };

    private static float WrapPi(float a) => MathF.IEEERemainder(a, MathF.Tau);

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
        if (!ancestor.IsAlive)
        {
            matrix = Matrix4x4.Identity;
            return false;
        }
        matrix = Matrix4x4.Identity;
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

    /// <summary>The Z rotation of a 2D world matrix.</summary>
    private static float Rotation(in Matrix4x4 m) => MathF.Atan2(m.M12, m.M11);

    private static void LocalToWorld(in Transform2D t, bool parented, in Matrix4x4 parent, out Vector2 position, out float rotation)
    {
        if (parented)
        {
            position = Vector2.Transform(t.Position, parent);
            rotation = t.Rotation + Rotation(parent);
        }
        else
        {
            position = t.Position;
            rotation = t.Rotation;
        }
    }
}
