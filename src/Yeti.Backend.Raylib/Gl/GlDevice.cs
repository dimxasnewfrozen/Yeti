using System.Numerics;
using System.Runtime.CompilerServices;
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
/// <b>The context (S11).</b> The device owns the GL context's state: raylib draws nothing (its batch stays empty), and
/// only touches GL between frames (window resizes, presenting) or in the importers' load calls (<c>LoadModel</c>,
/// <c>GenMesh*</c>). Each frame starts by forgetting what the state cache knows (<see cref="InvalidateState"/>), and the
/// importers do the same after a raylib load, so nothing is ever read back from GL.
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
    private readonly Dictionary<FboKey, uint> _fbos = [];
    private readonly TransientRing _ring;
    private readonly List<GpuBuffer> _ringBuffers = [];
    private readonly Dictionary<uint, int> _ringChunkOf = [];
    private readonly HashSet<(uint Buffer, int Offset)> _ringPending = [];
    private readonly HashSet<uint> _ringOrphaned = [];
    private readonly List<(Action<ImageData> Done, ImageData Image)> _readbacks = [];
    private readonly bool _debug;

    // State cache: what the context holds (forgotten by InvalidateState).
    private PipelineDesc? _applied;
    private Vao? _vao;
    private VaoKey _vaoKey;

    /// <summary>
    /// The attribute locations (bit per location, 0..15) whose current generic value may not be the default: GL leaves
    /// it undefined after a draw that fed the location from an array (NVIDIA keeps the last vertex's value), and raylib's
    /// loads may set it. See <see cref="FeedUnfedInputs"/>.
    /// </summary>
    private uint _attributesDirty = AllAttributes;

    /// <summary>The 16 attribute locations every GL 3.3 context has (<c>GL_MAX_VERTEX_ATTRIBS</c> is at least 16).</summary>
    private const uint AllAttributes = 0xFFFF;
    private GpuPipeline _pipeline;
    private GlProgram? _program;
    private bool _pipelineCurrent;
    private readonly BufferSlice[] _vertex = new BufferSlice[VertexLayout.MaxStreams];
    private BufferSlice _index;
    private IndexFormat _indexFormat;
    private readonly uint[] _unitTexture = new uint[MaxUnits];
    private readonly uint[] _unitSampler = new uint[MaxUnits];
    private int _activeUnit = -1;

    // The pass's viewport and scissor as set (wanted), and whether the context holds them (known): after
    // InvalidateState they are unknown, and the next draw or clear applies them again.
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
    private GpuTexture _backColor, _backDepth, _backResolve; // the multisampled window's own back buffer (M20)
    private (int Width, int Height) _backSize;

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
            FramesInFlight: 1, DebugGroups: GlApi.PushDebugGroup != null && GlApi.PopDebugGroup != null, TimestampsPerFrame: MaxTimestamps);
        FormatSupport = GlFormatSupport.Decide(GlApi.GetInt(MajorVersion), GlApi.GetInt(MinorVersion), GlApi.ExtensionNames(), GlApi.HasCompressedUploads);
        // Read once now: a crash handler must never call into the driver.
        Description = Describe(GlApi.Text(GlApi.Renderer), GlApi.Text(GlApi.Version), GlApi.Text(GlApi.Vendor));
        // raylib's 1x1 white texture: adopted, not owned, and no GL call.
        White = AdoptTexture(Rlgl.GetTextureIdDefault(), new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "white"), owned: false);
        InvalidateState();
    }

    /// <summary>
    /// Creates the device on the current context, or returns null when the context lacks GL 3.3 entry points. Issues
    /// only queries (<c>glGetIntegerv</c>). The device is <see cref="Current"/> until it is disposed.
    /// </summary>
    public static GlDevice? Create(in DeviceOptions options) => GlApi.Available ? Current = new GlDevice(options) : null;

    /// <summary>
    /// The device on raylib's context (one per process, like the context), or null: the importers tell it when a raylib
    /// load changed GL state behind its back (<see cref="InvalidateState"/>).
    /// </summary>
    public static GlDevice? Current { get; private set; }

    /// <inheritdoc />
    public string Name => "OpenGL 3.3";

    /// <inheritdoc />
    public string Description { get; }

    /// <summary><c>OpenGL &lt;GL_VERSION&gt; (&lt;GL_RENDERER&gt;, &lt;GL_VENDOR&gt;)</c>, or the short name when the driver says nothing.</summary>
    internal static string Describe(string? renderer, string? version, string? vendor)
    {
        if (string.IsNullOrWhiteSpace(renderer) && string.IsNullOrWhiteSpace(version)) return "OpenGL 3.3";
        var details = string.Join(", ", new[] { renderer, vendor }.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()));
        return $"OpenGL {(string.IsNullOrWhiteSpace(version) ? "3.3" : version.Trim())}" + (details.Length > 0 ? $" ({details})" : "");
    }

    /// <inheritdoc />
    public Action<string>? Warning { get; set; }

    // Debug devices: the stale texture handles already reported (each once).
    private HashSet<uint>? _reportedStale;

    /// <inheritdoc />
    public GpuCaps Caps { get; }

    /// <inheritdoc />
    public GpuConventions Conventions => GpuConventions.OpenGl;

    /// <summary>The block-compressed formats this context can create (read once at creation).</summary>
    internal GlFormatSupport FormatSupport { get; }

    /// <inheritdoc />
    public bool SupportsFormat(TextureFormat format) => FormatSupport.Supports(format);

    private const int MajorVersion = 0x821B, MinorVersion = 0x821C;

    /// <inheritdoc />
    public GpuTexture White { get; }

    /// <inheritdoc />
    public TextureFormat SwapchainFormat => TextureFormat.Rgba8;

    /// <inheritdoc />
    public long Frame { get; private set; }

    /// <inheritdoc />
    public ReadOnlySpan<GpuTimestamp> CompletedTimestamps => _completed.AsSpan(0, _completedCount);

    // ------------------------------------------------------------------ resources

    /// <inheritdoc />
    public GpuBuffer CreateBuffer(in BufferDesc desc, ReadOnlySpan<byte> initial = default)
    {
        if (initial.Length > desc.Size) throw new ArgumentException("More initial data than the buffer holds.", nameof(initial));
        if ((desc.Usage & (BufferUsage.Storage | BufferUsage.Indirect)) != 0)
            throw Unsupported($"Buffer '{desc.Name}' with {desc.Usage & (BufferUsage.Storage | BufferUsage.Indirect)} usage");
        // No save and restore (a glGet stalls on the driver): GL_ARRAY_BUFFER isn't VAO state, and the device binds a
        // buffer before each use.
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
        if (TextureFormats.CompressedDescError(desc) is { } compressedError) throw new ArgumentException($"Texture '{desc.Name}': {compressedError}.", nameof(desc));
        if (!SupportsFormat(desc.Format)) throw new NotSupportedException($"Texture '{desc.Name}': this GL context doesn't support {desc.Format} (check SupportsFormat).");
        if ((desc.Usage & TextureUsage.Storage) != 0 || desc.Is3D) throw Unsupported($"Texture '{desc.Name}' with Storage usage or {desc.Depth} slices");
        uint id;
        GlApi.GenTextures(1, &id);
        var (internalFormat, format, type) = Formats(desc.Format);
        // On the scratch unit, so no unit the cache tracks changes (and nothing is read back).
        GlApi.ActiveTexture(GlApi.Texture0 + ScratchUnit);
        if (desc.SampleCount > 1)
        {
            GlApi.BindTexture(GlApi.Texture2DMultisample, id);
            GlApi.TexImage2DMultisample(GlApi.Texture2DMultisample, desc.SampleCount, internalFormat, desc.Width, desc.Height, 1);
            GlApi.BindTexture(GlApi.Texture2DMultisample, 0);
            GlApi.ActiveTexture(GlApi.Texture0);
            _activeUnit = 0;
        }
        else
        {
            GlApi.BindTexture(GlApi.Texture2D, id);
            var levels = Math.Max(1, desc.MipLevels);
            for (var level = 0; level < levels; level++)
            {
                var (w, h) = TextureFormats.LevelSize(desc.Width, desc.Height, level);
                if (desc.Format.IsBlockCompressed()) // storage only (no data): the blocks come with UploadTexture
                    GlApi.CompressedTexImage2D(GlApi.Texture2D, level, internalFormat, w, h, 0, (int)desc.Format.RegionBytes(w, h), null);
                else GlApi.TexImage2D(GlApi.Texture2D, level, internalFormat, w, h, 0, format, type, null);
            }
            // The texture's own sampling state (used with a default sampler) is raylib's default: nearest, repeat.
            ApplySampler(DefaultSampler(desc));
            GlApi.TexParameteri(GlApi.Texture2D, GlApi.TextureMaxLevel, levels - 1);
            EndScratch();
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
        // Samplers read their logical unit (TextureUnits): set once, after link. Needs the program bound, which the
        // state cache then no longer knows.
        if (record.Reflection.Textures.Count > 0)
        {
            GlApi.UseProgram(program);
            record.SetSamplerUnits();
            ForgetProgram();
        }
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

    // M22 (D-076): GL 3.3 has no compute shaders, storage buffers or textures, indirect draws or 3D textures here; its
    // GpuCaps flags are false and features fall back before calling these.

    /// <summary>The error every compute, storage and indirect call throws on GL 3.3.</summary>
    private static NotSupportedException Unsupported(string what) =>
        new($"{what}: the OpenGL 3.3 device has no compute, storage buffers or textures, indirect draws or 3D textures "
            + "(GpuCaps.Compute, StorageBuffers, IndirectDraws and Textures3D are false). Check the caps and fall back, or use the SDL3 backend.");

    /// <inheritdoc />
    public ShaderResult CreateComputeShader(in ComputeShaderDesc desc) => throw Unsupported($"CreateComputeShader '{desc.Name}'");

    /// <inheritdoc />
    public GpuComputePipeline GetComputePipeline(in ComputePipelineDesc desc) => throw Unsupported("GetComputePipeline");

    /// <inheritdoc />
    public byte[] ReadBufferForTests(GpuBuffer buffer, int offset, int size) => throw Unsupported("ReadBufferForTests");

    /// <inheritdoc />
    public void DrawIndirect(BufferSlice args, int drawCount = 1) => throw Unsupported("DrawIndirect");

    /// <inheritdoc />
    public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1) => throw Unsupported("DrawIndexedIndirect");

    /// <inheritdoc />
    public void BindStorage(ReadOnlySpan<StorageBinding> storage) => throw Unsupported("BindStorage");

    /// <inheritdoc />
    public void BeginComputePass(ReadOnlySpan<StorageBinding> writes, string? name = null) => throw Unsupported("BeginComputePass");

    /// <inheritdoc />
    public void EndComputePass() => throw Unsupported("EndComputePass");

    /// <inheritdoc />
    public void BindComputePipeline(GpuComputePipeline pipeline) => throw Unsupported("BindComputePipeline");

    /// <inheritdoc />
    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1) => throw Unsupported("Dispatch");

    /// <inheritdoc />
    public void DispatchIndirect(BufferSlice args) => throw Unsupported("DispatchIndirect");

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

    /// <summary>Whether a render pass is open (between <see cref="BeginRenderPass"/> and <see cref="EndRenderPass"/>).</summary>
    public bool InPass => _inPass;

    /// <summary>
    /// Forgets what the state cache knows about the context (bound program, VAO, textures and samplers, pipeline state,
    /// viewport, scissor and framebuffer), so the next commands set everything they rely on. Issues no GL call. The
    /// device does it at the start of each frame (raylib's window code may have changed the viewport between frames);
    /// the raylib importers do it after a load that drew on the context (<c>LoadModel</c>, <c>GenMesh*</c>).
    /// </summary>
    public void InvalidateState()
    {
        _applied = null;
        _pipelineCurrent = false;
        _vao = null;
        _attributesDirty = AllAttributes;
        _activeUnit = -1;
        Array.Fill(_unitTexture, uint.MaxValue);
        Array.Fill(_unitSampler, uint.MaxValue);
        _scissorKnown = false;
        _viewportKnown = false;
        _passFboBound = false;
    }

    /// <summary>The bound program changed outside a pipeline: the next draw binds its own again.</summary>
    private void ForgetProgram()
    {
        _pipelineCurrent = false;
        if (_applied is { } a) _applied = a with { Shader = default };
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
        InvalidateState(); // no GL call: raylib's window code may have set the viewport between frames
        if (WindowSamples > 1) EnsureBackBuffer();
        return this;
    }

    /// <summary>
    /// The window's multisample count (set by the platform; 0 or 1 = none). With MSAA the window is drawn into the
    /// device's own multisampled back buffer and resolved with a framebuffer blit, then copied to the single-sampled
    /// GLFW window (M20). The GL driver's own window downsample can't be used: NVIDIA's resolves edges gamma-correctly
    /// (the "Antialiasing - Gamma correction" driver setting, on by default, also applied to blits from the default
    /// framebuffer), while Vulkan, and the GL spec for an RGBA8 texture, average the samples as stored.
    /// </summary>
    internal int WindowSamples { get; set; }

    private void EnsureBackBuffer()
    {
        if (_backSize == (_width, _height) && !_backColor.IsNull) return;
        if (!_backColor.IsNull)
        {
            Destroy(_backColor);
            Destroy(_backDepth);
            Destroy(_backResolve);
        }
        var samples = Math.Min(WindowSamples, Caps.MaxMsaa);
        _backColor = CreateTexture(new TextureDesc(_width, _height, TextureFormat.Rgba8, TextureUsage.RenderTarget, SampleCount: samples, Name: "back buffer"));
        _backDepth = CreateTexture(new TextureDesc(_width, _height, TextureFormat.Depth24, TextureUsage.RenderTarget, SampleCount: samples, Name: "back buffer depth"));
        _backResolve = CreateTexture(new TextureDesc(_width, _height, TextureFormat.Rgba8, TextureUsage.RenderTarget | TextureUsage.Sampled, Name: "back buffer resolve"));
        _backSize = (_width, _height);
    }

    private bool OwnBackBuffer => WindowSamples > 1 && !_backColor.IsNull;

    /// <summary>The back buffer's framebuffer (colour + depth), made on first use.</summary>
    private uint BackFbo()
    {
        var key = new FboKey(_backColor.Value, 0, 0, 0, _backDepth.Value);
        if (!_fbos.TryGetValue(key, out var fbo)) _fbos.Add(key, fbo = CreateFbo(key));
        return fbo;
    }

    /// <summary>Resolves the back buffer into its single-sampled texture (a blit: the plain average of the samples). Returns its framebuffer.</summary>
    private uint ResolveBackBuffer()
    {
        GlApi.Disable(GlApi.ScissorTest); // a blit is clipped by the scissor
        _scissorKnown = false;
        var back = BackFbo();
        var resolve = SingleFbo(_backResolve, _textures.Get(_backResolve.Value).Desc); // before binding: creating it rebinds
        GlApi.BindFramebuffer(GlApi.ReadFramebuffer, back);
        GlApi.ReadBuffer(GlApi.ColorAttachment0);
        GlApi.BindFramebuffer(GlApi.DrawFramebuffer, resolve);
        GlApi.BlitFramebuffer(0, 0, _width, _height, 0, 0, _width, _height, GlApi.ColorBufferBit, GlApi.Nearest);
        _passFboBound = false;
        return resolve;
    }

    /// <inheritdoc />
    public void EndFrame(ICommandList commands)
    {
        if (!_inFrame || !ReferenceEquals(commands, this)) throw new InvalidOperationException("EndFrame without a matching BeginFrame.");
        if (_inPass) throw new InvalidOperationException("EndFrame inside a render pass.");
        if (OwnBackBuffer)
        {
            // Resolve, then copy to the (single-sampled) window, which raylib presents.
            var resolve = ResolveBackBuffer();
            GlApi.BindFramebuffer(GlApi.ReadFramebuffer, resolve);
            GlApi.ReadBuffer(GlApi.ColorAttachment0);
            GlApi.BindFramebuffer(GlApi.DrawFramebuffer, 0);
            GlApi.BlitFramebuffer(0, 0, _width, _height, 0, 0, _width, _height, GlApi.ColorBufferBit, GlApi.Nearest);
            GlApi.BindFramebuffer(GlApi.Framebuffer, 0);
        }
        CheckErrors();
        foreach (var (done, image) in _readbacks) done(image);
        _readbacks.Clear();
        CollectTimestamps();
        _ringPending.Clear();
        _ringOrphaned.Clear();
        if (_ring.Reset())
        {
            foreach (var b in _ringBuffers) Destroy(b); // through Destroy: their VAOs go too (DeleteDeadVaos, below)
            _ringBuffers.Clear();
            _ringChunkOf.Clear();
        }
        CollectDestroyed();
        _inFrame = false;
        Frame++;
    }

    /// <inheritdoc />
    /// <remarks>GL orders deletes after the commands already issued, so everything destroyed so far can go now.</remarks>
    public void CollectIdle()
    {
        if (_inFrame) throw new InvalidOperationException("CollectIdle inside a frame.");
        CollectDestroyed();
    }

    /// <summary>Deletes the destroyed buffers' VAOs and frees every object destroyed in this frame or earlier.</summary>
    private void CollectDestroyed()
    {
        DeleteDeadVaos();
        _buffers.Collect(Frame);
        _textures.Collect(Frame);
        _shaders.Collect(Frame);
        _pipelines.Collect(Frame);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (ReferenceEquals(Current, this)) Current = null;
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

    // Writes and copies keep the device's state cache true (they use the scratch unit, or rebind what a pass needs), and
    // run the same way inside and outside a frame: the GL backend has no copy queue.

    private void WriteBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        ref var b = ref _buffers.Get(buffer.Value);
        if (offset < 0 || offset + data.Length > b.Desc.Size) throw new ArgumentOutOfRangeException(nameof(offset), "The write runs past the buffer.");
        if (data.IsEmpty) return;
        // No save and restore (a glGet stalls on the driver): GL_ARRAY_BUFFER isn't VAO state, and the device binds a
        // buffer before each use.
        GlApi.BindBuffer(GlApi.ArrayBuffer, b.GlId);
        fixed (byte* p = data) GlApi.BufferSubData(GlApi.ArrayBuffer, offset, data.Length, p);
    }

    private void WriteTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        ref var t = ref _textures.Get(texture.Value);
        var (internalFormat, format, type) = Formats(t.Desc.Format);
        if (t.Desc.Format.IsBlockCompressed())
        {
            if (TextureFormats.CompressedRegionError(t.Desc, region) is { } error) throw new ArgumentException($"UpdateTexture '{t.Desc.Name}': {error}.", nameof(region));
            var bytes = (int)t.Desc.Format.RegionBytes(region.Width, region.Height);
            if (pixels.Length < bytes) throw new ArgumentException($"{pixels.Length} bytes for {region}, whose {t.Desc.Format} blocks need {bytes}.", nameof(pixels));
            BindScratch(t.Id);
            fixed (byte* p = pixels)
                GlApi.CompressedTexSubImage2D(GlApi.Texture2D, region.MipLevel, region.X, region.Y, region.Width, region.Height, internalFormat, bytes, p);
            EndScratch();
            return;
        }
        if (pixels.Length < region.Width * region.Height * t.Desc.Format.BytesPerPixel())
            throw new ArgumentException("Fewer pixels than the region holds.", nameof(pixels));
        BindScratch(t.Id);
        GlApi.PixelStorei(GlApi.UnpackAlignment, 1); // left at 1: raylib's loaders set it themselves before their uploads
        fixed (byte* p = pixels)
            GlApi.TexSubImage2D(GlApi.Texture2D, region.MipLevel, region.X, region.Y, region.Width, region.Height, format, type, p);
        EndScratch();
    }

    private void BuildMipmaps(GpuTexture texture)
    {
        ref var t = ref _textures.Get(texture.Value);
        if (t.Desc.MipLevels <= 1) throw new InvalidOperationException("GenerateMipmaps on a texture created with one mip level.");
        if (t.Desc.Format.IsBlockCompressed()) throw new InvalidOperationException($"GenerateMipmaps on '{t.Desc.Name}', a {t.Desc.Format} texture: its mips come from the file.");
        BindScratch(t.Id);
        GlApi.GenerateMipmap(GlApi.Texture2D);
        EndScratch();
    }

    private void Copy(in TextureCopy copy)
    {
        var source = _textures.Get(copy.Source.Value);
        var destination = _textures.Get(copy.Destination.Value);
        if (source.Desc.Format.IsBlockCompressed() || destination.Desc.Format.IsBlockCompressed())
            throw new InvalidOperationException("CopyTexture with a block-compressed texture: GL copies through framebuffers, which can't hold one.");
        var depth = source.Desc.Format.IsDepth();
        // A blit is clipped by the scissor: off meanwhile. Outside a pass (where copies belong) nothing needs restoring:
        // the next pass binds its own framebuffer and scissor.
        using var scope = _inPass ? new FramebufferScope(_passFbo, _scissorKnown ? _scissor : null, _scissorKnown) : new FramebufferScope(false);
        // Both framebuffers first: creating one binds GL_FRAMEBUFFER, which would replace a read binding made before.
        var read = SingleFbo(copy.Source, source.Desc);
        var draw = SingleFbo(copy.Destination, destination.Desc);
        GlApi.BindFramebuffer(GlApi.ReadFramebuffer, read);
        GlApi.BindFramebuffer(GlApi.DrawFramebuffer, draw);
        var r = copy.Region;
        GlApi.BlitFramebuffer(r.X, r.Y, r.X + r.Width, r.Y + r.Height, r.X, r.Y, r.X + r.Width, r.Y + r.Height,
            depth ? GlApi.DepthBufferBit : GlApi.ColorBufferBit, GlApi.Nearest);
        if (_inPass) return;
        _passFboBound = false;
        _scissorKnown = false;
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
        _pass = pass;
        _inPass = true;
        if (pass.IsSwapchain)
        {
            _passFbo = OwnBackBuffer ? BackFbo() : 0;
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
        // Bind it even when the context holds a pass's framebuffer already: back-to-back passes (the post chain, M19 S8)
        // may draw on different targets.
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
            // A blit is clipped by the scissor: off for the whole resolve (the next pass sets its own).
            GlApi.Disable(GlApi.ScissorTest);
            _scissorKnown = false;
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
        if (_viewportKnown && _viewport == viewport && _depthRange == (minDepth, maxDepth)) return;
        _viewport = viewport;
        _depthRange = (minDepth, maxDepth);
        _viewportKnown = false;
        ApplyPassRects();
    }

    /// <inheritdoc />
    public void SetScissor(in RectI? scissor)
    {
        if (_scissorKnown && _scissor == scissor) return;
        _scissor = scissor;
        _scissorKnown = false;
        ApplyPassRects();
    }

    /// <summary>Puts the pass's viewport and scissor into the context where it doesn't hold them (after <see cref="InvalidateState"/>).</summary>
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
        BindPassFbo();
        ApplyScissor(rect);
        if (color is { } c)
            for (var i = 0; i < _pass.ColorCount; i++) ClearColorBuffer(_pass.IsSwapchain ? 0 : i, i == 0 ? c : default); // M22 S4: the rest to zero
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
        foreach (var t in textures)
        {
            if ((uint)t.Unit >= MaxUnits) throw new ArgumentOutOfRangeException(nameof(textures), $"Texture unit {t.Unit} is past {MaxUnits - 1}.");
            var id = t.Texture.IsNull ? 0 : TextureId(t.Texture);
            var sampler = t.Sampler.IsNull ? 0 : _samplerIds[(int)t.Sampler.Value];
            if (_unitTexture[t.Unit] != id)
            {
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

    /// <summary>
    /// The GL name to bind for <paramref name="texture"/>: the device's white texture's for a destroyed or stale handle
    /// (a 2D batch or ImGui can hold one until it flushes after a texture was replaced; raylib drew a deleted id
    /// harmlessly). Debug devices report each such handle once (<see cref="Warning"/>).
    /// </summary>
    private uint TextureId(GpuTexture texture)
    {
        if (_textures.TryGet(texture.Value, out var t)) return t.Id;
        if (_debug && (_reportedStale ??= []).Add(texture.Value))
            Warning?.Invoke($"A destroyed or stale texture handle (0x{texture.Value:X8}) was bound; white is drawn instead.");
        return _textures.Get(TextureBindingPolicy.Resolve(texture, live: false, White).Value).Id;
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
            program.MarkPending(i); // applied at the program's next draw
        }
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
        int width, height;
        TextureFormat format;
        if (source.IsNull)
        {
            (width, height, format) = (_width, _height, SwapchainFormat);
            if (OwnBackBuffer)
            {
                GlApi.BindFramebuffer(GlApi.ReadFramebuffer, ResolveBackBuffer()); // rows as in the window: bottom first
                GlApi.ReadBuffer(GlApi.ColorAttachment0);
            }
            else
            {
                GlApi.BindFramebuffer(GlApi.ReadFramebuffer, 0);
                GlApi.ReadBuffer(GlApi.BackBuffer);
            }
        }
        else
        {
            var t = _textures.Get(source.Value);
            if (t.Desc.Format.IsBlockCompressed()) throw new InvalidOperationException($"Readback of '{t.Desc.Name}', a {t.Desc.Format} texture: compressed textures can't be read back.");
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
        // Transparent like uploads (M19 S9): glQueryCounter depends on no bound state.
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
        // UTF-8 on the stack with an explicit length: no allocation per group (rule 7); KHR_debug caps names anyway.
        Span<byte> utf8 = stackalloc byte[256];
        var length = Utf8Prefix(name, utf8);
        fixed (byte* p = utf8) GlApi.PushDebugGroup(GlApi.DebugSourceApplication, 0, length, p);
    }

    /// <inheritdoc />
    public void PopDebugGroup()
    {
        if (!Caps.DebugGroups) return;
        GlApi.PopDebugGroup();
    }

    // ------------------------------------------------------------------ internals

    /// <summary>
    /// A texture unit nothing samples from (past the logical units 0..15), for binding a texture to change it without
    /// disturbing the bindings the device relies on, and without reading them back.
    /// </summary>
    private const int ScratchUnit = 31;

    private void BindScratch(uint texture)
    {
        GlApi.ActiveTexture(GlApi.Texture0 + ScratchUnit);
        GlApi.BindTexture(GlApi.Texture2D, texture);
    }

    /// <summary>Unbinds the scratch unit and makes unit 0 active (the device's cache follows).</summary>
    private void EndScratch()
    {
        GlApi.BindTexture(GlApi.Texture2D, 0);
        GlApi.ActiveTexture(GlApi.Texture0);
        _activeUnit = 0;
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
        FeedUnfedInputs(vao.Fed);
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
            // Keyed on the handle, not the GL name: a destroyed buffer's name can come back for a new buffer.
            var handle = _index.Buffer.Value;
            if (vao.Index != handle)
            {
                GlApi.BindBuffer(GlApi.ElementArrayBuffer, _buffers.Get(handle).GlId); // VAO state: only the device's VAO is bound here
                vao.Index = handle;
            }
        }
        _program?.Flush();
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

    /// <summary>
    /// Gives the shader inputs this draw's layout doesn't feed (<paramref name="fed"/>: a bit per location) the same
    /// constants as the SDL3 device's defaults stream: white for <c>vertexColor</c> (raylib's <c>DrawMesh</c> default,
    /// so a mesh without colours isn't tinted) and (0,0,0,1) for any other input (GL's initial value). Without it an
    /// unfed input reads the context's current value, which is (0,0,0,1) at first (a colourless mesh drew black) and
    /// undefined after any draw that fed the location from an array. Only locations that may have changed are set.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void FeedUnfedInputs(uint fed)
    {
        var unfed = _attributesDirty & ~fed;
        while (unfed != 0)
        {
            var location = (uint)BitOperations.TrailingZeroCount(unfed);
            unfed &= unfed - 1;
            if (location == AttributeLocations.Color) GlApi.VertexAttrib4f(location, 1f, 1f, 1f, 1f);
            else GlApi.VertexAttrib4f(location, 0f, 0f, 0f, 1f);
        }
        // The fed locations' current values are undefined after the draw.
        _attributesDirty = fed;
    }

    /// <summary>Deletes the VAOs over buffers destroyed since the last frame.</summary>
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
        var fed = 0u;
        foreach (var stream in layout.Streams)
            foreach (var a in stream.Attributes)
            {
                GlApi.EnableVertexAttribArray((uint)a.Location);
                GlApi.VertexAttribDivisor((uint)a.Location, stream.PerInstance ? 1u : 0u);
                if ((uint)a.Location < 32) fed |= 1u << a.Location;
            }
        return new Vao(id, layout.Streams.Count, fed);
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

    /// <summary>Debug devices: GL errors seen at the end of frames.</summary>
    public int Errors { get; private set; }

    private void CheckErrors()
    {
        if (!_debug) return;
        while (GlApi.GetError() != 0) Errors++;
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

    /// <summary>The longest prefix of <paramref name="text"/> whose UTF-8 fits <paramref name="into"/>, cut between characters; returns its byte length.</summary>
    internal static int Utf8Prefix(string text, Span<byte> into)
    {
        var chars = text.Length;
        while (chars > 0)
        {
            if (Encoding.UTF8.TryGetBytes(text.AsSpan(0, chars), into, out var written)) return written;
            chars = Math.Min(chars - 1, into.Length);
            if (chars > 0 && char.IsLowSurrogate(text[chars])) chars--; // never split a surrogate pair
        }
        return 0;
    }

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
        TextureFormat.Rg16F => (GlApi.Rg16F, GlApi.Rg, GlApi.HalfFloat),
        TextureFormat.R8 => (GlApi.R8, GlApi.Red, GlApi.UnsignedByte),
        TextureFormat.Depth24 => (GlApi.DepthComponent24, GlApi.DepthComponent, GlApi.UnsignedInt),
        TextureFormat.Depth32F => (GlApi.DepthComponent32F, GlApi.DepthComponent, GlApi.Float),
        TextureFormat.Bc1 => (GlApi.CompressedRgbaS3tcDxt1, 0, 0),
        TextureFormat.Bc4 => (GlApi.CompressedRedRgtc1, 0, 0),
        TextureFormat.Bc5 => (GlApi.CompressedRgRgtc2, 0, 0),
        TextureFormat.Bc7 => (GlApi.CompressedRgbaBptcUnorm, 0, 0),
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

        public readonly uint GlId => Id;
    }

    private struct GlTexture(uint id, TextureDesc desc, bool owned, uint handle)
    {
        public uint Id = id;
        public TextureDesc Desc = desc;
        public bool Owned = owned;
        public uint Handle = handle;
        public SamplerDesc Sampler;
    }

    private sealed class Vao(uint id, int streams, uint fed)
    {
        public uint Id { get; } = id;
        /// <summary>The attribute locations the layout feeds (a bit per location).</summary>
        public uint Fed { get; } = fed;
        public (uint Buffer, int Offset)[] Bound { get; } = new (uint, int)[streams];
        /// <summary>The index buffer's device handle bound in the VAO (0: none yet).</summary>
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

        public ShaderReflection Reflection { get; } = reflection;
        public byte[] Wanted { get; } = new byte[reflection.BlockSize];

        // What the program holds, member by member, once the device has applied a value (the all-zero start isn't
        // trusted: a push of zeros is applied once).
        private readonly byte[] _applied = new byte[reflection.BlockSize];
        private readonly bool[] _trusted = new bool[reflection.Members.Count];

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
            if (_samplerLocations == null)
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

        /// <summary>Issues <c>glUniform*</c> for the pending members whose value changed or was never applied. The program must be current.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
        public void Flush()
        {
            if (_pending == 0 && !_pendingHigh) return;
            var members = Reflection.Members;
            for (var i = 0; i < members.Count; i++)
            {
                if (i < 64 ? (_pending & (1UL << i)) == 0 : !_pendingHigh) continue;
                var m = members[i];
                var wanted = Wanted.AsSpan(m.Offset, m.Size);
                var applied = _applied.AsSpan(m.Offset, m.Size);
                if (_trusted[i] && wanted.SequenceEqual(applied)) continue;
                Upload(locations[i], m, wanted);
                wanted.CopyTo(applied);
                _trusted[i] = true;
            }
            _pending = 0;
            _pendingHigh = false;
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
    /// Turns the scissor test off around a copy (a blit is clipped by the scissor) and, inside a pass, puts the pass's
    /// framebuffer and scissor back afterwards; outside one it restores nothing (the next pass sets its own).
    /// </summary>
    private readonly ref struct FramebufferScope
    {
        private readonly int _framebuffer;
        private readonly bool _restore, _scissor;

        /// <summary>Inside a pass: <paramref name="framebuffer"/> for both bindings, <paramref name="scissor"/> back on if it was (when <paramref name="known"/>).</summary>
        public FramebufferScope(uint framebuffer, RectI? scissor, bool known)
        {
            _framebuffer = (int)framebuffer;
            _restore = true;
            _scissor = known ? scissor.HasValue : GlApi.IsEnabled(GlApi.ScissorTest) != 0;
            if (_scissor) GlApi.Disable(GlApi.ScissorTest);
        }

        /// <summary>Outside a pass: the scissor test off, nothing restored.</summary>
        public FramebufferScope(bool restore)
        {
            _framebuffer = 0;
            _restore = restore;
            _scissor = false;
            GlApi.Disable(GlApi.ScissorTest);
        }

        public void Dispose()
        {
            if (!_restore) return;
            GlApi.BindFramebuffer(GlApi.DrawFramebuffer, (uint)_framebuffer);
            GlApi.BindFramebuffer(GlApi.ReadFramebuffer, (uint)_framebuffer);
            if (_scissor) GlApi.Enable(GlApi.ScissorTest);
        }
    }
}
