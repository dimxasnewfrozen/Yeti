using System.Numerics;
using Raylib_cs;
using Yeti.Animation;
using RlMesh = Raylib_cs.Mesh;
using RlModel = Raylib_cs.Model;
using RlModelAnimation = Raylib_cs.ModelAnimation;
using RlTransform = Raylib_cs.Transform;

namespace Yeti.Graphics;

/// <summary>
/// Plays skeletal animation clips on the entity's <see cref="ModelRenderer"/>. Client only: servers don't animate.
/// </summary>
/// <remarks>
/// <para>Create it with a constructor or <c>new Animator { ... }</c>, which set the defaults; <c>default(Animator)</c>
/// has speed 0 and doesn't move.</para>
/// <para>Changing <see cref="Clip"/> (directly, in the editor or with <see cref="Animators.Play"/>) blends from the old
/// clip over <see cref="CrossFade"/> seconds. The pose is computed once per frame in <see cref="Phase.Update"/>
/// (at <see cref="SystemOrder.Late"/>) and skinned in the vertex shader (or on the CPU: <see cref="Animators.Skinning"/>),
/// so any number of entities can share one <see cref="Model"/>. Read bones with <see cref="Animators.TryGetBoneMatrix(Entity, string, out Matrix4x4)"/>.</para>
/// <para>Clips can carry named events (<see cref="AnimationEvent"/>, e.g. footsteps): see <see cref="Animators.Events"/>.</para>
/// </remarks>
public struct Animator : IComponent
{
    /// <summary>The clips, from <see cref="Models.LoadAnimations"/>; they must match the model's skeleton.</summary>
    public ModelAnimations Animations;

    /// <summary>The clip's name; null or empty plays the first clip.</summary>
    public string? Clip;

    /// <summary>Seconds into the clip. Advanced while <see cref="Playing"/>.</summary>
    public float Time;

    /// <summary>Playback speed; 1 is normal, negative plays backwards. Default 1.</summary>
    public float Speed;

    /// <summary>Wrap around at the end (default true); otherwise stop on the last frame and set <see cref="Finished"/>.</summary>
    public bool Loop;

    /// <summary>Whether time advances. Default true.</summary>
    public bool Playing;

    /// <summary>Set when a non-looping clip reached its end; cleared by <see cref="Animators.Play"/>.</summary>
    public bool Finished;

    /// <summary>Seconds to blend from the previous clip when <see cref="Clip"/> changes. Default 0.2; 0 snaps.</summary>
    public float CrossFade;

    /// <summary>Plays the first clip of <paramref name="animations"/>, looping.</summary>
    public Animator(ModelAnimations animations) : this(animations, null) { }

    /// <summary>Plays <paramref name="clip"/> of <paramref name="animations"/>, looping.</summary>
    public Animator(ModelAnimations animations, string? clip)
    {
        Animations = animations;
        Clip = clip;
        Speed = 1f;
        Loop = true;
        Playing = true;
        CrossFade = 0.2f;
    }

    /// <summary>An animator without clips yet; set <see cref="Animations"/>.</summary>
    public Animator() : this(default, null) { }
}

/// <summary>
/// One animated entity's skinning state. With GPU skinning (<see cref="SkinningMode.Gpu"/>) it holds only the pose and
/// the packed skin matrices; the entity draws the shared model. With CPU skinning it is an animated copy of the model:
/// its own mesh structs whose skinned meshes have their own position and normal arrays and GPU buffers, plus its own
/// pose and bone matrices; everything else (static vertex data, materials, skeleton) is shared with the source model.
/// </summary>
internal sealed unsafe class SkinInstance
{
    /// <summary>The entity incarnation that owns the instance. Ids are reused, so lookups compare the full handle.</summary>
    public Entity Owner;
    public long Stamp;
    public ModelAsset? Source;
    public SkinningMode Mode;
    public RlModel Model;
    public bool[] Owned = [];
    public string[] BoneNames = [];

    // Both paths: the bind pose, the current pose in model space (and a scratch pose for crossfades), each bone's
    // parent. GPU skinning: the skin matrices as bone texture rows, and where they are in this frame's bone texture
    // (-1: not there, draw the bind pose). CPU skinning: a one-keyframe raylib animation holding the pose to skin.
    public BonePose[] Bind = [], Pose = [], Scratch = [];
    public int[] Parents = [];
    public Vector4[] Rows = [];
    public int BoneOffset = -1;
    public RlModelAnimation PoseClip;

    /// <summary>Left/right bone pairs, built when a graph first mirrors.</summary>
    public int[]? Partners;

    /// <summary>The animation graph runtime, while an <see cref="AnimationGraphPlayer"/> drives the entity.</summary>
    public GraphState? Graph;

    /// <summary>The pose changed this frame and must be skinned.</summary>
    public bool Dirty;

    /// <summary>The pose was changed after sampling (IK): sample it again next frame even if the clock stood still.</summary>
    public bool Repose;

    /// <summary>
    /// The frame IK last changed <see cref="Pose"/> in, or 0 when the pose is as sampled (no IK on it). A pose IK'd in an
    /// earlier frame that wasn't sampled again since (no clips, an unknown clip, a graph not loaded yet) is restored
    /// from <see cref="Base"/> before IK runs on it again, so IK never stacks on its own result.
    /// </summary>
    public long IKFrame;

    /// <summary>The pose as sampled, before IK, saved when IK first changes it after a sample.</summary>
    public BonePose[] Base = [];

    /// <summary>Retargeting and root motion, while the entity has <see cref="AnimationRetarget"/> or <see cref="RootMotion"/>.</summary>
    public PoseSetup? Setup;

    /// <summary>The skeleton as headless data (<see cref="ISkeletonPoseSource"/>), built on first request.</summary>
    public SkeletonDefinition? Definition;

    /// <summary>Body drives (<see cref="SkeletonPoses"/>): the drive seen last, its weight, and each driven bone's last world matrix.</summary>
    public int DriveVersion;
    public float DriveWeight;
    public Matrix4x4[] DrivenWorld = [];
    public bool[] DrivenSet = [];

    private Dictionary<string, int>? _bones;

    public AnimationClipsAsset? Clips;
    public string? ClipName;
    public int ClipIndex = -1;

    public int PreviousIndex = -1;
    public float PreviousTime, FadeElapsed, FadeDuration;
    public float? PendingFade;

    public float LastFrame = float.NaN, LastPreviousFrame = float.NaN, LastBlend = float.NaN;
    public int LastIndex = -1, LastPreviousIndex = -1;
    public bool WarnedSkeleton;

    public bool IsValid => Source != null && (Mode == SkinningMode.Gpu ? Pose.Length > 0 : Model.Meshes != null);

    /// <summary>Sets up CPU skinning: copies the skinned meshes' positions and normals and gives them their own buffers.</summary>
    public void Build(ModelAsset source)
    {
        var src = source.Native;
        Source = source;
        Mode = SkinningMode.Cpu;
        Model = src;
        var boneCount = src.Skeleton.BoneCount;
        Model.Meshes = (RlMesh*)Raylib.MemAlloc((uint)(sizeof(RlMesh) * src.MeshCount));
        Owned = new bool[src.MeshCount];
        for (var i = 0; i < src.MeshCount; i++)
        {
            var mesh = src.Meshes[i];
            if (mesh.BoneWeights != null && mesh.BoneIndices != null && mesh.Vertices != null)
            {
                var bytes = (uint)(mesh.VertexCount * 3 * sizeof(float));
                var positions = (float*)Raylib.MemAlloc(bytes);
                Buffer.MemoryCopy(mesh.Vertices, positions, bytes, bytes);
                var normals = (float*)Raylib.MemAlloc(bytes);
                if (mesh.Normals != null) Buffer.MemoryCopy(mesh.Normals, normals, bytes, bytes);
                else new Span<byte>(normals, (int)bytes).Clear();
                mesh.AnimVertices = positions;
                mesh.AnimNormals = normals;
                mesh.VaoId = 0;
                mesh.VboId = null;
                // Dynamic: positions and normals are rewritten every animated frame (by raylib's UpdateModelAnimation until
                // S7c). The device owns the buffers; their data is the source mesh's, so the device uploads it.
                GpuInterop.UploadMesh(ref mesh, dynamic: true);
                Owned[i] = true;
            }
            Model.Meshes[i] = mesh;
        }
        Model.CurrentPose = (RlTransform*)Raylib.MemAlloc((uint)(sizeof(RlTransform) * Math.Max(boneCount, 1)));
        Model.BoneMatrices = (Matrix4x4*)Raylib.MemAlloc((uint)(sizeof(Matrix4x4) * Math.Max(boneCount, 1)));
        for (var b = 0; b < boneCount; b++)
        {
            Model.CurrentPose[b] = src.Skeleton.BindPose[b];
            Model.BoneMatrices[b] = Matrix4x4.Identity;
        }
        // The pose (sampled, blended and IK'd in managed code) reaches raylib's skinning as a one-keyframe clip.
        PoseClip = default;
        System.Runtime.CompilerServices.Unsafe.AsRef(in PoseClip.BoneCount) = boneCount; // readonly in the bindings
        System.Runtime.CompilerServices.Unsafe.AsRef(in PoseClip.KeyFrameCount) = 1;
        PoseClip.KeyframePoses = (RlTransform**)Raylib.MemAlloc((uint)sizeof(RlTransform*));
        PoseClip.KeyframePoses[0] = (RlTransform*)Raylib.MemAlloc((uint)(sizeof(RlTransform) * Math.Max(boneCount, 1)));
        InitSkeleton(src);
        ResetClips();
    }

    /// <summary>The bind pose, the pose, parents and names, shared by both skinning paths.</summary>
    private void InitSkeleton(RlModel src)
    {
        var boneCount = src.Skeleton.BoneCount;
        Bind = new BonePose[boneCount];
        new ReadOnlySpan<BonePose>(src.Skeleton.BindPose, boneCount).CopyTo(Bind);
        Pose = (BonePose[])Bind.Clone();
        Scratch = new BonePose[boneCount];
        Parents = new int[boneCount];
        BoneNames = new string[boneCount];
        for (var b = 0; b < boneCount; b++)
        {
            Parents[b] = src.Skeleton.Bones[b].Parent;
            BoneNames[b] = src.Skeleton.Bones[b].NameToString();
        }
        Partners = null;
        _bones = null;
        Dirty = Repose = false;
        IKFrame = 0;
        Setup = null;
        Definition = null;
        DrivenWorld = [];
        DrivenSet = [];
    }

    /// <summary>A bone's index by name (exact, then ignoring case), cached; -1 if missing.</summary>
    public int Bone(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        _bones ??= new Dictionary<string, int>(StringComparer.Ordinal);
        if (!_bones.TryGetValue(name, out var index)) _bones[name] = index = PoseMath.Find(BoneNames, name);
        return index;
    }

    /// <summary>Sets up GPU skinning: only the pose arrays; the entity draws the shared model's buffers.</summary>
    public void BuildGpu(ModelAsset source)
    {
        var src = source.Native;
        Source = source;
        Mode = SkinningMode.Gpu;
        Model = default;
        InitSkeleton(src);
        Rows = new Vector4[Bind.Length * SkinningMath.RowsPerBone];
        SkinningMath.IdentityRows(Rows);
        BoneOffset = -1;
        ResetClips();
    }

    private void ResetClips()
    {
        ClipName = null;
        ClipIndex = PreviousIndex = LastIndex = LastPreviousIndex = -1;
        LastFrame = LastPreviousFrame = LastBlend = float.NaN;
    }

    /// <summary>Frees what this instance owns (never the shared model data). Needs the GL context for CPU skinning.</summary>
    public void Free()
    {
        if (Model.Meshes != null)
        {
            for (var i = 0; i < Owned.Length; i++)
            {
                if (!Owned[i]) continue;
                // Let raylib free what UploadMesh allocated, so the VBO count always matches the native build's
                // MAX_MESH_VERTEX_BUFFERS (7, or more with GPU skinning). Only the buffers this instance owns are set;
                // every shared pointer stays null, which UnloadMesh skips.
                var mesh = Model.Meshes[i];
                var owned = default(RlMesh);
                owned.VaoId = mesh.VaoId;
                owned.VboId = mesh.VboId;
                owned.AnimVertices = mesh.AnimVertices;
                owned.AnimNormals = mesh.AnimNormals;
                GpuInterop.UnloadMesh(owned); // the device's buffers (after the frame), then the VAO and the owned arrays
            }
            Raylib.MemFree(Model.Meshes);
            Raylib.MemFree(Model.CurrentPose);
            Raylib.MemFree(Model.BoneMatrices);
        }
        if (PoseClip.KeyframePoses != null)
        {
            Raylib.MemFree(PoseClip.KeyframePoses[0]);
            Raylib.MemFree(PoseClip.KeyframePoses);
        }
        PoseClip = default;
        Model = default;
        Owned = [];
        Bind = Pose = Scratch = [];
        Rows = [];
        BoneOffset = -1;
        Source = null;
        Clips = null;
    }

    /// <summary>Bone <paramref name="bone"/>'s current pose in model space, including the model's root transform.</summary>
    public Matrix4x4 BoneLocal(int bone) => Pose[bone].ToMatrix() * Source!.Transform;
}
