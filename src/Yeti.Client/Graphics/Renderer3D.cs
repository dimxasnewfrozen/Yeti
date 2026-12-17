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
                    | ((ulong)((uint)r.Material.Shader.Id & 0xFF) << 48)
                    | ((ulong)((uint)r.Material.Texture.Id & 0xFFF) << 36) | ((ulong)((uint)r.Mesh.Id & 0xFFFFF) << 16);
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
            var program = _shader.Resolve(p.Material.Shader);
            program.SetSurface(p.Material.Emissive, p.Material.Unlit, p.ReceiveShadows);
            var material = _shader.Material(program, p.Material.Albedo.ToRaylib(), texture);
            var bound = _shader.ApplyUniforms(program, p.Material.Uniforms, ref material);
            Raylib.DrawMesh(mesh, material, p.Transform);
            if (bound) _shader.ClearUniformTextures();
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
        public Shader Shader;
        public MaterialUniforms Uniforms;
    }

    private Models _models = null!;
    private LitShader _shader = null!;
    private Query<RenderMatrix, ModelRenderer> _plain = null!;
    private Query<RenderMatrix, ModelRenderer, DrawOrder> _ordered = null!;

    /// <summary>Whether <see cref="AnimatedModelKind"/> draws entities with an <see cref="Animator"/> (false when animation is left out).</summary>
    public bool SkipAnimated { get; init; } = true;

    public override void Attach(App app, LitShader shader)
    {
        _models = app.Resources.Get<Models>();
        _shader = shader;
        _plain = app.World.Query<RenderMatrix, ModelRenderer>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, ModelRenderer, DrawOrder>();
        if (!SkipAnimated) return;
        _plain = _plain.Without<Animator>(); // animated: AnimatedModelKind
        _ordered = _ordered.Without<Animator>();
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
        var payload = AddPayload(new Item
        {
            Transform = Matrix4x4.Transpose(model.Transform * m), Model = id, Tint = r.Tint, ReceiveShadows = r.ReceiveShadows,
            Shader = r.Shader, Uniforms = r.Uniforms,
        });
        queue.Add(Id, payload, layer, ((r.ReceiveShadows ? 0UL : 1UL) << 56) | ((ulong)((uint)r.Shader.Id & 0xFF) << 48)
            | ((ulong)((uint)id & 0xFFFFF) << 16), r.Tint.A < 255,
            Vector3.Transform(bounds.Center, m), bounds.Radius * RenderQueue3D.MaxScale(m), r.CastShadows);
    }

    public override unsafe void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var p = ref Payload(item.Payload);
            if (!_models.TryGet(p.Model, out var asset)) continue;
            DrawModel(_shader, asset.Native, asset.Native.Meshes, p.Transform, p.Tint, p.ReceiveShadows, p.Shader, p.Uniforms);
        }
    }

    /// <summary>
    /// Draws each mesh of <paramref name="model"/> (or the posed <paramref name="meshes"/>) with its material, tinted. The
    /// shader is the renderer's <paramref name="custom"/> one if set and loaded, else the material's own if the model
    /// file brought one (raylib's default shader doesn't count), else the default lit shader.
    /// </summary>
    internal static unsafe void DrawModel(LitShader shader, in RlModel model, Raylib_cs.Mesh* meshes, in Matrix4x4 transform,
        Color tint, bool receiveShadows, Shader custom, in MaterialUniforms uniforms)
    {
        var defaultShader = Rlgl.GetShaderIdDefault();
        for (var i = 0; i < model.MeshCount; i++)
        {
            var index = model.MeshMaterial != null ? model.MeshMaterial[i] : 0;
            if ((uint)index >= (uint)model.MaterialCount) index = 0;
            var material = model.Materials[index];
            LitProgram program;
            if (!shader.TryUse(custom, out program))
                program = material.Shader.Id != 0 && material.Shader.Id != defaultShader
                    ? shader.Use(material.Shader) // the model's own (never overwritten)
                    : shader.Resolve(default); // Lighting.Shader or the built-in
            program.SetSurface(0f, false, receiveShadows);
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
            Raylib.DrawMesh(meshes[i], material, transform);
            if (bound)
                for (var k = 0; k < MaterialUniforms.Capacity; k++) material.Maps[1 + k].Texture = saved[k];
            map.Color = original;
        }
    }

    [System.Runtime.CompilerServices.InlineArray(MaterialUniforms.Capacity)]
    private struct SavedMaps
    {
        private RlTexture _element;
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

    internal static RlColor Multiply(RlColor a, Color b) => new(
        (byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));
}

/// <summary>
/// Draws the 3D world through one <see cref="Camera3D"/> at a time, called by <see cref="RenderSystem"/> in camera
/// order: render the camera's shadow map (<see cref="RenderShadows"/>, before any surface is bound), then
/// (<see cref="DrawView"/>) clear depth (and color), set up the camera, cull against the frustum, sort, draw the
/// renderables with the lit shaders, then replay the 3D <see cref="Graphics.Draw"/> commands. Game hooks
/// (<see cref="RenderPipeline.AddPass"/>) run before and after the scene, inside the camera's 3D mode.
/// </summary>
internal sealed class Renderer3D(Lighting lighting, LitShader shader, RenderPipeline pipeline, IReadOnlyList<RenderableKind3D> kinds)
{
    private readonly RenderQueue3D _queue = new();
    private readonly ShadowMap _shadows = new();
    private RenderableKind3D[] _kinds = [];
    private RenderItem3D[] _opaque = new RenderItem3D[256];
    private RenderItem3D[] _transparent = new RenderItem3D[64];
    private App _app = null!;
    private int _pipelineVersion = -1;

    private Query<RenderMatrix, DirectionalLight> _directional = null!;
    private Query<RenderMatrix, PointLight> _points = null!;
    private Query<RenderMatrix, SpotLight> _spots = null!;
    private int _maxDirectional, _maxPoint, _maxSpot;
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

    private struct LightData
    {
        public Vector3 Position, Color, Direction;
        public float Range, Intensity;
        public Vector2 Cone;
    }

    /// <summary>The shared lit shaders, for kinds and render passes.</summary>
    public LitShader Shader => shader;

    public void Attach(App app)
    {
        _app = app;
        lighting.LimitsFrozen = true; // compiled into the shaders from here on
        _maxDirectional = lighting.MaxDirectionalLights;
        _maxPoint = lighting.MaxPointLights;
        _maxSpot = lighting.MaxSpotLights;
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
        shader.Load(app.Log);
        _shadows.Load(app.Log);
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
        _shadows.Unload();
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
                    var outer = Math.Clamp(float.IsFinite(light.OuterAngle) ? light.OuterAngle : 30f, 0.1f, 89f);
                    var inner = Math.Clamp(float.IsFinite(light.InnerAngle) ? light.InnerAngle : 0f, 0f, outer);
                    var cosOuter = MathF.Cos(outer * (MathF.PI / 180f));
                    var cosInner = MathF.Cos(inner * (MathF.PI / 180f));
                    if (cosInner - cosOuter < 1e-4f) cosInner = cosOuter + 1e-4f; // smoothstep needs edge0 != edge1
                    if (_allSpotCount == _allSpots.Length) Array.Resize(ref _allSpots, _allSpots.Length * 2);
                    _allSpots[_allSpotCount++] = new LightData
                    {
                        Position = m.Translation,
                        Direction = Vector3.Normalize(forward),
                        Color = LitShader.ToVector(light.Color, light.Intensity),
                        Range = light.Range,
                        Intensity = light.Intensity,
                        Cone = new Vector2(cosInner, cosOuter),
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
        pipeline.Pass.BeginShadow(view, _shadows.View, _shadows.Projection, _shadows.DepthMaterial);
        var start = 0;
        for (var i = 1; i <= casters.Length; i++)
        {
            if (i < casters.Length && casters[i].Kind == casters[start].Kind) continue;
            _kinds[casters[start].Kind].DrawDepth(casters[start..i], _shadows.DepthMaterial);
            start = i;
        }
        pipeline.Pass.End();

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

        var shadowed = _shadows.Active;
        BeginLights(view, shadowed ? _shadowLight : -1, surface.Offscreen);
        if (shadowed)
        {
            Rlgl.ActiveTextureSlot(LitShader.ShadowSlot);
            Rlgl.EnableTexture(_shadows.Target.Depth.Id);
            Rlgl.ActiveTextureSlot(0);
        }
        var pass = pipeline.Pass;
        pass.Begin3D(view, surface, RenderStage.BeforeScene);
        try
        {
            pipeline.RunPasses(RenderStage.BeforeScene, pass); // logs a throwing hook and goes on
            DrawItems(view);
            draw.Execute3D();
            pass.Stage = RenderStage.AfterScene;
            pipeline.RunPasses(RenderStage.AfterScene, pass);
        }
        finally
        {
            // Also when a custom renderable throws: don't leave the pass active or 3D mode open for the next camera.
            pass.End();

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
    }

    /// <summary>Picks this camera's lights (the strongest visible point and spot lights) and starts the shader pass.</summary>
    private void BeginLights(in CameraView view, int shadowLight, bool offscreen)
    {
        var frustum = Frustum.From(view.ViewProjection);
        var points = Select(_allPoints, _allPointCount, frustum, view.Position, _pointScore, _pointPosition, _pointColor, _pointRange, null, null);
        var spots = Select(_allSpots, _allSpotCount, frustum, view.Position, _spotScore, _spotPosition, _spotColor, _spotRange, _spotDirection, _spotCone);
        var ambient = lighting.Ambient;
        shader.BeginView(view.Position, LitShader.ToVector(ambient.Color, ambient.Intensity),
            _dirDirection, _dirColor, _dirCount,
            _pointPosition, _pointColor, _pointRange, points,
            _spotPosition, _spotDirection, _spotColor, _spotRange, _spotCone, spots,
            lighting.Fog, shadowLight, _shadows, offscreen);
    }

    /// <summary>Keeps the best lights in view (bright and near), sorted by score: insertion into a small array.</summary>
    private static int Select(LightData[] all, int allCount, in Frustum frustum, Vector3 eye, float[] score,
        Vector3[] position, Vector3[] color, float[] range, Vector3[]? direction, Vector2[]? cone)
    {
        var max = score.Length;
        var count = 0;
        if (max == 0) return 0;
        for (var i = 0; i < allCount; i++)
        {
            ref readonly var p = ref all[i];
            if (!frustum.Intersects(p.Position, p.Range)) continue;
            var s = p.Intensity / (1f + Vector3.DistanceSquared(p.Position, eye) / (p.Range * p.Range));
            if (count == max && s <= score[count - 1]) continue;
            var j = count < max ? count++ : count - 1;
            while (j > 0 && score[j - 1] < s)
            {
                score[j] = score[j - 1];
                position[j] = position[j - 1];
                color[j] = color[j - 1];
                range[j] = range[j - 1];
                if (direction != null) direction[j] = direction[j - 1];
                if (cone != null) cone[j] = cone[j - 1];
                j--;
            }
            score[j] = s;
            position[j] = p.Position;
            color[j] = p.Color;
            range[j] = p.Range;
            if (direction != null) direction[j] = p.Direction;
            if (cone != null) cone[j] = p.Cone;
        }
        return count;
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
