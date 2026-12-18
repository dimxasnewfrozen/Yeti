using System.Numerics;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Graphics;

/// <summary>The standard humanoid bones a <see cref="HumanoidRig"/> maps a model's own bones to.</summary>
public enum HumanoidBone
{
    /// <summary>The pelvis: the root of the legs and the spine; its travel is scaled by hip height.</summary>
    Hips,
    /// <summary>The lower spine.</summary>
    Spine,
    /// <summary>The chest.</summary>
    Chest,
    /// <summary>The upper chest (optional).</summary>
    UpperChest,
    /// <summary>The neck.</summary>
    Neck,
    /// <summary>The head.</summary>
    Head,
    /// <summary>The left collarbone (optional).</summary>
    LeftShoulder,
    /// <summary>The left upper arm.</summary>
    LeftUpperArm,
    /// <summary>The left forearm.</summary>
    LeftLowerArm,
    /// <summary>The left hand.</summary>
    LeftHand,
    /// <summary>The right collarbone (optional).</summary>
    RightShoulder,
    /// <summary>The right upper arm.</summary>
    RightUpperArm,
    /// <summary>The right forearm.</summary>
    RightLowerArm,
    /// <summary>The right hand.</summary>
    RightHand,
    /// <summary>The left thigh.</summary>
    LeftUpperLeg,
    /// <summary>The left shin.</summary>
    LeftLowerLeg,
    /// <summary>The left foot.</summary>
    LeftFoot,
    /// <summary>The left toes (optional).</summary>
    LeftToes,
    /// <summary>The right thigh.</summary>
    RightUpperLeg,
    /// <summary>The right shin.</summary>
    RightLowerLeg,
    /// <summary>The right foot.</summary>
    RightFoot,
    /// <summary>The right toes (optional).</summary>
    RightToes,
}

/// <summary>One entry of a <see cref="HumanoidRig"/>: a humanoid bone and the model's bone that plays it.</summary>
public struct HumanoidBoneName
{
    /// <summary>The standard bone.</summary>
    public HumanoidBone Bone;

    /// <summary>The model's bone name (exact match first, then ignoring case).</summary>
    public string? Name;

    /// <summary>Creates an entry.</summary>
    public HumanoidBoneName(HumanoidBone bone, string name)
    {
        Bone = bone;
        Name = name;
    }
}

/// <summary>
/// Maps a model's bone names to the standard <see cref="HumanoidBone"/> set, so clips authored on one humanoid rig play on
/// another (<see cref="AnimationRetarget"/>). A data asset, <c>&lt;name&gt;.humanoid.data.json</c>; client only.
/// </summary>
/// <remarks>
/// <code>
/// { "type": "yeti.humanoid-rig", "version": 1, "data": { "Bones": [
///   { "Bone": "Hips", "Name": "mixamorig:Hips" }, { "Bone": "Spine", "Name": "mixamorig:Spine" }, ... ] } }
/// </code>
/// <para>Rest-pose differences (an A-pose against a T-pose, bones whose local axes point differently) come from the two
/// models' bind poses, so the map holds only names. Unmapped bones (fingers, twist bones, props) keep their bind pose
/// relative to their parent.</para>
/// </remarks>
[DataAsset, SceneName("yeti.humanoid-rig")]
public sealed class HumanoidRig
{
    /// <summary>The conventional file suffix: <c>.humanoid.data.json</c>.</summary>
    public const string Suffix = ".humanoid.data.json";

    /// <summary>The map; a humanoid bone listed twice uses the first.</summary>
    public HumanoidBoneName[]? Bones;

    /// <summary>A rig from (humanoid bone, model bone name) pairs.</summary>
    public static HumanoidRig Create(params (HumanoidBone Bone, string Name)[] bones) =>
        new() { Bones = bones.Select(b => new HumanoidBoneName(b.Bone, b.Name)).ToArray() };

    /// <summary>The model bone named for <paramref name="bone"/>, or null.</summary>
    public string? NameOf(HumanoidBone bone)
    {
        foreach (var b in Bones ?? [])
            if (b.Bone == bone && !string.IsNullOrEmpty(b.Name)) return b.Name;
        return null;
    }
}

/// <summary>
/// Plays clips authored on another humanoid rig on this entity's model: put it next to an <see cref="Animator"/> whose
/// <see cref="Animator.Animations"/> come from the other rig's file. Works with plain clips and animation graphs, on
/// both skinning paths. Client only.
/// </summary>
/// <remarks>
/// <para><b>How:</b> each mapped bone takes the source bone's rotation change from its bind pose, in model space, applied to
/// its own bind pose after turning that to point where the source's rest pose points (so an A-pose rig plays T-pose clips).
/// Bone lengths stay the target's; the hips' travel is scaled by the ratio of the two rigs' hip heights. Both models must
/// face the same way (+Z for glTF) with +Y up. Plans are built once per (clip set, rig pair) and shared.</para>
/// <para>Root motion (<see cref="Animation.RootMotion"/>) works through retargeting when its bone is the target's hips.</para>
/// </remarks>
[SceneName("yeti.animation-retarget")]
public struct AnimationRetarget : IComponent
{
    /// <summary>The model the clips were authored on (its skeleton and bind pose). It needn't be drawn.</summary>
    public Model SourceModel;

    /// <summary>The source model's humanoid map.</summary>
    public DataAsset<HumanoidRig> SourceRig;

    /// <summary>This entity's model's humanoid map.</summary>
    public DataAsset<HumanoidRig> TargetRig;

    /// <summary>Retargets clips of <paramref name="sourceModel"/> (mapped by <paramref name="sourceRig"/>) onto this entity's model (<paramref name="targetRig"/>).</summary>
    public AnimationRetarget(Model sourceModel, DataAsset<HumanoidRig> sourceRig, DataAsset<HumanoidRig> targetRig)
    {
        SourceModel = sourceModel;
        SourceRig = sourceRig;
        TargetRig = targetRig;
    }
}

/// <summary>
/// A compiled retarget from a source skeleton to a target skeleton (pure, no raylib): per target bone, the source bone
/// it follows and the rotation that carries the source's change from its bind pose onto the target's rest pose.
/// </summary>
internal sealed class RetargetPlan
{
    public int SourceBones, TargetBones;

    /// <summary>Per target bone: the source bone it follows, or -1 (keeps its bind pose relative to its parent).</summary>
    public int[] Map = [];

    /// <summary>Per mapped target bone: conj(source bind) · rest correction · target bind (model space).</summary>
    public Quaternion[] Post = [];

    /// <summary>The target's bind pose (model space), parents and bind pose relative to the parents.</summary>
    public BonePose[] Bind = [], BindLocal = [];
    public int[] Parents = [];

    /// <summary>The target's hips bone and the source hips' travel scale (target hip height / source hip height).</summary>
    public int Hips = -1;
    public float HipScale = 1f;

    /// <summary>Scratch for the source pose while sampling.</summary>
    public PosePool SourcePool = null!;

    public List<string> Problems = [];

    // Which humanoid bone a mapped bone points at, for the rest-pose correction.
    private static readonly HumanoidBone?[][] Toward = BuildToward();

    private static HumanoidBone?[][] BuildToward()
    {
        var t = new HumanoidBone?[Enum.GetValues<HumanoidBone>().Length][];
        void Set(HumanoidBone b, params HumanoidBone?[] next) => t[(int)b] = next;
        Set(HumanoidBone.Hips, HumanoidBone.Spine, HumanoidBone.Chest);
        Set(HumanoidBone.Spine, HumanoidBone.Chest, HumanoidBone.UpperChest, HumanoidBone.Neck);
        Set(HumanoidBone.Chest, HumanoidBone.UpperChest, HumanoidBone.Neck);
        Set(HumanoidBone.UpperChest, HumanoidBone.Neck);
        Set(HumanoidBone.Neck, HumanoidBone.Head);
        Set(HumanoidBone.Head);
        Set(HumanoidBone.LeftShoulder, HumanoidBone.LeftUpperArm);
        Set(HumanoidBone.LeftUpperArm, HumanoidBone.LeftLowerArm);
        Set(HumanoidBone.LeftLowerArm, HumanoidBone.LeftHand);
        Set(HumanoidBone.LeftHand);
        Set(HumanoidBone.RightShoulder, HumanoidBone.RightUpperArm);
        Set(HumanoidBone.RightUpperArm, HumanoidBone.RightLowerArm);
        Set(HumanoidBone.RightLowerArm, HumanoidBone.RightHand);
        Set(HumanoidBone.RightHand);
        Set(HumanoidBone.LeftUpperLeg, HumanoidBone.LeftLowerLeg);
        Set(HumanoidBone.LeftLowerLeg, HumanoidBone.LeftFoot);
        Set(HumanoidBone.LeftFoot, HumanoidBone.LeftToes);
        Set(HumanoidBone.LeftToes);
        Set(HumanoidBone.RightUpperLeg, HumanoidBone.RightLowerLeg);
        Set(HumanoidBone.RightLowerLeg, HumanoidBone.RightFoot);
        Set(HumanoidBone.RightFoot, HumanoidBone.RightToes);
        Set(HumanoidBone.RightToes);
        return t;
    }

    // The humanoid parent of each bone, for inheriting a rest correction (hands follow forearms).
    private static HumanoidBone? HumanoidParent(HumanoidBone b) => b switch
    {
        HumanoidBone.Spine => HumanoidBone.Hips,
        HumanoidBone.Chest => HumanoidBone.Spine,
        HumanoidBone.UpperChest => HumanoidBone.Chest,
        HumanoidBone.Neck => HumanoidBone.Chest,
        HumanoidBone.Head => HumanoidBone.Neck,
        HumanoidBone.LeftUpperArm => HumanoidBone.LeftShoulder,
        HumanoidBone.LeftLowerArm => HumanoidBone.LeftUpperArm,
        HumanoidBone.LeftHand => HumanoidBone.LeftLowerArm,
        HumanoidBone.RightUpperArm => HumanoidBone.RightShoulder,
        HumanoidBone.RightLowerArm => HumanoidBone.RightUpperArm,
        HumanoidBone.RightHand => HumanoidBone.RightLowerArm,
        HumanoidBone.LeftLowerLeg => HumanoidBone.LeftUpperLeg,
        HumanoidBone.LeftFoot => HumanoidBone.LeftLowerLeg,
        HumanoidBone.LeftToes => HumanoidBone.LeftFoot,
        HumanoidBone.RightLowerLeg => HumanoidBone.RightUpperLeg,
        HumanoidBone.RightFoot => HumanoidBone.RightLowerLeg,
        HumanoidBone.RightToes => HumanoidBone.RightFoot,
        _ => null,
    };

    /// <summary>Builds a plan from the two skeletons (names, parents, bind poses in model space) and their humanoid maps.</summary>
    public static RetargetPlan Build(ReadOnlySpan<string> sourceNames, ReadOnlySpan<BonePose> sourceBind, HumanoidRig sourceRig,
        ReadOnlySpan<string> targetNames, ReadOnlySpan<int> targetParents, ReadOnlySpan<BonePose> targetBind, HumanoidRig targetRig)
    {
        var plan = new RetargetPlan
        {
            SourceBones = sourceNames.Length, TargetBones = targetNames.Length,
            Map = new int[targetNames.Length], Post = new Quaternion[targetNames.Length],
            Bind = targetBind.ToArray(), BindLocal = new BonePose[targetNames.Length], Parents = targetParents.ToArray(),
            SourcePool = new PosePool(sourceNames.Length),
        };
        Array.Fill(plan.Map, -1);
        PoseMath.ToLocal(targetBind, targetParents, plan.BindLocal);

        var count = Enum.GetValues<HumanoidBone>().Length;
        var src = new int[count];
        var dst = new int[count];
        for (var h = 0; h < count; h++)
        {
            var bone = (HumanoidBone)h;
            src[h] = PoseMath.Find(sourceNames, sourceRig.NameOf(bone));
            dst[h] = PoseMath.Find(targetNames, targetRig.NameOf(bone));
            if (sourceRig.NameOf(bone) is { } sn && src[h] < 0) plan.Problems.Add($"source rig: bone '{sn}' ({bone}) isn't in the source model.");
            if (targetRig.NameOf(bone) is { } tn && dst[h] < 0) plan.Problems.Add($"target rig: bone '{tn}' ({bone}) isn't in the model.");
        }

        // Rest correction per humanoid bone: the arc turning the target's rest direction onto the source's.
        var correction = new Quaternion?[count];
        for (var h = 0; h < count; h++)
        {
            if (src[h] < 0 || dst[h] < 0) continue;
            foreach (var next in Toward[h])
            {
                var n = (int)next!.Value;
                if (src[n] < 0 || dst[n] < 0) continue;
                var da = sourceBind[src[n]].Translation - sourceBind[src[h]].Translation;
                var db = targetBind[dst[n]].Translation - targetBind[dst[h]].Translation;
                if (da.LengthSquared() < 1e-12f || db.LengthSquared() < 1e-12f) continue;
                correction[h] = FromTo(Vector3.Normalize(db), Vector3.Normalize(da));
                break;
            }
        }
        for (var h = 0; h < count; h++)
        {
            if (src[h] < 0 || dst[h] < 0) continue;
            var c = correction[h];
            for (var p = HumanoidParent((HumanoidBone)h); c == null && p is { } parent; p = HumanoidParent(parent)) c = correction[(int)parent];
            var b = dst[h];
            plan.Map[b] = src[h];
            plan.Post[b] = Quaternion.Normalize(Quaternion.Conjugate(Quaternion.Normalize(sourceBind[src[h]].Rotation))
                                                * (c ?? Quaternion.Identity) * Quaternion.Normalize(targetBind[b].Rotation));
        }
        var hips = (int)HumanoidBone.Hips;
        if (src[hips] >= 0 && dst[hips] >= 0)
        {
            plan.Hips = dst[hips];
            var sourceHeight = sourceBind[src[hips]].Translation.Y;
            var targetHeight = targetBind[dst[hips]].Translation.Y;
            plan.HipScale = MathF.Abs(sourceHeight) > 1e-6f ? targetHeight / sourceHeight : 1f;
        }
        else
        {
            plan.Problems.Add("both rigs need Hips mapped to move the body; the hips stay in their bind pose.");
        }
        return plan;
    }

    /// <summary>The source bone target bone <paramref name="bone"/> follows, or -1.</summary>
    public int SourceOf(int bone) => (uint)bone < (uint)Map.Length ? Map[bone] : -1;

    /// <summary>One target bone from a source bone's pose (model space), given the target parent's result.</summary>
    public BonePose Bone(int b, in BonePose source, in BonePose parent, bool hasParent)
    {
        var map = Map[b];
        Quaternion rotation;
        if (map >= 0) rotation = Quaternion.Normalize(source.Rotation * Post[b]);
        else if (hasParent) rotation = Quaternion.Normalize(parent.Rotation * BindLocal[b].Rotation);
        else rotation = Bind[b].Rotation;
        var scale = hasParent ? parent.Scale * BindLocal[b].Scale : Bind[b].Scale;
        Vector3 position;
        if (b == Hips && map >= 0) position = source.Translation * HipScale;
        else if (hasParent) position = parent.Translation + Vector3.Transform(BindLocal[b].Translation * parent.Scale, parent.Rotation);
        else position = Bind[b].Translation;
        return new BonePose(position, rotation, scale);
    }

    /// <summary>Retargets a whole source pose (model space) into <paramref name="target"/> (model space).</summary>
    public void Apply(ReadOnlySpan<BonePose> source, Span<BonePose> target)
    {
        var n = Math.Min(target.Length, TargetBones);
        for (var b = 0; b < n; b++)
        {
            var p = Parents[b];
            var hasParent = p >= 0 && p < b;
            var map = Map[b];
            target[b] = Bone(b, map >= 0 && map < source.Length ? source[map] : default, hasParent ? target[p] : default, hasParent);
        }
    }

    private static Quaternion FromTo(Vector3 from, Vector3 to)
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
}
