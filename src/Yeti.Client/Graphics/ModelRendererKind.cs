using System.Numerics;
using System.Runtime.CompilerServices;
using Raylib_cs;
using Yeti.Transforms;
using RlColor = Raylib_cs.Color;
using RlMaterial = Raylib_cs.Material;
using RlModel = Raylib_cs.Model;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>Gathers and draws <see cref="ModelRenderer"/>s (each mesh with its own material).</summary>
internal sealed class ModelRendererKind : RenderableKind3D<ModelRendererKind.Item>
{
    internal struct Item
    {
        /// <summary>Model root transform times the entity's, in raylib's (transposed) order.</summary>
        public Matrix4x4 Transform;
        public int Model;
        public Color Tint;
        public bool ReceiveShadows;
        public Shader Shader;
        public MaterialUniforms Uniforms;
        public float Cutoff;
        public bool TwoSided;
        /// <summary>The camera-occluder fade, 0 (none) to 255 (gone), for the cameras in <see cref="FadeViewers"/>.</summary>
        public byte Fade;
        public ushort FadeViewers;
        public bool HideShadow;
    }

    private Models _models = null!;
    private LitShader _shader = null!;
    private CameraOccluders? _occluders;
    private Query<RenderMatrix, ModelRenderer> _plain = null!;
    private Query<RenderMatrix, ModelRenderer, DrawOrder> _ordered = null!;

    /// <summary>Whether <see cref="AnimatedModelKind"/> draws entities with an <see cref="Animator"/> (false when animation is left out).</summary>
    public bool SkipAnimated { get; init; } = true;

    public override void Attach(App app, LitShader shader)
    {
        _models = app.Resources.Get<Models>();
        _shader = shader;
        app.Resources.TryGet(out _occluders);
        _plain = app.World.Query<RenderMatrix, ModelRenderer>().Without<DrawOrder>().Without<LodGroup>(); // LodGroup: LodRendererKind
        _ordered = app.World.Query<RenderMatrix, ModelRenderer, DrawOrder>().Without<LodGroup>();
        if (!SkipAnimated) return;
        _plain = _plain.Without<Animator>(); // animated: AnimatedModelKind
        _ordered = _ordered.Without<Animator>();
    }

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2; var ids = chunk.Entities.Ids;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], 0, ids[i]);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2; var os = chunk.Span3; var ids = chunk.Entities.Ids;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], os[i].Layer, ids[i]);
        }
    }

    private void Add(RenderQueue3D queue, in Matrix4x4 m, in ModelRenderer r, int layer, int entity)
    {
        var id = r.Model.Id;
        if (r.Tint.A == 0 || !_models.TryGet(id, out var model)) return;
        var bounds = model.Bounds;
        var castShadows = true;
        ushort viewers = 0;
        var fade = _occluders?.RawFadeOf(entity, out castShadows, out viewers) ?? 0;
        var payload = AddPayload(new Item
        {
            Transform = Matrix4x4.Transpose(model.Transform * m), Model = id, Tint = r.Tint, ReceiveShadows = r.ReceiveShadows,
            Shader = r.Shader, Uniforms = r.Uniforms, Cutoff = r.AlphaCutoff, TwoSided = r.TwoSided, Fade = fade,
            FadeViewers = viewers, HideShadow = !castShadows,
        });
        queue.Add(Id, payload, layer, ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((ulong)((uint)r.Shader.Id & 0xFF) << 48)
            | ((ulong)((uint)id & 0xFFFFF) << 16), r.IsTransparent,
            Vector3.Transform(bounds.Center, m), bounds.Radius * RenderQueue3D.MaxScale(m), r.CastShadows); // HideShadow per camera
    }

    /// <summary>The occluder fade the current camera applies to a payload.</summary>
    private byte ViewFade(in Item p) => _occluders == null ? (byte)0 : _occluders.ForView(p.Fade, p.FadeViewers);

    /// <inheritdoc />
    public override bool UsesDevice => true; // M19 S7a: lit draws through MeshDraw; S7b: shadow casters too

    public override unsafe void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset)) continue;
            DrawModel(_shader, asset.Native, asset.Native.Meshes, p.Transform, p.Tint, p.ReceiveShadows, p.Shader, p.Uniforms,
                info: asset, cutoff: p.Cutoff, twoSided: p.TwoSided, occluderFade: ViewFade(p) / 255f);
        }
    }

    /// <summary>
    /// Draws each mesh of <paramref name="model"/> (or the posed <paramref name="meshes"/>) with its material, tinted. The
    /// shader is the renderer's <paramref name="custom"/> one if set and loaded, else the material's own if the model
    /// file brought one (raylib's default shader doesn't count), else the default lit shader.
    /// </summary>
    /// <remarks>
    /// With <paramref name="boneOffset"/> ≥ 0 the meshes <paramref name="skin"/> marks as skinned draw with the skinned
    /// variant of that shader, reading their bones from the bone texture at that offset (GPU skinning, D-056).
    /// <para>Inside a camera pass with the device path on (<see cref="MeshDraw.Active"/>) the meshes draw through
    /// <see cref="MeshDraw"/>, skinned ones with their bone stream and the bone texture <paramref name="bones"/> (S7c);
    /// any whose buffers or textures aren't on the device through raylib.</para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    internal static unsafe void DrawModel(LitShader shader, in RlModel model, Raylib_cs.Mesh* meshes, in Matrix4x4 transform,
        Color tint, bool receiveShadows, Shader custom, in MaterialUniforms uniforms, BoneBuffers? skin = null, int boneOffset = -1,
        ModelAsset? info = null, float cutoff = 0f, bool twoSided = false, int lod = 0, float occluderFade = 0f,
        Yeti.Backend.GpuTexture bones = default)
    {
        var draws = shader.MeshDraw;
        var device = draws.Active;
        Span<Yeti.Backend.TextureBinding> textures = stackalloc Yeti.Backend.TextureBinding[MeshDraw.MaterialMaps + 1]; // + the bone texture
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (info != null && !info.InLod(i, lod)) continue;
            var material = MeshMaterial(model, i);
            var skinned = Skinned(skin, boneOffset, i);
            var program = LitProgramFor(shader, material, custom, skinned);
            if (boneOffset >= 0) program.SetBoneOffset(boneOffset);
            var index = MaterialIndex(model, i);
            var meshCutoff = cutoff > 0 ? cutoff : info?.Cutoff(index) ?? 0f;
            var meshTwoSided = twoSided || (info?.TwoSided(index) ?? false);
            program.SetSurface(0f, false, receiveShadows, meshCutoff);
            var gpu = device && GpuInterop.TryGet(meshes[i].VaoId, out var g) && (!skinned || (!g.Bones.IsNull && !bones.IsNull)) ? g : null;
            if (meshTwoSided && gpu == null) Renderer3D.SetTwoSided(true); // on the device it is the pipeline's culling
            material.Shader = program.Shader;
            ref var map = ref material.Maps[(int)MaterialMapIndex.Albedo];
            var original = map.Color;
            map.Color = Multiply(original, tint);
            // Uniform textures go in maps 1..4 of the model's own material: save and restore them around the draw.
            var saved = default(SavedMaps);
            var hasUniforms = !uniforms.IsEmpty;
            if (hasUniforms)
                for (var k = 0; k < MaterialUniforms.Capacity; k++) saved[k] = material.Maps[1 + k].Texture;
            var bound = hasUniforms ? shader.ApplyUniforms(program, uniforms, ref material) : 0;
            if (occluderFade > 0f) program.SetOccluderFade(occluderFade);
            var count = gpu != null ? MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, textures) : -1;
            if (count >= 0)
            {
                if (skinned) textures[count++] = new Yeti.Backend.TextureBinding(GpuSkinning.BoneSlot, bones);
                draws.Draw(gpu!, program.Program, transform, new Color(map.Color.R, map.Color.G, map.Color.B, map.Color.A), textures[..count], meshTwoSided,
                    skinned);
            }
            else if (skinned && device)
            {
                // A skinned mesh raylib draws in the middle of the device's: raylib binds the bone texture for it.
                MeshDraw.ToRaylib();
                GpuSkinning.BindForRaylib(bones, true);
                MeshDraw.DrawRaylib(meshes[i], material, transform, meshTwoSided && gpu != null);
                GpuSkinning.BindForRaylib(bones, false);
            }
            else MeshDraw.DrawRaylib(meshes[i], material, transform, meshTwoSided && gpu != null);
            if (occluderFade > 0f) program.SetOccluderFade(0f);
            shader.Stats.MeshDraws++;
            if (meshTwoSided && gpu == null) Renderer3D.SetTwoSided(false);
            if (bound != 0)
                for (var k = 0; k < MaterialUniforms.Capacity; k++) material.Maps[1 + k].Texture = saved[k];
            map.Color = original;
        }
    }

    /// <summary>The material of mesh <paramref name="mesh"/> (a copy of the struct; its maps are the model's).</summary>
    internal static unsafe RlMaterial MeshMaterial(in RlModel model, int mesh) => model.Materials[MaterialIndex(model, mesh)];

    /// <summary>The raylib material index of mesh <paramref name="mesh"/> (0 when out of range).</summary>
    internal static unsafe int MaterialIndex(in RlModel model, int mesh)
    {
        var index = model.MeshMaterial != null ? model.MeshMaterial[mesh] : 0;
        return (uint)index < (uint)model.MaterialCount ? index : 0;
    }

    /// <summary>Whether mesh <paramref name="mesh"/> draws GPU-skinned: the entity has bones in the texture and the mesh has bone attributes.</summary>
    internal static bool Skinned(BoneBuffers? skin, int boneOffset, int mesh) =>
        boneOffset >= 0 && skin != null && (uint)mesh < (uint)skin.Skinned.Length && skin.Skinned[mesh];

    /// <summary>
    /// The lit program of a model mesh: the <paramref name="custom"/> shader if loaded, else the default; the skinned
    /// variant when <paramref name="skinned"/> and it has one. (A model file never brings a shader of its own: raylib's
    /// loader gives every material its default shader, which doesn't count. <paramref name="material"/> is kept for the
    /// importer of M20.)
    /// </summary>
    internal static LitProgram LitProgramFor(LitShader shader, in RlMaterial material, Shader custom, bool skinned)
    {
        _ = material;
        if (skinned && shader.ResolveSkinned(custom) is { } program) return program;
        if (shader.TryUse(custom, out program)) return program;
        return shader.Resolve(default); // Lighting.Shader or the built-in
    }

    /// <summary>The depth program of a model mesh, matching <see cref="LitProgramFor"/>.</summary>
    internal static DepthProgram DepthProgramFor(LitShader shader, in RlMaterial material, Shader custom, bool skinned)
    {
        _ = material;
        var depth = shader.Depth;
        if (skinned && depth.ResolveSkinned(custom) is { } program) return program;
        if (custom.IsValid) return depth.Resolve(custom);
        return depth.Resolve(default);
    }

    [System.Runtime.CompilerServices.InlineArray(MaterialUniforms.Capacity)]
    internal struct SavedMaps
    {
        private RlTexture _element;
    }

    public override unsafe void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset) || (p.HideShadow && ViewFade(p) != 0)) continue;
            DrawModelDepth(_shader, asset.Native, asset.Native.Meshes, p.Transform, p.Shader, p.Uniforms,
                info: asset, cutoff: p.Cutoff, twoSided: p.TwoSided);
        }
    }

    /// <summary>
    /// Draws each mesh of <paramref name="model"/> into a shadow map with the depth program its lit draw's shader
    /// implies: the <paramref name="custom"/> shader's shadow variant, the built-in one for a material that brought its
    /// own shader, else <see cref="Lighting.Shader"/>'s variant or the built-in. In a shadow atlas on the device
    /// (<see cref="MeshDraw.Active"/>, M19 S7b) the meshes draw through <see cref="MeshDraw"/>; skinned meshes, and any
    /// whose buffers or textures aren't on the device, through raylib.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    internal static unsafe void DrawModelDepth(LitShader shader, in RlModel model, Raylib_cs.Mesh* meshes, in Matrix4x4 transform,
        Shader custom, in MaterialUniforms uniforms, BoneBuffers? skin = null, int boneOffset = -1,
        ModelAsset? info = null, float cutoff = 0f, bool twoSided = false, int lod = 0, Yeti.Backend.GpuTexture bones = default)
    {
        var depth = shader.Depth;
        var device = shader.MeshDraw.Active;
        Span<Yeti.Backend.TextureBinding> textures = stackalloc Yeti.Backend.TextureBinding[MeshDraw.MaterialMaps + 1]; // + the bone texture
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (info != null && !info.InLod(i, lod)) continue;
            var meshMaterial = MeshMaterial(model, i);
            var skinned = Skinned(skin, boneOffset, i);
            var program = DepthProgramFor(shader, meshMaterial, custom, skinned);
            if (boneOffset >= 0) program.SetBoneOffset(boneOffset);
            var material = depth.Material(program, uniforms);
            var index = MaterialIndex(model, i);
            var meshCutoff = cutoff > 0 ? cutoff : info?.Cutoff(index) ?? 0f;
            var meshTwoSided = twoSided || (info?.TwoSided(index) ?? false);
            if (meshCutoff > 0)
            {
                ref readonly var albedo = ref meshMaterial.Maps[(int)MaterialMapIndex.Albedo];
                material = depth.CutoutMaterial(ref program, meshCutoff, albedo.Texture, albedo.Color.A);
            }
            // M19 S7d: skinned meshes too, with their bone stream and the bone texture (S7c's), when given one.
            var gpu = device && GpuInterop.TryGet(meshes[i].VaoId, out var g) && (!skinned || (!g.Bones.IsNull && !bones.IsNull)) ? g : null;
            var count = gpu != null ? MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, textures) : -1;
            if (count >= 0)
            {
                if (skinned) textures[count++] = new Yeti.Backend.TextureBinding(GpuSkinning.BoneSlot, bones);
                shader.MeshDraw.Draw(gpu!, program.Program, transform, MeshDraw.Albedo(material), textures[..count], meshTwoSided, skinned);
            }
            else
            {
                if (meshTwoSided) Renderer3D.SetTwoSided(true);
                if (device)
                {
                    MeshDraw.ToRaylib(); // hands the context to raylib first
                    if (skinned) GpuSkinning.BindForRaylib(bones, true);
                    MeshDraw.DrawRaylib(meshes[i], material, transform);
                    if (skinned) GpuSkinning.BindForRaylib(bones, false);
                }
                else Raylib.DrawMesh(meshes[i], material, transform); // a kind raylib draws (it has the context)
                if (meshTwoSided) Renderer3D.SetTwoSided(false);
            }
            shader.Stats.MeshDraws++;
        }
    }

    internal static RlColor Multiply(RlColor a, Color b) => new(
        (byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));
}
