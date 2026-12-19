using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Backend;
using RlMaterial = Raylib_cs.Material;

namespace Yeti.Graphics;

/// <summary>Where in a camera's frame a hook added with <see cref="RenderPipeline.AddPass"/> runs.</summary>
public enum RenderStage
{
    /// <summary>
    /// After the camera is set up and its viewport cleared, before its renderables: in world space (2D camera
    /// transform or 3D view, depth-tested), e.g. a sky or a background.
    /// </summary>
    BeforeScene,

    /// <summary>After the camera's renderables and world-space <see cref="Draw"/> commands, still in world space.</summary>
    AfterScene,

    /// <summary>
    /// After the scene, in the camera's color buffer but in screen space (surface pixels, <see cref="RenderPass.Viewport"/>),
    /// before post-processing reads it: full-screen overlays that should be bloomed and tone mapped. Runs for cameras
    /// without a <see cref="PostProcess"/> too, right after <see cref="AfterScene"/>.
    /// </summary>
    BeforePostProcess,

    /// <summary>
    /// After post-processing has written the camera's final image to its output (the window or its
    /// <see cref="RenderTarget"/>), in screen space, clipped to the viewport: per-camera overlays untouched by
    /// post-processing.
    /// </summary>
    AfterPostProcess,
}

/// <summary>
/// Immediate drawing inside a camera pass: given to <see cref="Renderable2D.Draw"/>, <see cref="Renderable3D.Draw"/> and
/// hooks added with <see cref="RenderPipeline.AddPass"/>. Unlike the buffered <see cref="Draw"/> resource, every call
/// draws now, in the current camera's space. Only valid during the callback it was given to.
/// </summary>
/// <remarks>
/// <para><b>2D</b> calls (<see cref="Line"/>, <see cref="Rect(Rect, Color)"/>, <see cref="Circle"/>, <see cref="Texture(Texture, Rect, Rect, Vector2, float, Color)"/>,
/// <see cref="Text"/>) use world units in a 2D camera and surface pixels in screen-space stages. <b>3D</b> calls
/// (<see cref="Mesh"/>, <see cref="MeshInstanced"/>, <see cref="Model"/>, <see cref="Line3D"/>) need a 3D camera in a
/// world-space stage; meshes are lit like <see cref="MeshRenderer"/>s, and inside <see cref="Renderable3D.DrawShadows"/>
/// they draw depth only (once per shadow map tile: each directional cascade, spot light and point light face).</para>
/// <para><b>Screen shaders</b>: <see cref="BeginShader"/> makes 2D draws (textures, rectangles) use a shader from
/// <see cref="Shaders.Load"/>, with values from the <c>SetUniform</c> methods, until <see cref="EndShader"/>.</para>
/// <para>Calls allocate nothing (text in raylib's UTF-8 path aside); call from the main thread inside the callback.</para>
/// </remarks>
public sealed unsafe class RenderPass
{
    private readonly Textures _textures;
    private readonly Fonts _fonts;
    private readonly Meshes _meshes;
    private readonly Models _models;
    private readonly Shaders _shaders;
    private readonly Time _time;
    private LitShader? _lit;
    private Frustum _frustum;
    private InstanceData[] _instances = new InstanceData[256];
    private bool _shadow, _active, _inShader;

    internal RenderPass(Textures textures, Fonts fonts, Meshes meshes, Models models, Shaders shaders, Time time)
    {
        _textures = textures;
        _fonts = fonts;
        _meshes = meshes;
        _models = models;
        _shaders = shaders;
        _time = time;
    }

    internal void SetLit(LitShader lit) => _lit = lit;

    /// <summary>The camera entity being drawn (for the shadow pass, the camera the shadow map is for).</summary>
    public Entity Camera { get; private set; }

    /// <summary>The stage being drawn: for <see cref="Renderable2D"/> and <see cref="Renderable3D"/> draws, between
    /// <see cref="RenderStage.BeforeScene"/> and <see cref="RenderStage.AfterScene"/>.</summary>
    public RenderStage Stage { get; internal set; }

    /// <summary>Whether the camera is a <see cref="Camera3D"/>.</summary>
    public bool Is3D { get; private set; }

    /// <summary>True in the screen-space stages (<see cref="RenderStage.BeforePostProcess"/>, <see cref="RenderStage.AfterPostProcess"/>): coordinates are surface pixels.</summary>
    public bool IsScreenSpace => Stage is RenderStage.BeforePostProcess or RenderStage.AfterPostProcess;

    /// <summary>True inside <see cref="Renderable3D.DrawShadows"/>: 3D draws write depth only, from the light's view (a directional cascade, a spot light, or one face of a point light).</summary>
    public bool IsShadowPass => _shadow;

    /// <summary>True when drawing into an off-screen buffer (a <see cref="RenderTarget"/> or the post-processing buffer), where Y is flipped.</summary>
    public bool Offscreen { get; private set; }

    /// <summary>The camera's viewport on its surface, in surface pixels (logical: window pixels, or target pixels).</summary>
    public Rect Viewport { get; private set; }

    /// <summary>The world-space bounds a 2D camera sees (for culling inside a renderable); empty for 3D cameras.</summary>
    public Rect ViewBounds { get; private set; }

    /// <summary>The 3D camera's position (for the shadow pass: the viewing camera's).</summary>
    public Vector3 ViewPosition { get; private set; }

    /// <summary>The 3D camera's forward axis, normalized.</summary>
    public Vector3 ViewForward { get; private set; }

    /// <summary>The view matrix (System.Numerics row-vector order). In the shadow pass, the light's.</summary>
    public Matrix4x4 View { get; private set; }

    /// <summary>The projection matrix (OpenGL clip space, row-vector order, before any off-screen Y flip). In the shadow pass, the light's.</summary>
    public Matrix4x4 Projection { get; private set; }

    /// <summary><see cref="View"/> times <see cref="Projection"/>.</summary>
    public Matrix4x4 ViewProjection => View * Projection;

    /// <summary>Scaled seconds since start (<see cref="Time.Elapsed"/>), for animation.</summary>
    public double Time => _time.Elapsed;

    // ---- engine state ----

    internal void Begin2D(in CameraView view, in RenderSurface surface, Vector2 viewMin, Vector2 viewMax, RenderStage stage)
    {
        Common(view, surface, stage);
        Is3D = false;
        ViewBounds = new Rect(viewMin.X, viewMin.Y, viewMax.X - viewMin.X, viewMax.Y - viewMin.Y);
    }

    internal void Begin3D(in CameraView view, in RenderSurface surface, RenderStage stage)
    {
        Common(view, surface, stage);
        Is3D = true;
        ViewBounds = default;
        ViewPosition = view.Position;
        ViewForward = view.Forward;
        View = view.View;
        Projection = view.Projection;
        _frustum = Frustum.From(view.ViewProjection);
    }

    /// <summary>A screen-space stage for <paramref name="view"/> on <paramref name="surface"/>.</summary>
    internal void BeginScreen(in CameraView view, in RenderSurface surface, RenderStage stage)
    {
        Common(view, surface, stage);
        Is3D = view.Is3D;
        if (!Is3D) return;
        ViewPosition = view.Position;
        ViewForward = view.Forward;
        View = view.View;
        Projection = view.Projection;
    }

    /// <summary>The frustum the current camera pass (or shadow tile) culls against.</summary>
    internal ref readonly Frustum Frustum => ref _frustum;

    internal void BeginShadow(in CameraView view, in Matrix4x4 lightView, in Matrix4x4 lightProjection, in Frustum lightFrustum)
    {
        Camera = view.Entity;
        Stage = RenderStage.BeforeScene;
        Is3D = true;
        Offscreen = true;
        ViewPosition = view.Position;
        ViewForward = view.Forward;
        View = lightView; // System.Numerics order, like the camera's
        Projection = lightProjection;
        _frustum = lightFrustum;
        _shadow = true;
        _active = true;
    }

    private void Common(in CameraView view, in RenderSurface surface, RenderStage stage)
    {
        _surface = surface; // 2D calls in a 3D world-space stage draw on it (S6)
        _fullWindow = view.FullWindow;
        Camera = view.Entity;
        Stage = stage;
        Offscreen = surface.Offscreen;
        Viewport = new Rect(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight);
        _shadow = false;
        _active = true;
    }

    internal void End()
    {
        if (_inShader) EndShader();
        _active = false;
        _shadow = false;
    }

    private void Check()
    {
        if (!_active) throw new InvalidOperationException("A RenderPass can only draw inside the callback it was given to.");
    }

    // ---- 2D ----

    private Batch2D? _batch;
    private RenderSurface _surface;
    private bool _fullWindow;

    /// <summary>The 2D batch the 2D calls draw into (set by the client plugin).</summary>
    internal void SetBatch(Batch2D batch) => _batch = batch;

    /// <summary>
    /// The 2D batch, inside the section the camera pass opened (a 2D camera, a screen-space stage). In a 3D camera's
    /// world-space stage no section is open: <paramref name="opened"/> is set and the call opens one with the camera's
    /// view and projection, which <see cref="Done"/> closes again, so 3D drawing (still raylib's until S7a) stays in order.
    /// </summary>
    private Batch2D Begin2D(out bool opened)
    {
        Check();
        var b = _batch ?? throw new InvalidOperationException("This RenderPass has no 2D batch.");
        opened = !b.Active;
        if (opened)
        {
            // M19 S7a: with the 3D camera on the device, 2D in its world-space stages draws inside the camera's section.
            RenderPassDesc? cameraPass = null;
            if (_shadow) _lit?.MeshDraw.Yield(); // S7b: the atlas pass ends before the batch opens its own
            if (Is3D && !IsScreenSpace && !_shadow && _lit?.MeshDraw is { InCamera: true } meshes)
            {
                meshes.EnsureSection();
                cameraPass = meshes.Pass;
            }
            b.Begin(Batch2D.For3D(_surface, View, Projection, Viewport, cameraPass));
            if (!_fullWindow) b.SetScissor(_surface.GlRect((int)Viewport.X, (int)Viewport.Y, (int)Viewport.Width, (int)Viewport.Height));
        }
        return b;
    }

    private static void Done(Batch2D b, bool opened)
    {
        if (opened) b.End();
    }

    /// <summary>Draws a line segment.</summary>
    public void Line(Vector2 from, Vector2 to, Color color, float thickness = 1f)
    {
        var b = Begin2D(out var opened);
        Shapes2D.LineEx(b, from, to, thickness, color);
        Done(b, opened);
    }

    /// <summary>Draws a filled axis-aligned rectangle.</summary>
    public void Rect(Rect rect, Color color)
    {
        var b = Begin2D(out var opened);
        Shapes2D.RectangleRec(b, rect, color);
        Done(b, opened);
    }

    /// <summary>Draws a rectangle outline inside <paramref name="rect"/>.</summary>
    public void RectOutline(Rect rect, Color color, float thickness = 1f)
    {
        var b = Begin2D(out var opened);
        Shapes2D.RectangleLinesEx(b, rect, thickness, color);
        Done(b, opened);
    }

    /// <summary>Draws a filled circle.</summary>
    public void Circle(Vector2 center, float radius, Color color)
    {
        var b = Begin2D(out var opened);
        Shapes2D.CircleV(b, center, radius, color);
        Done(b, opened);
    }

    /// <summary>Draws a whole texture stretched over <paramref name="destination"/>, tinted. A loading or missing texture draws the magenta checker.</summary>
    public void Texture(Texture texture, Rect destination, Color tint)
    {
        Check();
        var native = _textures.View(texture.Id);
        if (!native.IsValid) return;
        var b = Begin2D(out var opened);
        Shapes2D.TexturePro(b, native, new Rect(0, 0, native.Width, native.Height), destination, Vector2.Zero, 0f, tint);
        Done(b, opened);
    }

    /// <summary>
    /// Draws the <paramref name="source"/> pixels of a texture into <paramref name="destination"/>, rotated by
    /// <paramref name="rotationDegrees"/> around <paramref name="origin"/> (relative to the destination's top-left). A
    /// negative source width or height flips it. This is a textured quad: with <see cref="BeginShader"/> it runs the
    /// shader over the quad.
    /// </summary>
    public void Texture(Texture texture, Rect source, Rect destination, Vector2 origin, float rotationDegrees, Color tint)
    {
        Check();
        var native = _textures.View(texture.Id);
        if (!native.IsValid) return;
        var b = Begin2D(out var opened);
        Shapes2D.TexturePro(b, native, source, destination, origin, rotationDegrees, tint);
        Done(b, opened);
    }

    /// <summary>Draws text with its top-left corner at <paramref name="position"/>; <paramref name="size"/> is the line height. UTF-8 aware.</summary>
    public void Text(Font font, string text, Vector2 position, float size, Color color)
    {
        Check();
        ArgumentNullException.ThrowIfNull(text);
        var b = Begin2D(out var opened);
        TextRenderer.Draw(b, _fonts.Glyphs(font), text, position, size, Fonts.Spacing(font, size), color);
        Done(b, opened);
    }

    // ---- screen shaders ----

    /// <summary>
    /// Draws the following 2D calls with a screen shader (<see cref="Shaders.Load"/>) until <see cref="EndShader"/> or
    /// the end of the callback. A shader that isn't loaded leaves the default one in place. Its <c>time</c> uniform is
    /// set if declared.
    /// </summary>
    public void BeginShader(Shader shader)
    {
        Check();
        if (_inShader) EndShader();
        if (!_shaders.TryGetProgram(shader.Id, out var program) || _batch is not { Active: true } b) return;
        b.SetShader(program);
        _inShader = true;
        var time = program.Find("time", UniformType.Float);
        if (time < 0 || !program.Ok) return;
        var w = program.Begin();
        w.Set(time, (float)_time.Elapsed);
        b.PushUniforms(w.Done());
    }

    /// <summary>Ends <see cref="BeginShader"/>: flushes and returns to the default shader.</summary>
    public void EndShader()
    {
        if (!_inShader) return;
        _batch?.SetShader(null);
        _inShader = false;
    }

    /// <summary>
    /// Sets a <c>float</c> uniform on a loaded shader. Names the shader doesn't use are ignored (so are names declared
    /// with another type). Like every <c>SetUniform</c>, it first flushes the pending 2D batch, so draws made before it
    /// keep the old value.
    /// </summary>
    public void SetUniform(Shader shader, string name, float value)
    {
        if (Member(shader, name, UniformType.Float, out var program) is var m and >= 0)
        {
            var w = program.Begin();
            w.Set(m, value);
            Push(w.Done());
        }
    }

    /// <summary>Sets a <c>vec2</c> uniform.</summary>
    public void SetUniform(Shader shader, string name, Vector2 value)
    {
        if (Member(shader, name, UniformType.Vec2, out var program) is var m and >= 0)
        {
            var w = program.Begin();
            w.Set(m, value);
            Push(w.Done());
        }
    }

    /// <summary>Sets a <c>vec3</c> uniform.</summary>
    public void SetUniform(Shader shader, string name, Vector3 value)
    {
        if (Member(shader, name, UniformType.Vec3, out var program) is var m and >= 0)
        {
            var w = program.Begin();
            w.Set(m, value);
            Push(w.Done());
        }
    }

    /// <summary>Sets a <c>vec4</c> uniform.</summary>
    public void SetUniform(Shader shader, string name, Vector4 value)
    {
        if (Member(shader, name, UniformType.Vec4, out var program) is var m and >= 0)
        {
            var w = program.Begin();
            w.Set(m, value);
            Push(w.Done());
        }
    }

    /// <summary>Sets a <c>vec4</c> uniform to a color, channels 0..1.</summary>
    public void SetUniform(Shader shader, string name, Color value) =>
        SetUniform(shader, name, new Vector4(value.R, value.G, value.B, value.A) / 255f);

    /// <summary>Sets an <c>int</c> uniform.</summary>
    public void SetUniform(Shader shader, string name, int value)
    {
        if (Member(shader, name, UniformType.Int, out var program) is var m and >= 0)
        {
            var w = program.Begin();
            w.Set(m, value);
            Push(w.Done());
        }
    }

    /// <summary>Binds a texture to a <c>sampler2D</c> uniform for the 2D draws that follow (until the batch flushes).</summary>
    public void SetUniform(Shader shader, string name, Texture value)
    {
        Check();
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!_shaders.TryGetProgram(shader.Id, out var program)) return;
        var unit = program.FindTexture(name);
        if (unit < 0) return;
        var texture = _textures.View(value.Id);
        if (!texture.IsValid || _batch is not { } b) return;
        b.Flush(); // draws already batched keep the texture they were made with
        b.SetExtraTexture(unit, texture.Handle);
    }

    /// <summary>The member to set, after flushing the 2D batch; -1 (and no flush) when there is nothing to set.</summary>
    private int Member(Shader shader, string name, UniformType type, out GpuProgram program)
    {
        Check();
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!_shaders.TryGetProgram(shader.Id, out program) || !program.Ok) return -1;
        var member = program.Find(name, type);
        if (member >= 0) _batch?.Flush(); // draws already batched keep the value they were made with
        return member;
    }

    /// <summary>Applies a screen shader's uniform for the 2D draws that follow (on the device's command list).</summary>
    private void Push(UniformBlock block) => _batch?.PushUniforms(block);

    // ---- 3D ----

    /// <summary>
    /// Draws a mesh with a material at <paramref name="world"/> (System.Numerics order, scale included), lit by this
    /// camera's lights, shadows and fog like a <see cref="MeshRenderer"/>, or with the material's own
    /// <see cref="Material.Shader"/>. In the shadow pass it writes depth only. Not culled or sorted: the caller decides.
    /// </summary>
    public void Mesh(Mesh mesh, in Material material, in Matrix4x4 world, bool receiveShadows = true)
    {
        Check3D();
        if (!_meshes.TryGet(mesh.Id, out var native, out _)) return;
        var transform = Matrix4x4.Transpose(world);
        var lit = _lit!;
        lit.Stats.MeshDraws++;
        var texture = material.Texture.IsValid ? _textures.Resolve(material.Texture.Id) : default;
        Span<TextureBinding> textures = stackalloc TextureBinding[MeshDraw.MaterialMaps];
        MeshGpu? gpu = null;
        if (_shadow)
        {
            var depth = lit.Depth.Resolve(material.Shader);
            var dm = lit.Depth.Material(depth, material.Uniforms);
            if (material.AlphaCutoff > 0) dm = lit.Depth.CutoutMaterial(ref depth, material.AlphaCutoff, texture, material.Albedo.A);
            // M19 S7b: the shadow atlas pass is on the device too.
            var depthCount = lit.MeshDraw.Active && GpuInterop.TryGet(native.VaoId, out gpu) ? MeshDraw.MaterialBindings(dm, MeshDraw.MaterialMaps, textures) : -1;
            if (depthCount >= 0) lit.MeshDraw.Draw(gpu!, depth.Program, transform, MeshDraw.Albedo(dm), textures[..depthCount], material.TwoSided);
            else MeshDraw.DrawRaylib(native, dm, transform, material.TwoSided);
            return;
        }
        var program = lit.Resolve(material.Shader);
        program.SetSurface(material.Emissive, material.Unlit, receiveShadows, material.AlphaCutoff);
        var m = lit.Material(program, material.Albedo.ToRaylib(), texture);
        var bound = lit.ApplyUniforms(program, material.Uniforms, ref m);
        var count = lit.MeshDraw.Active && GpuInterop.TryGet(native.VaoId, out gpu) ? MeshDraw.MaterialBindings(m, MeshDraw.MaterialMaps, textures) : -1;
        if (count >= 0) lit.MeshDraw.Draw(gpu!, program.Program, transform, material.Albedo, textures[..count], material.TwoSided);
        else MeshDraw.DrawRaylib(native, m, transform, material.TwoSided);
        if (bound != 0) lit.ClearUniformTextures(bound);
    }

    /// <summary>
    /// Draws a mesh once per matrix in <paramref name="worlds"/> (System.Numerics order, scale included) with one
    /// material, in as few instanced draw calls as <see cref="Instancing.MaxInstancesPerDraw"/> allows: grass, debris,
    /// crowds of props. Lit (or depth only in the shadow pass) like <see cref="Mesh"/>.
    /// </summary>
    /// <param name="mesh">The mesh.</param>
    /// <param name="material">The material; its <see cref="Material.Albedo"/> multiplies every tint.</param>
    /// <param name="worlds">One model matrix per instance.</param>
    /// <param name="tints">Optional per-instance colors, by index (the last repeats if there are fewer); empty means white.</param>
    /// <param name="receiveShadows">Whether shadows darken the instances.</param>
    /// <param name="cull">
    /// Whether to skip instances whose bounding sphere is outside the camera's (or the shadow tile's) frustum. On by
    /// default; turn it off when the caller already culled.
    /// </param>
    /// <remarks>
    /// Instances are not sorted: with a transparent albedo they blend in the given order, so sort them back to front
    /// yourself (or draw them one by one with <see cref="Mesh"/>). A material shader whose <c>.vert</c> doesn't include
    /// <c>yeti_vertex.glsl</c> can't be instanced; its instances are drawn one by one. Allocates nothing once its scratch
    /// buffer has grown to the largest batch.
    /// </remarks>
    public void MeshInstanced(Mesh mesh, in Material material, ReadOnlySpan<Matrix4x4> worlds, ReadOnlySpan<Color> tints = default,
        bool receiveShadows = true, bool cull = true)
    {
        Check3D();
        if (worlds.IsEmpty || !_meshes.TryGet(mesh.Id, out var native, out var bounds)) return;
        var lit = _lit!;
        var max = lit.Instancing.MaxInstancesPerDraw;
        if (_instances.Length < Math.Min(worlds.Length, max)) _instances = new InstanceData[Math.Min(Math.Max(worlds.Length, _instances.Length * 2), max)];
        var albedo = _shadow ? Color.White : material.Albedo;

        RlMaterial m;
        GpuProgram gpu;
        bool canInstance;
        var bound = 0;
        var texture = material.Texture.IsValid ? _textures.Resolve(material.Texture.Id) : default;
        if (_shadow)
        {
            var depth = lit.Depth.Resolve(material.Shader);
            m = lit.Depth.Material(depth, material.Uniforms);
            if (material.AlphaCutoff > 0) m = lit.Depth.CutoutMaterial(ref depth, material.AlphaCutoff, texture, material.Albedo.A);
            gpu = depth.Program;
            canInstance = depth.CanInstance;
        }
        else
        {
            var program = lit.Resolve(material.Shader);
            program.SetSurface(material.Emissive, material.Unlit, receiveShadows, material.AlphaCutoff);
            m = lit.Material(program, Raylib_cs.Color.White, texture);
            bound = lit.ApplyUniforms(program, material.Uniforms, ref m);
            gpu = program.Program;
            canInstance = program.CanInstance;
        }

        // M19 S7a: lit instances go through the device, in one transient slice drawn with firstInstance per chunk (and
        // S7b: shadow casters, in the atlas pass).
        Span<TextureBinding> textures = stackalloc TextureBinding[MeshDraw.MaterialMaps];
        MeshGpu? meshGpu = null;
        var count = lit.MeshDraw.Active && GpuInterop.TryGet(native.VaoId, out meshGpu)
            ? MeshDraw.MaterialBindings(m, canInstance ? MeshDraw.InstancedMaps : MeshDraw.MaterialMaps, textures) : -1;
        if (count >= 0)
        {
            DrawInstancedOnDevice(lit, meshGpu!, m, gpu, canInstance, textures[..count], material.TwoSided, worlds, tints, albedo, bounds, cull, max);
            if (bound != 0) lit.ClearUniformTextures(bound);
            return;
        }

        MeshDraw.ToRaylib();
        if (material.TwoSided) Renderer3D.SetTwoSided(true);
        for (var start = 0; start < worlds.Length; start += max)
        {
            var slice = worlds.Slice(start, Math.Min(max, worlds.Length - start));
            var sliceTints = tints.IsEmpty ? tints : tints[Math.Min(start, tints.Length - 1)..];
            var n = InstanceMath.Cull(slice, sliceTints, albedo, bounds.Center, bounds.Radius, _frustum, cull, _instances);
            if (n == 0) continue;
            if (canInstance)
            {
                lit.Instancer.Draw(native, m, gpu, _instances.AsSpan(0, n));
                lit.Stats.InstancedDraws++;
                lit.Stats.Instances += n;
                continue;
            }
            for (var i = 0; i < n; i++) // the shader can't instance: one draw each, the tint as the material color
            {
                var c = _instances[i].Color;
                m.Maps[0].Color = new Raylib_cs.Color((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));
                MeshDraw.DrawRaylib(native, m, Matrix4x4.Transpose(_instances[i].World));
            }
            m.Maps[0].Color = Raylib_cs.Color.White;
            lit.Stats.MeshDraws += n;
        }
        if (material.TwoSided) Renderer3D.SetTwoSided(false);
        if (bound != 0) lit.ClearUniformTextures(bound);
    }

    /// <summary>
    /// <see cref="MeshInstanced"/> on the device: every chunk of <paramref name="max"/> matrices is culled into one
    /// array, then drawn from one transient slice (<see cref="MeshDraw.DrawInstanced"/>), or one draw per instance when
    /// the shader can't instance.
    /// </summary>
    private void DrawInstancedOnDevice(LitShader lit, MeshGpu mesh, in RlMaterial m, GpuProgram program, bool canInstance,
        ReadOnlySpan<TextureBinding> textures, bool twoSided, ReadOnlySpan<Matrix4x4> worlds, ReadOnlySpan<Color> tints, Color albedo,
        BoundingSphere bounds, bool cull, int max)
    {
        if (_instances.Length < worlds.Length) _instances = new InstanceData[Math.Max(worlds.Length, _instances.Length * 2)];
        var n = 0;
        for (var start = 0; start < worlds.Length; start += max)
        {
            var slice = worlds.Slice(start, Math.Min(max, worlds.Length - start));
            var sliceTints = tints.IsEmpty ? tints : tints[Math.Min(start, tints.Length - 1)..];
            n += InstanceMath.Cull(slice, sliceTints, albedo, bounds.Center, bounds.Radius, _frustum, cull, _instances.AsSpan(n));
        }
        if (n == 0) return;
        var draws = lit.MeshDraw;
        if (canInstance)
        {
            var color = m.Maps[0].Color;
            lit.Stats.InstancedDraws += draws.DrawInstanced(mesh, program, new Color(color.R, color.G, color.B, color.A), textures, twoSided,
                _instances.AsSpan(0, n), max);
            lit.Stats.Instances += n;
            return;
        }
        for (var i = 0; i < n; i++) // the shader can't instance: one draw each, the tint as the material color
        {
            var c = _instances[i].Color;
            draws.Draw(mesh, program, Matrix4x4.Transpose(_instances[i].World), new Color((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24)),
                textures, twoSided);
        }
        lit.Stats.MeshDraws += n;
    }

    /// <summary>Draws a model at <paramref name="world"/>, tinted, as a <see cref="ModelRenderer"/> would (depth only in the shadow pass).</summary>
    public void Model(Model model, in Matrix4x4 world, Color tint)
    {
        Check3D();
        if (!_models.TryGet(model.Id, out var asset)) return;
        var transform = Matrix4x4.Transpose(asset.Transform * world);
        var native = asset.Native;
        if (_shadow)
        {
            ModelRendererKind.DrawModelDepth(_lit!, native, native.Meshes, transform, default, default);
            return;
        }
        ModelRendererKind.DrawModel(_lit!, native, native.Meshes, transform, tint, true, default, default);
    }

    /// <summary>Draws a 3D line segment (not lit; skipped in the shadow pass).</summary>
    public void Line3D(Vector3 from, Vector3 to, Color color)
    {
        Check3D();
        if (_shadow) return;
        MeshDraw.ToRaylib(); // raylib's batch (until Batch3D, S7d)
        Raylib.DrawLine3D(from, to, color.ToRaylib());
    }

    /// <summary>Flushes the batched 2D and line geometry now (before changing GL state yourself).</summary>
    public void Flush()
    {
        Check();
        _batch?.Flush();
        MeshDraw.ToRaylib();
        Rlgl.DrawRenderBatchActive(); // raylib's own batch: 3D lines, until S7d
    }

    private void Check3D()
    {
        Check();
        if (!Is3D || IsScreenSpace || _lit == null)
            throw new InvalidOperationException("3D draws need a 3D camera in a world-space stage (a Renderable3D, BeforeScene or AfterScene).");
    }
}

/// <summary>
/// A game-defined kind of 2D drawable, drawn by every 2D camera in the same sorted order as sprites, shapes and text:
/// gather your items once per frame with world bounds and a <see cref="DrawOrder"/>, then draw runs of them. Register it
/// with <see cref="RenderPipeline.Add(Renderable2D)"/>.
/// </summary>
/// <remarks>
/// Items are identified by an <c>int</c> of your choosing (usually an index into your own array, filled in
/// <see cref="Gather"/>). Kinds draw in registration order at equal layer and order, after the built-in ones.
/// </remarks>
public abstract class Renderable2D
{
    /// <summary>Called once at startup (the window exists), to create queries and find resources.</summary>
    protected internal virtual void Attach(App app) { }

    /// <summary>Called once per frame with any camera: add this frame's items (world space) to <paramref name="items"/>.</summary>
    protected internal abstract void Gather(RenderGather2D items);

    /// <summary>
    /// Draws a run of consecutive sorted items that passed the camera's layer mask and view culling, with the camera
    /// transform applied. Draw with <paramref name="pass"/>.
    /// </summary>
    protected internal abstract void Draw(ReadOnlySpan<int> items, RenderPass pass);
}

/// <summary>Collects a <see cref="Renderable2D"/>'s items for this frame. Only valid inside <see cref="Renderable2D.Gather"/>.</summary>
public readonly struct RenderGather2D
{
    private readonly RenderQueue _queue;
    private readonly int _kind;

    internal RenderGather2D(RenderQueue queue, int kind)
    {
        _queue = queue;
        _kind = kind;
    }

    /// <summary>
    /// Adds an item. <paramref name="bounds"/> is its world-space bounding box (for culling); <paramref name="order"/>
    /// its layer and order (layer 0, order 0 by default); <paramref name="batch"/> groups items that share GPU state
    /// (0..2^20-1), sorted together at equal order.
    /// </summary>
    public void Add(int item, Rect bounds, DrawOrder order = default, int batch = 0) =>
        _queue.Add(_kind, item, order, (uint)batch & 0xFFFFF, bounds.Position, bounds.Position + bounds.Size);
}

/// <summary>
/// A game-defined kind of 3D drawable, drawn by every 3D camera with frustum culling, opaque batching or back-to-front
/// transparency, and optionally the directional shadow map. Register it with <see cref="RenderPipeline.Add(Renderable3D)"/>.
/// </summary>
public abstract class Renderable3D
{
    /// <summary>Called once at startup (the window exists), to create queries and find resources.</summary>
    protected internal virtual void Attach(App app) { }

    /// <summary>Called once per frame with a 3D camera: add this frame's items to <paramref name="items"/>.</summary>
    protected internal abstract void Gather(RenderGather3D items);

    /// <summary>
    /// Draws a run of visible items in the camera's 3D view, depth-tested, with this camera's lights uploaded. Draw with
    /// <see cref="RenderPass.Mesh"/>, <see cref="RenderPass.Model"/> and <see cref="RenderPass.Line3D"/>.
    /// </summary>
    protected internal abstract void Draw(ReadOnlySpan<int> items, RenderPass pass);

    /// <summary>
    /// Draws a run of items added with <c>castShadows</c> into the shadow map: <see cref="RenderPass.Mesh"/> and
    /// <see cref="RenderPass.Model"/> write depth only here. The default draws nothing.
    /// </summary>
    protected internal virtual void DrawShadows(ReadOnlySpan<int> items, RenderPass pass) { }
}

/// <summary>Collects a <see cref="Renderable3D"/>'s items for this frame. Only valid inside <see cref="Renderable3D.Gather"/>.</summary>
public readonly struct RenderGather3D
{
    private readonly RenderQueue3D _queue;
    private readonly int _kind;

    internal RenderGather3D(RenderQueue3D queue, int kind)
    {
        _queue = queue;
        _kind = kind;
    }

    /// <summary>
    /// Adds an item with its world-space bounding sphere (for culling). <paramref name="layer"/> is tested against
    /// <see cref="Camera3D.LayerMask"/>. Transparent items draw after opaque ones, back to front; opaque items are
    /// sorted by <paramref name="batch"/>. <paramref name="castShadows"/> (opaque items only) puts it in the shadow pass.
    /// </summary>
    public void Add(int item, Vector3 center, float radius, int layer = 0, bool transparent = false, bool castShadows = false, long batch = 0) =>
        _queue.Add(_kind, item, layer, (ulong)batch, transparent, center, radius, castShadows);
}

/// <summary>Bridges a game's <see cref="Renderable2D"/> to the internal 2D pipeline.</summary>
internal sealed class CustomKind2D(Renderable2D renderable, RenderPass pass) : RenderableKind
{
    private int[] _items = new int[64];

    public Renderable2D Renderable => renderable;

    public override void Attach(App app) => renderable.Attach(app);

    public override void Gather(RenderQueue queue) => renderable.Gather(new RenderGather2D(queue, Id));

    public override void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context)
    {
        if (_items.Length < run.Length) _items = new int[Math.Max(run.Length, _items.Length * 2)];
        for (var i = 0; i < run.Length; i++) _items[i] = run[i].Payload;
        renderable.Draw(_items.AsSpan(0, run.Length), pass);
    }
}

/// <summary>Bridges a game's <see cref="Renderable3D"/> to the internal 3D pipeline.</summary>
internal sealed class CustomKind3D(Renderable3D renderable, RenderPass pass) : RenderableKind3D
{
    private int[] _items = new int[64];

    public override void Attach(App app, LitShader shader) => renderable.Attach(app);

    public override void Gather(RenderQueue3D queue) => renderable.Gather(new RenderGather3D(queue, Id));

    /// <inheritdoc />
    public override bool UsesDevice => true; // its RenderPass mesh draws go through MeshDraw (M19 S7a)

    public override void Draw(ReadOnlySpan<RenderItem3D> run) => renderable.Draw(Items(run), pass);

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth) => renderable.DrawShadows(Items(run), pass);

    private ReadOnlySpan<int> Items(ReadOnlySpan<RenderItem3D> run)
    {
        if (_items.Length < run.Length) _items = new int[Math.Max(run.Length, _items.Length * 2)];
        for (var i = 0; i < run.Length; i++) _items[i] = run[i].Payload;
        return _items.AsSpan(0, run.Length);
    }
}

/// <summary>
/// The game's hooks into rendering: custom drawable kinds (<see cref="Add(Renderable2D)"/>,
/// <see cref="Add(Renderable3D)"/>) and per-camera passes at each <see cref="RenderStage"/> (<see cref="AddPass"/>). A
/// resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// Add renderables and passes at any time from the main thread (usually while building the app); renderables added
/// after startup are attached before the next frame draws. Hooks run for every camera, in ascending order, then in the
/// order added; check <see cref="RenderPass.Camera"/> to target one camera.
/// </remarks>
public sealed class RenderPipeline
{
    private readonly List<CustomKind2D> _kinds2D = [];
    private readonly List<CustomKind3D> _kinds3D = [];
    private readonly List<CustomRenderable3D> _renderables3D = [];
    private readonly List<Hook> _hooks = [];
    private Hook[] _sorted = [];
    private int _count;

    private readonly record struct Hook(RenderStage Stage, int Order, int Sequence, Action<RenderPass> Draw);

    internal readonly record struct CustomRenderable3D(Renderable3D Renderable, CustomKind3D Kind);

    private readonly ILogger _log;
    private readonly Dictionary<int, int> _failures = new(); // hook sequence -> times it threw

    internal RenderPipeline(RenderPass pass, ILogger log)
    {
        Pass = pass;
        _log = log;
    }

    /// <summary>The pass object handed to every callback.</summary>
    internal RenderPass Pass { get; }

    /// <summary>Bumped when a renderable is added, so the pipelines pick it up.</summary>
    internal int Version { get; private set; }

    internal IReadOnlyList<CustomKind2D> Renderables2D => _kinds2D;

    internal IReadOnlyList<CustomRenderable3D> Renderables3D => _renderables3D;

    /// <summary>Registers a 2D drawable kind. Adding the same instance twice is ignored.</summary>
    public void Add(Renderable2D renderable)
    {
        ArgumentNullException.ThrowIfNull(renderable);
        foreach (var k in _kinds2D)
            if (k.Renderable == renderable) return;
        _kinds2D.Add(new CustomKind2D(renderable, Pass));
        Version++;
    }

    /// <summary>Registers a 3D drawable kind. Adding the same instance twice is ignored.</summary>
    public void Add(Renderable3D renderable)
    {
        ArgumentNullException.ThrowIfNull(renderable);
        foreach (var r in _renderables3D)
            if (r.Renderable == renderable) return;
        var kind = new CustomKind3D(renderable, Pass);
        _kinds3D.Add(kind);
        _renderables3D.Add(new CustomRenderable3D(renderable, kind));
        Version++;
    }

    /// <summary>
    /// Runs <paramref name="draw"/> for every camera at <paramref name="stage"/> of its frame. Lower
    /// <paramref name="order"/> runs first; equal orders run in the order added. An exception thrown by
    /// <paramref name="draw"/> is caught and logged (the first time, then every 600th), and the frame goes on.
    /// </summary>
    public void AddPass(RenderStage stage, Action<RenderPass> draw, int order = 0)
    {
        ArgumentNullException.ThrowIfNull(draw);
        _hooks.Add(new Hook(stage, order, _count++, draw));
        Resort();
    }

    /// <summary>Removes every hook registered with this <paramref name="draw"/> delegate. Returns whether any was removed.</summary>
    public bool RemovePass(Action<RenderPass> draw)
    {
        var removed = _hooks.RemoveAll(h => h.Draw == draw) > 0;
        if (removed) Resort();
        return removed;
    }

    /// <summary>Whether any hook is registered for <paramref name="stage"/>.</summary>
    internal bool HasPasses(RenderStage stage)
    {
        foreach (var h in _sorted)
            if (h.Stage == stage) return true;
        return false;
    }

    private void Resort()
    {
        var sorted = _hooks.ToArray();
        Array.Sort(sorted, static (a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Sequence.CompareTo(b.Sequence));
        _sorted = sorted;
    }

    /// <summary>Runs the hooks for <paramref name="stage"/> with <paramref name="pass"/> already set up for it.</summary>
    internal void RunPasses(RenderStage stage, RenderPass pass)
    {
        var hooks = _sorted; // a hook that adds or removes hooks affects the next frame
        pass.Stage = stage;
        foreach (var h in hooks)
        {
            if (h.Stage != stage) continue;
            try
            {
                h.Draw(pass);
            }
            catch (Exception e)
            {
                // A throwing hook mustn't take the frame down (or leave 3D mode or a pass open): log it and go on.
                ref var count = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_failures, h.Sequence, out _);
                count++;
                if (count == 1)
                    _log.LogError(e, "A render pass hook at {Stage} threw; it keeps running each frame, and further failures are counted", stage);
                else if (count % 600 == 0)
                    _log.LogError("A render pass hook at {Stage} has thrown {Count} times; last: {Reason}", stage, count, e.Message);
            }
            finally
            {
                pass.EndShader();
            }
        }
    }
}
