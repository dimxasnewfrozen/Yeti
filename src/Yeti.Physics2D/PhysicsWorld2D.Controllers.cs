using System.Numerics;
using Box2D.NET;
using Yeti.Physics.Controllers;
using Yeti.Transforms;
using static Box2D.NET.B2Bodies;
using static Box2D.NET.B2Distances;
using static Box2D.NET.B2Geometries;
using static Box2D.NET.B2MathFunction;
using static Box2D.NET.B2Shapes;
using static Box2D.NET.B2Types;
using static Box2D.NET.B2Worlds;

namespace Yeti.Physics2D;

public sealed partial class PhysicsWorld2D
{
    private const float MinSkinMeters = 0.01f; // two Box2D linear slops: casts stop a slop short of contact

    private static readonly b2CastResultFcn s_controllerCastFcn = ControllerCastCallback;
    private static readonly b2CastResultFcn s_controllerRayFcn = ControllerRayCallback;
    private static readonly b2OverlapResultFcn s_controllerOverlapFcn = ControllerOverlapCallback;

    private readonly Time _time;
    private readonly Query<CharacterController2D, Transform2D> _controllerQuery;
    private readonly CharacterMotor _motor = new();
    private readonly List<Entity> _missingStates = new();
    private readonly List<B2ShapeId> _controllerShapes = new();
    private readonly ControllerHit2D[] _controllerHits = new ControllerHit2D[CharacterMotor.MaxRecords];
    private int _controllerHitCount;

    // The hits being raised, per nested Move (a ControllerHit handler may move another controller): each move raises
    // from its own slice, so a nested move can't overwrite the hits an outer one is still delivering.
    private ControllerHit2D[] _raising = new ControllerHit2D[CharacterMotor.MaxRecords * 4];
    private int _raisingTop;
    private Resources? _resources;
    private Scripting.ScriptRunner? _scripts;

    // Controller query scratch (queries are not reentrant).
    private B2ShapeId _cSelf;
    private Entity _cEntity;
    private B2Vec2 _cDir;
    private bool _cHit, _cOverlap;
    private float _cFraction;
    private B2Vec2 _cNormal, _cPoint;
    private B2ShapeId _cShape;

    /// <summary>Where <see cref="Move(Entity, Vector2, bool)"/> finds the script runner for <see cref="ControllerHit2D"/>.</summary>
    internal void ConfigureResources(Resources resources) => _resources = resources;

    /// <summary>
    /// The obstacles the last <see cref="Move(Entity, Vector2, bool)"/> touched, one per entity, each with
    /// <see cref="ControllerHit2D.Self"/> the controller. Valid until the next move.
    /// </summary>
    public ReadOnlySpan<ControllerHit2D> ControllerHits => _controllerHits.AsSpan(0, _controllerHitCount);

    /// <summary>
    /// Moves a <see cref="CharacterController2D"/> by <paramref name="delta"/> (pixels, +Y down) at once, sliding along
    /// what it hits, and updates its <see cref="CharacterControllerState2D"/>.
    /// </summary>
    /// <param name="entity">An entity with a <see cref="CharacterController2D"/> and a <see cref="Transform2D"/>.</param>
    /// <param name="delta">The desired motion for this step, usually velocity times the fixed delta. Gravity is the game's to add.</param>
    /// <param name="sideEffects">
    /// True (the default) pushes dynamic bodies and raises <see cref="ControllerHit2D"/> on scripts. Pass false while
    /// re-simulating a predicted step (<c>NetEndpoint.IsReplaying</c>): the controller moves and its state updates
    /// exactly the same, but the world isn't touched twice.
    /// </param>
    /// <returns>Which sides touched something.</returns>
    /// <remarks>
    /// <para>
    /// Call it from a <see cref="Phase.FixedUpdate"/> system once per step, even with a zero delta: that's when the
    /// controller rides its platform and refreshes its ground state. Called after the physics step (at
    /// <see cref="SystemOrder.Default"/>), it sees platforms where this step put them, so riding has no lag.
    /// </para>
    /// <para>
    /// In order: ride the ground body's motion since the last move (when <see cref="CharacterController2D.RidePlatforms"/>);
    /// push out of anything overlapping; move up, then sideways (sliding along walls, walking up walkable slopes,
    /// stepping up ledges), then down (landing on walkable ground, sliding down steeper slopes); snap down to the ground
    /// when it walked off a small drop; and look for ground just below. The motion is a series of shape casts, so it
    /// can't tunnel at any speed. The result only depends on the inputs and the world, so it's deterministic on one
    /// platform.
    /// </para>
    /// <para>The transform's position is the source of truth: write it to teleport. Allocation-free.</para>
    /// <para>
    /// <b>Under a parent</b> (such as prefab content under its linked instance's root, D-044), the controller still
    /// moves in world space: its position is placed through the parent chain's current transforms
    /// (<see cref="WorldTransforms"/>), and the result is written back relative to the parent. Motion of the parent
    /// itself isn't swept: the child simply goes where the parent puts it, like a teleport, and the next move pushes it
    /// out of anything it then overlaps. So parent a controller to placement roots that don't move every step (scene
    /// links, spawn groups); to ride something that moves, stand on it (<see cref="CharacterController2D.RidePlatforms"/>).
    /// A replay (<c>sideEffects: false</c>) needs nothing more than for a root: the local position, the state, and
    /// the parent where it is.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The entity isn't alive, lacks the components, or also has a <see cref="RigidBody2D"/>.</exception>
    public CollisionFlags2D Move(Entity entity, Vector2 delta, bool sideEffects = true)
    {
        _ = WorldId; // throws once disposed
        _controllerHitCount = 0;
        if (!entity.IsAlive)
            throw new InvalidOperationException("The entity is not alive.");
        if (!entity.TryGet<CharacterController2D>(out var ctrl) || !entity.Has<Transform2D>())
            throw new InvalidOperationException($"Entity {entity.Id} can't move as a character: it needs CharacterController2D and Transform2D.");
        if (entity.Has<RigidBody2D>())
            throw new InvalidOperationException($"Entity {entity.Id} has both a CharacterController2D and a RigidBody2D; use one or the other.");
        if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y)) delta = Vector2.Zero;

        ref var t = ref entity.Get<Transform2D>();
        var index = SyncController(entity, ctrl, t);
        var hasState = entity.Has<CharacterControllerState2D>();
        var state = hasState ? entity.Get<CharacterControllerState2D>() : _records[index].State;
        var settings = Settings(ctrl, _ppm);
        var dt = (float)_time.FixedDelta;
        if (!(dt > 0f)) dt = 1f / 60f;

        // A controller under a parent (prefab content under its link root) moves in world space: its local position
        // is placed through the parent chain's current matrix, and the result is written back relative to it.
        var parented = TryGetParentWorld(entity, out var parentWorld);
        var toLocal = Matrix4x4.Identity;
        if (parented && !Matrix4x4.Invert(parentWorld, out toLocal))
            throw new InvalidOperationException($"Entity {entity.Id}'s parent chain has a zero scale; its controller can't move.");
        var start = parented ? Vector2.Transform(t.Position, parentWorld) : t.Position;
        var position = start;
        var platformVelocity = Vector2.Zero;
        var carry = Vector2.Zero;
        var wasGrounded = state.IsGrounded;
        if (ctrl.RidePlatforms && state.IsGrounded && TryGetPose(state.GroundEntity, entity, out var groundPos, out var groundRot))
        {
            var local = Rotate(position - state.PlatformPosition, -state.PlatformRotation);
            var carried = groundPos + Rotate(local, groundRot);
            var max = ctrl.MaxPlatformCarry > 0f ? ctrl.MaxPlatformCarry : CharacterController2D.DefaultMaxPlatformCarry;
            if (!float.IsFinite(carried.X) || !float.IsFinite(carried.Y) || Vector2.Distance(carried, position) > max)
            {
                wasGrounded = false; // the platform teleported (or its pose is broken): let go of it instead of being flung along
            }
            else
            {
                carry = carried - position;
                platformVelocity = carry / dt;
            }
        }

        _cSelf = _records[index].Shape;
        _cEntity = entity;
        var backend = new ControllerBackend(this, ctrl, _records[index].ControllerAngle);
        var p3 = new Vector3(position, 0f);
        var result = _motor.Move(ref backend, ref p3, new Vector3(delta, 0f), settings, wasGrounded, new Vector3(carry, 0f));
        position = new Vector2(p3.X, p3.Y);

        // Write back: the transform, then the body, so the next controller's casts see this one where it ended.
        t.Position = parented ? Vector2.Transform(position, toLocal) : position;
        ref var rec = ref _records[index];
        rec.Parented = parented;
        rec.ParentWorld = parentWorld;
        b2Body_SetTransform(rec.Body, ToMeters(position), b2MakeRot(rec.ControllerAngle));
        rec.SyncedPosition = t.Position;
        rec.SyncedRotation = t.Rotation;

        var flags = CollisionFlags2D.None;
        if (result.Sides) flags |= CollisionFlags2D.Sides;
        if (result.Above) flags |= CollisionFlags2D.Above;
        if (result.Below) flags |= CollisionFlags2D.Below;
        var next = new CharacterControllerState2D
        {
            IsGrounded = result.Grounded,
            GroundNormal = new Vector2(result.GroundNormal.X, result.GroundNormal.Y),
            GroundPoint = new Vector2(result.GroundPoint.X, result.GroundPoint.Y),
            GroundEntity = result.GroundEntity,
            Velocity = (position - start) / dt,
            PlatformVelocity = platformVelocity,
            CollisionFlags = flags,
            JustLanded = result.Grounded && !state.IsGrounded,
            JustLeftGround = !result.Grounded && state.IsGrounded,
        };
        if (result.Grounded && TryGetPose(result.GroundEntity, entity, out var standPos, out var standRot))
        {
            next.PlatformPosition = standPos;
            next.PlatformRotation = standRot;
        }
        rec.State = next;
        if (hasState) entity.Get<CharacterControllerState2D>() = next;

        for (var i = 0; i < _motor.RecordCount; i++)
        {
            ref readonly var r = ref _motor.Records[i];
            _controllerHits[_controllerHitCount++] = new ControllerHit2D(entity, r.Entity, true, new Vector2(r.Point.X, r.Point.Y),
                new Vector2(r.Normal.X, r.Normal.Y), new Vector2(r.Direction.X, r.Direction.Y), r.Length);
        }
        if (sideEffects && _controllerHitCount > 0)
            ApplySideEffects(entity, ctrl, dt);
        return flags;
    }

    /// <summary>Pushes the dynamic bodies the move ran into and raises the hits on scripts.</summary>
    private void ApplySideEffects(Entity entity, in CharacterController2D ctrl, float dt)
    {
        if (ctrl.PushDynamicBodies && ctrl.PushStrength > 0f && float.IsFinite(ctrl.PushStrength))
        {
            for (var i = 0; i < _motor.RecordCount; i++)
            {
                ref readonly var r = ref _motor.Records[i];
                if (r.Below || !(r.Blocked > 0f) || !r.Entity.IsAlive) continue;
                var index = FindRecord(r.Entity);
                if (index < 0 || _records[index].RigidBody.Type != BodyType2D.Dynamic) continue;
                var impulse = new Vector2(-r.Normal.X, -r.Normal.Y) * (ctrl.PushStrength * r.Blocked / dt);
                b2Body_ApplyLinearImpulse(_records[index].Body, ToMeters(impulse), ToMeters(new Vector2(r.Point.X, r.Point.Y)), true);
            }
        }

        if (_scripts == null) _resources?.TryGet(out _scripts);
        if (_scripts is not { Running: true } || _scripts.EntityCount == 0) return;
        // Handlers run synchronously and may Move other controllers, which reuses _controllerHits: raise from a copy.
        var from = _raisingTop;
        var count = _controllerHitCount;
        if (from + count > _raising.Length) Array.Resize(ref _raising, Math.Max(_raising.Length * 2, from + count)); // deep nesting only
        _controllerHits.AsSpan(0, count).CopyTo(_raising.AsSpan(from));
        _raisingTop = from + count;
        try
        {
            for (var i = from; i < from + count; i++)
            {
                var hit = _raising[i]; // re-read: a nested move may have grown the buffer
                if (entity.IsAlive) _scripts.Raise(entity, hit);
                if (hit.Other.IsAlive) _scripts.Raise(hit.Other, hit.Swapped());
            }
        }
        finally
        {
            _raisingTop = from;
        }
    }

    private static Vector2 Rotate(Vector2 v, float radians)
    {
        var (sin, cos) = MathF.SinCos(radians);
        return new Vector2(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }

    private static Vector2 UpOf(in CharacterController2D c)
    {
        var len = c.Up.Length();
        return len > 1e-6f && float.IsFinite(len) ? c.Up / len : new Vector2(0, -1);
    }

    /// <summary>The body rotation that turns the shape's -Y (its top in a y-down world) to the controller's up.</summary>
    private static float UpAngle(in CharacterController2D c)
    {
        var up = UpOf(c);
        return MathF.Atan2(up.X, -up.Y);
    }

    private static Vector2 SizeOf(in CharacterController2D c)
    {
        var size = Vector2.Abs(c.Size);
        if (!float.IsFinite(size.X) || !float.IsFinite(size.Y)) size = new Vector2(32, 64);
        return size;
    }

    private static MotorSettings Settings(in CharacterController2D c, float ppm)
    {
        var up = UpOf(c);
        var slope = float.IsFinite(c.SlopeLimit) ? Math.Clamp(c.SlopeLimit, 0f, 90f) : 45f;
        var minSkin = MinSkinMeters * ppm;
        return new MotorSettings
        {
            Up = new Vector3(up, 0f),
            CosSlopeLimit = MathF.Cos(slope * (MathF.PI / 180f)),
            StepHeight = float.IsFinite(c.StepHeight) ? MathF.Max(c.StepHeight, 0f) : 0f,
            Skin = float.IsFinite(c.SkinWidth) ? MathF.Max(c.SkinWidth, minSkin) : minSkin,
            SnapDistance = float.IsFinite(c.SnapToGround) ? MathF.Max(c.SnapToGround, 0f) : 0f,
            MaxIterations = Math.Clamp(c.MaxIterations, 1, 32),
            Bottom = Vector2.Dot(c.Offset, up) - 0.5f * SizeOf(c).Y,
            MinMove = 1e-4f,
            CanStep = true,
        };
    }

    /// <summary>The kinematic body and collider standing in for a controller (the offset is in the rotated body frame).</summary>
    private static void ControllerBody(in CharacterController2D c, out RigidBody2D rb, out Collider2D col)
    {
        rb = new RigidBody2D(BodyType2D.Kinematic) { GravityScale = 0f, FixedRotation = true };
        var size = SizeOf(c);
        var offset = Rotate(c.Offset, -UpAngle(c));
        col = c.Shape == ControllerShape2D.Box ? Collider2D.Box(size, offset) : Collider2D.Capsule(size, offset);
        col.Friction = 0f;
        col.Category = c.Category;
        col.Mask = c.Mask;
    }

    /// <summary>Creates or updates a controller's body; pushes an edited transform. Returns the record index.</summary>
    private int SyncController(Entity entity, in CharacterController2D ctrl, in Transform2D t)
    {
        ControllerBody(ctrl, out var rb, out var col);
        var angle = UpAngle(ctrl);
        var index = FindRecord(entity);
        if (index >= 0 && !_records[index].IsController)
        {
            RemoveRecordAt(index); // it was a rigid body until now
            index = -1;
        }
        if (index < 0)
        {
            index = CreateRecord(entity, rb, col, t, controller: true, controllerAngle: angle);
        }
        else
        {
            ref var rec = ref _records[index];
            SyncSettings(ref rec, rb, col);
            var turned = rec.ControllerAngle != angle;
            rec.ControllerAngle = angle;
            if (turned || t.Position != rec.SyncedPosition || ParentMoved(rec))
                PushTransform(ref rec, t);
        }
        _records[index].Stamp = _stamp;
        return index;
    }

    private void SyncControllers()
    {
        foreach (var chunk in _controllerQuery.Chunks)
        {
            var controllers = chunk.Span1;
            var transforms = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = entities[i];
                SyncController(entity, controllers[i], transforms[i]);
                if (!entity.Has<CharacterControllerState2D>())
                    _missingStates.Add(entity);
            }
        }
    }

    /// <summary>Adds the state component to new controllers, after iterating (a structural change), seeded from the record.</summary>
    private void AddMissingControllerStates()
    {
        for (var i = 0; i < _missingStates.Count; i++)
        {
            var entity = _missingStates[i];
            if (!entity.IsAlive) continue;
            var index = FindRecord(entity);
            entity.Add(index >= 0 ? _records[index].State : default);
        }
        _missingStates.Clear();
    }

    /// <summary>The current pose of an entity's body, for riding it. False without a body, or for itself.</summary>
    private bool TryGetPose(Entity entity, Entity self, out Vector2 position, out float rotation)
    {
        position = default;
        rotation = 0f;
        if (!entity.IsAlive || entity == self) return false;
        if (!_recordByEntityId.TryGetValue(entity.Id, out var index) || !IsSame(_records[index].Entity, entity))
            return false;
        var xf = b2Body_GetTransform(_records[index].Body);
        position = ToPixels(xf.p);
        rotation = b2Rot_GetAngle(xf.q);
        return true;
    }

    // ---------------------------------------------------------------- queries for the motor

    private bool ControllerMayHit(B2ShapeId shape)
    {
        if (ShapeKey(shape) == ShapeKey(_cSelf) || b2Shape_IsSensor(shape)) return false;
        if (_contactFilter is { } filter && _entityByShape.TryGetValue(ShapeKey(shape), out var other) && !filter(_cEntity, other))
            return false;
        return true;
    }

    /// <summary>The controller's shape as a cast proxy at a position (pixels).</summary>
    private B2ShapeProxy ControllerProxy(in ControllerBackend b, Vector2 position)
    {
        var size = b.Size * (0.5f * _mpp);
        Span<B2Vec2> points = stackalloc B2Vec2[4];
        var rot = b2MakeRot(b.Angle);
        var center = ToMeters(position + b.Offset);
        if (b.Shape == ControllerShape2D.Box)
        {
            var hw = MathF.Max(size.X, MinExtent);
            var hh = MathF.Max(size.Y, MinExtent);
            points[0] = new B2Vec2(-hw, -hh);
            points[1] = new B2Vec2(hw, -hh);
            points[2] = new B2Vec2(hw, hh);
            points[3] = new B2Vec2(-hw, hh);
            return b2MakeOffsetProxy(points, 4, 0f, center, rot);
        }
        CapsuleGeometry(size, out var p1, out var p2, out var radius);
        points[0] = p1;
        points[1] = p2;
        return b2MakeOffsetProxy(points, 2, radius, center, rot);
    }

    /// <summary>A capsule fitting half extents (meters), like <see cref="Shape2D.Capsule"/>: along its longer side.</summary>
    private static void CapsuleGeometry(Vector2 half, out B2Vec2 p1, out B2Vec2 p2, out float radius)
    {
        var w = MathF.Max(half.X, MinExtent);
        var h = MathF.Max(half.Y, MinExtent);
        radius = MathF.Min(w, h);
        var segment = MathF.Max(w, h) - radius;
        p1 = h > w ? new B2Vec2(0, -segment) : new B2Vec2(-segment, 0);
        p2 = h > w ? new B2Vec2(0, segment) : new B2Vec2(segment, 0);
    }

    private bool ControllerSweep(ref ControllerBackend b, Vector3 position, Vector3 direction, float distance, out MotorHit hit)
    {
        hit = default;
        var proxy = ControllerProxy(b, new Vector2(position.X, position.Y));
        _cHit = false;
        _cOverlap = false;
        _cFraction = 1f;
        _cDir = new B2Vec2(direction.X, direction.Y);
        var translation = ToMeters(new Vector2(direction.X, direction.Y) * distance);
        var filter = new B2QueryFilter(b.Category, b.Mask);
        b2World_CastShape(WorldId, ref proxy, translation, in filter, s_controllerCastFcn, this);
        if (_cOverlap) b.OverlapSeen = true;
        if (!_cHit) return false;
        _entityByShape.TryGetValue(ShapeKey(_cShape), out var entity);
        hit.Distance = _cFraction * distance;
        hit.Normal = new Vector3(_cNormal.X, _cNormal.Y, 0f);
        var point = ToPixels(_cPoint);
        hit.Point = new Vector3(point, 0f);
        hit.Entity = entity;
        return true;
    }

    private static float ControllerCastCallback(B2ShapeId shapeId, B2Vec2 point, B2Vec2 normal, float fraction, object context)
    {
        var self = (PhysicsWorld2D)context;
        if (!self.ControllerMayHit(shapeId)) return -1f;
        if (normal.X == 0f && normal.Y == 0f)
        {
            self._cOverlap = true; // already overlapping: skipped here, pushed out by the motor
            return -1f;
        }
        var d = normal.X * self._cDir.X + normal.Y * self._cDir.Y;
        if (d > 0f)
        {
            normal = new B2Vec2(-normal.X, -normal.Y);
            d = -d;
        }
        if (d > -1e-5f) return -1f; // grazing: not moving into it
        if (self._cHit && fraction >= self._cFraction) return self._cFraction;
        self._cHit = true;
        self._cFraction = fraction;
        self._cNormal = normal;
        self._cPoint = point;
        self._cShape = shapeId;
        return fraction;
    }

    private bool ControllerRaycast(ref ControllerBackend b, Vector3 origin, Vector3 direction, float distance, out Vector3 normal)
    {
        normal = default;
        _cHit = false;
        _cFraction = 1f;
        var filter = new B2QueryFilter(b.Category, b.Mask);
        b2World_CastRay(WorldId, ToMeters(new Vector2(origin.X, origin.Y)), ToMeters(new Vector2(direction.X, direction.Y) * distance),
            filter, s_controllerRayFcn, this);
        if (!_cHit) return false;
        var n = new Vector3(_cNormal.X, _cNormal.Y, 0f);
        normal = Vector3.Dot(n, direction) > 0f ? -n : n;
        return true;
    }

    private static float ControllerRayCallback(B2ShapeId shapeId, B2Vec2 point, B2Vec2 normal, float fraction, object context)
    {
        var self = (PhysicsWorld2D)context;
        if (!self.ControllerMayHit(shapeId)) return -1f;
        if (self._cHit && fraction >= self._cFraction) return self._cFraction;
        self._cHit = true;
        self._cFraction = fraction;
        self._cNormal = normal;
        return fraction;
    }

    private static bool ControllerOverlapCallback(B2ShapeId shapeId, object context)
    {
        var self = (PhysicsWorld2D)context;
        if (self.ControllerMayHit(shapeId)) self._controllerShapes.Add(shapeId);
        return true;
    }

    private int ControllerPenetrations(ref ControllerBackend b, Vector3 position, Span<MotorContact> contacts)
    {
        var center = ToMeters(new Vector2(position.X, position.Y) + b.Offset);
        var half = b.Size * (0.5f * _mpp);
        var xfA = new B2Transform(center, b2MakeRot(b.Angle));
        B2Polygon polygon;
        if (b.Shape == ControllerShape2D.Box)
        {
            polygon = b2MakeBox(MathF.Max(half.X, MinExtent), MathF.Max(half.Y, MinExtent));
        }
        else
        {
            CapsuleGeometry(half, out var p1, out var p2, out var radius);
            polygon = B2Manifolds.b2MakeCapsule(p1, p2, radius);
        }
        var extent = MathF.Sqrt(half.X * half.X + half.Y * half.Y) + 0.01f;
        var box = new B2AABB(new B2Vec2(center.X - extent, center.Y - extent), new B2Vec2(center.X + extent, center.Y + extent));
        var filter = new B2QueryFilter(b.Category, b.Mask);
        _controllerShapes.Clear();
        b2World_OverlapAABB(WorldId, in box, in filter, s_controllerOverlapFcn, this);

        var count = 0;
        for (var s = 0; s < _controllerShapes.Count && count < contacts.Length; s++)
        {
            var shape = _controllerShapes[s];
            var xfB = b2Body_GetTransform(b2Shape_GetBody(shape));
            B2Manifold m;
            switch (b2Shape_GetType(shape))
            {
                case B2ShapeType.b2_polygonShape:
                {
                    var other = b2Shape_GetPolygon(shape);
                    m = B2Manifolds.b2CollidePolygons(ref polygon, in xfA, ref other, in xfB);
                    break;
                }
                case B2ShapeType.b2_circleShape:
                {
                    var other = b2Shape_GetCircle(shape);
                    m = B2Manifolds.b2CollidePolygonAndCircle(ref polygon, in xfA, in other, in xfB);
                    break;
                }
                case B2ShapeType.b2_capsuleShape:
                {
                    var other = b2Shape_GetCapsule(shape);
                    m = B2Manifolds.b2CollidePolygonAndCapsule(ref polygon, in xfA, in other, in xfB);
                    break;
                }
                default:
                    continue; // Yeti creates no segments or chains
            }
            var depth = 0f;
            for (var i = 0; i < m.pointCount; i++)
                depth = MathF.Max(depth, -m.points[i].separation);
            if (!(depth > 1e-6f)) continue;
            // The manifold normal points from the controller (A) to the obstacle: push the other way.
            contacts[count++] = new MotorContact { Normal = new Vector3(-m.normal.X, -m.normal.Y, 0f), Depth = depth * _ppm };
        }
        _controllerShapes.Clear();
        return count;
    }

    /// <summary>The motor's view of one controller in this world.</summary>
    private struct ControllerBackend(PhysicsWorld2D world, in CharacterController2D ctrl, float angle) : IMotorBackend
    {
        public readonly ControllerShape2D Shape = ctrl.Shape;
        public readonly Vector2 Size = SizeOf(ctrl);
        public readonly Vector2 Offset = ctrl.Offset;
        public readonly float Angle = angle;
        public readonly uint Category = ctrl.Category;
        public readonly uint Mask = ctrl.Mask;

        public bool OverlapSeen { get; set; }

        public bool Sweep(Vector3 position, Vector3 direction, float distance, out MotorHit hit) =>
            world.ControllerSweep(ref this, position, direction, distance, out hit);

        public bool Raycast(Vector3 origin, Vector3 direction, float distance, out Vector3 normal) =>
            world.ControllerRaycast(ref this, origin, direction, distance, out normal);

        public int Penetrations(Vector3 position, Span<MotorContact> contacts) =>
            world.ControllerPenetrations(ref this, position, contacts);
    }
}
