using System.Numerics;
using Yeti.Backend;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>What a <see cref="LodBatches.Batch"/> draws.</summary>
internal enum LodBatchType : byte { Mesh, Model, Impostor }

/// <summary>
/// The instanced batches of one LOD draw: instances grouped by owner (a material or prototype), geometry type, asset and
/// level, so each camera's chosen levels batch together. Reused every draw; allocates only to grow.
/// </summary>
internal sealed class LodBatches
{
    /// <summary>The instances of one LOD level that draw together.</summary>
    internal sealed class Batch
    {
        public int Owner, Asset, Level;
        public LodBatchType Type;
        public ImpostorAtlas? Atlas;
        public InstanceData[] Items = new InstanceData[64];
        public int Count;

        /// <summary>The most pixels per unit of the asset's own space any instance shows at its nearest point (texture streaming).</summary>
        public float PixelsPerUnit;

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

    public void Add(int owner, LodBatchType type, int asset, int level, ImpostorAtlas? atlas, in Matrix4x4 world, uint color, float pixelsPerUnit = 0f)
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
            created.PixelsPerUnit = 0f;
            _index[key] = index;
        }
        var batch = _batches[index];
        if (pixelsPerUnit > batch.PixelsPerUnit) batch.PixelsPerUnit = pixelsPerUnit;
        if (batch.Count == batch.Items.Length) Array.Resize(ref batch.Items, batch.Items.Length * 2);
        ref var item = ref batch.Items[batch.Count++];
        item.World = world;
        item.Color = color;
        item.BoneOffset = 0;
    }
}

/// <summary>Draws LOD batches: a mesh with a material, a model level, instanced, lit or depth-only. Shared by entity LOD and scatter.</summary>
internal static class LodDraw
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

    /// <summary>
    /// Reports the textures <paramref name="batch"/> draws with, as finely as its nearest instance shows them: a
    /// mesh's <paramref name="material"/>, or a model's own maps with the draw's <paramref name="uniforms"/>.
    /// </summary>
    public static void Report(TextureStreaming streaming, LodBatches.Batch batch, in Material material, in MaterialUniforms uniforms, Models models, Meshes meshes)
    {
        if (batch.Type == LodBatchType.Mesh)
        {
            if (meshes.TryGet(batch.Asset, out var mesh, out var bounds)) streaming.ReportMaterial(material, mesh, bounds.Radius, batch.PixelsPerUnit);
        }
        else if (batch.Type == LodBatchType.Model && models.TryGet(batch.Asset, out var asset))
        {
            streaming.ReportModel(asset, batch.Level, batch.PixelsPerUnit);
            streaming.ReportUniforms(uniforms, 0.5f / (MathF.Max(asset.Bounds.Radius, 1e-6f) * batch.PixelsPerUnit));
        }
    }

    /// <summary>Claims every texture <paramref name="prototype"/> can draw with (<see cref="TextureStreaming.Unclaimed"/>).</summary>
    public static void Claim(TextureStreaming streaming, in ScatterPrototype prototype, Models models)
    {
        streaming.ReportMaterial(prototype.Material, null, 1f, 0f);
        for (var slot = 0; slot < prototype.Lod.LevelCount; slot++)
            if (models.TryGet(prototype.Lod.GetLevel(slot).Model.Id, out var asset)) streaming.ReportModel(asset, -1, 0f);
    }

    public static void Mesh(LitShader lit, Textures textures, MeshData native, in Material material, bool receiveShadows,
        ReadOnlySpan<InstanceData> items, bool depth) =>
        Mesh(lit, textures, native, material, new Color(255, 255, 255, material.Albedo.A), receiveShadows, items, depth);

    /// <summary>
    /// <see cref="Mesh(LitShader, Textures, MeshData, in Material, bool, ReadOnlySpan{InstanceData}, bool)"/> with the colour
    /// every instance's is multiplied by given: a model's replaced material, whose instances carry only the model's tint.
    /// </summary>
    private static void Mesh(LitShader lit, Textures? textures, MeshData native, in Material material, Color color, bool receiveShadows,
        ReadOnlySpan<InstanceData> items, bool depth)
    {
        if (items.IsEmpty) return;
        var texture = textures == null ? lit.TextureOf(material.Texture) : material.Texture.IsValid ? textures.Resolve(material.Texture.Id) : default;
        var windy = lit.MeshDraw.BeginWind(material.Wind, 0f); // Wind.DefaultHeight unless the response has its own
        if (depth)
        {
            var program = lit.Depth.Resolve(material.Shader);
            var m = lit.Depth.Material(program, material.Uniforms);
            if (material.AlphaCutoff > 0) m = lit.Depth.CutoutMaterial(ref program, material.AlphaCutoff, texture.Handle, material.Albedo.A);
            Instanced(lit, native, m, program.Program, program.CanInstance, items, material.TwoSided);
        }
        else
        {
            var program = lit.Resolve(material.Shader);
            // The instance alpha is the crossfade code, so a translucent material's alpha rides on the material colour.
            var m = lit.Material(program, material, color, texture, out var pbr);
            program.SetSurface(material.Emissive, material.Unlit, receiveShadows, pbr, material.AlphaCutoff, fade: program.CanInstance);
            lit.ApplyUniforms(program, material.Uniforms, ref m);
            Instanced(lit, native, m, program.Program, program.CanInstance, items, material.TwoSided);
        }
        if (windy) lit.MeshDraw.WindResponse = Vector4.Zero;
    }

    /// <summary>
    /// Draws level <paramref name="level"/> of a model (its meshes for that level when the file names LODs), each mesh with
    /// its own material; instance matrices already include the model's root transform.
    /// </summary>
    public static void Model(LitShader lit, ModelAsset asset, int level, Shader custom, in MaterialUniforms uniforms, float cutoff, bool twoSided,
        bool receiveShadows, ReadOnlySpan<InstanceData> items, bool depth, byte alpha = 255, MaterialSlot[]? slots = null)
    {
        if (items.IsEmpty) return;
        Material scratch = default;
        var model = asset.Native;
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (!asset.InLod(i, level)) continue;
            var index = ModelRendererKind.MaterialIndex(model, i);
            if (MaterialSlot.Find(slots, index) is >= 0 and var at)
            {
                ref readonly var own = ref Materials.Resolve(lit.Materials, slots![at].Material, ref scratch);
                Mesh(lit, null, model.Meshes[i], own, own.Albedo with { A = (byte)(own.Albedo.A * alpha / 255) }, receiveShadows, items, depth);
                continue;
            }
            var material = ModelRendererKind.MeshMaterial(model, i);
            var meshCutoff = cutoff > 0 ? cutoff : asset.Cutoff(index);
            var meshTwoSided = twoSided || asset.TwoSided(index);
            if (depth)
            {
                var program = ModelRendererKind.DepthProgramFor(lit, custom, false);
                var m = lit.Depth.Material(program, uniforms);
                if (meshCutoff > 0)
                {
                    ref readonly var albedo = ref material.Maps[DrawMaterial.Albedo];
                    m = lit.Depth.CutoutMaterial(ref program, meshCutoff, albedo.Texture, albedo.Color.A);
                }
                Instanced(lit, model.Meshes[i], m, program.Program, program.CanInstance, items, meshTwoSided);
            }
            else
            {
                var program = ModelRendererKind.LitProgramFor(lit, custom, false);
                program.SetSurface(0f, false, receiveShadows, PbrSurface.Of(material, ModelRendererKind.White), meshCutoff, fade: program.CanInstance);
                if (!uniforms.IsEmpty) lit.ApplyUniforms(program, uniforms, ref material);
                // The tint's alpha (a translucent model): the instance alpha is the crossfade code, so it goes on the material.
                ref var albedoMap = ref material.Maps[DrawMaterial.Albedo];
                if (alpha != 255) albedoMap.Color = albedoMap.Color with { A = (byte)(albedoMap.Color.A * alpha / 255) };
                Instanced(lit, model.Meshes[i], material, program.Program, program.CanInstance, items, meshTwoSided);
            }
        }
    }

    /// <summary>
    /// Draws <paramref name="mesh"/> once per item with <paramref name="material"/>, through <see cref="MeshDraw"/> inside a
    /// camera or shadow atlas on the device (<see cref="MeshDraw.Active"/>; nothing otherwise), with the culling
    /// of <paramref name="twoSided"/> in the pipeline: instanced when the program can, else one draw per item (no
    /// crossfade: the dominant level only). Shared by LOD, scatter, impostors and mesh particles.
    /// </summary>
    internal static void Instanced(LitShader lit, MeshData mesh, in DrawMaterial material, GpuProgram program, bool canInstance,
        ReadOnlySpan<InstanceData> items, bool twoSided)
    {
        var draws = lit.MeshDraw;
        if (!draws.Active || mesh.Gpu is not { } gpu) return;
        Span<TextureBinding> textures = stackalloc TextureBinding[MeshDraw.MaterialMaps];
        var albedo = material.AlbedoColor;
        if (canInstance)
        {
            // raylib's instanced draw bound maps 0..4 (InstancedDrawer); colDiffuse is the material colour.
            var count = MeshDraw.MaterialBindings(material, MeshDraw.InstancedMaps, textures);
            lit.Stats.InstancedDraws += draws.DrawInstanced(gpu, program, albedo, textures[..count], twoSided, items, lit.Instancing.MaxInstancesPerDraw);
            lit.Stats.Instances += items.Length;
            return;
        }
        var bound = MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, textures);
        foreach (ref readonly var item in items)
        {
            if (!Dominant(item.Color)) continue;
            var c = item.Color;
            var tint = ModelRendererKind.Multiply(albedo, new Color((byte)c, (byte)(c >> 8), (byte)(c >> 16), 255));
            draws.Draw(gpu, program, Matrix4x4.Transpose(item.World), tint, textures[..bound], twoSided);
            lit.Stats.MeshDraws++;
        }
    }
}

/// <summary>
/// Instances written on the GPU for one indirect draw: the per-instance stream (<see cref="InstanceData"/>) and
/// the draw's arguments (<see cref="IndirectArgs.DrawIndexedBytes"/> at <see cref="Args"/>' offset; a model's meshes take
/// consecutive entries).
/// </summary>
internal readonly record struct IndirectInstances(BufferSlice Instances, BufferSlice Args)
{
    /// <summary>The same instances with the arguments of the <paramref name="index"/>th next draw entry.</summary>
    public IndirectInstances Entry(int index) =>
        this with { Args = new BufferSlice(Args.Buffer, Args.Offset + index * IndirectArgs.DrawIndexedBytes, IndirectArgs.DrawIndexedBytes) };
}

/// <summary>Indirect twins of <see cref="LodDraw"/>'s instanced draws (GPU foliage).</summary>
internal static class LodDrawIndirect
{
    /// <summary>
    /// <see cref="LodDraw.Instanced"/> with the instances and their count from the GPU: one indirect draw. Programs that
    /// can't instance draw nothing (there is no CPU copy of the instances to draw one by one).
    /// </summary>
    internal static void Instanced(LitShader lit, MeshData mesh, in DrawMaterial material, GpuProgram program, bool canInstance,
        in IndirectInstances source, bool twoSided)
    {
        var draws = lit.MeshDraw;
        if (!draws.Active || mesh.Gpu is not { } gpu || !canInstance) return;
        Span<TextureBinding> textures = stackalloc TextureBinding[MeshDraw.MaterialMaps];
        var count = MeshDraw.MaterialBindings(material, MeshDraw.InstancedMaps, textures);
        lit.Stats.InstancedDraws += draws.DrawInstancedIndirect(gpu, program, material.AlbedoColor, textures[..count], twoSided, source.Instances, source.Args);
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
    /// <summary>The camera's <see cref="Camera3D.LayerCullDistances"/>, for kinds that cull per instance.</summary>
    public float[]? LayerCullDistances;
    /// <summary>The app's quality caps, set by the kind when it attaches.</summary>
    public RenderQuality? Quality;
    public readonly LodStates States = new();
    /// <summary>The quality tier's LOD bias multiplier, set by the kind each view.</summary>
    public float QualityBias = 1f;
    /// <summary>The quality tier's cull distance scale.</summary>
    public float CullScale = 1f;
    /// <summary>The quality tier's scatter density.</summary>
    public float Density = 1f;

    private float _pixels, _near;

    /// <summary>
    /// Pixels per world unit at the nearest point of a bounding sphere (<see cref="TextureStreaming.PixelsPerUnit"/>, for
    /// the camera of <see cref="Begin"/>).
    /// </summary>
    public float PixelsPerUnit(Vector3 center, float radius) =>
        Orthographic ? _pixels : _pixels / MathF.Max(Vector3.Distance(center, Position) - radius, _near);

    public void Begin(in CameraView view)
    {
        Position = view.Position;
        _pixels = view.Projection.M22 * view.ViewportHeight * 0.5f;
        _near = MathF.Max(view.Near, 1e-3f);
        var p = view.Projection;
        Orthographic = p.M44 != 0f;
        ProjScale = MathF.Abs(p.M22) > 0 ? MathF.Abs(p.M22) : 1f;
        Camera = view.Entity.Id;
        LayerCullDistances = view.LayerCullDistances;
        States.Use(Camera);
        QualityBias = Quality?.LodScale ?? 1f;
        CullScale = Quality?.CullScale ?? 1f;
        Density = Quality?.ScatterDensity ?? 1f;
    }

    /// <summary>
    /// Chooses the slot of an object (bounds <paramref name="center"/>, <paramref name="radius"/>, world space) for this
    /// camera. <paramref name="slot"/> ≥ 0 keys the hysteresis state, stored when <paramref name="store"/>.
    /// </summary>
    public LodChoice Choose(in LodGroup group, Lods settings, ReadOnlySpan<float> thresholds, Vector3 center, float radius, int slot, bool store)
    {
        if (!settings.Enabled) return new LodChoice { Slot = 0, Next = -1 };
        var distance = Vector3.Distance(center, Position);
        var s = LodMath.Measure(group.Metric, radius, distance, ProjScale, Orthographic, (settings.Bias > 0 ? settings.Bias : 1f) * QualityBias);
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
        var s = LodMath.Measure(group.Metric, radius, distance, ProjScale, Orthographic, (settings.Bias > 0 ? settings.Bias : 1f) * QualityBias);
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
    /// <summary>An object with LOD levels; the renderer fields used depend on <c>IsModel</c>.</summary>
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
        public MaterialSlot[]? Slots;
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
    private float _detail; // the pixels per unit of the object being added (texture streaming)
    private Materials? _materials;
    private Material _scratch;

    public override void Attach(App app, LitShader shader)
    {
        app.Resources.TryGet(out _materials);
        _meshes = app.Resources.Get<Meshes>();
        _models = app.Resources.Get<Models>();
        _textures = app.Resources.Get<Textures>();
        _lods = app.Resources.Get<Lods>();
        _view.Quality = app.Resources.TryGet<RenderQuality>(out var quality) ? quality : null;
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
        ref readonly var material = ref Materials.Resolve(_materials, r.Material, ref _scratch);
        if (material.Albedo.A == 0) return;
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
            Material = material, RendererMesh = r.Mesh, Tint = material.Albedo,
        };
        if (lod.Impostor && _lods.ImpostorsEnabled)
            item.Atlas = level0.Model.IsValid ? _impostors.Request(ImpostorSource.Of(level0.Model))
                : _impostors.Request(ImpostorSource.Of(level0.Mesh.IsValid ? level0.Mesh : r.Mesh, material));
        Finish(queue, ref item, m, bounds, layer, r.CastShadows, material.IsTransparent,
            ((material.Unlit ? 1UL : 0UL) << 57) | ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((ulong)((uint)material.Shader.Id & 0xFF) << 48)
            | ((ulong)((uint)material.Texture.Id & 0xFFF) << 36) | ((ulong)((uint)(level0.Mesh.IsValid ? level0.Mesh : r.Mesh).Id & 0xFFFFF) << 16));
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
            Slots = r.Materials,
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
    /// <remarks>Level <see cref="RayTracing.LodLevel"/> (or the last mesh level), never the impostor, as <see cref="AddSlot"/> resolves it.</remarks>
    public override void CollectRayTracing(int payload, RayTracingScene scene)
    {
        ref readonly var p = ref Payloads[payload];
        var slot = Math.Min(scene.Settings.LodLevel, Math.Max(1, p.MeshLevels) - 1);
        var level = p.Lod.GetLevel(slot);
        if (level.Model.IsValid || (slot == 0 && !level.Mesh.IsValid && p.IsModel))
        {
            var model = level.Model.IsValid ? level.Model : p.RendererModel;
            if (_models.TryGet(model.Id, out var asset))
                scene.AddModel(asset, slot, asset.Transform * p.World, p.Tint, p.Cutoff, p.TwoSided, p.Tint.A < 255 && !(p.Cutoff > 0), Id, p.Slots, _shader);
            return;
        }
        var mesh = level.Mesh.IsValid ? level.Mesh : p.RendererMesh;
        if (mesh.IsValid && _meshes.TryGet(mesh.Id, out var data, out _)) scene.Add(data, p.World, RayTracingScene.SurfaceOf(p.Material, _textures), Id);
    }

    /// <inheritdoc />
    /// <remarks>Only claims every level's textures: <see cref="DrawRun"/> reports the levels it draws.</remarks>
    public override void ReportTextures(int payload, TextureStreaming streaming, float pixelsPerUnit)
    {
        if (!streaming.Unclaimed) return;
        ref readonly var p = ref Payloads[payload];
        streaming.ReportMaterial(p.Material, null, 1f, 0f);
        streaming.ReportUniforms(p.Uniforms, 0f);
        for (var slot = 0; slot < Math.Max(1, p.MeshLevels); slot++)
        {
            var level = p.Lod.GetLevel(slot);
            var model = level.Model.IsValid ? level.Model : p.RendererModel;
            if (!_models.TryGet(model.Id, out var asset)) continue;
            streaming.ReportModel(asset, -1, 0f);
            ModelRendererKind.ReportSlots(_materials, p.Slots, asset, streaming, 0f);
        }
    }

    public override void Draw(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, false);

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run) => DrawRun(run, true);

    // Picks each item's level for this view and batches equal draws. Shadow passes don't store their choice, so they can't
    // disturb the camera's hysteresis, and draw one level at full coverage (127) instead of a cross-fade.
    private void DrawRun(ReadOnlySpan<RenderItem3D> run, bool depth)
    {
        var payloads = Payloads;
        _batches.Reset();
        _detail = 0f;
        var streaming = !depth && _textures.Streaming is { Reporting: true } reporting ? reporting : null;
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
            if (streaming != null) _detail = _view.PixelsPerUnit(p.Center, p.Radius) * RenderQueue3D.MaxScale(p.World);
            AddSlot(owner, p, choice.Slot, LodMath.WithOccluderFade(choice.PrimaryCode, fade));
            if (choice.Fade > 0 && choice.Next >= 0) AddSlot(owner, p, choice.Next, LodMath.WithOccluderFade(choice.NextCode, fade));
        }
        for (var b = 0; b < _batches.Count; b++)
        {
            var batch = _batches[b];
            ref readonly var p = ref payloads[batch.Owner];
            if (streaming != null) LodDraw.Report(streaming, batch, p.Material, p.Uniforms, _models, _meshes);
            switch (batch.Type)
            {
                case LodBatchType.Impostor:
                    _impostors.Draw(_shader, batch.Atlas!, batch.Instances, depth, p.Receive);
                    break;
                case LodBatchType.Model:
                    if (_models.TryGet(batch.Asset, out var asset))
                    {
                        if (streaming != null) ModelRendererKind.ReportSlots(_materials, p.Slots, asset, streaming, batch.PixelsPerUnit);
                        LodDraw.Model(_shader, asset, batch.Level, p.Shader, p.Uniforms, p.Cutoff, p.TwoSided, p.Receive, batch.Instances, depth, p.Tint.A, p.Slots);
                    }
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
                _batches.Add(owner, LodBatchType.Model, model.Id, slot, null, asset.Transform * p.World, color, _detail);
                return;
            }
            var mesh = level.Mesh.IsValid ? level.Mesh : p.RendererMesh;
            if (mesh.IsValid) _batches.Add(owner, LodBatchType.Mesh, mesh.Id, 0, null, p.World, color, _detail);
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
            return a.Tint.A == b.Tint.A && a.Shader.Id == b.Shader.Id && a.Cutoff == b.Cutoff && a.TwoSided == b.TwoSided && InstanceMath.SameUniforms(a.Uniforms, b.Uniforms)
                   && MaterialSlot.Same(a.Slots, b.Slots);
        ref readonly var x = ref a.Material;
        ref readonly var y = ref b.Material;
        return x.Shader.Id == y.Shader.Id && x.Texture.Id == y.Texture.Id && x.Emissive.Equals(y.Emissive) && x.Unlit == y.Unlit
               && x.AlphaCutoff == y.AlphaCutoff && x.TwoSided == y.TwoSided && x.Albedo.A == y.Albedo.A && InstanceMath.SameUniforms(x.Uniforms, y.Uniforms)
               && x.SamePbr(y) && WindMath.Same(x.Wind, y.Wind);
    }
}
