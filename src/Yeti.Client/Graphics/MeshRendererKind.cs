using System.Numerics;
using System.Runtime.CompilerServices;
using Yeti.Transforms;
using RlMaterial = Raylib_cs.Material;

namespace Yeti.Graphics;

/// <summary>Gathers and draws <see cref="MeshRenderer"/>s.</summary>
internal sealed class MeshRendererKind : RenderableKind3D<MeshRendererKind.Item>
{
    internal struct Item
    {
        /// <summary>Model matrix in raylib's (transposed) order.</summary>
        public Matrix4x4 Transform;
        public int Mesh;
        public Material Material;
        public bool ReceiveShadows;
        /// <summary>The camera-occluder fade, 0 (none) to 255 (gone), for the cameras in <see cref="FadeViewers"/>.</summary>
        public byte Fade;
        /// <summary>The viewer bits of the cameras that see <see cref="Fade"/> (<see cref="CameraOccluders.ForView"/>).</summary>
        public ushort FadeViewers;
        /// <summary>Whether it casts no shadow in the cameras that see its fade (cut away, without <see cref="CameraOccluder.CastShadowsWhenHidden"/>).</summary>
        public bool HideShadow;
    }

    private Meshes _meshes = null!;
    private CameraOccluders? _occluders;
    private Textures _textures = null!;
    private LitShader _shader = null!;
    private Query<RenderMatrix, MeshRenderer> _plain = null!;
    private Query<RenderMatrix, MeshRenderer, DrawOrder> _ordered = null!;
    private InstanceData[] _instances = new InstanceData[256];

    public override void Attach(App app, LitShader shader)
    {
        _meshes = app.Resources.Get<Meshes>();
        _textures = app.Resources.Get<Textures>();
        _shader = shader;
        app.Resources.TryGet(out _occluders);
        _plain = app.World.Query<RenderMatrix, MeshRenderer>().Without<DrawOrder>().Without<LodGroup>(); // LodGroup: LodRendererKind
        _ordered = app.World.Query<RenderMatrix, MeshRenderer, DrawOrder>().Without<LodGroup>();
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

    private void Add(RenderQueue3D queue, in Matrix4x4 m, in MeshRenderer r, int layer, int entity)
    {
        if (r.Material.Albedo.A == 0 || !_meshes.TryGet(r.Mesh.Id, out _, out var bounds)) return;
        var castShadows = true;
        ushort viewers = 0;
        var fade = _occluders?.RawFadeOf(entity, out castShadows, out viewers) ?? 0;
        var payload = AddPayload(new Item
        {
            Transform = Matrix4x4.Transpose(m), Mesh = r.Mesh.Id, Material = r.Material, ReceiveShadows = r.ReceiveShadows,
            Fade = fade, FadeViewers = viewers, HideShadow = !castShadows,
        });
        // M18 phase B: the occluder fade in the low bits, so faded renderers sort (and batch) apart from the rest.
        var batch = ((r.Material.Unlit ? 1UL : 0UL) << 57) | ((r.ReceiveShadows ? 0UL : 1UL) << 56)
                    | ((ulong)((uint)r.Material.Shader.Id & 0xFF) << 48)
                    | ((ulong)((uint)r.Material.Texture.Id & 0xFFF) << 36) | ((ulong)((uint)r.Mesh.Id & 0xFFFFF) << 16) | ((ulong)fade << 8);
        queue.Add(Id, payload, layer, batch, r.Material.IsTransparent,
            Vector3.Transform(bounds.Center, m), bounds.Radius * RenderQueue3D.MaxScale(m), r.CastShadows); // HideShadow per camera
    }

    /// <summary>The occluder fade the current camera applies to a payload.</summary>
    private byte ViewFade(in Item p) => _occluders == null ? (byte)0 : _occluders.ForView(p.Fade, p.FadeViewers);

    /// <inheritdoc />
    public override bool UsesDevice => true; // M19 S7a: lit draws through MeshDraw; S7b: shadow casters too

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        var instancing = _shader.Instancing;
        var stats = _shader.Stats;
        var payloads = Payloads;
        var device = _shader.MeshDraw.Active;
        Span<Yeti.Backend.TextureBinding> textures = stackalloc Yeti.Backend.TextureBinding[MeshDraw.MaterialMaps];
        for (var i = 0; i < run.Length;)
        {
            var end = instancing.Enabled ? BatchEnd(run, payloads, i, false) : i + 1;
            ref readonly var p = ref payloads[run[i].Payload];
            if (!_meshes.TryGet(p.Mesh, out var mesh, out _))
            {
                i = end;
                continue;
            }
            var gpu = device && GpuInterop.TryGet(mesh.VaoId, out var g) ? g : null;
            var texture = p.Material.Texture.IsValid ? _textures.Resolve(p.Material.Texture.Id) : default;
            var program = _shader.Resolve(p.Material.Shader);
            program.SetSurface(p.Material.Emissive, p.Material.Unlit, p.ReceiveShadows, p.Material.AlphaCutoff);
            var fade = ViewFade(p);
            if (fade != 0) program.SetOccluderFade(fade / 255f); // the whole batch has the same fade and viewers (SameBatch)
            var twoSided = p.Material.TwoSided;
            if (twoSided && gpu == null) Renderer3D.SetTwoSided(true); // on the device it is the pipeline's culling
            if (end - i >= instancing.MinBatchSize && program.CanInstance)
            {
                // One draw for the batch: the albedo of each renderer becomes its instance tint.
                var material = _shader.Material(program, Raylib_cs.Color.White, texture);
                var bound = _shader.ApplyUniforms(program, p.Material.Uniforms, ref material);
                var count = gpu != null ? MeshDraw.MaterialBindings(material, MeshDraw.InstancedMaps, textures) : -1;
                if (count >= 0) DrawInstancedOnDevice(gpu!, program.Program, textures[..count], twoSided, run[i..end], payloads);
                else DrawInstanced(mesh, material, program.Program, run[i..end], payloads, true, twoSided && gpu != null);
                if (bound != 0) _shader.ClearUniformTextures(bound);
            }
            else
            {
                for (var k = i; k < end; k++)
                {
                    ref readonly var q = ref payloads[run[k].Payload];
                    var material = _shader.Material(program, q.Material.Albedo.ToRaylib(), texture);
                    var bound = _shader.ApplyUniforms(program, q.Material.Uniforms, ref material);
                    var count = gpu != null ? MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, textures) : -1;
                    if (count >= 0) _shader.MeshDraw.Draw(gpu!, program.Program, q.Transform, q.Material.Albedo, textures[..count], twoSided);
                    else MeshDraw.DrawRaylib(mesh, material, q.Transform, twoSided && gpu != null);
                    if (bound != 0) _shader.ClearUniformTextures(bound);
                }
                stats.MeshDraws += end - i;
            }
            if (twoSided && gpu == null) Renderer3D.SetTwoSided(false);
            if (fade != 0) program.SetOccluderFade(0f);
            i = end;
        }
    }

    /// <summary>A batch as one instanced device draw (split by <see cref="Instancing.MaxInstancesPerDraw"/> with <c>firstInstance</c>).</summary>
    private void DrawInstancedOnDevice(MeshGpu mesh, GpuProgram program, ReadOnlySpan<Yeti.Backend.TextureBinding> textures, bool twoSided,
        ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads)
    {
        if (_instances.Length < batch.Length) _instances = new InstanceData[Math.Max(batch.Length, _instances.Length * 2)];
        for (var k = 0; k < batch.Length; k++)
        {
            ref readonly var q = ref payloads[batch[k].Payload];
            _instances[k].World = Matrix4x4.Transpose(q.Transform); // back to System.Numerics order
            _instances[k].Color = InstanceData.Pack(q.Material.Albedo);
            _instances[k].BoneOffset = 0;
        }
        var calls = _shader.MeshDraw.DrawInstanced(mesh, program, Color.White, textures, twoSided, _instances.AsSpan(0, batch.Length),
            _shader.Instancing.MaxInstancesPerDraw);
        _shader.Stats.InstancedDraws += calls;
        _shader.Stats.Instances += batch.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth)
    {
        var instancing = _shader.Instancing;
        var payloads = Payloads;
        var device = _shader.MeshDraw.Active; // M19 S7b: the atlas pass on the device
        Span<Yeti.Backend.TextureBinding> textures = stackalloc Yeti.Backend.TextureBinding[MeshDraw.MaterialMaps];
        for (var i = 0; i < run.Length;)
        {
            var end = instancing.Enabled ? BatchEnd(run, payloads, i, true) : i + 1;
            ref readonly var p = ref payloads[run[i].Payload];
            if (!_meshes.TryGet(p.Mesh, out var mesh, out _) || (p.HideShadow && ViewFade(p) != 0))
            {
                i = end; // the batch shares HideShadow and viewers (SameBatch)
                continue;
            }
            var program = _shader.Depth.Resolve(p.Material.Shader);
            var material = _shader.Depth.Material(program, p.Material.Uniforms);
            if (p.Material.AlphaCutoff > 0)
            {
                var texture = p.Material.Texture.IsValid ? _textures.Resolve(p.Material.Texture.Id) : default;
                material = _shader.Depth.CutoutMaterial(ref program, p.Material.AlphaCutoff, texture, p.Material.Albedo.A);
            }
            var twoSided = p.Material.TwoSided;
            var gpu = device && GpuInterop.TryGet(mesh.VaoId, out var g) ? g : null;
            if (twoSided && gpu == null) Renderer3D.SetTwoSided(true); // on the device it is the pipeline's culling
            var albedo = MeshDraw.Albedo(material);
            if (end - i >= instancing.MinBatchSize && program.CanInstance)
            {
                var count = gpu != null ? MeshDraw.MaterialBindings(material, MeshDraw.InstancedMaps, textures) : -1;
                if (count >= 0) DrawDepthInstancedOnDevice(gpu!, program.Program, albedo, textures[..count], twoSided, run[i..end], payloads);
                else DrawInstanced(mesh, material, program.Program, run[i..end], payloads, false, twoSided && gpu != null);
            }
            else
            {
                var count = gpu != null ? MeshDraw.MaterialBindings(material, MeshDraw.MaterialMaps, textures) : -1;
                for (var k = i; k < end; k++)
                {
                    if (count >= 0) _shader.MeshDraw.Draw(gpu!, program.Program, payloads[run[k].Payload].Transform, albedo, textures[..count], twoSided);
                    else MeshDraw.DrawRaylib(mesh, material, payloads[run[k].Payload].Transform, twoSided && gpu != null);
                }
                _shader.Stats.MeshDraws += end - i;
            }
            if (twoSided && gpu == null) Renderer3D.SetTwoSided(false);
            i = end;
        }
    }

    /// <summary>A shadow-casting batch as one instanced device draw (untinted: the depth shaders ignore the tint).</summary>
    private void DrawDepthInstancedOnDevice(MeshGpu mesh, GpuProgram program, Color albedo, ReadOnlySpan<Yeti.Backend.TextureBinding> textures,
        bool twoSided, ReadOnlySpan<RenderItem3D> batch, ReadOnlySpan<Item> payloads)
    {
        if (_instances.Length < batch.Length) _instances = new InstanceData[Math.Max(batch.Length, _instances.Length * 2)];
        for (var k = 0; k < batch.Length; k++)
        {
            _instances[k].World = Matrix4x4.Transpose(payloads[batch[k].Payload].Transform); // back to System.Numerics order
            _instances[k].Color = uint.MaxValue;
            _instances[k].BoneOffset = 0;
        }
        _shader.Stats.InstancedDraws += _shader.MeshDraw.DrawInstanced(mesh, program, albedo, textures, twoSided, _instances.AsSpan(0, batch.Length),
            _shader.Instancing.MaxInstancesPerDraw);
        _shader.Stats.Instances += batch.Length;
    }

    /// <summary>A batch through raylib's instanced path (the shadow pass; a lit batch the device can't draw, with culling off around it when <paramref name="twoSided"/>).</summary>
    private void DrawInstanced(in Raylib_cs.Mesh mesh, in RlMaterial material, GpuProgram program, ReadOnlySpan<RenderItem3D> batch,
        ReadOnlySpan<Item> payloads, bool tint, bool twoSided)
    {
        MeshDraw.ToRaylib();
        if (twoSided) Renderer3D.SetTwoSided(true);
        var max = _shader.Instancing.MaxInstancesPerDraw;
        if (_instances.Length < Math.Min(batch.Length, max)) _instances = new InstanceData[Math.Min(Math.Max(batch.Length, _instances.Length * 2), max)];
        for (var start = 0; start < batch.Length; start += max)
        {
            var n = Math.Min(max, batch.Length - start);
            for (var k = 0; k < n; k++)
            {
                ref readonly var q = ref payloads[batch[start + k].Payload];
                _instances[k].World = Matrix4x4.Transpose(q.Transform); // back to System.Numerics order
                _instances[k].Color = tint ? InstanceData.Pack(q.Material.Albedo) : uint.MaxValue;
            }
            _shader.Instancer.Draw(mesh, material, program, _instances.AsSpan(0, n));
            _shader.Stats.InstancedDraws++;
            _shader.Stats.Instances += n;
        }
        if (twoSided) Renderer3D.SetTwoSided(false);
    }

    /// <summary>
    /// Where the instancing batch starting at <paramref name="start"/> ends: the following items of
    /// <paramref name="run"/> that are opaque and <see cref="SameBatch"/> as it. A transparent item is a batch of one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    internal static int BatchEnd(ReadOnlySpan<RenderItem3D> run, ReadOnlySpan<Item> payloads, int start, bool depth)
    {
        var end = start + 1;
        if (run[start].Transparent) return end;
        ref readonly var first = ref payloads[run[start].Payload];
        while (end < run.Length && !run[end].Transparent && SameBatch(first, payloads[run[end].Payload], depth)) end++;
        return end;
    }

    /// <summary>
    /// Whether two renderers can share an instanced draw: same mesh, shader and uniforms; for the lit pass also the
    /// same texture, emissive, unlit and shadow receiving (the albedo may differ: it is the instance tint).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    internal static bool SameBatch(in Item a, in Item b, bool depth)
    {
        if (a.Mesh != b.Mesh || a.Material.Shader.Id != b.Material.Shader.Id || !InstanceMath.SameUniforms(a.Material.Uniforms, b.Material.Uniforms)
            || a.Material.AlphaCutoff != b.Material.AlphaCutoff || a.Material.TwoSided != b.Material.TwoSided)
            return false;
        if (a.Material.AlphaCutoff > 0 && (a.Material.Texture.Id != b.Material.Texture.Id || a.Material.Albedo.A != b.Material.Albedo.A))
            return false; // the cutout depth pass reads the texture and the albedo alpha
        if (a.HideShadow != b.HideShadow || ((a.HideShadow || a.Fade != 0) && a.FadeViewers != b.FadeViewers))
            return false; // the occluder fade (and a hidden shadow) applies per camera, to the whole batch
        return depth || (a.Material.Texture.Id == b.Material.Texture.Id && a.Material.Emissive.Equals(b.Material.Emissive)
                         && a.Material.Unlit == b.Material.Unlit && a.ReceiveShadows == b.ReceiveShadows && a.Fade == b.Fade);
    }
}
