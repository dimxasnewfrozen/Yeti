using System.Numerics;
using System.Runtime.CompilerServices;
using Raylib_cs;
using Yeti.Backend;
using RlMaterial = Raylib_cs.Material;
using RlMesh = Raylib_cs.Mesh;

namespace Yeti.Graphics;

/// <summary>
/// raylib's matrix math (raymath's <c>MatrixMultiply</c>, <c>MatrixInvert</c>, <c>MatrixTranspose</c> and rlgl's
/// <c>rlMultMatrixf</c>), operation for operation, so a mesh drawn through <see cref="MeshDraw"/> gets bit-identical
/// matrices to raylib's <c>DrawMesh</c> (the goldens compare pixels exactly). Matrices are in raylib's order: the
/// <see cref="Matrix4x4"/> raylib-cs passes as a raylib <c>Matrix</c>, whose <c>M(r+1)(c+1)</c> is raylib's row
/// <c>r</c>, column <c>c</c> (column vectors; the transpose of System.Numerics' row-vector order). raylib's field
/// <c>m(i)</c> is row <c>i % 4</c>, column <c>i / 4</c>.
/// </summary>
/// <remarks>
/// raylib 6.0's raymath sums each product left to right (its optional SSE path, off by default, does too), and C# float
/// arithmetic doesn't contract into FMA, so these give the same bits. The device self-test checks them against the
/// uniforms raylib's own <c>DrawMesh</c> uploads.
/// </remarks>
internal static class RaylibMath
{
    /// <summary>raymath's <c>MatrixMultiply(left, right)</c>: <paramref name="left"/> applied first, then <paramref name="right"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Matrix4x4 Multiply(in Matrix4x4 left, in Matrix4x4 right)
    {
        // l(i) / r(i) are raylib's m(i): m(4a+k) is row k, column a, i.e. Matrix4x4 field M(k+1)(a+1).
        float l0 = left.M11, l1 = left.M21, l2 = left.M31, l3 = left.M41;
        float l4 = left.M12, l5 = left.M22, l6 = left.M32, l7 = left.M42;
        float l8 = left.M13, l9 = left.M23, l10 = left.M33, l11 = left.M43;
        float l12 = left.M14, l13 = left.M24, l14 = left.M34, l15 = left.M44;
        float r0 = right.M11, r1 = right.M21, r2 = right.M31, r3 = right.M41;
        float r4 = right.M12, r5 = right.M22, r6 = right.M32, r7 = right.M42;
        float r8 = right.M13, r9 = right.M23, r10 = right.M33, r11 = right.M43;
        float r12 = right.M14, r13 = right.M24, r14 = right.M34, r15 = right.M44;
        Matrix4x4 result = default;
        result.M11 = l0 * r0 + l1 * r4 + l2 * r8 + l3 * r12;
        result.M21 = l0 * r1 + l1 * r5 + l2 * r9 + l3 * r13;
        result.M31 = l0 * r2 + l1 * r6 + l2 * r10 + l3 * r14;
        result.M41 = l0 * r3 + l1 * r7 + l2 * r11 + l3 * r15;
        result.M12 = l4 * r0 + l5 * r4 + l6 * r8 + l7 * r12;
        result.M22 = l4 * r1 + l5 * r5 + l6 * r9 + l7 * r13;
        result.M32 = l4 * r2 + l5 * r6 + l6 * r10 + l7 * r14;
        result.M42 = l4 * r3 + l5 * r7 + l6 * r11 + l7 * r15;
        result.M13 = l8 * r0 + l9 * r4 + l10 * r8 + l11 * r12;
        result.M23 = l8 * r1 + l9 * r5 + l10 * r9 + l11 * r13;
        result.M33 = l8 * r2 + l9 * r6 + l10 * r10 + l11 * r14;
        result.M43 = l8 * r3 + l9 * r7 + l10 * r11 + l11 * r15;
        result.M14 = l12 * r0 + l13 * r4 + l14 * r8 + l15 * r12;
        result.M24 = l12 * r1 + l13 * r5 + l14 * r9 + l15 * r13;
        result.M34 = l12 * r2 + l13 * r6 + l14 * r10 + l15 * r14;
        result.M44 = l12 * r3 + l13 * r7 + l14 * r11 + l15 * r15;
        return result;
    }

    /// <summary>raymath's <c>MatrixInvert</c> (no singularity check: a singular matrix gives infinities, as in raylib).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Matrix4x4 Invert(in Matrix4x4 mat)
    {
        float a00 = mat.M11, a01 = mat.M21, a02 = mat.M31, a03 = mat.M41;
        float a10 = mat.M12, a11 = mat.M22, a12 = mat.M32, a13 = mat.M42;
        float a20 = mat.M13, a21 = mat.M23, a22 = mat.M33, a23 = mat.M43;
        float a30 = mat.M14, a31 = mat.M24, a32 = mat.M34, a33 = mat.M44;

        var b00 = a00 * a11 - a01 * a10;
        var b01 = a00 * a12 - a02 * a10;
        var b02 = a00 * a13 - a03 * a10;
        var b03 = a01 * a12 - a02 * a11;
        var b04 = a01 * a13 - a03 * a11;
        var b05 = a02 * a13 - a03 * a12;
        var b06 = a20 * a31 - a21 * a30;
        var b07 = a20 * a32 - a22 * a30;
        var b08 = a20 * a33 - a23 * a30;
        var b09 = a21 * a32 - a22 * a31;
        var b10 = a21 * a33 - a23 * a31;
        var b11 = a22 * a33 - a23 * a32;

        var invDet = 1.0f / (b00 * b11 - b01 * b10 + b02 * b09 + b03 * b08 - b04 * b07 + b05 * b06);

        Matrix4x4 result = default;
        result.M11 = (a11 * b11 - a12 * b10 + a13 * b09) * invDet;
        result.M21 = (-a01 * b11 + a02 * b10 - a03 * b09) * invDet;
        result.M31 = (a31 * b05 - a32 * b04 + a33 * b03) * invDet;
        result.M41 = (-a21 * b05 + a22 * b04 - a23 * b03) * invDet;
        result.M12 = (-a10 * b11 + a12 * b08 - a13 * b07) * invDet;
        result.M22 = (a00 * b11 - a02 * b08 + a03 * b07) * invDet;
        result.M32 = (-a30 * b05 + a32 * b02 - a33 * b01) * invDet;
        result.M42 = (a20 * b05 - a22 * b02 + a23 * b01) * invDet;
        result.M13 = (a10 * b10 - a11 * b08 + a13 * b06) * invDet;
        result.M23 = (-a00 * b10 + a01 * b08 - a03 * b06) * invDet;
        result.M33 = (a30 * b04 - a31 * b02 + a33 * b00) * invDet;
        result.M43 = (-a20 * b04 + a21 * b02 - a23 * b00) * invDet;
        result.M14 = (-a10 * b09 + a11 * b07 - a12 * b06) * invDet;
        result.M24 = (a00 * b09 - a01 * b07 + a02 * b06) * invDet;
        result.M34 = (-a30 * b03 + a31 * b01 - a32 * b00) * invDet;
        result.M44 = (a20 * b03 - a21 * b01 + a22 * b00) * invDet;
        return result;
    }

    /// <summary>
    /// What rlgl's matrix stack holds after <c>rlLoadIdentity(); rlMultMatrixf(&amp;m)</c> with a System.Numerics
    /// matrix: its transpose (raylib's order), multiplied by the identity as rlgl does (which can turn a -0 into +0).
    /// </summary>
    public static Matrix4x4 Load(in Matrix4x4 numerics) => Multiply(Matrix4x4.Transpose(numerics), Matrix4x4.Identity);

    /// <summary>
    /// The matrices raylib's <c>DrawMesh</c> uploads for a model <paramref name="transform"/> (raylib order) with the
    /// stack's <paramref name="view"/> and <paramref name="projection"/>: <c>matModel</c> (the transform times rlgl's
    /// identity transform), <c>mvp</c> and, when <paramref name="normal"/>, <c>matNormal</c> =
    /// transpose(inverse(matModel)).
    /// </summary>
    public static (Matrix4x4 Model, Matrix4x4 Mvp, Matrix4x4 Normal) MeshMatrices(in Matrix4x4 transform, in Matrix4x4 view, in Matrix4x4 projection, bool normal)
    {
        var model = Multiply(transform, Matrix4x4.Identity);
        var modelView = Multiply(model, view);
        var mvp = Multiply(modelView, projection);
        return (model, mvp, normal ? Matrix4x4.Transpose(Invert(model)) : default);
    }
}

/// <summary>
/// One camera's view for drawing (M19 S7a): replaces rlgl's matrix stack. The matrices are in raylib's order, as the
/// stack held them (<see cref="RaylibMath.Load"/>), and the projection is already flipped for an off-screen target on
/// a backend that flips (<see cref="GpuConventions.OffscreenFlipY"/>), which reverses the winding: 3D then culls front
/// faces (<see cref="Cull"/>).
/// </summary>
internal readonly struct ViewState
{
    /// <summary>The view matrix (raylib order): <c>matView</c>.</summary>
    public readonly Matrix4x4 View;

    /// <summary>The projection (raylib order, flipped off-screen where the backend flips): <c>matProjection</c>.</summary>
    public readonly Matrix4x4 Projection;

    /// <summary>Whether the target is off-screen (a render target or a post-processing buffer).</summary>
    public readonly bool Offscreen;

    /// <summary>Whether the projection is Y-flipped (off-screen on a backend that flips), so the winding is reversed.</summary>
    public readonly bool FlipY;

    /// <summary>The camera's viewport on its target (GL window coordinates, target pixels).</summary>
    public readonly RectI Viewport;

    /// <summary>The scissor (the viewport) for a camera that doesn't cover its whole target; null otherwise.</summary>
    public readonly RectI? Scissor;

    private ViewState(in Matrix4x4 view, in Matrix4x4 projection, bool offscreen, bool flipY, RectI viewport, RectI? scissor)
    {
        View = view;
        Projection = projection;
        Offscreen = offscreen;
        FlipY = flipY;
        Viewport = viewport;
        Scissor = scissor;
    }

    /// <summary>The faces 3D culls: back, or front when the image is flipped.</summary>
    public CullMode Cull => FlipY ? CullMode.Front : CullMode.Back;

    /// <summary>
    /// A camera's view from its System.Numerics <paramref name="view"/> and GL-clip-space <paramref name="projection"/>
    /// (<see cref="RenderPass.View"/>, <see cref="RenderPass.Projection"/>).
    /// </summary>
    public static ViewState Create(in Matrix4x4 view, in Matrix4x4 projection, bool offscreen, in GpuConventions conventions, RectI viewport, RectI? scissor)
    {
        var flip = offscreen && conventions.OffscreenFlipY;
        return new ViewState(RaylibMath.Load(view), RaylibMath.Load(flip ? Flipped(projection) : projection), offscreen, flip, viewport, scissor);
    }

    /// <summary>
    /// A shadow tile's view (M19 S7b): the light camera's System.Numerics <paramref name="view"/> and GL-clip-space
    /// <paramref name="projection"/> drawing into <paramref name="tile"/> of a shadow atlas. An atlas is never flipped on
    /// any backend: the lit shaders read it through <c>yetiNdcToUv</c>, which each backend defines for the images it
    /// renders. So it culls back faces, and the depth range (and with it the bias values) stays GL's.
    /// </summary>
    public static ViewState Shadow(in Matrix4x4 view, in Matrix4x4 projection, RectI tile) =>
        new(RaylibMath.Load(view), RaylibMath.Load(projection), offscreen: true, flipY: false, tile, null);

    /// <summary>A projection with Y flipped (row 0 at the top), as <see cref="RenderSurface.Projection"/> flips it.</summary>
    public static Matrix4x4 Flipped(in Matrix4x4 projection)
    {
        var p = projection;
        p.M12 = -p.M12;
        p.M22 = -p.M22;
        p.M32 = -p.M32;
        p.M42 = -p.M42;
        return p;
    }
}

/// <summary>
/// Mesh drawing on the GPU device (M19 S7a, D-073): replaces raylib's <c>DrawMesh</c> and the instanced draw. A 3D
/// camera draws into its target in render passes (<see cref="BeginCamera"/>: load, then a scissored <c>ClearRect</c>
/// of its viewport), and mesh draws inside them bind a pipeline keyed by shader, vertex layout and culling, the mesh's streams,
/// its 16- or 32-bit indices, the material's textures, and push the uniforms raylib's <c>DrawMesh</c> set through
/// <c>shader.locs</c> (<c>mvp</c>, <c>matModel</c>, <c>matView</c>, <c>matProjection</c>, <c>matNormal</c>,
/// <c>colDiffuse</c>), computed as raylib did (<see cref="RaylibMath"/>). Instances go in a per-instance stream from
/// the frame's transient ring; batches over the per-draw limit draw from one slice with <c>firstInstance</c>.
/// </summary>
/// <remarks>
/// <para><b>Sections.</b> A camera's device work is split into sections, each one render pass on the camera's target
/// that keeps its contents: the first opens with the camera's clear, later ones at the next device draw. 2D calls in
/// the camera's world-space stages draw inside the open section (<see cref="EnsureSection"/>, <see cref="Batch2D"/>
/// with an external pass). A section ends when raylib draws (<see cref="Yield"/>) or another pass needs the target
/// (<see cref="EndSection"/>). The view, culling and shadow maps stay for the whole camera.</para>
/// <para><b>Hand-offs.</b> Before each section the camera declares raylib's GL state to the GL device
/// (<see cref="Backend.Raylib.GlDevice.DeclaredRaylibState"/>), so taking and returning the context reads nothing back
/// from GL.</para>
/// <para><b>Shadow atlases (S7b).</b> <see cref="BeginDepthTarget"/> opens a depth-only "camera" on an atlas: its
/// first section clears the depth, and each tile is a viewport (<see cref="SetView"/>) in the same pass, with depth
/// pipelines (no colour, no blending). Every caster kind draws there since S7d (terrain, scatter, LOD, impostors, mesh
/// particles, skinned models); a raylib fallback ends the section like any other hand-off.</para>
/// <para><b>Transitional (S7a–S11).</b> Every renderer draws here or through <see cref="Batch3D"/> (billboards, trails,
/// the sky and 3D debug shapes, S7d); only fallbacks (a texture or mesh the device doesn't know, a camera that isn't on
/// the device) still draw through raylib. Such code runs with the device path off
/// (<see cref="Allow"/>), after <see cref="Yield"/> hands the GL context back; shared helpers (model drawing, the
/// instancer) check <see cref="Active"/> and take raylib's path for them. Porting one of them means drawing through
/// <see cref="Draw"/> / <see cref="DrawInstanced"/> and letting its kind run with the device on.</para>
/// <para>Main thread only; allocates nothing per draw.</para>
/// </remarks>
internal sealed unsafe class MeshDraw
{
    /// <summary>The stride of one instance in the per-instance stream (<see cref="InstanceData"/>).</summary>
    public static readonly int InstanceStride = sizeof(InstanceData);

    /// <summary>
    /// raylib's blending for everything it draws in 3D: <c>glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA)</c>, the
    /// same factors for colour and alpha (rlgl's default <c>BLEND_ALPHA</c>, which stays on during 3D mode).
    /// </summary>
    public static readonly BlendState RaylibAlpha = BlendState.Alpha;

    /// <summary>The material maps raylib's <c>DrawMesh</c> binds (<c>MAX_MATERIAL_MAPS</c>); maps 7..9 are cubemaps.</summary>
    public const int MaterialMaps = 12;

    /// <summary>The maps the instanced draw binds: the albedo (0) and the <see cref="MaterialUniforms"/> textures (1..4).</summary>
    public const int InstancedMaps = LitShader.LastUniformTextureMap + 1;

    private IGpuDevice? _device;
    private ICommandList? _cmd;
    private bool _inCamera, _inSection, _allowed = true, _depthOnly;
    private RenderPassDesc _pass;
    private ViewState _view;
    private TargetFormats _targets;
    private GpuTexture _shadowMap, _localShadowMap;
    private readonly TextureBinding[] _bindings = new TextureBinding[16];
    private readonly BufferSlice[] _slices = new BufferSlice[VertexLayout.MaxStreams];

    /// <summary>Whether mesh draws go through the device now: a camera is being drawn on it and the current kind allows it.</summary>
    public bool Active => _inCamera && _allowed;

    /// <summary>Whether a camera is being drawn on the device (between <see cref="BeginCamera"/> and <see cref="EndCamera"/>).</summary>
    public bool InCamera => _inCamera;

    /// <summary>Whether a section (a render pass of the camera) is open.</summary>
    public bool InSection => _inSection;

    /// <summary>The open camera's view.</summary>
    public ref readonly ViewState View => ref _view;

    /// <summary>Mesh draws and instanced draws made through the device (for tests and stats).</summary>
    public int DeviceDraws { get; private set; }

    /// <summary>
    /// Starts drawing a 3D camera on the device into <paramref name="color"/> + <paramref name="depth"/> (both default
    /// for the window): opens its first section, a render pass that keeps the target's contents, and clears the
    /// camera's part of it: all of <paramref name="target"/> (the target's pixels) when <paramref name="fullTarget"/>,
    /// else the viewport (a scissored <c>ClearRect</c>); colour too when <paramref name="clearColor"/> is given, else
    /// depth only. Each section sets the camera's viewport and scissor. False (nothing recorded) when the device has no
    /// open frame.
    /// </summary>
    public bool BeginCamera(IGpuDevice device, GpuTexture color, GpuTexture depth, RectI target, in ViewState view, bool fullTarget, Color? clearColor,
        Color? targetClear = null)
    {
        if (_inCamera) EndCamera(); // a camera that threw before it could end
        if (device.FrameCommands is not { } cmd) return false;
        _depthOnly = false;
        if (color.IsNull)
        {
            _pass = RenderPassDesc.Swapchain();
            _targets = new TargetFormats(device.SwapchainFormat, Depth: TextureFormat.Depth24);
        }
        else
        {
            _pass = new RenderPassDesc(1, new ColorAttachment(color), depth.IsNull ? default : new DepthAttachment(depth), Name: "camera");
            _targets = new TargetFormats(device.Describe(color).Format, Depth: depth.IsNull ? TextureFormat.None : device.Describe(depth).Format);
        }
        _device = device;
        _cmd = cmd;
        _view = view;
        _inCamera = true;
        if (targetClear is { } whole)
        {
            // The first drawing on the target (a post-processing scene buffer, a render target's first camera this
            // frame, M19 S8) clears all of it, colour and depth, as the first section's load operation.
            var load = _pass;
            _pass = load with
            {
                Color0 = load.Color0 with { Load = LoadOp.Clear, ClearColor = whole },
                Depth = load.Depth with { Load = LoadOp.Clear, ClearDepth = 1f },
            };
            OpenSection();
            _pass = load;
        }
        else OpenSection();
        // A full-window camera clears the whole target (raylib cleared without a scissor); otherwise just its viewport.
        cmd.ClearRect(fullTarget ? target : view.Viewport, clearColor, 1f);
        return true;
    }

    /// <summary>
    /// Starts drawing into the depth-only target <paramref name="depth"/> (a shadow atlas, M19 S7b) with
    /// <paramref name="view"/>: opens its first section, a render pass that clears the depth to 1 (later sections load
    /// it). Draws use depth pipelines (<see cref="Pipeline"/>) and bind no shadow maps. Change tiles with
    /// <see cref="SetView"/>; end with <see cref="EndCamera"/>. False (nothing recorded) when the device has no open frame.
    /// </summary>
    public bool BeginDepthTarget(IGpuDevice device, GpuTexture depth, in ViewState view)
    {
        if (_inCamera) EndCamera();
        if (device.FrameCommands is not { } cmd) return false;
        _pass = new RenderPassDesc(0, default, new DepthAttachment(depth), Name: "shadow atlas");
        _targets = new TargetFormats(TextureFormat.None, Depth: device.Describe(depth).Format);
        _depthOnly = true;
        _device = device;
        _cmd = cmd;
        _view = view;
        _inCamera = true;
        _shadowMap = _localShadowMap = default;
        var load = _pass;
        _pass = load with { Depth = load.Depth with { Load = LoadOp.Clear, ClearDepth = 1f } };
        OpenSection();
        _pass = load;
        return true;
    }

    /// <summary>
    /// Changes the open camera's view: the matrices for the draws that follow, and the viewport and scissor, set now if
    /// a section is open (else when the next one opens). For the tiles of a shadow atlas or an impostor bake (S7d), all in
    /// one pass.
    /// </summary>
    public void SetView(in ViewState view)
    {
        if (!_inCamera) throw new InvalidOperationException("No camera on the device.");
        _view = view;
        if (!_inSection) return;
        _cmd!.SetViewport(view.Viewport);
        _cmd.SetScissor(view.Scissor);
    }

    /// <summary>Whether the open camera draws depth only (a shadow atlas, <see cref="BeginDepthTarget"/>).</summary>
    public bool DepthOnly => _inCamera && _depthOnly;

    /// <summary>The render pass every section of the open camera begins.</summary>
    public RenderPassDesc Pass => _pass;

    /// <summary>
    /// Opens a section of the camera (a render pass that keeps the target's contents) if none is open: for other device
    /// drawing that joins the camera's pass (2D calls in its world-space stages, <see cref="Batch2D"/>). Needs
    /// <see cref="InCamera"/>.
    /// </summary>
    public void EnsureSection()
    {
        if (!_inCamera) throw new InvalidOperationException("No camera on the device.");
        OpenSection();
    }

    /// <summary>Opens a section of the camera (a render pass that keeps the target's contents) if none is open.</summary>
    private void OpenSection()
    {
        if (_inSection) return;
        var cmd = _cmd!;
        cmd.BeginRenderPass(_pass);
        cmd.SetViewport(_view.Viewport);
        cmd.SetScissor(_view.Scissor);
        _inSection = true;
    }

    /// <summary>
    /// Ends the open section, if any, without handing the context to raylib: for device passes that follow on the
    /// same target. The next device draw of the camera opens a new section.
    /// </summary>
    public void EndSection()
    {
        if (!_inSection) return;
        _cmd!.EndRenderPass();
        _inSection = false;
    }

    /// <summary>
    /// Ends the open section and gives the GL context back to raylib (transitional): before code that draws with raylib
    /// during the camera, or anything that isn't a <see cref="MeshDraw"/> draw.
    /// </summary>
    public void Yield()
    {
        EndSection();
        ToRaylib();
    }

    /// <summary>Ends the camera on the device and gives the context back to raylib.</summary>
    public void EndCamera()
    {
        if (!_inCamera) return;
        Yield();
        _inCamera = false;
        _depthOnly = false;
        _shadowMap = _localShadowMap = default;
    }

    /// <summary>Lets the device path run (true) or not (false) for the code that follows; returns the previous setting.</summary>
    public bool Allow(bool allowed)
    {
        var previous = _allowed;
        _allowed = allowed;
        return previous;
    }

    /// <summary>
    /// Transitional: hands the GL context back to raylib before raylib draws (no-op when it has it, or on another
    /// device), leaving the section open: for a single raylib draw in the middle of the device's (a fallback). Raylib
    /// draws into the section's target, and the device's next draw continues the section.
    /// </summary>
    public static void ToRaylib() => GpuInterop.EnterRaylib();

    /// <summary>The shadow atlases the lit shaders sample (units 14 and 15), or default for none.</summary>
    public void SetShadowMaps(GpuTexture directional, GpuTexture local)
    {
        _shadowMap = directional;
        _localShadowMap = local;
    }

    /// <summary>
    /// The pipeline for a lit mesh draw: raylib's 3D state (alpha blending, depth test and write with LessEqual,
    /// counter-clockwise front faces) with the view's culling, none for a two-sided surface. On a depth-only target
    /// (<see cref="BeginDepthTarget"/>), a depth pipeline: the same depth test and culling, no colour writes or blending.
    /// </summary>
    public PipelineDesc Pipeline(GpuShader shader, VertexLayout layout, bool twoSided) =>
        new(shader, layout, Primitive.Triangles, _depthOnly ? BlendState.None : RaylibAlpha, DepthState.Default,
            twoSided ? CullMode.None : _view.Cull, FrontCcw: true, _depthOnly ? ColorMask.None : ColorMask.All, _targets, 1);

    /// <summary>
    /// Fills <paramref name="bindings"/> with a raylib material's textures, map <c>i</c> on unit <c>i</c> as
    /// <c>DrawMesh</c> binds them (maps 0..<paramref name="maps"/>-1 with a texture), and returns how many; -1 when one
    /// isn't a device texture or is a cubemap map (raylib's path then draws it).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public static int MaterialBindings(in RlMaterial material, int maps, Span<TextureBinding> bindings)
    {
        var n = 0;
        for (var i = 0; i < maps; i++)
        {
            var id = material.Maps[i].Texture.Id;
            if (id == 0) continue;
            if (i is (int)MaterialMapIndex.Irradiance or (int)MaterialMapIndex.Prefilter or (int)MaterialMapIndex.Cubemap) return -1;
            var texture = GpuInterop.DeviceTexture(id);
            if (texture.IsNull) return -1;
            bindings[n++] = new TextureBinding(i, texture);
        }
        return n;
    }

    /// <summary>A raylib material's albedo colour (map 0): the <c>colDiffuse</c> its <c>DrawMesh</c> set.</summary>
    public static unsafe Color Albedo(in RlMaterial material)
    {
        var c = material.Maps[0].Color;
        return new Color(c.R, c.G, c.B, c.A);
    }

    /// <summary>
    /// Draws <paramref name="mesh"/> once with <paramref name="program"/> at <paramref name="transform"/> (raylib
    /// order), tinted <paramref name="albedo"/> (<c>colDiffuse</c>), with <paramref name="textures"/> bound. With
    /// <paramref name="skinned"/> the mesh's bone stream (<see cref="MeshGpu.Bones"/>) is bound too, for a skinned
    /// program (S7c; the caller binds the bone texture and sets its offset). Needs <see cref="Active"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void Draw(MeshGpu mesh, GpuProgram program, in Matrix4x4 transform, Color albedo, ReadOnlySpan<TextureBinding> textures, bool twoSided,
        bool skinned = false) =>
        DrawWith(mesh, program, transform, albedo, textures, Pipeline(program.Handle, mesh.LayoutFor(false, skinned), twoSided), skinned);

    /// <summary>
    /// <see cref="Draw"/> with the depth state and culling given (M19 S7d, decals: no depth test, inner faces).
    /// </summary>
    public void DrawWithState(MeshGpu mesh, GpuProgram program, in Matrix4x4 transform, Color albedo, ReadOnlySpan<TextureBinding> textures, DepthState depth,
        CullMode cull) =>
        DrawWith(mesh, program, transform, albedo, textures, Pipeline(program.Handle, mesh.LayoutFor(false, false), false) with { Depth = depth, Cull = cull }, false);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void DrawWith(MeshGpu mesh, GpuProgram program, in Matrix4x4 transform, Color albedo, ReadOnlySpan<TextureBinding> textures, in PipelineDesc pipeline,
        bool skinned)
    {
        var cmd = Begin(pipeline, mesh, textures, skinned, out _);
        var u = program.MeshUniforms;
        var (model, mvp, normal) = RaylibMath.MeshMatrices(transform, _view.View, _view.Projection, u.Normal >= 0);
        var w = program.Begin();
        w.Set(u.ColDiffuse, albedo);
        w.Set(u.View, _view.View);
        w.Set(u.Projection, _view.Projection);
        w.Set(u.Model, model);
        w.Set(u.Normal, normal);
        w.Set(u.Mvp, mvp);
        w.Set(u.Instancing, 0);
        cmd.PushUniforms(w.Done());
        if (mesh.IndexCount > 0) cmd.DrawIndexed(mesh.IndexCount);
        else cmd.Draw(mesh.VertexCount);
        DeviceDraws++;
    }

    /// <summary>
    /// Draws <paramref name="mesh"/> once per instance (world matrix, tint, bone offset: <see cref="InstanceData"/>)
    /// with <paramref name="program"/>, which must read the instancing attributes (<see cref="InstancedDrawer.Supports"/>).
    /// The instances go into one slice of the transient ring; at most <paramref name="maxPerDraw"/> are drawn per call,
    /// the later calls starting at <c>firstInstance</c>. <paramref name="albedo"/> is <c>colDiffuse</c> (the tints
    /// multiply it in the shader). With <paramref name="skinned"/> the mesh's bone stream is bound before the instance
    /// stream, and each instance reads its bones from <see cref="InstanceData.BoneOffset"/> (S7c). Returns the draw
    /// calls made. Needs <see cref="Active"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public int DrawInstanced(MeshGpu mesh, GpuProgram program, Color albedo, ReadOnlySpan<TextureBinding> textures, bool twoSided,
        ReadOnlySpan<InstanceData> instances, int maxPerDraw, bool skinned = false)
    {
        if (instances.IsEmpty) return 0;
        var cmd = Begin(Pipeline(program.Handle, mesh.LayoutFor(true, skinned), twoSided), mesh, textures, skinned, out var streams);
        var instanceSlice = cmd.Transient(instances.Length * InstanceStride, BufferUsage.Vertex, out var data);
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(instances).CopyTo(data);
        _slices[0] = instanceSlice;
        cmd.BindVertexBuffers(streams, _slices.AsSpan(0, 1));

        var u = program.MeshUniforms;
        var w = program.Begin();
        w.Set(u.ColDiffuse, albedo);
        w.Set(u.View, _view.View);
        w.Set(u.Projection, _view.Projection);
        w.Set(u.Mvp, RaylibMath.Multiply(_view.View, _view.Projection));
        w.Set(u.Model, Matrix4x4.Identity);
        w.Set(u.Normal, Matrix4x4.Identity);
        w.Set(u.Instancing, 1);
        cmd.PushUniforms(w.Done());

        var max = Math.Max(1, maxPerDraw);
        var calls = 0;
        for (var first = 0; first < instances.Length; first += max)
        {
            var count = Math.Min(max, instances.Length - first);
            if (mesh.IndexCount > 0) cmd.DrawIndexed(mesh.IndexCount, count, firstInstance: first);
            else cmd.Draw(mesh.VertexCount, count, firstInstance: first);
            calls++;
        }
        DeviceDraws += calls;

        var off = program.Begin();
        off.Set(u.Instancing, 0); // raylib's draws with the program (they don't set it) must see a plain draw again
        cmd.PushUniforms(off.Done());
        return calls;
    }

    /// <summary>
    /// For geometry that isn't a <see cref="MeshGpu"/> (terrain chunks, M19 S7d): opens a section if needed, binds
    /// <paramref name="pipeline"/> (see <see cref="Pipeline"/>), <paramref name="streams"/> from slot 0, the indices and
    /// the textures (with the camera's shadow atlases), and returns the command list for the caller's uniform pushes and
    /// draws. Count the draws with <see cref="CountDraws"/>. Needs <see cref="Active"/>.
    /// </summary>
    public ICommandList BindCustom(in PipelineDesc pipeline, ReadOnlySpan<BufferSlice> streams, BufferSlice indices, IndexFormat format,
        ReadOnlySpan<TextureBinding> textures)
    {
        if (!Active) throw new InvalidOperationException("MeshDraw needs a camera on the device (MeshDraw.Active).");
        OpenSection();
        var cmd = _cmd!;
        cmd.BindPipeline(_device!.GetPipeline(pipeline));
        cmd.BindVertexBuffers(0, streams);
        if (!indices.Buffer.IsNull) cmd.BindIndexBuffer(indices, format);
        BindTextures(cmd, textures);
        return cmd;
    }

    /// <summary>Adds draws made through <see cref="BindCustom"/> to <see cref="DeviceDraws"/>.</summary>
    public void CountDraws(int draws) => DeviceDraws += draws;

    /// <summary>Binds <paramref name="textures"/> and the camera's shadow atlases (none on a depth-only target, whose atlas is the target).</summary>
    private void BindTextures(ICommandList cmd, ReadOnlySpan<TextureBinding> textures)
    {
        var n = 0;
        foreach (var t in textures) _bindings[n++] = t;
        if (!_shadowMap.IsNull) _bindings[n++] = new TextureBinding(LitShader.ShadowSlot, _shadowMap);
        if (!_localShadowMap.IsNull) _bindings[n++] = new TextureBinding(LitShader.LocalShadowSlot, _localShadowMap);
        if (n > 0) cmd.BindTextures(_bindings.AsSpan(0, n));
    }

    /// <summary>Binds the pipeline, the mesh's streams (from slot 0; then its bone stream if skinned), its indices and the textures; returns the command list and the first free slot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private ICommandList Begin(in PipelineDesc pipeline, MeshGpu mesh, ReadOnlySpan<TextureBinding> textures, bool skinned, out int nextSlot)
    {
        if (!Active) throw new InvalidOperationException("MeshDraw needs a camera on the device (MeshDraw.Active).");
        OpenSection();
        var cmd = _cmd!;
        cmd.BindPipeline(_device!.GetPipeline(pipeline));
        nextSlot = mesh.Bind(_slices, skinned);
        cmd.BindVertexBuffers(0, _slices.AsSpan(0, nextSlot));
        if (mesh.IndexCount > 0 && !mesh.Indices.IsNull)
            cmd.BindIndexBuffer(new BufferSlice(mesh.Indices, 0, mesh.IndexCount * (mesh.IndexFormat == IndexFormat.UInt16 ? 2 : 4)), mesh.IndexFormat);
        BindTextures(cmd, textures);
        return cmd;
    }

    // ------------------------------------------------------------------ raylib's path (transitional)

    /// <summary>
    /// Draws through raylib (<c>DrawMesh</c>, in rlgl's current view), handing the context back first: for draws the
    /// device path doesn't take yet. A mesh with 32-bit indices, which <c>DrawMesh</c> can't draw, goes through
    /// <see cref="DrawMesh32"/>. With <paramref name="twoSided"/> culling is off around the draw.
    /// </summary>
    public static void DrawRaylib(in RlMesh mesh, in RlMaterial material, in Matrix4x4 transform, bool twoSided = false)
    {
        ToRaylib();
        if (twoSided) Renderer3D.SetTwoSided(true);
        if (GpuInterop.TryGet(mesh.VaoId, out var gpu) && gpu.IndexFormat == IndexFormat.UInt32) DrawMesh32(mesh, gpu, material, transform);
        else Raylib.DrawMesh(mesh, material, transform);
        if (twoSided) Renderer3D.SetTwoSided(false);
    }

    /// <summary>
    /// raylib 6.0's <c>DrawMesh</c> (its VAO path), step for step through rlgl, for a mesh whose 32-bit indices rlgl's
    /// <c>rlDrawVertexArrayElements</c> can't draw: the same uniforms through <c>shader.locs</c>, the same texture
    /// units, then <c>glDrawElements</c> with <c>GL_UNSIGNED_INT</c>. Transitional: only raylib fallbacks (a camera or
    /// atlas that isn't on the device, a texture the device doesn't know) draw such meshes this way.
    /// </summary>
    private static void DrawMesh32(in RlMesh mesh, MeshGpu gpu, in RlMaterial material, in Matrix4x4 transform)
    {
        var gl = GpuInterop.Gl;
        var shader = material.Shader;
        if (gl == null || shader.Locs == null) return;
        Rlgl.EnableShader(shader.Id);
        var locs = shader.Locs;
        var color = material.Maps[(int)MaterialMapIndex.Albedo].Color;
        if (locs[(int)ShaderLocationIndex.ColorDiffuse] != -1)
        {
            var v = new Vector4(color.R / 255.0f, color.G / 255.0f, color.B / 255.0f, color.A / 255.0f);
            Rlgl.SetUniform(locs[(int)ShaderLocationIndex.ColorDiffuse], &v, (int)ShaderUniformDataType.Vec4, 1);
        }
        if (locs[(int)ShaderLocationIndex.ColorSpecular] != -1)
        {
            var s = material.Maps[(int)MaterialMapIndex.Specular].Color;
            var v = new Vector4(s.R / 255.0f, s.G / 255.0f, s.B / 255.0f, s.A / 255.0f);
            Rlgl.SetUniform(locs[(int)ShaderLocationIndex.ColorSpecular], &v, (int)ShaderUniformDataType.Vec4, 1);
        }
        var view = Rlgl.GetMatrixModelview();
        var projection = Rlgl.GetMatrixProjection();
        if (locs[(int)ShaderLocationIndex.MatrixView] != -1) Rlgl.SetUniformMatrix(locs[(int)ShaderLocationIndex.MatrixView], view);
        if (locs[(int)ShaderLocationIndex.MatrixProjection] != -1) Rlgl.SetUniformMatrix(locs[(int)ShaderLocationIndex.MatrixProjection], projection);
        var model = RaylibMath.Multiply(transform, Rlgl.GetMatrixTransform());
        if (locs[(int)ShaderLocationIndex.MatrixModel] != -1) Rlgl.SetUniformMatrix(locs[(int)ShaderLocationIndex.MatrixModel], model);
        var modelView = RaylibMath.Multiply(model, view);
        if (locs[(int)ShaderLocationIndex.MatrixNormal] != -1)
            Rlgl.SetUniformMatrix(locs[(int)ShaderLocationIndex.MatrixNormal], Matrix4x4.Transpose(RaylibMath.Invert(model)));
        for (var i = 0; i < MaterialMaps; i++)
        {
            var id = material.Maps[i].Texture.Id;
            if (id == 0) continue;
            Rlgl.ActiveTextureSlot(i);
            if (i is (int)MaterialMapIndex.Irradiance or (int)MaterialMapIndex.Prefilter or (int)MaterialMapIndex.Cubemap) Rlgl.EnableTextureCubemap(id);
            else Rlgl.EnableTexture(id);
            var unit = i;
            Rlgl.SetUniform(locs[(int)ShaderLocationIndex.MapAlbedo + i], &unit, (int)ShaderUniformDataType.Int, 1);
        }
        Rlgl.EnableVertexArray(mesh.VaoId);
        Rlgl.SetUniformMatrix(locs[(int)ShaderLocationIndex.MatrixMvp], RaylibMath.Multiply(modelView, projection));
        gl.DrawElementsForRaylib(gpu.IndexCount, IndexFormat.UInt32);
        for (var i = 0; i < MaterialMaps; i++)
        {
            if (material.Maps[i].Texture.Id == 0) continue;
            Rlgl.ActiveTextureSlot(i);
            if (i is (int)MaterialMapIndex.Irradiance or (int)MaterialMapIndex.Prefilter or (int)MaterialMapIndex.Cubemap) Rlgl.DisableTextureCubemap();
            else Rlgl.DisableTexture();
        }
        Rlgl.DisableVertexArray();
        Rlgl.DisableVertexBuffer();
        Rlgl.DisableVertexBufferElement();
        Rlgl.DisableShader(); // (raylib then restores the stack's matrices, which this didn't change)
    }
}

/// <summary>
/// The device self-test's check that <see cref="MeshDraw"/> uploads what raylib's <c>DrawMesh</c> uploads (GL only,
/// transitional): draws a cube with raylib under awkward matrices (rotated, scaled, off-screen-flipped perspective),
/// reads the uniforms back (<c>glGetUniformfv</c>) and compares them bit for bit with <see cref="RaylibMath"/>.
/// </summary>
internal static unsafe class MeshDrawSelfTest
{
    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
        in vec3 vertexNormal;
        uniform mat4 mvp;
        uniform mat4 matModel;
        uniform mat4 matNormal;
        uniform mat4 matView;
        uniform mat4 matProjection;
        out vec3 fragNormal;
        void main()
        {
            fragNormal = mat3(matNormal) * vertexNormal + (matModel * vec4(vertexPosition, 1.0)).xyz * 1e-6;
            gl_Position = mvp * vec4(vertexPosition, 1.0) + matProjection * (matView * vec4(vertexPosition, 1.0)) * 1e-6;
        }
        """;

    private const string Fragment = """
        #version 330
        in vec3 fragNormal;
        uniform vec4 colDiffuse;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse * vec4(fragNormal, 1.0); }
        """;

    /// <summary>Null when every uniform matches, else the first difference.</summary>
    public static string? Run(Backend.Raylib.GlDevice gl)
    {
        var program = GpuProgram.Compile(gl, Vertex, Fragment, "", "mesh draw self-test", out var log);
        if (program == null) return "the test shader didn't compile: " + log;
        gl.EnterRaylib();
        var savedProjection = Rlgl.GetMatrixProjection();
        var savedView = Rlgl.GetMatrixModelview();
        var mesh = Raylib.GenMeshCube(1f, 2f, 3f);
        var material = Raylib.LoadMaterialDefault();
        try
        {
            var view = Matrix4x4.CreateLookAt(new Vector3(3.1f, 2.7f, -5.3f), new Vector3(0.2f, 0.4f, 0.1f), Vector3.UnitY);
            var projection = ViewState.Flipped(Matrix4x4.CreatePerspectiveFieldOfView(1.1f, 16f / 9f, 0.07f, 913f));
            var world = Matrix4x4.CreateScale(1.3f, 0.7f, 2.1f) * Matrix4x4.CreateFromYawPitchRoll(0.7f, -0.3f, 0.21f) * Matrix4x4.CreateTranslation(1.7f, -0.6f, 2.9f);
            var transform = Matrix4x4.Transpose(world);
            Rlgl.MatrixMode(MatrixMode.Projection);
            Rlgl.LoadIdentity();
            Rlgl.MultMatrixf((float*)&projection);
            Rlgl.MatrixMode(MatrixMode.ModelView);
            Rlgl.LoadIdentity();
            Rlgl.MultMatrixf((float*)&view);
            material.Shader = program.Native;
            material.Maps[0].Color = new Raylib_cs.Color(201, 97, 13, 255);
            Raylib.DrawMesh(mesh, material, transform);
            Rlgl.DrawRenderBatchActive();

            // What MeshDraw computes for the same camera off-screen (ViewState flips the projection itself, as
            // RenderSurface.Projection flipped it for raylib above).
            var state = ViewState.Create(view, Matrix4x4.CreatePerspectiveFieldOfView(1.1f, 16f / 9f, 0.07f, 913f), offscreen: true,
                Backend.GpuConventions.OpenGl, default, null);
            var (model, mvp, normal) = RaylibMath.MeshMatrices(transform, state.View, state.Projection, normal: true);
            var id = gl.GlId(program.Handle);
            return Compare(gl, id, program, "matView", state.View)
                ?? Compare(gl, id, program, "matProjection", state.Projection)
                ?? Compare(gl, id, program, "matModel", model)
                ?? Compare(gl, id, program, "matNormal", normal)
                ?? Compare(gl, id, program, "mvp", mvp)
                ?? CompareColor(gl, id, program);
        }
        finally
        {
            Raylib.UnloadMesh(mesh);
            Raylib.MemFree(material.Maps); // not UnloadMaterial: the shader is the device's
            Rlgl.SetMatrixProjection(savedProjection);
            Rlgl.SetMatrixModelView(savedView);
            program.Release();
        }
    }

    private static string? Compare(Backend.Raylib.GlDevice gl, uint id, GpuProgram program, string name, in Matrix4x4 expected)
    {
        var raylib = gl.ReadUniform(id, program.GlLocation(gl, name), 16);
        if (raylib.Length == 0) return $"{name}: no location (or no glGetUniformfv)";
        // glUniformMatrix4fv(transpose = false) takes raylib's m0..m15: Matrix4x4.Transpose(expected) in memory order.
        var t = Matrix4x4.Transpose(expected);
        var ours = new ReadOnlySpan<float>(&t, 16);
        for (var i = 0; i < 16; i++)
            if (BitConverter.SingleToInt32Bits(raylib[i]) != BitConverter.SingleToInt32Bits(ours[i]) && !(raylib[i] == 0 && ours[i] == 0))
                return $"{name}[{i}] is {ours[i]:R}; raylib's DrawMesh set {raylib[i]:R}";
        return null;
    }

    private static string? CompareColor(Backend.Raylib.GlDevice gl, uint id, GpuProgram program)
    {
        var raylib = gl.ReadUniform(id, program.GlLocation(gl, "colDiffuse"), 4);
        Vector4 ours = new(201 / 255f, 97 / 255f, 13 / 255f, 1f);
        return raylib.Length == 4 && raylib[0] == ours.X && raylib[1] == ours.Y && raylib[2] == ours.Z && raylib[3] == ours.W
            ? null : "colDiffuse differs from raylib's";
    }
}

/// <summary>A program's member indices for the uniforms a mesh draw sets (as raylib's <c>shader.locs</c> named them); -1 where it has none.</summary>
internal readonly record struct MeshUniformMembers(int Mvp, int Model, int Normal, int View, int Projection, int ColDiffuse, int Instancing)
{
    /// <summary>Looks them up in <paramref name="program"/> (a mismatched declaration counts as none, as a mismatched <c>glUniform</c> did nothing).</summary>
    public static MeshUniformMembers Of(GpuProgram program) => new(
        program.Find("mvp", UniformType.Mat4), program.Find("matModel", UniformType.Mat4), program.Find("matNormal", UniformType.Mat4),
        program.Find("matView", UniformType.Mat4), program.Find("matProjection", UniformType.Mat4), program.Find("colDiffuse", UniformType.Vec4),
        program.Find("instancing", UniformType.Int));
}
