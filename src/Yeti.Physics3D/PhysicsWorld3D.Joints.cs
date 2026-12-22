using System.Numerics;
using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.Constraints;
using Yeti.Transforms;

namespace Yeti.Physics3D;

public sealed partial class PhysicsWorld3D
{
    private const float MotorSoftness = 1e-4f; // Bepu motor softness (1 / mass-scaled damping)

    private readonly Query<Joint3D> _jointQuery;
    private readonly int _subSteps;
    private readonly SpringSettings _jointSpring;
    private JointRecord[] _joints = new JointRecord[16];
    private int _jointCount;
    private readonly Dictionary<int, int> _jointByEntityId = new();
    private bool _hasWorldAnchor;
    private BodyHandle _worldAnchor;

    /// <summary>Up to four Bepu constraints make one joint (a hinge: ball socket, angular hinge, limit, motor).</summary>
    [InlineArray(4)]
    private struct Handles4
    {
        private ConstraintHandle _element;
    }

    /// <summary>A joint entity and the Bepu constraints made for it.</summary>
    private struct JointRecord
    {
        public Entity Entity;
        public Joint3D Joint; // as last applied
        public bool Built;
        // Constraints were taken down because a body they use was destroyed (removed or rebuilt). The next sync either
        // rebuilds them silently (the body came back: a shape change or restore) or reports BodyRemoved once.
        public bool Detached;
        public BodyHandle A, B;
        public bool OneBody; // Target: a single-body constraint on A
        public Handles4 Handles;
        public int Count;
        public int AngularMask; // bit k: constraint k is angular (torque), else linear (force)
        public ulong NoCollideKey; // nonzero while registered in BepuState.NoCollide
        public int Stamp;
        // Bepu-body-local geometry as last built, for debug drawing ("Base" = Bepu A = Yeti B).
        public Vector3 BaseAnchor, MovingAnchor, BaseAxis, MovingAxis;
        public Quaternion BaseBasis, MovingBasis;
        // AnchorSpace3D.Local: the joint entity's world placement the joint was built with.
        public bool Placed;
        public int Placements; // the entity's BodyRecord.Placements then, or -1 if it has no body
        public Vector3 PlacedPosition;
        public Quaternion PlacedRotation;
    }

    /// <summary>One resolved side of a joint: its Bepu body and how entity-local data maps to body-local.</summary>
    private struct Side
    {
        public BodyHandle Handle;
        public int Serial; // 0 for the world
        public bool Dynamic;
        public Vector3 Offset; // collider offset in entity space
        public Quaternion Rotation; // collider rotation in entity space
    }

    /// <summary>The number of joints currently acting.</summary>
    public int JointCount
    {
        get
        {
            var n = 0;
            for (var i = 0; i < _jointCount; i++)
                if (_joints[i].Built) n++;
            return n;
        }
    }

    /// <summary>Whether <paramref name="entity"/>'s <see cref="Joint3D"/> is currently acting (built, not broken, both bodies present).</summary>
    public bool HasJoint(Entity entity) =>
        !_disposed && _jointByEntityId.TryGetValue(entity.Id, out var i) && IsSame(_joints[i].Entity, entity) && _joints[i].Built;

    // ---------------------------------------------------------------- sync

    /// <summary>Creates, updates and destroys constraints to match the <see cref="Joint3D"/> components. Runs after the bodies sync.</summary>
    private void SyncJoints()
    {
        foreach (var chunk in _jointQuery.Chunks)
        {
            var joints = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = entities[i];
                var index = FindJoint(entity);
                if (index < 0)
                {
                    if (_jointCount == _joints.Length)
                        Array.Resize(ref _joints, _joints.Length * 2);
                    index = _jointCount++;
                    _joints[index] = new JointRecord { Entity = entity };
                    _jointByEntityId[entity.Id] = index;
                }
                ref var rec = ref _joints[index];
                SyncJoint(ref rec, joints[i]);
                rec.Stamp = _stamp;
            }
        }
        for (var i = _jointCount - 1; i >= 0; i--)
        {
            if (_joints[i].Stamp != _stamp)
                RemoveJointAt(i);
        }
    }

    private int FindJoint(Entity entity)
    {
        if (!_jointByEntityId.TryGetValue(entity.Id, out var index))
            return -1;
        if (IsSame(_joints[index].Entity, entity))
            return index;
        RemoveJointAt(index); // a recycled id
        return -1;
    }

    private void RemoveJointAt(int index)
    {
        RemoveConstraints(ref _joints[index]);
        _jointByEntityId.Remove(_joints[index].Entity.Id);
        var last = --_jointCount;
        if (index != last)
        {
            _joints[index] = _joints[last];
            _jointByEntityId[_joints[index].Entity.Id] = index;
        }
        _joints[last] = default;
    }

    private void SyncJoint(ref JointRecord rec, in Joint3D joint)
    {
        if (joint.Broken)
        {
            RemoveConstraints(ref rec);
            rec.Detached = false;
            rec.Joint = joint;
            return;
        }

        var oneBody = joint.Type == JointType3D.Target;
        var hasA = ResolveSide(joint.BodyA, rec.Entity, out var a);
        var sideB = default(Side);
        var hasB = oneBody || ResolveSide(joint.BodyB, default, out sideB);
        if (!hasA || !hasB)
        {
            if (rec.Built || rec.Detached)
            {
                RemoveConstraints(ref rec);
                _events.JointBrokenBuffer.Add(new JointBrokenEvent3D(rec.Entity, JointBreakReason3D.BodyRemoved, 0f));
            }
            rec.Detached = false;
            rec.Joint = joint;
            return;
        }
        rec.Detached = false; // both bodies are present: a detached joint is rebuilt below without an event
        // Nothing to move: the same body twice, or no dynamic body (Bepu can't constrain only kinematics).
        var inert = oneBody ? !a.Dynamic : a.Handle.Value == sideB.Handle.Value || (!a.Dynamic && !sideB.Dynamic);

        // Bepu measures its body B relative to body A, and Yeti's body A is the moving part: Bepu A = Yeti B (the base),
        // Bepu B = Yeti A. A one-body Target constrains Yeti A alone.
        var bepuA = oneBody ? a.Handle : sideB.Handle;
        var bepuB = oneBody ? default : a.Handle;
        if (rec.Built && (inert || rec.A.Value != bepuA.Value || (!oneBody && rec.B.Value != bepuB.Value)
                          || !rec.Joint.SameStructure(joint)))
            RemoveConstraints(ref rec);
        var placementMoved = UpdatePlacement(ref rec, joint);
        var local = IsLocalWorldAnchor(joint);

        if (!inert)
        {
            if (!rec.Built)
            {
                rec.A = bepuA;
                rec.B = bepuB;
                rec.OneBody = oneBody;
                WakeJointBodies(rec);
                BuildConstraints(ref rec, joint, a, sideB, apply: false, local);
                rec.Built = true;
                if (!oneBody && !joint.CollideConnected && a.Serial != 0 && sideB.Serial != 0)
                {
                    rec.NoCollideKey = BepuState.PairKey(a.Serial, sideB.Serial);
                    ref var n = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_state.NoCollide, rec.NoCollideKey, out _);
                    n++;
                }
            }
            else if (!rec.Joint.SameAs(joint) || placementMoved)
            {
                BuildConstraints(ref rec, joint, a, sideB, apply: true, local); // wakes the bodies
            }
        }
        rec.Joint = joint;
    }

    private static bool IsLocalWorldAnchor(in Joint3D joint) =>
        joint.AnchorSpace == AnchorSpace3D.Local && joint.BodyB == default && joint.Type != JointType3D.Target;

    /// <summary>
    /// For a world-anchored joint in <see cref="AnchorSpace3D.Local"/>, reads the joint entity's placement when it is
    /// new or was changed by something other than the simulation. Returns true if built constraints must be re-applied.
    /// </summary>
    private bool UpdatePlacement(ref JointRecord rec, in Joint3D joint)
    {
        if (!IsLocalWorldAnchor(joint))
        {
            rec.Placed = false;
            return false;
        }
        var entity = rec.Entity;
        var bodyIndex = FindRecord(entity);
        var placements = bodyIndex >= 0 ? _records[bodyIndex].Placements : -1;
        if (rec.Placed && placements >= 0 && placements == rec.Placements)
            return false; // a body moved only by the simulation keeps its placement

        // The entity's world pose, from its own transform and its parent chain (identity without a transform).
        var t = entity.TryGet<Transform3D>(out var own) ? own : new Transform3D(Vector3.Zero);
        var parented = TryGetParentWorld(entity, out var parent);
        LocalToWorld(t, parented, parent, out var position, out var rotation);
        if (rec.Placed && placements < 0 && position == rec.PlacedPosition && rotation == rec.PlacedRotation)
            return false;
        var moved = rec.Placed;
        rec.Placed = true;
        rec.Placements = placements;
        rec.PlacedPosition = position;
        rec.PlacedRotation = rotation;
        return moved;
    }

    /// <summary>
    /// Clears <paramref name="results"/> and fills it with the world-space geometry of every acting joint (anchors, axes,
    /// limits), for debug drawing. Physics is headless and doesn't draw; a client or tool draws these shapes.
    /// </summary>
    /// <param name="results">Receives one shape per acting joint, in no particular order. Reuse the list to avoid allocations.</param>
    /// <returns>The number of shapes written.</returns>
    public int GetJointDebugShapes(List<JointDebugShape3D> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        if (_disposed) return 0;
        for (var i = 0; i < _jointCount; i++)
        {
            ref var rec = ref _joints[i];
            if (!rec.Built) continue;
            ref readonly var j = ref rec.Joint;
            var shape = new JointDebugShape3D
            {
                Joint = rec.Entity,
                Type = j.Type,
                LimitEnabled = j.EnableLimit,
                Lower = MathF.Min(j.Lower, j.Upper),
                Upper = MathF.Max(j.Lower, j.Upper),
                MaxSwingAngle = j.MaxSwingAngle,
                Length = j.Length,
            };
            if (rec.OneBody)
            {
                // Target: Bepu A is the moving body itself and the base is the world target point.
                var pose = _sim.Bodies[rec.A].Pose;
                shape.AnchorA = pose.Position + Vector3.Transform(rec.MovingAnchor, pose.Orientation);
                shape.AnchorB = IsFinite(j.Target) ? j.Target : Vector3.Zero;
                results.Add(shape);
                continue;
            }
            var basePose = _sim.Bodies[rec.A].Pose;
            var movingPose = _sim.Bodies[rec.B].Pose;
            shape.AnchorB = basePose.Position + Vector3.Transform(rec.BaseAnchor, basePose.Orientation);
            shape.AnchorA = movingPose.Position + Vector3.Transform(rec.MovingAnchor, movingPose.Orientation);
            shape.AxisB = Vector3.Transform(rec.BaseAxis, basePose.Orientation);
            shape.AxisA = Vector3.Transform(rec.MovingAxis, movingPose.Orientation);
            if (j.Type is JointType3D.Hinge or JointType3D.SwingTwist)
            {
                // Twist frames: Z is the axis, X the zero direction. The angle is the moving X about the base Z.
                var baseFrame = Quaternion.Concatenate(rec.BaseBasis, basePose.Orientation);
                var movingFrame = Quaternion.Concatenate(rec.MovingBasis, movingPose.Orientation);
                var zero = Vector3.Transform(Vector3.UnitX, baseFrame);
                var axis = Vector3.Transform(Vector3.UnitZ, baseFrame);
                var x = Vector3.Transform(Vector3.UnitX, movingFrame);
                shape.ZeroDirection = zero;
                shape.Angle = MathF.Atan2(Vector3.Dot(Vector3.Cross(zero, x), axis), Vector3.Dot(zero, x));
            }
            results.Add(shape);
        }
        return results.Count;
    }

    /// <summary>
    /// The Bepu body of a joint side: <paramref name="side"/> if set (false if it has no body), otherwise
    /// <paramref name="self"/>, or the world anchor when <paramref name="self"/> is null too. Static bodies get a
    /// shapeless kinematic anchor body at their pose.
    /// </summary>
    private bool ResolveSide(Entity side, Entity self, out Side result)
    {
        result = default;
        var entity = side == default ? self : side;
        if (entity == default)
        {
            result.Handle = WorldAnchor();
            result.Rotation = Quaternion.Identity;
            return true;
        }
        if (!entity.IsAlive) return false;
        var index = FindRecord(entity);
        if (index < 0) return false;
        ref var rec = ref _records[index];
        result.Serial = rec.Serial;
        result.Offset = BodyOffset(rec);
        result.Rotation = Normalized(rec.Collider.Rotation);
        if (rec.IsStatic)
        {
            if (!rec.HasAnchor)
            {
                rec.Anchor = AddAnchor(_sim.Statics[rec.Static].Pose);
                rec.HasAnchor = true;
            }
            result.Handle = rec.Anchor;
        }
        else
        {
            result.Handle = rec.Body;
            result.Dynamic = IsDynamic(rec);
        }
        return true;
    }

    private BodyHandle WorldAnchor()
    {
        if (!_hasWorldAnchor)
        {
            _worldAnchor = AddAnchor(RigidPose.Identity);
            _hasWorldAnchor = true;
        }
        return _worldAnchor;
    }

    private BodyHandle AddAnchor(in RigidPose pose)
    {
        var handle = _sim.Bodies.Add(BodyDescription.CreateKinematic(pose, new CollidableDescription(default(TypedIndex)),
            new BodyActivityDescription(_sleepThreshold)));
        _state.Info.Allocate(handle) = default; // no serial, no gravity
        return handle;
    }

    /// <summary>Teleports a static's anchor body after the static moved, and wakes the bodies jointed to it.</summary>
    private void MoveAnchor(BodyHandle anchor, in RigidPose pose)
    {
        var body = _sim.Bodies[anchor];
        body.Pose = pose;
        for (var i = 0; i < _jointCount; i++)
        {
            ref var rec = ref _joints[i];
            if (rec.Built && (rec.A.Value == anchor.Value || (!rec.OneBody && rec.B.Value == anchor.Value)))
                WakeJointBodies(rec);
        }
    }

    private void WakeJointBodies(in JointRecord rec)
    {
        var a = _sim.Bodies[rec.A];
        a.Awake = true;
        if (!rec.OneBody)
        {
            var b = _sim.Bodies[rec.B];
            b.Awake = true;
        }
    }

    /// <summary>
    /// Removes the constraints of every joint attached to <paramref name="body"/> and marks them detached. The next joint
    /// sync rebuilds them if both bodies still exist, or reports <see cref="JointBreakReason3D.BodyRemoved"/> once.
    /// </summary>
    private void DetachJoints(BodyHandle body)
    {
        for (var i = 0; i < _jointCount; i++)
        {
            ref var rec = ref _joints[i];
            if (rec.Built && (rec.A.Value == body.Value || (!rec.OneBody && rec.B.Value == body.Value)))
            {
                RemoveConstraints(ref rec);
                rec.Detached = true;
            }
        }
    }

    private void RemoveConstraints(ref JointRecord rec)
    {
        if (!rec.Built) return;
        rec.Built = false;
        for (var k = 0; k < rec.Count; k++)
        {
            if (_sim.Solver.ConstraintExists(rec.Handles[k]))
                _sim.Solver.Remove(rec.Handles[k]);
        }
        rec.Count = 0;
        rec.AngularMask = 0;
        if (rec.NoCollideKey != 0)
        {
            ref var n = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(_state.NoCollide, rec.NoCollideKey);
            if (!Unsafe.IsNullRef(ref n) && --n <= 0)
                _state.NoCollide.Remove(rec.NoCollideKey);
            rec.NoCollideKey = 0;
        }
    }

    /// <summary>
    /// Adds the joint's constraints, or with <paramref name="apply"/> re-applies their descriptions to the existing ones
    /// (same set, in the same order: the structure didn't change). <paramref name="moving"/> is Yeti's body A,
    /// <paramref name="base"/> its body B; in the Bepu descriptions below "A" is the base and "B" the moving body.
    /// </summary>
    private void BuildConstraints(ref JointRecord rec, in Joint3D j, in Side moving, in Side @base, bool apply, bool local)
    {
        var k = 0;
        var spring = _jointSpring;
        Vector3 la, axisA;
        Quaternion basisA, relative;
        if (local)
        {
            // AnchorSpace3D.Local on the world side (whose frame is the world): the anchor, axis, zero angle and reference
            // rotation are relative to the joint entity's placement.
            var place = rec.PlacedRotation;
            la = rec.PlacedPosition + Vector3.Transform(IsFinite(j.AnchorB) ? j.AnchorB : Vector3.Zero, place);
            axisA = Vector3.Transform(Axis(j.AxisB), place);
            basisA = Quaternion.Normalize(Quaternion.Concatenate(FromTo(Vector3.UnitZ, Axis(j.AxisB)), place));
            relative = Quaternion.Normalize(Quaternion.Concatenate(Quaternion.Concatenate(moving.Rotation, Normalized(j.ReferenceRotation)), place));
        }
        else
        {
            la = ToBodyLocal(j.AnchorB, @base);
            axisA = AxisToBodyLocal(j.AxisB, @base);
            basisA = BasisToBodyLocal(j.AxisB, @base);
            relative = RelativeRotation(j.ReferenceRotation, @base, moving);
        }
        var lb = ToBodyLocal(j.AnchorA, moving);
        var axisB = AxisToBodyLocal(j.AxisA, moving);
        var basisB = BasisToBodyLocal(j.AxisA, moving);
        rec.BaseAnchor = la;
        rec.MovingAnchor = lb;
        rec.BaseAxis = axisA;
        rec.MovingAxis = axisB;
        rec.BaseBasis = basisA;
        rec.MovingBasis = basisB;
        var lower = MathF.Min(j.Lower, j.Upper);
        var upper = MathF.Max(j.Lower, j.Upper);
        var motor = new MotorSettings(MathF.Max(j.MaxMotorForce, 0f), MotorSoftness);

        switch (j.Type)
        {
            case JointType3D.Hinge:
                Put(ref rec, ref k, apply, false, new BallSocket { LocalOffsetA = la, LocalOffsetB = lb, SpringSettings = spring });
                Put(ref rec, ref k, apply, true, new AngularHinge { LocalHingeAxisA = axisA, LocalHingeAxisB = axisB, SpringSettings = spring });
                if (j.EnableLimit)
                    Put(ref rec, ref k, apply, true, new TwistLimit
                    {
                        LocalBasisA = basisA, LocalBasisB = basisB,
                        MinimumAngle = ClampAngle(lower), MaximumAngle = ClampAngle(upper), SpringSettings = spring,
                    });
                if (j.EnableMotor)
                    Put(ref rec, ref k, apply, true, new AngularAxisMotor { LocalAxisA = axisA, TargetVelocity = -j.MotorSpeed, Settings = motor });
                break;

            case JointType3D.Distance:
                if (j.Length > 0 && (!j.EnableSpring || j.Frequency > 0))
                {
                    var s = j.EnableSpring ? new SpringSettings(j.Frequency, MathF.Max(j.DampingRatio, 0f)) : spring;
                    Put(ref rec, ref k, apply, false, new DistanceServo(la, lb, j.Length, s));
                }
                if (j.EnableLimit)
                    Put(ref rec, ref k, apply, false, new DistanceLimit(la, lb, MathF.Max(lower, 0f), MathF.Max(upper, 0f), spring));
                break;

            case JointType3D.Weld:
            {
                var s = j.EnableSpring && j.Frequency > 0 ? new SpringSettings(j.Frequency, MathF.Max(j.DampingRatio, 0f)) : spring;
                Put(ref rec, ref k, apply, false, new BallSocket { LocalOffsetA = la, LocalOffsetB = lb, SpringSettings = s });
                Put(ref rec, ref k, apply, true, new AngularServo
                {
                    TargetRelativeRotationLocalA = relative, SpringSettings = s,
                    ServoSettings = ServoSettings.Default,
                });
                break;
            }

            case JointType3D.Slider:
                Put(ref rec, ref k, apply, false, new PointOnLineServo
                {
                    LocalOffsetA = la, LocalOffsetB = lb, LocalDirection = axisA, ServoSettings = ServoSettings.Default, SpringSettings = spring,
                });
                Put(ref rec, ref k, apply, true, new AngularServo
                {
                    TargetRelativeRotationLocalA = relative, SpringSettings = spring,
                    ServoSettings = ServoSettings.Default,
                });
                if (j.EnableLimit)
                    Put(ref rec, ref k, apply, false, new LinearAxisLimit
                    {
                        LocalOffsetA = la, LocalOffsetB = lb, LocalAxis = axisA, MinimumOffset = lower, MaximumOffset = upper, SpringSettings = spring,
                    });
                if (j.EnableMotor)
                    Put(ref rec, ref k, apply, false, new LinearAxisMotor
                    {
                        LocalOffsetA = la, LocalOffsetB = lb, LocalAxis = axisA, TargetVelocity = j.MotorSpeed, Settings = motor,
                    });
                break;

            case JointType3D.SwingTwist:
                Put(ref rec, ref k, apply, false, new BallSocket { LocalOffsetA = la, LocalOffsetB = lb, SpringSettings = spring });
                Put(ref rec, ref k, apply, true, new SwingLimit
                {
                    AxisLocalA = axisA, AxisLocalB = axisB, MaximumSwingAngle = Math.Clamp(j.MaxSwingAngle, 0f, MathF.PI), SpringSettings = spring,
                });
                if (j.EnableLimit)
                    Put(ref rec, ref k, apply, true, new TwistLimit
                    {
                        LocalBasisA = basisA, LocalBasisB = basisB,
                        MinimumAngle = ClampAngle(lower), MaximumAngle = ClampAngle(upper), SpringSettings = spring,
                    });
                break;

            case JointType3D.Target:
            {
                var servo = new OneBodyLinearServo
                {
                    LocalOffset = ToBodyLocal(j.AnchorA, moving), Target = IsFinite(j.Target) ? j.Target : Vector3.Zero,
                    SpringSettings = new SpringSettings(MathF.Max(j.Frequency, 0.01f), MathF.Max(j.DampingRatio, 0f)),
                    ServoSettings = new ServoSettings(float.MaxValue, 0f, MathF.Max(j.MaxForce, 0f)),
                };
                if (apply)
                    _sim.Solver.ApplyDescription(rec.Handles[k], servo);
                else
                    rec.Handles[k] = _sim.Solver.Add(rec.A, servo);
                k++;
                break;
            }

            default: // BallSocket
                Put(ref rec, ref k, apply, false, new BallSocket { LocalOffsetA = la, LocalOffsetB = lb, SpringSettings = spring });
                break;
        }
        rec.Count = k;
    }

    private void Put<T>(ref JointRecord rec, ref int k, bool apply, bool angular, in T description)
        where T : unmanaged, ITwoBodyConstraintDescription<T>
    {
        if (apply)
        {
            _sim.Solver.ApplyDescription(rec.Handles[k], description);
        }
        else
        {
            rec.Handles[k] = _sim.Solver.Add(rec.A, rec.B, description);
            if (angular) rec.AngularMask |= 1 << k;
        }
        k++;
    }

    /// <summary>Breaks joints whose constraints needed more than their thresholds in this step.</summary>
    private void CheckJointBreaks(float dt)
    {
        if (!(dt > 0)) return;
        var perImpulse = _subSteps / dt; // impulses are per sub-step
        for (var i = 0; i < _jointCount; i++)
        {
            ref var rec = ref _joints[i];
            if (!rec.Built || (!(rec.Joint.BreakForce > 0) && !(rec.Joint.BreakTorque > 0)))
                continue;
            var force = 0f;
            var torque = 0f;
            for (var k = 0; k < rec.Count; k++)
            {
                var magnitude = _sim.Solver.GetAccumulatedImpulseMagnitude(rec.Handles[k]) * perImpulse;
                if ((rec.AngularMask & (1 << k)) != 0) torque = MathF.Max(torque, magnitude);
                else force = MathF.Max(force, magnitude);
            }
            JointBreakReason3D reason;
            float value;
            if (rec.Joint.BreakForce > 0 && force > rec.Joint.BreakForce)
                (reason, value) = (JointBreakReason3D.Force, force);
            else if (rec.Joint.BreakTorque > 0 && torque > rec.Joint.BreakTorque)
                (reason, value) = (JointBreakReason3D.Torque, torque);
            else
                continue;

            RemoveConstraints(ref rec);
            rec.Joint.Broken = true;
            if (rec.Entity.IsAlive && rec.Entity.Has<Joint3D>())
                rec.Entity.Get<Joint3D>().Broken = true;
            _events.JointBrokenBuffer.Add(new JointBrokenEvent3D(rec.Entity, reason, value));
        }
    }

    // ---------------------------------------------------------------- frames

    // Bepu bodies sit at the collider's center with its rotation, so entity-local data is moved into that frame.
    private static Vector3 ToBodyLocal(Vector3 point, in Side side) =>
        Vector3.Transform(IsFinite(point) ? point - side.Offset : -side.Offset, Quaternion.Conjugate(side.Rotation));

    private static Vector3 Axis(Vector3 axis)
    {
        var lenSq = axis.LengthSquared();
        return lenSq > 1e-12f && float.IsFinite(lenSq) ? axis / MathF.Sqrt(lenSq) : Vector3.UnitY;
    }

    private static Vector3 AxisToBodyLocal(Vector3 axis, in Side side) =>
        Vector3.Transform(Axis(axis), Quaternion.Conjugate(side.Rotation));

    /// <summary>The twist frame (Z = the axis, by the shortest arc from +Z) in the body's frame.</summary>
    private static Quaternion BasisToBodyLocal(Vector3 axis, in Side side) =>
        Quaternion.Normalize(Quaternion.Conjugate(side.Rotation) * FromTo(Vector3.UnitZ, Axis(axis)));

    /// <summary>The moving body's target orientation relative to the base body, in the base's frame, for entity rotations moving = base · reference.</summary>
    private static Quaternion RelativeRotation(Quaternion reference, in Side @base, in Side moving) =>
        Quaternion.Normalize(Quaternion.Conjugate(@base.Rotation) * Normalized(reference) * moving.Rotation);

    internal static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        var d = Vector3.Dot(from, to);
        if (d < -0.999999f)
        {
            var perp = Vector3.Cross(Vector3.UnitX, from);
            if (perp.LengthSquared() < 1e-6f) perp = Vector3.Cross(Vector3.UnitY, from);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(perp), MathF.PI);
        }
        var c = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1f + d));
    }

    private static float ClampAngle(float a) => float.IsFinite(a) ? Math.Clamp(a, -MathF.PI, MathF.PI) : 0f;
}
