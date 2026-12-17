using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Transforms;
using RlMesh = Raylib_cs.Mesh;
using RlModel = Raylib_cs.Model;
using RlTransform = Raylib_cs.Transform;

namespace Yeti.Graphics;

/// <summary>
/// Plays skeletal animation clips on the entity's <see cref="ModelRenderer"/>. Client only: servers don't animate.
/// </summary>
/// <remarks>
/// <para>Create it with a constructor or <c>new Animator { ... }</c>, which set the defaults; <c>default(Animator)</c>
/// has speed 0 and doesn't move.</para>
/// <para>Changing <see cref="Clip"/> (directly, in the editor or with <see cref="Animators.Play"/>) blends from the old
/// clip over <see cref="CrossFade"/> seconds. The pose is skinned on the CPU once per frame in <see cref="Phase.Update"/>
/// (at <see cref="SystemOrder.Late"/>), into a copy of the model's vertex buffers that belongs to this entity, so any
/// number of entities can share one <see cref="Model"/>. Read bones with <see cref="Animators.TryGetBoneMatrix(Entity, string, out Matrix4x4)"/>.</para>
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
/// The animated copy of a model for one entity: its own mesh structs whose skinned meshes have their own position and
/// normal arrays and GPU buffers, plus its own pose and bone matrices; everything else (static vertex data, materials,
/// skeleton) is shared with the source model.
/// </summary>
internal sealed unsafe class SkinInstance
{
    /// <summary>The entity incarnation that owns the instance. Ids are reused, so lookups compare the full handle.</summary>
    public Entity Owner;
    public long Stamp;
    public ModelAsset? Source;
    public RlModel Model;
    public bool[] Owned = [];
    public string[] BoneNames = [];

    public AnimationClipsAsset? Clips;
    public string? ClipName;
    public int ClipIndex = -1;

    public int PreviousIndex = -1;
    public float PreviousTime, FadeElapsed, FadeDuration;
    public float? PendingFade;

    public float LastFrame = float.NaN, LastPreviousFrame = float.NaN, LastBlend = float.NaN;
    public int LastIndex = -1, LastPreviousIndex = -1;
    public bool WarnedSkeleton;

    public bool IsValid => Source != null && Model.Meshes != null;

    public void Build(ModelAsset source)
    {
        var src = source.Native;
        Source = source;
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
        BoneNames = new string[boneCount];
        for (var b = 0; b < boneCount; b++)
        {
            Model.CurrentPose[b] = src.Skeleton.BindPose[b];
            Model.BoneMatrices[b] = Matrix4x4.Identity;
            BoneNames[b] = src.Skeleton.Bones[b].NameToString();
        }
        ClipName = null;
        ClipIndex = PreviousIndex = LastIndex = LastPreviousIndex = -1;
        LastFrame = LastPreviousFrame = LastBlend = float.NaN;
    }

    /// <summary>Frees what this instance owns (never the shared model data). Needs the GL context.</summary>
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
        Model = default;
        Owned = [];
        Source = null;
        Clips = null;
    }

    /// <summary>Bone <paramref name="bone"/>'s current pose in model space, including the model's root transform.</summary>
    public Matrix4x4 BoneLocal(int bone)
    {
        var pose = Model.CurrentPose[bone];
        var m = Matrix4x4.CreateScale(pose.Scale) * Matrix4x4.CreateFromQuaternion(pose.Rotation);
        m.Translation = pose.Translation;
        return m * Source!.Transform;
    }
}

/// <summary>
/// Controls <see cref="Animator"/>s and reads their skeletons. A client-only resource added by
/// <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para>Bone matrices reflect the pose skinned this frame, which happens in <see cref="Phase.Update"/> at
/// <see cref="SystemOrder.Late"/>: read them after that (later in Update, or in PostUpdate) to attach things to bones.</para>
/// <para>Cost: each animated entity keeps its own copy of the skinned meshes' vertex buffers (all attributes, on the
/// GPU) plus CPU position and normal arrays, and pays a CPU skinning pass and a buffer upload per frame while its pose
/// changes. Fine for dozens of characters, not thousands; GPU skinning is a follow-up.</para>
/// </remarks>
public sealed class Animators
{
    private readonly Models _models;
    private readonly Dictionary<int, SkinInstance> _byEntity = new();
    private readonly List<SkinInstance> _instances = [];
    private long _frame;

    internal Animators(Models models) => _models = models;

    internal ILogger? Log { get; set; }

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
    /// The entity's posed copy, if it has a current one, for drawing. Keyed by id alone: <see cref="Update"/> already
    /// replaced any instance left behind by a deleted entity whose id was reused.
    /// </summary>
    internal SkinInstance? Find(int entityId, ModelAsset source) =>
        _byEntity.TryGetValue(entityId, out var instance) && instance.IsValid && ReferenceEquals(instance.Source, source) ? instance : null;

    // ---------------------------------------------------------------- per frame

    internal unsafe void Update(Query<Animator, ModelRenderer> query, float dt)
    {
        _frame++;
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
                instance.Stamp = _frame;
                if (!ReferenceEquals(instance.Source, model))
                {
                    instance.Free(); // the model was hot-reloaded (or first use): rebuild from the new data
                    instance.Build(model);
                }
                Animate(instance, ref animators[i], dt);
            }
        }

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

    private unsafe void Animate(SkinInstance instance, ref Animator animator, float dt)
    {
        if (!_models.TryGetAnimations(animator.Animations.Id, out var clips)) return;

        // Resolve the clip when its name or the clip set (hot reload) changes; a new clip starts a crossfade.
        if (!ReferenceEquals(clips, instance.Clips) || !string.Equals(animator.Clip, instance.ClipName, StringComparison.Ordinal))
        {
            var index = clips.Find(animator.Clip);
            if (index >= 0 && clips[index].BoneCount != instance.Model.Skeleton.BoneCount)
            {
                if (!instance.WarnedSkeleton)
                    Log?.LogWarning("Animation clip '{Clip}' has {ClipBones} bones but the model has {ModelBones}; it can't play on it.",
                        clips.Names[index], clips[index].BoneCount, instance.Model.Skeleton.BoneCount);
                instance.WarnedSkeleton = true;
                index = -1;
            }
            var fade = instance.PendingFade ?? animator.CrossFade;
            if (ReferenceEquals(clips, instance.Clips) && instance.ClipIndex >= 0 && index >= 0 && index != instance.ClipIndex && fade > 0)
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
        var current = instance.ClipIndex;
        if (current < 0 || current >= clips.Count) return;

        // Advance.
        var duration = clips.Duration(current);
        if (animator.Playing && dt != 0)
        {
            animator.Time += dt * animator.Speed;
            if (animator.Loop && duration > 0)
            {
                animator.Time %= duration;
                if (animator.Time < 0) animator.Time += duration;
            }
            else if (animator.Time >= duration || animator.Time <= 0 && animator.Speed < 0)
            {
                animator.Time = Math.Clamp(animator.Time, 0f, duration);
                animator.Playing = false;
                animator.Finished = true;
            }
        }
        var frame = Math.Clamp(animator.Time, 0f, duration) * AnimationClipsAsset.FramesPerSecond;

        var previous = instance.PreviousIndex;
        var blend = 1f;
        var previousFrame = 0f;
        if (previous >= 0 && previous < clips.Count)
        {
            instance.FadeElapsed += MathF.Abs(dt);
            blend = instance.FadeDuration > 0 ? Math.Clamp(instance.FadeElapsed / instance.FadeDuration, 0f, 1f) : 1f;
            var previousDuration = clips.Duration(previous);
            instance.PreviousTime += dt * animator.Speed;
            if (previousDuration > 0)
            {
                instance.PreviousTime %= previousDuration;
                if (instance.PreviousTime < 0) instance.PreviousTime += previousDuration;
            }
            previousFrame = instance.PreviousTime * AnimationClipsAsset.FramesPerSecond;
            if (blend >= 1f) instance.PreviousIndex = previous = -1;
        }
        else
        {
            previous = instance.PreviousIndex = -1;
        }

        // Skin only when the pose changed (a paused or finished clip costs nothing).
        if (current == instance.LastIndex && frame == instance.LastFrame && previous == instance.LastPreviousIndex
            && (previous < 0 || previousFrame == instance.LastPreviousFrame && blend == instance.LastBlend))
            return;
        if (previous >= 0) Raylib.UpdateModelAnimationEx(instance.Model, clips[previous], previousFrame, clips[current], frame, blend);
        else Raylib.UpdateModelAnimation(instance.Model, clips[current], frame);
        instance.LastIndex = current;
        instance.LastFrame = frame;
        instance.LastPreviousIndex = previous;
        instance.LastPreviousFrame = previousFrame;
        instance.LastBlend = blend;
    }

    /// <summary>Frees every instance. Called at shutdown, before models unload and the window closes.</summary>
    internal void UnloadAll()
    {
        foreach (var instance in _instances) instance.Free();
        _instances.Clear();
        _byEntity.Clear();
    }
}

/// <summary>Advances and skins every <see cref="Animator"/> with a <see cref="ModelRenderer"/>.</summary>
internal sealed class AnimatorSystem(Animators animators) : QuerySystem<Animator, ModelRenderer>
{
    protected override void OnAttach() => animators.Log = App.Log;

    protected override void OnUpdate() => animators.Update(Query, Delta);
}

/// <summary>
/// Gathers and draws <see cref="ModelRenderer"/>s that have an <see cref="Animator"/>: each with its own posed meshes
/// (or the shared model in its bind pose until the first pose exists). <see cref="ModelRendererKind"/> skips them.
/// </summary>
internal sealed class AnimatedModelKind : RenderableKind3D<AnimatedModelKind.Item>
{
    /// <summary>Animated limbs leave the bind pose's bounds; cull with a looser sphere.</summary>
    private const float BoundsSlack = 1.5f;

    internal struct Item
    {
        public Matrix4x4 Transform;
        public int Model;
        public int Entity;
        public Color Tint;
        public bool ReceiveShadows;
    }

    private Models _models = null!;
    private Animators _animators = null!;
    private LitShader _shader = null!;
    private Query<RenderMatrix, ModelRenderer, Animator> _plain = null!;
    private Query<RenderMatrix, ModelRenderer, Animator, DrawOrder> _ordered = null!;

    public override void Attach(App app, LitShader shader)
    {
        _models = app.Resources.Get<Models>();
        _animators = app.Resources.Get<Animators>();
        _shader = shader;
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
                Add(queue, ms[i].Value, rs[i], chunk.Entities.Ids[i], 0);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2; var os = chunk.Span4;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], chunk.Entities.Ids[i], os[i].Layer);
        }
    }

    private void Add(RenderQueue3D queue, in Matrix4x4 m, in ModelRenderer r, int entity, int layer)
    {
        var id = r.Model.Id;
        if (r.Tint.A == 0 || !_models.TryGet(id, out var model)) return;
        var bounds = model.Bounds;
        var payload = AddPayload(new Item
        {
            Transform = Matrix4x4.Transpose(model.Transform * m), Model = id, Entity = entity, Tint = r.Tint, ReceiveShadows = r.ReceiveShadows,
        });
        queue.Add(Id, payload, layer, ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((ulong)((uint)id & 0xFFFFF) << 36), r.Tint.A < 255,
            Vector3.Transform(bounds.Center, m), bounds.Radius * BoundsSlack * RenderQueue3D.MaxScale(m), r.CastShadows);
    }

    public override unsafe void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset)) continue;
            _shader.SetSurface(0f, false, p.ReceiveShadows);
            var model = asset.Native;
            var instance = _animators.Find(p.Entity, asset);
            var meshes = instance != null ? instance.Model.Meshes : model.Meshes;
            for (var i = 0; i < model.MeshCount; i++)
            {
                var index = model.MeshMaterial != null ? model.MeshMaterial[i] : 0;
                if ((uint)index >= (uint)model.MaterialCount) index = 0;
                var material = model.Materials[index];
                material.Shader = _shader.Shader;
                ref var map = ref material.Maps[(int)MaterialMapIndex.Albedo];
                var original = map.Color;
                map.Color = new Raylib_cs.Color(
                    (byte)(original.R * p.Tint.R / 255), (byte)(original.G * p.Tint.G / 255),
                    (byte)(original.B * p.Tint.B / 255), (byte)(original.A * p.Tint.A / 255));
                Raylib.DrawMesh(meshes[i], material, p.Transform);
                map.Color = original;
            }
        }
    }

    /// <summary>The shadow pass: each entity's posed meshes with the depth material.</summary>
    public override unsafe void DrawDepth(ReadOnlySpan<RenderItem3D> run, Raylib_cs.Material depth)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset)) continue;
            var instance = _animators.Find(p.Entity, asset);
            var meshes = instance != null ? instance.Model.Meshes : asset.Native.Meshes;
            for (var i = 0; i < asset.Native.MeshCount; i++)
                Raylib.DrawMesh(meshes[i], depth, p.Transform);
        }
    }
}
