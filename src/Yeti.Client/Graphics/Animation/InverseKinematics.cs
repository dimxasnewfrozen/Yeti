using System.Numerics;
using Yeti.Scenes;

namespace Yeti.Graphics;

/// <summary>
/// Two-bone IK: bends a limb (a hand or a foot, its parent and grandparent) so its end reaches a target, after the
/// animation pose and before skinning. Client only.
/// </summary>
/// <remarks>
/// <para>An IK goal is its own entity, naming the animated <see cref="Character"/>, so a character can have any number
/// (two feet, two hands): <c>world.CreateEntity(new TwoBoneIK(robot, "Foot.L") { TargetEntity = step })</c>. The target is
/// <see cref="TargetEntity"/>'s position where it is drawn when it is alive (its <see cref="Transforms.RenderMatrix"/>,
/// interpolated if interpolation is on, or its transform chain if it has none yet), otherwise <see cref="Target"/> in
/// world space. IK runs in <see cref="Phase.PostUpdate"/> after transform propagation, against the character's render
/// matrix, so the solved limb meets the target as drawn. Non-finite targets and poles are ignored.</para>
/// <para>The middle joint bends towards <see cref="Pole"/> (or <see cref="PoleEntity"/>), the knee or elbow hint; without
/// one it keeps the plane the animation bends it in. A target out of reach straightens the limb towards it; bones are
/// never stretched. Goals are applied in no particular order, after every animator has posed.</para>
/// <para><b>Rigs with IK-target bones:</b> some rigs (the Sandbox3D robot among them) hang the foot or hand off the root
/// instead of off the limb, so the limb is not the end bone's parent and grandparent. Name the limb with
/// <see cref="MidBone"/> and <see cref="RootBone"/>: the end bone then rides on the end of the lower bone, moved with it,
/// keeping its animated orientation.</para>
/// <para><b>Foot placement:</b> with <see cref="PlaceOnGround"/>, the target comes from the ground under the animated
/// end bone, found by <see cref="Animators.Raycast"/> (a callback the game supplies, e.g. from its physics, since
/// Yeti.Client doesn't reference physics). See <see cref="Animators.Raycast"/>.</para>
/// </remarks>
[SceneName("yeti.two-bone-ik")]
public struct TwoBoneIK : IComponent
{
    /// <summary>The animated entity (with an <see cref="Animator"/>).</summary>
    public Entity Character;

    /// <summary>The end bone: a hand or foot. Its parent is the middle joint, its grandparent the root of the limb, unless <see cref="MidBone"/> and <see cref="RootBone"/> say otherwise.</summary>
    public string? Bone;

    /// <summary>The middle joint (a knee or elbow). Null (the default): <see cref="Bone"/>'s parent.</summary>
    public string? MidBone;

    /// <summary>The root of the limb (a thigh or upper arm). Null (the default): the middle joint's parent.</summary>
    public string? RootBone;

    /// <summary>The world position to reach, when <see cref="TargetEntity"/> isn't set.</summary>
    public Vector3 Target;

    /// <summary>An entity whose world position is the target. Optional.</summary>
    public Entity TargetEntity;

    /// <summary>A world position the middle joint bends towards, when <see cref="PoleEntity"/> isn't set. Null: the animated bend.</summary>
    public Vector3? Pole;

    /// <summary>An entity whose world position is the pole. Optional.</summary>
    public Entity PoleEntity;

    /// <summary>How much of the solution applies, 0..1. Default 1.</summary>
    [Range(0, 1)]
    public float Weight;

    /// <summary>Keep the end bone's animated orientation (a foot stays level) instead of turning it with the limb.</summary>
    public bool KeepEndRotation;

    /// <summary>Find the target on the ground under the animated end bone through <see cref="Animators.Raycast"/> (see the remarks).</summary>
    public bool PlaceOnGround;

    /// <summary>Foot placement: how far above the animated end bone the ray starts, in world units. Default 0.5.</summary>
    [Range(0)]
    public float RayAbove;

    /// <summary>Foot placement: how far below the animated end bone the ray reaches. Default 0.75.</summary>
    [Range(0)]
    public float RayBelow;

    /// <summary>A goal for <paramref name="character"/>'s <paramref name="bone"/>, with full weight.</summary>
    public TwoBoneIK(Entity character, string bone) : this()
    {
        Character = character;
        Bone = bone;
    }

    /// <summary>A goal with full weight and default ray lengths.</summary>
    public TwoBoneIK()
    {
        Character = default;
        Bone = null;
        MidBone = null;
        RootBone = null;
        Target = default;
        TargetEntity = default;
        Pole = null;
        PoleEntity = default;
        Weight = 1f;
        KeepEndRotation = false;
        PlaceOnGround = false;
        RayAbove = 0.5f;
        RayBelow = 0.75f;
    }
}

/// <summary>
/// Look-at IK: turns a head (and optionally the bones above it) towards a target, within an angle limit, after the
/// animation pose and before skinning. An IK goal entity like <see cref="TwoBoneIK"/>. Client only.
/// </summary>
[SceneName("yeti.look-at-ik")]
public struct LookAtIK : IComponent
{
    /// <summary>The animated entity (with an <see cref="Animator"/>).</summary>
    public Entity Character;

    /// <summary>The bone that looks: usually the head.</summary>
    public string? Bone;

    /// <summary>
    /// How many bones share the turn, from <see cref="Bone"/> up its parents (head, neck, chest...). Default 1: the bone
    /// alone. The turn is split evenly between them.
    /// </summary>
    public int ChainLength;

    /// <summary>The world position to look at, when <see cref="TargetEntity"/> isn't set.</summary>
    public Vector3 Target;

    /// <summary>An entity whose world position is the target. Optional.</summary>
    public Entity TargetEntity;

    /// <summary>How much of the turn applies, 0..1. Default 1.</summary>
    [Range(0, 1)]
    public float Weight;

    /// <summary>The largest turn away from the animated direction, in degrees. Default 70.</summary>
    [Range(0, 180), Unit(FieldUnit.Degrees)]
    public float MaxAngle;

    /// <summary>
    /// The direction the bone faces in the model's bind pose, in model space (before the model file's root transform).
    /// Default +Z, glTF's forward.
    /// </summary>
    public Vector3 Forward;

    /// <summary>A look-at for <paramref name="character"/>'s <paramref name="bone"/>.</summary>
    public LookAtIK(Entity character, string bone) : this()
    {
        Character = character;
        Bone = bone;
    }

    /// <summary>A look-at with full weight, one bone, a 70° limit and +Z forward.</summary>
    public LookAtIK()
    {
        Character = default;
        Bone = null;
        ChainLength = 1;
        Target = default;
        TargetEntity = default;
        Weight = 1f;
        MaxAngle = 70f;
        Forward = Vector3.UnitZ;
    }
}

/// <summary>
/// Casts a ray for foot placement (<see cref="TwoBoneIK.PlaceOnGround"/>): from <paramref name="origin"/> along the unit
/// <paramref name="direction"/>, up to <paramref name="distance"/>, in world space. Return true with the hit point.
/// </summary>
public delegate bool AnimationRaycast(Vector3 origin, Vector3 direction, float distance, out Vector3 point);

/// <summary>
/// The IK solvers, pure, on model-space poses (raylib's clips bake the hierarchy, so a bone's pose is already in model
/// space): turning a bone turns everything under it around the bone's position.
/// </summary>
internal static class IKSolver
{
    private const float Epsilon = 1e-5f;

    /// <summary>
    /// Bends <paramref name="root"/>, <paramref name="mid"/> and <paramref name="end"/> so the end reaches
    /// <paramref name="target"/> (all model space). The middle joint bends towards <paramref name="pole"/>, or keeps its
    /// current plane. Out-of-reach targets straighten the chain towards them. <paramref name="weight"/> below 1 blends
    /// from the input pose using <paramref name="scratch"/>. Returns false if the chain is degenerate. An end bone that
    /// isn't below <paramref name="mid"/> (an IK-target bone) keeps its offset from the middle joint as the lower
    /// segment and is moved, with its subtree, to where that segment ends.
    /// </summary>
    public static bool SolveTwoBone(Span<BonePose> pose, ReadOnlySpan<int> parents, int root, int mid, int end, Vector3 target, Vector3? pole,
        float weight, bool keepEndRotation, Span<BonePose> scratch)
    {
        if (!(weight > 0f) || (uint)root >= (uint)pose.Length || (uint)mid >= (uint)pose.Length || (uint)end >= (uint)pose.Length) return false;
        weight = Math.Min(weight, 1f);
        if (weight < 1f) pose.CopyTo(scratch);
        var a = pose[root].Translation;
        var b = pose[mid].Translation;
        var c = pose[end].Translation;
        var upper = Vector3.Distance(a, b);
        var lower = Vector3.Distance(b, c);
        var toTarget = target - a;
        var distance = toTarget.Length();
        if (upper < Epsilon || lower < Epsilon || distance < Epsilon || !float.IsFinite(distance)) return false;
        var direction = toTarget / distance;
        var reach = Math.Clamp(distance, MathF.Abs(upper - lower) + Epsilon, upper + lower - Epsilon);

        // The bend direction: the pole (or the current middle joint) with the reach axis taken out. A non-finite pole
        // (NaN from a bad transform) is ignored, as if there were none.
        var hint = (pole is { } p && IsFinite(p) ? p : b) - a;
        var bend = hint - direction * Vector3.Dot(hint, direction);
        if (!(bend.LengthSquared() >= Epsilon * Epsilon))
        {
            var current = b - a;
            bend = current - direction * Vector3.Dot(current, direction);
            if (!(bend.LengthSquared() >= Epsilon * Epsilon)) bend = Perpendicular(direction);
        }
        bend = Vector3.Normalize(bend);

        var cos = Math.Clamp((upper * upper + reach * reach - lower * lower) / (2f * upper * reach), -1f, 1f);
        var sin = MathF.Sqrt(Math.Max(0f, 1f - cos * cos));
        var midGoal = a + direction * (upper * cos) + bend * (upper * sin);
        var endGoal = a + direction * reach;

        var endRotation = pose[end].Rotation;
        var detached = !PoseMath.IsInSubtree(parents, end, mid);
        var endOffset = Vector3.Transform(c - b, Quaternion.Conjugate(pose[mid].Rotation)); // in the middle joint's frame
        RotateSubtree(pose, parents, root, a, FromTo(b - a, midGoal - a));
        var midNow = pose[mid].Translation;
        var endNow = detached ? midNow + Vector3.Transform(endOffset, pose[mid].Rotation) : pose[end].Translation;
        RotateSubtree(pose, parents, mid, midNow, FromTo(endNow - midNow, endGoal - midNow));
        if (detached)
        {
            // An IK-target end bone isn't moved by the limb's turns: carry it (and its children) to the limb's end.
            var shift = (midNow + Vector3.Transform(endOffset, pose[mid].Rotation)) - pose[end].Translation;
            for (var i = 0; i < pose.Length; i++)
                if (PoseMath.IsInSubtree(parents, i, end)) pose[i].Translation += shift;
        }
        if (keepEndRotation) pose[end].Rotation = endRotation;
        if (weight < 1f) SkinningMath.Blend(scratch, pose, weight);
        if (weight < 1f) scratch.CopyTo(pose);
        return true;
    }

    /// <summary>
    /// Turns <paramref name="bone"/> so its forward (<paramref name="forward"/> in the bind pose, turned by the bone's
    /// rotation since) points at <paramref name="target"/>, by at most <paramref name="maxAngle"/> radians and by
    /// <paramref name="weight"/>, split evenly over <paramref name="chain"/> bones from the bone up its parents.
    /// </summary>
    public static bool SolveLookAt(Span<BonePose> pose, ReadOnlySpan<int> parents, ReadOnlySpan<BonePose> bind, int bone, int chain, Vector3 target,
        Vector3 forward, float maxAngle, float weight)
    {
        if (!(weight > 0f) || (uint)bone >= (uint)pose.Length || (uint)bone >= (uint)bind.Length || !(forward.LengthSquared() >= Epsilon)
            || !IsFinite(forward) || !IsFinite(target) || float.IsNaN(maxAngle)) return false; // non-finite input: leave the pose alone
        weight = Math.Min(weight, 1f);
        var head = pose[bone];
        var delta = Quaternion.Normalize(head.Rotation * Quaternion.Conjugate(bind[bone].Rotation));
        var facing = Vector3.Normalize(Vector3.Transform(Vector3.Normalize(forward), delta));
        var toTarget = target - head.Translation;
        if (!(toTarget.LengthSquared() >= Epsilon * Epsilon)) return false;
        toTarget = Vector3.Normalize(toTarget);
        var angle = MathF.Acos(Math.Clamp(Vector3.Dot(facing, toTarget), -1f, 1f));
        if (!float.IsFinite(angle)) return false; // a degenerate animated pose (NaN rotation)
        if (angle < 1e-6f) return true;
        var axis = Vector3.Cross(facing, toTarget);
        axis = axis.LengthSquared() < Epsilon * Epsilon ? Perpendicular(facing) : Vector3.Normalize(axis);
        var turn = Math.Min(angle, Math.Max(maxAngle, 0f)) * weight;

        // The chain from the top-most bone down to the head; each turns by an equal share around its own position.
        chain = Math.Max(chain, 1);
        Span<int> bones = stackalloc int[Math.Min(chain, 32)];
        var count = 0;
        for (var b = bone; b >= 0 && count < bones.Length; b = (uint)b < (uint)parents.Length ? parents[b] : -1) bones[count++] = b;
        var share = Quaternion.CreateFromAxisAngle(axis, turn / count);
        for (var i = count - 1; i >= 0; i--) RotateSubtree(pose, parents, bones[i], pose[bones[i]].Translation, share);
        return true;
    }

    /// <summary>Turns bone <paramref name="root"/> and everything under it by <paramref name="rotation"/> around <paramref name="pivot"/>.</summary>
    public static void RotateSubtree(Span<BonePose> pose, ReadOnlySpan<int> parents, int root, Vector3 pivot, Quaternion rotation)
    {
        for (var i = 0; i < pose.Length; i++)
        {
            if (!PoseMath.IsInSubtree(parents, i, root)) continue;
            ref var p = ref pose[i];
            p.Translation = pivot + Vector3.Transform(p.Translation - pivot, rotation);
            p.Rotation = Quaternion.Normalize(rotation * p.Rotation);
        }
    }

    /// <summary>The shortest rotation taking direction <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        if (from.LengthSquared() < Epsilon * Epsilon || to.LengthSquared() < Epsilon * Epsilon) return Quaternion.Identity;
        from = Vector3.Normalize(from);
        to = Vector3.Normalize(to);
        var dot = Vector3.Dot(from, to);
        if (dot > 1f - 1e-7f) return Quaternion.Identity;
        if (dot < -1f + 1e-7f) return Quaternion.CreateFromAxisAngle(Perpendicular(from), MathF.PI);
        var axis = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(axis, 1f + dot));
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static Vector3 Perpendicular(Vector3 v)
    {
        var other = MathF.Abs(v.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        return Vector3.Normalize(Vector3.Cross(v, other));
    }
}
