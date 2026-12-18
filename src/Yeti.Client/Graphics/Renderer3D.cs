using System.Numerics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Transforms;
using RlCamera3D = Raylib_cs.Camera3D;
using RlColor = Raylib_cs.Color;
using RlMaterial = Raylib_cs.Material;
using RlModel = Raylib_cs.Model;
using RlShader = Raylib_cs.Shader;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>One 3D thing to draw this frame. Culling and sorting only look at this struct.</summary>
internal struct RenderItem3D
{
    /// <summary>Opaque batch key: kind (6 bits) | state (e.g. unlit, texture) | mesh/model id.</summary>
    public ulong SortKey;

    /// <summary>Gather index, the tie-breaker for a stable order.</summary>
    public int Sequence;

    /// <summary>Index of the <see cref="RenderableKind3D"/>.</summary>
    public int Kind;

    /// <summary>Index into the kind's payload.</summary>
    public int Payload;

    /// <summary><c>1u &lt;&lt; layer</c>, tested against the camera's layer mask.</summary>
    public uint LayerBit;

    /// <summary>Whether it draws in the transparent pass (back to front).</summary>
    public bool Transparent;

    /// <summary>Whether it draws into the shadow map (opaque casters only).</summary>
    public bool CastShadows;

    /// <summary>World-space bounding sphere, for frustum culling.</summary>
    public Vector3 Center;

    public float Radius;

    /// <summary>Distance along the camera's forward axis; set per camera for transparent sorting.</summary>
    public float Depth;
}

/// <summary>The frame's gathered 3D items. Reused across frames.</summary>
internal sealed class RenderQueue3D
{
    private RenderItem3D[] _items = new RenderItem3D[256];

    public int Count { get; private set; }

    public ReadOnlySpan<RenderItem3D> Items => _items.AsSpan(0, Count);

    public void Clear() => Count = 0;

    public void Add(int kind, int payload, int layer, ulong batch, bool transparent, Vector3 center, float radius, bool castShadows = false)
    {
        if (Count == _items.Length) Array.Resize(ref _items, _items.Length * 2);
        _items[Count] = new RenderItem3D
        {
            SortKey = ((ulong)(uint)kind << 58) | (batch & ((1UL << 58) - 1)),
            Sequence = Count,
            Kind = kind,
            Payload = payload,
            LayerBit = 1u << Math.Clamp(layer, 0, 31),
            Transparent = transparent,
            CastShadows = castShadows && !transparent,
            Center = center,
            Radius = radius,
        };
        Count++;
    }

    /// <summary>
    /// How much a row-vector matrix stretches any direction at most (its 3x3 spectral norm), for scaling bounding
    /// radii. Exact for any rotation and scale combination, including a rotated child of a non-uniformly scaled
    /// parent, where the largest row length would underestimate. Closed-form largest eigenvalue of M·Mᵀ; no allocation.
    /// </summary>
    public static float MaxScale(in Matrix4x4 m)
    {
        // B = M·Mᵀ (symmetric); |v·M|² = v·B·vᵀ, so the max stretch is sqrt(λmax(B)).
        double b11 = (double)m.M11 * m.M11 + (double)m.M12 * m.M12 + (double)m.M13 * m.M13;
        double b22 = (double)m.M21 * m.M21 + (double)m.M22 * m.M22 + (double)m.M23 * m.M23;
        double b33 = (double)m.M31 * m.M31 + (double)m.M32 * m.M32 + (double)m.M33 * m.M33;
        double b12 = (double)m.M11 * m.M21 + (double)m.M12 * m.M22 + (double)m.M13 * m.M23;
        double b13 = (double)m.M11 * m.M31 + (double)m.M12 * m.M32 + (double)m.M13 * m.M33;
        double b23 = (double)m.M21 * m.M31 + (double)m.M22 * m.M32 + (double)m.M23 * m.M33;

        double p1 = b12 * b12 + b13 * b13 + b23 * b23;
        double lambda;
        if (p1 <= 1e-12 * (b11 * b11 + b22 * b22 + b33 * b33))
        {
            lambda = Math.Max(b11, Math.Max(b22, b33)); // already diagonal
        }
        else
        {
            double q = (b11 + b22 + b33) / 3;
            double p2 = (b11 - q) * (b11 - q) + (b22 - q) * (b22 - q) + (b33 - q) * (b33 - q) + 2 * p1;
            double p = Math.Sqrt(p2 / 6);
            double c11 = (b11 - q) / p, c22 = (b22 - q) / p, c33 = (b33 - q) / p;
            double c12 = b12 / p, c13 = b13 / p, c23 = b23 / p;
            double det = c11 * (c22 * c33 - c23 * c23) - c12 * (c12 * c33 - c23 * c13) + c13 * (c12 * c23 - c22 * c13);
            double phi = Math.Acos(Math.Clamp(det / 2, -1, 1)) / 3;
            lambda = q + 2 * p * Math.Cos(phi);
        }
        // A hair of margin so float rounding never shrinks a culling sphere.
        return (float)(Math.Sqrt(Math.Max(lambda, 0)) * 1.000001);
    }
}

/// <summary>Opaque order: batch key, then gather order. A struct comparer, so sorting allocates nothing.</summary>
internal readonly struct OpaqueComparer : IComparer<RenderItem3D>
{
    public int Compare(RenderItem3D x, RenderItem3D y)
    {
        var c = x.SortKey.CompareTo(y.SortKey);
        return c != 0 ? c : x.Sequence.CompareTo(y.Sequence);
    }
}

/// <summary>Transparent order: far to near, then gather order.</summary>
internal readonly struct TransparentComparer : IComparer<RenderItem3D>
{
    public int Compare(RenderItem3D x, RenderItem3D y)
    {
        var c = y.Depth.CompareTo(x.Depth);
        return c != 0 ? c : x.Sequence.CompareTo(y.Sequence);
    }
}

/// <summary>Six inward-facing planes (xyz normal, w distance) from an OpenGL-style view-projection matrix.</summary>
internal struct Frustum
{
    public Vector4 Left, Right, Bottom, Top, Near, Far;

    public static Frustum From(in Matrix4x4 m)
    {
        // Row-vector convention: clip = v * M, so clip component j uses column j.
        var c1 = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var c2 = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var c3 = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var c4 = new Vector4(m.M14, m.M24, m.M34, m.M44);
        return new Frustum
        {
            Left = Normalize(c4 + c1),
            Right = Normalize(c4 - c1),
            Bottom = Normalize(c4 + c2),
            Top = Normalize(c4 - c2),
            Near = Normalize(c4 + c3),
            Far = Normalize(c4 - c3),
        };
    }

    private static Vector4 Normalize(Vector4 p)
    {
        var length = new Vector3(p.X, p.Y, p.Z).Length();
        return length > 0 ? p / length : p;
    }

    /// <summary>Whether a sphere is at least partly inside.</summary>
    public readonly bool Intersects(Vector3 c, float r) =>
        Distance(Left, c) >= -r && Distance(Right, c) >= -r && Distance(Bottom, c) >= -r &&
        Distance(Top, c) >= -r && Distance(Near, c) >= -r && Distance(Far, c) >= -r;

    private static float Distance(Vector4 p, Vector3 c) => p.X * c.X + p.Y * c.Y + p.Z * c.Z + p.W;
}

/// <summary>
/// A kind of 3D renderable. Each frame with a 3D camera, <see cref="Gather"/> runs once; then, per 3D camera,
/// <see cref="Draw"/> runs for each sorted run of this kind's visible items.
/// </summary>
internal abstract class RenderableKind3D
{
    public int Id { get; internal set; }

    public abstract void Attach(App app, LitShader shader);

    public abstract void Gather(RenderQueue3D queue);

    /// <summary>
    /// Called at the start of each 3D camera's shadow passes and again before its lit pass: kinds that decide per camera
    /// (LOD) read the camera here. The default does nothing.
    /// </summary>
    public virtual void BeginView(in CameraView view) { }

    /// <summary>Draws a run of items inside the camera's 3D mode, with the lit shader's view uniforms set.</summary>
    public abstract void Draw(ReadOnlySpan<RenderItem3D> run);

    /// <summary>Draws a run of shadow casters into the shadow map with <paramref name="depth"/> (geometry only).</summary>
    public abstract void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth);
}

/// <inheritdoc cref="RenderableKind3D"/>
internal abstract class RenderableKind3D<TPayload> : RenderableKind3D
    where TPayload : struct
{
    private TPayload[] _payload = new TPayload[256];
    private int _count;

    protected ref readonly TPayload Payload(int index) => ref _payload[index];

    /// <summary>This frame's payloads, by index.</summary>
    protected ReadOnlySpan<TPayload> Payloads => _payload.AsSpan(0, _count);

    protected void ClearPayload() => _count = 0;

    protected int AddPayload(in TPayload payload)
    {
        if (_count == _payload.Length) Array.Resize(ref _payload, _payload.Length * 2);
        _payload[_count] = payload;
        return _count++;
    }
}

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

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        var instancing = _shader.Instancing;
        var stats = _shader.Stats;
        var payloads = Payloads;
        for (var i = 0; i < run.Length;)
        {
            var end = instancing.Enabled ? BatchEnd(run, payloads, i, false) : i + 1;
            ref readonly var p = ref payloads[run[i].Payload];
            if (!_meshes.TryGet(p.Mesh, out var mesh, out _))
            {
                i = end;
                continue;
            }
            var texture = p.Material.Texture.IsValid ? _textures.Resolve(p.Material.Texture.Id) : default;
            var program = _shader.Resolve(p.Material.Shader);
            program.SetSurface(p.Material.Emissive, p.Material.Unlit, p.ReceiveShadows, p.Material.AlphaCutoff);
            var fade = ViewFade(p);
            if (fade != 0) program.SetOccluderFade(fade / 255f); // the whole batch has the same fade and viewers (SameBatch)
            var twoSided = p.Material.TwoSided;
            if (twoSided) Renderer3D.SetTwoSided(true);
            if (end - i >= instancing.MinBatchSize && program.CanInstance)
            {
                // One draw for the batch: the albedo of each renderer becomes its instance tint.
                var material = _shader.Material(program, Raylib_cs.Color.White, texture);
                var bound = _shader.ApplyUniforms(program, p.Material.Uniforms, ref material);
                DrawInstanced(mesh, material, program.Instancing, run[i..end], payloads, true);
                if (bound) _shader.ClearUniformTextures();
            }
            else
            {
                for (var k = i; k < end; k++)
                {
                    ref readonly var q = ref payloads[run[k].Payload];
                    var material = _shader.Material(program, q.Material.Albedo.ToRaylib(), texture);
                    var bound = _shader.ApplyUniforms(program, q.Material.Uniforms, ref material);
                    Raylib.DrawMesh(mesh, material, q.Transform);
                    if (bound) _shader.ClearUniformTextures();
                }
                stats.MeshDraws += end - i;
            }
            if (twoSided) Renderer3D.SetTwoSided(false);
            if (fade != 0) program.SetOccluderFade(0f);
            i = end;
        }
    }

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth)
    {
        var instancing = _shader.Instancing;
        var payloads = Payloads;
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
            if (twoSided) Renderer3D.SetTwoSided(true);
            if (end - i >= instancing.MinBatchSize && program.CanInstance)
            {
                DrawInstanced(mesh, material, program.Instancing, run[i..end], payloads, false);
            }
            else
            {
                for (var k = i; k < end; k++) Raylib.DrawMesh(mesh, material, payloads[run[k].Payload].Transform);
                _shader.Stats.MeshDraws += end - i;
            }
            if (twoSided) Renderer3D.SetTwoSided(false);
            i = end;
        }
    }

    private void DrawInstanced(in Raylib_cs.Mesh mesh, in RlMaterial material, int instancingLocation, ReadOnlySpan<RenderItem3D> batch,
        ReadOnlySpan<Item> payloads, bool tint)
    {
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
            _shader.Instancer.Draw(mesh, material, instancingLocation, _instances.AsSpan(0, n));
            _shader.Stats.InstancedDraws++;
            _shader.Stats.Instances += n;
        }
    }

    /// <summary>
    /// Where the instancing batch starting at <paramref name="start"/> ends: the following items of
    /// <paramref name="run"/> that are opaque and <see cref="SameBatch"/> as it. A transparent item is a batch of one.
    /// </summary>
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
    /// </remarks>
    internal static unsafe void DrawModel(LitShader shader, in RlModel model, Raylib_cs.Mesh* meshes, in Matrix4x4 transform,
        Color tint, bool receiveShadows, Shader custom, in MaterialUniforms uniforms, BoneBuffers? skin = null, int boneOffset = -1,
        ModelAsset? info = null, float cutoff = 0f, bool twoSided = false, int lod = 0, float occluderFade = 0f)
    {
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (info != null && !info.InLod(i, lod)) continue;
            var material = MeshMaterial(model, i);
            var program = LitProgramFor(shader, material, custom, Skinned(skin, boneOffset, i));
            if (boneOffset >= 0) program.SetBoneOffset(boneOffset);
            var index = MaterialIndex(model, i);
            var meshCutoff = cutoff > 0 ? cutoff : info?.Cutoff(index) ?? 0f;
            var meshTwoSided = twoSided || (info?.TwoSided(index) ?? false);
            program.SetSurface(0f, false, receiveShadows, meshCutoff);
            if (meshTwoSided) Renderer3D.SetTwoSided(true);
            material.Shader = program.Shader;
            ref var map = ref material.Maps[(int)MaterialMapIndex.Albedo];
            var original = map.Color;
            map.Color = Multiply(original, tint);
            // Uniform textures go in maps 1..4 of the model's own material: save and restore them around the draw.
            var saved = default(SavedMaps);
            var hasUniforms = !uniforms.IsEmpty;
            if (hasUniforms)
                for (var k = 0; k < MaterialUniforms.Capacity; k++) saved[k] = material.Maps[1 + k].Texture;
            var bound = hasUniforms && shader.ApplyUniforms(program, uniforms, ref material);
            if (occluderFade > 0f) program.SetOccluderFade(occluderFade);
            Raylib.DrawMesh(meshes[i], material, transform);
            if (occluderFade > 0f) program.SetOccluderFade(0f);
            shader.Stats.MeshDraws++;
            if (meshTwoSided) Renderer3D.SetTwoSided(false);
            if (bound)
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
    /// The lit program of a model mesh: the <paramref name="custom"/> shader if loaded, else the material's own if the
    /// model file brought one (raylib's default shader doesn't count), else the default; the skinned variant when
    /// <paramref name="skinned"/> and it has one.
    /// </summary>
    internal static LitProgram LitProgramFor(LitShader shader, in RlMaterial material, Shader custom, bool skinned)
    {
        if (skinned && shader.ResolveSkinned(custom) is { } program) return program;
        if (shader.TryUse(custom, out program)) return program;
        var own = material.Shader.Id;
        return own != 0 && own != Rlgl.GetShaderIdDefault()
            ? shader.Use(material.Shader) // the model's own (never overwritten)
            : shader.Resolve(default); // Lighting.Shader or the built-in
    }

    /// <summary>The depth program of a model mesh, matching <see cref="LitProgramFor"/>.</summary>
    internal static DepthProgram DepthProgramFor(LitShader shader, in RlMaterial material, Shader custom, bool skinned)
    {
        var depth = shader.Depth;
        if (skinned && depth.ResolveSkinned(custom) is { } program) return program;
        if (custom.IsValid) return depth.Resolve(custom);
        var own = material.Shader.Id;
        return own != 0 && own != Rlgl.GetShaderIdDefault() ? depth.BuiltIn : depth.Resolve(default);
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
    /// own shader, else <see cref="Lighting.Shader"/>'s variant or the built-in.
    /// </summary>
    internal static unsafe void DrawModelDepth(LitShader shader, in RlModel model, Raylib_cs.Mesh* meshes, in Matrix4x4 transform,
        Shader custom, in MaterialUniforms uniforms, BoneBuffers? skin = null, int boneOffset = -1,
        ModelAsset? info = null, float cutoff = 0f, bool twoSided = false, int lod = 0)
    {
        var depth = shader.Depth;
        for (var i = 0; i < model.MeshCount; i++)
        {
            if (info != null && !info.InLod(i, lod)) continue;
            var meshMaterial = MeshMaterial(model, i);
            var program = DepthProgramFor(shader, meshMaterial, custom, Skinned(skin, boneOffset, i));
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
            if (meshTwoSided) Renderer3D.SetTwoSided(true);
            Raylib.DrawMesh(meshes[i], material, transform);
            if (meshTwoSided) Renderer3D.SetTwoSided(false);
            shader.Stats.MeshDraws++;
        }
    }

    internal static RlColor Multiply(RlColor a, Color b) => new(
        (byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));
}

/// <summary>
/// Draws the 3D world through one <see cref="Camera3D"/> at a time, called by <see cref="RenderSystem"/> in camera
/// order: render the camera's shadow maps (<see cref="RenderShadows"/>, before any surface is bound: the directional
/// cascades, then the shadowed spot and point lights), then (<see cref="DrawView"/>) clear depth (and color), set up
/// the camera, cull against the frustum, sort, draw the renderables with the lit shaders, then replay the 3D
/// <see cref="Graphics.Draw"/> commands. Game hooks (<see cref="RenderPipeline.AddPass"/>) run before and after the scene,
/// inside the camera's 3D mode.
/// </summary>
internal sealed class Renderer3D(Lighting lighting, LitShader shader, RenderPipeline pipeline, IReadOnlyList<RenderableKind3D> kinds)
{
    private readonly RenderQueue3D _queue = new();
    private readonly ShadowMap _shadows = new();
    private readonly LocalShadows _local = new();
    private RenderableKind3D[] _kinds = [];
    private RenderItem3D[] _opaque = new RenderItem3D[256];
    private RenderItem3D[] _transparent = new RenderItem3D[64];
    private RenderItem3D[] _casters = new RenderItem3D[256], _tileCasters = new RenderItem3D[256];
    private int _casterCount;
    private App _app = null!;
    private CameraOccluders? _occluders;
    private int _pipelineVersion = -1;

    private Query<RenderMatrix, DirectionalLight> _directional = null!;
    private Query<RenderMatrix, PointLight> _points = null!;
    private Query<RenderMatrix, SpotLight> _spots = null!;
    private int _maxDirectional, _maxPoint, _maxSpot, _maxShadowedSpot, _maxShadowedPoint;
    private Vector3[] _dirDirection = [], _dirColor = [];
    private int _dirCount;
    private int _shadowLight = -1; // index into _dirDirection of the shadow-casting light
    private LightData[] _allPoints = new LightData[16];
    private int _allPointCount;
    private LightData[] _allSpots = new LightData[8];
    private int _allSpotCount;
    private Vector3[] _pointPosition = [], _pointColor = [];
    private float[] _pointRange = [], _pointScore = [];
    private Vector3[] _spotPosition = [], _spotDirection = [], _spotColor = [];
    private float[] _spotRange = [], _spotScore = [];
    private Vector2[] _spotCone = [];
    private int[] _pointPicked = [], _spotPicked = [];

    // The current view's light selection (SelectLights).
    private int _selectedPoints, _selectedSpots, _shadowedPoints, _shadowedSpots;

    /// <summary>The shared lit shaders, for kinds and render passes.</summary>
    public LitShader Shader => shader;

    // M18 (sky, decals): optional stages around the scene, set by ClientPlugin. Additive only.
    /// <summary>Draws a camera's <see cref="Graphics.Sky"/> right after it clears; null for none.</summary>
    internal SkyRenderer? Sky { get; set; }

    /// <summary>Draws decals between the opaque geometry that receives them and the rest; null for none.</summary>
    internal DecalRenderer? Decals { get; set; }

    /// <summary>The layers whose renderables receive decals (<see cref="Graphics.Decals.ReceiverLayers"/>).</summary>
    internal Func<uint> DecalReceivers { get; set; } = static () => uint.MaxValue;

    /// <summary>
    /// Whether a window 3D camera without post-processing must draw into a framebuffer whose depth is a texture this
    /// frame: decals exist and <see cref="Graphics.Decals.WindowCamerasUsePostBuffer"/> is on (the default).
    /// </summary>
    internal bool NeedsSceneDepth => Decals is { WantsWindowDepth: true };

    // M16 (client, lit particles): read-only views of the lights gathered this frame, valid after Gather. Additive only.
    /// <summary>The directional lights used this frame (direction of travel), including the default light.</summary>
    internal ReadOnlySpan<Vector3> DirectionalDirections => _dirDirection.AsSpan(0, _dirCount);
    /// <summary>Their colors times intensities, aligned with <see cref="DirectionalDirections"/>.</summary>
    internal ReadOnlySpan<Vector3> DirectionalColors => _dirColor.AsSpan(0, _dirCount);
    /// <summary>Every enabled point light this frame, before per-camera selection.</summary>
    internal ReadOnlySpan<LightData> GatheredPointLights => _allPoints.AsSpan(0, _allPointCount);
    /// <summary>Every enabled spot light this frame, before per-camera selection.</summary>
    internal ReadOnlySpan<LightData> GatheredSpotLights => _allSpots.AsSpan(0, _allSpotCount);

    public void Attach(App app)
    {
        _app = app;
        app.Resources.TryGet(out _occluders);
        lighting.LimitsFrozen = true; // compiled into the shaders from here on
        _maxDirectional = lighting.MaxDirectionalLights;
        _maxPoint = lighting.MaxPointLights;
        _maxSpot = lighting.MaxSpotLights;
        _maxShadowedSpot = Math.Min(lighting.MaxShadowedSpotLights, _maxSpot);
        _maxShadowedPoint = Math.Min(lighting.MaxShadowedPointLights, _maxPoint);
        _dirDirection = new Vector3[_maxDirectional];
        _dirColor = new Vector3[_maxDirectional];
        _pointPosition = new Vector3[_maxPoint];
        _pointColor = new Vector3[_maxPoint];
        _pointRange = new float[_maxPoint];
        _pointScore = new float[_maxPoint];
        _spotPosition = new Vector3[_maxSpot];
        _spotDirection = new Vector3[_maxSpot];
        _spotColor = new Vector3[_maxSpot];
        _spotRange = new float[_maxSpot];
        _spotScore = new float[_maxSpot];
        _spotCone = new Vector2[_maxSpot];
        _pointPicked = new int[_maxPoint];
        _spotPicked = new int[_maxSpot];
        _local.Allocate(_maxShadowedSpot, _maxShadowedPoint);
        shader.Load(app.Log);
        _directional = app.World.Query<RenderMatrix, DirectionalLight>();
        _points = app.World.Query<RenderMatrix, PointLight>();
        _spots = app.World.Query<RenderMatrix, SpotLight>();
        _kinds = [];
        foreach (var kind in kinds) AddKind(kind);
        SyncCustomKinds();
    }

    private void AddKind(RenderableKind3D kind)
    {
        if (_kinds.Length >= 63) throw new InvalidOperationException("At most 63 kinds of 3D renderables can be registered.");
        Array.Resize(ref _kinds, _kinds.Length + 1);
        kind.Id = _kinds.Length - 1;
        _kinds[^1] = kind;
        kind.Attach(_app, shader);
    }

    /// <summary>Adds kinds the game registered on <see cref="RenderPipeline"/> since the last frame.</summary>
    private void SyncCustomKinds()
    {
        if (_pipelineVersion == pipeline.Version) return;
        _pipelineVersion = pipeline.Version;
        foreach (var custom in pipeline.Renderables3D)
            if (Array.IndexOf(_kinds, custom.Kind) < 0) AddKind(custom.Kind);
    }

    public void Unload()
    {
        Sky?.Unload();
        Decals?.Unload();
        _shadows.Unload();
        _local.Unload();
        shader.Unload();
    }

    /// <summary>Gathers renderables and lights once per frame (only when a 3D camera exists).</summary>
    public void Gather()
    {
        SyncCustomKinds();
        _queue.Clear();
        foreach (var kind in _kinds)
            kind.Gather(_queue);

        _dirCount = 0;
        _shadowLight = -1;
        foreach (var chunk in _directional.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2;
            for (var i = 0; i < ms.Length && _dirCount < _maxDirectional; i++)
            {
                if (!(ls[i].Intensity > 0)) continue;
                ref readonly var m = ref ms[i].Value;
                var forward = -new Vector3(m.M31, m.M32, m.M33);
                if (forward.LengthSquared() < 1e-12f) continue;
                if (ls[i].CastShadows && _shadowLight < 0) _shadowLight = _dirCount;
                _dirDirection[_dirCount] = Vector3.Normalize(forward);
                _dirColor[_dirCount] = LitShader.ToVector(ls[i].Color, ls[i].Intensity);
                _dirCount++;
            }
        }

        _allPointCount = 0;
        if (_maxPoint > 0)
            foreach (var chunk in _points.Chunks)
            {
                var ms = chunk.Span1; var ls = chunk.Span2;
                for (var i = 0; i < ms.Length; i++)
                {
                    ref readonly var light = ref ls[i];
                    if (!(light.Intensity > 0) || !(light.Range > 0)) continue;
                    if (_allPointCount == _allPoints.Length) Array.Resize(ref _allPoints, _allPoints.Length * 2);
                    _allPoints[_allPointCount++] = new LightData
                    {
                        Position = ms[i].Value.Translation,
                        Color = LitShader.ToVector(light.Color, light.Intensity),
                        Range = light.Range,
                        Intensity = light.Intensity,
                        CastShadows = light.CastShadows,
                    };
                }
            }

        _allSpotCount = 0;
        if (_maxSpot > 0)
            foreach (var chunk in _spots.Chunks)
            {
                var ms = chunk.Span1; var ls = chunk.Span2;
                for (var i = 0; i < ms.Length; i++)
                {
                    ref readonly var light = ref ls[i];
                    if (!(light.Intensity > 0) || !(light.Range > 0)) continue;
                    ref readonly var m = ref ms[i].Value;
                    var forward = -new Vector3(m.M31, m.M32, m.M33);
                    if (forward.LengthSquared() < 1e-12f) continue;
                    if (_allSpotCount == _allSpots.Length) Array.Resize(ref _allSpots, _allSpots.Length * 2);
                    _allSpots[_allSpotCount++] = new LightData
                    {
                        Position = m.Translation,
                        Direction = Vector3.Normalize(forward),
                        Color = LitShader.ToVector(light.Color, light.Intensity),
                        Range = light.Range,
                        Intensity = light.Intensity,
                        Cone = LightSelection.SpotCone(light.InnerAngle, light.OuterAngle),
                        CastShadows = light.CastShadows,
                    };
                }
            }

        if (_dirCount == 0 && _allPointCount == 0 && _allSpotCount == 0 && lighting.UseDefaultLight)
        {
            var d = lighting.DefaultLightDirection;
            _dirDirection[0] = d.LengthSquared() > 0 ? Vector3.Normalize(d) : -Vector3.UnitY;
            _dirColor[0] = Vector3.One;
            _dirCount = 1;
        }
    }

    /// <summary>
    /// Renders <paramref name="view"/>'s shadow maps if it wants shadows: the directional cascades if a light casts them,
    /// and the shadowed spot and point lights it selects. Call after <see cref="Gather"/> and before binding the surface
    /// the view draws into (they use their own framebuffers).
    /// </summary>
    public void RenderShadows(in CameraView view)
    {
        _shadows.Active = false;
        _local.SpotCount = _local.PointCount = 0;
        _occluders?.BeginView(view.Entity, view.IgnoreOccluderFades); // M18: this camera's occluder fades
        foreach (var kind in _kinds) kind.BeginView(view);
        var settings = lighting.Shadows;
        if (!view.Shadows || !settings.Enabled || !(settings.Strength > 0) || !shader.Depth.Ok) return;

        // Every caster the camera's layers include, in batch order; each tile then keeps those in its frustum.
        var items = _queue.Items;
        if (_casters.Length < items.Length) _casters = new RenderItem3D[Math.Max(items.Length, _casters.Length * 2)];
        _casterCount = 0;
        foreach (ref readonly var item in items)
            if (item.CastShadows && (item.LayerBit & view.LayerMask) != 0
                && DistanceCulling.Visible(view.LayerCullDistances, item.LayerBit, view.Position, item.Center, item.Radius)) // M18
                _casters[_casterCount++] = item;
        _casters.AsSpan(0, _casterCount).Sort(new OpaqueComparer());

        if (_shadowLight >= 0 && _shadows.Fit(view, _dirDirection[_shadowLight], settings, items))
            RenderCascades(view);
        if (_maxShadowedSpot + _maxShadowedPoint > 0)
        {
            SelectLights(view, Frustum.From(view.ViewProjection));
            if (_shadowedSpots + _shadowedPoints > 0 && _local.Ensure(settings)) RenderLocal(view, settings);
        }
    }

    private void RenderCascades(in CameraView view)
    {
        BeginAtlas(_shadows.Atlas);
        var size = _shadows.TileResolution;
        for (var k = 0; k < _shadows.CascadeCount; k++)
        {
            ref readonly var c = ref _shadows.Cascades[k];
            DrawCasters(view, c.View, c.Projection, c.LightViewProjection, k % _shadows.Columns * size, k / _shadows.Columns * size, size, default, 0f);
        }
        EndAtlas();
        _shadows.Active = true;
    }

    private void RenderLocal(in CameraView view, in ShadowSettings settings)
    {
        BeginAtlas(_local.Atlas);
        var size = _local.TileResolution;
        var columns = _local.Columns;
        for (var i = 0; i < _shadowedSpots; i++)
        {
            ref readonly var light = ref _allSpots[_spotPicked[i]];
            var fit = ShadowMath.Spot(light.Position, light.Direction, light.Cone.Y, light.Range, settings.LocalNear, size);
            fit.Tile = i;
            _local.Spots[i] = fit;
            DrawCasters(view, fit.View, fit.Projection, fit.ViewProjection, i % columns * size, i / columns * size, size, light.Position, light.Range);
        }
        for (var i = 0; i < _shadowedPoints; i++)
        {
            ref readonly var light = ref _allPoints[_pointPicked[i]];
            var first = _local.PointTile(i);
            for (var face = 0; face < 6; face++)
            {
                var fit = ShadowMath.PointFace(light.Position, face, light.Range, settings.LocalNear, size);
                fit.Tile = first;
                if (face == 0) _local.Points[i] = fit;
                var tile = first + face;
                DrawCasters(view, fit.View, fit.Projection, fit.ViewProjection, tile % columns * size, tile / columns * size, size, light.Position, light.Range);
            }
        }
        EndAtlas();
        _local.SpotCount = _shadowedSpots;
        _local.PointCount = _shadowedPoints;
    }

    private static void BeginAtlas(DepthAtlas atlas)
    {
        Raylib.BeginTextureMode(atlas.Target);
        Rlgl.ClearScreenBuffers();
        Rlgl.EnableDepthTest();
    }

    private static void EndAtlas()
    {
        Rlgl.DrawRenderBatchActive();
        Rlgl.DisableDepthTest();
        Raylib.EndTextureMode();
    }

    /// <summary>
    /// Draws one shadow tile: the casters in the light camera's frustum (and, with a <paramref name="rangeRadius"/>,
    /// within that light's range) into the atlas square at (<paramref name="x"/>, <paramref name="y"/>).
    /// </summary>
    private unsafe void DrawCasters(in CameraView view, in Matrix4x4 lightView, in Matrix4x4 lightProjection, in Matrix4x4 lightViewProjection,
        int x, int y, int size, Vector3 rangeCenter, float rangeRadius)
    {
        Rlgl.Viewport(x, y, size, size);
        var projection = lightProjection;
        var viewMatrix = lightView;
        Rlgl.MatrixMode(MatrixMode.Projection);
        Rlgl.LoadIdentity();
        Rlgl.MultMatrixf((float*)&projection);
        Rlgl.MatrixMode(MatrixMode.ModelView);
        Rlgl.LoadIdentity();
        Rlgl.MultMatrixf((float*)&viewMatrix);

        var frustum = Frustum.From(lightViewProjection);
        if (_tileCasters.Length < _casterCount) _tileCasters = new RenderItem3D[Math.Max(_casterCount, _tileCasters.Length * 2)];
        var count = 0;
        var ranged = rangeRadius > 0;
        for (var i = 0; i < _casterCount; i++)
        {
            ref readonly var item = ref _casters[i];
            if (!frustum.Intersects(item.Center, item.Radius)) continue;
            if (ranged && Vector3.DistanceSquared(item.Center, rangeCenter) > (rangeRadius + item.Radius) * (rangeRadius + item.Radius)) continue;
            _tileCasters[count++] = item; // still in batch order
        }
        shader.Depth.BeginPass();
        shader.Stats.ShadowPasses++;
        var pass = pipeline.Pass;
        pass.BeginShadow(view, lightView, lightProjection, frustum);
        try
        {
            var casters = _tileCasters.AsSpan(0, count);
            var depth = shader.Depth.Default;
            var start = 0;
            for (var i = 1; i <= casters.Length; i++)
            {
                if (i < casters.Length && casters[i].Kind == casters[start].Kind) continue;
                _kinds[casters[start].Kind].DrawDepth(casters[start..i], depth);
                start = i;
            }
        }
        finally
        {
            pass.End();
        }
    }

    public unsafe void DrawView(in CameraView view, in RenderSurface surface, Draw draw)
    {
        if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;

        Rlgl.DrawRenderBatchActive(); // earlier cameras' batched 2D must land before this camera clears
        if (!view.FullWindow) surface.BeginScissor(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight);
        if (view.ClearColor is { } clear)
        {
            Rlgl.ClearColor(clear.R, clear.G, clear.B, clear.A);
            Rlgl.ClearScreenBuffers(); // color + depth, limited by the scissor
        }
        else
        {
            Rlgl.ColorMask(false, false, false, false);
            Rlgl.ClearScreenBuffers(); // depth only
            Rlgl.ColorMask(true, true, true, true);
        }

        Raylib.BeginMode3D(new RlCamera3D
        {
            Position = view.Position,
            Target = view.Position + view.Forward,
            Up = view.Up,
            FovY = 60f,
            Projection = CameraProjection.Perspective,
        });
        // Replace raylib's projection (window aspect, global clip planes) and view with the camera's own, so the
        // drawn image matches Cameras' conversions exactly and the aspect follows the viewport. Off-screen, Y is
        // flipped (see RenderSurface), which reverses the winding: cull front faces there instead.
        var projection = surface.Projection(view.Projection);
        var viewMatrix = view.View;
        Rlgl.MatrixMode(MatrixMode.Projection);
        Rlgl.LoadIdentity();
        Rlgl.MultMatrixf((float*)&projection);
        Rlgl.MatrixMode(MatrixMode.ModelView);
        Rlgl.LoadIdentity();
        Rlgl.MultMatrixf((float*)&viewMatrix);
        surface.SetViewport(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight);
        if (surface.Offscreen)
        {
            Rlgl.EnableBackfaceCulling();
            Rlgl.SetCullFace(0); // RL_CULL_FACE_FRONT
        }

        DrawSky(view, viewMatrix, projection); // M18: the background, before anything else

        var shadowed = _shadows.Active;
        var localShadowed = _local.SpotCount + _local.PointCount > 0;
        var frustum = Frustum.From(view.ViewProjection); // once per camera: lights and items cull against it
        BeginLights(view, frustum, surface.Offscreen);
        if (shadowed) BindShadowTexture(LitShader.ShadowSlot, _shadows.Atlas.Target.Depth.Id);
        if (localShadowed) BindShadowTexture(LitShader.LocalShadowSlot, _local.Atlas.Target.Depth.Id);
        var pass = pipeline.Pass;
        pass.Begin3D(view, surface, RenderStage.BeforeScene);
        try
        {
            pipeline.RunPasses(RenderStage.BeforeScene, pass); // logs a throwing hook and goes on
            _occluders?.BeginView(view.Entity, view.IgnoreOccluderFades);
            foreach (var kind in _kinds) kind.BeginView(view);
            DrawItems(view, frustum, surface, viewMatrix * projection);
            draw.Execute3D(view.LayerMask);
            pass.Stage = RenderStage.AfterScene;
            pipeline.RunPasses(RenderStage.AfterScene, pass);
        }
        finally
        {
            // Also when a custom renderable throws: don't leave the pass active or 3D mode open for the next camera.
            pass.End();

            Raylib.EndMode3D();
            if (shadowed) BindShadowTexture(LitShader.ShadowSlot, 0);
            if (localShadowed) BindShadowTexture(LitShader.LocalShadowSlot, 0);
            if (surface.Offscreen)
            {
                Rlgl.SetCullFace(1); // RL_CULL_FACE_BACK
                Rlgl.DisableBackfaceCulling(); // off-screen surfaces draw 2D without culling
            }
            surface.ResetViewport();
            if (!view.FullWindow) RenderSurface.EndScissor();
        }
    }

    /// <summary>
    /// Turns back-face culling off for a two-sided surface (true) or back on after it (false). Every 3D pass draws with
    /// culling on (window views cull back faces, off-screen views front faces, see <see cref="DrawView"/>), so turning it
    /// back on restores the pass's own mode. Flushes raylib's batch first.
    /// </summary>
    internal static void SetTwoSided(bool twoSided)
    {
        Rlgl.DrawRenderBatchActive();
        if (twoSided) Rlgl.DisableBackfaceCulling();
        else Rlgl.EnableBackfaceCulling();
    }

    /// <summary>Draws the camera entity's <see cref="Graphics.Sky"/>, its sun from the shadow-casting (else first) directional light.</summary>
    private void DrawSky(in CameraView view, in Matrix4x4 viewMatrix, in Matrix4x4 projection)
    {
        if (Sky == null || !view.Entity.IsAlive || !view.Entity.TryGet<Graphics.Sky>(out var sky) || !sky.Enabled) return;
        var sun = _shadowLight >= 0 ? _shadowLight : _dirCount > 0 ? 0 : -1;
        Sky.Draw(sky, viewMatrix, projection, sun >= 0, sun >= 0 ? _dirDirection[sun] : default, sun >= 0 ? _dirColor[sun] : default);
    }

    private static void BindShadowTexture(int unit, uint id)
    {
        Rlgl.ActiveTextureSlot(unit);
        if (id != 0) Rlgl.EnableTexture(id);
        else Rlgl.DisableTexture();
        Rlgl.ActiveTextureSlot(0);
    }

    /// <summary>
    /// Picks this camera's lights: the strongest visible point and spot lights, the shadow-casting ones (up to the
    /// shadowed limits) first, so light <c>i</c> uses shadow slot <c>i</c>. Fills the per-camera light arrays.
    /// Deterministic, so <see cref="RenderShadows"/> and <see cref="DrawView"/> agree.
    /// </summary>
    private void SelectLights(in CameraView view, in Frustum frustum)
    {
        var points = LightSelection.Select(_allPoints.AsSpan(0, _allPointCount), frustum, view.Position, _pointPicked, _pointScore);
        _shadowedPoints = LightSelection.ShadowedFirst(_allPoints.AsSpan(0, _allPointCount), _pointPicked.AsSpan(0, points), _maxShadowedPoint);
        for (var i = 0; i < points; i++)
        {
            ref readonly var p = ref _allPoints[_pointPicked[i]];
            _pointPosition[i] = p.Position;
            _pointColor[i] = p.Color;
            _pointRange[i] = p.Range;
        }
        var spots = LightSelection.Select(_allSpots.AsSpan(0, _allSpotCount), frustum, view.Position, _spotPicked, _spotScore);
        _shadowedSpots = LightSelection.ShadowedFirst(_allSpots.AsSpan(0, _allSpotCount), _spotPicked.AsSpan(0, spots), _maxShadowedSpot);
        for (var i = 0; i < spots; i++)
        {
            ref readonly var p = ref _allSpots[_spotPicked[i]];
            _spotPosition[i] = p.Position;
            _spotDirection[i] = p.Direction;
            _spotColor[i] = p.Color;
            _spotRange[i] = p.Range;
            _spotCone[i] = p.Cone;
        }
        _selectedPoints = points;
        _selectedSpots = spots;
    }

    /// <summary>Selects this camera's lights and starts the shader pass.</summary>
    private void BeginLights(in CameraView view, in Frustum frustum, bool offscreen)
    {
        SelectLights(view, frustum);
        var ambient = lighting.Ambient;
        var localShadowed = _local.SpotCount + _local.PointCount > 0;
        shader.BeginView(view.Position, view.Forward, LitShader.ToVector(ambient.Color, ambient.Intensity),
            _dirDirection, _dirColor, _dirCount,
            _pointPosition, _pointColor, _pointRange, _selectedPoints,
            _spotPosition, _spotDirection, _spotColor, _spotRange, _spotCone, _selectedSpots,
            lighting.Fog, _shadowLight, _shadows.Active ? _shadows : null, localShadowed ? _local : null, offscreen);
    }

    private void DrawItems(in CameraView view, in Frustum frustum, in RenderSurface surface, in Matrix4x4 viewProjection)
    {
        var items = _queue.Items;
        if (_opaque.Length < items.Length) _opaque = new RenderItem3D[Math.Max(items.Length, _opaque.Length * 2)];
        int opaque = 0, transparent = 0;
        foreach (ref readonly var item in items)
        {
            if (!Visible(item, view, frustum)) continue;
            if (!item.Transparent)
            {
                _opaque[opaque++] = item;
                continue;
            }
            if (transparent == _transparent.Length) Array.Resize(ref _transparent, _transparent.Length * 2);
            _transparent[transparent] = item;
            _transparent[transparent++].Depth = Vector3.Dot(item.Center - view.Position, view.Forward);
        }

        var opaqueSpan = _opaque.AsSpan(0, opaque);
        if (Decals != null && Decals.Prepare(view, frustum) > 0)
        {
            // M18: receivers, then the decals over them, then the opaque geometry that doesn't receive them.
            var split = PartitionByLayer(opaqueSpan, DecalReceivers());
            opaqueSpan[..split].Sort(new OpaqueComparer());
            opaqueSpan[split..].Sort(new OpaqueComparer());
            DrawRuns(opaqueSpan[..split]);
            Decals.Draw(view, surface, viewProjection);
            DrawRuns(opaqueSpan[split..]);
        }
        else
        {
            opaqueSpan.Sort(new OpaqueComparer());
            DrawRuns(opaqueSpan);
        }
        var transparentSpan = _transparent.AsSpan(0, transparent);
        transparentSpan.Sort(new TransparentComparer());
        DrawRuns(transparentSpan);
    }

    /// <summary>
    /// Whether a queued item draws for a camera: on one of its layers, in its frustum, and within its layer's
    /// <see cref="Camera3D.LayerCullDistances"/> (M18). The same test for every kind: meshes, terrain chunks, scatter chunks.
    /// </summary>
    internal static bool Visible(in RenderItem3D item, in CameraView view, in Frustum frustum) =>
        (item.LayerBit & view.LayerMask) != 0 && frustum.Intersects(item.Center, item.Radius)
        && DistanceCulling.Visible(view.LayerCullDistances, item.LayerBit, view.Position, item.Center, item.Radius);

    /// <summary>Moves the items on <paramref name="layers"/> to the front; returns how many there are. Order isn't kept (sort after).</summary>
    internal static int PartitionByLayer(Span<RenderItem3D> items, uint layers)
    {
        var front = 0;
        for (var i = 0; i < items.Length; i++)
        {
            if ((items[i].LayerBit & layers) == 0) continue;
            if (i != front) (items[front], items[i]) = (items[i], items[front]);
            front++;
        }
        return front;
    }

    private void DrawRuns(ReadOnlySpan<RenderItem3D> items)
    {
        var start = 0;
        for (var i = 1; i <= items.Length; i++)
        {
            if (i < items.Length && items[i].Kind == items[start].Kind) continue;
            _kinds[items[start].Kind].Draw(items[start..i]);
            start = i;
        }
    }
}
