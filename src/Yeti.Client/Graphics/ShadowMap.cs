using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using RlMaterial = Raylib_cs.Material;
using RlRenderTexture = Raylib_cs.RenderTexture2D;
using RlShader = Raylib_cs.Shader;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// The directional shadow map: a depth-only framebuffer, the depth shader and material, and the light camera fitted
/// to one view (<see cref="Fit"/>). One map is shared and re-rendered for each 3D camera that draws shadows.
/// </summary>
internal sealed class ShadowMap
{
    private RlShader _shader;
    private RlMaterial _material;
    private bool _loaded;
    private bool _failed;

    /// <summary>The framebuffer; its depth texture is what the lit shader samples.</summary>
    public RlRenderTexture Target { get; private set; }

    public RlMaterial DepthMaterial => _material;

    /// <summary>Whether the map holds this view's shadows (set by the renderer after drawing it).</summary>
    public bool Active;

    /// <summary>Light view and orthographic projection, and their product, in System.Numerics row-vector order.</summary>
    public Matrix4x4 View, Projection, LightViewProjection;

    public int Resolution;

    /// <summary>Shader parameters: depth bias in light depth units, normal bias in meters.</summary>
    public float DepthBias, NormalBias, Strength, Distance;

    public int Kernel;

    public void Load(ILogger log)
    {
        _shader = Raylib.LoadShaderFromMemory(LitShader.ReadResource("shadow.vert"), LitShader.ReadResource("shadow.frag"));
        if (_shader.Id == 0 || _shader.Id == Rlgl.GetShaderIdDefault())
        {
            log.LogWarning("The built-in shadow depth shader failed to compile; shadows are off.");
            _failed = true;
        }
        _material = Raylib.LoadMaterialDefault();
        _material.Shader = _shader;
        _loaded = true;
    }

    public unsafe void Unload()
    {
        FreeTarget();
        if (!_loaded) return;
        Raylib.MemFree(_material.Maps);
        _material = default;
        if (_shader.Id != 0 && _shader.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(_shader);
        _shader = default;
        _loaded = false;
    }

    /// <summary>
    /// Fits the light camera around <paramref name="view"/>'s frustum up to the shadow distance, extended towards the
    /// light to include casters outside it, and makes sure the map exists at the configured resolution. False when
    /// shadows can't be drawn (no map, degenerate view).
    /// </summary>
    public bool Fit(in CameraView view, Vector3 lightDirection, in ShadowSettings settings, ReadOnlySpan<RenderItem3D> items)
    {
        if (_failed || !_loaded) return false;
        var resolution = Math.Clamp(settings.Resolution > 0 ? settings.Resolution : 2048, 256, 8192);
        if (!Ensure(resolution)) return false;

        if (!TryFit(view, lightDirection, settings, resolution, items, out var fit)) return false;
        View = fit.View;
        Projection = fit.Projection;
        LightViewProjection = fit.LightViewProjection;
        DepthBias = fit.DepthBias;
        NormalBias = fit.NormalBias;
        Strength = fit.Strength;
        Distance = fit.Distance;
        Kernel = fit.Kernel;
        return true;
    }

    /// <summary>
    /// The light camera fitted to <paramref name="view"/> for a <paramref name="resolution"/>-texel map: the GL-free part
    /// of <see cref="Fit"/>, split out so it can be tested headless. False for a degenerate view.
    /// </summary>
    internal static bool TryFit(in CameraView view, Vector3 lightDirection, in ShadowSettings settings, int resolution,
        ReadOnlySpan<RenderItem3D> items, out ShadowFit fit)
    {
        fit = default;
        // The slice of the view frustum that receives shadows, as a bounding sphere: its size doesn't change as the
        // camera turns, so the shadows don't swim.
        var distance = settings.Distance > 0 && float.IsFinite(settings.Distance) ? MathF.Min(settings.Distance, view.Far) : view.Far;
        if (!Matrix4x4.Invert(view.ViewProjection, out var inverse)) return false;
        Span<Vector3> corners = stackalloc Vector3[8];
        var center = Vector3.Zero;
        var k = 0;
        for (var y = -1; y <= 1; y += 2)
            for (var x = -1; x <= 1; x += 2)
            {
                var near = Unproject(inverse, x, y, -1f);
                var far = Unproject(inverse, x, y, 1f);
                var dn = Vector3.Dot(near - view.Position, view.Forward);
                var df = Vector3.Dot(far - view.Position, view.Forward);
                var t = df - dn > 1e-6f ? Math.Clamp((distance - dn) / (df - dn), 0f, 1f) : 1f;
                corners[k++] = near;
                corners[k++] = near + (far - near) * t;
            }
        foreach (var c in corners) center += c;
        center /= 8f;
        var radius = 0f;
        foreach (var c in corners) radius = MathF.Max(radius, Vector3.Distance(c, center));
        radius = MathF.Ceiling(radius * 16f) / 16f;
        if (!(radius > 0) || !float.IsFinite(radius)) return false;

        var up = MathF.Abs(lightDirection.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        // Snap the center to whole texels in light space, so moving the camera doesn't make shadow edges crawl.
        var texel = 2f * radius / resolution;
        var rotation = Matrix4x4.CreateLookAt(Vector3.Zero, lightDirection, up);
        Matrix4x4.Invert(rotation, out var unrotate);
        var local = Vector3.Transform(center, rotation);
        local.X = MathF.Floor(local.X / texel) * texel;
        local.Y = MathF.Floor(local.Y / texel) * texel;
        center = Vector3.Transform(local, unrotate);

        // Pull the light back far enough to include casters between it and the sphere. Only casters whose light-space
        // footprint overlaps the shadow map's square count: anything off to the side can't shadow it.
        var back = radius;
        foreach (ref readonly var item in items)
        {
            if (!item.CastShadows) continue;
            var offset = Vector3.TransformNormal(item.Center - center, rotation);
            var reach = radius + item.Radius;
            if (MathF.Abs(offset.X) > reach || MathF.Abs(offset.Y) > reach) continue;
            var along = Vector3.Dot(item.Center - center, lightDirection) - item.Radius;
            if (-along > back) back = -along;
        }
        back = MathF.Min(back, radius + 1000f);
        var depthRange = back + radius;

        fit.Center = center;
        fit.Radius = radius;
        fit.Texel = texel;
        fit.View = Matrix4x4.CreateLookAt(center - lightDirection * back, center, up);
        fit.Projection = CameraView.GlOrthographic(radius, radius, 0f, depthRange);
        fit.LightViewProjection = fit.View * fit.Projection;
        fit.DepthBias = MathF.Max(0f, settings.DepthBias) * texel / depthRange; // 0..1 depth units: the ortho depth spans depthRange
        fit.NormalBias = MathF.Max(0f, settings.NormalBias) * texel;
        fit.Strength = Math.Clamp(settings.Strength, 0f, 1f);
        fit.Distance = distance;
        fit.Kernel = Math.Clamp(settings.Softness, 0, 2);
        return true;
    }

    private static Vector3 Unproject(in Matrix4x4 inverse, float x, float y, float z)
    {
        var v = Vector4.Transform(new Vector4(x, y, z, 1f), inverse);
        return new Vector3(v.X, v.Y, v.Z) / v.W;
    }

    /// <summary>Creates (or recreates at a new size) the depth framebuffer.</summary>
    private bool Ensure(int resolution)
    {
        if (Target.Id != 0 && Resolution == resolution) return true;
        FreeTarget();
        var fbo = Rlgl.LoadFramebuffer();
        if (fbo == 0)
        {
            _failed = true;
            return false;
        }
        const int colorChannel0 = 0, depthAttachment = 100, texture2D = 100;
        var depth = Rlgl.LoadTextureDepth(resolution, resolution, false);
        Rlgl.FramebufferAttach(fbo, depth, depthAttachment, texture2D, 0);
        uint color = 0;
        if (!Rlgl.FramebufferComplete(fbo))
        {
            // Some drivers want a color attachment even when only depth is written.
            unsafe { color = Rlgl.LoadTexture(null, resolution, resolution, PixelFormat.UncompressedR8G8B8A8, 1); }
            Rlgl.FramebufferAttach(fbo, color, colorChannel0, texture2D, 0);
        }
        Target = new RlRenderTexture
        {
            Id = fbo,
            // BeginTextureMode takes the viewport from the color texture's size, so it carries the size even without one.
            Texture = new RlTexture { Id = color, Width = resolution, Height = resolution, Mipmaps = 1, Format = PixelFormat.UncompressedR8G8B8A8 },
            Depth = new RlTexture { Id = depth, Width = resolution, Height = resolution, Mipmaps = 1, Format = (PixelFormat)19 },
        };
        Resolution = resolution;
        if (depth == 0 || !Rlgl.FramebufferComplete(fbo))
        {
            FreeTarget();
            _failed = true;
            return false;
        }
        return true;
    }

    private void FreeTarget()
    {
        if (Target.Id == 0) return;
        if (Target.Texture.Id != 0) Rlgl.UnloadTexture(Target.Texture.Id);
        Rlgl.UnloadFramebuffer(Target.Id); // also deletes the attached depth texture
        Target = default;
    }
}

/// <summary>The result of <see cref="ShadowMap.TryFit"/>: the light camera and the shader parameters for one view.</summary>
internal struct ShadowFit
{
    /// <summary>Light view and orthographic projection, and their product, in System.Numerics row-vector order.</summary>
    public Matrix4x4 View, Projection, LightViewProjection;

    /// <summary>The texel-snapped center and the radius (m) of the bounding sphere the map covers, and one texel's size (m).</summary>
    public Vector3 Center;
    public float Radius, Texel;

    /// <summary>Shader parameters: depth bias in light depth units, normal bias in meters.</summary>
    public float DepthBias, NormalBias, Strength, Distance;

    public int Kernel;
}
