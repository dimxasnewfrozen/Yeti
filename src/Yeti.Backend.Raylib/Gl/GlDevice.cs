using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Raylib_cs;

namespace Yeti.Backend.Raylib;

/// <summary>
/// The OpenGL 3.3 device, on the context raylib (rlgl) created (docs/design/backend-abstraction.md 2.3). Commands run
/// as they are recorded; only destruction is deferred, to the end of the frame. Pipelines are state blocks applied by
/// diffing against the state the context holds (<see cref="PipelineDiff"/>). VAOs are cached by vertex layout and the
/// buffers of its per-vertex streams (one per mesh, M19 S7a), so a mesh draw binds one VAO and only per-instance
/// streams (from the transient ring, at a new offset each draw) are re-pointed. Uniforms are pushed into a per-program
/// copy and applied at the next draw with the program, member by member, only where the value changed.
/// </summary>
/// <remarks>
/// <para>
/// <b>Transition (S3–S10).</b> Until the renderers are ported, raylib and the device share the context. The device
/// starts every frame "in raylib": its first call flushes raylib's batch and snapshots the GL state raylib left
/// (<see cref="LeaveRaylib"/>), and <see cref="EnterRaylib"/> puts that state back before raylib draws again.
/// <see cref="IGpuDevice.EndFrame"/> always hands the context back. Creating the device and starting or ending a
/// frame in which it isn't used issue no GL calls, so raylib's rendering is untouched. <see cref="GlId(GpuTexture)"/>
/// and its overloads give unported raylib code the GL ids behind device handles. All of this goes away in S11.
/// </para>
/// <para>Coordinates follow GL (<see cref="GpuConventions.OpenGl"/>): viewports, scissors and clears use window
/// coordinates; texture uploads and readbacks of textures are in memory row order, the swapchain is read top-down.</para>
/// </remarks>
internal sealed unsafe class GlDevice : IGpuDevice, ICommandList
{
    private const int MaxUnits = 16;
    private const int TimerFrames = 4, MaxTimestamps = 64;

    private readonly HandlePool<GlBuffer> _buffers;
    private readonly HandlePool<GlTexture> _textures;
    private readonly HandlePool<GlProgram> _shaders;
    private readonly PipelineCache<int> _pipelines;
    private readonly Dictionary<SamplerDesc, GpuSampler> _samplerByDesc = [];
    private readonly List<uint> _samplerIds = [0];
    private readonly Dictionary<VaoKey, Vao> _vaos = [];
    private readonly HashSet<uint> _deadBuffers = [];
    private readonly List<GlProgram> _pendingPrograms = [];
    private readonly Dictionary<FboKey, uint> _fbos = [];
    private readonly TransientRing _ring;
    private readonly List<GpuBuffer> _ringBuffers = [];
    private readonly Dictionary<uint, int> _ringChunkOf = [];
    private readonly HashSet<(uint Buffer, int Offset)> _ringPending = [];
    private readonly HashSet<uint> _ringOrphaned = [];
    private readonly List<(Action<ImageData> Done, ImageData Image)> _readbacks = [];
    private readonly bool _debug;

    // State cache: what the context holds while the device is active (invalidated by LeaveRaylib).
    private PipelineDesc? _applied;
    private Vao? _vao;
    private VaoKey _vaoKey;
    private GpuPipeline _pipeline;
    private GlProgram? _program;
    private bool _pipelineCurrent;
    private readonly BufferSlice[] _vertex = new BufferSlice[VertexLayout.MaxStreams];
    private BufferSlice _index;
    private IndexFormat _indexFormat;
    private readonly uint[] _unitTexture = new uint[MaxUnits];
    private readonly uint[] _unitSampler = new uint[MaxUnits];
    private int _activeUnit = -1;

    // The pass's viewport and scissor as set (wanted), and whether the context holds them (known): a hand-back to
    // raylib leaves them unknown, and the next draw or clear applies them again.
    private RectI? _scissor;
    private bool _scissorKnown;
    private RectI _viewport;
    private (float Min, float Max) _depthRange;
    private bool _viewportKnown;

    // The current pass.
    private bool _inPass;
    private RenderPassDesc _pass;
    private uint _passFbo;
    private bool _passFboBound;
    private (int Width, int Height) _passSize;

    // Frames.
    private bool _inFrame;
    private int _width, _height;

    // Transition.
    private bool _inRaylib = true;
    private int _raylibEpoch;
    private RaylibState _raylib;
    private RaylibGlState? _declared;
    private readonly uint[] _declaredUnits = new uint[MaxUnits];

    // Timestamps.
    private uint[]? _queries;
    private readonly int[] _queryTags = new int[TimerFrames * MaxTimestamps];
    private readonly int[] _queryCount = new int[TimerFrames];
    private readonly long[] _queryFrame = new long[TimerFrames];
    private readonly GpuTimestamp[] _completed = new GpuTimestamp[MaxTimestamps];
    private int _completedCount;

    private GlDevice(in DeviceOptions options)
    {
        _debug = options.Debug;
        _buffers = new HandlePool<GlBuffer>(b => DeleteBuffer(b.Id));
        _textures = new HandlePool<GlTexture>(ReleaseTexture);
        _shaders = new HandlePool<GlProgram>(p => GlApi.DeleteProgram(p.Id));
        _pipelines = new PipelineCache<int>(d => d.Primitive switch { Primitive.Lines => GlApi.Lines, Primitive.Points => GlApi.Points, _ => GlApi.Triangles });
        _ring = new TransientRing(Math.Max(1 << 16, options.TransientRingBytes));
        Caps = new GpuCaps(
            GlApi.GetInt(GlApi.MaxTextureSize), Math.Max(1, GlApi.GetInt(GlApi.MaxSamples)), GlApi.HasTimerQueries, GlApi.HasSamplers,
            FramesInFlight: 1, DebugGroups: GlApi.PushDebugGroup != null && GlApi.PopDebugGroup != null);
        // raylib's 1x1 white texture: adopted, not owned, and no GL call.
        White = AdoptTexture(Rlgl.GetTextureIdDefault(), new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "white"), owned: false);
    }

    /// <summary>
    /// Creates the device on the current context, or returns null when the context lacks GL 3.3 entry points. Issues
    /// only queries (<c>glGetIntegerv</c>), so raylib's state is untouched.
    /// </summary>
    public static GlDevice? Create(in DeviceOptions options) => GlApi.Available ? new GlDevice(options) : null;

    /// <inheritdoc />
    public string Name => "OpenGL 3.3";

    /// <inheritdoc />
    public GpuCaps Caps { get; }

    /// <inheritdoc />
    public GpuConventions Conventions => GpuConventions.OpenGl;

    /// <inheritdoc />
    public GpuTexture White { get; }

    /// <inheritdoc />
    public TextureFormat SwapchainFormat => TextureFormat.Rgba8;

    /// <inheritdoc />
    public long Frame { get; private set; }

    /// <inheritdoc />
    public ReadOnlySpan<GpuTimestamp> CompletedTimestamps => _completed.AsSpan(0, _completedCount);

    /// <summary>
    /// The GL state raylib has right now, as the code that set raylib up declares it (M19 S7a), or null when unknown. While
    /// declared, taking the context from raylib reads nothing back from GL (a <c>glGet</c> waits for the driver to drain
    /// its queue: hundreds of microseconds once a frame's work is queued) and handing it back restores the declared
    /// state. Declare it only where raylib's state is exactly that: a 3D camera after its raylib setup, a 2D section on a
    /// surface. A Debug device still reads the state back and counts disagreements (<see cref="DeclarationMismatches"/>).
    /// </summary>
    public RaylibGlState? DeclaredRaylibState
    {
        get => _declared;
        set
        {
            _declared = value;
            Array.Clear(_declaredUnits);
            if (value is { } d)
                foreach (var (unit, texture) in d.Textures) _declaredUnits[unit] = texture;
        }
    }

    /// <summary>
    /// Declares raylib's state again after the declaring code changed it (M19 S7b: the shadow atlas moves raylib's
    /// viewport from tile to tile). While raylib has the context, the caller has made the change in GL itself; while
    /// the device has it, the change is made when the context goes back: the state the device restores then is this
    /// one (fixed-function state only: the texture units keep what the device took over).
    /// </summary>
    public void RedeclareRaylibState(in RaylibGlState state)
    {
        DeclaredRaylibState = state;
        if (!_inRaylib && _raylib.FromDeclaration) _raylib.Redeclare(state);
    }

    /// <summary>Debug devices: hand-offs where the GL state disagreed with <see cref="DeclaredRaylibState"/>.</summary>
    public int DeclarationMismatches { get; private set; }

    /// <summary>Debug devices: the first disagreement found (for the log), or null.</summary>
    public string? FirstDeclarationMismatch { get; private set; }

    /// <summary>Whether raylib owns the context right now (between <see cref="EnterRaylib"/> and the device's next call).</summary>
    public bool InRaylib => _inRaylib;

    /// <summary>How many times the device has taken the context from raylib (<see cref="LeaveRaylib"/>): each costs a state snapshot.</summary>
    public long Transitions { get; private set; }

    /// <summary>GL errors seen at transitions (Debug devices only).</summary>
    public int TransitionErrors { get; private set; }

    // ------------------------------------------------------------------ resources

    /// <inheritdoc />
    public GpuBuffer CreateBuffer(in BufferDesc desc, ReadOnlySpan<byte> initial = default)
    {
        if (initial.Length > desc.Size) throw new ArgumentException("More initial data than the buffer holds.", nameof(initial));
        using var scope = new BindingScope();
        uint id;
        GlApi.GenBuffers(1, &id);
        GlApi.BindBuffer(GlApi.ArrayBuffer, id);
        GlApi.BufferData(GlApi.ArrayBuffer, desc.Size, null, desc.Dynamic ? GlApi.DynamicDraw : GlApi.StaticDraw);
        if (!initial.IsEmpty)
            fixed (byte* p = initial) GlApi.BufferSubData(GlApi.ArrayBuffer, 0, initial.Length, p);
        return new GpuBuffer(_buffers.Add(new GlBuffer(id, desc)));
    }

    /// <inheritdoc />
    public GpuTexture CreateTexture(in TextureDesc desc)
    {
        if (desc.Width <= 0 || desc.Height <= 0) throw new ArgumentException("A texture needs a positive size.", nameof(desc));
        using var scope = new BindingScope();
        uint id;
        GlApi.GenTextures(1, &id);
        var (internalFormat, format, type) = Formats(desc.Format);
        if (desc.SampleCount > 1)
        {
            GlApi.BindTexture(GlApi.Texture2DMultisample, id);
            GlApi.TexImage2DMultisample(GlApi.Texture2DMultisample, desc.SampleCount, internalFormat, desc.Width, desc.Height, 1);
            GlApi.BindTexture(GlApi.Texture2DMultisample, 0);
        }
        else
        {
            GlApi.BindTexture(GlApi.Texture2D, id);
            var levels = Math.Max(1, desc.MipLevels);
            for (var level = 0; level < levels; level++)
                GlApi.TexImage2D(GlApi.Texture2D, level, internalFormat, Math.Max(1, desc.Width >> level), Math.Max(1, desc.Height >> level), 0, format, type, null);
            // The texture's own sampling state (used with a default sampler) is raylib's default: nearest, repeat.
            ApplySampler(DefaultSampler(desc));
            GlApi.TexParameteri(GlApi.Texture2D, GlApi.TextureMaxLevel, levels - 1);
        }
        return AdoptTexture(id, desc, owned: true, DefaultSampler(desc));
    }

    /// <summary>The sampling a new texture starts with: raylib's default (nearest, repeat; nearest mip with mipmaps), depth clamped.</summary>
    internal static SamplerDesc DefaultSampler(in TextureDesc desc)
    {
        var wrap = desc.Format.IsDepth() ? WrapMode.Clamp : WrapMode.Repeat;
        return new SamplerDesc(Filter.Nearest, Filter.Nearest, desc.MipLevels > 1 ? MipFilter.Nearest : MipFilter.None, wrap, wrap);
    }

    /// <summary>Sets the bound 2D texture's own sampling parameters.</summary>
    private static void ApplySampler(in SamplerDesc sampler)
    {
        GlApi.TexParameteri(GlApi.Texture2D, GlApi.TextureMinFilter, GlSamplers.MinFilter(sampler));
        GlApi.TexParameteri(GlApi.Texture2D, GlApi.TextureMagFilter, sampler.MagFilter == Filter.Nearest ? GlApi.Nearest : GlApi.Linear);
        GlApi.TexParameteri(GlApi.Texture2D, GlApi.TextureWrapS, GlSamplers.Wrap(sampler.WrapU));
        GlApi.TexParameteri(GlApi.Texture2D, GlApi.TextureWrapT, GlSamplers.Wrap(sampler.WrapV));
        GlApi.TexParameteri(GlApi.Texture2D, GlApi.TextureCompareMode, sampler.Compare == CompareOp.Always ? 0 : GlApi.CompareRefToTexture);
        if (sampler.Compare != CompareOp.Always) GlApi.TexParameteri(GlApi.Texture2D, GlApi.TextureCompareFunc, Compare(sampler.Compare));
    }

    /// <summary>
    /// Wraps an existing GL texture in a device handle (raylib's model textures, its default texture). An
    /// <paramref name="owned"/> texture is deleted when the handle is destroyed. <paramref name="sampler"/> records the
    /// sampling the texture already has (no GL call); null means <see cref="DefaultSampler"/>.
    /// </summary>
    public GpuTexture AdoptTexture(uint id, in TextureDesc desc, bool owned, SamplerDesc? sampler = null)
    {
        var handle = _textures.Add(new GlTexture(id, desc, owned, 0) { Sampler = sampler ?? DefaultSampler(desc) });
        _textures.Get(handle).Handle = handle;
        return new GpuTexture(handle);
    }

    /// <summary>Wraps an existing GL buffer in a device handle (raylib's mesh VBOs); deleted on destroy when <paramref name="owned"/>.</summary>
    public GpuBuffer AdoptBuffer(uint id, in BufferDesc desc, bool owned) => new(_buffers.Add(new GlBuffer(owned ? id : 0, desc) { AdoptedId = id }));

    /// <inheritdoc />
    public GpuSampler GetSampler(in SamplerDesc desc)
    {
        if (_samplerByDesc.TryGetValue(desc, out var s)) return s;
        var id = Caps.SamplerObjects ? GlSamplers.Create(desc) : 0;
        s = new GpuSampler((uint)_samplerIds.Count);
        _samplerIds.Add(id);
        _samplerByDesc.Add(desc, s);
        return s;
    }

    /// <inheritdoc />
    public ShaderResult CreateShader(in ShaderDesc desc)
    {
        var log = new StringBuilder();
        var vs = Compile(GlApi.VertexShader, desc.VertexSource, "vertex", log);
        var fs = Compile(GlApi.FragmentShader, desc.FragmentSource, "fragment", log);
        if (vs == 0 || fs == 0)
        {
            if (vs != 0) GlApi.DeleteShader(vs);
            if (fs != 0) GlApi.DeleteShader(fs);
            return new ShaderResult(default, null, $"{desc.Name ?? "shader"}: {log}");
        }
        var program = GlApi.CreateProgram();
        GlApi.AttachShader(program, vs);
        GlApi.AttachShader(program, fs);
        foreach (var name in AttributeLocations.Names)
            WithUtf8(name, p => GlApi.BindAttribLocation(program, (uint)AttributeLocations.Of(name), (byte*)p));
        GlApi.LinkProgram(program);
        GlApi.DeleteShader(vs);
        GlApi.DeleteShader(fs);
        int linked;
        GlApi.GetProgramiv(program, GlApi.LinkStatus, &linked);
        AppendLog(program, log);
        if (linked == 0)
        {
            GlApi.DeleteProgram(program);
            return new ShaderResult(default, null, $"{desc.Name ?? "shader"}: link failed: {log}");
        }

        var record = Reflect(program);
        // Samplers read their logical unit (TextureUnits): set once, after link. Needs the program bound.
        if (record.Reflection.Textures.Count > 0)
        {
            int previous;
            GlApi.GetIntegerv(GlApi.CurrentProgram, &previous);
            GlApi.UseProgram(program);
            record.SetSamplerUnits();
            GlApi.UseProgram((uint)previous);
        }
        record.SamplerEpoch = _raylibEpoch;
        record.Handle = _shaders.Add(record);
        return new ShaderResult(new GpuShader(record.Handle), record.Reflection, log.ToString());
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public GpuPipeline GetPipeline(in PipelineDesc desc)
    {
        if (!_shaders.IsValid(desc.Shader.Value)) throw new ArgumentException("The pipeline's shader is not a live handle.", nameof(desc));
        return _pipelines.Get(desc);
    }

    /// <inheritdoc />
    public TextureDesc Describe(GpuTexture texture) => _textures.Get(texture.Value).Desc;

    /// <inheritdoc />
    public ShaderReflection Reflect(GpuShader shader) => _shaders.Get(shader.Value).Reflection;

    /// <inheritdoc />
    public ICommandList? FrameCommands => _inFrame ? this : null;

    /// <inheritdoc />
    public void SetTextureSampler(GpuTexture texture, in SamplerDesc sampler)
    {
        ref var t = ref _textures.Get(texture.Value);
        if (t.Sampler == sampler) return;
        t.Sampler = sampler;
        if (t.Desc.SampleCount > 1) return; // multisampled textures aren't sampled with filters
        BindScratch(t.Id);
        ApplySampler(sampler);
        EndScratch();
    }

    /// <inheritdoc />
    public SamplerDesc TextureSampler(GpuTexture texture) => _textures.Get(texture.Value).Sampler;

    /// <inheritdoc />
    public void UploadBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data) => WriteBuffer(buffer, offset, data);

    /// <inheritdoc />
    public void UploadTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels) => WriteTexture(texture, region, pixels);

    /// <inheritdoc />
    public void UploadMipmaps(GpuTexture texture) => BuildMipmaps(texture);

    /// <inheritdoc />
    public void UploadCopy(in TextureCopy copy) => Copy(copy);

    /// <inheritdoc />
    public void Destroy(GpuBuffer buffer)
    {
        if (_buffers.Destroy(buffer.Value, Frame)) _deadBuffers.Add(buffer.Value); // its VAOs go at the end of the frame
    }

    /// <inheritdoc />
    public void Destroy(GpuTexture texture)
    {
        if (texture == White) return;
        _textures.Destroy(texture.Value, Frame);
    }

    /// <inheritdoc />
    public void Destroy(GpuShader shader)
    {
        if (_shaders.Destroy(shader.Value, Frame)) _pipelines.RemoveShader(shader, Frame);
    }

    // ------------------------------------------------------------------ transitional helpers (removed in S11)

    /// <summary>The GL texture id behind a handle, for raylib code that isn't ported yet (0 for a stale handle).</summary>
    public uint GlId(GpuTexture texture) => _textures.TryGet(texture.Value, out var t) ? t.Id : 0;

    /// <summary>
    /// The framebuffer raylib draws into (transitional, until S8 makes passes explicit): the one bound now while raylib
    /// owns the context, else the one it had when the device took it. 2D sections draw into it through the device.
    /// </summary>
    public uint RaylibFramebuffer()
    {
        if (!_inRaylib) return (uint)_raylib.DrawFramebuffer;
        int fbo;
        GlApi.GetIntegerv(GlApi.FramebufferBinding, &fbo);
        return (uint)fbo;
    }

    /// <summary>The GL buffer id behind a handle (0 for a stale handle).</summary>
    public uint GlId(GpuBuffer buffer) => _buffers.TryGet(buffer.Value, out var b) ? b.GlId : 0;

    /// <summary>The GL program id behind a handle (0 for a stale handle).</summary>
    public uint GlId(GpuShader shader) => _shaders.TryGet(shader.Value, out var p) ? p.Id : 0;

    /// <summary>
    /// A uniform's GL location in a program (-1 when it has none), for raylib calls that still need one: binding a
    /// texture to a screen shader's sampler through raylib's batch (<c>SetShaderValueTexture</c>) until S6.
    /// </summary>
    public int GlUniformLocation(GpuShader shader, string name)
    {
        if (!_shaders.TryGet(shader.Value, out var p)) return -1;
        return WithUtf8(name, n => GlApi.GetUniformLocation(p.Id, (byte*)n));
    }

    /// <summary>
    /// Applies the members set in <paramref name="block"/> to its program <b>now</b>, for raylib to draw with next
    /// (transitional, until the renderers draw on the device: S6–S8). Hands the context to raylib first, then does
    /// what raylib's <c>SetShaderValue</c> does: binds the program and issues <c>glUniform*</c> for every set member,
    /// leaving the program bound. With <paramref name="current"/> the caller has made the program current itself
    /// (raylib's <c>rlEnableShader</c>) and it isn't bound again, as rlgl's <c>rlSetUniform</c> doesn't: rebinding the
    /// current program between draws is not free of side effects on every driver. Nothing is compared, because raylib
    /// may have changed the program's uniforms since (its <c>DrawMesh</c> sets the matrices, <c>colDiffuse</c> and the
    /// material samplers); for the same reason the values are not trusted by the device's own diffing later (see
    /// <see cref="PushUniforms"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void ApplyForRaylib(UniformBlock block, bool current = false)
    {
        EnterRaylib();
        var program = _shaders.Get(block.Shader.Value);
        if (block.Data.Length < program.Reflection.BlockSize) throw new ArgumentException("The uniform block is too short for its shader.", nameof(block));
        if (!current) GlApi.UseProgram(program.Id);
        program.ApplyNow(block);
    }

    /// <summary>
    /// Sets a <c>vec4</c> uniform the way raylib would, behind the device's back: hands the context to raylib and
    /// calls rlgl's <c>rlSetUniform</c> on the bound program. For the device self-test, which checks that the device
    /// doesn't trust a value raylib may have overwritten.
    /// </summary>
    public void SetUniformAsRaylib(GpuShader shader, string name, System.Numerics.Vector4 value)
    {
        EnterRaylib();
        var location = GlUniformLocation(shader, name);
        if (location < 0) return;
        Rlgl.EnableShader(GlId(shader));
        Rlgl.SetUniform(location, &value, (int)ShaderUniformDataType.Vec4, 1);
    }

    /// <summary>
    /// Hands the context back to raylib before raylib draws: restores the state snapshotted by
    /// <see cref="LeaveRaylib"/> (program, VAO, buffers, framebuffer, viewport, scissor, blend, depth, culling, colour
    /// mask, the texture units and samplers the device touched, pixel alignment). Nothing to do when raylib already
    /// owns it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void EnterRaylib()
    {
        if (_inRaylib) return;
        FlushPendingUniforms(); // raylib may draw with these programs next: it must find the values the device was given
        CheckErrors();
        _raylib.Restore(_unitSampler);
        _inRaylib = true;
    }

    /// <summary>Whether a render pass is open (between <see cref="BeginRenderPass"/> and <see cref="EndRenderPass"/>).</summary>
    public bool InPass => _inPass;

    /// <summary>
    /// Transitional (S7a, removed in S11): makes a transient slice's bytes reach its GL buffer now, for raylib-era code
    /// that binds the ring's buffer itself (<see cref="GlId(GpuBuffer)"/> at <see cref="BufferSlice.Offset"/>) instead
    /// of drawing through the device, while raylib owns the context. It leaves <c>GL_ARRAY_BUFFER</c> bound to the
    /// ring's buffer instead of saving and restoring it: that binding isn't VAO state, rlgl binds a buffer before each
    /// use, and the caller binds this one next anyway. A save would cost <c>glGet</c> round trips on every instanced
    /// draw. With the device active it would also be stale in the device's state cache, hence raylib-only.
    /// </summary>
    public void FlushTransientForRaylib(BufferSlice slice)
    {
        if (!_inRaylib) throw new InvalidOperationException("FlushTransientForRaylib while the device owns the context.");
        FlushRing(slice);
    }

    /// <summary>
    /// Transitional (S7a, removed in S11): <c>glDrawElements[Instanced]</c> with <paramref name="format"/> indices from
    /// the bound element buffer, for raylib-era draws of meshes with 32-bit indices (rlgl only draws 16-bit ones). The
    /// caller has set everything else up through rlgl, so raylib must own the context.
    /// </summary>
    public void DrawElementsForRaylib(int count, IndexFormat format, int instances = 1)
    {
        if (!_inRaylib) throw new InvalidOperationException("DrawElementsForRaylib while the device owns the context.");
        GlApi.DrawElementsInstancedBaseVertex(GlApi.Triangles, count, format == IndexFormat.UInt16 ? GlApi.UnsignedShort : GlApi.UnsignedInt, 0, instances, 0);
    }

    /// <summary>
    /// Transitional (the device self-test, S7a): the current value of a <c>float</c>-based uniform of a GL program
    /// (<c>glGetUniformfv</c>), <paramref name="count"/> floats (16 for a <c>mat4</c>). Empty when the location is -1.
    /// </summary>
    public float[] ReadUniform(uint program, int location, int count)
    {
        var values = new float[Math.Max(count, 16)];
        if (location < 0 || GlApi.GetUniformfv == null) return [];
        fixed (float* v = values) GlApi.GetUniformfv(program, location, v);
        return values[..count];
    }

    /// <summary>
    /// Takes the context from raylib: flushes raylib's batch (<c>rlDrawRenderBatchActive</c>), snapshots the GL state
    /// raylib left and invalidates the device's state cache. Every device command calls this itself when needed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void LeaveRaylib()
    {
        if (!_inRaylib) return;
        Transitions++;
        Rlgl.DrawRenderBatchActive();
        if (_declared is { } declared)
        {
            if (_debug) Verify(declared, RaylibState.Capture());
            _raylib = RaylibState.Declared(declared, _declaredUnits);
        }
        else _raylib = RaylibState.Capture();
        CheckErrors();
        _applied = null;
        _pipelineCurrent = false;
        _vao = null;
        _activeUnit = -1;
        Array.Fill(_unitTexture, uint.MaxValue);
        Array.Fill(_unitSampler, uint.MaxValue);
        _scissorKnown = false;
        _viewportKnown = false;
        _passFboBound = false;
        // raylib may have set uniforms (DrawMesh: matrices, colDiffuse, material samplers) of any program it drew with,
        // so nothing the device applied before is trusted any more: a new epoch.
        _raylibEpoch++;
        _inRaylib = false;
    }

    /// <summary>Debug: compares a declaration with the state read back from GL (only what raylib relies on).</summary>
    private void Verify(in RaylibGlState declared, in RaylibState actual)
    {
        var expected = RaylibState.Declared(declared, _declaredUnits);
        if (expected.Differs(actual) is not { } difference) return;
        DeclarationMismatches++;
        FirstDeclarationMismatch ??= difference;
    }

    // ------------------------------------------------------------------ frames

    /// <inheritdoc />
    public ICommandList? BeginFrame(int width, int height)
    {
        if (_inFrame) throw new InvalidOperationException("BeginFrame twice without EndFrame.");
        if (width <= 0 || height <= 0) return null;
        _inFrame = true;
        _width = width;
        _height = height;
        return this; // no GL call: raylib keeps the context until the device is used
    }

    /// <inheritdoc />
    public void EndFrame(ICommandList commands)
    {
        if (!_inFrame || !ReferenceEquals(commands, this)) throw new InvalidOperationException("EndFrame without a matching BeginFrame.");
        if (_inPass) throw new InvalidOperationException("EndFrame inside a render pass.");
        EnterRaylib();
        foreach (var (done, image) in _readbacks) done(image);
        _readbacks.Clear();
        CollectTimestamps();
        _ringPending.Clear();
        _ringOrphaned.Clear();
        if (_ring.Reset())
        {
            foreach (var b in _ringBuffers) _buffers.Destroy(b.Value, Frame);
            _ringBuffers.Clear();
            _ringChunkOf.Clear();
        }
        DeleteDeadVaos();
        _buffers.Collect(Frame);
        _textures.Collect(Frame);
        _shaders.Collect(Frame);
        _pipelines.Collect(Frame);
        _inFrame = false;
        Frame++;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        EnterRaylib();
        foreach (var (_, vao) in _vaos)
        {
            var id = vao.Id;
            GlApi.DeleteVertexArrays(1, &id);
        }
        _vaos.Clear();
        foreach (var (_, fbo) in _fbos)
        {
            var id = fbo;
            GlApi.DeleteFramebuffers(1, &id);
        }
        _fbos.Clear();
        for (var i = 1; i < _samplerIds.Count; i++)
        {
            var id = _samplerIds[i];
            if (id != 0) GlApi.DeleteSamplers(1, &id);
        }
        _samplerIds.RemoveRange(1, _samplerIds.Count - 1);
        _samplerByDesc.Clear();
        if (_queries != null)
            fixed (uint* q = _queries) GlApi.DeleteQueries(_queries.Length, q);
        _queries = null;
        _pipelines.Clear();
        _shaders.Clear();
        _textures.Clear();
        _buffers.Clear();
    }

    // ------------------------------------------------------------------ ICommandList: uploads

    /// <inheritdoc />
    public void UpdateBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data) => WriteBuffer(buffer, offset, data);

    /// <inheritdoc />
    public void UpdateTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels) => WriteTexture(texture, region, pixels);

    /// <inheritdoc />
    public void GenerateMipmaps(GpuTexture texture) => BuildMipmaps(texture);

    /// <inheritdoc />
    public void CopyTexture(in TextureCopy copy) => Copy(copy);

    // Writes and copies are transparent: they restore every binding they change, so they neither take the context from
    // raylib (no batch flush, no state snapshot) nor disturb the device's own state cache. They run the same way inside
    // and outside a frame: the GL backend has no copy queue.

    private void WriteBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        ref var b = ref _buffers.Get(buffer.Value);
        if (offset < 0 || offset + data.Length > b.Desc.Size) throw new ArgumentOutOfRangeException(nameof(offset), "The write runs past the buffer.");
        if (data.IsEmpty) return;
        // No save and restore (a glGet stalls on the driver): GL_ARRAY_BUFFER isn't VAO state, and both raylib and the
        // device bind a buffer before each use.
        GlApi.BindBuffer(GlApi.ArrayBuffer, b.GlId);
        fixed (byte* p = data) GlApi.BufferSubData(GlApi.ArrayBuffer, offset, data.Length, p);
    }

    private void WriteTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        ref var t = ref _textures.Get(texture.Value);
        var (_, format, type) = Formats(t.Desc.Format);
        if (pixels.Length < region.Width * region.Height * t.Desc.Format.BytesPerPixel())
            throw new ArgumentException("Fewer pixels than the region holds.", nameof(pixels));
        BindScratch(t.Id);
        GlApi.PixelStorei(GlApi.UnpackAlignment, 1); // left at 1: rlgl sets it itself before its own uploads
        fixed (byte* p = pixels)
            GlApi.TexSubImage2D(GlApi.Texture2D, region.MipLevel, region.X, region.Y, region.Width, region.Height, format, type, p);
        EndScratch();
    }

    private void BuildMipmaps(GpuTexture texture)
    {
        ref var t = ref _textures.Get(texture.Value);
        if (t.Desc.MipLevels <= 1) throw new InvalidOperationException("GenerateMipmaps on a texture created with one mip level.");
        BindScratch(t.Id);
        GlApi.GenerateMipmap(GlApi.Texture2D);
        EndScratch();
    }

    private void Copy(in TextureCopy copy)
    {
        var source = _textures.Get(copy.Source.Value);
        var destination = _textures.Get(copy.Destination.Value);
        var depth = source.Desc.Format.IsDepth();
        using var scope = KnownFramebuffers();
        // Both framebuffers first: creating one binds GL_FRAMEBUFFER, which would replace a read binding made before.
        var read = SingleFbo(copy.Source, source.Desc);
        var draw = SingleFbo(copy.Destination, destination.Desc);
        GlApi.BindFramebuffer(GlApi.ReadFramebuffer, read);
        GlApi.BindFramebuffer(GlApi.DrawFramebuffer, draw);
        var r = copy.Region;
        GlApi.BlitFramebuffer(r.X, r.Y, r.X + r.Width, r.Y + r.Height, r.X, r.Y, r.X + r.Width, r.Y + r.Height,
            depth ? GlApi.DepthBufferBit : GlApi.ColorBufferBit, GlApi.Nearest);
    }

    /// <summary>
    /// Transitional (S4, removed in S11): the GL framebuffer with <paramref name="color"/> (or none) and
    /// <paramref name="depth"/> (or none) attached, for raylib's <c>BeginTextureMode</c> on targets the device owns. It
    /// is the one a render pass on the same attachments uses, and is deleted with either texture.
    /// </summary>
    public uint GlFramebuffer(GpuTexture color, GpuTexture depth)
    {
        var key = new FboKey(color.Value, 0, 0, 0, depth.Value);
        if (_fbos.TryGetValue(key, out var fbo)) return fbo;
        using var scope = KnownFramebuffers();
        _fbos.Add(key, fbo = CreateFbo(key));
        return fbo;
    }

    /// <inheritdoc />
    public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data)
    {
        var (chunk, offset) = _ring.Allocate(bytes, usage == BufferUsage.Uniform ? 256 : 16);
        data = _ring.Chunk(chunk).AsSpan(offset, bytes);
        while (_ringBuffers.Count <= chunk)
        {
            var size = _ring.Chunk(_ringBuffers.Count).Length;
            var buffer = CreateBuffer(new BufferDesc(size, BufferUsage.Vertex | BufferUsage.Index | BufferUsage.Uniform, true, "transient"));
            _ringChunkOf[buffer.Value] = _ringBuffers.Count;
            _ringBuffers.Add(buffer);
        }
        var handle = _ringBuffers[chunk];
        _ringPending.Add((handle.Value, offset));
        return new BufferSlice(handle, offset, bytes);
    }

    // ------------------------------------------------------------------ ICommandList: passes

    /// <inheritdoc />
    public void BeginRenderPass(in RenderPassDesc pass)
    {
        if (_inPass) throw new InvalidOperationException("BeginRenderPass inside a render pass.");
        Activate();
        _pass = pass;
        _inPass = true;
        if (pass.IsSwapchain)
        {
            _passFbo = 0;
            _passSize = (_width, _height);
        }
        else
        {
            var key = new FboKey(pass);
            if (!_fbos.TryGetValue(key, out _passFbo)) _fbos.Add(key, _passFbo = CreateFbo(key));
            var sizeFrom = pass.ColorCount > 0 ? pass.Color0.Texture : pass.Depth.Texture;
            var d = _textures.Get(sizeFrom.Value).Desc;
            _passSize = (d.Width, d.Height);
        }
        // Bind it even when the context holds a pass's framebuffer already: back-to-back device passes (the post chain,
        // M19 S8) follow each other with no hand-off to raylib in between to reset this.
        _passFboBound = false;
        BindPassFbo();
        // SDL3 semantics: each pass starts with the whole target as viewport and no scissor.
        SetViewport(new RectI(0, 0, _passSize.Width, _passSize.Height));
        SetScissor(null);
        for (var i = 0; i < pass.ColorCount; i++)
        {
            var c = pass.Color(i);
            if (c.Load == LoadOp.Clear) ClearColorBuffer(pass.IsSwapchain ? 0 : i, c.ClearColor);
        }
        var hasDepth = !pass.Depth.Texture.IsNull || pass.IsSwapchain;
        if (hasDepth && pass.Depth.Load == LoadOp.Clear) ClearDepthBuffer(pass.Depth.ClearDepth);
        _pipeline = default;
        _program = null;
        _pipelineCurrent = false;
    }

    /// <inheritdoc />
    public void EndRenderPass()
    {
        if (!_inPass) throw new InvalidOperationException("EndRenderPass outside a render pass.");
        for (var i = 0; i < _pass.ColorCount; i++)
        {
            var c = _pass.Color(i);
            if (c.Store != StoreOp.Resolve || c.Resolve.IsNull) continue;
            var target = _textures.Get(c.Resolve.Value);
            var resolve = SingleFbo(c.Resolve, target.Desc); // before binding: creating it rebinds GL_FRAMEBUFFER
            GlApi.BindFramebuffer(GlApi.ReadFramebuffer, _passFbo);
            GlApi.ReadBuffer(GlApi.ColorAttachment0 + i);
            GlApi.BindFramebuffer(GlApi.DrawFramebuffer, resolve);
            GlApi.BlitFramebuffer(0, 0, _passSize.Width, _passSize.Height, 0, 0, target.Desc.Width, target.Desc.Height, GlApi.ColorBufferBit, GlApi.Nearest);
            _passFboBound = false;
        }
        _inPass = false;
        _pipeline = default;
        _program = null;
    }

    /// <inheritdoc />
    public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1)
    {
        Activate();
        if (_viewportKnown && _viewport == viewport && _depthRange == (minDepth, maxDepth)) return;
        _viewport = viewport;
        _depthRange = (minDepth, maxDepth);
        _viewportKnown = false;
        ApplyPassRects();
    }

    /// <inheritdoc />
    public void SetScissor(in RectI? scissor)
    {
        Activate();
        if (_scissorKnown && _scissor == scissor) return;
        _scissor = scissor;
        _scissorKnown = false;
        ApplyPassRects();
    }

    /// <summary>Puts the pass's viewport and scissor into the context where it doesn't hold them (after a hand-back to raylib).</summary>
    private void ApplyPassRects()
    {
        if (!_viewportKnown)
        {
            GlApi.ViewportFn(_viewport.X, _viewport.Y, _viewport.Width, _viewport.Height);
            GlApi.DepthRange(_depthRange.Min, _depthRange.Max);
            _viewportKnown = true;
        }
        if (!_scissorKnown)
        {
            ApplyScissor(_scissor);
            _scissorKnown = true;
        }
    }

    /// <inheritdoc />
    public void ClearRect(in RectI rect, Color? color, float? depth)
    {
        RequirePass("ClearRect");
        Activate();
        BindPassFbo();
        ApplyScissor(rect);
        if (color is { } c)
            for (var i = 0; i < _pass.ColorCount; i++) ClearColorBuffer(_pass.IsSwapchain ? 0 : i, c);
        if (depth is { } d) ClearDepthBuffer(d);
        _scissorKnown = false; // back to the pass's own scissor
        ApplyPassRects();
    }

    // ------------------------------------------------------------------ ICommandList: bindings and draws

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindPipeline(GpuPipeline pipeline)
    {
        RequirePass("BindPipeline");
        Activate();
        var (desc, _) = _pipelines.Get(pipeline);
        _pipeline = pipeline;
        _program = _shaders.Get(desc.Shader.Value);
        Apply(desc);
        _pipelineCurrent = true;
    }

    /// <inheritdoc />
    public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers)
    {
        for (var i = 0; i < buffers.Length; i++) _vertex[firstSlot + i] = buffers[i];
    }

    /// <inheritdoc />
    public void BindIndexBuffer(BufferSlice buffer, IndexFormat format)
    {
        _index = buffer;
        _indexFormat = format;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindTextures(ReadOnlySpan<TextureBinding> textures)
    {
        Activate();
        foreach (var t in textures)
        {
            if ((uint)t.Unit >= MaxUnits) throw new ArgumentOutOfRangeException(nameof(textures), $"Texture unit {t.Unit} is past {MaxUnits - 1}.");
            var id = t.Texture.IsNull ? 0 : _textures.Get(t.Texture.Value).Id;
            var sampler = t.Sampler.IsNull ? 0 : _samplerIds[(int)t.Sampler.Value];
            if (_unitTexture[t.Unit] != id)
            {
                if (_raylib.CaptureUnit(t.Unit)) _activeUnit = -1;
                ActiveUnit(t.Unit);
                GlApi.BindTexture(GlApi.Texture2D, id);
                _unitTexture[t.Unit] = id;
            }
            if (_unitSampler[t.Unit] != sampler && Caps.SamplerObjects)
            {
                GlApi.BindSampler((uint)t.Unit, sampler);
                _unitSampler[t.Unit] = sampler;
            }
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void PushUniforms(UniformBlock block)
    {
        var program = _shaders.Get(block.Shader.Value);
        var members = program.Reflection.Members;
        if (block.Data.Length < program.Reflection.BlockSize) throw new ArgumentException("The uniform block is too short for its shader.", nameof(block));
        for (var i = 0; i < members.Count; i++)
        {
            if (!block.IsSet(i)) continue;
            var m = members[i];
            block.Data.Slice(m.Offset, m.Size).CopyTo(program.Wanted.AsSpan(m.Offset, m.Size));
            program.MarkPending(i);
            if (program.Listed) continue;
            program.Listed = true;
            _pendingPrograms.Add(program);
        }
    }

    /// <summary>
    /// Applies every program's pending uniforms now (each bound in turn): before raylib draws with programs the device
    /// was given values for but hasn't drawn with since. The device must own the context.
    /// </summary>
    private void FlushPendingUniforms()
    {
        if (_pendingPrograms.Count == 0) return;
        foreach (var p in _pendingPrograms)
        {
            p.Listed = false;
            if (!p.HasPending || !_shaders.IsValid(p.Handle)) continue;
            GlApi.UseProgram(p.Id);
            p.Flush(_raylibEpoch);
        }
        _pendingPrograms.Clear();
        _pipelineCurrent = false; // the bound program changed
        if (_applied is { } a) _applied = a with { Shader = default };
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
    {
        PrepareDraw(indexed: false, firstInstance);
        GlApi.DrawArraysInstanced(_pipelines.Get(_pipeline).Item, firstVertex, vertexCount, instanceCount);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
    {
        PrepareDraw(indexed: true, firstInstance);
        var size = _indexFormat == IndexFormat.UInt16 ? 2 : 4;
        GlApi.DrawElementsInstancedBaseVertex(_pipelines.Get(_pipeline).Item, indexCount,
            _indexFormat == IndexFormat.UInt16 ? GlApi.UnsignedShort : GlApi.UnsignedInt, _index.Offset + firstIndex * size, instanceCount, baseVertex);
    }

    // ------------------------------------------------------------------ ICommandList: readback, timers, labels

    /// <inheritdoc />
    public void Readback(GpuTexture source, Action<ImageData> done)
    {
        if (_inPass) throw new InvalidOperationException("Readback inside a render pass.");
        Activate();
        int width, height;
        TextureFormat format;
        if (source.IsNull)
        {
            (width, height, format) = (_width, _height, SwapchainFormat);
            GlApi.BindFramebuffer(GlApi.ReadFramebuffer, 0);
            GlApi.ReadBuffer(GlApi.BackBuffer);
        }
        else
        {
            var t = _textures.Get(source.Value);
            (width, height, format) = (t.Desc.Width, t.Desc.Height, t.Desc.Format);
            GlApi.BindFramebuffer(GlApi.ReadFramebuffer, SingleFbo(source, t.Desc));
        }
        var (_, glFormat, type) = Formats(format);
        if (format.IsDepth()) type = GlApi.Float;
        var pixels = new byte[width * height * format.BytesPerPixel()];
        GlApi.PixelStorei(GlApi.PackAlignment, 1);
        fixed (byte* p = pixels) GlApi.ReadPixels(0, 0, width, height, glFormat, type, p);
        if (source.IsNull) FlipRows(pixels, width * format.BytesPerPixel(), height); // the window's row 0 is its bottom
        _passFboBound = false;
        // GL reads synchronously here; the contract is asynchronous, so the result is delivered at EndFrame.
        _readbacks.Add((done, new ImageData(width, height, format, pixels)));
    }

    /// <inheritdoc />
    public void Timestamp(int query)
    {
        if (!Caps.TimestampQueries) return;
        // Transparent like uploads (M19 S9): glQueryCounter depends on no bound state, so the context stays where it
        // is; only what raylib still has batched must be submitted first, so it lands before the mark.
        if (_inRaylib) Rlgl.DrawRenderBatchActive();
        if (_queries == null)
        {
            _queries = new uint[TimerFrames * MaxTimestamps];
            fixed (uint* q = _queries) GlApi.GenQueries(_queries.Length, q);
            Array.Fill(_queryFrame, -1);
        }
        var slot = (int)(Frame % TimerFrames);
        if (_queryFrame[slot] != Frame)
        {
            _queryFrame[slot] = Frame;
            _queryCount[slot] = 0;
        }
        var n = _queryCount[slot];
        if (n >= MaxTimestamps) return;
        var index = slot * MaxTimestamps + n;
        GlApi.QueryCounter(_queries[index], GlApi.Timestamp);
        _queryTags[index] = query;
        _queryCount[slot] = n + 1;
    }

    /// <inheritdoc />
    public void PushDebugGroup(string name)
    {
        if (!Caps.DebugGroups) return;
        Activate();
        WithUtf8(name, p => GlApi.PushDebugGroup(GlApi.DebugSourceApplication, 0, -1, (byte*)p));
    }

    /// <inheritdoc />
    public void PopDebugGroup()
    {
        if (!Caps.DebugGroups) return;
        Activate();
        GlApi.PopDebugGroup();
    }

    // ------------------------------------------------------------------ internals

    /// <summary>
    /// A texture unit nothing samples from (past the logical units 0..15), for binding a texture to change it without
    /// disturbing the bindings raylib or the device rely on, and without reading them back.
    /// </summary>
    private const int ScratchUnit = 31;

    private void BindScratch(uint texture)
    {
        GlApi.ActiveTexture(GlApi.Texture0 + ScratchUnit);
        GlApi.BindTexture(GlApi.Texture2D, texture);
    }

    /// <summary>Unbinds the scratch unit and makes unit 0 active (rlgl's resting state; the device's cache follows).</summary>
    private void EndScratch()
    {
        GlApi.BindTexture(GlApi.Texture2D, 0);
        GlApi.ActiveTexture(GlApi.Texture0);
        if (!_inRaylib) _activeUnit = 0;
    }

    /// <summary>
    /// A framebuffer scope that puts back the bindings and scissor the context is known to hold (the device's pass, or
    /// the declared raylib state) without reading them, else one that reads them back.
    /// </summary>
    private FramebufferScope KnownFramebuffers()
    {
        if (!_inRaylib && _inPass) return new FramebufferScope(_passFbo, _scissorKnown ? _scissor : null, _scissorKnown);
        if (_inRaylib && _declared is { } d) return new FramebufferScope(d.Framebuffer, d.Scissor, true);
        return new FramebufferScope();
    }

    private void Activate()
    {
        if (_inRaylib) LeaveRaylib();
    }

    private void RequirePass(string what)
    {
        if (!_inPass) throw new InvalidOperationException($"{what} outside a render pass.");
    }

    private void BindPassFbo()
    {
        if (_passFboBound) return;
        GlApi.BindFramebuffer(GlApi.Framebuffer, _passFbo);
        _passFboBound = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void Apply(in PipelineDesc desc)
    {
        var changes = PipelineDiff.Compute(_applied, desc);
        if ((changes & PipelineChanges.Program) != 0) GlApi.UseProgram(_shaders.Get(desc.Shader.Value).Id);
        // The VAO depends on the bound buffers too: PrepareDraw picks it.
        if ((changes & PipelineChanges.BlendEnable) != 0) Toggle(GlApi.Blend, desc.Blend.Enabled);
        if ((changes & PipelineChanges.BlendFunction) != 0)
        {
            var b = desc.Blend;
            GlApi.BlendFuncSeparate(Factor(b.SrcRgb), Factor(b.DstRgb), Factor(b.SrcAlpha), Factor(b.DstAlpha));
            GlApi.BlendEquationSeparate(Op(b.OpRgb), Op(b.OpAlpha));
        }
        if ((changes & PipelineChanges.DepthTest) != 0) Toggle(GlApi.DepthTest, desc.Depth.Test);
        if ((changes & PipelineChanges.DepthWrite) != 0) GlApi.DepthMask(desc.Depth.Write ? (byte)1 : (byte)0);
        if ((changes & PipelineChanges.DepthCompare) != 0) GlApi.DepthFuncFn(Compare(desc.Depth.Compare));
        if ((changes & PipelineChanges.CullEnable) != 0) Toggle(GlApi.CullFaceCap, desc.Cull != CullMode.None);
        if ((changes & PipelineChanges.CullFace) != 0 && desc.Cull != CullMode.None) GlApi.CullFace(desc.Cull == CullMode.Front ? GlApi.Front : GlApi.Back);
        if ((changes & PipelineChanges.FrontFace) != 0) GlApi.FrontFace(desc.FrontCcw ? GlApi.Ccw : GlApi.Cw);
        if ((changes & PipelineChanges.ColorWrite) != 0)
        {
            var m = desc.ColorWrite;
            GlApi.ColorMask(Bit(m, ColorMask.R), Bit(m, ColorMask.G), Bit(m, ColorMask.B), Bit(m, ColorMask.A));
        }
        _applied = PipelineDiff.Merge(_applied, desc, changes);
        AppliedCount++;
        AppliedChanges |= changes;
    }

    /// <summary>Pipelines applied (for tests and stats).</summary>
    internal int AppliedCount { get; private set; }

    /// <summary>Every state group touched so far (for tests and stats).</summary>
    internal PipelineChanges AppliedChanges { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void PrepareDraw(bool indexed, int firstInstance)
    {
        RequirePass(indexed ? "DrawIndexed" : "Draw");
        if (!_pipelines.IsValid(_pipeline)) throw new InvalidOperationException("A draw with no pipeline bound in this pass.");
        Activate();
        BindPassFbo();
        var desc = _pipelines.Get(_pipeline).Desc;
        if (!_pipelineCurrent)
        {
            Apply(desc);
            _pipelineCurrent = true;
        }
        ApplyPassRects();
        var streams = desc.Layout.Streams;
        var key = new VaoKey(desc.Layout, _vertex, streams);
        if (_vao == null || !_vaoKey.Equals(key))
        {
            if (!_vaos.TryGetValue(key, out var found)) _vaos.Add(key, found = CreateVao(desc.Layout));
            GlApi.BindVertexArray(found.Id);
            _vao = found;
            _vaoKey = key;
        }
        var vao = _vao;
        if (vao.Id == 0) throw new InvalidOperationException("No vertex array for the pipeline.");
        for (var s = 0; s < streams.Count; s++)
        {
            var slice = _vertex[s];
            if (slice.Buffer.IsNull) throw new InvalidOperationException($"A draw with no vertex buffer bound at slot {s}.");
            FlushRing(slice);
            var stream = streams[s];
            var offset = slice.Offset + (stream.PerInstance ? firstInstance * stream.Stride : 0);
            if (vao.Bound[s] == (slice.Buffer.Value, offset)) continue;
            GlApi.BindBuffer(GlApi.ArrayBuffer, _buffers.Get(slice.Buffer.Value).GlId);
            var attributes = stream.Attributes;
            for (var i = 0; i < attributes.Count; i++) // indexed: no enumerator allocation per draw
            {
                var a = attributes[i];
                var (size, type, normalized) = Attribute(a.Format);
                GlApi.VertexAttribPointer((uint)a.Location, size, type, normalized ? (byte)1 : (byte)0, stream.Stride, offset + a.Offset);
            }
            vao.Bound[s] = (slice.Buffer.Value, offset);
        }
        if (indexed)
        {
            if (_index.Buffer.IsNull) throw new InvalidOperationException("DrawIndexed with no index buffer bound.");
            FlushRing(_index);
            var id = _buffers.Get(_index.Buffer.Value).GlId;
            if (vao.Index != id)
            {
                GlApi.BindBuffer(GlApi.ElementArrayBuffer, id); // VAO state: only the device's VAO is bound here
                vao.Index = id;
            }
        }
        if (_program is { } program)
        {
            if (program.SamplerEpoch != _raylibEpoch) // raylib may have pointed a sampler elsewhere (DrawMesh, its batch)
            {
                program.SetSamplerUnits();
                program.SamplerEpoch = _raylibEpoch;
            }
            program.Flush(_raylibEpoch);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void FlushRing(BufferSlice slice)
    {
        if (!_ringPending.Remove((slice.Buffer.Value, slice.Offset))) return;
        var chunk = _ringChunkOf[slice.Buffer.Value];
        var id = _buffers.Get(slice.Buffer.Value).GlId;
        GlApi.BindBuffer(GlApi.ArrayBuffer, id);
        var data = _ring.Chunk(chunk);
        if (_ringOrphaned.Add(slice.Buffer.Value))
            GlApi.BufferData(GlApi.ArrayBuffer, data.Length, null, GlApi.StreamDraw); // fresh storage each frame: no wait on the GPU
        fixed (byte* p = &data[slice.Offset]) GlApi.BufferSubData(GlApi.ArrayBuffer, slice.Offset, slice.Size, p);
    }

    /// <summary>Deletes the VAOs over buffers destroyed since the last frame (raylib owns the context: VAO 0 isn't touched).</summary>
    private void DeleteDeadVaos()
    {
        if (_deadBuffers.Count == 0) return;
        List<VaoKey>? dead = null;
        foreach (var (key, _) in _vaos)
            if (key.UsesAny(_deadBuffers)) (dead ??= []).Add(key);
        if (dead != null)
            foreach (var key in dead)
            {
                _vaos.Remove(key, out var vao);
                var id = vao!.Id;
                GlApi.DeleteVertexArrays(1, &id);
                if (ReferenceEquals(_vao, vao)) _vao = null;
            }
        _deadBuffers.Clear();
    }

    private Vao CreateVao(VertexLayout layout)
    {
        uint id;
        GlApi.GenVertexArrays(1, &id);
        GlApi.BindVertexArray(id);
        foreach (var stream in layout.Streams)
            foreach (var a in stream.Attributes)
            {
                GlApi.EnableVertexAttribArray((uint)a.Location);
                GlApi.VertexAttribDivisor((uint)a.Location, stream.PerInstance ? 1u : 0u);
            }
        return new Vao(id, layout.Streams.Count);
    }

    private uint CreateFbo(in FboKey key)
    {
        uint fbo;
        GlApi.GenFramebuffers(1, &fbo);
        GlApi.BindFramebuffer(GlApi.Framebuffer, fbo);
        var drawBuffers = stackalloc int[4];
        var count = 0;
        for (var i = 0; i < 4; i++)
        {
            var handle = key.Color(i);
            if (handle == 0) continue;
            var t = _textures.Get(handle);
            GlApi.FramebufferTexture2D(GlApi.Framebuffer, GlApi.ColorAttachment0 + i, t.Desc.SampleCount > 1 ? GlApi.Texture2DMultisample : GlApi.Texture2D, t.Id, 0);
            drawBuffers[count++] = GlApi.ColorAttachment0 + i;
        }
        if (key.Depth != 0)
        {
            var t = _textures.Get(key.Depth);
            GlApi.FramebufferTexture2D(GlApi.Framebuffer, GlApi.DepthAttachment, t.Desc.SampleCount > 1 ? GlApi.Texture2DMultisample : GlApi.Texture2D, t.Id, 0);
        }
        if (count == 0)
        {
            var none = GlApi.ColorAttachmentNone;
            GlApi.DrawBuffers(1, &none);
            GlApi.ReadBuffer(GlApi.ColorAttachmentNone);
        }
        else GlApi.DrawBuffers(count, drawBuffers);
        var status = GlApi.CheckFramebufferStatus(GlApi.Framebuffer);
        _passFboBound = false;
        if (status != GlApi.FramebufferComplete)
        {
            GlApi.DeleteFramebuffers(1, &fbo);
            throw new InvalidOperationException($"Render pass attachments are incomplete (GL status 0x{status:X}).");
        }
        return fbo;
    }

    /// <summary>A framebuffer with only <paramref name="texture"/> attached (for copies, resolves and readbacks).</summary>
    private uint SingleFbo(GpuTexture texture, in TextureDesc desc)
    {
        var key = desc.Format.IsDepth() ? new FboKey(0, 0, 0, 0, texture.Value) : new FboKey(texture.Value, 0, 0, 0, 0);
        if (!_fbos.TryGetValue(key, out var fbo)) _fbos.Add(key, fbo = CreateFbo(key));
        return fbo;
    }

    private void ReleaseTexture(GlTexture t)
    {
        List<FboKey>? dead = null;
        foreach (var (key, _) in _fbos)
            if (key.Contains(t.Handle)) (dead ??= []).Add(key);
        if (dead != null)
            foreach (var key in dead)
            {
                var id = _fbos[key];
                GlApi.DeleteFramebuffers(1, &id);
                _fbos.Remove(key);
            }
        if (!t.Owned) return;
        var tex = t.Id;
        GlApi.DeleteTextures(1, &tex);
    }

    private static void DeleteBuffer(uint id)
    {
        if (id != 0) GlApi.DeleteBuffers(1, &id);
    }

    private void ActiveUnit(int unit)
    {
        if (_activeUnit == unit) return;
        GlApi.ActiveTexture(GlApi.Texture0 + unit);
        _activeUnit = unit;
    }

    private static void ApplyScissor(in RectI? scissor)
    {
        if (scissor is { } s)
        {
            GlApi.Enable(GlApi.ScissorTest);
            GlApi.Scissor(s.X, s.Y, s.Width, s.Height);
        }
        else GlApi.Disable(GlApi.ScissorTest);
    }

    private void ClearColorBuffer(int drawBuffer, Color color)
    {
        if (_applied is { } a && a.ColorWrite != ColorMask.All) _applied = a with { ColorWrite = ColorMask.All };
        _pipelineCurrent = false; // the next draw re-applies its colour mask if it differs
        GlApi.ColorMask(1, 1, 1, 1);
        var value = stackalloc float[4] { color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f };
        GlApi.ClearBufferfv(GlApi.ColorBuffer, drawBuffer, value);
    }

    private void ClearDepthBuffer(float depth)
    {
        if (_applied is { } a && !a.Depth.Write) _applied = a with { Depth = a.Depth with { Write = true } };
        _pipelineCurrent = false;
        GlApi.DepthMask(1);
        GlApi.ClearBufferfv(GlApi.DepthBuffer, 0, &depth);
    }

    private void CollectTimestamps()
    {
        if (_queries == null) return;
        // The oldest slot of the ring was recorded TimerFrames-1 frames ago: read it if the GPU is done, else drop it.
        var slot = (int)((Frame + 1) % TimerFrames);
        var n = _queryCount[slot];
        if (_queryFrame[slot] < 0 || n == 0) return;
        int available;
        GlApi.GetQueryObjectiv(_queries[slot * MaxTimestamps + n - 1], GlApi.QueryResultAvailable, &available);
        if (available == 0) return;
        for (var i = 0; i < n; i++)
        {
            ulong time;
            GlApi.GetQueryObjectui64v(_queries[slot * MaxTimestamps + i], GlApi.QueryResult, &time);
            _completed[i] = new GpuTimestamp(_queryFrame[slot], _queryTags[slot * MaxTimestamps + i], time);
        }
        _completedCount = n; // reused: no allocation per frame
        _queryCount[slot] = 0;
    }

    private void CheckErrors()
    {
        if (!_debug) return;
        while (GlApi.GetError() != 0) TransitionErrors++;
    }

    private static uint Compile(int stage, string source, string name, StringBuilder log)
    {
        var shader = GlApi.CreateShader(stage);
        var bytes = Encoding.UTF8.GetBytes(source + "\0");
        fixed (byte* p = bytes)
        {
            var ptr = p;
            GlApi.ShaderSource(shader, 1, &ptr, null);
        }
        GlApi.CompileShader(shader);
        int ok;
        GlApi.GetShaderiv(shader, GlApi.CompileStatus, &ok);
        if (ok != 0) return shader;
        int length;
        GlApi.GetShaderiv(shader, GlApi.InfoLogLength, &length);
        var text = new byte[Math.Max(1, length)];
        fixed (byte* t = text) GlApi.GetShaderInfoLog(shader, text.Length, &length, t);
        log.Append(name).Append(" stage: ").Append(Encoding.UTF8.GetString(text, 0, Math.Max(0, length)));
        GlApi.DeleteShader(shader);
        return 0;
    }

    private static void AppendLog(uint program, StringBuilder log)
    {
        int length;
        GlApi.GetProgramiv(program, GlApi.InfoLogLength, &length);
        if (length <= 1) return;
        var text = new byte[length];
        fixed (byte* t = text) GlApi.GetProgramInfoLog(program, length, &length, t);
        log.Append(Encoding.UTF8.GetString(text, 0, Math.Max(0, length)).TrimEnd('\0'));
    }

    /// <summary>Reads a linked program's uniforms and inputs (<c>glGetActiveUniform</c>/<c>glGetActiveAttrib</c>).</summary>
    private static GlProgram Reflect(uint program)
    {
        var uniforms = new List<(string, UniformType, int)>();
        var glTypes = new List<int>();
        var samplers = new List<(string, int)>();
        var name = stackalloc byte[256];
        int count;
        GlApi.GetProgramiv(program, GlApi.ActiveUniforms, &count);
        for (var i = 0; i < count; i++)
        {
            int length, size, type;
            GlApi.GetActiveUniform(program, (uint)i, 256, &length, &size, &type, name);
            var text = Encoding.UTF8.GetString(name, length);
            if (text.EndsWith("[0]", StringComparison.Ordinal)) text = text[..^3];
            if (text.StartsWith("gl_", StringComparison.Ordinal)) continue;
            if (UniformTypeOf(type) is { } t)
            {
                uniforms.Add((text, t, size));
                glTypes.Add(type);
            }
            else samplers.Add((text, size)); // samplers (and anything else not settable as a value)
        }
        var inputs = new List<VertexInput>();
        GlApi.GetProgramiv(program, GlApi.ActiveAttributes, &count);
        for (var i = 0; i < count; i++)
        {
            int length, size, type;
            GlApi.GetActiveAttrib(program, (uint)i, 256, &length, &size, &type, name);
            var text = Encoding.UTF8.GetString(name, length);
            if (text.StartsWith("gl_", StringComparison.Ordinal)) continue;
            inputs.Add(new VertexInput(text, GlApi.GetAttribLocation(program, name)));
        }
        var reflection = ShaderReflection.Build(uniforms, samplers, inputs);
        var locations = new int[reflection.Members.Count];
        for (var i = 0; i < locations.Length; i++)
            locations[i] = WithUtf8(reflection.Members[i].Name, p => GlApi.GetUniformLocation(program, (byte*)p));
        return new GlProgram(program, reflection, locations);
    }

    private static UniformType? UniformTypeOf(int glType) => glType switch
    {
        GlApi.Float => UniformType.Float,
        GlApi.FloatVec2 => UniformType.Vec2,
        GlApi.FloatVec3 => UniformType.Vec3,
        GlApi.FloatVec4 => UniformType.Vec4,
        GlApi.IntType or GlApi.Bool => UniformType.Int,
        GlApi.IntVec2 or GlApi.BoolVec2 => UniformType.IVec2,
        GlApi.IntVec3 or GlApi.BoolVec3 => UniformType.IVec3,
        GlApi.IntVec4 or GlApi.BoolVec4 => UniformType.IVec4,
        GlApi.FloatMat3 => UniformType.Mat3,
        GlApi.FloatMat4 => UniformType.Mat4,
        _ => null,
    };

    private static T WithUtf8<T>(string text, Func<nint, T> use) where T : unmanaged
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* p = bytes) return use((nint)p);
    }

    private static void WithUtf8(string text, Action<nint> use)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* p = bytes) use((nint)p);
    }

    private static void FlipRows(byte[] pixels, int rowBytes, int rows)
    {
        var temp = new byte[rowBytes];
        for (var top = 0; top < rows / 2; top++)
        {
            var bottom = rows - 1 - top;
            Buffer.BlockCopy(pixels, top * rowBytes, temp, 0, rowBytes);
            Buffer.BlockCopy(pixels, bottom * rowBytes, pixels, top * rowBytes, rowBytes);
            Buffer.BlockCopy(temp, 0, pixels, bottom * rowBytes, rowBytes);
        }
    }

    private static void Toggle(int cap, bool on)
    {
        if (on) GlApi.Enable(cap);
        else GlApi.Disable(cap);
    }

    private static byte Bit(ColorMask mask, ColorMask bit) => (mask & bit) != 0 ? (byte)1 : (byte)0;

    /// <summary>The GL internal format, pixel format and type of a texture format.</summary>
    internal static (int Internal, int Format, int Type) Formats(TextureFormat format) => format switch
    {
        TextureFormat.Rgba8 => (GlApi.Rgba8, GlApi.Rgba, GlApi.UnsignedByte),
        TextureFormat.Rgba16F => (GlApi.Rgba16F, GlApi.Rgba, GlApi.HalfFloat),
        TextureFormat.Rgba32F => (GlApi.Rgba32F, GlApi.Rgba, GlApi.Float),
        TextureFormat.R32F => (GlApi.R32F, GlApi.Red, GlApi.Float),
        TextureFormat.R8 => (GlApi.R8, GlApi.Red, GlApi.UnsignedByte),
        TextureFormat.Depth24 => (GlApi.DepthComponent24, GlApi.DepthComponent, GlApi.UnsignedInt),
        TextureFormat.Depth32F => (GlApi.DepthComponent32F, GlApi.DepthComponent, GlApi.Float),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Not a texture format."),
    };

    /// <summary>The GL compare function.</summary>
    internal static int Compare(CompareOp op) => op switch
    {
        CompareOp.Never => GlApi.Never,
        CompareOp.Less => GlApi.Less,
        CompareOp.LessEqual => GlApi.LEqual,
        CompareOp.Equal => GlApi.Equal,
        CompareOp.Greater => GlApi.Greater,
        CompareOp.GreaterEqual => GlApi.GEqual,
        _ => GlApi.Always,
    };

    private static int Factor(BlendFactor f) => f switch
    {
        BlendFactor.Zero => GlApi.Zero,
        BlendFactor.One => GlApi.One,
        BlendFactor.SrcColor => GlApi.SrcColor,
        BlendFactor.OneMinusSrcColor => GlApi.OneMinusSrcColor,
        BlendFactor.SrcAlpha => GlApi.SrcAlpha,
        BlendFactor.OneMinusSrcAlpha => GlApi.OneMinusSrcAlpha,
        BlendFactor.DstColor => GlApi.DstColor,
        BlendFactor.OneMinusDstColor => GlApi.OneMinusDstColor,
        BlendFactor.DstAlpha => GlApi.DstAlpha,
        _ => GlApi.OneMinusDstAlpha,
    };

    private static int Op(BlendOp op) => op switch
    {
        BlendOp.Subtract => GlApi.FuncSubtract,
        BlendOp.ReverseSubtract => GlApi.FuncReverseSubtract,
        BlendOp.Min => GlApi.Min,
        BlendOp.Max => GlApi.Max,
        _ => GlApi.FuncAdd,
    };

    private static (int Size, int Type, bool Normalized) Attribute(VertexFormat format) => format switch
    {
        VertexFormat.Float => (1, GlApi.Float, false),
        VertexFormat.Float2 => (2, GlApi.Float, false),
        VertexFormat.Float3 => (3, GlApi.Float, false),
        VertexFormat.Float4 => (4, GlApi.Float, false),
        VertexFormat.UByte4Norm => (4, GlApi.UnsignedByte, true),
        VertexFormat.UByte4 => (4, GlApi.UnsignedByte, false),
        _ => (4, GlApi.UnsignedShort, false),
    };

    // ------------------------------------------------------------------ records

    private struct GlBuffer(uint id, BufferDesc desc)
    {
        public uint Id = id;
        public BufferDesc Desc = desc;
        public uint AdoptedId;

        public readonly uint GlId => Id != 0 ? Id : AdoptedId;
    }

    private struct GlTexture(uint id, TextureDesc desc, bool owned, uint handle)
    {
        public uint Id = id;
        public TextureDesc Desc = desc;
        public bool Owned = owned;
        public uint Handle = handle;
        public SamplerDesc Sampler;
    }

    private sealed class Vao(uint id, int streams)
    {
        public uint Id { get; } = id;
        public (uint Buffer, int Offset)[] Bound { get; } = new (uint, int)[streams];
        public uint Index { get; set; }
    }

    /// <summary>
    /// A VAO's identity: the layout and the buffers of its per-vertex streams (a mesh's). Per-instance streams aren't
    /// part of it: they come from the transient ring at a new offset each draw and are re-pointed in place.
    /// </summary>
    private readonly struct VaoKey : IEquatable<VaoKey>
    {
        private readonly VertexLayout? _layout;
        private readonly Buffers _buffers;
        private readonly int _hash;

        public VaoKey(VertexLayout layout, BufferSlice[] bound, IReadOnlyList<VertexStream> streams)
        {
            _layout = layout;
            var hash = layout.GetHashCode();
            for (var s = 0; s < streams.Count; s++)
            {
                if (streams[s].PerInstance) continue;
                _buffers[s] = bound[s].Buffer.Value;
                hash = HashCode.Combine(hash, _buffers[s]);
            }
            _hash = hash;
        }

        public bool UsesAny(HashSet<uint> buffers)
        {
            foreach (var b in _buffers)
                if (b != 0 && buffers.Contains(b)) return true;
            return false;
        }

        public bool Equals(VaoKey other)
        {
            if (_hash != other._hash || !Equals(_layout, other._layout)) return false;
            for (var i = 0; i < VertexLayout.MaxStreams; i++)
                if (_buffers[i] != other._buffers[i]) return false;
            return true;
        }

        public override bool Equals(object? obj) => obj is VaoKey other && Equals(other);

        public override int GetHashCode() => _hash;

        [InlineArray(VertexLayout.MaxStreams)]
        private struct Buffers
        {
            private uint _element;
        }
    }

    private readonly record struct FboKey(uint C0, uint C1, uint C2, uint C3, uint Depth)
    {
        public FboKey(in RenderPassDesc pass)
            : this(Slot(pass, 0), Slot(pass, 1), Slot(pass, 2), Slot(pass, 3), pass.Depth.Texture.Value)
        {
        }

        private static uint Slot(in RenderPassDesc pass, int i) => i < pass.ColorCount ? pass.Color(i).Texture.Value : 0;

        public uint Color(int i) => i switch { 0 => C0, 1 => C1, 2 => C2, _ => C3 };

        public bool Contains(uint handle) => handle != 0 && (C0 == handle || C1 == handle || C2 == handle || C3 == handle || Depth == handle);
    }

    /// <summary>A linked program: its reflection, member locations, and the wanted and applied uniform values.</summary>
    private sealed class GlProgram(uint id, ShaderReflection reflection, int[] locations)
    {
        private ulong _pending;
        private bool _pendingHigh;

        public uint Id { get; } = id;

        /// <summary>Its handle in the pool (set after it is added), to tell a destroyed program from a live one.</summary>
        public uint Handle { get; set; }

        /// <summary>Whether it is in the device's list of programs to flush before raylib draws.</summary>
        public bool Listed { get; set; }

        /// <summary>Whether members were pushed that the next draw (or a hand-back to raylib) must apply.</summary>
        public bool HasPending => _pending != 0 || _pendingHigh;
        public ShaderReflection Reflection { get; } = reflection;
        public byte[] Wanted { get; } = new byte[reflection.BlockSize];

        // GL initialises every uniform to zero at link, so an all-zero copy is exactly what the program holds.
        private readonly byte[] _applied = new byte[reflection.BlockSize];

        // The raylib epoch in which each member's applied value was set by the device. A value is trusted (and an equal
        // push skipped) only within the epoch that applied it: raylib may change uniforms of any program it draws with.
        private readonly int[] _trusted = NewTrust(reflection.Members.Count);

        /// <summary>The epoch in which the samplers were last set to their units.</summary>
        public int SamplerEpoch { get; set; }

        private static int[] NewTrust(int count)
        {
            var trust = new int[count];
            Array.Fill(trust, -1); // the all-zero copy is trusted only until raylib can have run
            return trust;
        }

        public void MarkPending(int member)
        {
            if (member < 64) _pending |= 1UL << member;
            else _pendingHigh = true;
        }

        /// <summary>Points every sampler at its logical unit (arrays at consecutive ones). The program must be current.</summary>
        private int[]? _samplerLocations;

        public void SetSamplerUnits()
        {
            Span<int> units = stackalloc int[MaxUnits];
            var textures = Reflection.Textures;
            if (_samplerLocations == null) // looked up once: this runs again after every hand-back to raylib
            {
                _samplerLocations = new int[textures.Count];
                for (var i = 0; i < textures.Count; i++)
                    _samplerLocations[i] = WithUtf8(textures[i].Name, p => GlApi.GetUniformLocation(Id, (byte*)p));
            }
            for (var i = 0; i < textures.Count; i++)
            {
                var t = textures[i];
                var location = _samplerLocations[i];
                if (location < 0) continue;
                var count = Math.Clamp(t.Count, 1, MaxUnits);
                for (var e = 0; e < count; e++) units[e] = t.Unit + e;
                fixed (int* u = units) GlApi.Uniform1iv(location, count, u);
            }
        }

        /// <summary>Issues <c>glUniform*</c> for the pending members whose value changed or isn't trusted in <paramref name="epoch"/>. The program must be current.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
        public void Flush(int epoch)
        {
            if (_pending == 0 && !_pendingHigh) return;
            var members = Reflection.Members;
            for (var i = 0; i < members.Count; i++)
            {
                if (i < 64 ? (_pending & (1UL << i)) == 0 : !_pendingHigh) continue;
                var m = members[i];
                var wanted = Wanted.AsSpan(m.Offset, m.Size);
                var applied = _applied.AsSpan(m.Offset, m.Size);
                if (_trusted[i] == epoch && wanted.SequenceEqual(applied)) continue;
                Upload(locations[i], m, wanted);
                wanted.CopyTo(applied);
                _trusted[i] = epoch;
            }
            _pending = 0;
            _pendingHigh = false;
        }

        /// <summary>
        /// Applies every member set in <paramref name="block"/> at once, unconditionally (raylib's <c>SetShaderValue</c>),
        /// and leaves the values untrusted. The program must be current.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
        public void ApplyNow(UniformBlock block)
        {
            var members = Reflection.Members;
            // Only the members set: a push usually sets a few of a lit program's dozens (S7a).
            var low = block.Dirty;
            var high = block.DirtyHigh;
            for (var i = 0; i < members.Count; i++)
            {
                if (i < 64)
                {
                    if (low == 0)
                    {
                        if (!high) break;
                        i = 63;
                        continue;
                    }
                    var next = System.Numerics.BitOperations.TrailingZeroCount(low);
                    if (next >= members.Count) break;
                    i = next;
                    low &= low - 1;
                }
                else if (!high) break;
                var m = members[i];
                var data = block.Data.Slice(m.Offset, m.Size);
                data.CopyTo(Wanted.AsSpan(m.Offset, m.Size));
                data.CopyTo(_applied.AsSpan(m.Offset, m.Size));
                Upload(locations[i], m, data);
                _trusted[i] = -1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
        private static void Upload(int location, in UniformMember m, ReadOnlySpan<byte> data)
        {
            if (location < 0) return;
            var count = m.ArrayLength;
            // std140 pads scalar and vec2/vec3 array elements to 16 bytes; glUniform*v wants them packed.
            var packed = UniformLayout.SizeOf(m.Type);
            if (count > 1 && m.Stride != packed && m.Type != UniformType.Mat3)
            {
                var bytes = packed * count;
                var buffer = bytes <= 4096 ? stackalloc byte[bytes] : new byte[bytes];
                for (var e = 0; e < count; e++) data.Slice(e * m.Stride, packed).CopyTo(buffer[(e * packed)..]);
                Call(location, m.Type, count, buffer);
            }
            else Call(location, m.Type, count, data);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
        private static void Call(int location, UniformType type, int count, ReadOnlySpan<byte> data)
        {
            fixed (byte* p = data)
            {
                switch (type)
                {
                    case UniformType.Float: GlApi.Uniform1fv(location, count, (float*)p); break;
                    case UniformType.Vec2: GlApi.Uniform2fv(location, count, (float*)p); break;
                    case UniformType.Vec3: GlApi.Uniform3fv(location, count, (float*)p); break;
                    case UniformType.Vec4: GlApi.Uniform4fv(location, count, (float*)p); break;
                    case UniformType.Int: GlApi.Uniform1iv(location, count, (int*)p); break;
                    case UniformType.IVec2: GlApi.Uniform2iv(location, count, (int*)p); break;
                    case UniformType.IVec3: GlApi.Uniform3iv(location, count, (int*)p); break;
                    case UniformType.IVec4: GlApi.Uniform4iv(location, count, (int*)p); break;
                    case UniformType.Mat4: GlApi.UniformMatrix4fv(location, count, 0, (float*)p); break;
                    case UniformType.Mat3:
                        var f = (float*)p;
                        var m3 = stackalloc float[9] { f[0], f[1], f[2], f[4], f[5], f[6], f[8], f[9], f[10] };
                        GlApi.UniformMatrix3fv(location, 1, 0, m3);
                        break;
                }
            }
        }
    }

    /// <summary>
    /// Saves and restores the bindings an upload or resource creation changes (array buffer, the active unit's 2D
    /// texture, unpack alignment), so creating resources never disturbs raylib or the device's state cache.
    /// </summary>
    private readonly ref struct BindingScope
    {
        private readonly int _arrayBuffer, _texture, _unpack;

        public BindingScope()
        {
            int a, t, u;
            GlApi.GetIntegerv(GlApi.ArrayBufferBinding, &a);
            GlApi.GetIntegerv(GlApi.TextureBinding2D, &t);
            GlApi.GetIntegerv(GlApi.UnpackAlignment, &u);
            (_arrayBuffer, _texture, _unpack) = (a, t, u);
        }

        public void Dispose()
        {
            GlApi.BindBuffer(GlApi.ArrayBuffer, (uint)_arrayBuffer);
            GlApi.BindTexture(GlApi.Texture2D, (uint)_texture);
            GlApi.PixelStorei(GlApi.UnpackAlignment, _unpack);
        }
    }

    /// <summary>
    /// Saves and restores the framebuffer bindings and the scissor test around a copy or a framebuffer creation, so
    /// they never disturb raylib or the device's pass (a blit is clipped by the scissor, so it is off meanwhile).
    /// </summary>
    private readonly ref struct FramebufferScope
    {
        private readonly int _draw, _read;
        private readonly bool _scissor;

        /// <summary>A scope over known state: <paramref name="framebuffer"/> for both bindings, <paramref name="scissor"/> (if <paramref name="known"/>).</summary>
        public FramebufferScope(uint framebuffer, RectI? scissor, bool known)
        {
            (_draw, _read) = ((int)framebuffer, (int)framebuffer);
            _scissor = known ? scissor.HasValue : GlApi.IsEnabled(GlApi.ScissorTest) != 0;
            if (_scissor) GlApi.Disable(GlApi.ScissorTest);
        }

        public FramebufferScope()
        {
            int d, r;
            GlApi.GetIntegerv(GlApi.FramebufferBinding, &d);
            GlApi.GetIntegerv(GlApi.ReadFramebufferBinding, &r);
            (_draw, _read) = (d, r);
            _scissor = GlApi.IsEnabled(GlApi.ScissorTest) != 0;
            if (_scissor) GlApi.Disable(GlApi.ScissorTest);
        }

        public void Dispose()
        {
            GlApi.BindFramebuffer(GlApi.DrawFramebuffer, (uint)_draw);
            GlApi.BindFramebuffer(GlApi.ReadFramebuffer, (uint)_read);
            if (_scissor) GlApi.Enable(GlApi.ScissorTest);
        }
    }

    /// <summary>The GL state raylib had when the device took the context, restored when it hands it back.</summary>
    private struct RaylibState
    {
        private int _program, _vao, _arrayBuffer, _drawFbo, _readFbo, _activeTexture, _pack, _unpack;
        private int _blendSrcRgb, _blendDstRgb, _blendSrcA, _blendDstA, _blendEqRgb, _blendEqA, _depthFunc, _cullFace, _frontFace;
        private bool _blend, _depthTest, _cull, _scissorTest, _depthMask;
        private ColorMaskBytes _colorMask;
        private RectI _viewport, _scissorBox;
        private int[] _units;
        private bool[] _captured;

        public readonly int DrawFramebuffer => _drawFbo;

        private bool _fromDeclaration;
        private uint[]? _declaredUnits;

        /// <summary>Whether the snapshot came from a declaration (no GL read).</summary>
        public readonly bool FromDeclaration => _fromDeclaration;

        /// <summary>Takes the framebuffer, viewport, scissor, depth test and culling of a new declaration.</summary>
        public void Redeclare(in RaylibGlState d)
        {
            _drawFbo = _readFbo = (int)d.Framebuffer;
            _depthTest = d.DepthTest;
            _cull = d.Cull != CullMode.None;
            _cullFace = d.Cull == CullMode.Front ? GlApi.Front : GlApi.Back;
            _scissorTest = d.Scissor.HasValue;
            _scissorBox = d.Scissor ?? d.Viewport;
            _viewport = d.Viewport;
        }

        /// <summary>The state a declaration describes: raylib's constants plus what the declaring code set.</summary>
        public static RaylibState Declared(in RaylibGlState d, uint[] units)
        {
            var s = new RaylibState { _units = SharedUnits, _captured = SharedCaptured, _fromDeclaration = true, _declaredUnits = units };
            Array.Clear(s._captured);
            s._drawFbo = s._readFbo = (int)d.Framebuffer;
            s._activeTexture = GlApi.Texture0;
            s._blend = true;
            (s._blendSrcRgb, s._blendDstRgb, s._blendSrcA, s._blendDstA) = (GlApi.SrcAlpha, GlApi.OneMinusSrcAlpha, GlApi.SrcAlpha, GlApi.OneMinusSrcAlpha);
            (s._blendEqRgb, s._blendEqA) = (GlApi.FuncAdd, GlApi.FuncAdd);
            s._depthTest = d.DepthTest;
            s._depthFunc = GlApi.LEqual;
            s._depthMask = true;
            s._cull = d.Cull != CullMode.None;
            s._cullFace = d.Cull == CullMode.Front ? GlApi.Front : GlApi.Back;
            s._frontFace = GlApi.Ccw;
            s._colorMask = new ColorMaskBytes { R = 1, G = 1, B = 1, A = 1 };
            s._scissorTest = d.Scissor.HasValue;
            s._scissorBox = d.Scissor ?? d.Viewport;
            s._viewport = d.Viewport;
            return s;
        }

        /// <summary>The first difference from <paramref name="actual"/> in what raylib relies on, or null.</summary>
        public readonly string? Differs(in RaylibState actual)
        {
            if (_drawFbo != actual._drawFbo) return $"framebuffer {_drawFbo} declared, {actual._drawFbo} bound";
            if (_viewport != actual._viewport) return $"viewport {_viewport} declared, {actual._viewport} set";
            if (_scissorTest != actual._scissorTest || (_scissorTest && _scissorBox != actual._scissorBox))
                return $"scissor {(_scissorTest ? _scissorBox.ToString() : "off")} declared, {(actual._scissorTest ? actual._scissorBox.ToString() : "off")} set";
            if (_depthTest != actual._depthTest) return $"depth test {_depthTest} declared";
            if (_depthMask != actual._depthMask || _depthFunc != actual._depthFunc) return "depth mask or function differs";
            if (_cull != actual._cull || (_cull && _cullFace != actual._cullFace) || _frontFace != actual._frontFace)
                return $"culling {_cull}/{_cullFace:X} declared, {actual._cull}/{actual._cullFace:X} set";
            if (_blend != actual._blend || (_blend && (_blendSrcRgb, _blendDstRgb, _blendSrcA, _blendDstA, _blendEqRgb, _blendEqA)
                != (actual._blendSrcRgb, actual._blendDstRgb, actual._blendSrcA, actual._blendDstA, actual._blendEqRgb, actual._blendEqA)))
                return "blending differs from raylib's BLEND_ALPHA";
            if (!_colorMask.Equals(actual._colorMask)) return "colour mask differs";
            return null;
        }

        public static RaylibState Capture()
        {
            var s = new RaylibState { _units = SharedUnits, _captured = SharedCaptured };
            Array.Clear(s._captured); // reused: transitions happen every frame, and only the latest snapshot is restored
            s._program = Int(GlApi.CurrentProgram);
            s._vao = Int(GlApi.VertexArrayBinding);
            s._arrayBuffer = Int(GlApi.ArrayBufferBinding);
            s._drawFbo = Int(GlApi.FramebufferBinding);
            s._readFbo = Int(GlApi.ReadFramebufferBinding);
            s._activeTexture = Int(GlApi.ActiveTextureBinding);
            s._pack = Int(GlApi.PackAlignment);
            s._unpack = Int(GlApi.UnpackAlignment);
            s._blend = GlApi.IsEnabled(GlApi.Blend) != 0;
            s._blendSrcRgb = Int(GlApi.BlendSrcRgb);
            s._blendDstRgb = Int(GlApi.BlendDstRgb);
            s._blendSrcA = Int(GlApi.BlendSrcAlpha);
            s._blendDstA = Int(GlApi.BlendDstAlpha);
            s._blendEqRgb = Int(GlApi.BlendEquationRgb);
            s._blendEqA = Int(GlApi.BlendEquationAlpha);
            s._depthTest = GlApi.IsEnabled(GlApi.DepthTest) != 0;
            s._depthFunc = Int(GlApi.DepthFunc);
            byte mask;
            GlApi.GetBooleanv(GlApi.DepthWriteMask, &mask);
            s._depthMask = mask != 0;
            s._cull = GlApi.IsEnabled(GlApi.CullFaceCap) != 0;
            s._cullFace = Int(GlApi.CullFaceMode);
            s._frontFace = Int(GlApi.FrontFaceMode);
            ColorMaskBytes color;
            GlApi.GetBooleanv(GlApi.ColorWriteMask, (byte*)&color);
            s._colorMask = color;
            s._scissorTest = GlApi.IsEnabled(GlApi.ScissorTest) != 0;
            s._viewport = Rect(GlApi.Viewport);
            s._scissorBox = Rect(GlApi.ScissorBox);
            return s;
        }

        /// <summary>Remembers raylib's binding on <paramref name="unit"/> before the device first changes it.</summary>
        public readonly bool CaptureUnit(int unit)
        {
            if (_captured == null || _captured[unit]) return false;
            if (_fromDeclaration)
            {
                _units[unit] = (int)_declaredUnits![unit]; // what the declaring code bound there, else nothing
                _captured[unit] = true;
                return false;
            }
            GlApi.ActiveTexture(GlApi.Texture0 + unit);
            _units[unit] = Int(GlApi.TextureBinding2D);
            _captured[unit] = true;
            return true; // the active unit changed: the caller resets its cache
        }

        public readonly void Restore(uint[] deviceSamplers)
        {
            for (var u = 0; u < MaxUnits; u++)
            {
                if (_captured != null && _captured[u])
                {
                    GlApi.ActiveTexture(GlApi.Texture0 + u);
                    GlApi.BindTexture(GlApi.Texture2D, (uint)_units[u]);
                }
                if (deviceSamplers[u] != uint.MaxValue && deviceSamplers[u] != 0) GlApi.BindSampler((uint)u, 0);
            }
            GlApi.ActiveTexture(_activeTexture);
            GlApi.UseProgram((uint)_program);
            GlApi.BindVertexArray((uint)_vao);
            GlApi.BindBuffer(GlApi.ArrayBuffer, (uint)_arrayBuffer);
            GlApi.BindFramebuffer(GlApi.DrawFramebuffer, (uint)_drawFbo);
            GlApi.BindFramebuffer(GlApi.ReadFramebuffer, (uint)_readFbo);
            if (!_fromDeclaration) // declared: the device leaves both at 1, and rlgl sets them before its own transfers
            {
                GlApi.PixelStorei(GlApi.PackAlignment, _pack);
                GlApi.PixelStorei(GlApi.UnpackAlignment, _unpack);
            }
            Toggle(GlApi.Blend, _blend);
            GlApi.BlendFuncSeparate(_blendSrcRgb, _blendDstRgb, _blendSrcA, _blendDstA);
            GlApi.BlendEquationSeparate(_blendEqRgb, _blendEqA);
            Toggle(GlApi.DepthTest, _depthTest);
            GlApi.DepthFuncFn(_depthFunc);
            GlApi.DepthMask(_depthMask ? (byte)1 : (byte)0);
            Toggle(GlApi.CullFaceCap, _cull);
            GlApi.CullFace(_cullFace);
            GlApi.FrontFace(_frontFace);
            GlApi.ColorMask(_colorMask.R, _colorMask.G, _colorMask.B, _colorMask.A);
            Toggle(GlApi.ScissorTest, _scissorTest);
            GlApi.Scissor(_scissorBox.X, _scissorBox.Y, _scissorBox.Width, _scissorBox.Height);
            GlApi.ViewportFn(_viewport.X, _viewport.Y, _viewport.Width, _viewport.Height);
            GlApi.DepthRange(0, 1);
        }

        // One snapshot is live at a time (the device restores the latest), on the main thread: its arrays are reused.
        private static readonly int[] SharedUnits = new int[MaxUnits];
        private static readonly bool[] SharedCaptured = new bool[MaxUnits];

        private static int Int(int name)
        {
            int v;
            GlApi.GetIntegerv(name, &v);
            return v;
        }

        private static RectI Rect(int name)
        {
            var v = stackalloc int[4];
            GlApi.GetIntegerv(name, v);
            return new RectI(v[0], v[1], v[2], v[3]);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorMaskBytes
    {
        public byte R, G, B, A;
    }
}

/// <summary>
/// The GL state raylib has at a point in the frame, declared by the code that set raylib up there (transitional, M19
/// S7a; removed in S11), so the GL device can hand the context back and forth without reading GL state back. The rest
/// is raylib's constant state: <c>BLEND_ALPHA</c> on, depth function <c>LEQUAL</c> and writes on, counter-clockwise
/// front faces, all colour channels, no program, VAO or array buffer bound, unit 0 active.
/// </summary>
/// <param name="Framebuffer">The bound framebuffer (0: the window).</param>
/// <param name="Viewport">The viewport.</param>
/// <param name="Scissor">The scissor rectangle, or null when the scissor test is off.</param>
/// <param name="DepthTest">Whether depth testing is on (raylib's 3D mode).</param>
/// <param name="Cull">Face culling: none (off), back or front.</param>
/// <param name="Textures">Textures raylib-side code has bound on logical units (unit, GL id); other units hold nothing raylib relies on.</param>
internal readonly record struct RaylibGlState(uint Framebuffer, RectI Viewport, RectI? Scissor, bool DepthTest, CullMode Cull, (int Unit, uint Texture)[] Textures);
