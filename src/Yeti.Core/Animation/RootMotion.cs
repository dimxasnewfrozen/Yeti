using System.Numerics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Animation;

/// <summary>What happens to the root motion an animation extracts (see <see cref="RootMotion"/>).</summary>
public enum RootMotionMode
{
    /// <summary>Nothing moves: the motion accumulates in <see cref="RootMotion.PendingPosition"/>/<see cref="RootMotion.PendingYaw"/> for game code to <see cref="RootMotion.Consume"/>.</summary>
    Expose,

    /// <summary>Each fixed step moves and turns the entity's <see cref="Transform3D"/> by what accumulated.</summary>
    Transform,

    /// <summary>
    /// Each fixed step moves the entity's character controller (Yeti.Physics3D's <c>CharacterController3D</c>) by what
    /// accumulated plus <see cref="RootMotion.ControllerVelocity"/> × the fixed delta, through <c>PhysicsWorld3D.Move</c>,
    /// and turns its transform. Needs Yeti.Physics3D; gravity stays in game code (set <see cref="RootMotion.ControllerVelocity"/>).
    /// </summary>
    Controller,
}

/// <summary>
/// Moves an animated entity by its animation's root motion: the root bone's travel and turn about +Y, taken out of the
/// pose (the model stays in place) and handed to gameplay. Put it next to a client <c>Animator</c>; with an animation
/// graph, only states with <c>RootMotion</c> set extract it.
/// </summary>
/// <remarks>
/// <para><b>Timing.</b> Animation samples in <see cref="Phase.Update"/>, controllers move in <see cref="Phase.FixedUpdate"/>.
/// Each frame's extracted motion is added to <see cref="PendingPosition"/>/<see cref="PendingYaw"/> (in the entity's own
/// space: its local axes, before its rotation and scale), and the first fixed step after it consumes all of it. So the
/// total distance and turn are exactly what the clips travel, at any frame rate; the entity lags the pose by at most one
/// frame, and a frame without fixed steps just carries the motion over.</para>
/// <para><b>Networking.</b> Root motion comes from client-side animation: servers don't animate, so they extract nothing.
/// Authoritative movement should come from gameplay code (speeds, curves) or from data the server has, with root motion
/// for presentation or single-player games.</para>
/// <para><c>new RootMotion()</c> extracts yaw but not vertical motion and only exposes it (<see cref="RootMotionMode.Expose"/>).</para>
/// </remarks>
[SceneName("yeti.root-motion")]
public struct RootMotion : IComponent
{
    /// <summary>The root bone's name; null or empty: the skeleton's first root bone.</summary>
    public string? Bone;

    /// <summary>What happens to the motion. <see cref="RootMotionMode.Expose"/> by default.</summary>
    public RootMotionMode Mode;

    /// <summary>Whether vertical travel (along the model's Y) is extracted too. False by default: the pose keeps it (jumps, crouches).</summary>
    public bool ExtractVertical;

    /// <summary>Whether turning about the model's Y is extracted. True by default.</summary>
    public bool ExtractYaw;

    /// <summary>
    /// <see cref="RootMotionMode.Controller"/> only: a velocity (world space, units per second) added to each step's move,
    /// for gravity and falling, which root motion doesn't provide.
    /// </summary>
    public Vector3 ControllerVelocity;

    /// <summary>Travel accumulated since it was last consumed, in the entity's own space. Not saved.</summary>
    [Transient] public Vector3 PendingPosition;

    /// <summary>Turn about +Y (radians, right-handed) accumulated since it was last consumed. Not saved.</summary>
    [Transient] public float PendingYaw;

    /// <summary>Extracts yaw but not vertical motion, and exposes it.</summary>
    public RootMotion()
    {
        ExtractYaw = true;
    }

    /// <summary>Adds a frame's motion after what is pending (the frame's travel is relative to the pending turn).</summary>
    public void Accumulate(Vector3 position, float yaw)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) || !float.IsFinite(yaw)) return;
        PendingPosition += Vector3.Transform(position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, PendingYaw));
        PendingYaw += yaw;
    }

    /// <summary>Takes what is pending and clears it. False when nothing was.</summary>
    public bool Consume(out Vector3 position, out float yaw)
    {
        position = PendingPosition;
        yaw = PendingYaw;
        PendingPosition = Vector3.Zero;
        PendingYaw = 0f;
        return position != Vector3.Zero || yaw != 0f;
    }

    /// <summary>
    /// The world-space move and the new rotation for a transform consuming <paramref name="position"/> and
    /// <paramref name="yaw"/>: the travel turned by the entity's rotation and scaled by its scale.
    /// </summary>
    public static Vector3 ToWorld(in Transform3D transform, Vector3 position, float yaw, out Quaternion rotation)
    {
        var r = transform.Rotation == default ? Quaternion.Identity : transform.Rotation;
        rotation = yaw == 0 ? r : Quaternion.Normalize(r * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        return Vector3.Transform(position * transform.Scale, r);
    }
}

/// <summary>
/// Applies <see cref="RootMotionMode.Transform"/> root motion in <see cref="Phase.FixedUpdate"/> (before physics), so the
/// move is gameplay-side and interpolates like any fixed-step move. Added by the client plugin with animation.
/// </summary>
internal sealed class RootMotionTransformSystem : QuerySystem<RootMotion, Transform3D>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
        {
            var motions = chunk.Span1;
            var transforms = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var motion = ref motions[i];
                if (motion.Mode != RootMotionMode.Transform || !motion.Consume(out var position, out var yaw)) continue;
                ref var transform = ref transforms[i];
                transform.Position += RootMotion.ToWorld(transform, position, yaw, out var rotation);
                transform.Rotation = rotation;
            }
        }
    }
}
