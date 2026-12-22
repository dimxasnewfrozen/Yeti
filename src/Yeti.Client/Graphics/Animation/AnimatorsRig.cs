using System.Numerics;
using Yeti.Animation;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <remarks>
/// <para><b>Root motion</b> (<see cref="RootMotion"/> next to the animator): the root bone's travel and turn about +Y are
/// taken out of the sampled pose (the model plays in place) and added to the component each frame; plain clips always
/// extract, graph states when their <see cref="AnimationState.RootMotion"/> is set. Crossfades and blend trees blend the
/// motion with the same weights as the pose. Read a frame's motion with <see cref="TryGetRootMotion"/>.</para>
/// <para><b>Retargeting</b> (<see cref="AnimationRetarget"/>): clips authored on another humanoid rig are sampled on their
/// own skeleton and carried onto this one through a plan built once per (clip set, rig pair).</para>
/// <para><b>Skeleton poses</b> (<see cref="ISkeletonPoseSource"/>): the animators answer skeleton and pose questions for
/// headless code (ragdolls) through <see cref="SkeletonPoses"/>, and apply its body drives each frame, before IK.</para>
/// </remarks>
public sealed partial class Animators
{
    private readonly Dictionary<(int Animations, int Source, int Target, int SourceRig, int TargetRig), RetargetPlanEntry> _retargets = new();
    private readonly List<Entity> _released = [];

    /// <summary>A cached retargeting plan and what it was built from; it is stale when any of those was reloaded.</summary>
    private sealed class RetargetPlanEntry
    {
        public RetargetPlan Plan = null!;
        public ModelAsset Source = null!, Target = null!;
        public HumanoidRig SourceRig = null!, TargetRig = null!;
    }

    /// <summary>The skeleton pose bridge the animators read drives from; set by the client plugin.</summary>
    internal SkeletonPoses? Poses { get; set; }

    /// <summary>
    /// The root motion the entity's animation extracted this frame (see <see cref="RootMotion"/>), in the entity's own
    /// space (before its rotation and scale): the travel, and the turn about +Y in radians. False without root motion
    /// this frame.
    /// </summary>
    public bool TryGetRootMotion(Entity entity, out Vector3 position, out float yaw)
    {
        position = Vector3.Zero;
        yaw = 0f;
        if (!TryGetInstance(entity, out var instance) || instance.Setup is not { HasDelta: true } setup || instance.Stamp != _frame) return false;
        position = Vector3.TransformNormal(setup.Delta.Position, instance.Source!.Transform);
        yaw = setup.Delta.Yaw;
        return true;
    }

    /// <summary>Refreshes the entity's retarget plan and root motion bone from its components (cheap when nothing changed).</summary>
    private void RefreshSetup(SkinInstance instance, Entity entity, int modelId, int animationsId)
    {
        var hasRoot = entity.Has<RootMotion>();
        var hasRetarget = entity.Has<AnimationRetarget>();
        if (!hasRoot && !hasRetarget)
        {
            if (instance.Setup != null)
            {
                instance.Setup = null;
                instance.LastIndex = -1; // sample afresh, untouched
            }
            return;
        }
        var setup = instance.Setup ??= new PoseSetup();
        var plan = hasRetarget ? RetargetFor(instance, entity.Get<AnimationRetarget>(), modelId, animationsId) : null;
        if (!ReferenceEquals(plan, setup.Retarget))
        {
            setup.Retarget = plan;
            instance.LastIndex = -1;
            instance.ClipName = null; // re-resolve the clip against the new skeleton size
        }
        if (hasRoot)
        {
            ref readonly var root = ref entity.Get<RootMotion>();
            if (!setup.RootResolved || !string.Equals(setup.RootName, root.Bone, StringComparison.Ordinal))
                SetRoot(instance, setup, root.Bone);
            setup.Vertical = root.ExtractVertical;
            setup.Yaw = root.ExtractYaw;
        }
        else if (setup.RootBone >= 0 || setup.RootResolved)
        {
            setup.RootBone = -1;
            setup.RootResolved = false;
            setup.RootName = null;
            instance.LastIndex = -1;
        }
    }

    /// <summary>Resolves the root motion bone (by name, or the first root bone) and the bones that move with it.</summary>
    internal void SetRoot(SkinInstance instance, PoseSetup setup, string? bone)
    {
        var index = -1;
        if (!string.IsNullOrEmpty(bone)) index = instance.Bone(bone);
        else
            for (var i = 0; i < instance.Parents.Length && index < 0; i++)
                if (instance.Parents[i] < 0) index = i;
        setup.RootBone = index;
        setup.RootName = bone;
        setup.RootResolved = true;
        if (setup.Subtree.Length != instance.Parents.Length) setup.Subtree = new bool[instance.Parents.Length];
        for (var i = 0; i < setup.Subtree.Length; i++) setup.Subtree[i] = index >= 0 && PoseMath.IsInSubtree(instance.Parents, i, index);
        instance.LastIndex = -1;
        if (index < 0 && !string.IsNullOrEmpty(bone)) WarnOnce($"Root motion bone '{bone}' isn't in the model; no root motion is extracted.");
    }

    private RetargetPlan? RetargetFor(SkinInstance instance, in AnimationRetarget retarget, int modelId, int animationsId)
    {
        if (Data == null || !_models.TryGet(retarget.SourceModel.Id, out var source) || source.BoneCount == 0
            || !Data.TryGet(retarget.SourceRig, out var sourceRig) || sourceRig == null || !Data.TryGet(retarget.TargetRig, out var targetRig) || targetRig == null)
            return null;
        var key = (animationsId, retarget.SourceModel.Id, modelId, retarget.SourceRig.Id, retarget.TargetRig.Id);
        if (_retargets.TryGetValue(key, out var entry) && ReferenceEquals(entry.Source, source) && ReferenceEquals(entry.Target, instance.Source)
            && ReferenceEquals(entry.SourceRig, sourceRig) && ReferenceEquals(entry.TargetRig, targetRig))
            return entry.Plan;
        var plan = BuildRetarget(source, sourceRig, instance, targetRig);
        _retargets[key] = new RetargetPlanEntry { Plan = plan, Source = source, Target = instance.Source!, SourceRig = sourceRig, TargetRig = targetRig };
        foreach (var problem in plan.Problems) WarnOnce($"Animation retarget: {problem}");
        return plan;
    }

    private static RetargetPlan BuildRetarget(ModelAsset source, HumanoidRig sourceRig, SkinInstance target, HumanoidRig targetRig)
    {
        var bones = source.Native.Bones;
        var names = new string[bones.Length];
        for (var i = 0; i < names.Length; i++) names[i] = bones[i].Name;
        var bind = source.BindPose;
        return RetargetPlan.Build(names, bind, sourceRig, target.BoneNames, target.Parents, target.Bind, targetRig);
    }

    /// <summary>Adds this frame's extracted root motion to the entity's <see cref="RootMotion"/> (in entity space).</summary>
    private static void PublishRootMotion(SkinInstance instance, Entity entity)
    {
        if (instance.Setup is not { HasDelta: true, RootBone: >= 0 } setup || !entity.Has<RootMotion>()) return;
        var delta = setup.Delta;
        if (delta.Position == Vector3.Zero && delta.Yaw == 0f) return;
        entity.Get<RootMotion>().Accumulate(Vector3.TransformNormal(delta.Position, instance.Source!.Transform), delta.Yaw);
    }

    // ---------------------------------------------------------------- ISkeletonPoseSource

    /// <inheritdoc />
    public SkeletonDefinition? GetSkeleton(Entity entity)
    {
        if (!TryGetInstance(entity, out var instance)) return null;
        if (instance.Definition == null)
        {
            var bind = new Matrix4x4[instance.Bind.Length];
            for (var i = 0; i < bind.Length; i++) bind[i] = instance.Bind[i].ToMatrix() * instance.Source!.Transform;
            instance.Definition = new SkeletonDefinition(instance.BoneNames, instance.Parents, bind);
        }
        return instance.Definition;
    }

    /// <inheritdoc />
    public bool TryGetBoneWorldMatrices(Entity entity, Span<Matrix4x4> world)
    {
        if (!TryGetInstance(entity, out var instance) || world.Length < instance.Pose.Length) return false;
        var m = entity.Has<Transform3D>() || entity.Has<Transform2D>() ? entity.ComputeWorldMatrix()
            : entity.TryGet<WorldMatrix>(out var w) ? w.Value : Matrix4x4.Identity;
        for (var i = 0; i < instance.Pose.Length; i++) world[i] = instance.BoneLocal(i) * m;
        return true;
    }

    // ---------------------------------------------------------------- drives

    /// <summary>
    /// Poses each driven character's bones where their bodies are drawn and blends from the animation by the drive's
    /// weight (in <see cref="Phase.PostUpdate"/>, before IK, against render matrices).
    /// </summary>
    private void ApplyDrives(SkeletonPoses poses)
    {
        _released.Clear();
        var driven = poses.Driven;
        for (var d = 0; d < driven.Count; d++)
        {
            var character = driven[d];
            if (!poses.TryGet(character, out var drive)) continue;
            if (!TryGetPosed(character, out var instance))
            {
                if (!character.IsAlive) _released.Add(character);
                continue;
            }
            var bones = instance.Pose.Length;
            if (instance.DriveVersion != drive.Version)
            {
                if (instance.DriveWeight <= 0f && !drive.Releasing) instance.DriveWeight = drive.BlendIn > 0 ? 0f : 1f;
                instance.DriveVersion = drive.Version;
            }
            if (drive.Releasing) instance.DriveWeight = drive.BlendOut > 0 ? instance.DriveWeight - _frameDelta / drive.BlendOut : 0f;
            else instance.DriveWeight = drive.BlendIn > 0 ? instance.DriveWeight + _frameDelta / drive.BlendIn : 1f;
            instance.DriveWeight = Math.Clamp(instance.DriveWeight, 0f, 1f);
            if (instance.DrivenWorld.Length != bones)
            {
                instance.DrivenWorld = new Matrix4x4[bones];
                instance.DrivenSet = new bool[bones];
            }
            if (!drive.Releasing)
                for (var i = 0; i < drive.Count; i++)
                {
                    ref readonly var bone = ref drive.Bones[i];
                    if ((uint)bone.Bone >= (uint)bones || !bone.Body.IsAlive) continue; // a removed body: hold its last pose
                    instance.DrivenWorld[bone.Bone] = bone.Offset * DrawMatrix(bone.Body);
                    instance.DrivenSet[bone.Bone] = true;
                }
            if (instance.DriveWeight > 0f && WorldToModel(instance, character, out var toModel, out _))
            {
                var pool = _runner.PoolFor(bones);
                var local = pool.Rent();
                var target = pool.Rent();
                PoseMath.ToLocal(instance.Pose, instance.Parents, local);
                for (var b = 0; b < bones; b++)
                {
                    var p = instance.Parents[b];
                    if (instance.DrivenSet[b] && Matrix4x4.Decompose(instance.DrivenWorld[b] * toModel, out var scale, out var rotation, out var translation))
                        target[b] = new BonePose(translation, Quaternion.Normalize(rotation), scale);
                    else if (p >= 0 && p < b)
                    {
                        ref readonly var parent = ref target[p];
                        ref readonly var child = ref local[b];
                        target[b] = new BonePose(parent.Translation + Vector3.Transform(child.Translation * parent.Scale, parent.Rotation),
                            Quaternion.Normalize(parent.Rotation * child.Rotation), parent.Scale * child.Scale);
                    }
                    else target[b] = instance.Pose[b];
                }
                PoseMath.BlendParentRelative(instance.Pose, target, instance.DriveWeight, instance.Parents, pool);
                pool.Return();
                pool.Return();
                instance.Dirty = instance.Repose = true;
            }
            if (drive.Releasing && instance.DriveWeight <= 0f)
            {
                _released.Add(character);
                Array.Clear(instance.DrivenSet);
            }
        }
        foreach (var character in _released) poses.Remove(character);
    }
}
