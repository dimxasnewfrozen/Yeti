using System.Numerics;
using Box2D.NET;
using Yeti.Transforms;
using static Box2D.NET.B2Bodies;
using static Box2D.NET.B2DistanceJoints;
using static Box2D.NET.B2Joints;
using static Box2D.NET.B2MathFunction;
using static Box2D.NET.B2MotorJoints;
using static Box2D.NET.B2PrismaticJoints;
using static Box2D.NET.B2RevoluteJoints;
using static Box2D.NET.B2WeldJoints;
using static Box2D.NET.B2WheelJoints;
using static Box2D.NET.B2Worlds;

namespace Yeti.Physics2D;

public sealed partial class PhysicsWorld2D
{
    private const float HugeLength = 100000f; // meters; Box2D's "no limit"

    private readonly Query<Joint2D> _jointQuery;
    private JointRecord[] _joints = new JointRecord[16];
    private int _jointCount;
    private readonly Dictionary<int, int> _jointByEntityId = new();

    /// <summary>A joint entity and the Box2D joint made for it.</summary>
    private struct JointRecord
    {
        public Entity Entity;
        public Joint2D Joint; // as last applied
        public bool Built;
        public B2JointId Id;
        public B2BodyId BodyA, BodyB;
        public int Stamp;
        // AnchorSpace2D.Local: the joint entity's world placement the joint was built with.
        public bool Placed;
        public int Placements; // the entity's BodyRecord.Placements then, or -1 if it has no body
        public Vector2 PlacedPosition;
        public float PlacedRotation;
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

    /// <summary>Whether <paramref name="entity"/>'s <see cref="Joint2D"/> is currently acting (built, not broken, both bodies present).</summary>
    public bool HasJoint(Entity entity) => TryGetJoint(entity, out _);

    /// <summary>
    /// The constraint force the joint applied in the last step, in kg·px/s² (zero if it isn't acting). Compare it with
    /// <see cref="Joint2D.BreakForce"/>.
    /// </summary>
    public Vector2 GetJointForce(Entity entity) =>
        TryGetJoint(entity, out var id) ? ToPixels(b2Joint_GetConstraintForce(id)) : Vector2.Zero;

    /// <summary>The constraint torque the joint applied in the last step, in kg·px²/s² (zero if it isn't acting).</summary>
    public float GetJointTorque(Entity entity) =>
        TryGetJoint(entity, out var id) ? b2Joint_GetConstraintTorque(id) * _ppm * _ppm : 0f;

    /// <summary>
    /// A revolute joint's current angle in radians: body A's rotation relative to body B, minus
    /// <see cref="Joint2D.ReferenceAngle"/> (0 for other joints or if it isn't acting).
    /// </summary>
    public float GetJointAngle(Entity entity) =>
        TryGetJoint(entity, out var id) && _joints[_jointByEntityId[entity.Id]].Joint.Type == JointType2D.Revolute
            ? b2RevoluteJoint_GetAngle(id) : 0f;

    /// <summary>
    /// A prismatic joint's translation (body A's anchor relative to body B's, along the axis), or a distance joint's
    /// current length, in px (0 for other joints or if it isn't acting).
    /// </summary>
    public float GetJointTranslation(Entity entity)
    {
        if (!TryGetJoint(entity, out var id)) return 0f;
        return _joints[_jointByEntityId[entity.Id]].Joint.Type switch
        {
            JointType2D.Prismatic => b2PrismaticJoint_GetTranslation(id) * _ppm,
            JointType2D.Distance => b2DistanceJoint_GetCurrentLength(id) * _ppm,
            _ => 0f,
        };
    }

    /// <summary>
    /// Clears <paramref name="results"/> and fills it with the world-space geometry of every acting joint (anchors, axes,
    /// limits), for debug drawing. Physics is headless and doesn't draw; a client or tool draws these shapes.
    /// </summary>
    /// <param name="results">Receives one shape per acting joint, in no particular order. Reuse the list to avoid allocations.</param>
    /// <returns>The number of shapes written.</returns>
    public int GetJointDebugShapes(List<JointDebugShape2D> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        if (_disposed) return 0;
        for (var i = 0; i < _jointCount; i++)
        {
            ref var rec = ref _joints[i];
            if (!rec.Built || !b2Joint_IsValid(rec.Id)) continue;
            ref readonly var j = ref rec.Joint;
            // Box2D's body A is Yeti's base (body B) and its body B the moving body (Yeti's A); see CreateJoint.
            var baseBody = j.Type == JointType2D.Target ? _ground : rec.BodyB;
            var baseXf = b2Body_GetTransform(baseBody);
            var movingXf = b2Body_GetTransform(rec.BodyA);
            var baseFrame = b2Joint_GetLocalFrameA(rec.Id);
            var movingFrame = b2Joint_GetLocalFrameB(rec.Id);
            var baseRot = b2MulRot(baseXf.q, baseFrame.q);
            var shape = new JointDebugShape2D
            {
                Joint = rec.Entity,
                Type = j.Type,
                AnchorA = ToPixels(b2TransformPoint(movingXf, movingFrame.p)),
                AnchorB = ToPixels(b2TransformPoint(baseXf, baseFrame.p)),
                LimitEnabled = j.EnableLimit,
                Lower = MathF.Min(j.Lower, j.Upper),
                Upper = MathF.Max(j.Lower, j.Upper),
            };
            switch (j.Type)
            {
                case JointType2D.Revolute:
                    shape.ZeroAngle = b2Rot_GetAngle(baseRot);
                    shape.Angle = b2RevoluteJoint_GetAngle(rec.Id);
                    break;
                case JointType2D.Prismatic:
                case JointType2D.Wheel:
                    shape.Axis = new Vector2(baseRot.c, baseRot.s);
                    break;
                case JointType2D.Distance:
                    shape.Length = j.Length;
                    break;
            }
            results.Add(shape);
        }
        return results.Count;
    }

    private bool TryGetJoint(Entity entity, out B2JointId id)
    {
        id = default;
        if (_disposed || !_jointByEntityId.TryGetValue(entity.Id, out var i)) return false;
        ref var rec = ref _joints[i];
        if (!rec.Built || !IsSame(rec.Entity, entity) || !b2Joint_IsValid(rec.Id)) return false;
        id = rec.Id;
        return true;
    }

    // ---------------------------------------------------------------- sync

    /// <summary>Creates, updates and destroys backend joints to match the <see cref="Joint2D"/> components. Runs after the bodies sync.</summary>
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
        DestroyJoint(ref _joints[index]);
        _jointByEntityId.Remove(_joints[index].Entity.Id);
        var last = --_jointCount;
        if (index != last)
        {
            _joints[index] = _joints[last];
            _jointByEntityId[_joints[index].Entity.Id] = index;
        }
        _joints[last] = default;
    }

    private void DestroyJoint(ref JointRecord rec)
    {
        if (!rec.Built) return;
        rec.Built = false;
        // Destroying a body destroys its joints too, so the id may already be gone.
        if (b2Joint_IsValid(rec.Id))
            b2DestroyJoint(rec.Id, true);
        rec.Id = default;
    }

    private void SyncJoint(ref JointRecord rec, in Joint2D joint)
    {
        if (joint.Broken)
        {
            DestroyJoint(ref rec);
            rec.Joint = joint;
            return;
        }

        var hasA = ResolveBody(joint.BodyA, rec.Entity, out var bodyA);
        var hasB = ResolveBody(joint.BodyB, default, out var bodyB);
        if (!hasA || !hasB || SameBody(bodyA, bodyB))
        {
            if (rec.Built)
            {
                DestroyJoint(ref rec);
                _events.JointBrokenBuffer.Add(new JointBrokenEvent2D(rec.Entity, JointBreakReason2D.BodyRemoved, 0f));
            }
            rec.Joint = joint;
            return;
        }

        var placementMoved = UpdatePlacement(ref rec, joint);
        if (rec.Built && (!b2Joint_IsValid(rec.Id) || !SameBody(rec.BodyA, bodyA) || !SameBody(rec.BodyB, bodyB)
                          || !rec.Joint.SameStructure(joint) || placementMoved))
            DestroyJoint(ref rec);

        if (!rec.Built)
        {
            var built = joint;
            if (IsLocalWorldAnchor(joint))
            {
                // AnchorSpace2D.Local: the world-side anchor, axis and reference angle follow the joint entity's placement.
                var (sin, cos) = MathF.SinCos(rec.PlacedRotation);
                built.AnchorB = rec.PlacedPosition + new Vector2(cos * joint.AnchorB.X - sin * joint.AnchorB.Y, sin * joint.AnchorB.X + cos * joint.AnchorB.Y);
                built.Axis = new Vector2(cos * joint.Axis.X - sin * joint.Axis.Y, sin * joint.Axis.X + cos * joint.Axis.Y);
                built.ReferenceAngle = joint.ReferenceAngle + rec.PlacedRotation;
            }
            rec.Id = CreateJoint(built, bodyA, bodyB, rec.Entity);
            rec.BodyA = bodyA;
            rec.BodyB = bodyB;
            rec.Built = true;
        }
        else if (!rec.Joint.SameAs(joint))
        {
            ApplySettings(rec.Id, joint);
            b2Joint_WakeBodies(rec.Id);
        }
        rec.Joint = joint;
    }

    private static bool IsLocalWorldAnchor(in Joint2D joint) =>
        joint.AnchorSpace == AnchorSpace2D.Local && joint.BodyB == default && joint.Type != JointType2D.Target;

    /// <summary>
    /// For a world-anchored joint in <see cref="AnchorSpace2D.Local"/>, reads the joint entity's placement when it is
    /// new or was changed by something other than the simulation. Returns true if a built joint must be rebuilt for it.
    /// </summary>
    private bool UpdatePlacement(ref JointRecord rec, in Joint2D joint)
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
        var t = entity.TryGet<Transform2D>(out var own) ? own : new Transform2D(Vector2.Zero);
        var parented = TryGetParentWorld(entity, out var parent);
        LocalToWorld(t, parented, parent, out var position, out var rotation);
        if (rec.Placed && placements < 0 && position == rec.PlacedPosition && rotation.Equals(rec.PlacedRotation))
            return false;
        var moved = rec.Placed;
        rec.Placed = true;
        rec.Placements = placements;
        rec.PlacedPosition = position;
        rec.PlacedRotation = rotation;
        return moved;
    }

    /// <summary>
    /// The backend body of a joint side: <paramref name="side"/> if set (false if it has no body), otherwise
    /// <paramref name="self"/>, or the world's ground body when <paramref name="self"/> is null too.
    /// </summary>
    private bool ResolveBody(Entity side, Entity self, out B2BodyId body)
    {
        var entity = side == default ? self : side;
        if (entity == default)
        {
            body = _ground;
            return true;
        }
        body = default;
        if (!entity.IsAlive) return false;
        var index = FindRecord(entity);
        if (index < 0) return false;
        body = _records[index].Body;
        return true;
    }

    private static bool SameBody(B2BodyId a, B2BodyId b) =>
        a.index1 == b.index1 && a.world0 == b.world0 && a.generation == b.generation;

    private B2JointId CreateJoint(in Joint2D j, B2BodyId bodyA, B2BodyId bodyB, Entity entity)
    {
        // Yeti's body A is the moving part and B its base; Box2D measures body B relative to body A, so the roles swap:
        // Box2D A = Yeti B (frame "baseFrame"), Box2D B = Yeti A ("movingFrame").
        var axisAngle = AxisAngle(j.Axis);
        var movingFrame = new B2Transform(ToMeters(j.AnchorA), b2Rot_identity);
        var baseFrame = new B2Transform(ToMeters(j.AnchorB), b2Rot_identity);
        var b = b2DefaultJointDef();
        b.bodyIdA = bodyB;
        b.bodyIdB = bodyA;
        b.collideConnected = j.CollideConnected;
        b.userData = B2UserData.Signed(entity.Id);

        switch (j.Type)
        {
            case JointType2D.Distance:
            {
                var def = b2DefaultDistanceJointDef();
                b.localFrameA = baseFrame;
                b.localFrameB = movingFrame;
                def.@base = b;
                FillDistance(ref def, j);
                return b2CreateDistanceJoint(_worldId, in def);
            }
            case JointType2D.Prismatic:
            {
                // The axis is the base frame's x axis; the moving frame is turned so the frames align at the reference angle.
                var def = b2DefaultPrismaticJointDef();
                b.localFrameA = new B2Transform(baseFrame.p, b2MakeRot(axisAngle));
                b.localFrameB = new B2Transform(movingFrame.p, b2MakeRot(axisAngle - j.ReferenceAngle));
                def.@base = b;
                def.enableLimit = j.EnableLimit;
                def.lowerTranslation = j.Lower * _mpp;
                def.upperTranslation = j.Upper * _mpp;
                def.enableMotor = j.EnableMotor;
                def.motorSpeed = j.MotorSpeed * _mpp;
                def.maxMotorForce = MathF.Max(j.MaxMotorForce, 0f) * _mpp;
                def.enableSpring = j.EnableSpring;
                def.hertz = MathF.Max(j.Frequency, 0f);
                def.dampingRatio = MathF.Max(j.DampingRatio, 0f);
                return b2CreatePrismaticJoint(_worldId, in def);
            }
            case JointType2D.Wheel:
            {
                var def = b2DefaultWheelJointDef();
                b.localFrameA = new B2Transform(baseFrame.p, b2MakeRot(axisAngle));
                b.localFrameB = new B2Transform(movingFrame.p, b2MakeRot(axisAngle));
                def.@base = b;
                def.enableLimit = j.EnableLimit;
                def.lowerTranslation = j.Lower * _mpp;
                def.upperTranslation = j.Upper * _mpp;
                def.enableMotor = j.EnableMotor;
                def.motorSpeed = j.MotorSpeed;
                def.maxMotorTorque = MathF.Max(j.MaxMotorForce, 0f) * _mpp * _mpp;
                def.enableSpring = j.EnableSpring;
                def.hertz = MathF.Max(j.Frequency, 0f);
                def.dampingRatio = MathF.Max(j.DampingRatio, 0f);
                return b2CreateWheelJoint(_worldId, in def);
            }
            case JointType2D.Weld:
            {
                var def = b2DefaultWeldJointDef();
                b.localFrameA = new B2Transform(baseFrame.p, b2MakeRot(j.ReferenceAngle));
                b.localFrameB = movingFrame;
                def.@base = b;
                FillWeld(ref def, j);
                return b2CreateWeldJoint(_worldId, in def);
            }
            case JointType2D.Target:
            {
                // A motor joint from the ground (A) pulls the body (B) frame onto the target with a linear spring.
                var def = b2DefaultMotorJointDef();
                b.bodyIdA = _ground;
                b.bodyIdB = bodyA;
                b.localFrameA = new B2Transform(ToMeters(j.Target), b2Rot_identity);
                b.localFrameB = movingFrame;
                def.@base = b;
                FillTarget(ref def, j);
                return b2CreateMotorJoint(_worldId, in def);
            }
            default:
            {
                var def = b2DefaultRevoluteJointDef();
                b.localFrameA = new B2Transform(baseFrame.p, b2MakeRot(j.ReferenceAngle));
                b.localFrameB = movingFrame;
                def.@base = b;
                def.enableLimit = j.EnableLimit;
                def.lowerAngle = MathF.Min(j.Lower, j.Upper);
                def.upperAngle = MathF.Max(j.Lower, j.Upper);
                def.enableMotor = j.EnableMotor;
                def.motorSpeed = j.MotorSpeed;
                def.maxMotorTorque = MathF.Max(j.MaxMotorForce, 0f) * _mpp * _mpp;
                def.enableSpring = j.EnableSpring;
                def.hertz = MathF.Max(j.Frequency, 0f);
                def.dampingRatio = MathF.Max(j.DampingRatio, 0f);
                return b2CreateRevoluteJoint(_worldId, in def);
            }
        }
    }

    private void FillDistance(ref B2DistanceJointDef def, in Joint2D j)
    {
        def.length = MathF.Max(j.Length * _mpp, 0.005f);
        def.enableSpring = j.EnableSpring;
        def.hertz = MathF.Max(j.Frequency, 0f);
        def.dampingRatio = MathF.Max(j.DampingRatio, 0f);
        def.enableLimit = j.EnableLimit;
        def.minLength = j.EnableLimit ? MathF.Max(MathF.Min(j.Lower, j.Upper) * _mpp, 0f) : 0f;
        def.maxLength = j.EnableLimit ? MathF.Max(j.Lower, j.Upper) * _mpp : HugeLength;
        def.enableMotor = j.EnableMotor;
        def.motorSpeed = j.MotorSpeed * _mpp;
        def.maxMotorForce = MathF.Max(j.MaxMotorForce, 0f) * _mpp;
    }

    private static void FillWeld(ref B2WeldJointDef def, in Joint2D j)
    {
        var hertz = j.EnableSpring ? MathF.Max(j.Frequency, 0f) : 0f;
        def.linearHertz = hertz;
        def.angularHertz = hertz;
        def.linearDampingRatio = MathF.Max(j.DampingRatio, 0f);
        def.angularDampingRatio = MathF.Max(j.DampingRatio, 0f);
    }

    private void FillTarget(ref B2MotorJointDef def, in Joint2D j)
    {
        def.linearHertz = MathF.Max(j.Frequency, 0f);
        def.linearDampingRatio = MathF.Max(j.DampingRatio, 0f);
        def.maxSpringForce = MathF.Max(j.MaxForce, 0f) * _mpp;
        def.angularHertz = 0f;
        def.maxSpringTorque = 0f;
        def.maxVelocityForce = 0f;
        def.maxVelocityTorque = 0f;
    }

    /// <summary>Applies the non-structural settings (motor, limits, spring, length, target) to a live joint.</summary>
    private void ApplySettings(B2JointId id, in Joint2D j)
    {
        switch (j.Type)
        {
            case JointType2D.Distance:
            {
                var def = default(B2DistanceJointDef);
                FillDistance(ref def, j);
                b2DistanceJoint_SetLength(id, def.length);
                b2DistanceJoint_EnableSpring(id, def.enableSpring);
                b2DistanceJoint_SetSpringHertz(id, def.hertz);
                b2DistanceJoint_SetSpringDampingRatio(id, def.dampingRatio);
                b2DistanceJoint_EnableLimit(id, def.enableLimit);
                b2DistanceJoint_SetLengthRange(id, def.minLength, def.maxLength);
                b2DistanceJoint_EnableMotor(id, def.enableMotor);
                b2DistanceJoint_SetMotorSpeed(id, def.motorSpeed);
                b2DistanceJoint_SetMaxMotorForce(id, def.maxMotorForce);
                break;
            }
            case JointType2D.Prismatic:
                b2PrismaticJoint_EnableLimit(id, j.EnableLimit);
                b2PrismaticJoint_SetLimits(id, MathF.Min(j.Lower, j.Upper) * _mpp, MathF.Max(j.Lower, j.Upper) * _mpp);
                b2PrismaticJoint_EnableMotor(id, j.EnableMotor);
                b2PrismaticJoint_SetMotorSpeed(id, j.MotorSpeed * _mpp);
                b2PrismaticJoint_SetMaxMotorForce(id, MathF.Max(j.MaxMotorForce, 0f) * _mpp);
                b2PrismaticJoint_EnableSpring(id, j.EnableSpring);
                b2PrismaticJoint_SetSpringHertz(id, MathF.Max(j.Frequency, 0f));
                b2PrismaticJoint_SetSpringDampingRatio(id, MathF.Max(j.DampingRatio, 0f));
                break;
            case JointType2D.Wheel:
                b2WheelJoint_EnableLimit(id, j.EnableLimit);
                b2WheelJoint_SetLimits(id, MathF.Min(j.Lower, j.Upper) * _mpp, MathF.Max(j.Lower, j.Upper) * _mpp);
                b2WheelJoint_EnableMotor(id, j.EnableMotor);
                b2WheelJoint_SetMotorSpeed(id, j.MotorSpeed);
                b2WheelJoint_SetMaxMotorTorque(id, MathF.Max(j.MaxMotorForce, 0f) * _mpp * _mpp);
                b2WheelJoint_EnableSpring(id, j.EnableSpring);
                b2WheelJoint_SetSpringHertz(id, MathF.Max(j.Frequency, 0f));
                b2WheelJoint_SetSpringDampingRatio(id, MathF.Max(j.DampingRatio, 0f));
                break;
            case JointType2D.Weld:
            {
                var def = default(B2WeldJointDef);
                FillWeld(ref def, j);
                b2WeldJoint_SetLinearHertz(id, def.linearHertz);
                b2WeldJoint_SetAngularHertz(id, def.angularHertz);
                b2WeldJoint_SetLinearDampingRatio(id, def.linearDampingRatio);
                b2WeldJoint_SetAngularDampingRatio(id, def.angularDampingRatio);
                break;
            }
            case JointType2D.Target:
            {
                var def = default(B2MotorJointDef);
                FillTarget(ref def, j);
                var frame = new B2Transform(ToMeters(j.Target), b2Rot_identity);
                b2Joint_SetLocalFrameA(id, in frame);
                b2MotorJoint_SetLinearHertz(id, def.linearHertz);
                b2MotorJoint_SetLinearDampingRatio(id, def.linearDampingRatio);
                b2MotorJoint_SetMaxSpringForce(id, def.maxSpringForce);
                break;
            }
            default:
                b2RevoluteJoint_EnableLimit(id, j.EnableLimit);
                b2RevoluteJoint_SetLimits(id, MathF.Min(j.Lower, j.Upper), MathF.Max(j.Lower, j.Upper));
                b2RevoluteJoint_EnableMotor(id, j.EnableMotor);
                b2RevoluteJoint_SetMotorSpeed(id, j.MotorSpeed);
                b2RevoluteJoint_SetMaxMotorTorque(id, MathF.Max(j.MaxMotorForce, 0f) * _mpp * _mpp);
                b2RevoluteJoint_EnableSpring(id, j.EnableSpring);
                b2RevoluteJoint_SetSpringHertz(id, MathF.Max(j.Frequency, 0f));
                b2RevoluteJoint_SetSpringDampingRatio(id, MathF.Max(j.DampingRatio, 0f));
                break;
        }
    }

    /// <summary>Breaks joints whose constraint force or torque exceeded their thresholds in this step.</summary>
    private void CheckJointBreaks()
    {
        for (var i = 0; i < _jointCount; i++)
        {
            ref var rec = ref _joints[i];
            if (!rec.Built || (!(rec.Joint.BreakForce > 0) && !(rec.Joint.BreakTorque > 0)) || !b2Joint_IsValid(rec.Id))
                continue;
            JointBreakReason2D reason;
            float magnitude;
            var force = ToPixels(b2Joint_GetConstraintForce(rec.Id)).Length();
            var torque = MathF.Abs(b2Joint_GetConstraintTorque(rec.Id)) * _ppm * _ppm;
            if (rec.Joint.BreakForce > 0 && force > rec.Joint.BreakForce)
                (reason, magnitude) = (JointBreakReason2D.Force, force);
            else if (rec.Joint.BreakTorque > 0 && torque > rec.Joint.BreakTorque)
                (reason, magnitude) = (JointBreakReason2D.Torque, torque);
            else
                continue;

            DestroyJoint(ref rec);
            rec.Joint.Broken = true;
            if (rec.Entity.IsAlive && rec.Entity.Has<Joint2D>())
                rec.Entity.Get<Joint2D>().Broken = true;
            _events.JointBrokenBuffer.Add(new JointBrokenEvent2D(rec.Entity, reason, magnitude));
        }
    }

    private static float AxisAngle(Vector2 axis) =>
        axis.LengthSquared() > 1e-12f && float.IsFinite(axis.X) && float.IsFinite(axis.Y) ? MathF.Atan2(axis.Y, axis.X) : 0f;
}
