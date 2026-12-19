using System.Numerics;
using Raylib_cs;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// Draws one emitter's particles as textured quads through raylib's batched immediate mode (one draw call per emitter
/// and texture). Shared by the 2D and 3D particle kinds.
/// </summary>
internal sealed class ParticleRenderer
{
    private const int Quads = 0x0007; // RL_QUADS

    private Textures _textures = null!;
    private Texture _circle, _soft;
    private float[] _depth = new float[64];
    private int[] _order = new int[64];

    public void Attach(App app) => _textures = app.Resources.Get<Textures>();

    private RlTexture Look(ParticleLook look)
    {
        if (look == ParticleLook.Square)
            return new RlTexture { Id = Rlgl.GetTextureIdDefault(), Width = 1, Height = 1, Mipmaps = 1, Format = PixelFormat.UncompressedR8G8B8A8 };
        ref var texture = ref look == ParticleLook.Circle ? ref _circle : ref _soft;
        if (!texture.IsValid)
        {
            // Generated once, on first use (the window exists then); freed with the other created textures at shutdown.
            const int size = 64;
            var pixels = new Color[size * size];
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                {
                    var d = new Vector2(x + 0.5f - size / 2f, y + 0.5f - size / 2f).Length() / (size / 2f);
                    var a = look == ParticleLook.Circle
                        ? Math.Clamp((1f - d) * size / 2f, 0f, 1f)          // one-pixel antialiased edge
                        : MathF.Pow(Math.Clamp(1f - d, 0f, 1f), 1.6f);       // soft falloff
                    pixels[y * size + x] = new Color(255, 255, 255, (byte)(a * 255f + 0.5f));
                }
            texture = _textures.Create(size, size, pixels);
            _textures.SetFilter(texture, TextureFilter.Bilinear);
        }
        return _textures.Resolve(texture.Id);
    }

    /// <summary>The texture an emitter draws with; id 0 while a loaded texture isn't ready.</summary>
    public RlTexture TextureFor(in ParticleEmitter config) =>
        config.Texture.IsValid ? _textures.Resolve(config.Texture.Id) : Look(config.Look);

    /// <summary>
    /// Draws <paramref name="pool"/>'s particles as quads spanned by <paramref name="right"/> and <paramref name="up"/>
    /// (world directions of the texture's +u and -v). With <paramref name="sortForward"/> set (alpha-blended 3D),
    /// particles are drawn back to front along it from <paramref name="eye"/>. With <paramref name="batch"/> (2D,
    /// M19 S6; 3D: <see cref="Batch3D.Core"/>, S7d) the quads go into Yeti's batch on the device; without it (a 3D camera
    /// that isn't on the device, transitional) into raylib's.
    /// </summary>
    public void Draw(ParticlePool pool, Vector3 right, Vector3 up, Vector3 eye, Vector3? sortForward, ParticleLights? lights = null,
        Batch2D? batch = null)
    {
        ref readonly var config = ref pool.Config;
        var texture = TextureFor(config);
        if (texture.Id == 0 || pool.Count == 0) return;
        var handle = batch != null ? GpuInterop.HandleOf(texture.Id) : default;

        var local = config.Space == ParticleSpace.Local;
        ref readonly var m = ref pool.Matrix;
        var sizeScale = local ? new Vector3(m.M11, m.M12, m.M13).Length() : 1f;
        var columns = Math.Max(1, config.SheetColumns);
        var rows = Math.Max(1, config.SheetRows);
        var frames = columns * rows;
        var du = 1f / columns;
        var dv = 1f / rows;
        var tint = new Vector4(config.Tint.R, config.Tint.G, config.Tint.B, config.Tint.A) * (1f / 255f);

        // Optional back-to-front order (reused arrays, no allocation).
        var count = pool.Count;
        var sorted = sortForward.HasValue && config.Blend == ParticleBlend.Alpha && count > 1;
        if (sorted)
        {
            if (_depth.Length < count)
            {
                _depth = new float[Math.Max(count, _depth.Length * 2)];
                _order = new int[_depth.Length];
            }
            var forward = sortForward!.Value;
            for (var i = 0; i < count; i++)
            {
                var p = pool.Items[i].Position;
                if (local) p = Vector3.Transform(p, m);
                _depth[i] = -Vector3.Dot(p - eye, forward); // far first
                _order[i] = i;
            }
            Array.Sort(_depth, _order, 0, count);
        }

        // No culling changes: the quads wind like raylib's own (tl, bl, br, tr facing the viewer), so they pass whatever
        // face culling the pass set up, including the flipped winding of off-screen 3D surfaces.
        var shaded = lights is { Active: true };
        var additive = config.Blend == ParticleBlend.Additive;
        if (batch != null)
        {
            batch.Flush();
            if (additive) batch.SetBlend(Batch2D.Blend.Additive);
            batch.SetTexture(handle);
        }
        else
        {
            Rlgl.DrawRenderBatchActive();
            if (additive) Raylib.BeginBlendMode(BlendMode.Additive);
            Rlgl.SetTexture(texture.Id);
        }
        for (var k = 0; k < count; k++)
        {
            ref readonly var p = ref pool.Items[sorted ? _order[k] : k];
            var t = p.Age / p.Life;
            var color = tint * config.ColorOverLifetime.Evaluate(t);
            color.W *= config.AlphaOverLifetime.Evaluate(t);
            if (color.W <= 0.002f) continue;
            var half = p.Size * config.SizeOverLifetime.Evaluate(t) * sizeScale * 0.5f;
            if (!(half > 0)) continue;

            int frame;
            if (frames == 1) frame = 0;
            else if (config.FrameRate > 0) frame = (p.Frame + (int)(p.Age * config.FrameRate)) % frames;
            else if (config.RandomFrame) frame = p.Frame;
            else frame = Math.Min((int)(t * frames), frames - 1);
            var u0 = frame % columns * du;
            var v0 = frame / columns * dv;

            var center = local ? Vector3.Transform(p.Position, m) : p.Position;
            if (shaded) color = lights!.Shade(color, center, eye, additive);
            var (s, c) = MathF.SinCos(p.Rotation);
            var ax = (right * c + up * s) * half;
            var ay = (up * c - right * s) * half;
            var tl = center - ax + ay;
            var bl = center - ax - ay;
            var br = center + ax - ay;
            var tr = center + ax + ay;

            if (batch != null)
            {
                Batch3D.EmitBillboard(batch, handle, center, ax, ay, new Vector4(u0, v0, du, dv),
                    ToByte(color.X), ToByte(color.Y), ToByte(color.Z), ToByte(color.W));
                continue;
            }
            Rlgl.CheckRenderBatchLimit(4);
            Rlgl.SetTexture(texture.Id); // a flush above resets it
            Rlgl.Begin(Quads);
            Rlgl.Color4ub(ToByte(color.X), ToByte(color.Y), ToByte(color.Z), ToByte(color.W));
            Rlgl.TexCoord2f(u0, v0);
            Rlgl.Vertex3f(tl.X, tl.Y, tl.Z);
            Rlgl.TexCoord2f(u0, v0 + dv);
            Rlgl.Vertex3f(bl.X, bl.Y, bl.Z);
            Rlgl.TexCoord2f(u0 + du, v0 + dv);
            Rlgl.Vertex3f(br.X, br.Y, br.Z);
            Rlgl.TexCoord2f(u0 + du, v0);
            Rlgl.Vertex3f(tr.X, tr.Y, tr.Z);
            Rlgl.End();
        }
        if (batch != null)
        {
            batch.SetTexture(default);
            batch.Flush();
            if (additive) batch.SetBlend(Batch2D.Blend.Alpha);
            return;
        }
        Rlgl.SetTexture(0);
        Rlgl.DrawRenderBatchActive();
        if (additive) Raylib.EndBlendMode();
    }

    private static byte ToByte(float v) => (byte)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f);
}

/// <summary>Gathers and draws 2D <see cref="ParticleEmitter"/>s (entities without a <c>Transform3D</c>), sorted by <see cref="DrawOrder"/>.</summary>
internal sealed class ParticleKind2D(ParticleRenderer renderer) : RenderableKind<ParticleKind2D.Item>
{
    internal struct Item
    {
        public ParticlePool Pool;
    }

    private Particles _particles = null!;
    private Batch2D _batch = null!;

    public override void Attach(App app)
    {
        _particles = app.Resources.Get<Particles>();
        _batch = app.Resources.Get<Batch2D>();
        renderer.Attach(app);
    }

    public override void Gather(RenderQueue queue)
    {
        ClearPayload();
        foreach (var pool in _particles.Pools)
        {
            if (pool.Is3D || pool.Count == 0) continue;
            Vector2 min, max;
            if (pool.Config.Space == ParticleSpace.Local)
            {
                // Bounds of the transformed local box.
                ref readonly var m = ref pool.Matrix;
                var c0 = Transform(pool.Min.X, pool.Min.Y, m);
                var c1 = Transform(pool.Max.X, pool.Min.Y, m);
                var c2 = Transform(pool.Min.X, pool.Max.Y, m);
                var c3 = Transform(pool.Max.X, pool.Max.Y, m);
                min = Vector2.Min(Vector2.Min(c0, c1), Vector2.Min(c2, c3));
                max = Vector2.Max(Vector2.Max(c0, c1), Vector2.Max(c2, c3));
            }
            else
            {
                min = new Vector2(pool.Min.X, pool.Min.Y);
                max = new Vector2(pool.Max.X, pool.Max.Y);
            }
            var payload = AddPayload(new Item { Pool = pool });
            var batch = (uint)pool.Config.Texture.Id & 0xFFFFF;
            queue.Add(Id, payload, pool.Order, batch, min, max);
        }
    }

    private static Vector2 Transform(float x, float y, in Matrix4x4 m) =>
        new(x * m.M11 + y * m.M21 + m.M41, x * m.M12 + y * m.M22 + m.M42);

    public override void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context)
    {
        // 2D is y-down: the texture's top (-v) is towards -Y.
        foreach (ref readonly var item in run)
            renderer.Draw(Payload(item.Payload).Pool, Vector3.UnitX, -Vector3.UnitY, Vector3.Zero, null, batch: _batch);
    }
}

/// <summary>
/// Gathers and draws 3D <see cref="ParticleEmitter"/>s as camera-facing billboards in the transparent pass (after
/// opaque items, depth-tested, without writing depth).
/// </summary>
/// <remarks>
/// The camera's axes come from its view: <see cref="MeshDraw.View"/> on the device (M19 S7d), else rlgl's modelview,
/// which <see cref="Renderer3D"/> sets to the camera's view matrix for the whole pass.
/// </remarks>
internal sealed class ParticleKind3D(ParticleRenderer renderer) : RenderableKind3D<ParticleKind3D.Item>
{
    internal struct Item
    {
        public ParticlePool Pool;
    }

    private Particles _particles = null!;
    private ParticleLights _lights = null!;
    private LitShader _shader = null!;
    private Batch3D? _batch;

    /// <summary>The frame's gathered lights, for <see cref="ParticleLighting.Lit"/> emitters (set by the client plugin).</summary>
    public Renderer3D? Lights { get; set; }

    public override void Attach(App app, LitShader shader)
    {
        _shader = shader;
        app.Resources.TryGet(out _batch);
        _particles = app.Resources.Get<Particles>();
        _lights = new ParticleLights(app.Resources.Get<Lighting>());
        renderer.Attach(app);
    }

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        foreach (var pool in _particles.Pools)
        {
            if (!pool.Is3D || pool.Count == 0 || pool.Config.Mesh.IsValid) continue; // mesh particles: MeshParticleKind3D
            var center = (pool.Min + pool.Max) * 0.5f;
            var radius = (pool.Max - pool.Min).Length() * 0.5f;
            if (pool.Config.Space == ParticleSpace.Local)
            {
                radius *= RenderQueue3D.MaxScale(pool.Matrix);
                center = Vector3.Transform(center, pool.Matrix);
            }
            var payload = AddPayload(new Item { Pool = pool });
            queue.Add(Id, payload, pool.Order.Layer, 0, transparent: true, center, radius);
        }
    }

    /// <summary>Particles cast no shadows.</summary>
    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, Raylib_cs.Material depth) { }

    /// <inheritdoc />
    public override bool UsesDevice => true; // M19 S7d: billboards through Batch3D

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        // The camera's view (raylib order), stored transposed relative to System.Numerics: its rows are the camera's
        // right, up and back axes in world space. On the device: Batch3D in the camera's pass, depth-tested, no depth write.
        var meshes = _shader.MeshDraw;
        var device = meshes.Active && _batch != null;
        var view = device ? meshes.View.View : Rlgl.GetMatrixModelview();
        var right = new Vector3(view.M11, view.M12, view.M13);
        var up = new Vector3(view.M21, view.M22, view.M23);
        var forward = -new Vector3(view.M31, view.M32, view.M33);
        var eye = Matrix4x4.Invert(Matrix4x4.Transpose(view), out var inverse) ? inverse.Translation : Vector3.Zero;

        if (device) _batch!.Begin(Batch3DTarget.ForCamera(meshes), Yeti.Backend.DepthState.ReadOnly);
        else
        {
            MeshDraw.ToRaylib();
            Rlgl.DrawRenderBatchActive();
            Rlgl.DisableDepthMask();
        }
        foreach (ref readonly var item in run)
        {
            var pool = Payload(item.Payload).Pool;
            var lights = pool.Config.Lighting != ParticleLighting.Unlit && _lights.Prepare(pool, Lights, _particles.MaxLightsPerEmitter) ? _lights : null;
            renderer.Draw(pool, right, up, eye, forward, lights, device ? _batch!.Core : null);
        }
        if (device)
        {
            _batch!.End();
            return;
        }
        Rlgl.DrawRenderBatchActive();
        Rlgl.EnableDepthMask();
    }
}

/// <summary>
/// One <see cref="ParticleLighting"/> emitter's light and fog for this draw: the scene's ambient, directional lights
/// and fog, plus the strongest point and spot lights reaching the emitter's bounds (reused buffers, no allocation).
/// </summary>
internal sealed class ParticleLights(Lighting lighting)
{
    private int[] _points = new int[4], _spots = new int[4];
    private float[] _scores = new float[4];
    private int _pointCount, _spotCount;
    private bool _lit, _fogged;
    private Vector3 _ambient, _fogColor;
    private float _fogStart, _fogEnd;
    private Renderer3D? _source;

    /// <summary>Whether <see cref="Shade"/> changes anything for the prepared emitter.</summary>
    public bool Active => _lit || _fogged;

    /// <summary>Gets ready to shade <paramref name="pool"/>; false when it needs nothing (no fog to apply, say).</summary>
    public bool Prepare(ParticlePool pool, Renderer3D? source, int maxLights)
    {
        var center = (pool.Min + pool.Max) * 0.5f;
        var radius = (pool.Max - pool.Min).Length() * 0.5f;
        if (pool.Config.Space == ParticleSpace.Local)
        {
            radius *= RenderQueue3D.MaxScale(pool.Matrix);
            center = Vector3.Transform(center, pool.Matrix);
        }
        return Prepare(pool.Config.Lighting, center, radius, source, maxLights);
    }

    /// <summary>Gets ready to shade something lit by <paramref name="mode"/> within the sphere <paramref name="center"/>, <paramref name="radius"/> (trails share this).</summary>
    public bool Prepare(ParticleLighting mode, Vector3 center, float radius, Renderer3D? source, int maxLights)
    {
        _source = source;
        _lit = (mode & ParticleLighting.Lit) != 0;
        _fogged = (mode & ParticleLighting.Fog) != 0 && lighting.Fog.HasValue;
        if (_fogged)
        {
            var fog = lighting.Fog!.Value;
            _fogColor = LitShader.ToVector(fog.Color, 1f);
            _fogStart = fog.Start;
            _fogEnd = fog.End;
        }
        _pointCount = _spotCount = 0;
        if (_lit)
        {
            _ambient = LitShader.ToVector(lighting.Ambient.Color, lighting.Ambient.Intensity);
            if (_points.Length < maxLights)
            {
                _points = new int[maxLights];
                _spots = new int[maxLights];
                _scores = new float[maxLights];
            }
            if (source != null && maxLights > 0)
            {
                _pointCount = ParticleShading.Select(source.GatheredPointLights, center, radius, _points.AsSpan(0, maxLights), _scores);
                _spotCount = ParticleShading.Select(source.GatheredSpotLights, center, radius, _spots.AsSpan(0, maxLights), _scores);
            }
        }
        return Active;
    }

    /// <summary>A particle's color (0..1 rgba) lit and fogged at <paramref name="position"/>, seen from <paramref name="eye"/>.</summary>
    public Vector4 Shade(Vector4 color, Vector3 position, Vector3 eye, bool additive)
    {
        var toEye = eye - position;
        var distance = toEye.Length();
        if (_lit)
        {
            var normal = distance > 1e-5f ? toEye / distance : Vector3.UnitY;
            var light = _source != null
                ? ParticleShading.Light(position, normal, _ambient, _source.DirectionalDirections, _source.DirectionalColors,
                    _source.GatheredPointLights, _points.AsSpan(0, _pointCount), _source.GatheredSpotLights, _spots.AsSpan(0, _spotCount))
                : _ambient;
            color = new Vector4(color.X * light.X, color.Y * light.Y, color.Z * light.Z, color.W);
        }
        if (_fogged) color = ParticleShading.ApplyFog(color, ParticleShading.Visibility(distance, _fogStart, _fogEnd), _fogColor, additive);
        return color;
    }
}
