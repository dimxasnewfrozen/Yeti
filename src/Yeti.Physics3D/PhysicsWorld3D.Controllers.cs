using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Trees;
using Yeti.Physics.Controllers;
using Yeti.Transforms;

namespace Yeti.Physics3D;

public sealed partial class PhysicsWorld3D
{
    private const float MinSkinWidth = 0.002f; // meters; above Bepu's sweep convergence tolerance

    // Bepu's convex-versus-mesh sweeps miss triangles on very short sweeps (around 0.1 m here), so every controller
    // cast covers at least this far and ignores hits beyond the distance asked for.
    private const float MinSweepLength = 1f;

    private readonly Query<CharacterController3D, Transform3D> _controllerQuery;
    private readonly CharacterMotor _motor = new();
    private readonly ControllerContacts _controllerContacts = new();
    private readonly List<Entity> _missingStates = new();
    private readonly ControllerHit3D[] _controllerHits = new ControllerHit3D[CharacterMotor.MaxRecords];
    private int _controllerHitCount;

    // The hits being raised, per nested Move (a ControllerHit handler may move another controller): each move raises
    // from its own slice, so a nested move can't overwrite the hits an outer one is still delivering.
    private ControllerHit3D[] _raising = new ControllerHit3D[CharacterMotor.MaxRecords * 4];
    private int _raisingTop;
    private Resources? _resources;
    private Scripting.ScriptRunner? _scripts;

    /// <summary>Where <see cref="Move(Entity, Vector3, bool)"/> finds the script runner for <see cref="ControllerHit3D"/>.</summary>
    internal void ConfigureResources(Resources resources) => _resources = resources;

    /// <summary>
    /// The obstacles the last <see cref="Move(Entity, Vector3, bool)"/> touched, one per entity, each with
    /// <see cref="ControllerHit3D.Self"/> the controller. Valid until the next move.
    /// </summary>
    public ReadOnlySpan<ControllerHit3D> ControllerHits => _controllerHits.AsSpan(0, _controllerHitCount);

    /// <summary>
    /// Moves a <see cref="CharacterController3D"/> by <paramref name="delta"/> (meters, world space) at once, sliding
    /// along what it hits, and updates its <see cref="CharacterControllerState3D"/>.
    /// </summary>
    /// <param name="entity">An entity with a <see cref="CharacterController3D"/> and a <see cref="Transform3D"/>.</param>
    /// <param name="delta">The desired motion for this step, usually velocity times the fixed delta. Gravity is the game's to add.</param>
    /// <param name="sideEffects">
    /// True (the default) pushes dynamic bodies and raises <see cref="ControllerHit3D"/> on scripts. Pass false while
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
    /// In order: ride the ground body's motion since the last move (when <see cref="CharacterController3D.RidePlatforms"/>);
    /// push out of anything overlapping; move up, then sideways (sliding along walls, walking up walkable slopes,
    /// stepping up ledges), then down (landing on walkable ground, sliding down steeper slopes); snap down to the ground
    /// when it walked off a small drop; and look for ground just below. The motion is a series of shape casts, so it
    /// can't tunnel at any speed. The result only depends on the inputs and the world, so it's deterministic on one
    /// platform.
    /// </para>
    /// <para>The transform's position is the source of truth: write it to teleport. Allocation-free.</para>
    /// <para>
    /// <b>Under a parent</b> (such as prefab content under its linked instance's root), the controller still
    /// moves in world space: its position is placed through the parent chain's current transforms
    /// (<see cref="WorldTransforms"/>), and the result is written back relative to the parent. Motion of the parent
    /// itself isn't swept: the child simply goes where the parent puts it, like a teleport, and the next move pushes it
    /// out of anything it then overlaps. So parent a controller to placement roots that don't move every step (scene
    /// links, spawn groups); to ride something that moves, stand on it (<see cref="CharacterController3D.RidePlatforms"/>).
    /// A replay (<c>sideEffects: false</c>) needs nothing more than for a root: the local position, the state, and
    /// the parent where it is.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The entity isn't alive, lacks the components, or also has a <see cref="RigidBody3D"/>.</exception>
    public CollisionFlags3D Move(Entity entity, Vector3 delta, bool sideEffects = true)
    {
        ThrowIfDisposed();
        _controllerHitCount = 0;
        if (!entity.IsAlive)
            throw new InvalidOperationException("The entity is not alive.");
        if (!entity.TryGet<CharacterController3D>(out var ctrl) || !entity.Has<Transform3D>())
            throw new InvalidOperationException($"Entity {entity.Id} can't move as a character: it needs CharacterController3D and Transform3D.");
        if (entity.Has<RigidBody3D>())
            throw new InvalidOperationException($"Entity {entity.Id} has both a CharacterController3D and a RigidBody3D; use one or the other.");
        if (!IsFinite(delta)) delta = Vector3.Zero;

        ref var t = ref entity.Get<Transform3D>();
        var index = SyncController(entity, ctrl, t);
        ref var rec = ref _records[index];
        var hasState = entity.Has<CharacterControllerState3D>();
        var state = hasState ? entity.Get<CharacterControllerState3D>() : rec.State;
        var settings = Settings(ctrl);
        settings.Bottom = Vector3.Dot(ctrl.Offset, settings.Up) - 0.5f * (ctrl.Shape == ControllerShape3D.Box
            ? MathF.Abs(rec.Collider.Size.Y)
            : rec.Collider.Height);
        var dt = (float)_time.FixedDelta;
        if (!(dt > 0f)) dt = 1f / 60f;

        // A controller under a parent (prefab content under its link root) moves in world space: its local position
        // is placed through the parent chain's current matrix, and the result is written back relative to it.
        var parented = TryGetParentWorld(entity, out var parentWorld);
        var toLocal = Matrix4x4.Identity;
        if (parented && !Matrix4x4.Invert(parentWorld, out toLocal))
            throw new InvalidOperationException($"Entity {entity.Id}'s parent chain has a zero scale; its controller can't move.");
        var parentRotation = parented ? Rotation(parentWorld) : Quaternion.Identity;
        var start = parented ? Vector3.Transform(t.Position, parentWorld) : t.Position;
        var position = start;
        var platformVelocity = Vector3.Zero;
        var carry = Vector3.Zero;
        var wasGrounded = state.IsGrounded;
        if (ctrl.RidePlatforms && state.IsGrounded && TryGetPose(state.GroundEntity, entity, out var ground))
        {
            var oldRotation = Normalized(state.PlatformRotation);
            var local = Vector3.Transform(position - state.PlatformPosition, Quaternion.Conjugate(oldRotation));
            var carried = ground.Position + Vector3.Transform(local, ground.Orientation);
            if (!IsFinite(carried) || Vector3.Distance(carried, position) > MaxCarry(ctrl.MaxPlatformCarry))
            {
                // The platform teleported (or its pose is broken): let go of it instead of being flung along.
                wasGrounded = false;
            }
            else
            {
                carry = carried - position;
                platformVelocity = carry / dt;
            }
            if (wasGrounded && ctrl.RotateWithPlatform)
            {
                var turn = Twist(Quaternion.Concatenate(Quaternion.Conjugate(oldRotation), ground.Orientation), settings.Up);
                if (turn != Quaternion.Identity)
                {
                    // Turn in world space; a child keeps its rotation relative to its parent.
                    var world = Quaternion.Concatenate(Quaternion.Concatenate(Normalized(t.Rotation), parentRotation), turn);
                    t.Rotation = Quaternion.Normalize(parented ? Quaternion.Concatenate(world, Quaternion.Conjugate(parentRotation)) : world);
                }
            }
        }

        var backend = new ControllerBackend(this, rec, ctrl);
        var result = _motor.Move(ref backend, ref position, delta, settings, wasGrounded, carry);

        // Write back: the transform, then the body, so the next controller's casts see this one where it ended.
        t.Position = parented ? Vector3.Transform(position, toLocal) : position;
        ref var moved = ref _records[index];
        moved.Parented = parented;
        moved.ParentWorld = parentWorld;
        var body = _sim.Bodies[moved.Body];
        body.Pose = new RigidPose(position + ctrl.Offset, body.Pose.Orientation);
        body.Velocity = default;
        body.UpdateBounds();
        body.Awake = true;
        moved.SyncedPosition = t.Position;
        moved.SyncedRotation = t.Rotation;

        var flags = CollisionFlags3D.None;
        if (result.Sides) flags |= CollisionFlags3D.Sides;
        if (result.Above) flags |= CollisionFlags3D.Above;
        if (result.Below) flags |= CollisionFlags3D.Below;
        var next = new CharacterControllerState3D
        {
            IsGrounded = result.Grounded,
            GroundNormal = result.GroundNormal,
            GroundPoint = result.GroundPoint,
            GroundEntity = result.GroundEntity,
            Velocity = (position - start) / dt,
            PlatformVelocity = platformVelocity,
            CollisionFlags = flags,
            JustLanded = result.Grounded && !state.IsGrounded,
            JustLeftGround = !result.Grounded && state.IsGrounded,
            PlatformRotation = Quaternion.Identity,
        };
        if (result.Grounded && TryGetPose(result.GroundEntity, entity, out var standing))
        {
            next.PlatformPosition = standing.Position;
            next.PlatformRotation = standing.Orientation;
        }
        moved.State = next;
        if (hasState) entity.Get<CharacterControllerState3D>() = next;

        for (var i = 0; i < _motor.RecordCount; i++)
        {
            ref readonly var r = ref _motor.Records[i];
            _controllerHits[_controllerHitCount++] = new ControllerHit3D(entity, r.Entity, true, r.Point, r.Normal, r.Direction, r.Length);
        }
        if (sideEffects && _controllerHitCount > 0)
            ApplySideEffects(entity, ctrl, dt);
        return flags;
    }

    /// <summary>Pushes the dynamic bodies the move ran into and raises the hits on scripts.</summary>
    private void ApplySideEffects(Entity entity, in CharacterController3D ctrl, float dt)
    {
        if (ctrl.PushDynamicBodies && ctrl.PushStrength > 0f && float.IsFinite(ctrl.PushStrength))
        {
            for (var i = 0; i < _motor.RecordCount; i++)
            {
                ref readonly var r = ref _motor.Records[i];
                if (r.Below || !(r.Blocked > 0f) || !r.Entity.IsAlive) continue;
                var index = FindRecord(r.Entity);
                if (index < 0 || !IsDynamic(_records[index])) continue;
                var body = _sim.Bodies[_records[index].Body];
                body.Awake = true;
                body.ApplyImpulse(-r.Normal * (ctrl.PushStrength * r.Blocked / dt), r.Point - body.Pose.Position);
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

    /// <summary>A controller's <see cref="CharacterController3D.MaxPlatformCarry"/>, or the default when it isn't positive.</summary>
    private static float MaxCarry(float max) => max > 0f ? max : CharacterController3D.DefaultMaxPlatformCarry;

    /// <summary>The rotation about <paramref name="axis"/> contained in <paramref name="q"/> (swing-twist decomposition).</summary>
    private static Quaternion Twist(Quaternion q, Vector3 axis)
    {
        var along = axis * Vector3.Dot(new Vector3(q.X, q.Y, q.Z), axis);
        var twist = new Quaternion(along, q.W);
        var lengthSq = twist.LengthSquared();
        if (!(lengthSq > 1e-12f)) return Quaternion.Identity;
        twist = Quaternion.Normalize(twist);
        return MathF.Abs(twist.W) >= 1f - 1e-7f ? Quaternion.Identity : twist;
    }

    private static MotorSettings Settings(in CharacterController3D c)
    {
        var up = c.Up;
        var len = up.Length();
        up = len > 1e-6f && float.IsFinite(len) ? up / len : Vector3.UnitY;
        var slope = float.IsFinite(c.SlopeLimit) ? Math.Clamp(c.SlopeLimit, 0f, 90f) : 45f;
        return new MotorSettings
        {
            Up = up,
            CosSlopeLimit = MathF.Cos(slope * (MathF.PI / 180f)),
            StepHeight = float.IsFinite(c.StepHeight) ? MathF.Max(c.StepHeight, 0f) : 0f,
            Skin = float.IsFinite(c.SkinWidth) ? MathF.Max(c.SkinWidth, MinSkinWidth) : MinSkinWidth,
            SnapDistance = float.IsFinite(c.SnapToGround) ? MathF.Max(c.SnapToGround, 0f) : 0f,
            MaxIterations = Math.Clamp(c.MaxIterations, 1, 32),
            MinMove = 1e-6f,
            CanStep = true,
        };
    }

    /// <summary>The rotation taking +Y to <paramref name="up"/> (the controller shape's fixed orientation).</summary>
    private static Quaternion UpRotation(Vector3 up)
    {
        var len = up.Length();
        if (!(len > 1e-6f) || !float.IsFinite(len)) return Quaternion.Identity;
        up /= len;
        var dot = Vector3.Dot(Vector3.UnitY, up);
        if (dot >= 1f - 1e-6f) return Quaternion.Identity;
        if (dot <= -1f + 1e-6f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        var axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, up));
        return Quaternion.CreateFromAxisAngle(axis, MathF.Acos(dot));
    }

    /// <summary>The kinematic body and collider standing in for a controller.</summary>
    private static void ControllerBody(in CharacterController3D c, out RigidBody3D rb, out Collider3D col)
    {
        rb = new RigidBody3D(BodyType3D.Kinematic) { GravityScale = 0f };
        if (c.Shape == ControllerShape3D.Box)
        {
            col = Collider3D.Box(c.Size, c.Offset);
        }
        else
        {
            var radius = float.IsFinite(c.Radius) ? MathF.Max(c.Radius, MinExtent) : 0.5f;
            var height = float.IsFinite(c.Height) ? MathF.Max(c.Height, 2f * radius) : 2f * radius;
            col = Collider3D.Capsule(radius, height, c.Offset);
        }
        col.Rotation = UpRotation(c.Up);
        col.Friction = 0f;
        col.Category = c.Category;
        col.Mask = c.Mask;
    }

    /// <summary>Creates or updates a controller's body; pushes an edited transform. Returns the record index.</summary>
    private int SyncController(Entity entity, in CharacterController3D ctrl, in Transform3D t)
    {
        ControllerBody(ctrl, out var rb, out var col);
        var index = FindRecord(entity);
        if (index >= 0 && !_records[index].IsController)
        {
            RemoveRecordAt(index); // it was a rigid body until now
            index = -1;
        }
        if (index < 0)
        {
            index = CreateRecord(entity, rb, col, t, controller: true);
        }
        else
        {
            ref var rec = ref _records[index];
            if (!SyncSettings(ref rec, rb, col, t, false) && (t.Position != rec.SyncedPosition || ParentMoved(rec)))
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
                if (!entity.Has<CharacterControllerState3D>())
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

    /// <summary>The current pose of an entity's body (collider center), for riding it. False without a body, or for itself.</summary>
    private bool TryGetPose(Entity entity, Entity self, out RigidPose pose)
    {
        pose = default;
        if (!entity.IsAlive || entity == self) return false;
        if (!_recordByEntityId.TryGetValue(entity.Id, out var index) || !IsSame(_records[index].Entity, entity))
            return false;
        ref readonly var rec = ref _records[index];
        pose = rec.IsStatic ? _sim.Statics[rec.Static].Pose : _sim.Bodies[rec.Body].Pose;
        return true;
    }

    // ---------------------------------------------------------------- queries for the motor

    internal bool AllowControllerTest(CollidableReference collidable, CollidableReference self, uint category, uint mask)
    {
        if (collidable.Packed == self.Packed) return false;
        ref var info = ref _state.Info[collidable];
        if (info.IsTrigger || (info.Category & mask) == 0 || (category & info.Mask) == 0) return false;
        if (_state.Filter is { } filter && TryGetSerialEntity(_state.Info[self].Serial, out var a)
            && TryGetSerialEntity(info.Serial, out var b) && !filter(a, b))
            return false;
        return true;
    }

    private bool ControllerSweep(ref ControllerBackend b, Vector3 position, Vector3 direction, float distance, out MotorHit hit)
    {
        hit = default;
        var handler = new ControllerSweepHandler(this, b.Self, b.Category, b.Mask, direction);
        var pose = new RigidPose(position + b.Offset, b.Orientation);
        var velocity = new BodyVelocity(direction);
        var length = MathF.Max(distance, MinSweepLength);
        switch (b.Shape.Type)
        {
            case Capsule.Id:
                _sim.Sweep(_sim.Shapes.GetShape<Capsule>(b.Shape.Index), pose, velocity, length, _pool, ref handler);
                break;
            case Sphere.Id:
                _sim.Sweep(_sim.Shapes.GetShape<Sphere>(b.Shape.Index), pose, velocity, length, _pool, ref handler);
                break;
            default:
                _sim.Sweep(_sim.Shapes.GetShape<Box>(b.Shape.Index), pose, velocity, length, _pool, ref handler);
                break;
        }
        if (handler.Overlap) b.OverlapSeen = true;
        if (!handler.Hit || handler.T > distance || !TryGetEntity(handler.Collidable, out var entity))
            return false;
        hit.Distance = handler.T;
        hit.Normal = handler.Normal;
        hit.Point = handler.Location;
        hit.Entity = entity;
        return true;
    }

    private bool ControllerRaycast(ref ControllerBackend b, Vector3 origin, Vector3 direction, float distance, out Vector3 normal)
    {
        normal = default;
        var handler = new ControllerRayHandler(this, b.Self, b.Category, b.Mask);
        _sim.RayCast(origin, direction, distance, _pool, ref handler);
        if (!handler.Hit) return false;
        var len = handler.Normal.Length();
        if (!(len > 1e-9f)) return false;
        normal = handler.Normal / len;
        if (Vector3.Dot(normal, direction) > 0f) normal = -normal;
        return true;
    }

    // The contacts of the controller's shape standing still at a position: a broad-phase query for candidates, then Bepu's
    // collision batcher for the exact pairs. Returns how many were written.
    private int ControllerPenetrations(ref ControllerBackend b, Vector3 position, Span<MotorContact> contacts)
    {
        var center = position + b.Offset;
        Bounds(b.Shape, b.Orientation, out var min, out var max);
        _candidates.Clear();
        var collector = new CandidateCollector(_candidates);
        _sim.BroadPhase.GetOverlaps(center + min, center + max, _pool, ref collector);
        var scratch = _controllerContacts;
        scratch.Count = 0;
        scratch.Capacity = contacts.Length;
        var batcher = new CollisionBatcher<ControllerContactCallbacks>(_pool, _sim.Shapes,
            _sim.NarrowPhase.CollisionTaskRegistry, 0f, new ControllerContactCallbacks(scratch));
        for (var i = 0; i < _candidates.Count; i++)
        {
            var c = _candidates[i];
            if (!AllowControllerTest(c, b.Self, b.Category, b.Mask)) continue;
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
                var body = _sim.Bodies[c.BodyHandle];
                pose = body.Pose;
                other = body.Collidable.Shape;
            }
            if (!other.Exists) continue;
            batcher.Add(b.Shape, other, pose.Position - center, b.Orientation, pose.Orientation, 0f, new PairContinuation(i));
        }
        batcher.Flush();
        _candidates.Clear();
        var n = scratch.Count;
        for (var i = 0; i < n; i++)
            contacts[i] = scratch.Contacts[i];
        return n;
    }

    private void Bounds(TypedIndex shape, Quaternion orientation, out Vector3 min, out Vector3 max)
    {
        switch (shape.Type)
        {
            case Capsule.Id:
                _sim.Shapes.GetShape<Capsule>(shape.Index).ComputeBounds(orientation, out min, out max);
                break;
            case Sphere.Id:
                _sim.Shapes.GetShape<Sphere>(shape.Index).ComputeBounds(orientation, out min, out max);
                break;
            default:
                _sim.Shapes.GetShape<Box>(shape.Index).ComputeBounds(orientation, out min, out max);
                break;
        }
    }

    /// <summary>The motor's view of one controller in this world.</summary>
    private struct ControllerBackend(PhysicsWorld3D world, in BodyRecord rec, in CharacterController3D ctrl) : IMotorBackend
    {
        public readonly CollidableReference Self = world._sim.Bodies[rec.Body].CollidableReference;
        public readonly TypedIndex Shape = rec.Shape;
        public readonly Quaternion Orientation = Normalized(rec.Collider.Rotation);
        public readonly Vector3 Offset = ctrl.Offset;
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

    /// <summary>Closest approaching hit of a controller's sweep; overlapping obstacles are skipped and flagged.</summary>
    private struct ControllerSweepHandler(PhysicsWorld3D world, CollidableReference self, uint category, uint mask, Vector3 direction) : ISweepHitHandler
    {
        public bool Hit;
        public bool Overlap;
        public float T;
        public Vector3 Normal;
        public Vector3 Location;
        public CollidableReference Collidable;

        public readonly bool AllowTest(CollidableReference collidable) => world.AllowControllerTest(collidable, self, category, mask);

        public readonly bool AllowTest(CollidableReference collidable, int childIndex) => true;

        public void OnHit(ref float maximumT, float t, Vector3 hitLocation, Vector3 hitNormal, CollidableReference collidable)
        {
            var len = hitNormal.Length();
            if (!(len > 1e-9f) || !float.IsFinite(len)) return;
            var n = hitNormal / len;
            var d = Vector3.Dot(n, direction);
            if (d > 0f)
            {
                n = -n;
                d = -d;
            }
            if (d > -1e-5f || t >= maximumT) return; // grazing: not moving into it
            maximumT = t;
            Hit = true;
            T = t;
            Normal = n;
            Location = hitLocation;
            Collidable = collidable;
        }

        public void OnHitAtZeroT(ref float maximumT, CollidableReference collidable) => Overlap = true;
    }
}

/// <summary>Closest ray hit against what a controller collides with, skipping the controller itself.</summary>
internal struct ControllerRayHandler(PhysicsWorld3D world, CollidableReference self, uint category, uint mask) : IRayHitHandler
{
    public bool Hit;
    public Vector3 Normal;

    public readonly bool AllowTest(CollidableReference collidable) => world.AllowControllerTest(collidable, self, category, mask);

    public readonly bool AllowTest(CollidableReference collidable, int childIndex) => true;

    public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal, CollidableReference collidable, int childIndex)
    {
        if (t < 0f || t >= maximumT) return;
        maximumT = t;
        Hit = true;
        Normal = normal;
    }
}

/// <summary>Contacts found by a controller's penetration query (reused, so the query doesn't allocate).</summary>
internal sealed class ControllerContacts
{
    public readonly MotorContact[] Contacts = new MotorContact[64];
    public int Count;
    public int Capacity;
}

/// <summary>Collects the penetrating contacts of the controller (shape A) against obstacles (shape B).</summary>
internal readonly struct ControllerContactCallbacks(ControllerContacts target) : ICollisionCallbacks
{
    public void OnPairCompleted<TManifold>(int pairId, ref TManifold manifold) where TManifold : unmanaged, IContactManifold<TManifold>
    {
        for (var i = 0; i < manifold.Count; i++)
        {
            var depth = manifold.GetDepth(i);
            if (!(depth > 1e-6f) || target.Count >= target.Capacity || target.Count >= target.Contacts.Length) continue;
            var normal = manifold.GetNormal(i); // from B to A: out of the obstacle, towards the controller
            var len = normal.Length();
            if (!(len > 1e-9f) || !float.IsFinite(len) || !float.IsFinite(depth)) continue;
            target.Contacts[target.Count++] = new MotorContact { Normal = normal / len, Depth = depth };
        }
    }

    public void OnChildPairCompleted(int pairId, int childA, int childB, ref ConvexContactManifold manifold) { }

    public bool AllowCollisionTesting(int pairId, int childA, int childB) => true;
}
