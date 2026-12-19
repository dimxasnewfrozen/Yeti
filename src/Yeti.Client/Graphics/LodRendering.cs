using System.Numerics;
using Raylib_cs;
using Yeti.Transforms;
using RlMaterial = Raylib_cs.Material;

namespace Yeti.Graphics;

/// <summary>What a <see cref="LodBatches.Batch"/> draws.</summary>
internal enum LodBatchType : byte { Mesh, Model, Impostor }

/// <summary>
/// The instanced batches of one LOD draw: instances grouped by owner (a material or prototype), geometry type, asset and
/// level, so each camera's chosen levels batch together (D-054). Reused every draw; allocates only to grow.
/// </summary>
internal sealed class LodBatches
{
    internal sealed class Batch
    {
        public int Owner, Asset, Level;
        public LodBatchType Type;
        public ImpostorAtlas? Atlas;
        public InstanceData[] Items = new InstanceData[64];
        public int Count;

        public ReadOnlySpan<InstanceData> Instances => Items.AsSpan(0, Count);
    }

    private Batch[] _batches = new Batch[16];
    private readonly Dictionary<(int, int, int, int), int> _index = [];

    public int Count { get; private set; }

    public Batch this[int index] => _batches[index];

    public void Reset()
    {
        for (var i = 0; i < Count; i++)
        {
            _batches[i].Count = 0;
            _batches[i].Atlas = null;
        }
        Count = 0;
        _index.Clear();
    }

    public void Add(int owner, LodBatchType type, int asset, int level, ImpostorAtlas? atlas, in Matrix4x4 world, uint color)
    {
        var key = (owner, (int)type, asset, level);
        if (!_index.TryGetValue(key, out var index))
        {
            index = Count++;
            if (index == _batches.Length) Array.Resize(ref _batches, _batches.Length * 2);
            var created = _batches[index] ??= new Batch();
            created.Owner = owner;
            created.Type = type;
            created.Asset = asset;
            created.Level = level;
            created.Atlas = atlas;
            created.Count = 0;
            _index[key] = index;
        }
        var batch = _batches[index];
        if (batch.Count == batch.Items.Length) Array.Resize(ref batch.Items, batch.Items.Length * 2);
        ref var item = ref batch.Items[batch.Count++];
        item.World = world;
        item.Color = color;
        item.BoneOffset = 0;
    }
}

/// <summary>Draws LOD batches: a mesh with a material, a model level, instanced, lit or depth-only. Shared by entity LOD and scatter.</summary>
internal static unsafe class LodDraw
{
    /// <summary>A packed RGBA8 colour with its alpha replaced by a crossfade code.</summary>
    public static uint WithCode(Color c, byte code) => InstanceData.Pack(new Color(c.R, c.G, c.B, code));

    /// <summary>Whether an instance with this crossfade code covers at least half its pixels (drawn when a shader can't fade).</summary>
    public static bool Dominant(uint color)
    {
        var code = (byte)(color >> 24);
        var keep = code >= 128 ? code - 128 : code;
        return keep >= 64;
    }

    public static void Mesh(LitShader lit, Textures textures, in Raylib_cs.Mesh native, in Material material, bool receiveShadows,
        ReadOnlySpan<InstanceData> items, bool depth)
    {
        if (items.IsEmpty) return;
        var texture = material.Texture.IsValid ? textures.Resolve(material.Texture.Id) : default;
        var device = lit.MeshDraw.Active; // M19 S7d: lit draws on the device (the shadow pass stays on raylib until S7b)
        var cull = material.TwoSided && !device; // on the device it is the pipeline's culling
        if (cull) Renderer3D.SetTwoSided(true);
        if (depth)
        {
            var program = lit.Depth.Resolve(material.Shader);
            var m = lit.Depth.Material(program, material.Uniforms);
            if (material.AlphaCutoff > 0) m = lit.Depth.CutoutMaterial(ref program, material.AlphaCutoff, texture, material.Albedo.A);
            Instanced(lit, native, m, program.Program, program.CanInstance, items, material.TwoSided);
        }
        else
        {
            var program = lit.Resolve(material.Shader);
            program.SetSurface(material.Emissive, material.Unlit, receiveShadows, material.AlphaCutoff, fade: program.CanInstance);
            // The instance alpha is the crossfade code, so a translucent material's alpha rides on the material colour.
            var m = lit.Material(program, new Raylib_cs.Color(255, 255, 255, (int)material.Albedo.A), texture);
            var bound = lit.ApplyUniforms(program, material.Uniforms, ref m);
            Instanced(lit, native, m, program.Program, program.CanInstance, items, material.TwoSided);
            if (bound != 0) lit.ClearUniformTextures(bound);
        }
        if (cull) Renderer3D.SetTwoSided(false);
    }

    /// <summary>
    /// Draws level <paramref name="level"/> of a model (its meshes for that level when the file names LODs), each mesh with
    /// its own material; instance matrices already include the model's root transform.
    /// </summary>
    public static void Model(LitShader lit, ModelAsset asset, int level, Shader custom, in MaterialUniforms uniforms, float cutoff, bool twoSided,
        bool receiveShadows, ReadOnlySpan<InstanceData> items, bool depth, byte alpha = 255)
    {
        if (items.IsEmpty) return;
        var model = asset.Native;
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (!asset.InLod(i, level)) continue;
            var material = ModelRendererKind.MeshMaterial(model, i);
            var index = ModelRendererKind.MaterialIndex(model, i);
            var meshCutoff = cutoff > 0 ? cutoff : asset.Cutoff(index);
            var meshTwoSided = twoSided || asset.TwoSided(index);
            var cull = meshTwoSided && !lit.MeshDraw.Active; // on the device it is the pipeline's culling (M19 S7d)
            if (cull) Renderer3D.SetTwoSided(true);
            if (depth)
            {
                var program = ModelRendererKind.DepthProgramFor(lit, material, custom, false);
                var m = lit.Depth.Material(program, uniforms);
                if (meshCutoff > 0)
                {
                    ref readonly var albedo = ref material.Maps[(int)MaterialMapIndex.Albedo];
                    m = lit.Depth.CutoutMaterial(ref program, meshCutoff, albedo.Texture, albedo.Color.A);
                }
                Instanced(lit, model.Meshes[i], m, program.Program, program.CanInstance, items, meshTwoSided);
            }
            else
            {
                var program = ModelRendererKind.LitProgramFor(lit, material, custom, false);
                program.SetSurface(0f, false, receiveShadows, meshCutoff, fade: program.CanInstance);
                material.Shader = program.Shader;
                var saved = default(ModelRendererKind.SavedMaps);
                var hasUniforms = !uniforms.IsEmpty;
                if (hasUniforms)
                    for (var k = 0; k < MaterialUniforms.Capacity; k++) saved[k] = material.Maps[1 + k].Texture;
                var bound = hasUniforms ? lit.ApplyUniforms(program, uniforms, ref material) : 0;
                // The tint's alpha (a translucent model): the instance alpha is the crossfade code, so it goes on the material.
                ref var albedoMap = ref material.Maps[(int)MaterialMapIndex.Albedo];
                var original = albedoMap.Color;
                if (alpha != 255) albedoMap.Color = original with { A = (byte)(original.A * alpha / 255) };
                Instanced(lit, model.Meshes[i], material, program.Program, program.CanInstance, items, meshTwoSided);
                albedoMap.Color = original;
                if (bound != 0)
                    for (var k = 0; k < MaterialUniforms.Capacity; k++) material.Maps[1 + k].Texture = saved[k];
            }
            if (cull) Renderer3D.SetTwoSided(false);
        }
    }

    /// <summary>
    /// Draws <paramref name="mesh"/> once per item with <paramref name="material"/>: instanced when the program can,
    /// else one draw per item. Inside a camera on the device (<see cref="MeshDraw.Active"/>, M19 S7d) through
    /// <see cref="MeshDraw"/>, with the culling of <paramref name="twoSided"/> in the pipeline; otherwise (shadow passes
    /// until S7b, or a mesh or texture the device doesn't know) through raylib, the caller having set the culling.
    /// Shared by LOD, scatter, impostors and mesh particles.
    /// </summary>
    internal static void Instanced(LitShader lit, in Raylib_cs.Mesh mesh, RlMaterial material, GpuProgram program, bool canInstance,
        ReadOnlySpan<InstanceData> items, bool twoSided)
    {
        var draws = lit.MeshDraw;
        if (draws.Active && GpuInterop.TryGet(mesh.VaoId, out var gpu))
        {
            Span<Yeti.Backend.TextureBinding> textures = stackalloc Yeti.Backend.TextureBinding[MeshDraw.MaterialMaps];
            ref readonly var albedo = ref material.Maps[(int)MaterialMapIndex.Albedo];
            if (canInstance)
            {
                // raylib's instanced draw bound maps 0..4 (InstancedDrawer); colDiffuse is the material colour.
                var count = MeshDraw.MaterialBindings(material, MeshDraw.InstancedMaps, textures);
                if (count >= 0)
                {
                    var calls = draws.DrawInstanced(gpu, program, new Color(albedo.Color.R, albedo.Color.G, albedo.Color.B, albedo.Color.A),
                        textures[..count], twoSided, items, lit.Instancing.MaxInstancesPerDraw);
                    lit.Stats.InstancedDraws += calls;
                    lit.Stats.Instances += items.Length;
                    return;
                }
            }
            else
            {
                var count = MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, textures);
                if (count >= 0)
                {
                    var original = albedo.Color;
                    foreach (ref readonly var item in items)
                    {
                        if (!Dominant(item.Color)) continue;
                        var c = item.Color;
                        var tint = ModelRendererKind.Multiply(original, new Color((byte)c, (byte)(c >> 8), (byte)(c >> 16), 255));
                        draws.Draw(gpu, program, Matrix4x4.Transpose(item.World), new Color(tint.R, tint.G, tint.B, tint.A), textures[..count], twoSided);
                        lit.Stats.MeshDraws++;
                    }
                    return;
                }
            }
            // A texture the device doesn't know: raylib draws it, with the culling set around it.
            if (twoSided) Renderer3D.SetTwoSided(true);
            InstancedRaylib(lit, mesh, material, program, canInstance, items);
            if (twoSided) Renderer3D.SetTwoSided(false);
            return;
        }
        InstancedRaylib(lit, mesh, material, program, canInstance, items);
    }

    private static void InstancedRaylib(LitShader lit, in Raylib_cs.Mesh mesh, RlMaterial material, GpuProgram program, bool canInstance, ReadOnlySpan<InstanceData> items)
    {
        MeshDraw.ToRaylib();
        if (canInstance)
        {
            var max = lit.Instancing.MaxInstancesPerDraw;
            for (var start = 0; start < items.Length; start += max)
            {
                var slice = items.Slice(start, Math.Min(max, items.Length - start));
                lit.Instancer.Draw(mesh, material, program, slice);
                lit.Stats.InstancedDraws++;
                lit.Stats.Instances += slice.Length;
            }
            return;
        }
        // A custom shader without the instancing attributes: one draw each, no crossfade (the dominant level only).
        ref var map = ref material.Maps[(int)MaterialMapIndex.Albedo];
        var original = map.Color;
        foreach (ref readonly var item in items)
        {
            if (!Dominant(item.Color)) continue;
            var c = item.Color;
            map.Color = ModelRendererKind.Multiply(original, new Color((byte)c, (byte)(c >> 8), (byte)(c >> 16), 255));
            Raylib.DrawMesh(mesh, material, Matrix4x4.Transpose(item.World));
            lit.Stats.MeshDraws++;
        }
        map.Color = original;
    }
}

/// <summary>
/// The per-camera LOD state of one draw: the camera's position and projection, the global settings, and the hysteresis
/// table. Shared by entity LOD and scatter.
/// </summary>
internal sealed class LodView
{
    public Vector3 Position;
    public float ProjScale = 1f;
    public bool Orthographic;
    public int Camera;
    /// <summary>The camera's <see cref="Camera3D.LayerCullDistances"/> (M18), for kinds that cull per instance.</summary>
    public float[]? LayerCullDistances;
    public readonly LodStates States = new();

    public void Begin(in CameraView view)
    {
        Position = view.Position;
        var p = view.Projection;
        Orthographic = p.M44 != 0f;
        ProjScale = MathF.Abs(p.M22) > 0 ? MathF.Abs(p.M22) : 1f;
        Camera = view.Entity.Id;
        LayerCullDistances = view.LayerCullDistances;
        States.Use(Camera);
    }

    /// <summary>
    /// Chooses the slot of an object (bounds <paramref name="center"/>, <paramref name="radius"/>, world space) for this
    /// camera. <paramref name="slot"/> ≥ 0 keys the hysteresis state, stored when <paramref name="store"/>.
    /// </summary>
    public LodChoice Choose(in LodGroup group, Lods settings, ReadOnlySpan<float> thresholds, Vector3 center, float radius, int slot, bool store)
    {
        if (!settings.Enabled) return new LodChoice { Slot = 0, Next = -1 };
        var distance = Vector3.Distance(center, Position);
        var s = LodMath.Measure(group.Metric, radius, distance, ProjScale, Orthographic, settings.Bias > 0 ? settings.Bias : 1f);
        var previous = slot >= 0 ? States.Get(slot) : -1;
        var choice = LodChoice.Choose(s, thresholds, previous, group.Hysteresis, group.FadeBand, settings.ForceLevel);
        if (store && slot >= 0 && group.FadeBand <= 0) States.Set(slot, choice.Slot, Camera);
        return choice;
    }

    /// <summary>
    /// Chooses like <see cref="Choose(in LodGroup, Lods, ReadOnlySpan{float}, Vector3, float, int, bool)"/>, with the
    /// hysteresis state in <paramref name="state"/> (last level + 1, 0 unknown; a scatter instance's), updated when
    /// <paramref name="store"/>.
    /// </summary>
    public LodChoice Choose(in LodGroup group, Lods settings, ReadOnlySpan<float> thresholds, Vector3 center, float radius, ref byte state, bool store)
    {
        if (!settings.Enabled) return new LodChoice { Slot = 0, Next = -1 };
        var distance = Vector3.Distance(center, Position);
        var s = LodMath.Measure(group.Metric, radius, distance, ProjScale, Orthographic, settings.Bias > 0 ? settings.Bias : 1f);
        var choice = LodChoice.Choose(s, thresholds, state - 1, group.Hysteresis, group.FadeBand, settings.ForceLevel);
        if (store && group.FadeBand <= 0) state = (byte)Math.Clamp(choice.Slot + 1, 0, 255);
        return choice;
    }
}

/// <summary>
/// Gathers and draws entities with a <see cref="LodGroup"/> and a <see cref="MeshRenderer"/> or <see cref="ModelRenderer"/>:
/// per camera, each picks its level (with hysteresis or a crossfade), and the chosen levels are drawn instanced, batched by
/// level, in the lit pass and every shadow pass (the shadow level per <see cref="LodGroup.Shadows"/>).
/// </summary>
internal sealed class LodRendererKind : RenderableKind3D<LodRendererKind.Item>
{
    internal struct Item
    {
        public Matrix4x4 World;
        public LodGroup Lod;
        public int Entity, MeshLevels;
        public bool IsModel, Receive;
        public Material Material;      // mesh renderers
        public Mesh RendererMesh;
        public Model RendererModel;    // model renderers
        public Color Tint;
        public Shader Shader;
        public MaterialUniforms Uniforms;
        public float Cutoff;
        public bool TwoSided;
        public Vector3 Center;
        public float Radius;
        public ImpostorAtlas? Atlas;
        /// <summary>The camera-occluder fade, 0 (none) to 255 (gone), folded into the crossfade codes for the cameras in <see cref="FadeViewers"/>.</summary>
        public byte Fade;
        public ushort FadeViewers;
        /// <summary>Whether it casts no shadow in the cameras that see its fade.</summary>
        public bool HideShadow;
    }

    private Meshes _meshes = null!;
    private Models _models = null!;
    private Textures _textures = null!;
    private Lods _lods = null!;
    private ImpostorRenderer _impostors = null!;
    private LitShader _shader = null!;
    private CameraOccluders? _occluders;
    private Time _time = null!;
    private Query<RenderMatrix, LodGroup, MeshRenderer> _meshPlain = null!;
    private Query<RenderMatrix, LodGroup, MeshRenderer, DrawOrder> _meshOrdered = null!;
    private Query<RenderMatrix, LodGroup, ModelRenderer> _modelPlain = null!;
    private Query<RenderMatrix, LodGroup, ModelRenderer, DrawOrder> _modelOrdered = null!;
    private readonly LodView _view = new();
    private readonly LodBatches _batches = new();
    private readonly float[] _thresholds = new float[LodMath.MaxSlots];

    public override void Attach(App app, LitShader shader)
    {
        _meshes = app.Resources.Get<Meshes>();
        _models = app.Resources.Get<Models>();
        _textures = app.Resources.Get<Textures>();
        _lods = app.Resources.Get<Lods>();
        _impostors = app.Resources.Get<Impostors>().Renderer!;
        _shader = shader;
        _time = app.Time;
        app.Resources.TryGet(out _occluders);
        _meshPlain = app.World.Query<RenderMatrix, LodGroup, MeshRenderer>().Without<DrawOrder>().Without<ModelRenderer>();
        _meshOrdered = app.World.Query<RenderMatrix, LodGroup, MeshRenderer, DrawOrder>().Without<ModelRenderer>();
        _modelPlain = app.World.Query<RenderMatrix, LodGroup, ModelRenderer>().Without<DrawOrder>().Without<Animator>();
        _modelOrdered = app.World.Query<RenderMatrix, LodGroup, ModelRenderer, DrawOrder>().Without<Animator>();
    }

    public override void BeginView(in CameraView view) => _view.Begin(view);

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        _impostors.BeginFrame(_time.Frame); // the bake budget
        foreach (var chunk in _meshPlain.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2; var rs = chunk.Span3; var es = chunk.Entities;
            for (var i = 0; i < ms.Length; i++) AddMesh(queue, ms[i].Value, ls[i], rs[i], 0, es[i].Id);
        }
        foreach (var chunk in _meshOrdered.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2; var rs = chunk.Span3; var os = chunk.Span4; var es = chunk.Entities;
            for (var i = 0; i < ms.Length; i++) AddMesh(queue, ms[i].Value, ls[i], rs[i], os[i].Layer, es[i].Id);
        }
        foreach (var chunk in _modelPlain.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2; var rs = chunk.Span3; var es = chunk.Entities;
            for (var i = 0; i < ms.Length; i++) AddModel(queue, ms[i].Value, ls[i], rs[i], 0, es[i].Id);
        }
        foreach (var chunk in _modelOrdered.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2; var rs = chunk.Span3; var os = chunk.Span4; var es = chunk.Entities;
            for (var i = 0; i < ms.Length; i++) AddModel(queue, ms[i].Value, ls[i], rs[i], os[i].Layer, es[i].Id);
        }
    }

    private void AddMesh(RenderQueue3D queue, in Matrix4x4 m, in LodGroup lod, in MeshRenderer r, int layer, int entity)
    {
        if (r.Material.Albedo.A == 0) return;
        var level0 = lod.Level0;
        BoundingSphere bounds;
        if (level0.Model.IsValid)
        {
            if (!_models.TryGet(level0.Model.Id, out var asset)) return;
            bounds = asset.Bounds;
        }
        else if (!_meshes.TryGet((level0.Mesh.IsValid ? level0.Mesh : r.Mesh).Id, out _, out bounds)) return;
        var item = new Item
        {
            World = m, Lod = lod, Entity = entity, MeshLevels = lod.LevelCount, Receive = r.ReceiveShadows,
            Material = r.Material, RendererMesh = r.Mesh, Tint = r.Material.Albedo,
        };
        if (lod.Impostor && _lods.ImpostorsEnabled)
            item.Atlas = level0.Model.IsValid ? _impostors.Request(ImpostorSource.Of(level0.Model))
                : _impostors.Request(ImpostorSource.Of(level0.Mesh.IsValid ? level0.Mesh : r.Mesh, r.Material));
        Finish(queue, ref item, m, bounds, layer, r.CastShadows, r.Material.IsTransparent,
            ((r.Material.Unlit ? 1UL : 0UL) << 57) | ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((ulong)((uint)r.Material.Shader.Id & 0xFF) << 48)
            | ((ulong)((uint)r.Material.Texture.Id & 0xFFF) << 36) | ((ulong)((uint)(level0.Mesh.IsValid ? level0.Mesh : r.Mesh).Id & 0xFFFFF) << 16));
    }

    private void AddModel(RenderQueue3D queue, in Matrix4x4 m, in LodGroup lod, in ModelRenderer r, int layer, int entity)
    {
        if (r.Tint.A == 0) return;
        var level0 = lod.Level0;
        var model0 = level0.Model.IsValid ? level0.Model : r.Model;
        if (!_models.TryGet(model0.Id, out var asset)) return;
        var item = new Item
        {
            World = m, Lod = lod, Entity = entity, MeshLevels = lod.LevelCount, IsModel = true, Receive = r.ReceiveShadows,
            RendererModel = r.Model, Tint = r.Tint, Material = new Material(r.Tint), Shader = r.Shader, Uniforms = r.Uniforms, Cutoff = r.AlphaCutoff, TwoSided = r.TwoSided,
        };
        if (lod.Impostor && _lods.ImpostorsEnabled) item.Atlas = _impostors.Request(ImpostorSource.Of(model0));
        Finish(queue, ref item, m, asset.Bounds, layer, r.CastShadows, r.IsTransparent,
            (1UL << 55) | ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((ulong)((uint)r.Shader.Id & 0xFF) << 48) | ((ulong)((uint)model0.Id & 0xFFFFF) << 16));
    }

    private void Finish(RenderQueue3D queue, ref Item item, in Matrix4x4 m, BoundingSphere bounds, int layer, bool castShadows, bool transparent, ulong batch)
    {
        var shadows = true;
        item.Fade = _occluders?.RawFadeOf(item.Entity, out shadows, out item.FadeViewers) ?? 0;
        item.HideShadow = !shadows;
        item.Center = Vector3.Transform(bounds.Center, m);
        item.Radius = bounds.Radius * RenderQueue3D.MaxScale(m);
        var payload = AddPayload(item);
        // Translucent (the material's or the model tint's alpha, as without LOD): the transparent pass, back to front.
        queue.Add(Id, payload, layer, batch, transparent, item.Center, item.Radius, castShadows);
    }

    /// <summary>The occluder fade the current camera applies to a payload.</summary>
    private byte ViewFade(in Item p) => _occluders == null ? (byte)0 : _occluders.ForView(p.Fade, p.FadeViewers);

    /// <inheritdoc />
    public override bool UsesDevice => true; // M19 S7d: LodDraw and impostors draw through MeshDraw (the shadow pass stays on raylib until S7b)

    public override void Draw(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, false);

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth) => DrawRun(run, true);

    private void DrawRun(ReadOnlySpan<RenderItem3D> run, bool depth)
    {
        var payloads = Payloads;
        _batches.Reset();
        var owner = -1;
        for (var i = 0; i < run.Length; i++)
        {
            var index = run[i].Payload;
            ref readonly var p = ref payloads[index];
            var fade = ViewFade(p);
            if (depth && p.HideShadow && fade != 0) continue;
            if (owner < 0 || !SameState(payloads[owner], p)) owner = index;
            var thresholds = _thresholds.AsSpan(0, LodMath.Thresholds(p.Lod, p.MeshLevels, p.Atlas != null, _thresholds));
            var choice = _view.Choose(p.Lod, _lods, thresholds, p.Center, p.Radius, p.Entity, store: !depth);
            if (depth)
            {
                var slot = choice.Fade > 0.5f ? choice.Next : choice.Slot;
                slot = LodMath.ShadowSlot(slot, p.MeshLevels, p.Lod.Shadows);
                if (slot == p.MeshLevels && p.Lod.ImpostorShadows == ImpostorShadows.None) continue;
                AddSlot(owner, p, slot, 127);
                continue;
            }
            AddSlot(owner, p, choice.Slot, LodMath.WithOccluderFade(choice.PrimaryCode, fade));
            if (choice.Fade > 0 && choice.Next >= 0) AddSlot(owner, p, choice.Next, LodMath.WithOccluderFade(choice.NextCode, fade));
        }
        for (var b = 0; b < _batches.Count; b++)
        {
            var batch = _batches[b];
            ref readonly var p = ref payloads[batch.Owner];
            switch (batch.Type)
            {
                case LodBatchType.Impostor:
                    _impostors.Draw(_shader, batch.Atlas!, batch.Instances, depth, p.Receive);
                    break;
                case LodBatchType.Model:
                    if (_models.TryGet(batch.Asset, out var asset))
                        LodDraw.Model(_shader, asset, batch.Level, p.Shader, p.Uniforms, p.Cutoff, p.TwoSided, p.Receive, batch.Instances, depth, p.Tint.A);
                    break;
                default:
                    if (_meshes.TryGet(batch.Asset, out var mesh, out _))
                        LodDraw.Mesh(_shader, _textures, mesh, p.Material, p.Receive, batch.Instances, depth);
                    break;
            }
        }
    }

    /// <summary>Adds an object at slot <paramref name="slot"/> (a mesh level, the impostor, or culled) to its batch.</summary>
    private void AddSlot(int owner, in Item p, int slot, byte code)
    {
        if (slot < 0) return;
        if (slot < p.MeshLevels)
        {
            var level = p.Lod.GetLevel(slot);
            var color = LodDraw.WithCode(p.Tint, code);
            if (level.Model.IsValid || (slot == 0 && !level.Mesh.IsValid && p.IsModel))
            {
                var model = level.Model.IsValid ? level.Model : p.RendererModel;
                if (!_models.TryGet(model.Id, out var asset)) return;
                _batches.Add(owner, LodBatchType.Model, model.Id, slot, null, asset.Transform * p.World, color);
                return;
            }
            var mesh = level.Mesh.IsValid ? level.Mesh : p.RendererMesh;
            if (mesh.IsValid) _batches.Add(owner, LodBatchType.Mesh, mesh.Id, 0, null, p.World, color);
            return;
        }
        if (slot == p.MeshLevels && p.Atlas != null)
            _batches.Add(owner, LodBatchType.Impostor, p.Atlas.Id, 0, p.Atlas, p.World,
                LodDraw.WithCode(p.IsModel ? p.Tint : p.Material.Albedo, code));
    }

    /// <summary>Whether two items draw with the same state (only geometry, the albedo tint and the transform differ).</summary>
    private static bool SameState(in Item a, in Item b)
    {
        if (a.IsModel != b.IsModel || a.Receive != b.Receive) return false;
        if (a.IsModel)
            return a.Tint.A == b.Tint.A && a.Shader.Id == b.Shader.Id && a.Cutoff == b.Cutoff && a.TwoSided == b.TwoSided && InstanceMath.SameUniforms(a.Uniforms, b.Uniforms);
        ref readonly var x = ref a.Material;
        ref readonly var y = ref b.Material;
        return x.Shader.Id == y.Shader.Id && x.Texture.Id == y.Texture.Id && x.Emissive.Equals(y.Emissive) && x.Unlit == y.Unlit
               && x.AlphaCutoff == y.AlphaCutoff && x.TwoSided == y.TwoSided && x.Albedo.A == y.Albedo.A && InstanceMath.SameUniforms(x.Uniforms, y.Uniforms);
    }
}
