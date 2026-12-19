using System.Numerics;
using Raylib_cs;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Gathers and draws <see cref="ModelRenderer"/>s that have an <see cref="Animator"/>. GPU-skinned entities draw the
/// shared model with the skinned shader variants, batched into one instanced draw per mesh when they share a model,
/// shader, uniforms and shadow receiving; CPU-skinned ones draw their own posed meshes; either draws the shared model in
/// its bind pose until its first pose exists. <see cref="ModelRendererKind"/> skips them.
/// </summary>
/// <remarks>
/// M19 S7c (D-073): the lit pass draws through <see cref="MeshDraw"/>: skinned meshes with their bone stream (locations
/// 6/7) and the bone texture (unit <see cref="GpuSkinning.BoneSlot"/>), batches as one instanced draw whose per-instance
/// stream carries each entity's bone offset (location 15). The shadow passes draw the same way in the atlas (S7d).
/// </remarks>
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

    /// <inheritdoc />
    public override bool UsesDevice => true; // M19 S7c: lit draws through MeshDraw; S7d: shadow casters too

    public override void Draw(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, false);

    /// <summary>The shadow passes: GPU-skinned entities with the skinned depth variants, CPU-skinned ones with their posed meshes.</summary>
    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, Raylib_cs.Material depth) => DrawRun(run, true);

    private unsafe void DrawRun(ReadOnlySpan<RenderItem3D> run, bool depth)
    {
        var payloads = Payloads;
        var instancing = _shader.Instancing;
        var bound = false;
        // On the device (the lit pass, or a shadow atlas since S7d) the draws bind the bone texture themselves; raylib's
        // draws need it on its unit.
        var device = _shader.MeshDraw.Active;
        var bones = _gpu?.Handle ?? default;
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
            if (!bound && !device && _gpu != null)
            {
                _gpu.Bind(true);
                bound = true;
            }
            var end = instancing.Enabled ? BatchEnd(run, payloads, i, depth) : i + 1;
            if (end - i >= instancing.MinBatchSize) DrawInstanced(asset, run[i..end], payloads, depth, device, bones);
            else
                for (var k = i; k < end; k++)
                {
                    ref readonly var q = ref payloads[run[k].Payload];
                    if (depth)
                        ModelRendererKind.DrawModelDepth(_shader, asset.Native, asset.Native.Meshes, q.Transform, q.Shader, q.Uniforms, asset.Bones, q.BoneOffset,
                            bones: bones);
                    else ModelRendererKind.DrawModel(_shader, asset.Native, asset.Native.Meshes, q.Transform, q.Tint, q.ReceiveShadows, q.Shader, q.Uniforms, asset.Bones, q.BoneOffset,
                        bones: bones);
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

    /// <summary>
    /// One instanced draw per mesh of the model for the whole batch, each instance with its own bones and tint. With
    /// <paramref name="device"/> (the lit pass on the device) the meshes draw through <see cref="MeshDraw"/>, reading
    /// <paramref name="bones"/>; the rest, and the shadow passes, through raylib.
    /// </summary>
    private unsafe void DrawInstanced(ModelAsset asset, ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads, bool depth, bool device,
        Yeti.Backend.GpuTexture bones)
    {
        var model = asset.Native;
        ref readonly var first = ref payloads[batch[0].Payload];
        var max = _shader.Instancing.MaxInstancesPerDraw;
        var capacity = device ? batch.Length : Math.Min(batch.Length, max); // the device draws the batch from one slice
        if (_instances.Length < capacity) _instances = new InstanceData[Math.Max(capacity, _instances.Length * 2)];
        var stats = _shader.Stats;
        Span<Yeti.Backend.TextureBinding> textures = stackalloc Yeti.Backend.TextureBinding[MeshDraw.MaterialMaps + 1]; // + the bone texture
        for (var m = 0; m < model.MeshCount; m++)
        {
            var material = ModelRendererKind.MeshMaterial(model, m);
            var skinned = ModelRendererKind.Skinned(asset.Bones, first.BoneOffset, m);
            GpuProgram instancingProgram;
            bool canInstance;
            Raylib_cs.Material drawMaterial;
            var saved = default(ModelRendererKind.SavedMaps);
            var restore = 0;
            Raylib_cs.Color original = default;
            var raylib = false; // a mesh of the device's lit pass that raylib draws: it gets the context and the bone texture
            if (depth)
            {
                var program = ModelRendererKind.DepthProgramFor(_shader, material, first.Shader, skinned);
                canInstance = skinned ? program.CanInstanceSkinned : program.CanInstance;
                instancingProgram = program.Program;
                drawMaterial = _shader.Depth.Material(program, first.Uniforms);
                var gpu = device && GpuInterop.TryGet(model.Meshes[m].VaoId, out var g) && (!skinned || (!g.Bones.IsNull && !bones.IsNull)) ? g : null;
                var count = gpu != null ? MeshDraw.MaterialBindings(drawMaterial, canInstance ? MeshDraw.InstancedMaps : MeshDraw.MaterialMaps, textures) : -1;
                if (count >= 0)
                {
                    // M19 S7d: the shadow atlas pass on the device, like the lit pass.
                    if (skinned) textures[count++] = new Yeti.Backend.TextureBinding(GpuSkinning.BoneSlot, bones);
                    DrawDepthOnDevice(gpu!, program, canInstance, MeshDraw.Albedo(drawMaterial), textures[..count], skinned, batch, payloads);
                    continue;
                }
                if (device)
                {
                    raylib = true;
                    MeshDraw.ToRaylib();
                    GpuSkinning.BindForRaylib(bones, true);
                }
                if (!canInstance)
                {
                    foreach (ref readonly var item in batch)
                    {
                        ref readonly var q = ref payloads[item.Payload];
                        program.SetBoneOffset(q.BoneOffset);
                        Raylib.DrawMesh(model.Meshes[m], drawMaterial, q.Transform);
                    }
                    stats.MeshDraws += batch.Length;
                    if (raylib) GpuSkinning.BindForRaylib(bones, false);
                    continue;
                }
            }
            else
            {
                var program = ModelRendererKind.LitProgramFor(_shader, material, first.Shader, skinned);
                canInstance = skinned ? program.CanInstanceSkinned : program.CanInstance;
                instancingProgram = program.Program;
                program.SetSurface(0f, false, first.ReceiveShadows);
                material.Shader = program.Shader;
                if (!first.Uniforms.IsEmpty)
                {
                    for (var k = 0; k < MaterialUniforms.Capacity; k++) saved[k] = material.Maps[1 + k].Texture;
                    restore = _shader.ApplyUniforms(program, first.Uniforms, ref material);
                }
                drawMaterial = material;
                var gpu = device && GpuInterop.TryGet(model.Meshes[m].VaoId, out var g) && (!skinned || (!g.Bones.IsNull && !bones.IsNull)) ? g : null;
                var count = gpu != null ? MeshDraw.MaterialBindings(material, canInstance ? MeshDraw.InstancedMaps : MeshDraw.MaterialMaps, textures) : -1;
                if (count >= 0)
                {
                    if (skinned) textures[count++] = new Yeti.Backend.TextureBinding(GpuSkinning.BoneSlot, bones);
                    DrawOnDevice(gpu!, program, canInstance, material.Maps[(int)MaterialMapIndex.Albedo].Color, textures[..count], skinned, batch, payloads);
                    if (restore != 0)
                        for (var k = 0; k < MaterialUniforms.Capacity; k++) material.Maps[1 + k].Texture = saved[k];
                    continue;
                }
                if (device)
                {
                    raylib = true;
                    MeshDraw.ToRaylib();
                    GpuSkinning.BindForRaylib(bones, true);
                }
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
                    if (restore != 0)
                        for (var k = 0; k < MaterialUniforms.Capacity; k++) material.Maps[1 + k].Texture = saved[k];
                    if (raylib) GpuSkinning.BindForRaylib(bones, false);
                    continue;
                }
            }
            for (var start = 0; start < batch.Length; start += max)
            {
                var n = Math.Min(max, batch.Length - start);
                FillInstances(batch.Slice(start, n), payloads, _instances, depth);
                _shader.Instancer.Draw(model.Meshes[m], drawMaterial, instancingProgram, _instances.AsSpan(0, n));
                stats.InstancedDraws++;
                stats.Instances += n;
            }
            if (raylib) GpuSkinning.BindForRaylib(bones, false);
            if (restore != 0)
                for (var k = 0; k < MaterialUniforms.Capacity; k++) material.Maps[1 + k].Texture = saved[k];
        }
    }

    /// <summary>
    /// A batch's shadow-caster draws of one mesh in a device atlas (M19 S7d): one instanced draw when the depth program
    /// instances, else one draw per entity with its bone offset. Untinted (the depth shaders ignore the tint).
    /// </summary>
    private void DrawDepthOnDevice(MeshGpu mesh, DepthProgram program, bool instanced, Color albedo, ReadOnlySpan<Yeti.Backend.TextureBinding> textures,
        bool skinned, ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads)
    {
        var draws = _shader.MeshDraw;
        var stats = _shader.Stats;
        if (instanced)
        {
            FillInstances(batch, payloads, _instances, depth: true);
            stats.InstancedDraws += draws.DrawInstanced(mesh, program.Program, albedo, textures, false, _instances.AsSpan(0, batch.Length),
                _shader.Instancing.MaxInstancesPerDraw, skinned);
            stats.Instances += batch.Length;
            return;
        }
        foreach (ref readonly var item in batch)
        {
            ref readonly var q = ref payloads[item.Payload];
            program.SetBoneOffset(q.BoneOffset);
            draws.Draw(mesh, program.Program, q.Transform, albedo, textures, false, skinned);
        }
        stats.MeshDraws += batch.Length;
    }

    /// <summary>
    /// A batch's lit draws of one mesh on the device: one instanced draw (split by the per-draw limit with
    /// <c>firstInstance</c>) when the program instances, else one draw per entity with its bone offset and tint.
    /// <paramref name="albedo"/> is the material's colour, which the tints multiply.
    /// </summary>
    private void DrawOnDevice(MeshGpu mesh, LitProgram program, bool instanced, Raylib_cs.Color albedo, ReadOnlySpan<Yeti.Backend.TextureBinding> textures,
        bool skinned, ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads)
    {
        var draws = _shader.MeshDraw;
        var stats = _shader.Stats;
        if (instanced)
        {
            FillInstances(batch, payloads, _instances, depth: false);
            var calls = draws.DrawInstanced(mesh, program.Program, new Color(albedo.R, albedo.G, albedo.B, albedo.A), textures, false,
                _instances.AsSpan(0, batch.Length), _shader.Instancing.MaxInstancesPerDraw, skinned);
            stats.InstancedDraws += calls;
            stats.Instances += batch.Length;
            return;
        }
        foreach (ref readonly var item in batch)
        {
            ref readonly var q = ref payloads[item.Payload];
            program.SetBoneOffset(q.BoneOffset);
            var tinted = ModelRendererKind.Multiply(albedo, q.Tint);
            draws.Draw(mesh, program.Program, q.Transform, new Color(tinted.R, tinted.G, tinted.B, tinted.A), textures, false, skinned);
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
