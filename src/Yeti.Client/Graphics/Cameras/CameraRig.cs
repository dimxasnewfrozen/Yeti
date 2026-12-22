using System.Numerics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Moves a <see cref="Camera3D"/> entity to follow a target entity: orbit (distance, pitch, yaw) around a focus point
/// that tracks the target with a critically damped spring, leads it by its velocity, and ignores small moves inside a
/// dead zone; pulled in when something is between the target and the camera (through <see cref="CameraRigs.Cast"/>).
/// One component covers a third-person camera and a top-down one; <see cref="ThirdPerson"/> and <see cref="TopDown"/>
/// are starting points, and every field is the game's to set or animate.
/// </summary>
/// <remarks>
/// <para><b>When it runs.</b> In <see cref="Phase.PostUpdate"/>, right after transforms propagate
/// (<see cref="SystemOrder.Engine"/> + 50), so it follows the target where it is drawn (its interpolated
/// <c>RenderMatrix</c>). It writes the camera's <c>Transform3D</c> and its world and render matrices. Don't give the
/// camera <c>PreviousTransform3D</c> (interpolation): the rig is already smooth. A rig camera should be a root entity;
/// if it has a parent, its local transform is solved from the parent's.</para>
/// <para><b>Input is the game's.</b> Orbiting with a mouse or stick, zooming and switching modes are writes to
/// <see cref="Yaw"/>, <see cref="Pitch"/>, <see cref="Distance"/>: the rig eases to them with <see cref="RotationSmoothing"/>
/// and <see cref="PositionSmoothing"/>. Swapping in another preset keeps the rig's state (<see cref="CameraRigState"/>),
/// so the switch is smooth too.</para>
/// <para><b>Angles.</b> <see cref="Yaw"/> 0 puts the camera on the focus's +Z side looking towards −Z; positive yaw turns
/// it counter-clockwise seen from above. <see cref="Pitch"/> is degrees above the horizon (positive looks down).</para>
/// <para><c>new CameraRig()</c> is <see cref="ThirdPerson"/> without a target. A rig without a live target holds still.</para>
/// </remarks>
public struct CameraRig : IComponent
{
    /// <summary>Whether the rig moves the camera. Default true.</summary>
    public bool Enabled;

    /// <summary>The entity to follow (its render position). Default none: the rig holds still.</summary>
    public Entity Target;

    /// <summary>Added to the target's position to get the point to look at (world space), e.g. (0, 1.6, 0) for a head. Default (0, 1.6, 0).</summary>
    public Vector3 TargetOffset;

    /// <summary>Meters from the focus to the camera. Default 5.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Distance;

    /// <summary>Degrees above the horizon (positive looks down). Clamped to −89..89. Default 15.</summary>
    [Range(-89, 89), Unit(FieldUnit.Degrees)]
    public float Pitch;

    /// <summary>Degrees around world +Y; 0 puts the camera on the focus's +Z side. Default 0.</summary>
    [Unit(FieldUnit.Degrees)]
    public float Yaw;

    /// <summary>Roll in degrees around the view axis. Default 0.</summary>
    [Unit(FieldUnit.Degrees)]
    public float Roll;

    /// <summary>
    /// How long the focus takes to catch up with the target (and the distance with <see cref="Distance"/>): the smooth
    /// time of a critically damped spring, in seconds (it covers about 87% of a jump in 2 × this). 0 snaps. Default 0.1.
    /// </summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float PositionSmoothing;

    /// <summary>The spring smooth time for yaw, pitch and roll, in seconds. 0 snaps. Default 0.08.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float RotationSmoothing;

    /// <summary>
    /// How far ahead of a moving target the focus leads, in seconds of its horizontal velocity (0.3 leads a 5 m/s runner
    /// by 1.5 m). 0 (the default) turns it off.
    /// </summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float LookAhead;

    /// <summary>The spring smooth time of the look-ahead offset, in seconds, so it doesn't jitter with the velocity. Default 0.3.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float LookAheadSmoothing;

    /// <summary>The longest look-ahead offset in meters. Default 3.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float MaxLookAhead;

    /// <summary>
    /// Half the size of a box around the focus (world axes) inside which the target moves without moving the focus: the
    /// focus only follows once the target leaves it. Zero (the default) follows every move.
    /// </summary>
    public Vector3 DeadZone;

    /// <summary>
    /// Whether the camera is pulled in when something is between the focus and it, through <see cref="CameraRigs.Cast"/>
    /// (a game-supplied sphere cast; without one there's no collision). Default true.
    /// </summary>
    public bool Collision;

    /// <summary>The radius of the cast sphere in meters: how far the camera keeps from walls. Default 0.25.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float CollisionRadius;

    /// <summary>The closest the camera is pulled to the focus, in meters. Default 0.5.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float MinDistance;

    /// <summary>
    /// The spring smooth time, in seconds, for easing back out once the obstruction is gone. Pulling in is immediate,
    /// so walls never show in front of the target. Default 0.3.
    /// </summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float CollisionEaseOut;

    /// <summary>The collision categories the cast hits (passed to <see cref="CameraRigs.Cast"/>). Default all.</summary>
    public uint CollisionMask;

    /// <summary>
    /// Whether objects with a <see cref="CameraOccluder"/> between this camera and its focus fade out (see
    /// <see cref="CameraOccluders"/>). Default true.
    /// </summary>
    public bool FadeOccluders;

    /// <summary>A third-person rig: 5 m behind and 15° above a target's head, quick springs, collision and occluder fade on.</summary>
    public CameraRig()
    {
        Enabled = true;
        TargetOffset = new Vector3(0, 1.6f, 0);
        Distance = 5f;
        Pitch = 15f;
        PositionSmoothing = 0.1f;
        RotationSmoothing = 0.08f;
        LookAheadSmoothing = 0.3f;
        MaxLookAhead = 3f;
        Collision = true;
        CollisionRadius = 0.25f;
        MinDistance = 0.5f;
        CollisionEaseOut = 0.3f;
        CollisionMask = uint.MaxValue;
        FadeOccluders = true;
    }

    /// <summary>
    /// A third-person (over-the-shoulder distance) preset following <paramref name="target"/>: 5 m away, 15° down,
    /// looking at (0, 1.6, 0) above it, collision and occluder fade on, no look-ahead or dead zone.
    /// </summary>
    public static CameraRig ThirdPerson(Entity target) => new() { Target = target };

    /// <summary>
    /// A top-down (isometric-style) preset following <paramref name="target"/>: 14 m away at 60° down, a softer spring,
    /// 0.25 s of look-ahead and a small dead zone, occluder fade on (roofs and upper floors are cut away through
    /// <see cref="CameraOccluder.Group"/>), no collision pull-in.
    /// </summary>
    public static CameraRig TopDown(Entity target) => new()
    {
        Target = target,
        TargetOffset = new Vector3(0, 1f, 0),
        Distance = 14f,
        Pitch = 60f,
        Yaw = 0f,
        PositionSmoothing = 0.2f,
        LookAhead = 0.25f,
        DeadZone = new Vector3(0.4f, 0.5f, 0.4f),
        Collision = false,
    };
}

/// <summary>
/// The moving state of a <see cref="CameraRig"/>, added and updated by the rig system; read it (the focus point, the
/// distance after collision) but don't write it. Not saved in scenes.
/// </summary>
[Transient]
public struct CameraRigState : IComponent
{
    /// <summary>Whether the rig has run once (the first run snaps to the target).</summary>
    public bool Initialized;

    /// <summary>The point the camera looks at, smoothed.</summary>
    public Vector3 Focus;

    /// <summary>The focus spring's velocity.</summary>
    public Vector3 FocusVelocity;

    /// <summary>Where the focus is heading (the target plus offset, after the dead zone), before smoothing.</summary>
    public Vector3 FocusGoal;

    /// <summary>The current look-ahead offset and its spring velocity.</summary>
    public Vector3 LookAhead, LookAheadVelocity;

    /// <summary>The target's position last frame, for its velocity.</summary>
    public Vector3 LastTarget;

    /// <summary>The smoothed angles in degrees.</summary>
    public float Yaw, Pitch, Roll;

    /// <summary>The angle springs' velocities.</summary>
    public float YawVelocity, PitchVelocity, RollVelocity;

    /// <summary>The smoothed distance (before collision) and its spring velocity.</summary>
    public float Distance, DistanceVelocity;

    /// <summary>The distance after collision (what the camera uses) and its ease-out velocity.</summary>
    public float CollisionDistance, CollisionVelocity;

    /// <summary>Whether the last collision cast hit something.</summary>
    public bool Blocked;
}

/// <summary>
/// Sweeps a sphere of <paramref name="radius"/> from <paramref name="origin"/> along the unit <paramref name="direction"/>
/// for up to <paramref name="distance"/> meters against colliders in <paramref name="mask"/>, for camera collision
/// (<see cref="CameraRigs.Cast"/>). Return true with how far the center travelled before touching.
/// </summary>
public delegate bool CameraCast(Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out float hitDistance);

/// <summary>
/// Settings and hooks shared by every <see cref="CameraRig"/>. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para><b>Collision.</b> Yeti.Client doesn't reference physics, so the game supplies the cast, the same way it
/// supplies <see cref="Animators.Raycast"/> for foot IK. With Yeti.Physics3D:</para>
/// <code>
/// var physics = app.Resources.Get&lt;PhysicsWorld3D&gt;();
/// app.Resources.Get&lt;CameraRigs&gt;().Cast = (Vector3 origin, Vector3 direction, float distance, float radius, uint mask, out float hit) =>
/// {
///     var found = physics.SphereCast(origin, direction, distance, radius, mask &amp; ~PlayerCategory, out var info);
///     hit = info.Distance;
///     return found;
/// };
/// </code>
/// <para>Leave the followed character's own collider out of the mask, or the cast starts inside it (overlaps at the
/// start are skipped by <c>SphereCast</c>, but a mask is clearer).</para>
/// </remarks>
public sealed class CameraRigs
{
    internal CameraRigs() { }

    /// <summary>The sphere cast for <see cref="CameraRig.Collision"/>; null (the default) turns collision off.</summary>
    public CameraCast? Cast { get; set; }
}

/// <summary>Pure rig math: critically damped springs, the dead zone, look-ahead, the orbit and the collision pull-in. No allocation.</summary>
public static class CameraRigMath
{
    /// <summary>
    /// One step of a critically damped spring from <paramref name="current"/> towards <paramref name="target"/> with
    /// smooth time <paramref name="smoothTime"/> (seconds; 0 or less snaps), carrying <paramref name="velocity"/>. Never
    /// overshoots the target. Frame-rate independent.
    /// </summary>
    public static float Damp(float current, float target, ref float velocity, float smoothTime, float dt)
    {
        if (!(smoothTime > 0f))
        {
            velocity = 0f;
            return target;
        }
        if (!(dt > 0f)) return current;
        var omega = 2f / smoothTime;
        var x = omega * dt;
        var exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        var change = current - target;
        var temp = (velocity + omega * change) * dt;
        velocity = (velocity - omega * temp) * exp;
        var result = target + (change + temp) * exp;
        if (target - current > 0f == result > target) // overshot
        {
            result = target;
            velocity = 0f;
        }
        return result;
    }

    /// <summary>The vector form of <see cref="Damp(float, float, ref float, float, float)"/>, per axis.</summary>
    public static Vector3 Damp(Vector3 current, Vector3 target, ref Vector3 velocity, float smoothTime, float dt)
    {
        float vx = velocity.X, vy = velocity.Y, vz = velocity.Z;
        var result = new Vector3(Damp(current.X, target.X, ref vx, smoothTime, dt),
            Damp(current.Y, target.Y, ref vy, smoothTime, dt),
            Damp(current.Z, target.Z, ref vz, smoothTime, dt));
        velocity = new Vector3(vx, vy, vz);
        return result;
    }

    /// <summary>An angle spring (degrees) that takes the short way round.</summary>
    public static float DampAngle(float current, float target, ref float velocity, float smoothTime, float dt) =>
        Damp(current, current + DeltaAngle(current, target), ref velocity, smoothTime, dt);

    /// <summary>The shortest signed difference from <paramref name="from"/> to <paramref name="to"/> in degrees (−180..180].</summary>
    public static float DeltaAngle(float from, float to)
    {
        var d = (to - from) % 360f;
        if (d > 180f) d -= 360f;
        else if (d <= -180f) d += 360f;
        return d;
    }

    /// <summary>
    /// Where the focus goal moves when the target is at <paramref name="desired"/>: unchanged while the target stays within
    /// <paramref name="halfSize"/> of <paramref name="goal"/> on each axis, otherwise dragged just far enough to bring it
    /// back to the box's edge. A zero box follows exactly.
    /// </summary>
    public static Vector3 DeadZone(Vector3 goal, Vector3 desired, Vector3 halfSize) =>
        new(Axis(goal.X, desired.X, halfSize.X), Axis(goal.Y, desired.Y, halfSize.Y), Axis(goal.Z, desired.Z, halfSize.Z));

    private static float Axis(float goal, float desired, float half)
    {
        if (!(half > 0f)) return desired;
        var d = desired - goal;
        if (d > half) return desired - half;
        if (d < -half) return desired + half;
        return goal;
    }

    /// <summary>The look-ahead offset for a target moving at <paramref name="velocity"/>: its horizontal (XZ) part × <paramref name="seconds"/>, at most <paramref name="max"/> meters long.</summary>
    public static Vector3 LookAhead(Vector3 velocity, float seconds, float max)
    {
        if (!(seconds > 0f) || !(max > 0f)) return Vector3.Zero;
        var offset = new Vector3(velocity.X, 0f, velocity.Z) * seconds;
        var length = offset.Length();
        return length > max ? offset * (max / length) : offset;
    }

    /// <summary>The camera's rotation for yaw, pitch (above the horizon) and roll in degrees; it looks down its local −Z.</summary>
    public static Quaternion Rotation(float yaw, float pitch, float roll)
    {
        const float k = MathF.PI / 180f;
        return Quaternion.CreateFromYawPitchRoll(yaw * k, -Math.Clamp(pitch, -89f, 89f) * k, roll * k);
    }

    /// <summary>The camera's position <paramref name="distance"/> meters from <paramref name="focus"/>, behind <paramref name="rotation"/>.</summary>
    public static Vector3 Orbit(Vector3 focus, Quaternion rotation, float distance) =>
        focus + Vector3.Transform(new Vector3(0, 0, distance), rotation);

    /// <summary>
    /// The camera distance after collision. <paramref name="hit"/> is the cast's free distance (null when nothing was hit):
    /// the camera is pulled in to it at once (never closer than <paramref name="minDistance"/>), and eases back out
    /// towards <paramref name="desired"/> with smooth time <paramref name="easeOut"/> once the way is clear.
    /// </summary>
    public static float PullIn(float current, float desired, float? hit, float minDistance, ref float velocity, float easeOut, float dt)
    {
        var allowed = desired;
        if (hit is { } h) allowed = Math.Clamp(h, Math.Min(minDistance, desired), desired);
        if (allowed <= current || !(current > 0f))
        {
            velocity = 0f;
            return allowed; // in: immediately
        }
        return Damp(current, allowed, ref velocity, easeOut, dt); // out: eased
    }
}

/// <summary>Moves every enabled <see cref="CameraRig"/> camera, in PostUpdate right after transform propagation.</summary>
internal sealed class CameraRigSystem(CameraRigs rigs, CameraOccluders? occluders) : GameSystem
{
    private Query<CameraRig, Transform3D> _rigs = null!;
    private Query<CameraRig> _fresh = null!;
    private CommandBuffer _commands = null!;

    protected override void OnAttach()
    {
        _rigs = World.Query<CameraRig, Transform3D>();
        _fresh = World.Query<CameraRig>().Without<CameraRigState>();
        _commands = World.CreateCommandBuffer();
    }

    protected override void OnUpdate()
    {
        if (_rigs.Count == 0) return;
        if (_fresh.Count > 0)
        {
            foreach (var chunk in _fresh.Chunks)
                foreach (var e in chunk.Entities) _commands.Add(e.Id, new CameraRigState());
            _commands.Playback();
        }
        var dt = Delta;
        foreach (var chunk in _rigs.Chunks)
        {
            var rigList = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var rig = ref rigList[i];
                var entity = entities[i];
                if (!rig.Enabled || !rig.Target.IsAlive || !entity.Has<CameraRigState>()) continue;
                if (!rig.Target.TryGet<RenderMatrix>(out var targetMatrix)) continue;
                ref var state = ref entity.Get<CameraRigState>();
                Step(rig, ref state, targetMatrix.Value.Translation, dt, rigs.Cast);
                Apply(entity, ref chunk.Span2[i], state);
                if (rig.FadeOccluders && occluders != null)
                {
                    var position = CameraRigMath.Orbit(state.Focus, CameraRigMath.Rotation(state.Yaw, state.Pitch, state.Roll), state.CollisionDistance);
                    occluders.Focus(position, state.Focus, rig.Target, entity); // only this camera sees the fades
                }
            }
        }
    }

    /// <summary>One frame of a rig: focus (dead zone, look-ahead, spring), angles, distance and collision.</summary>
    internal static void Step(in CameraRig rig, ref CameraRigState s, Vector3 target, float dt, CameraCast? cast)
    {
        var desired = target + rig.TargetOffset;
        if (!s.Initialized)
        {
            s = new CameraRigState
            {
                Initialized = true, Focus = desired, FocusGoal = desired, LastTarget = target,
                Yaw = rig.Yaw, Pitch = rig.Pitch, Roll = rig.Roll, Distance = MathF.Max(rig.Distance, 0f),
            };
            s.CollisionDistance = s.Distance;
        }
        else if (dt > 0f)
        {
            var velocity = (target - s.LastTarget) / dt;
            s.LastTarget = target;
            var ahead = CameraRigMath.LookAhead(velocity, rig.LookAhead, rig.MaxLookAhead);
            s.LookAhead = CameraRigMath.Damp(s.LookAhead, ahead, ref s.LookAheadVelocity, rig.LookAheadSmoothing, dt);
            s.FocusGoal = CameraRigMath.DeadZone(s.FocusGoal, desired, rig.DeadZone);
            s.Focus = CameraRigMath.Damp(s.Focus, s.FocusGoal + s.LookAhead, ref s.FocusVelocity, rig.PositionSmoothing, dt);
            s.Yaw = CameraRigMath.DampAngle(s.Yaw, rig.Yaw, ref s.YawVelocity, rig.RotationSmoothing, dt);
            s.Pitch = CameraRigMath.Damp(s.Pitch, Math.Clamp(rig.Pitch, -89f, 89f), ref s.PitchVelocity, rig.RotationSmoothing, dt);
            s.Roll = CameraRigMath.DampAngle(s.Roll, rig.Roll, ref s.RollVelocity, rig.RotationSmoothing, dt);
            s.Distance = CameraRigMath.Damp(s.Distance, MathF.Max(rig.Distance, 0f), ref s.DistanceVelocity, rig.PositionSmoothing, dt);
        }

        float? hit = null;
        s.Blocked = false;
        if (rig.Collision && cast != null && s.Distance > 1e-4f)
        {
            var rotation = CameraRigMath.Rotation(s.Yaw, s.Pitch, s.Roll);
            var back = Vector3.Transform(Vector3.UnitZ, rotation);
            if (cast(s.Focus, back, s.Distance, MathF.Max(rig.CollisionRadius, 1e-3f), rig.CollisionMask, out var free) && float.IsFinite(free))
            {
                hit = MathF.Max(free, 0f);
                s.Blocked = true;
            }
        }
        s.CollisionDistance = CameraRigMath.PullIn(s.CollisionDistance, s.Distance, hit, rig.MinDistance, ref s.CollisionVelocity, rig.CollisionEaseOut, dt);
    }

    private static void Apply(Entity entity, ref Transform3D transform, in CameraRigState s)
    {
        var rotation = CameraRigMath.Rotation(s.Yaw, s.Pitch, s.Roll);
        var position = CameraRigMath.Orbit(s.Focus, rotation, s.CollisionDistance);
        var world = Matrix4x4.CreateFromQuaternion(rotation);
        world.Translation = position;
        var parent = entity.Parent;
        if (parent.IsAlive && parent.TryGet<WorldMatrix>(out var parentWorld) && Matrix4x4.Invert(parentWorld.Value, out var inverse))
        {
            Matrix4x4.Decompose(world * inverse, out _, out var localRotation, out var localPosition);
            transform.Position = localPosition;
            transform.Rotation = localRotation;
        }
        else
        {
            transform.Position = position;
            transform.Rotation = rotation;
        }
        // Propagation already ran this frame: write the matrices too, so this frame draws from here.
        if (entity.Has<WorldMatrix>()) entity.Get<WorldMatrix>().Value = WithScale(world, transform.Scale);
        if (entity.Has<RenderMatrix>()) entity.Get<RenderMatrix>().Value = WithScale(world, transform.Scale);
    }

    private static Matrix4x4 WithScale(in Matrix4x4 world, Vector3 scale) =>
        scale == Vector3.One ? world : Matrix4x4.CreateScale(scale) * world;
}
