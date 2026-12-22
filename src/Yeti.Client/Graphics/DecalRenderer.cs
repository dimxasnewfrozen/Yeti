using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Draws <see cref="Decals"/> (pooled) and <see cref="Decal"/> components for one camera, between the opaque geometry
/// that receives decals and the rest (<see cref="Renderer3D"/> splits its opaque pass around it): copies the depth of the
/// framebuffer being drawn into, then draws each visible decal's box with <c>decal.frag</c>.
/// </summary>
internal sealed class DecalRenderer(Decals decals, Lighting lighting, LitShader lit)
{
    private struct Visible
    {
        public Matrix4x4 World;
        public Texture Texture, NormalMap;
        public Color Tint;
        public Vector2 AngleFade;
    }

    private GpuProgram _shader = null!;
    private bool _ok;
    private MeshData? _cube;
    private int _locInverse, _locX, _locY, _locFade, _locInvViewProj, _locViewport, _locHasNormal, _locTexel;
    private Query<RenderMatrix, Decal> _plain = null!;
    private Query<RenderMatrix, Decal, DrawOrder> _ordered = null!;
    private Visible[] _visible = new Visible[64];
    private int _count;
    private Textures _textures = null!;

    // The depth copy: a depth-only target on the device, at least the size of the surface being drawn into.
    private DeviceTarget _copy;
    private int _copyWidth, _copyHeight;

    public bool Ready => _ok && decals.Enabled;

    public void Attach(App app, ILogger log)
    {
        _textures = app.Resources.Get<Textures>();
        _plain = app.World.Query<RenderMatrix, Decal>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, Decal, DrawOrder>();
        var defines = lighting.FreezeDefines();
        var shader = GpuProgram.Compile(LitShader.ReadResource("decal.vert"), LitShader.ReadResource("decal.frag"), defines, "decal", out var glsl);
        _ok = shader != null;
        if (shader == null)
        {
            log.LogWarning("The built-in decal shader failed to compile; decals are ignored. {Log}", glsl);
            return;
        }
        _shader = shader;
        _locInverse = shader.Find("decalInverse");
        _locX = shader.Find("decalX");
        _locY = shader.Find("decalY");
        _locFade = shader.Find("angleFade");
        _locInvViewProj = shader.Find("invViewProj");
        _locViewport = shader.Find("viewportPx");
        _locHasNormal = shader.Find("hasNormalMap");
        _locTexel = shader.Find("depthTexel");
        // normalMap and depthCopy read units 1 and 2 from the device's table (TextureUnits): raylib's maps 1 and 2.
        _cube = Meshes.Generated(GpuInterop.Importers.GenerateMesh(MeshPrimitive.Cube, 1f, 1f, 1f, 0, 0));
        // M23b B5b: on the native device's full tier the decals draw through their v2 twin (LitInterface2.Decal: the mesh
        // record plus the box). It has no ray-traced variant: decals keep the shadow maps and image-based ambient, as on v1.
        if (LitInterface2.AttachTwin(shader, V2ProgramKind.Lit, false, "decal.vert", "decal.frag", defines, "decal (v2)", log, LitInterface2.Decal,
                offVariable: NoV2Variable))
            shader.V2!.Source = null;
    }

    /// <summary><c>YETI_DEBUG_NO_V2_DECALS=1</c> keeps the decals on the v1 path on the native device (M23b B5b, A/B runs).</summary>
    public const string NoV2Variable = "YETI_DEBUG_NO_V2_DECALS";

    public void Unload()
    {
        FreeCopy();
        if (!_ok) return;
        if (_cube != null) GpuInterop.Destroy(_cube);
        _cube = null;
        _shader.Release();
        _ok = false;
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
        if (_count == 0 || !Ready || !lit.MeshDraw.InCamera) return;
        DrawOnDevice(view, surface, viewProjection);
    }

    /// <summary>
    /// The decals on the device (M19 S7d), in the camera's pass: the open section ends, the target's depth is copied
    /// between sections (<see cref="ICommandList.CopyTexture"/>, an upload: never inside a pass), and each decal's box then
    /// draws in a new section with no depth test or write and its inner faces (front faces culled on the window, back
    /// faces off-screen, where the image is flipped), sampling the copy on unit 2.
    /// </summary>
    private void DrawOnDevice(in CameraView view, in RenderSurface surface, in Matrix4x4 viewProjection)
    {
        var meshes = lit.MeshDraw;
        if (!HasSceneDepth(meshes)) return; // the window's depth can't be sampled (RenderSystem renders through a buffer instead)
        if (!EnsureCopy(surface.PixelWidth, surface.PixelHeight) || _cube?.Gpu is not { } cube) return;
        var copy = _copy.Depth;
        var device = GpuInterop.Device;
        if (!CopyDepth(device, meshes, copy, surface.PixelWidth, surface.PixelHeight)) return;

        var program = lit.Use(_shader); // the scene's lights, shadows and fog for this camera
        program.SetSurface(0f, false, true);
        // M23b B5b: the v2 twin copies the values from the block into each draw's record (nothing is pushed), and reads the
        // copy through the heap: declared, so the graph orders the decals after the copy.
        var v2 = _shader.V2 != null && meshes.DrawsV2;
        if (v2) meshes.UseHeapV2([HeapUse.Sampled(copy)]);
        Matrix4x4.Invert(viewProjection, out var inverse);
        var perView = _shader.Begin();
        perView.Set(_locInvViewProj, Matrix4x4.Transpose(inverse));
        perView.Set(_locViewport, surface.GlViewport(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight));
        perView.Set(_locTexel, new Vector2(1f / _copyWidth, 1f / _copyHeight)); // the copy may be larger than this surface
        Push(perView, v2);

        var cull = meshes.View.FlipY ? CullMode.Back : CullMode.Front; // the box's inner faces: each pixel once, camera inside or not
        Span<TextureBinding> bindings = stackalloc TextureBinding[3];
        for (var i = 0; i < _count; i++)
        {
            ref readonly var d = ref _visible[i];
            Matrix4x4.Invert(d.World, out var local);
            var albedo = _textures.Native(d.Texture.Id).Handle;
            var normal = d.NormalMap.IsValid ? _textures.Native(d.NormalMap.Id).Handle : default;
            var each = _shader.Begin();
            each.Set(_locInverse, Matrix4x4.Transpose(local));
            each.Set(_locX, Normalized(new Vector3(d.World.M11, d.World.M12, d.World.M13)));
            each.Set(_locY, Normalized(new Vector3(d.World.M21, d.World.M22, d.World.M23)));
            each.Set(_locFade, d.AngleFade);
            each.Set(_locHasNormal, !normal.IsNull ? 1 : 0);
            Push(each, v2);
            var n = 0;
            bindings[n++] = new TextureBinding(TextureUnits.Albedo, albedo.IsNull ? device.White : albedo);
            if (!normal.IsNull) bindings[n++] = new TextureBinding(1, normal);
            bindings[n++] = new TextureBinding(2, copy);
            meshes.DrawWithState(cube, _shader, Matrix4x4.Transpose(d.World), d.Tint, bindings[..n], DepthState.None, cull);
            lit.Stats.MeshDraws++;
        }
    }

    /// <summary>Pushes the decal program's values, or with <paramref name="v2"/> keeps them in its block for the twin's records.</summary>
    private void Push(scoped in UniformWriter writer, bool v2)
    {
        if (v2) _shader.Stage(writer);
        else _shader.Push(writer);
    }

    /// <summary>Whether the open camera draws into a depth texture decals can read (not the window's).</summary>
    internal static bool HasSceneDepth(MeshDraw camera) => camera.InCamera && !camera.Pass.IsSwapchain && !camera.Pass.Depth.Texture.IsNull;

    /// <summary>
    /// Copies the open camera's depth (<paramref name="width"/> × <paramref name="height"/> from the origin) into
    /// <paramref name="copy"/> between two of its sections: ends the open section, so the copy, an upload, is recorded
    /// outside any render pass; the camera's next draw opens a new section that loads the target. False (nothing
    /// recorded) without scene depth or a device frame.
    /// </summary>
    internal static bool CopyDepth(IGpuDevice device, MeshDraw camera, GpuTexture copy, int width, int height)
    {
        if (!HasSceneDepth(camera) || GpuInterop.Commands(device) is not { } cmd) return false;
        camera.EndSection();
        cmd.CopyTexture(new TextureCopy(camera.Pass.Depth.Texture, copy, new RectI(0, 0, width, height)));
        return true;
    }

    private static Vector3 Normalized(Vector3 v) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.UnitY;

    /// <summary>
    /// Makes sure the depth copy is at least <paramref name="width"/> × <paramref name="height"/>: it only grows, so
    /// cameras of different sizes (the window, a minimap) share it without reallocating every frame.
    /// </summary>
    private bool EnsureCopy(int width, int height)
    {
        if (_copy.IsValid && _copyWidth >= width && _copyHeight >= height) return true;
        width = Math.Max(width, _copyWidth);
        height = Math.Max(height, _copyHeight);
        FreeCopy();
        if (width <= 0 || height <= 0 || !GpuInterop.HasDevice) return false;
        // A depth-only target on the device (24-bit, the scene buffers' depth format, so the copy may take it).
        _copy = GpuInterop.CreateTarget(width, height, TextureFormat.None, TextureFormat.Depth24, default, name: "decal depth copy");
        if (!_copy.IsValid) return false;
        (_copyWidth, _copyHeight) = (width, height);
        return true;
    }

    private void FreeCopy()
    {
        if (!_copy.IsValid) return;
        GpuInterop.Destroy(_copy); // after the frame
        _copy = default;
        _copyWidth = _copyHeight = 0;
    }
}

/// <summary>Ages the pooled decals in <see cref="Phase.Update"/> (scaled time, so they pause with the game).</summary>
internal sealed class DecalAgingSystem(Decals decals) : GameSystem
{
    protected override void OnUpdate() => decals.Update(Delta);
}
