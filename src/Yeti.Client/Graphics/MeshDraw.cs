using System.Numerics;
using System.Runtime.CompilerServices;
using Yeti.Backend;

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
/// arithmetic doesn't contract into FMA, so these give the same bits (the goldens of M19 S7a proved it against raylib's
/// own <c>DrawMesh</c>).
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

    /// <summary>Whether the target is drawn like an off-screen one (a render target, a post-processing buffer, or the native backend's window).</summary>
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
/// with an external pass). A section ends when another pass needs the target (<see cref="EndSection"/>: a copy of the
/// depth for decals, a game hook's own 2D section). The view, culling and shadow maps stay for the whole camera.</para>
/// <para><b>Shadow atlases (S7b).</b> <see cref="BeginDepthTarget"/> opens a depth-only "camera" on an atlas: its
/// first section clears the depth, and each tile is a viewport (<see cref="SetView"/>) in the same pass, with depth
/// pipelines (no colour, no blending). Every caster kind draws there (terrain, scatter, LOD, impostors, mesh
/// particles, skinned models).</para>
/// <para>Every 3D renderer draws here or through <see cref="Batch3D"/> (billboards, trails, the sky and 3D debug shapes);
/// nothing draws outside a camera on the device (<see cref="Active"/>). Main thread only; allocates nothing per draw.</para>
/// </remarks>
internal sealed partial class MeshDraw
{
    /// <summary>The stride of one instance in the per-instance stream (<see cref="InstanceData"/>, <see cref="MeshGpu.InstanceStride"/>).</summary>
    public const int InstanceStride = MeshGpu.InstanceStride;

    /// <summary>
    /// raylib's blending for everything it draws in 3D: <c>glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA)</c>, the
    /// same factors for colour and alpha (rlgl's default <c>BLEND_ALPHA</c>, which stays on during 3D mode).
    /// </summary>
    public static readonly BlendState RaylibAlpha = BlendState.Alpha;

    /// <summary>The material maps raylib's <c>DrawMesh</c> binds (<c>MAX_MATERIAL_MAPS</c>); maps 7..9 are cubemaps.</summary>
    public const int MaterialMaps = 12;

    /// <summary>
    /// The maps the instanced draw binds: the albedo (0), the <see cref="MaterialUniforms"/> textures (1..4) and the
    /// PBR maps (1..5, M22 S2: emission on 5).
    /// </summary>
    public const int InstancedMaps = 6;

    private IGpuDevice? _device;
    private ICommandList? _cmd;
    private bool _inCamera, _inSection, _depthOnly;
    // M22 S4: the camera's G-buffer-lite targets (motion vectors and surface), the pending motion of the next draws,
    // last frame's bones and last frame's reflections.
    private bool _gbuffer, _motion;
    private int _motionView = -1, _previousSlot = -1, _previousBoneOffset = -1;
    private GpuTexture _previousBones, _ssr, _motionData;
    private RenderPassDesc _pass;
    private ViewState _view;
    private TargetFormats _targets;
    private GpuTexture _shadowMap, _localShadowMap, _ibl;
    private GpuBuffer _clusterLights, _clusterCells, _clusterIndices;
    private readonly StorageBinding[] _clusterBindings = new StorageBinding[3];
    private GpuBuffer _fogHeader;
    private GpuTexture _fogVolume;
    private readonly StorageBinding[] _fogBindings = new StorageBinding[2];
    private readonly TextureBinding[] _bindings = new TextureBinding[16];
    private readonly BufferSlice[] _slices = new BufferSlice[VertexLayout.MaxStreams];

    /// <summary>The coverage modes of cut-out surfaces (M24 A1, lit.frag's <c>yetiCoverage</c>; <see cref="CoverageMode"/>).</summary>
    public const int CoverageAlphaTest = 0, CoverageAlphaToCoverage = 1, CoverageDither = 2;

    /// <summary>
    /// Whether cameras smooth cut-out edges and thin foliage (M24 A1, <see cref="Lighting.AntiAliasCutouts"/>), read at
    /// <see cref="BeginCamera"/>. On by default.
    /// </summary>
    public bool AntiAliasCutouts { get; set; } = true;

    /// <summary>
    /// How the open camera's v2 draws treat cut-out surfaces (M24 A1): <see cref="CoverageAlphaToCoverage"/> into the
    /// multisampled window, <see cref="CoverageDither"/> on a camera whose temporal anti-aliasing runs this frame and
    /// averages the dither (<see cref="GBufferTargets.Temporal"/>), else <see cref="CoverageAlphaTest"/>; always the alpha test with <see cref="AntiAliasCutouts"/> off.
    /// </summary>
    public int CoverageMode { get; private set; }

    /// <summary>
    /// The open camera's pixels per meter at 1 m along the view (M24 A1, distance-aware blade width): half the viewport's
    /// height times the projection's vertical scale; negated for an orthographic projection (no division by depth).
    /// </summary>
    public float PixelScale { get; private set; }

    /// <summary>Whether mesh draws can happen now: a camera (or a shadow atlas) is being drawn on the device.</summary>
    public bool Active => _inCamera;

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
    /// <remarks>
    /// M22 S4: with <paramref name="gbuffer"/> active (an off-screen camera whose post stack runs temporal
    /// anti-aliasing or screen-space reflections), every section also attaches the motion-vector and surface targets
    /// (colour attachments 1 and 2, cleared to zero by the first section) and lit draws push their previous transform.
    /// </remarks>
    public bool BeginCamera(IGpuDevice device, GpuTexture color, GpuTexture depth, RectI target, in ViewState view, bool fullTarget, Color? clearColor,
        Color? targetClear = null, in GBufferTargets gbuffer = default)
    {
        if (_inCamera) EndCamera(); // a camera that threw before it could end
        if (GpuInterop.Commands(device) is not { } cmd) return false;
        _depthOnly = false;
        _gbuffer = false;
        if (color.IsNull)
        {
            _pass = RenderPassDesc.Swapchain();
            _targets = new TargetFormats(device.SwapchainFormat, Depth: TextureFormat.Depth24);
        }
        else if (gbuffer.Active)
        {
            _pass = new RenderPassDesc(3, new ColorAttachment(color), depth.IsNull ? default : new DepthAttachment(depth),
                new ColorAttachment(gbuffer.Velocity), new ColorAttachment(gbuffer.Surface), Name: "camera");
            _targets = new TargetFormats(device.Describe(color).Format, device.Describe(gbuffer.Velocity).Format, device.Describe(gbuffer.Surface).Format,
                Depth: depth.IsNull ? TextureFormat.None : device.Describe(depth).Format);
            _gbuffer = true;
            _motionView = gbuffer.MotionView;
            _motionData = gbuffer.MotionData;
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
        CoverageMode = !AntiAliasCutouts ? CoverageAlphaTest
            : color.IsNull ? (device is IGpuDevice2 { WindowSamples: > 1 } ? CoverageAlphaToCoverage : CoverageAlphaTest)
            : _gbuffer && gbuffer.Temporal ? CoverageDither : CoverageAlphaTest;
        var p = view.Projection;
        PixelScale = view.Viewport.Height * 0.5f * MathF.Abs(p.M22) * (p.M34 != 0f ? 1f : -1f);
        TakeCameraShadingRate(color.IsNull); // M23b B4: the camera's rate image on every section
        BeginV2(cmd, color.IsNull, target.Height, gbuffer.DitherPhase); // M23 A6c
        BeginOcclusion(device, cmd, color.IsNull ? default : depth); // M23b B0 (not the window's own depth)
        if (targetClear is { } whole)
        {
            // The first drawing on the target (a post-processing scene buffer, a render target's first camera this
            // frame, M19 S8) clears all of it, colour and depth, as the first section's load operation.
            var load = _pass;
            _pass = load with
            {
                Color0 = load.Color0 with { Load = LoadOp.Clear, ClearColor = whole },
                Depth = load.Depth with { Load = LoadOp.Clear, ClearDepth = 1f },
                Color1 = _gbuffer ? load.Color1 with { Load = LoadOp.Clear, ClearColor = default } : load.Color1,
                Color2 = _gbuffer ? load.Color2 with { Load = LoadOp.Clear, ClearColor = default } : load.Color2,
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
        if (GpuInterop.Commands(device) is not { } cmd) return false;
        _pass = new RenderPassDesc(0, default, new DepthAttachment(depth), Name: "shadow atlas");
        _targets = new TargetFormats(TextureFormat.None, Depth: device.Describe(depth).Format);
        _depthOnly = true;
        _gbuffer = false;
        _device = device;
        _cmd = cmd;
        _view = view;
        _inCamera = true;
        _shadowMap = _localShadowMap = default;
        BeginV2(cmd, onWindow: false, device.Describe(depth).Height); // M23 A6c
        _occlusionView = null; // M23b B0: atlases draw meshlets in one pass
        _late.Clear();
        _culled.Clear();
        OcclusionKey = -1;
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
        _v2Declared = false; // M23 A6c: each section declares the heap resources its v2 draws read
        _occlusionDeclared = false; // M23b B0: and the meshlet visibility
        _passView = null; // and starts with no view constants
        if (!_depthOnly && !_clusterCells.IsNull)
        {
            // M22 S5: every yeti_lighting program on a storage device reads the light clusters (placeholders when the
            // view isn't clustered); storage bindings last for the pass.
            _clusterBindings[0] = StorageBinding.Of(ClusteredLights.SlotLights, _clusterLights);
            _clusterBindings[1] = StorageBinding.Of(ClusteredLights.SlotCells, _clusterCells);
            _clusterBindings[2] = StorageBinding.Of(ClusteredLights.SlotIndices, _clusterIndices);
            cmd.BindStorage(_clusterBindings);
        }
        if (!_depthOnly && !_fogHeader.IsNull) BindFog(cmd);
        ReapplyDrawShadingRate(); // M23b B4
    }

    private void BindFog(ICommandList cmd)
    {
        // M22 S8: every yeti_fog.glsl program on a device with 3D storage reads the fog's header and volume
        // (placeholders when the view has none).
        _fogBindings[0] = StorageBinding.Of(FroxelFog.SlotHeader, _fogHeader);
        _fogBindings[1] = StorageBinding.Of(FroxelFog.SlotVolume, _fogVolume);
        cmd.BindStorage(_fogBindings);
    }

    /// <summary>
    /// Ends the open section, if any: for passes that follow on the same target (a depth copy, a hook's own 2D
    /// section). The next device draw of the camera opens a new section.
    /// </summary>
    public void EndSection()
    {
        if (!_inSection) return;
        _cmd!.EndRenderPass();
        _inSection = false;
    }

    /// <summary>Ends the camera on the device (its open section, if any).</summary>
    public void EndCamera()
    {
        if (!_inCamera) return;
        FinishOcclusion(); // M23b B0: meshlet draws still waiting for their late pass
        _occlusionView = null;
        EndSection();
        _inCamera = false;
        _depthOnly = false;
        _gbuffer = _motion = false;
        _motionView = -1;
        _ssr = _motionData = default;
        _shadowMap = _localShadowMap = default;
        _rtShadows = _rtGi = false; // M23b B2, B3a: each camera sets its own
        _rt = default;
        _gi = default;
        _contact = false; // M24 A4
        _contactView = default;
        _rtStamp = 0;
        EndCameraShadingRate(); // M23b B4
    }

    /// <summary>Whether the open camera writes motion vectors and the reflections' surface (M22 S4).</summary>
    public bool GBuffer => _inCamera && _gbuffer;

    /// <summary>
    /// The pending motion (M22 S4): the lit draws until <see cref="EndMotion"/> read last frame's transform from
    /// <paramref name="previousSlot"/> in the motion data (<see cref="MotionVectors.Track"/>; -1: it didn't move), and
    /// skinned ones last frame's bones from <paramref name="previousBoneOffset"/> in <see cref="PreviousBones"/> (-1:
    /// this frame's). Without it a draw moves with the camera only. Ignored unless the camera writes motion vectors.
    /// </summary>
    public void BeginMotion(int previousSlot, int previousBoneOffset = -1)
    {
        _motion = true;
        _previousSlot = previousSlot;
        _previousBoneOffset = previousBoneOffset;
    }

    /// <summary>Ends <see cref="BeginMotion"/>.</summary>
    public void EndMotion()
    {
        _motion = false;
        _previousSlot = _previousBoneOffset = -1;
    }

    /// <summary>The motion uniform (<c>yetiMotion</c>, yeti_vertex.glsl) of the next draw (M22 S4): the camera's view, the pending motion.</summary>
    private void SetMotion(ref UniformWriter w, in MeshUniformMembers u, bool skinned)
    {
        if (u.Motion < 0) return;
        if (!_gbuffer || _depthOnly)
        {
            w.Set(u.Motion, -1, -1, -1, 0);
            return;
        }
        w.Set(u.Motion, _motionView, _motion ? _previousSlot : -1, _motion && skinned && !_previousBones.IsNull ? _previousBoneOffset : -1, 0);
    }

    /// <summary>Last frame's bone texture (unit <see cref="TextureUnits.PreviousBones"/>, M22 S4), bound while the camera writes motion vectors.</summary>
    public GpuTexture PreviousBones
    {
        get => _previousBones;
        set
        {
            if (value != _previousBones) CameraChangedV2();
            _previousBones = value;
        }
    }

    /// <summary>Last frame's screen-space reflections (unit <see cref="TextureUnits.Ssr"/>, M22 S4) for the open camera, or default for none.</summary>
    public void SetReflections(GpuTexture reflections)
    {
        if (reflections != _ssr) CameraChangedV2();
        _ssr = reflections;
    }

    /// <summary>The shadow atlases the lit shaders sample (units 14 and 15), or default for none.</summary>
    public void SetShadowMaps(GpuTexture directional, GpuTexture local)
    {
        if (directional != _shadowMap || local != _localShadowMap) CameraChangedV2();
        _shadowMap = directional;
        _localShadowMap = local;
    }

    /// <summary>The image-based lighting atlas the lit shaders sample (unit 12, M22 S2), or default for none. Kept until changed.</summary>
    public void SetIbl(GpuTexture atlas)
    {
        if (atlas != _ibl) CameraChangedV2();
        _ibl = atlas;
    }

    /// <summary>The atlas <see cref="SetIbl"/> set.</summary>
    public GpuTexture Ibl => _ibl;

    /// <summary>
    /// The light cluster buffers (M22 S5, <see cref="ClusteredLights"/>) every camera section binds read-only at storage
    /// slots 13, 14 and 15, or default for none (devices without storage buffers). Kept until changed; a section already
    /// open binds them now.
    /// </summary>
    public void SetClusters(GpuBuffer lights, GpuBuffer cells, GpuBuffer indices)
    {
        var changed = lights != _clusterLights || cells != _clusterCells || indices != _clusterIndices;
        (_clusterLights, _clusterCells, _clusterIndices) = (lights, cells, indices);
        if (changed) CameraChangedV2();
        if (!changed || !_inSection || _depthOnly || cells.IsNull) return;
        _clusterBindings[0] = StorageBinding.Of(ClusteredLights.SlotLights, lights);
        _clusterBindings[1] = StorageBinding.Of(ClusteredLights.SlotCells, cells);
        _clusterBindings[2] = StorageBinding.Of(ClusteredLights.SlotIndices, indices);
        _cmd!.BindStorage(_clusterBindings);
    }

    /// <summary>
    /// The volumetric fog's view header and integrated volume (M22 S8, <see cref="FroxelFog"/>) every camera section binds
    /// read-only at storage buffer and texture slot 12, or default for none (devices without 3D storage textures). Kept
    /// until changed; a section already open binds them now.
    /// </summary>
    public void SetFog(GpuBuffer header, GpuTexture volume)
    {
        var changed = header != _fogHeader || volume != _fogVolume;
        (_fogHeader, _fogVolume) = (header, volume);
        if (changed) CameraChangedV2();
        if (!changed || !_inSection || _depthOnly || header.IsNull) return;
        BindFog(_cmd!);
    }

    /// <summary>The fog header and volume <see cref="SetFog"/> set.</summary>
    public (GpuBuffer Header, GpuTexture Volume) Fog => (_fogHeader, _fogVolume);

    /// <summary>The cluster buffers <see cref="SetClusters"/> set (lights, cells, indices).</summary>
    public (GpuBuffer Lights, GpuBuffer Cells, GpuBuffer Indices) Clusters => (_clusterLights, _clusterCells, _clusterIndices);

    /// <summary>
    /// The pipeline for a lit mesh draw: raylib's 3D state (alpha blending, depth test and write with LessEqual,
    /// counter-clockwise front faces) with the view's culling, none for a two-sided surface. On a depth-only target
    /// (<see cref="BeginDepthTarget"/>), a depth pipeline: the same depth test and culling, no colour writes or blending.
    /// </summary>
    public PipelineDesc Pipeline(GpuShader shader, VertexLayout layout, bool twoSided) =>
        new(shader, layout, Primitive.Triangles, _depthOnly ? BlendState.None : RaylibAlpha, DepthState.Default,
            twoSided ? CullMode.None : _view.Cull, FrontCcw: true, _depthOnly ? ColorMask.None : ColorMask.All, _targets, 1);

    /// <summary>
    /// Fills <paramref name="bindings"/> with a material's textures, map <c>i</c> on unit <c>i</c> as raylib's
    /// <c>DrawMesh</c> bound them (maps 0..<paramref name="maps"/>-1 with a texture; raylib's cubemap maps are never
    /// 2D textures and are skipped), and returns how many.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public static int MaterialBindings(in DrawMaterial material, int maps, Span<TextureBinding> bindings)
    {
        var n = 0;
        for (var i = 0; i < maps; i++)
        {
            var texture = material.Maps[i].Texture;
            if (texture.IsNull || DrawMaterial.IsCubemap(i)) continue;
            bindings[n++] = new TextureBinding(i, texture);
        }
        return n;
    }

    /// <summary>A material's albedo colour (map 0): the <c>colDiffuse</c> a draw sets.</summary>
    public static Color Albedo(in DrawMaterial material) => material.AlbedoColor;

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
        if (UsesV2(program, out var twin))
        {
            // M23b B0: a static mesh with meshlets on a GPU without mesh shaders: queued for the compute fallback.
            if (!skinned && UsesCulled(twin, mesh, pipeline, albedo, out var culled))
            {
                QueueCulledV2(twin, program, mesh, culled, pipeline, transform, albedo, textures, default, 0);
                DeviceDraws++;
                return;
            }
            // M23 A7: a static mesh with meshlets, through the twin's mesh-shader variant (culled per meshlet on the GPU).
            if (!skinned && UsesMeshlets(twin, mesh, pipeline, albedo, out var meshlets))
            {
                DrawMeshletsV2(twin, program, meshlets, pipeline, transform, albedo, textures, default, 0);
                DeviceDraws++;
                return;
            }
            // M23 A6c: the program's v2 twin, its values in a draw record (no uniform push, no texture bindings).
            var v2 = BeginV2Draw(twin, program, mesh, pipeline, transform, albedo, textures, skinned, instanced: false, out _);
            if (mesh.IndexCount > 0) v2.DrawIndexed(mesh.IndexCount);
            else v2.Draw(mesh.VertexCount);
            DeviceDraws++;
            return;
        }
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
        SetMotion(ref w, u, skinned); // M22 S4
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
        if (UsesV2(program, out var twin)) return DrawInstancedV2(twin, mesh, program, albedo, textures, twoSided, instances, maxPerDraw, skinned);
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
        SetMotion(ref w, u, false); // M22 S4: the camera's motion (instances carry no last transform)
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
        off.Set(u.Instancing, 0); // the program's plain draws (which don't set it) must see a plain draw again
        cmd.PushUniforms(off.Done());
        return calls;
    }

    /// <summary>
    /// Draws <paramref name="mesh"/> instanced with the instance count, and the instances, written on the GPU (M22 S7,
    /// GPU foliage): <paramref name="instances"/> is the per-instance stream (<see cref="InstanceData"/>, a buffer with
    /// <see cref="BufferUsage.Vertex"/>), <paramref name="args"/> one draw's indirect arguments (indexed when the mesh
    /// has indices; <see cref="IndirectArgs"/>, firstInstance 0). Otherwise as <see cref="DrawInstanced"/>. Returns the
    /// draw calls made (1). Needs <see cref="Active"/>.
    /// </summary>
    public int DrawInstancedIndirect(MeshGpu mesh, GpuProgram program, Color albedo, ReadOnlySpan<TextureBinding> textures, bool twoSided,
        BufferSlice instances, BufferSlice args)
    {
        if (UsesV2(program, out var twin)) return DrawInstancedIndirectV2(twin, mesh, program, albedo, textures, twoSided, instances, args); // M23b B5a
        var cmd = Begin(Pipeline(program.Handle, mesh.LayoutFor(true, false), twoSided), mesh, textures, false, out var streams);
        _slices[0] = instances;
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
        SetMotion(ref w, u, false); // M22 S4: GPU foliage, its wind's motion on top of the camera's
        cmd.PushUniforms(w.Done());
        if (mesh.IndexCount > 0) cmd.DrawIndexedIndirect(args);
        else cmd.DrawIndirect(args);
        DeviceDraws++;

        var off = program.Begin();
        off.Set(u.Instancing, 0);
        cmd.PushUniforms(off.Done());
        return 1;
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
        var own = 0; // the units the draw binds itself (M22 S4: the optional ones below never replace them)
        foreach (var t in textures)
        {
            _bindings[n++] = t;
            if ((uint)t.Unit < 32u) own |= 1 << t.Unit;
        }
        if (!_shadowMap.IsNull) _bindings[n++] = new TextureBinding(LitShader.ShadowSlot, _shadowMap);
        if (!_localShadowMap.IsNull) _bindings[n++] = new TextureBinding(LitShader.LocalShadowSlot, _localShadowMap);
        if (!_ibl.IsNull && !_depthOnly) _bindings[n++] = new TextureBinding(TextureUnits.Ibl, _ibl);
        if (_gbuffer && !_previousBones.IsNull && (own & (1 << TextureUnits.PreviousBones)) == 0)
            _bindings[n++] = new TextureBinding(TextureUnits.PreviousBones, _previousBones);
        if (_gbuffer && !_motionData.IsNull && (own & (1 << TextureUnits.MotionData)) == 0)
            _bindings[n++] = new TextureBinding(TextureUnits.MotionData, _motionData);
        if (!_ssr.IsNull && !_depthOnly && (own & (1 << TextureUnits.Ssr)) == 0) _bindings[n++] = new TextureBinding(TextureUnits.Ssr, _ssr);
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
}

/// <summary>
/// A program's member indices for the uniforms a mesh draw sets (as raylib's <c>shader.locs</c> named them, plus the
/// previous model matrix and first bone of M22 S4's motion vectors); -1 where it has none.
/// </summary>
internal readonly record struct MeshUniformMembers(int Mvp, int Model, int Normal, int View, int Projection, int ColDiffuse, int Instancing,
    int Motion = -1)
{
    /// <summary>Looks them up in <paramref name="program"/> (a mismatched declaration counts as none, as a mismatched <c>glUniform</c> did nothing).</summary>
    public static MeshUniformMembers Of(GpuProgram program) => new(
        program.Find("mvp", UniformType.Mat4), program.Find("matModel", UniformType.Mat4), program.Find("matNormal", UniformType.Mat4),
        program.Find("matView", UniformType.Mat4), program.Find("matProjection", UniformType.Mat4), program.Find("colDiffuse", UniformType.Vec4),
        program.Find("instancing", UniformType.Int), program.Find("yetiMotion", UniformType.IVec4));
}

/// <summary>
/// A camera's G-buffer-lite targets (M22 S4, D-076; SDL3): the motion vectors (<see cref="TextureFormat.Rg16F"/>) and the
/// surface the screen-space reflections read (<see cref="TextureFormat.Rgba16F"/>: octahedral normal, roughness, a
/// reflective flag), attached next to the scene colour while the camera draws (<see cref="MeshDraw.BeginCamera"/>);
/// and the camera's motion data: its first texel in <paramref name="MotionData"/> (<see cref="MotionVectors.AddView"/>).
/// <paramref name="DitherPhase"/> moves the v2 draws' screen-door dithers (<see cref="TemporalMath.DitherPhase"/>, M24 A6b); 0 keeps them still.
/// <paramref name="Temporal"/>: temporal anti-aliasing resolves the camera this frame, not only reflections.
/// </summary>
internal readonly record struct GBufferTargets(GpuTexture Velocity, GpuTexture Surface, int MotionView = -1, GpuTexture MotionData = default, int DitherPhase = 0,
    bool Temporal = false)
{
    /// <summary>Whether both targets are set.</summary>
    public bool Active => !Velocity.IsNull && !Surface.IsNull;
}
