using System.Numerics;

namespace Yeti.Graphics;

/// <summary>A root motion step: travel in the start frame's facing, and a turn about +Y (radians), model space.</summary>
internal struct RootDelta
{
    public Vector3 Position;
    public float Yaw;

    public RootDelta(Vector3 position, float yaw)
    {
        Position = position;
        Yaw = yaw;
    }

    public static readonly RootDelta Zero = default;

    /// <summary><paramref name="a"/> then <paramref name="b"/> (b's travel is in the frame a ends in).</summary>
    public static RootDelta Then(in RootDelta a, in RootDelta b) =>
        new(a.Position + Vector3.Transform(b.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, a.Yaw)), a.Yaw + b.Yaw);

    public static RootDelta operator *(in RootDelta a, float w) => new(a.Position * w, a.Yaw * w);

    public static RootDelta operator +(in RootDelta a, in RootDelta b) => new(a.Position + b.Position, a.Yaw + b.Yaw);

    /// <summary>The same step mirrored left to right (across X = 0).</summary>
    public readonly RootDelta Mirrored => new(new Vector3(-Position.X, Position.Y, Position.Z), -Yaw);
}

/// <summary>
/// Per animated entity: how its clips are sampled (retargeted from another rig or not) and which bone carries root motion.
/// Refreshed from the entity's components every frame; allocation-free once set up.
/// </summary>
internal sealed class PoseSetup
{
    public RetargetPlan? Retarget;

    /// <summary>The root motion bone (target skeleton), or -1 when the entity doesn't extract root motion.</summary>
    public int RootBone = -1;

    /// <summary>Per bone: whether it is the root bone or below it (moves with it when the motion is taken out).</summary>
    public bool[] Subtree = [];

    public bool Vertical, Yaw = true;

    /// <summary>The name <see cref="RootBone"/> was resolved from.</summary>
    public string? RootName;
    public bool RootResolved;

    /// <summary>This frame's extracted motion (model space).</summary>
    public RootDelta Delta;
    public bool HasDelta;
}

/// <summary>
/// Clip sampling with retargeting and root motion, pure (no raylib): one place for the plain animator and the graph.
/// </summary>
internal static class ClipSampling
{
    /// <summary>Samples clip <paramref name="clip"/> at <paramref name="seconds"/> into <paramref name="output"/> (model space), retargeting if set up.</summary>
    public static bool Sample(AnimationClipsAsset clips, int clip, float seconds, Span<BonePose> output, PoseSetup? setup)
    {
        if (setup?.Retarget is not { } plan) return clips.Sample(clip, seconds, output);
        if (plan.TargetBones != output.Length) return false;
        var source = plan.SourcePool.Rent();
        var ok = clips.Sample(clip, seconds, source);
        if (ok) plan.Apply(source, output);
        plan.SourcePool.Return();
        return ok;
    }

    /// <summary>
    /// The root bone's pose (target skeleton, model space) at <paramref name="seconds"/>: only the bones on its chain are
    /// computed, so this is cheap.
    /// </summary>
    public static bool SampleRoot(AnimationClipsAsset clips, int clip, float seconds, PoseSetup setup, out BonePose root)
    {
        root = default;
        var bone = setup.RootBone;
        if (bone < 0) return false;
        if (setup.Retarget is not { } plan) return clips.SampleBone(clip, bone, seconds, setup.Subtree.Length, out root);
        // Retargeted: the root's model pose depends on its ancestors; walk the chain (usually the hips: one or two bones).
        return RetargetedBone(clips, clip, seconds, plan, bone, out root);
    }

    private static bool RetargetedBone(AnimationClipsAsset clips, int clip, float seconds, RetargetPlan plan, int bone, out BonePose pose)
    {
        pose = default;
        var p = plan.Parents[bone];
        var hasParent = p >= 0 && p < bone;
        var parent = default(BonePose);
        if (hasParent && !RetargetedBone(clips, clip, seconds, plan, p, out parent)) return false;
        var map = plan.Map[bone];
        var source = default(BonePose);
        if (map >= 0 && !clips.SampleBone(clip, map, seconds, plan.SourceBones, out source)) return false;
        pose = plan.Bone(bone, source, parent, hasParent);
        return true;
    }

    /// <summary>The turn about +Y from <paramref name="from"/> to <paramref name="to"/> (model-space rotations), in radians.</summary>
    public static float YawBetween(Quaternion from, Quaternion to)
    {
        var d = Quaternion.Normalize(to * Quaternion.Conjugate(Quaternion.Normalize(from)));
        if (d.W < 0) d = -d; // the short way: the angle lands in [-pi, pi]
        return 2f * MathF.Atan2(d.Y, d.W);
    }

    /// <summary>
    /// The root motion from <paramref name="a"/> to <paramref name="b"/> seconds within one pass of a clip, with
    /// <paramref name="start"/> its pose at time 0: the travel in the facing at <paramref name="a"/>, and the turn.
    /// </summary>
    private static RootDelta Segment(AnimationClipsAsset clips, int clip, float a, float b, PoseSetup setup, in BonePose start)
    {
        if (a == b || !SampleRoot(clips, clip, a, setup, out var pa) || !SampleRoot(clips, clip, b, setup, out var pb)) return RootDelta.Zero;
        var travel = pb.Translation - pa.Translation;
        if (!setup.Vertical) travel.Y = 0f;
        if (!setup.Yaw) return new RootDelta(travel, 0f);
        var heading = YawBetween(start.Rotation, pa.Rotation);
        return new RootDelta(Vector3.Transform(travel, Quaternion.CreateFromAxisAngle(Vector3.UnitY, -heading)), YawBetween(pa.Rotation, pb.Rotation));
    }

    /// <summary>
    /// The root motion of a clip played from <paramref name="from"/> to <paramref name="to"/> seconds, unwrapped: on a loop,
    /// times past the length are later passes (each full pass adds the clip's whole travel). One-shot clips clamp.
    /// </summary>
    public static RootDelta Delta(AnimationClipsAsset clips, int clip, double from, double to, bool loop, PoseSetup setup)
    {
        if (setup.RootBone < 0 || from == to || (uint)clip >= (uint)clips.Count) return RootDelta.Zero;
        var d = clips.Duration(clip);
        if (!(d > 0) || !SampleRoot(clips, clip, 0f, setup, out var start)) return RootDelta.Zero;
        if (!loop)
            return Segment(clips, clip, (float)Math.Clamp(from, 0, d), (float)Math.Clamp(to, 0, d), setup, start);
        var backwards = to < from;
        var (lo, hi) = backwards ? (to, from) : (from, to);
        var k0 = Math.Floor(lo / d);
        var k1 = Math.Floor(hi / d);
        var a = (float)(lo - k0 * d);
        var b = (float)(hi - k1 * d);
        RootDelta total;
        if (k0 == k1)
        {
            total = Segment(clips, clip, a, b, setup, start);
        }
        else
        {
            total = Segment(clips, clip, a, d, setup, start);
            var whole = k1 - k0 - 1;
            if (whole > 0)
            {
                var pass = Segment(clips, clip, 0f, d, setup, start);
                for (var i = 0; i < whole && i < 64; i++) total = RootDelta.Then(total, pass);
            }
            total = RootDelta.Then(total, Segment(clips, clip, 0f, b, setup, start));
        }
        if (!backwards) return total;
        // Played backwards: the reverse of the forward motion, expressed from where it ends.
        var inverse = -total.Yaw;
        return new RootDelta(Vector3.Transform(-total.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, inverse)), inverse);
    }

    /// <summary>
    /// Takes the root motion out of a sampled pose (model space): the root bone (and everything under it) goes back to the
    /// clip's starting spot on the ground plane and its starting heading, so the model plays in place.
    /// </summary>
    public static void Strip(Span<BonePose> pose, AnimationClipsAsset clips, int clip, PoseSetup setup)
    {
        var root = setup.RootBone;
        if (root < 0 || root >= pose.Length || setup.Subtree.Length != pose.Length || !SampleRoot(clips, clip, 0f, setup, out var start)) return;
        var now = pose[root];
        var pivot = now.Translation;
        var shift = start.Translation - pivot;
        if (!setup.Vertical) shift.Y = 0f;
        var turn = setup.Yaw ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, -YawBetween(start.Rotation, now.Rotation)) : Quaternion.Identity;
        var turns = setup.Yaw && turn != Quaternion.Identity;
        for (var i = 0; i < pose.Length; i++)
        {
            if (!setup.Subtree[i]) continue;
            ref var b = ref pose[i];
            if (turns)
            {
                b.Translation = pivot + Vector3.Transform(b.Translation - pivot, turn);
                b.Rotation = Quaternion.Normalize(turn * b.Rotation);
            }
            b.Translation += shift;
        }
    }
}
