// The batching core is ported line for line from raylib 6.0's rlgl.h (rlBegin, rlEnd, rlVertex3f, rlSetTexture,
// rlCheckRenderBatchLimit, rlDrawRenderBatch, the matrix stack and blend modes), so that Yeti's 2D drawing produces the
// same vertices, draw calls and state as raylib's immediate mode (D-073, M19 S6). Altered from the original: translated
// to C#, drawing through Yeti's GPU device instead of OpenGL.
//
// Copyright (c) 2014-2026 Ramon Santamaria (@raysan5). zlib/libpng license:
//   This software is provided "as-is", without any express or implied warranty. In no event will the authors be held
//   liable for any damages arising from the use of this software.
//   Permission is granted to anyone to use this software for any purpose, including commercial applications, and to
//   alter it and redistribute it freely, subject to the following restrictions:
//     1. The origin of this software must not be misrepresented; you must not claim that you wrote the original
//        software. If you use this software in a product, an acknowledgment in the product documentation would be
//        appreciated but is not required.
//     2. Altered source versions must be plainly marked as such, and must not be misrepresented as being the original
//        software.
//     3. This notice may not be removed or altered from any source distribution.

using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>One vertex of the 2D batch: raylib's default-shader inputs, interleaved (36 bytes).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct Vertex2D
{
    public float X, Y, Z;
    public float U, V;
    public float Nx, Ny, Nz;
    public uint Color; // R, G, B, A bytes in memory order

    public const int Size = 36;
}

/// <summary>Where a 2D section draws: the render pass, its pixel viewport, matrices and fixed pipeline state.</summary>
/// <param name="Pass">The pass the batch draws in (load the existing contents).</param>
/// <param name="Viewport">The viewport in GL window coordinates.</param>
/// <param name="Projection">rlgl's projection matrix.</param>
/// <param name="Modelview">rlgl's modelview matrix.</param>
/// <param name="Cull">Face culling (raylib's GL state: on for the window, off off-screen).</param>
/// <param name="Depth">Depth test (off in 2D; on for 2D calls inside a 3D camera).</param>
/// <param name="CloseAfterFlush">
/// End the device pass after every flush (other passes on the same target come between this section's flushes, as when
/// 2D runs in a 3D camera's world-space stage outside the camera's pass).
/// </param>
/// <param name="ExternalPass">
/// <see cref="Pass"/> is already open and owned by someone else (a 3D camera's section, <see cref="MeshDraw"/>, M19
/// S7a): the batch draws into it and never begins or ends a pass.
/// </param>
internal readonly record struct Batch2DTarget(
    RenderPassDesc Pass, RectI Viewport, RlMatrix Projection, RlMatrix Modelview, CullMode Cull, DepthState Depth, bool CloseAfterFlush = false,
    bool ExternalPass = false);

/// <summary>
/// Yeti's 2D batcher on the GPU device (docs/design/backend-abstraction.md 2.6, D-073): raylib's rlgl batch ported line
/// for line, so vertices, primitive modes, texture switches, the depth increment per primitive, vertex alignment, the
/// batch limits and the flush points are raylib's, then replayed on <see cref="IGpuDevice"/> with raylib's default
/// shader (or a screen shader), the same uniforms (<c>mvp</c>, <c>colDiffuse</c>, and the matrices a shader declares)
/// and the same blend modes. Shapes, textures and text are drawn on top of it (<see cref="Shapes2D"/>,
/// <see cref="TextRenderer"/>). Main thread only; allocation-free once warmed up.
/// </summary>
/// <remarks>
/// <para><b>Sections.</b> Drawing happens between <see cref="Begin"/> (a <see cref="Batch2DTarget"/>: a render pass,
/// viewport, matrices) and <see cref="End"/>. The device pass is opened at the first flush and stays open until
/// <see cref="End"/>, so a section is one pass however often it flushes.</para>
/// </remarks>
internal sealed partial class Batch2D
{
    /// <summary>rlgl's primitive modes.</summary>
    public const int Lines = 0x0001, Triangles = 0x0004, Quads = 0x0007;

    /// <summary>RL_DEFAULT_BATCH_BUFFER_ELEMENTS (GL 3.3): quads per batch buffer.</summary>
    public const int BufferElements = 8192;

    /// <summary>RL_DEFAULT_BATCH_DRAWCALLS.</summary>
    public const int MaxDrawCalls = 256;

    /// <summary>RL_DEFAULT_BATCH_MAX_TEXTURE_UNITS: extra screen-shader textures per batch.</summary>
    public const int MaxExtraTextures = 4;

    /// <summary>Extra textures engine passes may bind with their own sampler (the sky's six cube faces, M19 S7d).</summary>
    public const int MaxEngineTextures = 8;

    private const int MaxMatrixStack = 32; // RL_MAX_MATRIX_STACK_SIZE

    private const string DefaultVertex = """
        #version 330
        in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        in vec4 vertexColor;
        out vec2 fragTexCoord;
        out vec4 fragColor;
        uniform mat4 mvp;
        void main()
        {
            fragTexCoord = vertexTexCoord;
            fragColor = vertexColor;
            gl_Position = mvp*vec4(vertexPosition, 1.0);
        }
        """;

    private const string DefaultFragment = """
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;
        uniform vec4 colDiffuse;
        void main()
        {
            vec4 texelColor = texture(texture0, fragTexCoord);
            finalColor = texelColor*colDiffuse*fragColor;
        }
        """;

    /// <summary>The default shader's name (logs, the seed).</summary>
    internal const string DefaultProgramName = "batch2d";

    // M23 A6d: the default shader's v2 twin, the same program against shader interface v2 (BatchInterface2): its uniforms
    // from the draw record, v1's 0..1 depth fix-up (2D in a 3D camera tests depth). DefaultFamily is generated from the v1 text.
    internal const string DefaultVertex2 = """
        #version 330
        #include "yeti_v2_draw.glsl"
        in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        in vec4 vertexColor;
        out vec2 fragTexCoord;
        out vec4 fragColor;
        void main()
        {
            fragTexCoord = vertexTexCoord;
            fragColor = vertexColor;
            gl_Position = mvp*vec4(vertexPosition, 1.0);
            gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
        }
        """;

    internal const string DefaultFragment2 = """
        #version 330
        #include "yeti_v2_draw.glsl"
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        void main()
        {
            vec4 texelColor = texture(texture0, fragTexCoord);
            finalColor = texelColor*colDiffuse*fragColor;
        }
        """;

    /// <summary>The default shader's record family (generated from its v1 text).</summary>
    internal static V2DrawInterface DefaultFamily => BatchInterface2.FamilyOfSource(DefaultProgramName, DefaultVertex, DefaultFragment);

    private static readonly VertexLayout Layout = new(new VertexStream(Vertex2D.Size, false,
        new VertexAttribute(AttributeLocations.Position, VertexFormat.Float3, 0),
        new VertexAttribute(AttributeLocations.TexCoord, VertexFormat.Float2, 12),
        new VertexAttribute(AttributeLocations.Normal, VertexFormat.Float3, 20),
        new VertexAttribute(AttributeLocations.Color, VertexFormat.UByte4Norm, 32)));

    private readonly IGpuDevice? _fixedDevice;
    private IGpuDevice? _device;

    // ---- rlgl's batch state
    private readonly Vertex2D[] _vertices = new Vertex2D[BufferElements * 4];
    private readonly DrawCall[] _draws = new DrawCall[MaxDrawCalls];
    private int _drawCounter = 1;
    private int _vertexCounter;
    private float _currentDepth = -1.0f;
    private GpuTexture _currentTexture;
    private float _texcoordX, _texcoordY;
    private float _normalX, _normalY, _normalZ;
    private byte _colorR, _colorG, _colorB, _colorA;

    // ---- rlgl's matrices (only the modelview mode is used by 2D drawing)
    private RlMatrix _modelview = RlMatrix.Identity, _projection = RlMatrix.Identity, _transform = RlMatrix.Identity;
    private readonly RlMatrix[] _stack = new RlMatrix[MaxMatrixStack];
    private int _stackCounter;
    private bool _transformRequired;

    // ---- section state
    private Batch2DTarget _target;
    private bool _active, _passOpen;
    private RectI? _scissor;
    private BlendState _blend = Blend.Alpha;
    private GpuProgram? _shader; // null: the default shader
    private readonly (int Unit, GpuTexture Texture, GpuSampler Sampler)[] _extra = new (int, GpuTexture, GpuSampler)[MaxEngineTextures];
    private int _extraCount;

    // ---- device resources
    private GpuProgram? _default;
    private GpuBuffer _indices;
    private GpuBuffer _ownIndices;
    private readonly Dictionary<GpuShader, ProgramSlots> _slots = [];
    private readonly GpuPipeline[] _pipelines = new GpuPipeline[3];
    private bool _pipelinesValid;
    private readonly TextureBinding[] _binding = new TextureBinding[1];
    private readonly TextureBinding[] _extraBindings = new TextureBinding[MaxEngineTextures];
    private readonly BufferSlice[] _vertexSlice = new BufferSlice[1];
    private readonly BufferSlice[] _lineSlice = new BufferSlice[1];
    private Vertex2D[] _lineQuads = new Vertex2D[64 * LineQuads.VerticesPerSegment];

    /// <summary>
    /// Creates the batch. Without <paramref name="device"/>, it draws on the window's device (<see cref="GpuInterop.Device"/>).
    /// With one, its quad index buffer is created now, so create the batch outside render passes.
    /// </summary>
    public Batch2D(IGpuDevice? device = null)
    {
        _fixedDevice = device;
        if (device != null) _ownIndices = GpuInterop.CreateQuadIndices(device);
        ResetDraws();
    }

    /// <summary>raylib's shapes texture: what shapes sample (the default font's white glyph on GL, else the white texture).</summary>
    public ShapesTexture Shapes { get; private set; }

    /// <summary>The texture rlgl draws with when none is set (its 1x1 white).</summary>
    public GpuTexture DefaultTexture { get; private set; }

    /// <summary>Whether a section is open (between <see cref="Begin"/> and <see cref="End"/>).</summary>
    public bool Active => _active;

    /// <summary>Draw calls issued on the device so far (for tests and stats).</summary>
    public int DrawCalls { get; private set; }

    /// <summary>Flushes that drew something (for tests and stats).</summary>
    public int Flushes { get; private set; }

    /// <summary>The vertices batched since the last flush (for tests).</summary>
    internal ReadOnlySpan<Vertex2D> PendingVertices => _vertices.AsSpan(0, _vertexCounter);

    /// <summary>The draw calls batched since the last flush, the last one possibly still empty (for tests).</summary>
    internal int PendingDrawCalls => _drawCounter;

    // ------------------------------------------------------------------ sections

    /// <summary>
    /// The target for 2D drawing on <paramref name="surface"/>: the surface's own pass (M19 S8: the window or its
    /// off-screen target, clearing it when the surface carries a <see cref="RenderSurface.Clear"/>), the whole
    /// framebuffer as viewport, an identity modelview and the surface's 2D projection (raylib's window ortho, or
    /// the flipped one off-screen, <see cref="RenderSurface.FlippedOrtho"/>); culling on for the window, off off-screen; no depth
    /// test.
    /// </summary>
    public static Batch2DTarget ForSurface(in RenderSurface surface)
    {
        // The window drawn like a target (A6b): raylib's window ortho with its bottom and top swapped (row 0 at the top).
        var projection = surface.Offscreen
            ? RlMath.Multiply(RlMatrix.FromFloats(RenderSurface.FlippedOrtho(surface.Width, surface.Height)), RlMatrix.Identity)
            : surface.FlipY ? RlMath.Multiply(RlMatrix.Identity, RlMath.Ortho(0, surface.PixelWidth, 0, surface.PixelHeight, 0.0f, 1.0f))
            : RlMath.Multiply(RlMatrix.Identity, RlMath.Ortho(0, surface.PixelWidth, surface.PixelHeight, 0, 0.0f, 1.0f));
        var whole = new RectI(0, 0, surface.PixelWidth, surface.PixelHeight);
        var cull = surface.FlipY ? CullMode.None : CullMode.Back;
        // raylib's 2D state on the surface: its whole viewport, no scissor or depth test, that culling.
        return new Batch2DTarget(surface.Pass(clear: true), whole, projection, RlMatrix.Identity, cull, DepthState.None);
    }

    /// <summary>
    /// The target for 2D calls inside a 3D camera's world-space stage, as <see cref="Renderer3D"/> draws the camera: the
    /// camera's view and (surface-flipped) projection, its viewport (and scissor when it isn't the full window), depth
    /// tested and written, back faces culled (front faces off-screen). The device pass closes after every flush.
    /// </summary>
    /// <remarks>
    /// With <paramref name="cameraPass"/> (the camera's open section on the device, S7a) the batch draws into that pass
    /// instead of opening and closing its own around each flush.
    /// </remarks>
    public static Batch2DTarget For3D(in RenderSurface surface, in Matrix4x4 view, in Matrix4x4 projection, Rect viewport, RenderPassDesc? cameraPass = null)
    {
        var p = surface.Projection(projection);
        var v = view;
        return new Batch2DTarget(cameraPass ?? surface.Pass(),
            surface.GlRect((int)viewport.X, (int)viewport.Y, (int)viewport.Width, (int)viewport.Height),
            RlMath.Multiply(RlMatrix.FromFloats(p), RlMatrix.Identity), RlMath.Multiply(RlMatrix.FromFloats(v), RlMatrix.Identity),
            surface.FlipY ? CullMode.Front : CullMode.Back, DepthState.Default, CloseAfterFlush: cameraPass == null, ExternalPass: cameraPass != null);
    }

    /// <summary>Opens a section on <paramref name="target"/> (ending one that is open), with raylib's default state.</summary>
    public void Begin(in Batch2DTarget target)
    {
        if (_active) End();
        EnsureDevice();
        _target = target;
        _active = true;
        _projection = target.Projection;
        _modelview = target.Modelview;
        _transform = RlMatrix.Identity;
        _stackCounter = 0;
        _transformRequired = false;
        _scissor = null;
        _blend = Blend.Alpha;
        _shader = null;
        _extraCount = 0;
        _pipelinesValid = false;
    }

    /// <summary>Draws what is batched and closes the section.</summary>
    public void End()
    {
        if (!_active) return;
        Flush();
        // A section that was to clear its surface but drew nothing still clears it (M19 S8).
        if (!_passOpen && !_target.ExternalPass && Clears(_target.Pass) && Device is { } device && GpuInterop.Commands(device) is { } cmd && _default != null)
            OpenPass(device, cmd);
        ClosePass();
        _active = false;
        _shader = null;
    }

    /// <summary>The open section's target.</summary>
    public ref readonly Batch2DTarget Target => ref _target;

    /// <summary>The current modelview matrix (rlGetMatrixModelview).</summary>
    public RlMatrix Modelview => _modelview;

    /// <summary>Replaces the modelview matrix after flushing (BeginMode2D / EndMode2D: rlLoadIdentity, rlMultMatrixf).</summary>
    public void SetModelview(in RlMatrix modelview)
    {
        Flush();
        _modelview = RlMath.Multiply(modelview, RlMatrix.Identity);
    }

    /// <summary>Sets or clears the scissor rectangle (GL window coordinates), flushing first (Begin/EndScissorMode).</summary>
    public void SetScissor(RectI? scissor)
    {
        Flush();
        _scissor = scissor;
    }

    /// <summary>The scissor rectangle in effect.</summary>
    public RectI? Scissor => _scissor;

    /// <summary>
    /// The scissor of raylib's <c>BeginScissorMode</c> on a framebuffer <paramref name="framebufferHeight"/> pixels high (no
    /// high-DPI scaling); <paramref name="flipY"/>: on a surface drawn flipped (<see cref="RenderSurface.FlipY"/>, the
    /// native backend's window since A6b), the same rows counted from the top.
    /// </summary>
    public static RectI ScissorMode(int x, int y, int width, int height, int framebufferHeight, bool flipY = false) =>
        new(x, flipY ? y : framebufferHeight - (y + height), width, height);

    /// <summary>Sets the blend state (rlSetBlendMode: flushes when it changes).</summary>
    public void SetBlend(in BlendState blend)
    {
        if (_blend == blend) return;
        Flush();
        _blend = blend;
        _pipelinesValid = false;
    }

    /// <summary>The blend state in effect.</summary>
    public BlendState BlendMode => _blend;

    /// <summary>Draws with a screen shader, or the default one for null (rlSetShader: flushes when it changes).</summary>
    public void SetShader(GpuProgram? program)
    {
        if (program is { Ok: false }) program = null;
        if (ReferenceEquals(_shader, program)) return;
        Flush();
        _shader = program;
        _pipelinesValid = false;
    }

    /// <summary>The screen shader in effect (null: the default shader).</summary>
    public GpuProgram? Shader => _shader;

    /// <summary>
    /// Binds <paramref name="texture"/> on <paramref name="unit"/> for the draws of this batch, until it flushes (raylib's
    /// <c>SetShaderValueTexture</c> on its batch: at most <see cref="MaxExtraTextures"/> textures), sampled through
    /// <paramref name="sampler"/> (default: the texture's own sampling). Bindings with a sampler of their own (engine
    /// passes, not raylib's API) may use up to <see cref="MaxEngineTextures"/>.
    /// </summary>
    public void SetExtraTexture(int unit, GpuTexture texture, GpuSampler sampler = default)
    {
        if (texture.IsNull || unit < 0) return;
        for (var i = 0; i < _extraCount; i++)
            if (_extra[i].Unit == unit)
            {
                _extra[i].Texture = texture;
                _extra[i].Sampler = sampler;
                return;
            }
        if (_extraCount < (sampler.IsNull ? MaxExtraTextures : MaxEngineTextures)) _extra[_extraCount++] = (unit, texture, sampler);
    }

    /// <summary>Applies uniform values to their program for the draws that follow (on the frame's command list).</summary>
    public void PushUniforms(UniformBlock block)
    {
        if (GpuInterop.Commands(Device) is { } commands) commands.PushUniforms(block);
    }

    // ------------------------------------------------------------------ rlgl: matrices

    /// <summary>rlPushMatrix in modelview mode: vertices are transformed on the CPU until the matching pop.</summary>
    public void PushMatrix()
    {
        if (_stackCounter >= MaxMatrixStack) throw new InvalidOperationException("The 2D matrix stack overflowed (RL_MAX_MATRIX_STACK_SIZE).");
        _transformRequired = true;
        _stack[_stackCounter++] = _transform;
    }

    /// <summary>rlPopMatrix.</summary>
    public void PopMatrix()
    {
        if (_stackCounter > 0) _transform = _stack[--_stackCounter];
        if (_stackCounter == 0) _transformRequired = false;
    }

    /// <summary>rlTranslatef (on the pushed transform, or the modelview when nothing is pushed).</summary>
    public void Translate(float x, float y, float z) => MultiplyCurrent(RlMath.Translate(x, y, z));

    /// <summary>rlRotatef (degrees).</summary>
    public void Rotate(float angle, float x, float y, float z) => MultiplyCurrent(RlMath.RotateDegrees(angle, x, y, z));

    /// <summary>rlScalef.</summary>
    public void Scale(float x, float y, float z) => MultiplyCurrent(RlMath.Scale(x, y, z));

    /// <summary>rlMultMatrixf, with the matrix <c>rlMultMatrixf</c> builds from its float array (<see cref="RlMatrix.FromFloats"/>).</summary>
    public void MultMatrix(in RlMatrix m) => MultiplyCurrent(m);

    private void MultiplyCurrent(in RlMatrix m)
    {
        if (_stackCounter > 0) _transform = RlMath.Multiply(m, _transform);
        else _modelview = RlMath.Multiply(m, _modelview);
    }

    // ------------------------------------------------------------------ rlgl: vertices

    /// <summary>rlBegin.</summary>
    public void BeginPrimitive(int mode)
    {
        ref var last = ref _draws[_drawCounter - 1];
        if (last.Mode != mode)
        {
            if (last.VertexCount > 0)
            {
                last.VertexAlignment = Alignment(last);
                if (!CheckRenderBatchLimit(_draws[_drawCounter - 1].VertexAlignment))
                {
                    _vertexCounter += _draws[_drawCounter - 1].VertexAlignment;
                    _drawCounter++;
                }
            }
            if (_drawCounter >= MaxDrawCalls) Flush();
            ref var current = ref _draws[_drawCounter - 1];
            current.Mode = mode;
            current.Texture = _currentTexture;
            _currentTexture = DefaultTexture;
        }
    }

    /// <summary>rlEnd: the depth of the next primitive increases by 1/20000.</summary>
    public void EndPrimitive() => _currentDepth += 1.0f / 20000.0f;

    /// <summary>rlVertex2f: at the current depth.</summary>
    public void Vertex2(float x, float y) => Vertex3(x, y, _currentDepth);

    /// <summary>rlVertex3f.</summary>
    public void Vertex3(float x, float y, float z)
    {
        var tx = x;
        var ty = y;
        var tz = z;
        if (_transformRequired)
        {
            tx = _transform.m0 * x + _transform.m4 * y + _transform.m8 * z + _transform.m12;
            ty = _transform.m1 * x + _transform.m5 * y + _transform.m9 * z + _transform.m13;
            tz = _transform.m2 * x + _transform.m6 * y + _transform.m10 * z + _transform.m14;
        }

        if (_vertexCounter > BufferElements * 4 - 4)
        {
            ref readonly var last = ref _draws[_drawCounter - 1];
            if (last.Mode == Lines && last.VertexCount % 2 == 0) CheckRenderBatchLimit(2 + 1);
            else if (last.Mode == Triangles && last.VertexCount % 3 == 0) CheckRenderBatchLimit(3 + 1);
            else if (last.Mode == Quads && last.VertexCount % 4 == 0) CheckRenderBatchLimit(4 + 1);
        }

        ref var v = ref _vertices[_vertexCounter];
        v.X = tx;
        v.Y = ty;
        v.Z = tz;
        v.U = _texcoordX;
        v.V = _texcoordY;
        v.Nx = _normalX;
        v.Ny = _normalY;
        v.Nz = _normalZ;
        v.Color = (uint)(_colorR | (_colorG << 8) | (_colorB << 16) | (_colorA << 24));
        _vertexCounter++;
        _draws[_drawCounter - 1].VertexCount++;
    }

    /// <summary>rlTexCoord2f.</summary>
    public void TexCoord(float x, float y)
    {
        _texcoordX = x;
        _texcoordY = y;
    }

    /// <summary>rlNormal3f.</summary>
    public void Normal(float x, float y, float z)
    {
        if (_transformRequired)
        {
            var nx = _transform.m0 * x + _transform.m4 * y + _transform.m8 * z;
            var ny = _transform.m1 * x + _transform.m5 * y + _transform.m9 * z;
            var nz = _transform.m2 * x + _transform.m6 * y + _transform.m10 * z;
            (x, y, z) = (nx, ny, nz);
        }
        _normalX = x;
        _normalY = y;
        _normalZ = z;
    }

    /// <summary>rlColor4ub.</summary>
    public void SetColor(byte r, byte g, byte b, byte a)
    {
        _colorR = r;
        _colorG = g;
        _colorB = b;
        _colorA = a;
    }

    /// <summary>rlColor4ub with a Yeti colour.</summary>
    public void SetColor(Color c) => SetColor(c.R, c.G, c.B, c.A);

    /// <summary>rlSetTexture: a null handle returns to the default texture.</summary>
    public void SetTexture(GpuTexture texture)
    {
        if (texture.IsNull)
        {
            if (_vertexCounter >= BufferElements * 4) Flush();
            _currentTexture = DefaultTexture;
            return;
        }
        _currentTexture = texture;
        if (_draws[_drawCounter - 1].Texture == texture) return;
        if (_draws[_drawCounter - 1].VertexCount > 0)
        {
            ref var last = ref _draws[_drawCounter - 1];
            last.VertexAlignment = Alignment(last);
            if (!CheckRenderBatchLimit(_draws[_drawCounter - 1].VertexAlignment))
            {
                _vertexCounter += _draws[_drawCounter - 1].VertexAlignment;
                _drawCounter++;
                _draws[_drawCounter - 1].Mode = _draws[_drawCounter - 2].Mode;
            }
        }
        if (_drawCounter >= MaxDrawCalls) Flush();
        _draws[_drawCounter - 1].Texture = texture;
        _draws[_drawCounter - 1].VertexCount = 0;
    }

    /// <summary>rlCheckRenderBatchLimit: flushes when <paramref name="vertexCount"/> more vertices don't fit; true if it did.</summary>
    public bool CheckRenderBatchLimit(int vertexCount)
    {
        if (_vertexCounter + vertexCount < BufferElements * 4) return false;
        var mode = _draws[_drawCounter - 1].Mode;
        var texture = _draws[_drawCounter - 1].Texture;
        Flush();
        _draws[_drawCounter - 1].Mode = mode;
        _draws[_drawCounter - 1].Texture = texture;
        return true;
    }

    private static int Alignment(in DrawCall draw) => draw.Mode switch
    {
        Lines => draw.VertexCount < 4 ? draw.VertexCount : draw.VertexCount % 4,
        Triangles => draw.VertexCount < 4 ? 1 : 4 - draw.VertexCount % 4,
        _ => 0,
    };

    // ------------------------------------------------------------------ rlgl: drawing the batch

    /// <summary>rlDrawRenderBatch: draws what is batched on the device and starts a new batch.</summary>
    public void Flush()
    {
        if (_vertexCounter > 0 && _active) Submit();
        _vertexCounter = 0;
        _currentDepth = -1.0f;
        ResetDraws();
        _extraCount = 0;
    }

    private void ResetDraws()
    {
        for (var i = 0; i < MaxDrawCalls; i++)
        {
            _draws[i].Mode = Quads;
            _draws[i].VertexCount = 0;
            _draws[i].Texture = DefaultTexture;
        }
        _drawCounter = 1;
    }

    private void Submit()
    {
        var device = Device;
        if (device == null || GpuInterop.Commands(device) is not { } cmd || _default == null) return; // no frame (a minimized window) or no device: nothing to draw on
        var program = _shader ?? _default!;
        if (!_passOpen && !_target.ExternalPass) OpenPass(device, cmd);
        cmd.SetViewport(_target.Viewport);
        cmd.SetScissor(_scissor);

        var bytes = _vertexCounter * Vertex2D.Size;
        _vertexSlice[0] = cmd.Transient(bytes, BufferUsage.Vertex, out var data);
        MemoryMarshal.AsBytes(_vertices.AsSpan(0, _vertexCounter)).CopyTo(data);
        cmd.BindVertexBuffers(0, _vertexSlice);
        cmd.BindIndexBuffer(new BufferSlice(_indices, 0, BufferElements * 6 * sizeof(uint)), IndexFormat.UInt32);
        if (UsesV2(program, cmd, out var twin, out var list))
        {
            SubmitV2(device, cmd, list, program, twin); // M23 A6d: the program's v2 twin, one draw record per draw call
            Flushes++;
            if (_target.CloseAfterFlush) ClosePass();
            return;
        }

        PushMatrices(cmd, program);
        if (_extraCount > 0)
        {
            for (var i = 0; i < _extraCount; i++) _extraBindings[i] = new TextureBinding(_extra[i].Unit, _extra[i].Texture, _extra[i].Sampler);
            cmd.BindTextures(_extraBindings.AsSpan(0, _extraCount));
        }

        if (!_pipelinesValid) BuildPipelines(device, program);
        var bound = default(GpuPipeline);
        for (int i = 0, vertexOffset = 0; i < _drawCounter; i++)
        {
            ref readonly var d = ref _draws[i];
            if (d.VertexCount > 0)
            {
                var lineQuads = d.Mode == Lines && ReferenceEquals(program, _default); // lines as triangles (M20)
                var pipeline = _pipelines[d.Mode == Lines ? 0 : d.Mode == Triangles ? 1 : 2];
                if (pipeline != bound && !lineQuads)
                {
                    cmd.BindPipeline(pipeline);
                    bound = pipeline;
                }
                _binding[0] = new TextureBinding(TextureUnits.Albedo, d.Texture.IsNull ? DefaultTexture : d.Texture);
                cmd.BindTextures(_binding);
                if (lineQuads)
                {
                    DrawLineQuads(cmd, program, vertexOffset, d.VertexCount);
                    bound = default;
                }
                else if (d.Mode is Lines or Triangles) cmd.Draw(d.VertexCount, 1, vertexOffset);
                else cmd.DrawIndexed(d.VertexCount / 4 * 6, 1, vertexOffset / 4 * 6);
                DrawCalls++;
            }
            vertexOffset += d.VertexCount + d.VertexAlignment;
        }
        Flushes++;
        if (_target.CloseAfterFlush) ClosePass();
    }

    /// <summary>
    /// Draws a lines draw call as thin triangles (<see cref="LineQuads"/>, M20): GL and Vulkan rasterize line primitives
    /// differently, triangles alike. They go up in NDC with an identity mvp; the batch's own vertices, matrices and
    /// pipeline are restored after. Only with raylib's default shader, whose position is mvp × position; a custom shader
    /// keeps the line primitive.
    /// </summary>
    private void DrawLineQuads(ICommandList cmd, GpuProgram program, int first, int count)
    {
        var needed = count / 2 * LineQuads.VerticesPerSegment;
        if (_lineQuads.Length < needed) Array.Resize(ref _lineQuads, Math.Max(needed, _lineQuads.Length * 2));
        var mvp = RlMath.Multiply(_modelview, _projection);
        var vertices = LineQuads.Expand(_vertices.AsSpan(first, count), mvp, _target.Viewport.Width, _target.Viewport.Height, _target.Cull, _lineQuads);
        if (vertices == 0) return;
        _lineSlice[0] = cmd.Transient(vertices * Vertex2D.Size, BufferUsage.Vertex, out var data);
        MemoryMarshal.AsBytes(_lineQuads.AsSpan(0, vertices)).CopyTo(data);
        cmd.BindVertexBuffers(0, _lineSlice);
        PushMatrices(cmd, program, RlMatrix.Identity);
        cmd.BindPipeline(_pipelines[1]); // triangles
        cmd.Draw(vertices, 1, 0);
        cmd.BindVertexBuffers(0, _vertexSlice);
        PushMatrices(cmd, program);
    }

    /// <summary>The uniforms rlDrawRenderBatch sets: mvp, the matrices the shader declares, colDiffuse.</summary>
    private void PushMatrices(ICommandList cmd, GpuProgram program, RlMatrix? mvpOverride = null) => cmd.PushUniforms(WriteMatrices(program, mvpOverride).Done());

    /// <summary>Writes the uniforms rlDrawRenderBatch sets into <paramref name="program"/>'s block and returns the writer (M23 A6d: a v2 record copies them from there).</summary>
    private UniformWriter WriteMatrices(GpuProgram program, RlMatrix? mvpOverride = null)
    {
        if (!_slots.TryGetValue(program.Handle, out var s))
        {
            s = new ProgramSlots(
                program.Find("mvp", UniformType.Mat4), program.Find("matProjection", UniformType.Mat4), program.Find("matView", UniformType.Mat4),
                program.Find("matModel", UniformType.Mat4), program.Find("matNormal", UniformType.Mat4), program.Find("colDiffuse", UniformType.Vec4));
            _slots[program.Handle] = s;
        }
        var w = program.Begin();
        var mvp = mvpOverride ?? RlMath.Multiply(_modelview, _projection);
        w.Set(s.Mvp, mvp.ToNumerics());
        if (s.Projection >= 0) w.Set(s.Projection, _projection.ToNumerics());
        if (s.View >= 0) w.Set(s.View, _modelview.ToNumerics());
        if (s.Model >= 0) w.Set(s.Model, _transform.ToNumerics());
        if (s.Normal >= 0) w.Set(s.Normal, RlMath.Transpose(RlMath.Invert(_transform)).ToNumerics());
        w.Set(s.ColDiffuse, new Vector4(1.0f, 1.0f, 1.0f, 1.0f));
        return w;
    }

    private void BuildPipelines(IGpuDevice device, GpuProgram program)
    {
        var formats = Formats(device, _target.Pass, out var samples);
        for (var slot = 0; slot < 3; slot++)
        {
            var primitive = slot == 0 ? Primitive.Lines : Primitive.Triangles;
            _pipelines[slot] = device.GetPipeline(new PipelineDesc(program.Handle, Layout, primitive, _blend, _target.Depth, _target.Cull, true,
                ColorMask.All, formats, samples));
        }
        _pipelinesValid = true;
    }

    /// <summary>The attachment formats and sample count of a pass (what its pipelines must declare).</summary>
    internal static TargetFormats Formats(IGpuDevice device, in RenderPassDesc pass, out int samples)
    {
        samples = 1;
        Span<TextureFormat> colors = [TextureFormat.None, TextureFormat.None, TextureFormat.None, TextureFormat.None];
        for (var i = 0; i < pass.ColorCount; i++)
        {
            var t = pass.Color(i).Texture;
            if (t.IsNull) colors[i] = device.SwapchainFormat;
            else
            {
                var d = device.Describe(t);
                colors[i] = d.Format;
                samples = d.SampleCount;
            }
        }
        var depth = TextureFormat.None;
        if (pass.IsSwapchain && pass.Depth.Texture.IsNull) depth = TextureFormat.Depth24;
        else if (!pass.Depth.Texture.IsNull)
        {
            var d = device.Describe(pass.Depth.Texture);
            depth = d.Format;
            samples = d.SampleCount;
        }
        return new TargetFormats(colors[0], colors[1], colors[2], colors[3], depth);
    }

    /// <summary>
    /// Opens the section's pass. A pass that clears (the first drawing on a surface, M19 S8) clears once: the section's
    /// later passes load what it drew.
    /// </summary>
    private void OpenPass(IGpuDevice device, ICommandList cmd)
    {
        _ = device;
        cmd.BeginRenderPass(_target.Pass);
        _passOpen = true;
        if (Clears(_target.Pass)) _target = _target with { Pass = Loading(_target.Pass) };
    }

    /// <summary>Whether a pass clears any of its attachments.</summary>
    internal static bool Clears(in RenderPassDesc pass) =>
        (pass.ColorCount > 0 && pass.Color0.Load == LoadOp.Clear) || pass.Depth.Load == LoadOp.Clear;

    /// <summary><paramref name="pass"/> with every attachment loading its contents instead of clearing them.</summary>
    internal static RenderPassDesc Loading(in RenderPassDesc pass) => pass with
    {
        Color0 = pass.Color0 with { Load = LoadOp.Load },
        Depth = pass.Depth with { Load = LoadOp.Load },
    };

    private void ClosePass()
    {
        if (!_passOpen) return;
        _passOpen = false;
        if (GpuInterop.Commands(Device) is { } cmd) cmd.EndRenderPass();
    }

    // ------------------------------------------------------------------ device

    private IGpuDevice? Device => _fixedDevice ?? (GpuInterop.HasDevice ? GpuInterop.Device : null);

    /// <summary>Creates the shader and index buffer on first use (and again after the window's device changed).</summary>
    private void EnsureDevice()
    {
        var device = Device;
        if (device == null || (ReferenceEquals(device, _device) && _default != null)) return; // no device: batched, never drawn
        _device = device;
        _slots.Clear();
        _pipelinesValid = false;
        _default = GpuProgram.Compile(device, DefaultVertex, DefaultFragment, "", DefaultProgramName, out var log)
            ?? throw new InvalidOperationException("raylib's default shader failed to compile: " + log);
        AttachDefaultTwin(device, _default);
        // The quad indices exist before any pass (M20 E1: SDL3 can't upload inside one): this batch's own for a fixed
        // device, made in the constructor; the window's, made when the device was attached.
        _indices = ReferenceEquals(device, _fixedDevice) ? _ownIndices
            : !GpuInterop.QuadIndices.IsNull ? GpuInterop.QuadIndices
            : _ownIndices = GpuInterop.CreateQuadIndices(device);
        DefaultTexture = device.White;
        Shapes = GpuInterop.ShapesTexture(device);
        _currentTexture = DefaultTexture;
        ResetDraws();
    }

    private struct DrawCall
    {
        public int Mode;
        public int VertexCount;
        public int VertexAlignment;
        public GpuTexture Texture;
    }

    private readonly record struct ProgramSlots(int Mvp, int Projection, int View, int Model, int Normal, int ColDiffuse);

    /// <summary>raylib's blend modes as device blend states (rlSetBlendMode: <c>glBlendFunc</c>, so alpha uses the RGB factors).</summary>
    public static class Blend
    {
        /// <summary>BLEND_ALPHA: glBlendFunc(SRC_ALPHA, ONE_MINUS_SRC_ALPHA), equation add.</summary>
        public static readonly BlendState Alpha = BlendState.Alpha;

        /// <summary>BLEND_ADDITIVE: glBlendFunc(SRC_ALPHA, ONE).</summary>
        public static readonly BlendState Additive = new(true, BlendFactor.SrcAlpha, BlendFactor.One, BlendOp.Add,
            BlendFactor.SrcAlpha, BlendFactor.One, BlendOp.Add);

        /// <summary>Blending off (rlDisableColorBlend).</summary>
        public static readonly BlendState None = BlendState.None;
    }
}

/// <summary>The texture and rectangle raylib's shapes sample (SetShapesTexture).</summary>
/// <param name="Texture">The texture.</param>
/// <param name="Width">Its width in pixels.</param>
/// <param name="Height">Its height in pixels.</param>
/// <param name="Rect">The (white) rectangle shapes sample, in pixels.</param>
internal readonly record struct ShapesTexture(GpuTexture Texture, int Width, int Height, Rect Rect);
