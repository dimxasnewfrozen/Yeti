using System.Numerics;
using Yeti.Backend;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Gathers and draws <see cref="ModelRenderer"/>s that have an <see cref="Animator"/>. GPU-skinned entities draw the
/// shared model with the skinned shader variants, batched into one instanced draw per mesh when they share a model,
/// shader, uniforms and shadow receiving; CPU-skinned ones draw their own posed meshes; either draws the shared model in
/// its bind pose until its first pose exists. <see cref="ModelRendererKind"/> skips them.
/// </summary>
/// <remarks>
/// The lit pass draws through <see cref="MeshDraw"/>: skinned meshes with their bone stream (locations
/// 6/7) and the bone texture (unit <see cref="GpuSkinning.BoneSlot"/>), batches as one instanced draw whose per-instance
/// stream carries each entity's bone offset (location 15). The shadow passes draw the same way in the atlas.
/// </remarks>
internal sealed class AnimatedModelKind : RenderableKind3D<AnimatedModelKind.Item>
{
    /// <summary>Animated limbs leave the bind pose's bounds; cull with a looser sphere.</summary>
    private const float BoundsSlack = 1.5f;

    /// <summary>A model to draw and where its bones are.</summary>
    internal struct Item
    {
        public Matrix4x4 Transform;
        public int Model;
        public Color Tint;
        public bool ReceiveShadows;
        public Shader Shader;
        public MaterialUniforms Uniforms;

        /// <summary>The materials that replace the file's (<see cref="ModelRenderer.Materials"/>).</summary>
        public MaterialSlot[]? Slots;

        /// <summary>The entity's first bone in this frame's bone texture (GPU skinned), else -1.</summary>
        public int BoneOffset;

        /// <summary>The CPU-skinned copy to draw, if any.</summary>
        public SkinInstance? Cpu;

        /// <summary>
        /// Last frame's transform in this frame's motion data (-1: it didn't move) and first bone in last frame's
        /// bone texture (-1: none), for motion vectors; <see cref="Moving"/> when either applies.
        /// </summary>
        public int PreviousSlot, PreviousBoneOffset;
        public bool Moving;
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
        var world = model.Transform * m;
        var motion = _shader?.Motion; // null when gathered without a renderer (tests)
        var slot = -1;
        var previousOffset = -1;
        if (motion is { Active: true }) slot = motion.Track(entity.Id, world, offset, out previousOffset); // last frame's transform and bones
        var payload = AddPayload(new Item
        {
            Transform = Matrix4x4.Transpose(world), Model = id, Tint = r.Tint, ReceiveShadows = r.ReceiveShadows,
            Shader = r.Shader, Uniforms = r.Uniforms, Slots = r.Materials, BoneOffset = offset,
            Cpu = instance is { Mode: SkinningMode.Cpu } ? instance : null,
            PreviousSlot = slot, PreviousBoneOffset = offset >= 0 ? previousOffset : -1,
            Moving = slot >= 0 || (offset >= 0 && previousOffset >= 0),
        });
        // GPU-skinned entities of one model and shader sort next to each other, so they batch.
        var batch = ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((offset >= 0 ? 0UL : 1UL) << 55)
                    | ((ulong)((uint)r.Shader.Id & 0x7F) << 48) | ((ulong)((uint)id & 0xFFFFF) << 16);
        queue.Add(Id, payload, layer, batch, r.IsTransparent,
            Vector3.Transform(bounds.Center, m), bounds.Radius * BoundsSlack * RenderQueue3D.MaxScale(m), r.CastShadows);
    }

    /// <inheritdoc />
    public override void ReportTextures(int payload, TextureStreaming streaming, float pixelsPerUnit)
    {
        ref readonly var p = ref Payloads[payload];
        if (!_models.TryGet(p.Model, out var asset)) return;
        streaming.ReportModel(asset, -1, pixelsPerUnit * ModelRendererKind.Scale(asset, p.Transform));
        streaming.ReportUniforms(p.Uniforms, pixelsPerUnit > 0f ? 0.5f / (MathF.Max(asset.Bounds.Radius, 1e-6f) * pixelsPerUnit) : 0f);
        ModelRendererKind.ReportSlots(_shader.Materials, p.Slots, asset, streaming, pixelsPerUnit * ModelRendererKind.Scale(asset, p.Transform));
    }

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        _shader.MeshDraw.PreviousBones = _gpu?.PreviousHandle ?? default; // last frame's palette for the motion vectors
        DrawRun(run, false);
    }

    /// <summary>The shadow passes: GPU-skinned entities with the skinned depth variants, CPU-skinned ones with their posed meshes.</summary>
    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, true);

    private void DrawRun(ReadOnlySpan<RenderItem3D> run, bool depth)
    {
        if (!_shader.MeshDraw.Active) return;
        var payloads = Payloads;
        var instancing = _shader.Instancing;
        var bones = _gpu?.Handle ?? default; // the draws bind the bone texture themselves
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
                var meshes = p.Cpu is { IsValid: true } cpu && ReferenceEquals(cpu.Source, asset) ? cpu.Meshes : asset.Native.Meshes;
                if (depth) ModelRendererKind.DrawModelDepth(_shader, asset.Native, meshes, p.Transform, p.Shader, p.Uniforms, slots: p.Slots);
                else
                {
                    if (p.Moving) _shader.MeshDraw.BeginMotion(p.PreviousSlot);
                    ModelRendererKind.DrawModel(_shader, asset.Native, meshes, p.Transform, p.Tint, p.ReceiveShadows, p.Shader, p.Uniforms, slots: p.Slots);
                    if (p.Moving) _shader.MeshDraw.EndMotion();
                }
                i++;
                continue;
            }
            var end = instancing.Enabled ? BatchEnd(run, payloads, i, depth) : i + 1;
            if (end - i >= instancing.MinBatchSize) DrawInstanced(asset, run[i..end], payloads, depth, bones);
            else
                for (var k = i; k < end; k++)
                {
                    ref readonly var q = ref payloads[run[k].Payload];
                    if (depth)
                        ModelRendererKind.DrawModelDepth(_shader, asset.Native, asset.Native.Meshes, q.Transform, q.Shader, q.Uniforms, asset.Bones, q.BoneOffset,
                            bones: bones, slots: q.Slots);
                    else
                    {
                        if (q.Moving) _shader.MeshDraw.BeginMotion(q.PreviousSlot, q.PreviousBoneOffset);
                        ModelRendererKind.DrawModel(_shader, asset.Native, asset.Native.Meshes, q.Transform, q.Tint, q.ReceiveShadows, q.Shader, q.Uniforms, asset.Bones, q.BoneOffset,
                            bones: bones, slots: q.Slots);
                        if (q.Moving) _shader.MeshDraw.EndMotion();
                    }
                }
            i = end;
        }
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
        && InstanceMath.SameUniforms(a.Uniforms, b.Uniforms) && (depth || a.ReceiveShadows == b.ReceiveShadows)
        && MaterialSlot.Same(a.Slots, b.Slots);

    /// <summary>
    /// One instanced draw per mesh of the model for the whole batch, each instance with its own bones and tint, through
    /// <see cref="MeshDraw"/> reading the bone texture <paramref name="bones"/> (the lit pass and the shadow atlases).
    /// </summary>
    private void DrawInstanced(ModelAsset asset, ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads, bool depth, GpuTexture bones)
    {
        var model = asset.Native;
        ref readonly var first = ref payloads[batch[0].Payload];
        if (_instances.Length < batch.Length) _instances = new InstanceData[Math.Max(batch.Length, _instances.Length * 2)];
        Span<TextureBinding> textures = stackalloc TextureBinding[MeshDraw.MaterialMaps + 1]; // + the bone texture
        Material scratch = default;
        for (var m = 0; m < model.MeshCount; m++)
        {
            var skinned = ModelRendererKind.Skinned(asset.Bones, first.BoneOffset, m);
            if (model.Meshes[m].Gpu is not { } gpu || (skinned && (gpu.Bones.IsNull || bones.IsNull))) continue;
            if (MaterialSlot.Find(first.Slots, ModelRendererKind.MaterialIndex(model, m)) is >= 0 and var at)
            {
                ref readonly var own = ref Materials.Resolve(_shader.Materials, first.Slots![at].Material, ref scratch);
                if (depth)
                {
                    var program = ModelRendererKind.DepthProgramFor(_shader, own.Shader, skinned);
                    var surface = ModelRendererKind.SlotDepthMaterial(_shader, ref program, own);
                    var canInstance = skinned ? program.CanInstanceSkinned : program.CanInstance;
                    var count = MeshDraw.MaterialBindings(surface, canInstance ? MeshDraw.InstancedMaps : MeshDraw.MaterialMaps, textures);
                    if (skinned) textures[count++] = new TextureBinding(GpuSkinning.BoneSlot, bones);
                    DrawDepthOnDevice(gpu, program, canInstance, MeshDraw.Albedo(surface), textures[..count], skinned, batch, payloads, own.TwoSided);
                }
                else
                {
                    var program = ModelRendererKind.LitProgramFor(_shader, own.Shader, skinned);
                    var surface = ModelRendererKind.SlotMaterial(_shader, program, own, first.ReceiveShadows);
                    var canInstance = skinned ? program.CanInstanceSkinned : program.CanInstance;
                    var count = MeshDraw.MaterialBindings(surface, canInstance ? MeshDraw.InstancedMaps : MeshDraw.MaterialMaps, textures);
                    if (skinned) textures[count++] = new TextureBinding(GpuSkinning.BoneSlot, bones);
                    DrawOnDevice(gpu, program, canInstance, surface.AlbedoColor, textures[..count], skinned, batch, payloads, own.TwoSided);
                }
                continue;
            }
            if (depth)
            {
                var program = ModelRendererKind.DepthProgramFor(_shader, first.Shader, skinned);
                var canInstance = skinned ? program.CanInstanceSkinned : program.CanInstance;
                var drawMaterial = _shader.Depth.Material(program, first.Uniforms);
                var count = MeshDraw.MaterialBindings(drawMaterial, canInstance ? MeshDraw.InstancedMaps : MeshDraw.MaterialMaps, textures);
                if (skinned) textures[count++] = new TextureBinding(GpuSkinning.BoneSlot, bones);
                DrawDepthOnDevice(gpu, program, canInstance, MeshDraw.Albedo(drawMaterial), textures[..count], skinned, batch, payloads);
            }
            else
            {
                var material = ModelRendererKind.MeshMaterial(model, m);
                var program = ModelRendererKind.LitProgramFor(_shader, first.Shader, skinned);
                var canInstance = skinned ? program.CanInstanceSkinned : program.CanInstance;
                program.SetSurface(0f, false, first.ReceiveShadows, PbrSurface.Of(material, ModelRendererKind.White));
                if (!first.Uniforms.IsEmpty) _shader.ApplyUniforms(program, first.Uniforms, ref material);
                var count = MeshDraw.MaterialBindings(material, canInstance ? MeshDraw.InstancedMaps : MeshDraw.MaterialMaps, textures);
                if (skinned) textures[count++] = new TextureBinding(GpuSkinning.BoneSlot, bones);
                DrawOnDevice(gpu, program, canInstance, material.AlbedoColor, textures[..count], skinned, batch, payloads);
            }
        }
    }

    /// <summary>
    /// A batch's shadow-caster draws of one mesh in a device atlas: one instanced draw when the depth program
    /// instances, else one draw per entity with its bone offset. Untinted (the depth shaders ignore the tint).
    /// </summary>
    private void DrawDepthOnDevice(MeshGpu mesh, DepthProgram program, bool instanced, Color albedo, ReadOnlySpan<TextureBinding> textures,
        bool skinned, ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads, bool twoSided = false)
    {
        var draws = _shader.MeshDraw;
        var stats = _shader.Stats;
        if (instanced)
        {
            FillInstances(batch, payloads, _instances, depth: true);
            stats.InstancedDraws += draws.DrawInstanced(mesh, program.Program, albedo, textures, twoSided, _instances.AsSpan(0, batch.Length),
                _shader.Instancing.MaxInstancesPerDraw, skinned);
            stats.Instances += batch.Length;
            return;
        }
        foreach (ref readonly var item in batch)
        {
            ref readonly var q = ref payloads[item.Payload];
            program.SetBoneOffset(q.BoneOffset);
            draws.Draw(mesh, program.Program, q.Transform, albedo, textures, twoSided, skinned);
        }
        stats.MeshDraws += batch.Length;
    }

    /// <summary>
    /// A batch's lit draws of one mesh on the device: one instanced draw (split by the per-draw limit with
    /// <c>firstInstance</c>) when the program instances, else one draw per entity with its bone offset and tint.
    /// <paramref name="albedo"/> is the material's colour, which the tints multiply.
    /// </summary>
    private void DrawOnDevice(MeshGpu mesh, LitProgram program, bool instanced, Color albedo, ReadOnlySpan<TextureBinding> textures,
        bool skinned, ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads, bool twoSided = false)
    {
        var draws = _shader.MeshDraw;
        var stats = _shader.Stats;
        if (instanced)
        {
            FillInstances(batch, payloads, _instances, depth: false);
            var calls = draws.DrawInstanced(mesh, program.Program, albedo, textures, twoSided,
                _instances.AsSpan(0, batch.Length), _shader.Instancing.MaxInstancesPerDraw, skinned);
            stats.InstancedDraws += calls;
            stats.Instances += batch.Length;
            return;
        }
        foreach (ref readonly var item in batch)
        {
            ref readonly var q = ref payloads[item.Payload];
            program.SetBoneOffset(q.BoneOffset);
            if (q.Moving) draws.BeginMotion(q.PreviousSlot, q.PreviousBoneOffset);
            draws.Draw(mesh, program.Program, q.Transform, ModelRendererKind.Multiply(albedo, q.Tint), textures, twoSided, skinned);
            if (q.Moving) draws.EndMotion();
        }
        stats.MeshDraws += batch.Length;
    }

    /// <summary>
    /// The per-instance data of a batch (<see cref="InstanceData"/>, the stream at locations 10..15): each entity's world
    /// matrix, its tint (white in the shadow passes) and its first bone in this frame's bone texture.
    /// </summary>
    internal static void FillInstances(ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads, Span<InstanceData> output, bool depth)
    {
        for (var k = 0; k < batch.Length; k++)
        {
            ref readonly var q = ref payloads[batch[k].Payload];
            output[k] = new InstanceData
            {
                World = Matrix4x4.Transpose(q.Transform), // back to System.Numerics order
                Color = depth ? uint.MaxValue : InstanceData.Pack(q.Tint),
                BoneOffset = q.BoneOffset,
            };
        }
    }
}
