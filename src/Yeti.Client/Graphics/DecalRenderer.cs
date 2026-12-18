using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Transforms;
using RlMaterial = Raylib_cs.Material;
using RlMesh = Raylib_cs.Mesh;
using RlShader = Raylib_cs.Shader;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// Draws <see cref="Decals"/> (pooled) and <see cref="Decal"/> components for one camera, between the opaque geometry
/// that receives decals and the rest (<see cref="Renderer3D"/> splits its opaque pass around it): copies the depth of the
/// framebuffer being drawn into, then draws each visible decal's box with <c>decal.frag</c>.
/// </summary>
internal sealed unsafe class DecalRenderer(Decals decals, Lighting lighting, LitShader lit)
{
    private struct Visible
    {
        public Matrix4x4 World;
        public Texture Texture, NormalMap;
        public Color Tint;
        public Vector2 AngleFade;
    }

    private const uint ReadFramebuffer = 0x8CA8, DrawFramebuffer = 0x8CA9, Framebuffer = 0x8D40, DepthBufferBit = 0x100;

    private RlShader _shader;
    private bool _ok;
    private RlMesh _cube;
    private RlMaterial _material;
    private int _locInverse, _locX, _locY, _locFade, _locInvViewProj, _locViewport, _locHasNormal, _locTexel;
    private Query<RenderMatrix, Decal> _plain = null!;
    private Query<RenderMatrix, Decal, DrawOrder> _ordered = null!;
    private Visible[] _visible = new Visible[64];
    private int _count;
    private Textures _textures = null!;

    // The depth copy: a depth-only framebuffer the size of the surface being drawn into.
    private uint _copyFbo, _copyDepth, _copyColor;
    private int _copyWidth, _copyHeight;

    public bool Ready => _ok && decals.Enabled;

    public void Attach(App app, ILogger log)
    {
        _textures = app.Resources.Get<Textures>();
        _plain = app.World.Query<RenderMatrix, Decal>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, Decal, DrawOrder>();
        var defines = lighting.FreezeDefines();
        _shader = Raylib.LoadShaderFromMemory(LitShader.Preprocess(LitShader.ReadResource("decal.vert"), defines),
            LitShader.Preprocess(LitShader.ReadResource("decal.frag"), defines));
        _ok = _shader.Id != 0 && _shader.Id != Rlgl.GetShaderIdDefault();
        if (!_ok)
        {
            log.LogWarning("The built-in decal shader failed to compile; decals are ignored.");
            return;
        }
        _locInverse = Raylib.GetShaderLocation(_shader, "decalInverse");
        _locX = Raylib.GetShaderLocation(_shader, "decalX");
        _locY = Raylib.GetShaderLocation(_shader, "decalY");
        _locFade = Raylib.GetShaderLocation(_shader, "angleFade");
        _locInvViewProj = Raylib.GetShaderLocation(_shader, "invViewProj");
        _locViewport = Raylib.GetShaderLocation(_shader, "viewportPx");
        _locHasNormal = Raylib.GetShaderLocation(_shader, "hasNormalMap");
        _locTexel = Raylib.GetShaderLocation(_shader, "depthTexel");
        SetInt(Raylib.GetShaderLocation(_shader, "normalMap"), 1);
        SetInt(Raylib.GetShaderLocation(_shader, "depthCopy"), 2);
        _cube = Raylib.GenMeshCube(1f, 1f, 1f);
        _material = Raylib.LoadMaterialDefault();
        _material.Shader = _shader;
    }

    public void Unload()
    {
        FreeCopy();
        if (!_ok) return;
        Raylib.UnloadMesh(_cube);
        Raylib.MemFree(_material.Maps);
        Raylib.UnloadShader(_shader);
        _material = default;
        _ok = false;
    }

    private void SetInt(int location, int value)
    {
        if (location >= 0) Raylib.SetShaderValue(_shader, location, &value, ShaderUniformDataType.Int);
    }

    /// <summary>Whether any decal exists (pooled or component), so window cameras need a depth texture this frame.</summary>
    public bool HasAny => Ready && (decals.Count > 0 || _plain.Count > 0 || _ordered.Count > 0);

    /// <summary>Whether window cameras without post-processing should render through the post buffer this frame (<see cref="Decals.WindowCamerasUsePostBuffer"/>).</summary>
    public bool WantsWindowDepth => decals.WindowCamerasUsePostBuffer && HasAny;

    /// <summary>Gathers the decals <paramref name="view"/> sees; returns how many. Call before drawing the opaque pass.</summary>
    public int Prepare(in CameraView view, in Frustum frustum)
    {
        _count = 0;
        if (!Ready) return 0;
        foreach (ref readonly var e in decals.Entries)
        {
            if (!e.Alive || (e.LayerBit & view.LayerMask) == 0) continue;
            var opacity = Decals.CurrentOpacity(e);
            if (opacity <= 0f || !frustum.Intersects(e.World.Translation, DecalMath.Radius(e.World))) continue;
            Add(e.World, e.Texture, e.NormalMap, e.Tint.WithAlpha(e.Tint.A / 255f * opacity), e.AngleFade);
        }
        if ((view.LayerMask & 1u) != 0)
            foreach (var chunk in _plain.Chunks)
            {
                var ms = chunk.Span1; var ds = chunk.Span2;
                for (var i = 0; i < ms.Length; i++) AddComponent(ms[i].Value, ds[i], frustum);
            }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var ds = chunk.Span2; var os = chunk.Span3;
            for (var i = 0; i < ms.Length; i++)
                if (((1u << Math.Clamp(os[i].Layer, 0, 31)) & view.LayerMask) != 0) AddComponent(ms[i].Value, ds[i], frustum);
        }
        return _count;
    }

    private void AddComponent(in Matrix4x4 world, in Decal d, in Frustum frustum)
    {
        var opacity = Math.Clamp(d.Opacity, 0f, 1f);
        if (opacity <= 0f || !frustum.Intersects(world.Translation, DecalMath.Radius(world))) return;
        Add(world, d.Texture, d.NormalMap, d.Tint.WithAlpha(d.Tint.A / 255f * opacity), DecalMath.AngleFadeCosines(d.AngleFadeStart, d.AngleFadeEnd));
    }

    private void Add(in Matrix4x4 world, Texture texture, Texture normalMap, Color tint, Vector2 fade)
    {
        if (_count == _visible.Length) Array.Resize(ref _visible, _visible.Length * 2);
        _visible[_count++] = new Visible { World = world, Texture = texture, NormalMap = normalMap, Tint = tint, AngleFade = fade };
    }

    /// <summary>
    /// Draws the prepared decals into the bound framebuffer: copies its depth, then blends each decal over the
    /// receivers drawn so far. <paramref name="viewProjection"/> is the camera's view times its projection as drawn
    /// (Y flipped off-screen). Inside the camera's 3D mode, after <see cref="LitShader.BeginView"/>.
    /// </summary>
    public void Draw(in CameraView view, in RenderSurface surface, in Matrix4x4 viewProjection)
    {
        if (_count == 0 || !Ready) return;
        Rlgl.DrawRenderBatchActive();
        var active = (uint)Rlgl.GetActiveFramebuffer();
        if (active == 0) return; // the window's depth can't be sampled (RenderSystem renders through a buffer instead)
        if (!EnsureCopy(surface.PixelWidth, surface.PixelHeight))
        {
            Rlgl.BindFramebuffer(Framebuffer, active);
            return;
        }
        int w = surface.PixelWidth, h = surface.PixelHeight;
        Rlgl.BindFramebuffer(ReadFramebuffer, active);
        Rlgl.BindFramebuffer(DrawFramebuffer, _copyFbo);
        Rlgl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, (int)DepthBufferBit);
        Rlgl.BindFramebuffer(Framebuffer, active);

        var program = lit.Use(_shader); // the scene's lights, shadows and fog for this camera
        program.SetSurface(0f, false, true);
        Matrix4x4.Invert(viewProjection, out var inverse);
        Raylib.SetShaderValueMatrix(_shader, _locInvViewProj, Matrix4x4.Transpose(inverse));
        var viewport = surface.GlViewport(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight);
        if (_locViewport >= 0) Raylib.SetShaderValue(_shader, _locViewport, &viewport, ShaderUniformDataType.Vec4);
        var texel = new Vector2(1f / _copyWidth, 1f / _copyHeight); // the copy may be larger than this surface
        if (_locTexel >= 0) Raylib.SetShaderValue(_shader, _locTexel, &texel, ShaderUniformDataType.Vec2);

        Rlgl.DisableDepthTest();
        Rlgl.DisableDepthMask();
        Rlgl.EnableBackfaceCulling();
        Rlgl.SetCullFace(surface.Offscreen ? 1 : 0); // draw the box's inner faces: each pixel once, camera inside or not
        var white = new RlTexture { Id = Rlgl.GetTextureIdDefault(), Width = 1, Height = 1, Mipmaps = 1, Format = PixelFormat.UncompressedR8G8B8A8 };
        var depthTexture = new RlTexture { Id = _copyDepth, Width = _copyWidth, Height = _copyHeight, Mipmaps = 1, Format = (PixelFormat)19 };
        for (var i = 0; i < _count; i++)
        {
            ref readonly var d = ref _visible[i];
            Matrix4x4.Invert(d.World, out var local);
            Raylib.SetShaderValueMatrix(_shader, _locInverse, Matrix4x4.Transpose(local));
            var axisX = Normalized(new Vector3(d.World.M11, d.World.M12, d.World.M13));
            var axisY = Normalized(new Vector3(d.World.M21, d.World.M22, d.World.M23));
            var fade = d.AngleFade;
            if (_locX >= 0) Raylib.SetShaderValue(_shader, _locX, &axisX, ShaderUniformDataType.Vec3);
            if (_locY >= 0) Raylib.SetShaderValue(_shader, _locY, &axisY, ShaderUniformDataType.Vec3);
            if (_locFade >= 0) Raylib.SetShaderValue(_shader, _locFade, &fade, ShaderUniformDataType.Vec2);
            var albedo = _textures.Native(d.Texture.Id);
            var normal = d.NormalMap.IsValid ? _textures.Native(d.NormalMap.Id) : default;
            SetInt(_locHasNormal, normal.Id != 0 ? 1 : 0);
            _material.Maps[0].Texture = albedo.Id != 0 ? albedo : white;
            _material.Maps[0].Color = d.Tint.ToRaylib();
            _material.Maps[1].Texture = normal;
            _material.Maps[2].Texture = depthTexture;
            Raylib.DrawMesh(_cube, _material, Matrix4x4.Transpose(d.World));
            lit.Stats.MeshDraws++;
        }
        _material.Maps[0].Texture = default;
        _material.Maps[1].Texture = default;
        _material.Maps[2].Texture = default;
        Rlgl.SetCullFace(surface.Offscreen ? 0 : 1); // back to the camera's culling (see Renderer3D.DrawView)
        Rlgl.EnableDepthMask();
        Rlgl.EnableDepthTest();
    }

    private static Vector3 Normalized(Vector3 v) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.UnitY;

    /// <summary>
    /// Makes sure the depth-copy framebuffer is at least <paramref name="width"/> × <paramref name="height"/>: it only
    /// grows, so cameras of different sizes (the window, a minimap) share it without reallocating every frame. Growing
    /// rebinds the default framebuffer: rebind the target after.
    /// </summary>
    private bool EnsureCopy(int width, int height)
    {
        if (_copyFbo != 0 && _copyWidth >= width && _copyHeight >= height) return true;
        width = Math.Max(width, _copyWidth);
        height = Math.Max(height, _copyHeight);
        FreeCopy();
        if (width <= 0 || height <= 0) return false;
        _copyFbo = Rlgl.LoadFramebuffer();
        if (_copyFbo == 0) return false;
        const int colorChannel0 = 0, depthAttachment = 100, texture2D = 100;
        _copyDepth = Rlgl.LoadTextureDepth(width, height, false);
        Rlgl.FramebufferAttach(_copyFbo, _copyDepth, depthAttachment, texture2D, 0);
        if (!Rlgl.FramebufferComplete(_copyFbo))
        {
            _copyColor = Rlgl.LoadTexture(null, width, height, PixelFormat.UncompressedR8G8B8A8, 1);
            Rlgl.FramebufferAttach(_copyFbo, _copyColor, colorChannel0, texture2D, 0);
        }
        (_copyWidth, _copyHeight) = (width, height);
        if (_copyDepth != 0 && Rlgl.FramebufferComplete(_copyFbo)) return true;
        FreeCopy();
        return false;
    }

    private void FreeCopy()
    {
        if (_copyFbo == 0) return;
        if (_copyColor != 0) Rlgl.UnloadTexture(_copyColor);
        Rlgl.UnloadFramebuffer(_copyFbo); // also deletes the attached depth texture
        _copyFbo = _copyDepth = _copyColor = 0;
        _copyWidth = _copyHeight = 0;
    }
}

/// <summary>Ages the pooled decals in <see cref="Phase.Update"/> (scaled time, so they pause with the game).</summary>
internal sealed class DecalAgingSystem(Decals decals) : GameSystem
{
    protected override void OnUpdate() => decals.Update(Delta);
}
