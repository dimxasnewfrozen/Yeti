using System.Numerics;
using System.Runtime.CompilerServices;
using Yeti.Backend;
using Yeti.Transforms;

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
        /// <summary>M22 S4: last frame's transform in this frame's motion data (<see cref="MotionVectors.Track"/>) when <see cref="Moving"/>.</summary>
        public int PreviousSlot;
        public bool Moving;
        /// <summary>M24 A3: how the model moves in the wind (<see cref="ModelRenderer.Wind"/>).</summary>
        public WindResponse Wind;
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
        var world = model.Transform * m;
        var motion = _shader?.Motion; // null when gathered without a renderer (tests)
        var slot = motion is { Active: true } ? motion.Track(entity, world, -1, out _) : -1; // M22 S4
        var payload = AddPayload(new Item
        {
            Transform = Matrix4x4.Transpose(world), Model = id, Tint = r.Tint, ReceiveShadows = r.ReceiveShadows,
            Shader = r.Shader, Uniforms = r.Uniforms, Cutoff = r.AlphaCutoff, TwoSided = r.TwoSided, Fade = fade,
            FadeViewers = viewers, HideShadow = !castShadows, PreviousSlot = slot, Moving = slot >= 0, Wind = r.Wind,
        });
        queue.Add(Id, payload, layer, ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((ulong)((uint)r.Shader.Id & 0xFF) << 48)
            | ((ulong)((uint)id & 0xFFFFF) << 16), r.IsTransparent,
            Vector3.Transform(bounds.Center, m), bounds.Radius * RenderQueue3D.MaxScale(m), r.CastShadows); // HideShadow per camera
    }

    /// <inheritdoc />
    public override void ReportTextures(int payload, TextureStreaming streaming, float pixelsPerUnit)
    {
        ref readonly var p = ref Payloads[payload];
        if (!_models.TryGet(p.Model, out var asset)) return;
        streaming.ReportModel(asset, 0, pixelsPerUnit * Scale(asset, p.Transform));
        streaming.ReportUniforms(p.Uniforms, pixelsPerUnit > 0f ? 0.5f / (MathF.Max(asset.Bounds.Radius, 1e-6f) * pixelsPerUnit) : 0f);
    }

    /// <summary>How much an entity scales its model, from its <paramref name="world"/> (the model's own transform included).</summary>
    internal static float Scale(ModelAsset asset, in Matrix4x4 world) =>
        RenderQueue3D.MaxScale(world) / MathF.Max(1e-6f, RenderQueue3D.MaxScale(asset.Transform));

    /// <summary>The occluder fade the current camera applies to a payload.</summary>
    private byte ViewFade(in Item p) => _occluders == null ? (byte)0 : _occluders.ForView(p.Fade, p.FadeViewers);

    /// <inheritdoc />
    /// <remarks>The model's LOD 0 meshes (what <see cref="Draw"/> draws), each with its material.</remarks>
    public override void CollectRayTracing(int payload, RayTracingScene scene)
    {
        ref readonly var p = ref Payload(payload);
        if (_models.TryGet(p.Model, out var asset))
            scene.AddModel(asset, 0, Matrix4x4.Transpose(p.Transform), p.Tint, p.Cutoff, p.TwoSided, p.Tint.A < 255 && !(p.Cutoff > 0), Id);
    }

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset)) continue;
            if (p.Moving) _shader.MeshDraw.BeginMotion(p.PreviousSlot); // M22 S4
            var windy = _shader.MeshDraw.BeginWind(p.Wind, WindMath.BoundsHeight(asset.Bounds)); // M24 A3
            DrawModel(_shader, asset.Native, asset.Native.Meshes, p.Transform, p.Tint, p.ReceiveShadows, p.Shader, p.Uniforms,
                info: asset, cutoff: p.Cutoff, twoSided: p.TwoSided, occluderFade: ViewFade(p) / 255f);
            if (windy) _shader.MeshDraw.WindResponse = Vector4.Zero;
            if (p.Moving) _shader.MeshDraw.EndMotion();
        }
    }

    /// <summary>
    /// Draws each mesh of <paramref name="model"/> (or the posed <paramref name="meshes"/>) with its material, tinted, on
    /// the device inside a camera's pass (<see cref="MeshDraw.Active"/>; nothing otherwise). The shader is the
    /// renderer's <paramref name="custom"/> one if set and loaded, else the default lit shader.
    /// </summary>
    /// <remarks>
    /// With <paramref name="boneOffset"/> ≥ 0 the meshes <paramref name="skin"/> marks as skinned draw with the skinned
    /// variant of that shader, with their bone stream and the bone texture <paramref name="bones"/>, reading their bones
    /// at that offset (GPU skinning, D-056).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    internal static void DrawModel(LitShader shader, ModelData model, MeshData[] meshes, in Matrix4x4 transform,
        Color tint, bool receiveShadows, Shader custom, in MaterialUniforms uniforms, BoneBuffers? skin = null, int boneOffset = -1,
        ModelAsset? info = null, float cutoff = 0f, bool twoSided = false, int lod = 0, float occluderFade = 0f,
        GpuTexture bones = default)
    {
        var draws = shader.MeshDraw;
        if (!draws.Active) return;
        Span<TextureBinding> textures = stackalloc TextureBinding[MeshDraw.MaterialMaps + 1]; // + the bone texture
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (info != null && !info.InLod(i, lod)) continue;
            var skinned = Skinned(skin, boneOffset, i);
            if (meshes[i].Gpu is not { } gpu || (skinned && (gpu.Bones.IsNull || bones.IsNull))) continue;
            var material = MeshMaterial(model, i);
            var program = LitProgramFor(shader, custom, skinned);
            if (boneOffset >= 0) program.SetBoneOffset(boneOffset);
            var index = MaterialIndex(model, i);
            var meshCutoff = cutoff > 0 ? cutoff : info?.Cutoff(index) ?? 0f;
            var meshTwoSided = twoSided || (info?.TwoSided(index) ?? false);
            program.SetSurface(0f, false, receiveShadows, PbrSurface.Of(material, White), meshCutoff); // M22 S2: the file's PBR inputs
            ref var map = ref material.Maps[DrawMaterial.Albedo];
            map.Color = Multiply(map.Color, tint);
            // Uniform textures go in maps 1..4 of the draw's copy of the material.
            if (!uniforms.IsEmpty) shader.ApplyUniforms(program, uniforms, ref material);
            if (occluderFade > 0f) program.SetOccluderFade(occluderFade);
            var count = MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, textures);
            if (skinned) textures[count++] = new TextureBinding(GpuSkinning.BoneSlot, bones);
            draws.Draw(gpu, program.Program, transform, map.Color, textures[..count], meshTwoSided, skinned);
            if (occluderFade > 0f) program.SetOccluderFade(0f);
            shader.Stats.MeshDraws++;
        }
    }

    /// <summary>The device's white texture (a model map that holds it has no texture of its own), or null without a device.</summary>
    internal static GpuTexture White => GpuInterop.HasDevice ? GpuInterop.Device.White : default;

    /// <summary>The material of mesh <paramref name="mesh"/>, as a draw's copy.</summary>
    internal static DrawMaterial MeshMaterial(ModelData model, int mesh) =>
        model.MaterialCount > 0 ? new DrawMaterial(model.Materials[MaterialIndex(model, mesh)])
            : DrawMaterial.Default(GpuInterop.HasDevice ? GpuInterop.Device.White : default);

    /// <summary>The material index of mesh <paramref name="mesh"/> (0 when out of range).</summary>
    internal static int MaterialIndex(ModelData model, int mesh)
    {
        var index = (uint)mesh < (uint)model.MeshMaterial.Length ? model.MeshMaterial[mesh] : 0;
        return (uint)index < (uint)model.MaterialCount ? index : 0;
    }

    /// <summary>Whether mesh <paramref name="mesh"/> draws GPU-skinned: the entity has bones in the texture and the mesh has bone attributes.</summary>
    internal static bool Skinned(BoneBuffers? skin, int boneOffset, int mesh) =>
        boneOffset >= 0 && skin != null && (uint)mesh < (uint)skin.Skinned.Length && skin.Skinned[mesh];

    /// <summary>
    /// The lit program of a model mesh: the <paramref name="custom"/> shader if loaded, else the default; the skinned
    /// variant when <paramref name="skinned"/> and it has one. (A model file never brings a shader of its own.)
    /// </summary>
    internal static LitProgram LitProgramFor(LitShader shader, Shader custom, bool skinned)
    {
        if (skinned && shader.ResolveSkinned(custom) is { } program) return program;
        if (shader.TryUse(custom, out program)) return program;
        return shader.Resolve(default); // Lighting.Shader or the built-in
    }

    /// <summary>The depth program of a model mesh, matching <see cref="LitProgramFor"/>.</summary>
    internal static DepthProgram DepthProgramFor(LitShader shader, Shader custom, bool skinned)
    {
        var depth = shader.Depth;
        if (skinned && depth.ResolveSkinned(custom) is { } program) return program;
        if (custom.IsValid) return depth.Resolve(custom);
        return depth.Resolve(default);
    }

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset) || (p.HideShadow && ViewFade(p) != 0)) continue;
            var windy = _shader.MeshDraw.BeginWind(p.Wind, WindMath.BoundsHeight(asset.Bounds)); // M24 A3: shadows move with the model
            DrawModelDepth(_shader, asset.Native, asset.Native.Meshes, p.Transform, p.Shader, p.Uniforms,
                info: asset, cutoff: p.Cutoff, twoSided: p.TwoSided);
            if (windy) _shader.MeshDraw.WindResponse = Vector4.Zero;
        }
    }

    /// <summary>
    /// Draws each mesh of <paramref name="model"/> into a shadow atlas on the device (<see cref="MeshDraw.Active"/>,
    /// M19 S7b; nothing otherwise) with the depth program its lit draw's shader implies: the <paramref name="custom"/>
    /// shader's shadow variant, else <see cref="Lighting.Shader"/>'s variant or the built-in, the cutout one for a
    /// cutout material. Skinned meshes draw with their bone stream and the bone texture <paramref name="bones"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    internal static void DrawModelDepth(LitShader shader, ModelData model, MeshData[] meshes, in Matrix4x4 transform,
        Shader custom, in MaterialUniforms uniforms, BoneBuffers? skin = null, int boneOffset = -1,
        ModelAsset? info = null, float cutoff = 0f, bool twoSided = false, int lod = 0, GpuTexture bones = default)
    {
        var depth = shader.Depth;
        if (!shader.MeshDraw.Active) return;
        Span<TextureBinding> textures = stackalloc TextureBinding[MeshDraw.MaterialMaps + 1]; // + the bone texture
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (info != null && !info.InLod(i, lod)) continue;
            var skinned = Skinned(skin, boneOffset, i);
            if (meshes[i].Gpu is not { } gpu || (skinned && (gpu.Bones.IsNull || bones.IsNull))) continue;
            var meshMaterial = MeshMaterial(model, i);
            var program = DepthProgramFor(shader, custom, skinned);
            if (boneOffset >= 0) program.SetBoneOffset(boneOffset);
            var material = depth.Material(program, uniforms);
            var index = MaterialIndex(model, i);
            var meshCutoff = cutoff > 0 ? cutoff : info?.Cutoff(index) ?? 0f;
            var meshTwoSided = twoSided || (info?.TwoSided(index) ?? false);
            if (meshCutoff > 0)
            {
                ref readonly var albedo = ref meshMaterial.Maps[DrawMaterial.Albedo];
                material = depth.CutoutMaterial(ref program, meshCutoff, albedo.Texture, albedo.Color.A);
            }
            var count = MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, textures);
            if (skinned) textures[count++] = new TextureBinding(GpuSkinning.BoneSlot, bones);
            shader.MeshDraw.Draw(gpu, program.Program, transform, material.AlbedoColor, textures[..count], meshTwoSided, skinned);
            shader.Stats.MeshDraws++;
        }
    }

    /// <summary>The product of two colours, component by component (0..255 each, rounded down).</summary>
    internal static Color Multiply(Color a, Color b) => new(
        (byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));
}
