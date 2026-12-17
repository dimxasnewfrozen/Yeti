using System.Numerics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Transforms;
using RlCamera3D = Raylib_cs.Camera3D;
using RlColor = Raylib_cs.Color;
using RlMaterial = Raylib_cs.Material;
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
    }

    private Meshes _meshes = null!;
    private Textures _textures = null!;
    private LitShader _shader = null!;
    private Query<RenderMatrix, MeshRenderer> _plain = null!;
    private Query<RenderMatrix, MeshRenderer, DrawOrder> _ordered = null!;

    public override void Attach(App app, LitShader shader)
    {
        _meshes = app.Resources.Get<Meshes>();
        _textures = app.Resources.Get<Textures>();
        _shader = shader;
        _plain = app.World.Query<RenderMatrix, MeshRenderer>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, MeshRenderer, DrawOrder>();
    }

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], 0);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2; var os = chunk.Span3;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], os[i].Layer);
        }
    }

    private void Add(RenderQueue3D queue, in Matrix4x4 m, in MeshRenderer r, int layer)
    {
        if (r.Material.Albedo.A == 0 || !_meshes.TryGet(r.Mesh.Id, out _, out var bounds)) return;
        var payload = AddPayload(new Item { Transform = Matrix4x4.Transpose(m), Mesh = r.Mesh.Id, Material = r.Material, ReceiveShadows = r.ReceiveShadows });
        var batch = ((r.Material.Unlit ? 1UL : 0UL) << 57) | ((r.ReceiveShadows ? 0UL : 1UL) << 56)
                    | ((ulong)((uint)r.Material.Texture.Id & 0xFFFFF) << 36) | ((ulong)((uint)r.Mesh.Id & 0xFFFFF) << 16);
        queue.Add(Id, payload, layer, batch, r.Material.Albedo.A < 255,
            Vector3.Transform(bounds.Center, m), bounds.Radius * RenderQueue3D.MaxScale(m), r.CastShadows);
    }

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_meshes.TryGet(p.Mesh, out var mesh, out _)) continue;
            var texture = p.Material.Texture.IsValid ? _textures.Resolve(p.Material.Texture.Id) : default;
            _shader.SetSurface(p.Material.Emissive, p.Material.Unlit, p.ReceiveShadows);
            var material = _shader.Material(p.Material.Albedo.ToRaylib(), texture);
            Raylib.DrawMesh(mesh, material, p.Transform);
        }
    }

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (_meshes.TryGet(p.Mesh, out var mesh, out _)) Raylib.DrawMesh(mesh, depth, p.Transform);
        }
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
    }

    private Models _models = null!;
    private LitShader _shader = null!;
    private Query<RenderMatrix, ModelRenderer> _plain = null!;
    private Query<RenderMatrix, ModelRenderer, DrawOrder> _ordered = null!;

    public override void Attach(App app, LitShader shader)
    {
        _models = app.Resources.Get<Models>();
        _shader = shader;
        _plain = app.World.Query<RenderMatrix, ModelRenderer>().Without<DrawOrder>().Without<Animator>(); // animated: AnimatedModelKind
        _ordered = app.World.Query<RenderMatrix, ModelRenderer, DrawOrder>().Without<Animator>();
    }

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], 0);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var rs = chunk.Span2; var os = chunk.Span3;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, rs[i], os[i].Layer);
        }
    }

    private void Add(RenderQueue3D queue, in Matrix4x4 m, in ModelRenderer r, int layer)
    {
        var id = r.Model.Id;
        if (r.Tint.A == 0 || !_models.TryGet(id, out var model)) return;
        var bounds = model.Bounds;
        var payload = AddPayload(new Item { Transform = Matrix4x4.Transpose(model.Transform * m), Model = id, Tint = r.Tint, ReceiveShadows = r.ReceiveShadows });
        queue.Add(Id, payload, layer, ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((ulong)((uint)id & 0xFFFFF) << 36), r.Tint.A < 255,
            Vector3.Transform(bounds.Center, m), bounds.Radius * RenderQueue3D.MaxScale(m), r.CastShadows);
    }

    public override unsafe void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset)) continue;
            _shader.SetSurface(0f, false, p.ReceiveShadows);
            var model = asset.Native;
            for (var i = 0; i < model.MeshCount; i++)
            {
                var index = model.MeshMaterial != null ? model.MeshMaterial[i] : 0;
                if ((uint)index >= (uint)model.MaterialCount) index = 0;
                var material = model.Materials[index];
                material.Shader = _shader.Shader;
                ref var map = ref material.Maps[(int)MaterialMapIndex.Albedo];
                var original = map.Color;
                map.Color = Multiply(original, p.Tint);
                Raylib.DrawMesh(model.Meshes[i], material, p.Transform);
                map.Color = original;
            }
        }
    }

    public override unsafe void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset)) continue;
            var model = asset.Native;
            for (var i = 0; i < model.MeshCount; i++)
                Raylib.DrawMesh(model.Meshes[i], depth, p.Transform);
        }
    }

    private static RlColor Multiply(RlColor a, Color b) => new(
        (byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));
}

/// <summary>
/// The built-in lit shader (embedded GLSL 330) and the material used to draw <see cref="MeshRenderer"/>s with it.
/// </summary>
internal sealed unsafe class LitShader
{
    public const int MaxDirectional = 4;
    public const int MaxPoint = 8;

    /// <summary>The texture unit the shadow map is bound to: above raylib's material maps (0..11) and batch units (1..4).</summary>
    public const int ShadowSlot = 14;

    private RlMaterial _material;
    private RlTexture _white;
    private float _emissive = float.NaN;
    private int _unlit = -1;
    private int _receive = -1;

    private int _locViewPos, _locAmbient, _locDirCount, _locDirDirection, _locDirColor,
        _locPointCount, _locPointPosition, _locPointColor, _locPointRange, _locEmissive, _locUnlit,
        _locFogEnabled, _locFogColor, _locFogStart, _locFogEnd, _locFlipFacing, _locShadowLight, _locReceiveShadows,
        _locShadowMap, _locLightVP, _locShadowTexel, _locShadowDepthBias, _locShadowNormalBias, _locShadowStrength,
        _locShadowDistance, _locShadowKernel;

    public RlShader Shader { get; private set; }

    public bool Loaded { get; private set; }

    public void Load(ILogger log)
    {
        var shader = Raylib.LoadShaderFromMemory(ReadResource("lit.vert"), ReadResource("lit.frag"));
        if (shader.Id == 0 || shader.Id == Rlgl.GetShaderIdDefault())
            log.LogWarning("The built-in 3D lighting shader failed to compile; 3D meshes draw unlit.");
        Shader = shader;
        _locViewPos = Location("viewPos");
        _locAmbient = Location("ambient");
        _locDirCount = Location("dirCount");
        _locDirDirection = Location("dirDirection");
        _locDirColor = Location("dirColor");
        _locPointCount = Location("pointCount");
        _locPointPosition = Location("pointPosition");
        _locPointColor = Location("pointColor");
        _locPointRange = Location("pointRange");
        _locEmissive = Location("emissive");
        _locUnlit = Location("unlit");
        _locFogEnabled = Location("fogEnabled");
        _locFogColor = Location("fogColor");
        _locFogStart = Location("fogStart");
        _locFogEnd = Location("fogEnd");
        _locFlipFacing = Location("flipFacing");
        _locShadowLight = Location("shadowLight");
        _locReceiveShadows = Location("receiveShadows");
        _locShadowMap = Location("shadowMap");
        _locLightVP = Location("lightVP");
        _locShadowTexel = Location("shadowTexel");
        _locShadowDepthBias = Location("shadowDepthBias");
        _locShadowNormalBias = Location("shadowNormalBias");
        _locShadowStrength = Location("shadowStrength");
        _locShadowDistance = Location("shadowDistance");
        _locShadowKernel = Location("shadowKernel");
        var slot = ShadowSlot;
        Raylib.SetShaderValue(shader, _locShadowMap, &slot, ShaderUniformDataType.Int);

        _material = Raylib.LoadMaterialDefault();
        _material.Shader = shader;
        _white = new RlTexture
        {
            Id = Rlgl.GetTextureIdDefault(),
            Width = 1,
            Height = 1,
            Mipmaps = 1,
            Format = PixelFormat.UncompressedR8G8B8A8,
        };
        Loaded = true;
    }

    private int Location(string name) => Raylib.GetShaderLocation(Shader, name);

    internal static string ReadResource(string file)
    {
        var name = "Yeti.Graphics.Shaders." + file;
        using var stream = typeof(LitShader).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded shader '{name}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The shared material, set up for one mesh draw.</summary>
    public RlMaterial Material(RlColor albedo, RlTexture texture)
    {
        ref var map = ref _material.Maps[(int)MaterialMapIndex.Albedo];
        map.Color = albedo;
        map.Texture = texture.Id != 0 ? texture : _white;
        return _material;
    }

    /// <summary>Sets the per-surface uniforms, skipping unchanged values.</summary>
    public void SetSurface(float emissive, bool unlit, bool receiveShadows)
    {
        var r = receiveShadows ? 1 : 0;
        if (r != _receive)
        {
            _receive = r;
            Raylib.SetShaderValue(Shader, _locReceiveShadows, &r, ShaderUniformDataType.Int);
        }
        if (emissive != _emissive)
        {
            _emissive = emissive;
            Raylib.SetShaderValue(Shader, _locEmissive, &emissive, ShaderUniformDataType.Float);
        }
        var u = unlit ? 1 : 0;
        if (u != _unlit)
        {
            _unlit = u;
            Raylib.SetShaderValue(Shader, _locUnlit, &u, ShaderUniformDataType.Int);
        }
    }

    /// <summary>Uploads the shadow map's parameters for one camera; <paramref name="light"/> -1 turns shadows off.</summary>
    public void SetShadows(int light, ShadowMap map, bool flipFacing)
    {
        var flip = flipFacing ? 1 : 0;
        Raylib.SetShaderValue(Shader, _locFlipFacing, &flip, ShaderUniformDataType.Int);
        Raylib.SetShaderValue(Shader, _locShadowLight, &light, ShaderUniformDataType.Int);
        if (light < 0) return;
        Raylib.SetShaderValueMatrix(Shader, _locLightVP, Matrix4x4.Transpose(map.LightViewProjection)); // raylib's order
        float texel = 1f / map.Resolution, depthBias = map.DepthBias, normalBias = map.NormalBias, strength = map.Strength,
            distance = map.Distance;
        var kernel = map.Kernel;
        Raylib.SetShaderValue(Shader, _locShadowTexel, &texel, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(Shader, _locShadowDepthBias, &depthBias, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(Shader, _locShadowNormalBias, &normalBias, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(Shader, _locShadowStrength, &strength, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(Shader, _locShadowDistance, &distance, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(Shader, _locShadowKernel, &kernel, ShaderUniformDataType.Int);
    }

    /// <summary>Uploads the camera position, lights and fog for one camera.</summary>
    public void SetView(Vector3 viewPos, Vector3 ambient, ReadOnlySpan<Vector3> dirDirection, ReadOnlySpan<Vector3> dirColor,
        ReadOnlySpan<Vector3> pointPosition, ReadOnlySpan<Vector3> pointColor, ReadOnlySpan<float> pointRange, in Fog? fog)
    {
        Raylib.SetShaderValue(Shader, _locViewPos, &viewPos, ShaderUniformDataType.Vec3);
        Raylib.SetShaderValue(Shader, _locAmbient, &ambient, ShaderUniformDataType.Vec3);
        var dirCount = dirDirection.Length;
        Raylib.SetShaderValue(Shader, _locDirCount, &dirCount, ShaderUniformDataType.Int);
        if (dirCount > 0)
        {
            fixed (Vector3* d = dirDirection) Raylib.SetShaderValueV(Shader, _locDirDirection, d, ShaderUniformDataType.Vec3, dirCount);
            fixed (Vector3* c = dirColor) Raylib.SetShaderValueV(Shader, _locDirColor, c, ShaderUniformDataType.Vec3, dirCount);
        }
        var pointCount = pointPosition.Length;
        Raylib.SetShaderValue(Shader, _locPointCount, &pointCount, ShaderUniformDataType.Int);
        if (pointCount > 0)
        {
            fixed (Vector3* p = pointPosition) Raylib.SetShaderValueV(Shader, _locPointPosition, p, ShaderUniformDataType.Vec3, pointCount);
            fixed (Vector3* c = pointColor) Raylib.SetShaderValueV(Shader, _locPointColor, c, ShaderUniformDataType.Vec3, pointCount);
            fixed (float* r = pointRange) Raylib.SetShaderValueV(Shader, _locPointRange, r, ShaderUniformDataType.Float, pointCount);
        }
        var fogEnabled = fog.HasValue ? 1 : 0;
        Raylib.SetShaderValue(Shader, _locFogEnabled, &fogEnabled, ShaderUniformDataType.Int);
        if (fog is { } f)
        {
            var color = ToVector(f.Color, 1f);
            var start = f.Start;
            var end = f.End;
            Raylib.SetShaderValue(Shader, _locFogColor, &color, ShaderUniformDataType.Vec3);
            Raylib.SetShaderValue(Shader, _locFogStart, &start, ShaderUniformDataType.Float);
            Raylib.SetShaderValue(Shader, _locFogEnd, &end, ShaderUniformDataType.Float);
        }
    }

    public static Vector3 ToVector(Color c, float intensity) => new Vector3(c.R, c.G, c.B) * (intensity / 255f);

    /// <summary>Frees the shader and the material's map array (not the shared default texture).</summary>
    public void Unload()
    {
        if (!Loaded) return;
        Raylib.MemFree(_material.Maps);
        _material = default;
        if (Shader.Id != 0 && Shader.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(Shader);
        Shader = default;
        Loaded = false;
    }
}

/// <summary>
/// Draws the 3D world through one <see cref="Camera3D"/> at a time, called by <see cref="RenderSystem"/> in camera
/// order: render the camera's shadow map (<see cref="RenderShadows"/>, before any surface is bound), then
/// (<see cref="DrawView"/>) clear depth (and color), set up the camera, cull against the frustum, sort, draw meshes and
/// models with the lit shader, then replay the 3D <see cref="Graphics.Draw"/> commands.
/// </summary>
internal sealed class Renderer3D(Lighting lighting, IReadOnlyList<RenderableKind3D> kinds)
{
    private readonly RenderQueue3D _queue = new();
    private readonly LitShader _shader = new();
    private readonly ShadowMap _shadows = new();
    private RenderableKind3D[] _kinds = [];
    private RenderItem3D[] _opaque = new RenderItem3D[256];
    private RenderItem3D[] _transparent = new RenderItem3D[64];

    private Query<RenderMatrix, DirectionalLight> _directional = null!;
    private Query<RenderMatrix, PointLight> _points = null!;
    private readonly Vector3[] _dirDirection = new Vector3[LitShader.MaxDirectional];
    private readonly Vector3[] _dirColor = new Vector3[LitShader.MaxDirectional];
    private int _dirCount;
    private int _shadowLight = -1; // index into _dirDirection of the shadow-casting light
    private PointData[] _allPoints = new PointData[16];
    private int _allPointCount;
    private readonly Vector3[] _pointPosition = new Vector3[LitShader.MaxPoint];
    private readonly Vector3[] _pointColor = new Vector3[LitShader.MaxPoint];
    private readonly float[] _pointRange = new float[LitShader.MaxPoint];
    private readonly float[] _pointScore = new float[LitShader.MaxPoint];

    private struct PointData
    {
        public Vector3 Position, Color;
        public float Range, Intensity;
    }

    public void Attach(App app)
    {
        _shader.Load(app.Log);
        _shadows.Load(app.Log);
        _directional = app.World.Query<RenderMatrix, DirectionalLight>();
        _points = app.World.Query<RenderMatrix, PointLight>();
        _kinds = new RenderableKind3D[kinds.Count];
        for (var i = 0; i < _kinds.Length; i++)
        {
            _kinds[i] = kinds[i];
            _kinds[i].Id = i;
            _kinds[i].Attach(app, _shader);
        }
    }

    public void Unload()
    {
        _shadows.Unload();
        _shader.Unload();
    }

    /// <summary>Gathers renderables and lights once per frame (only when a 3D camera exists).</summary>
    public void Gather()
    {
        _queue.Clear();
        foreach (var kind in _kinds)
            kind.Gather(_queue);

        _dirCount = 0;
        _shadowLight = -1;
        foreach (var chunk in _directional.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2;
            for (var i = 0; i < ms.Length && _dirCount < LitShader.MaxDirectional; i++)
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
        foreach (var chunk in _points.Chunks)
        {
            var ms = chunk.Span1; var ls = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
            {
                ref readonly var light = ref ls[i];
                if (!(light.Intensity > 0) || !(light.Range > 0)) continue;
                if (_allPointCount == _allPoints.Length) Array.Resize(ref _allPoints, _allPoints.Length * 2);
                _allPoints[_allPointCount++] = new PointData
                {
                    Position = ms[i].Value.Translation,
                    Color = LitShader.ToVector(light.Color, light.Intensity),
                    Range = light.Range,
                    Intensity = light.Intensity,
                };
            }
        }

        if (_dirCount == 0 && _allPointCount == 0 && lighting.UseDefaultLight)
        {
            var d = lighting.DefaultLightDirection;
            _dirDirection[0] = d.LengthSquared() > 0 ? Vector3.Normalize(d) : -Vector3.UnitY;
            _dirColor[0] = Vector3.One;
            _dirCount = 1;
        }
    }

    /// <summary>
    /// Renders the shadow map for <paramref name="view"/> if it wants shadows and a light casts them. Call after
    /// <see cref="Gather"/> and before binding the surface the view draws into (it uses its own framebuffer).
    /// </summary>
    public unsafe void RenderShadows(in CameraView view)
    {
        _shadows.Active = false;
        var settings = lighting.Shadows;
        if (!view.Shadows || _shadowLight < 0 || !settings.Enabled || !(settings.Strength > 0)) return;
        if (!_shadows.Fit(view, _dirDirection[_shadowLight], settings, _queue.Items)) return;

        Raylib.BeginTextureMode(_shadows.Target);
        Rlgl.ClearScreenBuffers();
        var projection = _shadows.Projection;
        var lightView = _shadows.View;
        Rlgl.MatrixMode(MatrixMode.Projection);
        Rlgl.LoadIdentity();
        Rlgl.MultMatrixf((float*)&projection);
        Rlgl.MatrixMode(MatrixMode.ModelView);
        Rlgl.LoadIdentity();
        Rlgl.MultMatrixf((float*)&lightView);
        Rlgl.EnableDepthTest();

        var frustum = Frustum.From(_shadows.LightViewProjection);
        var items = _queue.Items;
        if (_opaque.Length < items.Length) _opaque = new RenderItem3D[Math.Max(items.Length, _opaque.Length * 2)];
        var count = 0;
        foreach (ref readonly var item in items)
        {
            if (!item.CastShadows || (item.LayerBit & view.LayerMask) == 0 || !frustum.Intersects(item.Center, item.Radius)) continue;
            _opaque[count++] = item;
        }
        var casters = _opaque.AsSpan(0, count);
        casters.Sort(new OpaqueComparer());
        var start = 0;
        for (var i = 1; i <= casters.Length; i++)
        {
            if (i < casters.Length && casters[i].Kind == casters[start].Kind) continue;
            _kinds[casters[start].Kind].DrawDepth(casters[start..i], _shadows.DepthMaterial);
            start = i;
        }

        Rlgl.DrawRenderBatchActive();
        Rlgl.DisableDepthTest();
        Raylib.EndTextureMode();
        _shadows.Active = true;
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

        UploadLights(view);
        var shadowed = _shadows.Active;
        _shader.SetShadows(shadowed ? _shadowLight : -1, _shadows, surface.Offscreen);
        if (shadowed)
        {
            Rlgl.ActiveTextureSlot(LitShader.ShadowSlot);
            Rlgl.EnableTexture(_shadows.Target.Depth.Id);
            Rlgl.ActiveTextureSlot(0);
        }
        DrawItems(view);
        draw.Execute3D();

        Raylib.EndMode3D();
        if (shadowed)
        {
            Rlgl.ActiveTextureSlot(LitShader.ShadowSlot);
            Rlgl.DisableTexture();
            Rlgl.ActiveTextureSlot(0);
        }
        if (surface.Offscreen)
        {
            Rlgl.SetCullFace(1); // RL_CULL_FACE_BACK
            Rlgl.DisableBackfaceCulling(); // off-screen surfaces draw 2D without culling
        }
        surface.ResetViewport();
        if (!view.FullWindow) RenderSurface.EndScissor();
    }

    private void UploadLights(in CameraView view)
    {
        var frustum = Frustum.From(view.ViewProjection);
        var count = 0;
        for (var i = 0; i < _allPointCount; i++)
        {
            ref readonly var p = ref _allPoints[i];
            if (!frustum.Intersects(p.Position, p.Range)) continue;
            // Prefer bright and near lights; keep the best MaxPoint, sorted by score (insertion into a tiny array).
            var score = p.Intensity / (1f + Vector3.DistanceSquared(p.Position, view.Position) / (p.Range * p.Range));
            if (count == LitShader.MaxPoint && score <= _pointScore[count - 1]) continue;
            var j = count < LitShader.MaxPoint ? count++ : count - 1;
            while (j > 0 && _pointScore[j - 1] < score)
            {
                _pointScore[j] = _pointScore[j - 1];
                _pointPosition[j] = _pointPosition[j - 1];
                _pointColor[j] = _pointColor[j - 1];
                _pointRange[j] = _pointRange[j - 1];
                j--;
            }
            _pointScore[j] = score;
            _pointPosition[j] = p.Position;
            _pointColor[j] = p.Color;
            _pointRange[j] = p.Range;
        }
        var ambient = lighting.Ambient;
        _shader.SetView(view.Position, LitShader.ToVector(ambient.Color, ambient.Intensity),
            _dirDirection.AsSpan(0, _dirCount), _dirColor.AsSpan(0, _dirCount),
            _pointPosition.AsSpan(0, count), _pointColor.AsSpan(0, count), _pointRange.AsSpan(0, count), lighting.Fog);
    }

    private void DrawItems(in CameraView view)
    {
        var frustum = Frustum.From(view.ViewProjection);
        var items = _queue.Items;
        if (_opaque.Length < items.Length) _opaque = new RenderItem3D[Math.Max(items.Length, _opaque.Length * 2)];
        int opaque = 0, transparent = 0;
        foreach (ref readonly var item in items)
        {
            if ((item.LayerBit & view.LayerMask) == 0 || !frustum.Intersects(item.Center, item.Radius)) continue;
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
        opaqueSpan.Sort(new OpaqueComparer());
        DrawRuns(opaqueSpan);
        var transparentSpan = _transparent.AsSpan(0, transparent);
        transparentSpan.Sort(new TransparentComparer());
        DrawRuns(transparentSpan);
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
