using Yeti.Animation;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Transforms;
using RlMesh = Raylib_cs.Mesh;
using RlModel = Raylib_cs.Model;
using RlTransform = Raylib_cs.Transform;
using RlModelAnimation = Raylib_cs.ModelAnimation;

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
                Raylib.UploadMesh(&mesh, true); // dynamic: positions and normals are rewritten every animated frame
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
                Raylib.UnloadMesh(owned);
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

/// <summary>
/// Controls <see cref="Animator"/>s and reads their skeletons. A client-only resource added by
/// <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para>Bone matrices reflect the pose skinned this frame, which happens in <see cref="Phase.Update"/> at
/// <see cref="SystemOrder.Late"/>: read them after that (later in Update, or in PostUpdate) to attach things to bones.</para>
/// <para><b>Skinning</b> (<see cref="Skinning"/>). By default (<see cref="SkinningMode.Gpu"/>) the vertex shader skins:
/// animated entities share their model's GPU buffers (bone indices and weights are added to them once per model), and
/// each keeps only its pose, sampled and crossfaded on the CPU, and its skin matrices: 48 bytes per bone, written into
/// one bone texture uploaded once per frame (up to 262,144 bones a frame). Entities sharing a model, shader, material
/// uniforms and shadow receiving draw with one instanced call per mesh (see <see cref="Instancing"/>), in the lit pass and
/// every shadow pass. Up to <see cref="MaxGpuBones"/> bones (at most 256: raylib stores bone indices as bytes).</para>
/// <para>An entity falls back to CPU skinning (each keeps a skinned copy of the meshes, re-skinned and uploaded every
/// frame its pose changes: fine for dozens of characters, not thousands) when <see cref="Skinning"/> is
/// <see cref="SkinningMode.Cpu"/>, its skeleton has more than <see cref="MaxGpuBones"/> bones, the model file brought
/// its own shader, or its surface shader's own <c>.vert</c> doesn't call <c>yetiDeform</c> from
/// <c>yeti_vertex.glsl</c> (see <see cref="Lighting"/>). <see cref="GpuSkinnedCount"/> and <see cref="CpuSkinnedCount"/>
/// say how many took each path.</para>
/// <para><b>Events.</b> A clip can carry named events at a time in seconds or a normalized time (0..1 of its length).
/// They come from three sources, which all fire: <see cref="AddEvent"/> in code, the model's
/// <see cref="AnimationEventTable"/> file (<c>robot.anim.data.json</c> beside <c>robot.glb</c>, authored in the
/// editor) and glTF <c>animations[i].extras.events</c> (<c>[{ "name": "footstep", "time": 0.4 }]</c>, or
/// <c>"normalizedTime"</c>). Each step of the clip's playhead fires the events it crosses, exactly once per crossing
/// (see <see cref="Events"/> for the rules), into <see cref="Events"/> and to scripts.</para>
/// </remarks>
public sealed partial class Animators : ISkeletonPoseSource
{
    private readonly Models _models;
    private readonly Dictionary<int, SkinInstance> _byEntity = new();
    private readonly List<SkinInstance> _instances = [];
    private readonly Dictionary<int, List<(string Clip, ClipEventDef Event)>> _codeEvents = new();
    private readonly List<int> _hits = [];
    private AnimationEvent[] _events = new AnimationEvent[16];
    private int _eventCount, _eventsVersion, _maxEvents = 64, _maxGpuBones = SkinningPolicy.MaxBones;
    private long _frame;
    private float _frameDelta;

    internal Animators(Models models) => _models = models;

    /// <summary>The GPU skinning backend; null (tests, or no 3D renderer) skins on the CPU.</summary>
    internal GpuSkinning? Gpu { get; set; }

    /// <summary>
    /// How animated models are skinned: <see cref="SkinningMode.Gpu"/> (the default) in the vertex shader, or
    /// <see cref="SkinningMode.Cpu"/> on the CPU for every entity. Entities GPU skinning can't handle use the CPU anyway
    /// (see the remarks). Can change at any time; switching rebuilds each entity's skinning state on its next frame.
    /// </summary>
    public SkinningMode Skinning { get; set; } = SkinningMode.Gpu;

    /// <summary>
    /// The most bones a skeleton may have for GPU skinning, 1..256 (raylib's bone indices are bytes). Bigger skeletons
    /// skin on the CPU. Defaults to 256.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 1..256.</exception>
    public int MaxGpuBones
    {
        get => _maxGpuBones;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, SkinningPolicy.MaxBones);
            _maxGpuBones = value;
        }
    }

    /// <summary>How many animated entities the last update skinned on the GPU.</summary>
    public int GpuSkinnedCount { get; private set; }

    /// <summary>How many animated entities the last update skinned on the CPU.</summary>
    public int CpuSkinnedCount { get; private set; }

    internal ILogger? Log { get; set; }

    /// <summary>Where events go besides <see cref="Events"/>; found by the system when the app has scripts.</summary>
    internal Scripting.ScriptRunner? Scripts { get; set; }

    /// <summary>
    /// The animation events fired by the last animation update (this frame's, from <see cref="Phase.Update"/> at
    /// <see cref="SystemOrder.Late"/> on): read them later in Update, or in PostUpdate. The buffer is reused; copy what
    /// you keep. Scripts on the entity receive each one as well, through <c>IScriptHandler&lt;AnimationEvent&gt;</c>
    /// (<see cref="Scripting.ScriptRunner.Raise{TEvent}"/>), after every animator has stepped.
    /// </summary>
    /// <remarks>
    /// <para><b>When an event fires.</b> Each frame the playhead moves from <see cref="Animator.Time"/> by
    /// delta × <see cref="Animator.Speed"/>, and every event in that span fires once, in the order crossed. The span is
    /// half-open: an event at the starting time fires (playing a clip from 0 fires its event at 0 at once), one at the
    /// ending time fires next frame. Backwards playback crosses events backwards.</para>
    /// <list type="bullet">
    /// <item><b>Loops:</b> a frame that wraps fires the rest of the pass, then the start of the next. Events at 0 and at
    /// the clip's end are the same instant on a loop and fire together at each wrap; but an event at the end (normalized
    /// time 1, or the duration) fires only when playback actually arrives there, never on the first frame of a play from
    /// 0. Each event fires exactly once per pass at any frame rate: the span ends are the stored times themselves.</item>
    /// <item><b>Zero-length clips</b> fire all their events on the one frame that plays them.</item>
    /// <item><b>Fast playback:</b> a frame longer than the clip fires each event once per pass covered, up to
    /// <see cref="MaxEventsPerAnimator"/> per animator per frame.</item>
    /// <item><b>One-shot clips</b> fire events exactly at their end on the frame they finish, then stop.</item>
    /// <item><b>Crossfades:</b> only the target clip (<see cref="Animator.Clip"/>) fires. The outgoing clip goes silent
    /// the moment the clip changes, even while it is still blended in.</item>
    /// <item><b>Setting <see cref="Animator.Time"/></b> (scrubbing, <see cref="Play"/>) jumps without firing what it
    /// skipped; playback from the new time fires as usual. A paused animator fires nothing.</item>
    /// </list>
    /// </remarks>
    public ReadOnlySpan<AnimationEvent> Events => _events.AsSpan(0, _eventCount);

    /// <summary>The most events one animator fires in one frame (very fast playback). Defaults to 64.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 1.</exception>
    public int MaxEventsPerAnimator
    {
        get => _maxEvents;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxEvents = value;
        }
    }

    /// <summary>
    /// Adds an event named <paramref name="name"/> to clip <paramref name="clip"/> of <paramref name="animations"/>, at
    /// <paramref name="time"/> seconds, or at that fraction of the clip's length when <paramref name="normalized"/>
    /// (0.25 is a quarter of the way). Times are clamped to the clip. Applies to every animator playing those clips, and
    /// survives hot reloads; the clips need not be loaded yet.
    /// </summary>
    /// <exception cref="ArgumentException">The handle is invalid, or the clip or event name is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="time"/> is not finite.</exception>
    public void AddEvent(ModelAnimations animations, string clip, string name, float time, bool normalized = false)
    {
        if (!animations.IsValid) throw new ArgumentException("Invalid animations handle.", nameof(animations));
        ArgumentException.ThrowIfNullOrEmpty(clip);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!float.IsFinite(time)) throw new ArgumentOutOfRangeException(nameof(time), time, "The time must be finite.");
        if (!_codeEvents.TryGetValue(animations.Id, out var list)) _codeEvents[animations.Id] = list = [];
        list.Add((clip, new ClipEventDef(name, time, normalized)));
        _eventsVersion++;
    }

    /// <summary>
    /// Removes events added with <see cref="AddEvent"/> for <paramref name="animations"/>: all of them, or only those of
    /// <paramref name="clip"/> and/or named <paramref name="name"/> (exact names). Events from files stay. Returns how many.
    /// </summary>
    public int RemoveEvents(ModelAnimations animations, string? clip = null, string? name = null)
    {
        if (!_codeEvents.TryGetValue(animations.Id, out var list)) return 0;
        var removed = list.RemoveAll(e => (clip == null || string.Equals(e.Clip, clip, StringComparison.Ordinal))
                                          && (name == null || string.Equals(e.Event.Name, name, StringComparison.Ordinal)));
        if (removed > 0) _eventsVersion++;
        return removed;
    }

    /// <summary>
    /// Plays <paramref name="clip"/> from its start, blending from the current clip over <paramref name="crossFade"/>
    /// seconds (default: the animator's <see cref="Animator.CrossFade"/>). Does nothing without an <see cref="Animator"/>.
    /// </summary>
    public void Play(Entity entity, string clip, float? crossFade = null)
    {
        if (!entity.IsAlive || !entity.Has<Animator>()) return;
        ref var animator = ref entity.Get<Animator>();
        animator.Clip = clip;
        animator.Time = animator.Speed < 0 && _models.TryGetAnimations(animator.Animations.Id, out var clips) && clips.Find(clip) is var i and >= 0
            ? clips.Duration(i) : 0f;
        animator.Playing = true;
        animator.Finished = false;
        if (crossFade.HasValue && _byEntity.TryGetValue(entity.Id, out var instance) && instance.Owner == entity)
            instance.PendingFade = crossFade.Value;
    }

    /// <summary>The number of bones of the entity's animated model; 0 before it has been posed.</summary>
    public int BoneCount(Entity entity) => TryGetInstance(entity, out var instance) ? instance.BoneNames.Length : 0;

    /// <summary>The index of the bone named <paramref name="bone"/> (exact match first, then ignoring case), or -1.</summary>
    public int FindBone(Entity entity, string bone)
    {
        if (!TryGetInstance(entity, out var instance)) return -1;
        var names = instance.BoneNames;
        for (var i = 0; i < names.Length; i++)
            if (string.Equals(names[i], bone, StringComparison.Ordinal)) return i;
        for (var i = 0; i < names.Length; i++)
            if (string.Equals(names[i], bone, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>The parent of bone <paramref name="index"/>, or -1 for a root or an unknown bone (the editor's bone tree).</summary>
    internal int BoneParent(Entity entity, int index) =>
        TryGetInstance(entity, out var instance) && (uint)index < (uint)instance.Parents.Length ? instance.Parents[index] : -1;

    /// <summary>The name of bone <paramref name="index"/>, or null.</summary>
    public string? BoneName(Entity entity, int index) =>
        TryGetInstance(entity, out var instance) && (uint)index < (uint)instance.BoneNames.Length ? instance.BoneNames[index] : null;

    /// <summary>
    /// The bone's current transform relative to the entity (model space, including the model file's root transform),
    /// in System.Numerics order. Use it for a child entity's local transform, e.g. a sword parented to the character.
    /// </summary>
    public bool TryGetBoneLocalMatrix(Entity entity, int bone, out Matrix4x4 matrix)
    {
        matrix = Matrix4x4.Identity;
        if (!TryGetInstance(entity, out var instance) || (uint)bone >= (uint)instance.BoneNames.Length) return false;
        matrix = instance.BoneLocal(bone);
        return true;
    }

    /// <inheritdoc cref="TryGetBoneLocalMatrix(Entity, int, out Matrix4x4)"/>
    public bool TryGetBoneLocalMatrix(Entity entity, string bone, out Matrix4x4 matrix) =>
        TryGetBoneLocalMatrix(entity, FindBone(entity, bone), out matrix);

    /// <summary>
    /// The bone's current world transform: <see cref="TryGetBoneLocalMatrix(Entity, int, out Matrix4x4)"/> times the
    /// entity's <see cref="WorldMatrix"/> (the simulation state; the drawn character uses its interpolated
    /// <see cref="RenderMatrix"/>, so prefer parenting to the character for visuals).
    /// </summary>
    public bool TryGetBoneMatrix(Entity entity, int bone, out Matrix4x4 matrix)
    {
        if (!TryGetBoneLocalMatrix(entity, bone, out matrix)) return false;
        if (entity.TryGet<WorldMatrix>(out var world)) matrix *= world.Value;
        return true;
    }

    /// <inheritdoc cref="TryGetBoneMatrix(Entity, int, out Matrix4x4)"/>
    public bool TryGetBoneMatrix(Entity entity, string bone, out Matrix4x4 matrix) =>
        TryGetBoneMatrix(entity, FindBone(entity, bone), out matrix);

    private bool TryGetInstance(Entity entity, out SkinInstance instance)
    {
        instance = null!;
        return entity.IsAlive && _byEntity.TryGetValue(entity.Id, out instance!) && instance.Owner == entity && instance.IsValid
            && entity.Has<Animator>();
    }

    /// <summary>
    /// The entity's posed copy, if it has a current one, for drawing. Compares the full entity handle, not just the id:
    /// an entity created this frame with a deleted one's id (before <see cref="Update"/> replaced the old instance)
    /// must not draw the dead entity's pose.
    /// </summary>
    internal SkinInstance? Find(Entity entity, ModelAsset source) =>
        _byEntity.TryGetValue(entity.Id, out var instance) && Matches(instance, entity, source) ? instance : null;

    /// <summary>Whether <paramref name="instance"/> is <paramref name="entity"/>'s current, drawable pose of <paramref name="source"/>.</summary>
    internal static bool Matches(SkinInstance instance, Entity entity, ModelAsset source) =>
        instance.Owner == entity && instance.IsValid && ReferenceEquals(instance.Source, source);

    /// <summary>The instance's first bone in the current bone texture, or -1 (not GPU skinned, or no room: bind pose).</summary>
    internal int GpuOffset(SkinInstance instance) =>
        instance.Mode == SkinningMode.Gpu && instance.Stamp == _frame && Gpu != null && Gpu.Frame == _frame ? instance.BoneOffset : -1;

    /// <summary>Which path an entity drawing <paramref name="model"/> with <paramref name="shader"/> takes this frame.</summary>
    private SkinningMode ChooseMode(ModelAsset model, Shader shader)
    {
        if (Skinning == SkinningMode.Cpu || Gpu == null) return SkinningMode.Cpu;
        GpuSkinning.EnsureBoneAttributes(model); // once per model
        var bones = model.Native.Skeleton.BoneCount;
        if (bones > _maxGpuBones || !model.Bones.Any || model.Bones.OwnShaders) return SkinningMode.Cpu;
        return SkinningPolicy.Choose(Skinning, bones, _maxGpuBones, model.Bones.Any, Gpu.Lit.CanSkin(shader));
    }

    // ---------------------------------------------------------------- per frame

    /// <summary>
    /// The animation half of a frame (<see cref="Phase.Update"/>, after gameplay): steps every animator and graph, samples
    /// the poses that changed and raises this frame's animation events. <see cref="Finish"/> applies IK and skins.
    /// </summary>
    internal unsafe void Update(Query<Animator, ModelRenderer> query, float dt)
    {
        _frameDelta = dt;
        BeginFrame();
        BeginEvents();
        foreach (var chunk in query.Chunks)
        {
            var animators = chunk.Span1;
            var renderers = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                var id = entity.Id;
                if (!_models.TryGet(renderers[i].Model.Id, out var model) || model.Native.Skeleton.BoneCount == 0 || model.Native.BoneMatrices == null)
                    continue; // not loaded yet or not skinned: drawn by the shared model; any old instance is swept below
                if (_byEntity.TryGetValue(id, out var instance) && instance.Owner != entity)
                {
                    // A deleted entity's id was reused: start fresh instead of inheriting its clip, crossfade and pose.
                    instance.Free();
                    var fresh = new SkinInstance { Owner = entity };
                    _byEntity[id] = fresh;
                    _instances[_instances.IndexOf(instance)] = fresh;
                    instance = fresh;
                }
                else if (instance == null)
                {
                    instance = new SkinInstance { Owner = entity };
                    _byEntity.Add(id, instance);
                    _instances.Add(instance);
                }
                var mode = ChooseMode(model, renderers[i].Shader);
                if (!ReferenceEquals(instance.Source, model) || instance.Mode != mode)
                {
                    instance.Free(); // the model was hot-reloaded, the skinning path changed (or first use): rebuild
                    if (mode == SkinningMode.Gpu) instance.BuildGpu(model);
                    else instance.Build(model);
                }
                PoseInstance(instance, entity, ref animators[i], dt);
            }
        }
        RaiseEvents();
    }

    /// <summary>
    /// The skinning half of a frame (<see cref="Phase.PostUpdate"/>, after transform propagation): applies IK against
    /// the render matrices the models are drawn with, skins what changed and drops instances not animated this frame.
    /// </summary>
    internal unsafe void Finish(Query<TwoBoneIK>? twoBone = null, Query<LookAtIK>? lookAt = null)
    {
        Gpu?.Begin();
        if (Poses is { DrivenCount: > 0 } poses) ApplyDrives(poses);
        ApplyIK(twoBone, lookAt);

        // Skin what changed; every GPU-skinned entity takes its place in this frame's bone texture.
        int gpu = 0, cpu = 0;
        foreach (var instance in _instances)
        {
            if (instance.Stamp != _frame || !instance.IsValid) continue;
            DropStaleIK(instance);
            Skin(instance);
            if (instance.Mode == SkinningMode.Gpu) gpu++;
            else cpu++;
        }
        Gpu?.Upload(_frame);
        GpuSkinnedCount = gpu;
        CpuSkinnedCount = cpu;

        for (var i = _instances.Count - 1; i >= 0; i--)
        {
            var instance = _instances[i];
            if (instance.Stamp == _frame) continue;
            instance.Free();
            _byEntity.Remove(instance.Owner.Id);
            _instances[i] = _instances[^1];
            _instances.RemoveAt(_instances.Count - 1);
        }
    }

    /// <summary>Starts a frame: instances not posed by <see cref="PoseInstance"/> after this are swept at the end of it.</summary>
    internal void BeginFrame(float dt = 0f)
    {
        _frame++;
        if (dt > 0) _frameDelta = dt;
    }

    /// <summary>Stamps <paramref name="instance"/> as live this frame and animates it (samples its pose if it changed).</summary>
    internal void PoseInstance(SkinInstance instance, Entity entity, ref Animator animator, float dt)
    {
        instance.Stamp = _frame;
        RefreshSetup(instance, entity, entity.Has<ModelRenderer>() ? entity.Get<ModelRenderer>().Model.Id : 0, animator.Animations.Id);
        Animate(instance, entity, ref animator, dt);
        PublishRootMotion(instance, entity);
    }

    /// <summary>Tracks an instance built outside <see cref="Update"/> (tests).</summary>
    internal void Track(SkinInstance instance)
    {
        _byEntity[instance.Owner.Id] = instance;
        if (!_instances.Contains(instance)) _instances.Add(instance);
    }

    /// <summary>
    /// Before IK changes <paramref name="instance"/>'s pose this frame: if an earlier frame's IK is still on it (it wasn't
    /// sampled since), put back the sampled pose; otherwise save the sampled pose. Either way IK starts from the animation.
    /// </summary>
    private void BeginIK(SkinInstance instance)
    {
        if (instance.IKFrame == _frame) return; // another goal already touched it this frame: stack on that
        if (instance.IKFrame != 0 && instance.Base.Length == instance.Pose.Length)
        {
            instance.Base.AsSpan().CopyTo(instance.Pose);
            instance.Dirty = true;
        }
        else
        {
            if (instance.Base.Length != instance.Pose.Length) instance.Base = new BonePose[instance.Pose.Length]; // once per skeleton
            instance.Pose.AsSpan().CopyTo(instance.Base);
        }
        instance.IKFrame = _frame;
    }

    /// <summary>An earlier frame's IK still on an unsampled pose whose goals didn't run this frame (removed, weight 0): undo it.</summary>
    private void DropStaleIK(SkinInstance instance)
    {
        if (instance.IKFrame == 0 || instance.IKFrame == _frame) return;
        if (instance.Base.Length == instance.Pose.Length) instance.Base.AsSpan().CopyTo(instance.Pose);
        instance.IKFrame = 0;
        instance.Dirty = true;
    }

    private unsafe void Skin(SkinInstance instance)
    {
        if (instance.Mode == SkinningMode.Gpu)
        {
            if (instance.Dirty) SkinningMath.SkinRows(instance.Bind, instance.Pose, instance.Rows);
            instance.BoneOffset = Gpu?.Add(instance.Rows) ?? -1; // no bone texture (tests): drawn in the bind pose
        }
        else if (instance.Dirty && instance.PoseClip.KeyframePoses != null)
        {
            // raylib skins the meshes from a one-keyframe clip that is the pose (the layouts match: BonePose).
            instance.Pose.AsSpan().CopyTo(new Span<BonePose>(instance.PoseClip.KeyframePoses[0], instance.Pose.Length));
            Raylib.UpdateModelAnimation(instance.Model, instance.PoseClip, 0f);
        }
        instance.Dirty = false;
    }

    private void Animate(SkinInstance instance, Entity entity, ref Animator animator, float dt)
    {
        if (!_models.TryGetAnimations(animator.Animations.Id, out var clips)) return;
        if (entity.Has<AnimationGraphPlayer>())
        {
            AnimateGraph(instance, entity, ref animator, ref entity.Get<AnimationGraphPlayer>(), clips, dt);
            return;
        }
        if (instance.Graph != null)
        {
            // The graph was removed: the animator's own clip takes over, without a crossfade.
            instance.Graph = null;
            instance.Clips = null;
            instance.ClipIndex = instance.PreviousIndex = -1;
            instance.LastIndex = -1;
        }
        if (!Step(instance, entity, ref animator, clips, dt, out var current, out var frame, out var previous, out var previousFrame, out var blend))
            return;

        // Sample only when the pose changed (a paused or finished clip costs nothing), or IK changed it last frame.
        if (!instance.Repose && current == instance.LastIndex && frame == instance.LastFrame && previous == instance.LastPreviousIndex
            && (previous < 0 || previousFrame == instance.LastPreviousFrame && blend == instance.LastBlend))
            return;
        var setup = instance.Setup;
        if (!ClipSampling.Sample(clips, current, frame / AnimationClipsAsset.FramesPerSecond, instance.Pose, setup)) instance.Bind.AsSpan().CopyTo(instance.Pose);
        else if (setup is { RootBone: >= 0 }) ClipSampling.Strip(instance.Pose, clips, current, setup);
        if (previous >= 0 && ClipSampling.Sample(clips, previous, previousFrame / AnimationClipsAsset.FramesPerSecond, instance.Scratch, setup))
        {
            if (setup is { RootBone: >= 0 }) ClipSampling.Strip(instance.Scratch, clips, previous, setup);
            PoseMath.BlendParentRelative(instance.Scratch, instance.Pose, blend, instance.Parents, _runner.PoolFor(instance.Pose.Length));
            (instance.Pose, instance.Scratch) = (instance.Scratch, instance.Pose);
        }
        instance.LastIndex = current;
        instance.LastFrame = frame;
        instance.LastPreviousIndex = previous;
        instance.LastPreviousFrame = previousFrame;
        instance.LastBlend = blend;
        instance.Dirty = true;
        instance.Repose = false;
        instance.IKFrame = 0; // freshly sampled: no IK on it
    }

    /// <summary>
    /// The clock side of one animator's frame, without raylib: resolves the clip (starting a crossfade when it changed),
    /// advances time and the fade, and collects the events crossed into <see cref="Events"/>. False when no clip plays.
    /// Outputs the keyframes to sample and the blend weight of <paramref name="current"/> over <paramref name="previous"/>.
    /// </summary>
    internal bool Step(SkinInstance instance, Entity entity, ref Animator animator, AnimationClipsAsset clips, float dt,
        out int current, out float frame, out int previous, out float previousFrame, out float blend)
    {
        frame = previousFrame = 0f;
        blend = 1f;
        previous = -1;

        // Resolve the clip when its name or the clip set (hot reload) changes; a new clip starts a crossfade.
        if (!ReferenceEquals(clips, instance.Clips) || !string.Equals(animator.Clip, instance.ClipName, StringComparison.Ordinal))
        {
            var index = clips.Find(animator.Clip);
            var bones = instance.Setup?.Retarget?.SourceBones ?? instance.BoneNames.Length;
            if (index >= 0 && clips.BoneCounts[index] != bones)
            {
                if (!instance.WarnedSkeleton)
                    Log?.LogWarning("Animation clip '{Clip}' has {ClipBones} bones but the model has {ModelBones}; it can't play on it.",
                        clips.Names[index], clips.BoneCounts[index], bones);
                instance.WarnedSkeleton = true;
                index = -1;
            }
            var fade = instance.PendingFade ?? animator.CrossFade;
            if (AnimatorTiming.StartsCrossFade(ReferenceEquals(clips, instance.Clips), instance.ClipIndex, index, fade))
            {
                instance.PreviousIndex = instance.ClipIndex;
                instance.PreviousTime = float.IsNaN(instance.LastFrame) ? 0f : instance.LastFrame / AnimationClipsAsset.FramesPerSecond;
                instance.FadeElapsed = 0;
                instance.FadeDuration = fade;
            }
            else
            {
                instance.PreviousIndex = -1;
            }
            instance.PendingFade = null;
            instance.Clips = clips;
            instance.ClipName = animator.Clip;
            instance.ClipIndex = index;
        }
        current = instance.ClipIndex;
        if (instance.Setup is { } rootSetup) rootSetup.HasDelta = false;
        if (current < 0 || current >= clips.Count) return false;

        // Advance, collecting the events the playhead crosses (only the target clip's: see Events).
        var duration = clips.Duration(current);
        var start = animator.Time;
        var delta = animator.Playing ? dt * animator.Speed : 0f;
        var time = AnimatorTiming.Advance(ref animator, duration, dt);
        frame = time * AnimationClipsAsset.FramesPerSecond;
        if (delta != 0) CollectEvents(instance, entity, animator.Animations.Id, clips, current, start, animator.Time, delta, duration, animator.Loop);

        previous = instance.PreviousIndex;
        var root = instance.Setup is { RootBone: >= 0 } s ? s : null;
        var currentDelta = root != null && delta != 0
            ? ClipSampling.Delta(clips, current, start, Unwrap(start, animator.Time, delta, duration, animator.Loop), animator.Loop, root)
            : RootDelta.Zero;
        var previousDelta = RootDelta.Zero;
        if (previous >= 0 && previous < clips.Count)
        {
            var previousStart = instance.PreviousTime;
            var previousDuration = clips.Duration(previous);
            blend = AnimatorTiming.AdvanceCrossFade(ref instance.FadeElapsed, instance.FadeDuration, ref instance.PreviousTime,
                previousDuration, dt, animator.Speed);
            if (root != null && dt * animator.Speed != 0)
                previousDelta = ClipSampling.Delta(clips, previous, previousStart,
                    Unwrap(previousStart, instance.PreviousTime, dt * animator.Speed, previousDuration, true), true, root);
            previousFrame = instance.PreviousTime * AnimationClipsAsset.FramesPerSecond;
            if (blend >= 1f) instance.PreviousIndex = previous = -1;
        }
        else
        {
            previous = instance.PreviousIndex = -1;
        }
        if (root != null)
        {
            // Across a crossfade the motion blends like the pose: the outgoing clip's by (1 - blend), the new one's by blend.
            root.Delta = previousDelta * (1f - blend) + currentDelta * blend;
            root.HasDelta = true;
        }
        return true;
    }

    /// <summary>
    /// The stored end time <paramref name="end"/> of a step from <paramref name="start"/> by <paramref name="delta"/>,
    /// unwrapped by whole passes on a loop (as the event rules do), so a step across the loop point measures forward.
    /// </summary>
    internal static double Unwrap(double start, double end, double delta, double duration, bool loop) =>
        loop && duration > 0 ? end + Math.Round((start + delta - end) / duration) * duration : end;

    private void CollectEvents(SkinInstance instance, Entity entity, int animationsId, AnimationClipsAsset clips, int clip, float start,
        float end, float delta, float duration, bool loop)
    {
        _ = instance;
        var (times, names) = ClipEvents(animationsId, clips, clip);
        if (times.Length == 0) return;
        _hits.Clear();
        EventTiming.Collect(times, start, end, delta, duration, loop, _maxEvents, _hits);
        AddHits(entity, clips.Names[clip], times, names);
    }

    private void AddHits(Entity entity, string clip, float[] times, string[] names)
    {
        if (_hits.Count == 0) return;
        if (_eventCount + _hits.Count > _events.Length) Array.Resize(ref _events, Math.Max(_events.Length * 2, _eventCount + _hits.Count));
        foreach (var hit in _hits)
            _events[_eventCount++] = new AnimationEvent(entity, names[hit], clip, times[hit]);
    }

    /// <summary>
    /// A clip's events from files and code, in sorted seconds, cached on the clip set until it or the code events change
    /// (allocates only then).
    /// </summary>
    private (float[] Times, string[] Names) ClipEvents(int animationsId, AnimationClipsAsset clips, int clip)
    {
        if (clips.EventsVersion != _eventsVersion || clips.EventTimes.Length != clips.Count)
        {
            clips.EventTimes = new float[clips.Count][];
            clips.EventNames = new string[clips.Count][];
            clips.EventsVersion = _eventsVersion;
        }
        if (clips.EventTimes[clip] is { } cached) return (cached, clips.EventNames[clip]!);
        var duration = clips.Duration(clip);
        var file = clip < clips.FileEvents.Length ? clips.FileEvents[clip] : [];
        var code = _codeEvents.GetValueOrDefault(animationsId);
        var count = file.Length;
        if (code != null)
            foreach (var (c, _) in code)
                if (clips.Find(c) == clip) count++;
        float[] times = count == 0 ? [] : new float[count];
        string[] names = count == 0 ? [] : new string[count];
        var n = 0;
        foreach (var e in file) Put(e);
        if (code != null)
            foreach (var (c, e) in code)
                if (clips.Find(c) == clip) Put(e);
        EventTiming.Sort(times, names);
        clips.EventTimes[clip] = times;
        clips.EventNames[clip] = names;
        return (times, names);

        void Put(ClipEventDef e)
        {
            var t = e.Normalized ? e.Time * duration : e.Time;
            times[n] = Math.Clamp(float.IsFinite(t) ? t : 0f, 0f, Math.Max(duration, 0f));
            names[n++] = e.Name;
        }
    }

    /// <summary>Empties <see cref="Events"/> for a new frame.</summary>
    internal void BeginEvents() => _eventCount = 0;

    /// <summary>Hands this frame's events to the scripts of their entities (after the query loop: scripts may change the world).</summary>
    internal void RaiseEvents()
    {
        if (_eventCount == 0 || Scripts is not { Running: true } runner || runner.EntityCount == 0) return;
        for (var i = 0; i < _eventCount; i++)
            if (_events[i].Entity.IsAlive) runner.Raise(_events[i].Entity, in _events[i]);
    }

    /// <summary>Frees every instance. Called at shutdown, before models unload and the window closes.</summary>
    internal void UnloadAll()
    {
        foreach (var instance in _instances) instance.Free();
        _instances.Clear();
        _byEntity.Clear();
        Gpu?.Unload();
    }
}

/// <summary>Advances every <see cref="Animator"/> with a <see cref="ModelRenderer"/> and samples its pose (Update).</summary>
internal sealed class AnimatorSystem(Animators animators) : QuerySystem<Animator, ModelRenderer>
{
    protected override void OnAttach()
    {
        animators.Log = App.Log;
        animators.Scripts = App.Resources.TryGet<Scripting.ScriptRunner>(out var scripts) ? scripts : null;
        animators.Data = App.Resources.TryGet<Assets.DataAssets>(out var data) ? data : null;
    }

    protected override void OnUpdate() => animators.Update(Query, Delta);
}

/// <summary>
/// Hands this frame's animation events to <see cref="Combat.Hitboxes.HandleAnimationEvent"/> (<c>hitbox_on:sword</c>
/// activates the character's hitbox named <c>sword</c>), when the app has <see cref="Combat.CombatPlugin"/>. Update, just
/// after the animators fired the events.
/// </summary>
internal sealed class AnimationHitboxSystem(Animators animators, Resources resources) : GameSystem
{
    private Combat.Hitboxes? _hitboxes;

    protected override void OnUpdate()
    {
        var events = animators.Events;
        if (events.IsEmpty) return;
        if (_hitboxes == null && !resources.TryGet(out _hitboxes)) return;
        foreach (ref readonly var e in events)
            if (e.Entity.IsAlive) _hitboxes!.HandleAnimationEvent(e.Entity, e.Name);
    }
}

/// <summary>
/// Applies IK and skins the poses <see cref="AnimatorSystem"/> sampled (PostUpdate, after transform propagation, so IK
/// works in the interpolated render space the models are drawn in).
/// </summary>
internal sealed class AnimatorSkinSystem(Animators animators) : GameSystem
{
    private Query<TwoBoneIK> _twoBone = null!;
    private Query<LookAtIK> _lookAt = null!;

    protected override void OnAttach()
    {
        _twoBone = World.Query<TwoBoneIK>();
        _lookAt = World.Query<LookAtIK>();
    }

    protected override void OnUpdate() => animators.Finish(_twoBone, _lookAt);
}

/// <summary>
/// Gathers and draws <see cref="ModelRenderer"/>s that have an <see cref="Animator"/>. GPU-skinned entities draw the
/// shared model with the skinned shader variants, batched into one instanced draw per mesh when they share a model,
/// shader, uniforms and shadow receiving; CPU-skinned ones draw their own posed meshes; either draws the shared model in
/// its bind pose until its first pose exists. <see cref="ModelRendererKind"/> skips them.
/// </summary>
internal sealed class AnimatedModelKind : RenderableKind3D<AnimatedModelKind.Item>
{
    /// <summary>Animated limbs leave the bind pose's bounds; cull with a looser sphere.</summary>
    private const float BoundsSlack = 1.5f;

    internal struct Item
    {
        public Matrix4x4 Transform;
        public int Model;
        public Color Tint;
        public bool ReceiveShadows;
        public Shader Shader;
        public MaterialUniforms Uniforms;

        /// <summary>The entity's first bone in this frame's bone texture (GPU skinned), else -1.</summary>
        public int BoneOffset;

        /// <summary>The CPU-skinned copy to draw, if any.</summary>
        public SkinInstance? Cpu;
    }

    private Models _models = null!;
    private Animators _animators = null!;
    private LitShader _shader = null!;
    private GpuSkinning? _gpu;
    private Query<RenderMatrix, ModelRenderer, Animator> _plain = null!;
    private Query<RenderMatrix, ModelRenderer, Animator, DrawOrder> _ordered = null!;
    private InstanceData[] _instances = new InstanceData[256];

    public override void Attach(App app, LitShader shader)
    {
        _models = app.Resources.Get<Models>();
        _animators = app.Resources.Get<Animators>();
        _shader = shader;
        _gpu = _animators.Gpu;
        _plain = app.World.Query<RenderMatrix, ModelRenderer, Animator>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, ModelRenderer, Animator, DrawOrder>();
    }

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], chunk.Entities[i], 0);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2; var os = chunk.Span4;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], chunk.Entities[i], os[i].Layer);
        }
    }

    private void Add(RenderQueue3D queue, in Matrix4x4 m, in ModelRenderer r, Entity entity, int layer)
    {
        var id = r.Model.Id;
        if (r.Tint.A == 0 || !_models.TryGet(id, out var model)) return;
        var bounds = model.Bounds;
        var instance = _animators.Find(entity, model);
        var offset = instance != null ? _animators.GpuOffset(instance) : -1;
        var payload = AddPayload(new Item
        {
            Transform = Matrix4x4.Transpose(model.Transform * m), Model = id, Tint = r.Tint, ReceiveShadows = r.ReceiveShadows,
            Shader = r.Shader, Uniforms = r.Uniforms, BoneOffset = offset,
            Cpu = instance is { Mode: SkinningMode.Cpu } ? instance : null,
        });
        // GPU-skinned entities of one model and shader sort next to each other, so they batch.
        var batch = ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((offset >= 0 ? 0UL : 1UL) << 55)
                    | ((ulong)((uint)r.Shader.Id & 0x7F) << 48) | ((ulong)((uint)id & 0xFFFFF) << 16);
        queue.Add(Id, payload, layer, batch, r.IsTransparent,
            Vector3.Transform(bounds.Center, m), bounds.Radius * BoundsSlack * RenderQueue3D.MaxScale(m), r.CastShadows);
    }

    public override void Draw(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, false);

    /// <summary>The shadow passes: GPU-skinned entities with the skinned depth variants, CPU-skinned ones with their posed meshes.</summary>
    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, Raylib_cs.Material depth) => DrawRun(run, true);

    private unsafe void DrawRun(ReadOnlySpan<RenderItem3D> run, bool depth)
    {
        var payloads = Payloads;
        var instancing = _shader.Instancing;
        var bound = false;
        for (var i = 0; i < run.Length;)
        {
            ref readonly var p = ref payloads[run[i].Payload];
            if (!_models.TryGet(p.Model, out var asset))
            {
                i++;
                continue;
            }
            if (p.BoneOffset < 0)
            {
                var meshes = p.Cpu is { IsValid: true } cpu && ReferenceEquals(cpu.Source, asset) ? cpu.Model.Meshes : asset.Native.Meshes;
                if (depth) ModelRendererKind.DrawModelDepth(_shader, asset.Native, meshes, p.Transform, p.Shader, p.Uniforms);
                else ModelRendererKind.DrawModel(_shader, asset.Native, meshes, p.Transform, p.Tint, p.ReceiveShadows, p.Shader, p.Uniforms);
                i++;
                continue;
            }
            if (!bound && _gpu != null)
            {
                _gpu.Bind(true);
                bound = true;
            }
            var end = instancing.Enabled ? BatchEnd(run, payloads, i, depth) : i + 1;
            if (end - i >= instancing.MinBatchSize) DrawInstanced(asset, run[i..end], payloads, depth);
            else
                for (var k = i; k < end; k++)
                {
                    ref readonly var q = ref payloads[run[k].Payload];
                    if (depth) ModelRendererKind.DrawModelDepth(_shader, asset.Native, asset.Native.Meshes, q.Transform, q.Shader, q.Uniforms, asset.Bones, q.BoneOffset);
                    else ModelRendererKind.DrawModel(_shader, asset.Native, asset.Native.Meshes, q.Transform, q.Tint, q.ReceiveShadows, q.Shader, q.Uniforms, asset.Bones, q.BoneOffset);
                }
            i = end;
        }
        if (bound) _gpu!.Bind(false);
    }

    /// <summary>
    /// Where the GPU-skinned batch starting at <paramref name="start"/> ends: the following opaque, GPU-skinned items with
    /// the same model, shader and uniforms (and, for the lit pass, shadow receiving). Their tints may differ.
    /// </summary>
    internal static int BatchEnd(ReadOnlySpan<RenderItem3D> run, ReadOnlySpan<Item> payloads, int start, bool depth)
    {
        var end = start + 1;
        if (run[start].Transparent) return end;
        ref readonly var first = ref payloads[run[start].Payload];
        while (end < run.Length && !run[end].Transparent && SameBatch(first, payloads[run[end].Payload], depth)) end++;
        return end;
    }

    internal static bool SameBatch(in Item a, in Item b, bool depth) =>
        a.BoneOffset >= 0 && b.BoneOffset >= 0 && a.Model == b.Model && a.Shader.Id == b.Shader.Id
        && InstanceMath.SameUniforms(a.Uniforms, b.Uniforms) && (depth || a.ReceiveShadows == b.ReceiveShadows);

    /// <summary>One instanced draw per mesh of the model for the whole batch, each instance with its own bones and tint.</summary>
    private unsafe void DrawInstanced(ModelAsset asset, ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads, bool depth)
    {
        var model = asset.Native;
        ref readonly var first = ref payloads[batch[0].Payload];
        var max = _shader.Instancing.MaxInstancesPerDraw;
        if (_instances.Length < Math.Min(batch.Length, max)) _instances = new InstanceData[Math.Min(Math.Max(batch.Length, _instances.Length * 2), max)];
        var stats = _shader.Stats;
        for (var m = 0; m < model.MeshCount; m++)
        {
            var material = ModelRendererKind.MeshMaterial(model, m);
            var skinned = ModelRendererKind.Skinned(asset.Bones, first.BoneOffset, m);
            int instancingLocation;
            bool canInstance;
            Raylib_cs.Material drawMaterial;
            var saved = default(ModelRendererKind.SavedMaps);
            var restore = false;
            Raylib_cs.Color original = default;
            if (depth)
            {
                var program = ModelRendererKind.DepthProgramFor(_shader, material, first.Shader, skinned);
                canInstance = skinned ? program.CanInstanceSkinned : program.CanInstance;
                instancingLocation = program.Instancing;
                drawMaterial = _shader.Depth.Material(program, first.Uniforms);
                if (!canInstance)
                {
                    foreach (ref readonly var item in batch)
                    {
                        ref readonly var q = ref payloads[item.Payload];
                        program.SetBoneOffset(q.BoneOffset);
                        Raylib.DrawMesh(model.Meshes[m], drawMaterial, q.Transform);
                    }
                    stats.MeshDraws += batch.Length;
                    continue;
                }
            }
            else
            {
                var program = ModelRendererKind.LitProgramFor(_shader, material, first.Shader, skinned);
                canInstance = skinned ? program.CanInstanceSkinned : program.CanInstance;
                instancingLocation = program.Instancing;
                program.SetSurface(0f, false, first.ReceiveShadows);
                material.Shader = program.Shader;
                if (!first.Uniforms.IsEmpty)
                {
                    for (var k = 0; k < MaterialUniforms.Capacity; k++) saved[k] = material.Maps[1 + k].Texture;
                    restore = _shader.ApplyUniforms(program, first.Uniforms, ref material);
                }
                drawMaterial = material;
                if (!canInstance)
                {
                    ref var map = ref material.Maps[(int)MaterialMapIndex.Albedo];
                    original = map.Color;
                    foreach (ref readonly var item in batch)
                    {
                        ref readonly var q = ref payloads[item.Payload];
                        program.SetBoneOffset(q.BoneOffset);
                        map.Color = ModelRendererKind.Multiply(original, q.Tint);
                        Raylib.DrawMesh(model.Meshes[m], material, q.Transform);
                    }
                    map.Color = original;
                    stats.MeshDraws += batch.Length;
                    if (restore)
                        for (var k = 0; k < MaterialUniforms.Capacity; k++) material.Maps[1 + k].Texture = saved[k];
                    continue;
                }
            }
            for (var start = 0; start < batch.Length; start += max)
            {
                var n = Math.Min(max, batch.Length - start);
                for (var k = 0; k < n; k++)
                {
                    ref readonly var q = ref payloads[batch[start + k].Payload];
                    _instances[k].World = Matrix4x4.Transpose(q.Transform); // back to System.Numerics order
                    _instances[k].Color = depth ? uint.MaxValue : InstanceData.Pack(q.Tint);
                    _instances[k].BoneOffset = q.BoneOffset;
                }
                _shader.Instancer.Draw(model.Meshes[m], drawMaterial, instancingLocation, _instances.AsSpan(0, n));
                stats.InstancedDraws++;
                stats.Instances += n;
            }
            if (restore)
                for (var k = 0; k < MaterialUniforms.Capacity; k++) material.Maps[1 + k].Texture = saved[k];
        }
    }
}
