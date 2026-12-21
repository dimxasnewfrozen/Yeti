namespace Yeti.Backend;

/// <summary>What a <see cref="RecordedCommand"/> is.</summary>
internal enum RecordedKind
{
    /// <summary><see cref="IGpuDevice.BeginFrame"/>; <see cref="RecordedCommand.Rect"/> holds the size.</summary>
    BeginFrame,

    /// <summary><see cref="IGpuDevice.EndFrame"/>.</summary>
    EndFrame,

    /// <summary>A <c>Destroy</c> call (outside the command list, recorded for the stream).</summary>
    Destroy,

    /// <summary><see cref="ICommandList.UpdateBuffer"/>.</summary>
    UpdateBuffer,

    /// <summary><see cref="ICommandList.UpdateTexture"/>.</summary>
    UpdateTexture,

    /// <summary><see cref="ICommandList.GenerateMipmaps"/>.</summary>
    GenerateMipmaps,

    /// <summary><see cref="ICommandList.CopyTexture"/>.</summary>
    CopyTexture,

    /// <summary><see cref="ICommandList.Transient"/>.</summary>
    Transient,

    /// <summary><see cref="ICommandList.BeginRenderPass"/>.</summary>
    BeginPass,

    /// <summary><see cref="ICommandList.EndRenderPass"/>.</summary>
    EndPass,

    /// <summary><see cref="ICommandList.SetViewport"/>.</summary>
    Viewport,

    /// <summary><see cref="ICommandList.SetScissor"/>.</summary>
    Scissor,

    /// <summary><see cref="ICommandList.ClearRect"/>.</summary>
    ClearRect,

    /// <summary><see cref="ICommandList.BindPipeline"/>.</summary>
    BindPipeline,

    /// <summary><see cref="ICommandList.BindVertexBuffers"/>.</summary>
    BindVertexBuffers,

    /// <summary><see cref="ICommandList.BindIndexBuffer"/>.</summary>
    BindIndexBuffer,

    /// <summary><see cref="ICommandList.BindTextures"/>.</summary>
    BindTextures,

    /// <summary><see cref="ICommandList.PushUniforms"/>.</summary>
    PushUniforms,

    /// <summary><see cref="ICommandList.Draw"/>.</summary>
    Draw,

    /// <summary><see cref="ICommandList.DrawIndexed"/>.</summary>
    DrawIndexed,

    /// <summary><see cref="ICommandList.Readback"/>.</summary>
    Readback,

    /// <summary><see cref="ICommandList.Timestamp"/>.</summary>
    Timestamp,

    /// <summary><see cref="ICommandList.PushDebugGroup"/>.</summary>
    PushDebugGroup,

    /// <summary><see cref="ICommandList.PopDebugGroup"/>.</summary>
    PopDebugGroup,

    /// <summary><see cref="IGpuDevice.UploadBuffer"/> (load time, outside frames).</summary>
    UploadBuffer,

    /// <summary><see cref="IGpuDevice.UploadTexture"/> (load time, outside frames).</summary>
    UploadTexture,

    /// <summary><see cref="IGpuDevice.UploadMipmaps"/> (load time, outside frames).</summary>
    UploadMipmaps,

    /// <summary><see cref="IGpuDevice.UploadCopy"/> (load time, outside frames).</summary>
    UploadCopy,

    /// <summary><see cref="ICommandList.BeginComputePass"/>; <see cref="RecordedCommand.Storage"/> holds the writes.</summary>
    BeginComputePass,

    /// <summary><see cref="ICommandList.EndComputePass"/>.</summary>
    EndComputePass,

    /// <summary><see cref="ICommandList.BindComputePipeline"/>.</summary>
    BindComputePipeline,

    /// <summary><see cref="ICommandList.BindStorage"/>.</summary>
    BindStorage,

    /// <summary><see cref="ICommandList.Dispatch"/>; the group counts are <see cref="RecordedCommand.Counts"/>' first three.</summary>
    Dispatch,

    /// <summary><see cref="ICommandList.DispatchIndirect"/>; the arguments are <see cref="RecordedCommand.Slices"/>[0].</summary>
    DispatchIndirect,

    /// <summary><see cref="ICommandList.DrawIndirect"/>; arguments in <see cref="RecordedCommand.Slices"/>[0], the count in <see cref="RecordedCommand.Size"/>.</summary>
    DrawIndirect,

    /// <summary><see cref="ICommandList.DrawIndexedIndirect"/>.</summary>
    DrawIndexedIndirect,
}

/// <summary>One recorded call. Which fields mean something depends on <see cref="Kind"/>.</summary>
internal sealed record RecordedCommand(RecordedKind Kind, long Frame)
{
    /// <summary>The buffer, texture, pipeline or shader handle the call is about (the source of a copy).</summary>
    public uint Handle { get; init; }

    /// <summary>The destination of a copy; the resolve target of nothing else.</summary>
    public uint Handle2 { get; init; }

    /// <summary>Buffer offset, or the first slot of a vertex binding.</summary>
    public int Offset { get; init; }

    /// <summary>Bytes written or allocated.</summary>
    public int Size { get; init; }

    /// <summary>Texture region, viewport, scissor, clear rectangle, or frame size.</summary>
    public RectI Rect { get; init; }

    /// <summary>Mip level of a texture write.</summary>
    public int Mip { get; init; }

    /// <summary>FNV-1a hash of the bytes written, or of the uniform block.</summary>
    public ulong Hash { get; init; }

    /// <summary>The pass of a <see cref="RecordedKind.BeginPass"/>.</summary>
    public RenderPassDesc Pass { get; init; }

    /// <summary>The slices of a vertex or index binding.</summary>
    public BufferSlice[] Slices { get; init; } = [];

    /// <summary>The bindings of <see cref="RecordedKind.BindTextures"/>.</summary>
    public TextureBinding[] Textures { get; init; } = [];

    /// <summary>The bindings of <see cref="RecordedKind.BindStorage"/>, or a compute pass's writes.</summary>
    public StorageBinding[] Storage { get; init; } = [];

    /// <summary>The index format of an index binding.</summary>
    public IndexFormat IndexFormat { get; init; }

    /// <summary>A copy of a pushed uniform block.</summary>
    public byte[] Uniforms { get; init; } = [];

    /// <summary>The dirty mask of a pushed block (members 0..63).</summary>
    public ulong UniformMask { get; init; }

    /// <summary>Draw counts: vertices or indices, instances, first vertex or index, base vertex, first instance.</summary>
    public (int Count, int Instances, int First, int BaseVertex, int FirstInstance) Counts { get; init; }

    /// <summary>The clear colour, if any.</summary>
    public Color? ClearColor { get; init; }

    /// <summary>The clear depth, if any.</summary>
    public float? ClearDepth { get; init; }

    /// <summary>A debug label, or the kind of object destroyed.</summary>
    public string? Text { get; init; }
}

/// <summary>The SDL3-shaped rules <see cref="RecordingDevice.Validate"/> checks.</summary>
internal enum GpuRule
{
    /// <summary>
    /// An upload, copy, mipmap generation or readback inside a render pass, including a buffer created with initial data
    /// while a pass is open (checked as it is recorded).
    /// </summary>
    UploadInsidePass,

    /// <summary>A region written after something earlier in the frame read, rendered or wrote it.</summary>
    WriteAfterAccess,

    /// <summary>A texture sampled while it is an attachment of the current pass.</summary>
    SampledWhileAttachment,

    /// <summary>A draw whose pipeline's target formats or sample count differ from the pass's attachments.</summary>
    PipelineTargetMismatch,

    /// <summary>A draw, clear, viewport, scissor or binding outside a render pass.</summary>
    OutsidePass,

    /// <summary>A default, destroyed or stale handle, or a draw with nothing bound.</summary>
    InvalidHandle,

    /// <summary>A pass begun inside a pass, ended outside one, or still open at the end of the frame.</summary>
    UnbalancedPass,

    /// <summary>
    /// A load-time upload (<see cref="IGpuDevice.UploadBuffer"/> and the other <c>Upload*</c> calls) made while a frame is
    /// open: SDL3 would submit it ahead of the whole frame, so in-frame writes go through the frame's command list.
    /// </summary>
    LoadUploadInsideFrame,

    /// <summary>
    /// A block-compressed texture misused (M21 CT1): created as a render target or multisampled; mipmaps generated,
    /// copied or read back; or written with a region that isn't whole 4×4 blocks
    /// (<see cref="TextureFormats.CompressedRegionError"/>) or with fewer bytes than its blocks hold. Checked as it is
    /// recorded.
    /// </summary>
    CompressedTexture,

    /// <summary>A texture created in a format the device doesn't support (<see cref="IGpuDevice.SupportsFormat"/>; checked as it is recorded).</summary>
    UnsupportedFormat,

    /// <summary>
    /// M22: a dispatch, or a compute pipeline bound, outside a compute pass; or a compute pass begun inside a render pass
    /// (or the other way round: those are <see cref="UnbalancedPass"/> too).
    /// </summary>
    OutsideComputePass,

    /// <summary>
    /// M22: a resource used in a way its usage doesn't allow: a compute pass writing, or <see cref="ICommandList.BindStorage"/>
    /// binding, a buffer without <see cref="BufferUsage.Storage"/> or a texture without <see cref="TextureUsage.Storage"/>;
    /// indirect arguments in a buffer without <see cref="BufferUsage.Indirect"/>; a storage texture that is also
    /// <see cref="TextureUsage.Sampled"/> bound as storage in a render pass (SDL_gpu forbids both uses in graphics).
    /// </summary>
    MissingUsage,

    /// <summary>
    /// M22: a compute shader writes a storage slot the compute pass didn't declare; or a resource the pass writes is also
    /// bound read-only or sampled in it; or two writes of one kind share a slot.
    /// </summary>
    StorageConflict,

    /// <summary>
    /// M22: compute, storage, indirect draws or 3D textures used on a device whose <see cref="GpuCaps"/> says it has none
    /// (checked as it is recorded): features ask the caps first and fall back. M23 A5: also contract v2's heap used past
    /// what the portable tier can do (more heap textures in one draw than it has units, heap buffers without storage, a
    /// compute pass reading a heap buffer it doesn't write).
    /// </summary>
    UnsupportedFeature,

    /// <summary>
    /// M23 A5 (D-077): a v2 draw or dispatch names a destroyed texture or buffer in <see cref="ICommandEncoder.UseHeap"/>,
    /// so the heap index its push constants carry is stale (reported by the portable adapter as it records).
    /// </summary>
    StaleHeapIndex,
}

/// <summary>One broken rule.</summary>
/// <param name="Rule">Which rule.</param>
/// <param name="Frame">The frame.</param>
/// <param name="Command">The index of the offending call in <see cref="RecordingDevice.Commands"/> (-1 at record time).</param>
/// <param name="Message">What happened.</param>
internal readonly record struct GpuValidationError(GpuRule Rule, long Frame, int Command, string Message);

/// <summary>
/// A device that records every call instead of drawing (docs/design/backend-abstraction.md 5.1), for tests and CI
/// without a GPU. Handles, generations, deferred destruction, pipeline caching and the transient ring behave as on a
/// real device; shaders are "compiled" by reading their declarations (<see cref="GlslDeclarations"/>); readbacks return
/// zeroed pixels. <see cref="Validate"/> checks the recorded stream against the rules the SDL3 backend relies on.
/// </summary>
internal sealed class RecordingDevice : IGpuDevice, ICommandList, ITransientMemory
{
    private readonly HandlePool<BufferDesc> _buffers = new();
    private readonly HandlePool<TextureDesc> _textures = new();
    private readonly Dictionary<uint, SamplerDesc> _textureSamplers = [];
    private readonly HandlePool<ShaderReflection> _shaders = new();
    private readonly Dictionary<SamplerDesc, GpuSampler> _samplers = [];
    private readonly PipelineCache<PipelineDesc> _pipelines = new(d => d);
    private readonly HandlePool<ComputePipelineDesc> _computePipelines = new();
    private readonly Dictionary<ComputePipelineDesc, GpuComputePipeline> _computeByDesc = [];
    private readonly HashSet<uint> _ringBuffers = [];
    private readonly List<GpuBuffer> _ringChunks = [];
    private readonly TransientRing _ring;
    private readonly List<RecordedCommand> _commands = [];
    private readonly List<GpuValidationError> _recordErrors = [];
    private readonly List<(GpuTexture Texture, Action<ImageData> Done)> _readbacks = [];
    private readonly List<GpuTimestamp> _frameTimestamps = [];
    private GpuTimestamp[] _completedTimestamps = [];
    private (int Width, int Height) _frameSize;
    private bool _inFrame;
    private string? _openPass; // the open pass's name ("" unnamed), for record-time checks; null outside passes
    private bool _inCompute; // a compute pass is open (record-time checks)

    /// <summary>Creates a recording device.</summary>
    public RecordingDevice(DeviceOptions options = default)
    {
        _ring = new TransientRing(Math.Max(256, options.TransientRingBytes == 0 ? 1 << 16 : options.TransientRingBytes));
        _ring.ChunkAdded += (_, size) => AddRingChunk(size);
        AddRingChunk(_ring.Chunk(0).Length);
        White = CreateTexture(new TextureDesc(1, 1, TextureFormat.Rgba8, Name: "white"));
    }

    /// <inheritdoc />
    public string Name => "recording";

    /// <inheritdoc />
    public Action<string>? Warning { get; set; }

    /// <inheritdoc />
    public GpuCaps Caps { get; init; } = new(16384, 8, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);

    /// <inheritdoc />
    public GpuConventions Conventions { get; init; } = GpuConventions.OpenGl;

    /// <summary>
    /// The formats this device pretends not to support (<see cref="SupportsFormat"/>), to test the CPU fallbacks; empty
    /// by default (every format supported).
    /// </summary>
    public IReadOnlyCollection<TextureFormat> UnsupportedFormats { get; init; } = [];

    /// <inheritdoc />
    public bool SupportsFormat(TextureFormat format) => format != TextureFormat.None && !UnsupportedFormats.Contains(format);

    /// <inheritdoc />
    public GpuTexture White { get; }

    /// <inheritdoc />
    public TextureFormat SwapchainFormat => TextureFormat.Rgba8;

    /// <inheritdoc />
    public long Frame { get; private set; }

    /// <inheritdoc />
    public ReadOnlySpan<GpuTimestamp> CompletedTimestamps => _completedTimestamps;

    /// <summary>Everything recorded since the device was created or <see cref="Clear"/>ed.</summary>
    public IReadOnlyList<RecordedCommand> Commands => _commands;

    /// <summary>Live buffers (the transient ring's chunks included).</summary>
    public int LiveBuffers => _buffers.LiveCount;

    /// <summary>Live textures (<see cref="White"/> included).</summary>
    public int LiveTextures => _textures.LiveCount;

    /// <summary>Objects destroyed but not yet freed.</summary>
    public int PendingDestroys => _buffers.PendingCount + _textures.PendingCount + _shaders.PendingCount + _computePipelines.PendingCount;

    /// <summary>Distinct pipelines created.</summary>
    public int PipelineCount => _pipelines.Count;

    /// <summary>The transient ring.</summary>
    public TransientRing Ring => _ring;

    /// <summary>
    /// Records a broken rule found above the v1 contract (M23 A5: the portable adapter's v2 checks), at the current
    /// position, so <see cref="Validate"/> lists it with the rest.
    /// </summary>
    public void Report(GpuRule rule, string message) => _recordErrors.Add(new(rule, Frame, _commands.Count, message));

    /// <summary>Forgets the recorded commands and errors (handles and resources stay).</summary>
    public void Clear()
    {
        _commands.Clear();
        _recordErrors.Clear();
    }

    /// <inheritdoc />
    public GpuBuffer CreateBuffer(in BufferDesc desc, ReadOnlySpan<byte> initial = default)
    {
        if (initial.Length > desc.Size) throw new ArgumentException("More initial data than the buffer holds.", nameof(initial));
        // Initial data is an upload: SDL3 can't copy inside a render pass (M20 E1: create such buffers before the pass).
        if (!initial.IsEmpty && _openPass != null)
            _recordErrors.Add(new(GpuRule.UploadInsidePass, Frame, _commands.Count,
                $"CreateBuffer '{desc.Name}' with initial data inside {(_inCompute ? "compute" : "render")} pass '{_openPass}'."));
        if ((desc.Usage & BufferUsage.Storage) != 0) Feature(Caps.StorageBuffers, $"CreateBuffer '{desc.Name}' with Storage usage", "StorageBuffers");
        if ((desc.Usage & BufferUsage.Indirect) != 0) Feature(Caps.IndirectDraws, $"CreateBuffer '{desc.Name}' with Indirect usage", "IndirectDraws");
        return new GpuBuffer(_buffers.Add(desc));
    }

    /// <inheritdoc />
    public GpuTexture CreateTexture(in TextureDesc desc)
    {
        if (!SupportsFormat(desc.Format))
            _recordErrors.Add(new(GpuRule.UnsupportedFormat, Frame, _commands.Count, $"CreateTexture '{desc.Name}': this device doesn't support {desc.Format}."));
        if (TextureFormats.CompressedDescError(desc) is { } error)
            _recordErrors.Add(new(GpuRule.CompressedTexture, Frame, _commands.Count, $"CreateTexture '{desc.Name}': {error}."));
        if ((desc.Usage & TextureUsage.Storage) != 0) Feature(Caps.Compute, $"CreateTexture '{desc.Name}' with Storage usage", "Compute");
        if (desc.Is3D)
        {
            Feature(Caps.Textures3D, $"CreateTexture '{desc.Name}' with {desc.Depth} slices", "Textures3D");
            if ((desc.Usage & TextureUsage.RenderTarget) != 0 || desc.SampleCount > 1)
                _recordErrors.Add(new(GpuRule.UnsupportedFeature, Frame, _commands.Count, $"CreateTexture '{desc.Name}': a 3D texture can't be a render target or multisampled."));
        }
        return new(_textures.Add(desc));
    }

    /// <inheritdoc />
    public GpuSampler GetSampler(in SamplerDesc desc)
    {
        if (!_samplers.TryGetValue(desc, out var s)) _samplers.Add(desc, s = new GpuSampler((uint)_samplers.Count + 1));
        return s;
    }

    /// <inheritdoc />
    public ShaderResult CreateShader(in ShaderDesc desc)
    {
        if (string.IsNullOrWhiteSpace(desc.VertexSource) || string.IsNullOrWhiteSpace(desc.FragmentSource))
            return new ShaderResult(default, null, $"{desc.Name ?? "shader"}: a stage has no source.");
        var reflection = GlslDeclarations.Reflect(desc.VertexSource, desc.FragmentSource);
        return new ShaderResult(new GpuShader(_shaders.Add(reflection)), reflection, "");
    }

    /// <inheritdoc />
    public GpuPipeline GetPipeline(in PipelineDesc desc)
    {
        if (Check(_shaders.IsValid(desc.Shader.Value), "GetPipeline: the shader") && _shaders.Get(desc.Shader.Value).IsCompute)
            _recordErrors.Add(new(GpuRule.InvalidHandle, Frame, _commands.Count, "GetPipeline with a compute shader (use GetComputePipeline)."));
        return _pipelines.Get(desc);
    }

    /// <inheritdoc />
    /// <remarks>"Compiled" by reading its declarations (<see cref="GlslDeclarations.ReflectCompute"/>).</remarks>
    public ShaderResult CreateComputeShader(in ComputeShaderDesc desc)
    {
        Feature(Caps.Compute, $"CreateComputeShader '{desc.Name}'", "Compute");
        if (string.IsNullOrWhiteSpace(desc.Source)) return new ShaderResult(default, null, $"{desc.Name ?? "compute shader"}: no source.");
        var reflection = GlslDeclarations.ReflectCompute(desc.Source);
        return new ShaderResult(new GpuShader(_shaders.Add(reflection)), reflection, "");
    }

    /// <inheritdoc />
    public GpuComputePipeline GetComputePipeline(in ComputePipelineDesc desc)
    {
        if (Check(_shaders.IsValid(desc.Shader.Value), "GetComputePipeline: the shader") && !_shaders.Get(desc.Shader.Value).IsCompute)
            _recordErrors.Add(new(GpuRule.InvalidHandle, Frame, _commands.Count, "GetComputePipeline with a graphics shader."));
        if (_computeByDesc.TryGetValue(desc, out var existing)) return existing;
        var handle = new GpuComputePipeline(_computePipelines.Add(desc));
        _computeByDesc.Add(desc, handle);
        return handle;
    }

    /// <inheritdoc />
    /// <remarks>Zeros, as readbacks are.</remarks>
    public byte[] ReadBufferForTests(GpuBuffer buffer, int offset, int size)
    {
        if (_inFrame) throw new InvalidOperationException("ReadBufferForTests inside a frame.");
        var desc = _buffers.Get(buffer.Value);
        if (offset < 0 || size < 0 || offset + size > desc.Size) throw new ArgumentOutOfRangeException(nameof(size), $"Bytes {offset}..{offset + size} of a {desc.Size}-byte buffer.");
        return new byte[size];
    }

    /// <summary>Whether a compute pipeline handle is live.</summary>
    public bool IsValid(GpuComputePipeline pipeline) => _computePipelines.IsValid(pipeline.Value);

    /// <inheritdoc />
    public TextureDesc Describe(GpuTexture texture) => _textures.Get(texture.Value);

    /// <inheritdoc />
    public ICommandList? FrameCommands => _inFrame ? this : null;

    /// <inheritdoc />
    public void SetTextureSampler(GpuTexture texture, in SamplerDesc sampler)
    {
        if (Check(_textures.IsValid(texture.Value), "SetTextureSampler: the texture")) _textureSamplers[texture.Value] = sampler;
    }

    /// <inheritdoc />
    public SamplerDesc TextureSampler(GpuTexture texture)
    {
        var desc = _textures.Get(texture.Value);
        if (_textureSamplers.TryGetValue(texture.Value, out var sampler)) return sampler;
        var wrap = desc.Format.IsDepth() ? WrapMode.Clamp : WrapMode.Repeat;
        return new SamplerDesc(Filter.Nearest, Filter.Nearest, desc.MipLevels > 1 ? MipFilter.Nearest : MipFilter.None, wrap, wrap);
    }

    /// <inheritdoc />
    public void UploadBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        if (_buffers.TryGet(buffer.Value, out var desc) && offset + data.Length > desc.Size)
            _recordErrors.Add(new(GpuRule.InvalidHandle, Frame, _commands.Count, $"UploadBuffer writes past the end of a {desc.Size}-byte buffer."));
        Check(_buffers.IsValid(buffer.Value), "UploadBuffer: the buffer");
        Add(new(RecordedKind.UploadBuffer, Frame) { Handle = buffer.Value, Offset = offset, Size = data.Length, Hash = Fnv(data) });
    }

    /// <inheritdoc />
    public void UploadTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        Check(_textures.IsValid(texture.Value), "UploadTexture: the texture");
        CheckCompressedWrite(texture, region, pixels.Length, "UploadTexture");
        Add(new(RecordedKind.UploadTexture, Frame)
        {
            Handle = texture.Value, Rect = new RectI(region.X, region.Y, region.Width, region.Height), Mip = region.MipLevel, Size = pixels.Length, Hash = Fnv(pixels),
        });
    }

    /// <inheritdoc />
    public void UploadMipmaps(GpuTexture texture)
    {
        Check(_textures.IsValid(texture.Value), "UploadMipmaps: the texture");
        CheckNotCompressed(texture, "UploadMipmaps");
        Add(new(RecordedKind.UploadMipmaps, Frame) { Handle = texture.Value });
    }

    /// <inheritdoc />
    public void UploadCopy(in TextureCopy copy)
    {
        Check(_textures.IsValid(copy.Source.Value), "UploadCopy: the source");
        Check(_textures.IsValid(copy.Destination.Value), "UploadCopy: the destination");
        CheckNotCompressed(copy.Source, "UploadCopy");
        Add(new(RecordedKind.UploadCopy, Frame) { Handle = copy.Source.Value, Handle2 = copy.Destination.Value, Rect = copy.Region });
    }

    /// <inheritdoc />
    public ShaderReflection Reflect(GpuShader shader) => _shaders.Get(shader.Value);

    /// <summary>The description of a live pipeline.</summary>
    public PipelineDesc Describe(GpuPipeline pipeline) => _pipelines.Get(pipeline).Desc;

    /// <summary>Whether a buffer handle is live.</summary>
    public bool IsValid(GpuBuffer buffer) => _buffers.IsValid(buffer.Value);

    /// <summary>Whether a texture handle is live.</summary>
    public bool IsValid(GpuTexture texture) => _textures.IsValid(texture.Value);

    /// <summary>Whether a shader handle is live.</summary>
    public bool IsValid(GpuShader shader) => _shaders.IsValid(shader.Value);

    /// <summary>Whether a pipeline handle is live.</summary>
    public bool IsValid(GpuPipeline pipeline) => _pipelines.IsValid(pipeline);

    /// <inheritdoc />
    public void Destroy(GpuBuffer buffer)
    {
        Check(_buffers.Destroy(buffer.Value, Frame), "Destroy: the buffer");
        Add(new(RecordedKind.Destroy, Frame) { Handle = buffer.Value, Text = "buffer" });
    }

    /// <inheritdoc />
    public void Destroy(GpuTexture texture)
    {
        Check(_textures.Destroy(texture.Value, Frame), "Destroy: the texture");
        _textureSamplers.Remove(texture.Value);
        Add(new(RecordedKind.Destroy, Frame) { Handle = texture.Value, Text = "texture" });
    }

    /// <inheritdoc />
    public void Destroy(GpuShader shader)
    {
        Check(_shaders.Destroy(shader.Value, Frame), "Destroy: the shader");
        _pipelines.RemoveShader(shader, Frame);
        if (_computeByDesc.Remove(new ComputePipelineDesc(shader), out var compute)) _computePipelines.Destroy(compute.Value, Frame);
        Add(new(RecordedKind.Destroy, Frame) { Handle = shader.Value, Text = "shader" });
    }

    /// <inheritdoc />
    public ICommandList? BeginFrame(int width, int height)
    {
        if (_inFrame) throw new InvalidOperationException("BeginFrame twice without EndFrame.");
        if (width <= 0 || height <= 0) return null;
        _inFrame = true;
        _frameSize = (width, height);
        Add(new(RecordedKind.BeginFrame, Frame) { Rect = new RectI(0, 0, width, height) });
        return this;
    }

    /// <inheritdoc />
    public void EndFrame(ICommandList commands)
    {
        if (!_inFrame || !ReferenceEquals(commands, this)) throw new InvalidOperationException("EndFrame without a matching BeginFrame.");
        Add(new(RecordedKind.EndFrame, Frame));
        foreach (var (texture, done) in _readbacks)
        {
            var (w, h, format) = texture.IsNull ? (_frameSize.Width, _frameSize.Height, SwapchainFormat)
                : _textures.TryGet(texture.Value, out var d) ? (d.Width, d.Height, d.Format) : (0, 0, TextureFormat.Rgba8);
            done(new ImageData(w, h, format, new byte[w * h * format.BytesPerPixel()]));
        }
        _readbacks.Clear();
        _completedTimestamps = [.. _frameTimestamps];
        _frameTimestamps.Clear();
        if (_ring.Reset())
        {
            foreach (var chunk in _ringChunks)
            {
                _ringBuffers.Remove(chunk.Value);
                Destroy(chunk); // as the GL device does, so the buffer's dependents (GL: its VAOs) go with it
            }
            _ringChunks.Clear();
            AddRingChunk(_ring.Chunk(0).Length);
        }
        _buffers.Collect(Frame);
        _textures.Collect(Frame);
        _shaders.Collect(Frame);
        _pipelines.Collect(Frame);
        _computePipelines.Collect(Frame);
        _inFrame = false;
        _openPass = null;
        _inCompute = false;
        Frame++;
    }

    /// <inheritdoc />
    public void CollectIdle()
    {
        if (_inFrame) throw new InvalidOperationException("CollectIdle inside a frame.");
        _buffers.Collect(Frame);
        _textures.Collect(Frame);
        _shaders.Collect(Frame);
        _pipelines.Collect(Frame);
        _computePipelines.Collect(Frame);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _buffers.Clear();
        _textures.Clear();
        _textureSamplers.Clear();
        _shaders.Clear();
        _pipelines.Clear();
        _computePipelines.Clear();
        _computeByDesc.Clear();
    }

    // ---------------------------------------------------------------- ICommandList

    /// <inheritdoc />
    public void UpdateBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        if (_buffers.TryGet(buffer.Value, out var desc) && offset + data.Length > desc.Size)
            _recordErrors.Add(new(GpuRule.InvalidHandle, Frame, _commands.Count, $"UpdateBuffer writes past the end of a {desc.Size}-byte buffer."));
        Check(_buffers.IsValid(buffer.Value), "UpdateBuffer: the buffer");
        Add(new(RecordedKind.UpdateBuffer, Frame) { Handle = buffer.Value, Offset = offset, Size = data.Length, Hash = Fnv(data) });
    }

    /// <inheritdoc />
    public void UpdateTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        Check(_textures.IsValid(texture.Value), "UpdateTexture: the texture");
        CheckCompressedWrite(texture, region, pixels.Length, "UpdateTexture");
        Add(new(RecordedKind.UpdateTexture, Frame)
        {
            Handle = texture.Value, Rect = new RectI(region.X, region.Y, region.Width, region.Height), Mip = region.MipLevel, Size = pixels.Length, Hash = Fnv(pixels),
        });
    }

    /// <inheritdoc />
    public void GenerateMipmaps(GpuTexture texture)
    {
        Check(_textures.IsValid(texture.Value), "GenerateMipmaps: the texture");
        CheckNotCompressed(texture, "GenerateMipmaps");
        Add(new(RecordedKind.GenerateMipmaps, Frame) { Handle = texture.Value });
    }

    /// <inheritdoc />
    public void CopyTexture(in TextureCopy copy)
    {
        Check(_textures.IsValid(copy.Source.Value), "CopyTexture: the source");
        Check(_textures.IsValid(copy.Destination.Value), "CopyTexture: the destination");
        CheckNotCompressed(copy.Source, "CopyTexture");
        Add(new(RecordedKind.CopyTexture, Frame) { Handle = copy.Source.Value, Handle2 = copy.Destination.Value, Rect = copy.Region });
    }

    /// <inheritdoc />
    public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data)
    {
        var (chunk, offset) = _ring.Allocate(bytes, usage == BufferUsage.Uniform ? 256 : 16);
        data = _ring.Chunk(chunk).AsSpan(offset, bytes);
        var buffer = _ringChunks[chunk];
        Add(new(RecordedKind.Transient, Frame) { Handle = buffer.Value, Offset = offset, Size = bytes });
        return new BufferSlice(buffer, offset, bytes);
    }

    /// <summary>The GPU buffer of each ring chunk (tests: find the chunk a heap index or slice names).</summary>
    public IReadOnlyList<GpuBuffer> RingBuffers => _ringChunks;

    /// <inheritdoc />
    /// <remarks>The ring chunk's CPU memory (M23 A6c: record arenas fill a slice over the frame).</remarks>
    public Span<byte> TransientData(BufferSlice slice)
    {
        var chunk = _ringChunks.IndexOf(slice.Buffer);
        if (chunk < 0) throw new ArgumentException("Not a transient slice of this frame.", nameof(slice));
        return _ring.Chunk(chunk).AsSpan(slice.Offset, slice.Size);
    }

    /// <inheritdoc />
    public void BeginRenderPass(in RenderPassDesc pass)
    {
        for (var i = 0; i < pass.ColorCount; i++)
        {
            var c = pass.Color(i);
            if (!c.Texture.IsNull) Check(_textures.IsValid(c.Texture.Value), $"BeginRenderPass: colour attachment {i}");
            if (!c.Resolve.IsNull) Check(_textures.IsValid(c.Resolve.Value), $"BeginRenderPass: resolve target {i}");
        }
        if (!pass.Depth.Texture.IsNull) Check(_textures.IsValid(pass.Depth.Texture.Value), "BeginRenderPass: the depth attachment");
        _openPass = pass.Name ?? "";
        Add(new(RecordedKind.BeginPass, Frame) { Pass = pass, Text = pass.Name });
    }

    /// <inheritdoc />
    public void EndRenderPass()
    {
        _openPass = null;
        Add(new(RecordedKind.EndPass, Frame));
    }

    /// <inheritdoc />
    public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1) => Add(new(RecordedKind.Viewport, Frame) { Rect = viewport });

    /// <inheritdoc />
    public void SetScissor(in RectI? scissor) => Add(new(RecordedKind.Scissor, Frame) { Rect = scissor ?? default, Size = scissor.HasValue ? 1 : 0 });

    /// <inheritdoc />
    public void ClearRect(in RectI rect, Color? color, float? depth) =>
        Add(new(RecordedKind.ClearRect, Frame) { Rect = rect, ClearColor = color, ClearDepth = depth });

    /// <inheritdoc />
    public void BindPipeline(GpuPipeline pipeline)
    {
        Check(_pipelines.IsValid(pipeline), "BindPipeline: the pipeline");
        Add(new(RecordedKind.BindPipeline, Frame) { Handle = pipeline.Value });
    }

    /// <inheritdoc />
    public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers)
    {
        foreach (var b in buffers) Check(_buffers.IsValid(b.Buffer.Value), "BindVertexBuffers: a buffer");
        Add(new(RecordedKind.BindVertexBuffers, Frame) { Offset = firstSlot, Slices = buffers.ToArray() });
    }

    /// <inheritdoc />
    public void BindIndexBuffer(BufferSlice buffer, IndexFormat format)
    {
        Check(_buffers.IsValid(buffer.Buffer.Value), "BindIndexBuffer: the buffer");
        Add(new(RecordedKind.BindIndexBuffer, Frame) { Slices = [buffer], IndexFormat = format });
    }

    /// <inheritdoc />
    public void BindTextures(ReadOnlySpan<TextureBinding> textures)
    {
        var recorded = textures.ToArray();
        for (var i = 0; i < recorded.Length; i++)
        {
            var t = recorded[i];
            var live = Check(_textures.IsValid(t.Texture.Value), $"BindTextures: unit {t.Unit}");
            if (live || t.Texture.IsNull) continue;
            // The devices' policy for a destroyed or stale texture: white is bound (and Validate still reports it).
            recorded[i] = t with { Texture = TextureBindingPolicy.Resolve(t.Texture, live, White) };
            Warning?.Invoke($"BindTextures: unit {t.Unit} got a destroyed or stale texture handle (0x{t.Texture.Value:X8}); white is bound instead.");
        }
        Add(new(RecordedKind.BindTextures, Frame) { Textures = recorded });
    }

    /// <inheritdoc />
    public void PushUniforms(UniformBlock block)
    {
        if (Check(_shaders.IsValid(block.Shader.Value), "PushUniforms: the shader") && block.Data.Length != _shaders.Get(block.Shader.Value).BlockSize)
            _recordErrors.Add(new(GpuRule.InvalidHandle, Frame, _commands.Count, "PushUniforms: the block's size doesn't match the shader's."));
        Add(new(RecordedKind.PushUniforms, Frame) { Handle = block.Shader.Value, Uniforms = block.Data.ToArray(), UniformMask = block.Dirty, Hash = Fnv(block.Data) });
    }

    /// <inheritdoc />
    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0) =>
        Add(new(RecordedKind.Draw, Frame) { Counts = (vertexCount, instanceCount, firstVertex, 0, firstInstance) });

    /// <inheritdoc />
    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0) =>
        Add(new(RecordedKind.DrawIndexed, Frame) { Counts = (indexCount, instanceCount, firstIndex, baseVertex, firstInstance) });

    /// <inheritdoc />
    public void DrawIndirect(BufferSlice args, int drawCount = 1)
    {
        Feature(Caps.IndirectDraws, "DrawIndirect", "IndirectDraws");
        Check(_buffers.IsValid(args.Buffer.Value), "DrawIndirect: the argument buffer");
        Add(new(RecordedKind.DrawIndirect, Frame) { Slices = [args], Size = drawCount });
    }

    /// <inheritdoc />
    public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1)
    {
        Feature(Caps.IndirectDraws, "DrawIndexedIndirect", "IndirectDraws");
        Check(_buffers.IsValid(args.Buffer.Value), "DrawIndexedIndirect: the argument buffer");
        Add(new(RecordedKind.DrawIndexedIndirect, Frame) { Slices = [args], Size = drawCount });
    }

    /// <inheritdoc />
    public void BindStorage(ReadOnlySpan<StorageBinding> storage)
    {
        foreach (var b in storage) CheckStorageBinding(b, "BindStorage");
        Add(new(RecordedKind.BindStorage, Frame) { Storage = storage.ToArray() });
    }

    /// <inheritdoc />
    public void BeginComputePass(ReadOnlySpan<StorageBinding> writes, string? name = null)
    {
        Feature(Caps.Compute, "BeginComputePass", "Compute");
        foreach (var b in writes) CheckStorageBinding(b, "BeginComputePass");
        _openPass = name ?? "";
        _inCompute = true;
        Add(new(RecordedKind.BeginComputePass, Frame) { Storage = writes.ToArray(), Text = name });
    }

    /// <inheritdoc />
    public void EndComputePass()
    {
        _openPass = null;
        _inCompute = false;
        Add(new(RecordedKind.EndComputePass, Frame));
    }

    /// <inheritdoc />
    public void BindComputePipeline(GpuComputePipeline pipeline)
    {
        Check(_computePipelines.IsValid(pipeline.Value), "BindComputePipeline: the pipeline");
        Add(new(RecordedKind.BindComputePipeline, Frame) { Handle = pipeline.Value });
    }

    /// <inheritdoc />
    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1) =>
        Add(new(RecordedKind.Dispatch, Frame) { Counts = (groupsX, groupsY, groupsZ, 0, 0) });

    /// <inheritdoc />
    public void DispatchIndirect(BufferSlice args)
    {
        Feature(Caps.IndirectDraws, "DispatchIndirect", "IndirectDraws");
        Check(_buffers.IsValid(args.Buffer.Value), "DispatchIndirect: the argument buffer");
        Add(new(RecordedKind.DispatchIndirect, Frame) { Slices = [args] });
    }

    /// <summary>Record-time checks of a storage binding: exactly one resource, a slot in range, a live handle.</summary>
    private void CheckStorageBinding(in StorageBinding b, string what)
    {
        if (b.IsTexture == !b.Buffer.IsNull || (uint)b.Slot >= StorageSlots.Count)
            _recordErrors.Add(new(GpuRule.InvalidHandle, Frame, _commands.Count, $"{what}: slot {b.Slot} needs exactly one of a buffer and a texture, and a slot 0..{StorageSlots.Count - 1}."));
        else if (b.IsTexture) Check(_textures.IsValid(b.Texture.Value), $"{what}: storage texture slot {b.Slot}");
        else Check(_buffers.IsValid(b.Buffer.Value), $"{what}: storage buffer slot {b.Slot}");
    }

    /// <summary>Records <see cref="GpuRule.UnsupportedFeature"/> when the caps say the device lacks <paramref name="cap"/>.</summary>
    private void Feature(bool supported, string what, string cap)
    {
        if (!supported) _recordErrors.Add(new(GpuRule.UnsupportedFeature, Frame, _commands.Count, $"{what}, but this device has no GpuCaps.{cap}: ask the caps first and fall back."));
    }

    /// <inheritdoc />
    public void Readback(GpuTexture source, Action<ImageData> done)
    {
        if (!source.IsNull) Check(_textures.IsValid(source.Value), "Readback: the texture");
        if (!source.IsNull) CheckNotCompressed(source, "Readback");
        _readbacks.Add((source, done));
        Add(new(RecordedKind.Readback, Frame) { Handle = source.Value });
    }

    /// <inheritdoc />
    public void Timestamp(int query)
    {
        _frameTimestamps.Add(new GpuTimestamp(Frame, query, (ulong)_commands.Count));
        Add(new(RecordedKind.Timestamp, Frame) { Offset = query });
    }

    /// <inheritdoc />
    public void PushDebugGroup(string name) => Add(new(RecordedKind.PushDebugGroup, Frame) { Text = name });

    /// <inheritdoc />
    public void PopDebugGroup() => Add(new(RecordedKind.PopDebugGroup, Frame));

    // ---------------------------------------------------------------- validation

    /// <summary>
    /// Checks the recorded stream against the rules the SDL3 backend relies on (docs/design/backend-abstraction.md 5.1):
    /// <list type="bullet">
    ///   <item>no upload, copy, mipmap generation or readback inside a pass (<see cref="GpuRule.UploadInsidePass"/>);</item>
    ///   <item>a region is written at most once per frame, before it is read or rendered (<see cref="GpuRule.WriteAfterAccess"/>);</item>
    ///   <item>no texture sampled while it is an attachment of the current pass (<see cref="GpuRule.SampledWhileAttachment"/>);</item>
    ///   <item>pipeline formats match the pass targets (<see cref="GpuRule.PipelineTargetMismatch"/>);</item>
    ///   <item>draws, clears and bindings only inside passes, and bindings don't carry over from one pass to the next
    ///   (<see cref="GpuRule.OutsidePass"/>, <see cref="GpuRule.InvalidHandle"/>);</item>
    ///   <item>every handle is live (<see cref="GpuRule.InvalidHandle"/>, checked as calls are recorded);</item>
    ///   <item>passes are balanced (<see cref="GpuRule.UnbalancedPass"/>);</item>
    ///   <item>load-time uploads (<see cref="IGpuDevice.UploadBuffer"/> and the other <c>Upload*</c> calls) only between
    ///   frames (<see cref="GpuRule.LoadUploadInsideFrame"/>);</item>
    ///   <item>block-compressed textures are sampled only and written in whole 4×4 blocks
    ///   (<see cref="GpuRule.CompressedTexture"/>), in a format the device supports (<see cref="GpuRule.UnsupportedFormat"/>;
    ///   both checked as calls are recorded);</item>
    ///   <item>M22: dispatches only inside compute passes, which never nest with render passes
    ///   (<see cref="GpuRule.OutsideComputePass"/>, <see cref="GpuRule.UnbalancedPass"/>); written and storage-bound
    ///   resources have the Storage usage and indirect arguments the Indirect usage (<see cref="GpuRule.MissingUsage"/>);
    ///   every slot a compute shader writes is declared by its pass, and nothing the pass writes is also read in it
    ///   (<see cref="GpuRule.StorageConflict"/>); a compute write counts as a write for <see cref="GpuRule.WriteAfterAccess"/>
    ///   (a later upload of the region would be hoisted before it); features the caps lack
    ///   (<see cref="GpuRule.UnsupportedFeature"/>).</item>
    /// </list>
    /// Returns every broken rule; empty when the stream is legal.
    /// </summary>
    public IReadOnlyList<GpuValidationError> Validate() => new Validator(this).Run();

    private sealed class Validator(RecordingDevice device)
    {
        private enum Access { Write, Read, Attachment, Computed }

        private readonly List<GpuValidationError> _errors = [.. device._recordErrors];
        private readonly Dictionary<uint, List<(int Start, int End, Access Access)>> _bufferAccess = [];
        private readonly Dictionary<uint, List<(int Mip, RectI Rect, Access Access)>> _textureAccess = [];
        private readonly Dictionary<int, BufferSlice> _vertex = [];
        private readonly Dictionary<int, GpuTexture> _bound = [];
        private readonly Dictionary<(bool Texture, int Slot), StorageBinding> _storage = [];
        private readonly Dictionary<(bool Texture, int Slot), StorageBinding> _writes = [];
        private BufferSlice? _index;
        private GpuPipeline _pipeline;
        private GpuComputePipeline _computePipeline;
        private RenderPassDesc? _pass;
        private bool _compute;
        private bool _inFrame;
        private int _at;
        private long _frame;

        public List<GpuValidationError> Run()
        {
            var commands = device._commands;
            for (_at = 0; _at < commands.Count; _at++)
            {
                var c = commands[_at];
                _frame = c.Frame;
                switch (c.Kind)
                {
                    case RecordedKind.BeginFrame:
                        _inFrame = true;
                        _bufferAccess.Clear();
                        _textureAccess.Clear();
                        ResetBindings();
                        _pass = null;
                        break;
                    case RecordedKind.EndFrame:
                        if (_pass != null) Error(GpuRule.UnbalancedPass, "The frame ended inside a render pass.");
                        if (_compute) Error(GpuRule.UnbalancedPass, "The frame ended inside a compute pass.");
                        _pass = null;
                        _compute = false;
                        _inFrame = false;
                        break;
                    case RecordedKind.UploadBuffer or RecordedKind.UploadTexture or RecordedKind.UploadMipmaps or RecordedKind.UploadCopy:
                        if (_inFrame)
                            Error(GpuRule.LoadUploadInsideFrame, $"{c.Kind} while frame {c.Frame} is open; write through the frame's command list (IGpuDevice.FrameCommands).");
                        break;
                    case RecordedKind.UpdateBuffer:
                        Upload("UpdateBuffer");
                        WriteBuffer(c.Handle, c.Offset, c.Offset + c.Size);
                        break;
                    case RecordedKind.UpdateTexture:
                        Upload("UpdateTexture");
                        WriteTexture(c.Handle, c.Mip, c.Rect, "UpdateTexture");
                        break;
                    case RecordedKind.GenerateMipmaps:
                        Upload("GenerateMipmaps");
                        WriteTexture(c.Handle, -1, default, "GenerateMipmaps");
                        break;
                    case RecordedKind.CopyTexture:
                        Upload("CopyTexture");
                        ReadTexture(c.Handle);
                        WriteTexture(c.Handle2, 0, c.Rect, "CopyTexture");
                        break;
                    case RecordedKind.Readback:
                        Upload("Readback");
                        if (c.Handle != 0) ReadTexture(c.Handle);
                        break;
                    case RecordedKind.BeginPass:
                        if (_pass != null) Error(GpuRule.UnbalancedPass, "BeginRenderPass inside a render pass.");
                        if (_compute)
                        {
                            Error(GpuRule.UnbalancedPass, "BeginRenderPass inside a compute pass.");
                            _compute = false;
                        }
                        _pass = c.Pass;
                        ResetBindings(); // SDL3 binds per pass: nothing carries over
                        for (var i = 0; i < c.Pass.ColorCount; i++)
                            if (!c.Pass.Color(i).Texture.IsNull) Touch(c.Pass.Color(i).Texture.Value, Access.Attachment);
                        if (!c.Pass.Depth.Texture.IsNull) Touch(c.Pass.Depth.Texture.Value, Access.Attachment);
                        break;
                    case RecordedKind.EndPass:
                        if (_pass == null) Error(GpuRule.UnbalancedPass, "EndRenderPass outside a render pass.");
                        _pass = null;
                        ResetBindings();
                        break;
                    case RecordedKind.Viewport or RecordedKind.Scissor or RecordedKind.ClearRect:
                        InPass(c.Kind.ToString());
                        break;
                    case RecordedKind.BindPipeline:
                        if (InPass("BindPipeline")) _pipeline = new GpuPipeline(c.Handle);
                        break;
                    case RecordedKind.BindVertexBuffers:
                        if (InPass("BindVertexBuffers"))
                            for (var i = 0; i < c.Slices.Length; i++) _vertex[c.Offset + i] = c.Slices[i];
                        break;
                    case RecordedKind.BindIndexBuffer:
                        if (InPass("BindIndexBuffer")) _index = c.Slices[0];
                        break;
                    case RecordedKind.BindTextures:
                        if (InAnyPass("BindTextures"))
                            foreach (var t in c.Textures)
                            {
                                _bound[t.Unit] = t.Texture;
                                if (_compute && IsWritten(t.Texture))
                                    Error(GpuRule.StorageConflict, $"The texture on unit {t.Unit} is written by the current compute pass.");
                            }
                        break;
                    case RecordedKind.PushUniforms:
                        InAnyPass("PushUniforms");
                        break;
                    case RecordedKind.Draw or RecordedKind.DrawIndexed:
                        Draw(c.Kind == RecordedKind.DrawIndexed);
                        break;
                    case RecordedKind.DrawIndirect or RecordedKind.DrawIndexedIndirect:
                        if (Draw(c.Kind == RecordedKind.DrawIndexedIndirect)) IndirectArgs(c.Slices[0], c.Kind.ToString());
                        break;
                    case RecordedKind.BindStorage:
                        if (InAnyPass("BindStorage"))
                            foreach (var b in c.Storage)
                            {
                                if (!HasStorageUsage(b)) Error(GpuRule.MissingUsage, $"BindStorage slot {b.Slot}: the {(b.IsTexture ? "texture" : "buffer")} has no Storage usage.");
                                else if (_pass != null && b.IsTexture && device._textures.TryGet(b.Texture.Value, out var sampled) && (sampled.Usage & TextureUsage.Sampled) != 0)
                                    Error(GpuRule.MissingUsage, $"BindStorage slot {b.Slot} in a render pass: the storage texture also has Sampled usage; SDL3 graphics stages sample such a texture instead.");
                                if (_compute && (b.IsTexture ? IsWritten(b.Texture) : IsWritten(b.Buffer)))
                                    Error(GpuRule.StorageConflict, $"BindStorage slot {b.Slot}: the current compute pass writes this {(b.IsTexture ? "texture" : "buffer")}; it can't also be read-only in it.");
                                _storage[(b.IsTexture, b.Slot)] = b;
                            }
                        break;
                    case RecordedKind.BeginComputePass:
                        BeginCompute(c);
                        break;
                    case RecordedKind.EndComputePass:
                        if (!_compute) Error(GpuRule.UnbalancedPass, "EndComputePass outside a compute pass.");
                        _compute = false;
                        _writes.Clear();
                        ResetBindings();
                        break;
                    case RecordedKind.BindComputePipeline:
                        if (InCompute("BindComputePipeline")) _computePipeline = new GpuComputePipeline(c.Handle);
                        break;
                    case RecordedKind.Dispatch or RecordedKind.DispatchIndirect:
                        if (Dispatch(c.Kind.ToString()) && c.Kind == RecordedKind.DispatchIndirect) IndirectArgs(c.Slices[0], "DispatchIndirect");
                        break;
                }
            }
            return _errors;
        }

        private void ResetBindings()
        {
            _vertex.Clear();
            _bound.Clear();
            _storage.Clear();
            _index = null;
            _pipeline = default;
            _computePipeline = default;
        }

        private void BeginCompute(RecordedCommand c)
        {
            if (_pass != null)
            {
                Error(GpuRule.UnbalancedPass, "BeginComputePass inside a render pass.");
                _pass = null;
            }
            if (_compute) Error(GpuRule.UnbalancedPass, "BeginComputePass inside a compute pass.");
            _compute = true;
            _writes.Clear();
            ResetBindings();
            foreach (var w in c.Storage)
            {
                if (!HasStorageUsage(w)) Error(GpuRule.MissingUsage, $"BeginComputePass writes slot {w.Slot}: the {(w.IsTexture ? "texture" : "buffer")} has no Storage usage.");
                if (!_writes.TryAdd((w.IsTexture, w.Slot), w)) Error(GpuRule.StorageConflict, $"BeginComputePass declares two {(w.IsTexture ? "texture" : "buffer")} writes on slot {w.Slot}.");
                // In order on the GPU, but an upload of the region later in the frame would be hoisted before it.
                if (w.IsTexture) Touch(w.Texture.Value, Access.Computed);
                else BufferAccesses(w.Buffer.Value).Add((0, int.MaxValue, Access.Computed));
            }
        }

        private bool Dispatch(string what)
        {
            if (!InCompute(what)) return false;
            if (!device._computePipelines.TryGet(_computePipeline.Value, out var desc) || !device._shaders.TryGet(desc.Shader.Value, out var reflection))
            {
                Error(GpuRule.InvalidHandle, $"{what} with no compute pipeline bound in this pass.");
                return false;
            }
            foreach (var s in reflection.Storage)
            {
                var kind = s.Texture ? "texture" : "buffer";
                if (s.Writable)
                {
                    if (!_writes.ContainsKey((s.Texture, s.Slot)))
                        Error(GpuRule.StorageConflict, $"{what}: the shader writes storage {kind} slot {s.Slot} ('{s.Name}'), which the compute pass didn't declare.");
                    continue;
                }
                ReadStorage(s, what);
            }
            ReadSampled(null);
            return true;
        }

        /// <summary>A read-only storage slot the bound program uses: it must be bound, and is read.</summary>
        private void ReadStorage(in StorageSlot s, string what)
        {
            if (!_storage.TryGetValue((s.Texture, s.Slot), out var b))
            {
                Error(GpuRule.InvalidHandle, $"{what}: nothing bound at storage {(s.Texture ? "texture" : "buffer")} slot {s.Slot} ('{s.Name}').");
                return;
            }
            if (b.IsTexture)
            {
                if (_pass is { } pass && IsAttachment(pass, b.Texture))
                    Error(GpuRule.SampledWhileAttachment, $"The storage texture at slot {s.Slot} is an attachment of the current pass.");
                ReadTexture(b.Texture.Value);
            }
            else ReadBuffer(new BufferSlice(b.Buffer, 0, device._buffers.TryGet(b.Buffer.Value, out var d) ? d.Size : 0));
        }

        private void IndirectArgs(BufferSlice args, string what)
        {
            if (device._ringBuffers.Contains(args.Buffer.Value))
                Error(GpuRule.MissingUsage, $"{what}: the arguments are a transient slice; SDL3 needs them in a buffer with Indirect usage.");
            else if (device._buffers.TryGet(args.Buffer.Value, out var d) && (d.Usage & BufferUsage.Indirect) == 0)
                Error(GpuRule.MissingUsage, $"{what}: the argument buffer '{d.Name}' has no Indirect usage.");
            ReadBuffer(args);
        }

        private bool HasStorageUsage(in StorageBinding b) => b.IsTexture
            ? device._textures.TryGet(b.Texture.Value, out var t) && (t.Usage & TextureUsage.Storage) != 0
            : device._buffers.TryGet(b.Buffer.Value, out var d) && (d.Usage & BufferUsage.Storage) != 0;

        private bool IsWritten(GpuTexture texture)
        {
            foreach (var w in _writes.Values)
                if (w.IsTexture && w.Texture == texture) return true;
            return false;
        }

        private bool IsWritten(GpuBuffer buffer)
        {
            foreach (var w in _writes.Values)
                if (!w.IsTexture && w.Buffer == buffer) return true;
            return false;
        }

        /// <summary>Reads every bound texture unit (inside a render pass: none may be an attachment).</summary>
        private void ReadSampled(RenderPassDesc? pass)
        {
            foreach (var (unit, texture) in _bound)
            {
                if (pass is { } p && IsAttachment(p, texture))
                    Error(GpuRule.SampledWhileAttachment, $"The texture on unit {unit} is an attachment of the current pass.");
                ReadTexture(texture.Value);
            }
        }

        private bool Draw(bool indexed)
        {
            if (!InPass(indexed ? "DrawIndexed" : "Draw")) return false;
            if (!device._pipelines.IsValid(_pipeline))
            {
                Error(GpuRule.InvalidHandle, "A draw with no pipeline bound in this pass.");
                return false;
            }
            var desc = device._pipelines.Get(_pipeline).Desc;
            var pass = _pass!.Value;
            var formats = PassFormats(pass, out var samples);
            if (formats != desc.Targets || samples != desc.SampleCount)
                Error(GpuRule.PipelineTargetMismatch, $"The pipeline renders to {desc.Targets} ×{desc.SampleCount}; the pass has {formats} ×{samples}.");

            for (var s = 0; s < desc.Layout.Streams.Count; s++)
            {
                if (!_vertex.TryGetValue(s, out var slice))
                {
                    Error(GpuRule.InvalidHandle, $"A draw with no vertex buffer bound at slot {s}.");
                    continue;
                }
                ReadBuffer(slice);
            }
            if (indexed)
            {
                if (_index is { } index) ReadBuffer(index);
                else Error(GpuRule.InvalidHandle, "DrawIndexed with no index buffer bound in this pass.");
            }
            ReadSampled(pass);
            if (device._shaders.TryGet(desc.Shader.Value, out var reflection))
                foreach (var s in reflection.Storage) ReadStorage(s, indexed ? "DrawIndexed" : "Draw");
            return true;
        }

        private TargetFormats PassFormats(in RenderPassDesc pass, out int samples)
        {
            samples = 1;
            Span<TextureFormat> colors = [TextureFormat.None, TextureFormat.None, TextureFormat.None, TextureFormat.None];
            for (var i = 0; i < pass.ColorCount; i++)
            {
                var t = pass.Color(i).Texture;
                if (t.IsNull) colors[i] = device.SwapchainFormat;
                else if (device._textures.TryGet(t.Value, out var d))
                {
                    colors[i] = d.Format;
                    samples = d.SampleCount;
                }
            }
            var depth = TextureFormat.None;
            if (pass.IsSwapchain && pass.Depth.Texture.IsNull) depth = TextureFormat.Depth24;
            else if (!pass.Depth.Texture.IsNull && device._textures.TryGet(pass.Depth.Texture.Value, out var dd))
            {
                depth = dd.Format;
                samples = dd.SampleCount;
            }
            return new TargetFormats(colors[0], colors[1], colors[2], colors[3], depth);
        }

        private static bool IsAttachment(in RenderPassDesc pass, GpuTexture texture)
        {
            for (var i = 0; i < pass.ColorCount; i++)
                if (pass.Color(i).Texture == texture) return true;
            return !texture.IsNull && pass.Depth.Texture == texture;
        }

        private bool InPass(string what)
        {
            if (_pass != null) return true;
            Error(GpuRule.OutsidePass, $"{what} outside a render pass{(_compute ? " (inside a compute pass)" : "")}.");
            return false;
        }

        private bool InAnyPass(string what)
        {
            if (_pass != null || _compute) return true;
            Error(GpuRule.OutsidePass, $"{what} outside a render or compute pass.");
            return false;
        }

        private bool InCompute(string what)
        {
            if (_compute) return true;
            Error(GpuRule.OutsideComputePass, $"{what} outside a compute pass.");
            return false;
        }

        private void Upload(string what)
        {
            if (_pass != null) Error(GpuRule.UploadInsidePass, $"{what} inside render pass '{_pass.Value.Name}'.");
            else if (_compute) Error(GpuRule.UploadInsidePass, $"{what} inside a compute pass.");
        }

        private void WriteBuffer(uint buffer, int start, int end)
        {
            var list = BufferAccesses(buffer);
            Access? hit = null;
            foreach (var (s, e, access) in list)
                if (start < e && s < end && (hit is null or Access.Write)) hit = access; // a read is the worse news
            if (hit is { } h)
                Error(GpuRule.WriteAfterAccess, $"UpdateBuffer bytes {start}..{end} were already {Describe(h)} this frame; use Transient() for data that changes within a frame.");
            list.Add((start, end, Access.Write));
        }

        private void ReadBuffer(BufferSlice slice)
        {
            if (device._ringBuffers.Contains(slice.Buffer.Value)) return; // ring slices are never rewritten within a frame
            BufferAccesses(slice.Buffer.Value).Add((slice.Offset, slice.Offset + slice.Size, Access.Read));
        }

        private void WriteTexture(uint texture, int mip, RectI rect, string what)
        {
            var list = TextureAccesses(texture);
            Access? hit = null;
            foreach (var (m, r, access) in list)
            {
                // Reads and attachment use cover every level; mip -1 is "every level above 0" (mipmap generation).
                var overlaps = access != Access.Write
                    || (mip == -1 ? m != 0 : m == -1 ? mip != 0 : m == mip && r.Overlaps(rect));
                if (overlaps && hit is null or Access.Write) hit = access;
            }
            if (hit is { } h) Error(GpuRule.WriteAfterAccess, $"{what} touches texels already {Describe(h)} this frame.");
            list.Add((mip, rect, Access.Write));
        }

        private void ReadTexture(uint texture) => Touch(texture, Access.Read);

        private void Touch(uint texture, Access access) => TextureAccesses(texture).Add((0, default, access));

        private List<(int, int, Access)> BufferAccesses(uint buffer)
        {
            if (!_bufferAccess.TryGetValue(buffer, out var list)) _bufferAccess.Add(buffer, list = []);
            return list;
        }

        private List<(int, RectI, Access)> TextureAccesses(uint texture)
        {
            if (!_textureAccess.TryGetValue(texture, out var list)) _textureAccess.Add(texture, list = []);
            return list;
        }

        private static string Describe(Access access) => access switch
        {
            Access.Write => "written",
            Access.Read => "read",
            Access.Computed => "written by a compute pass",
            _ => "rendered to",
        };

        private void Error(GpuRule rule, string message) => _errors.Add(new GpuValidationError(rule, _frame, _at, message));
    }

    // ---------------------------------------------------------------- helpers

    private void AddRingChunk(int size)
    {
        var buffer = new GpuBuffer(_buffers.Add(new BufferDesc(size, BufferUsage.Vertex | BufferUsage.Index | BufferUsage.Uniform, true, "transient")));
        _ringBuffers.Add(buffer.Value);
        _ringChunks.Add(buffer);
    }

    private void Add(RecordedCommand command) => _commands.Add(command);

    /// <summary>Records <see cref="GpuRule.CompressedTexture"/> for a write into a block-compressed texture that isn't whole blocks, or is short.</summary>
    private void CheckCompressedWrite(GpuTexture texture, in TextureRegion region, int bytes, string what)
    {
        if (!_textures.TryGet(texture.Value, out var desc) || !desc.Format.IsBlockCompressed()) return;
        var error = TextureFormats.CompressedRegionError(desc, region);
        var needed = desc.Format.RegionBytes(region.Width, region.Height);
        if (error == null && bytes < needed) error = $"{bytes} bytes for {region}, whose {desc.Format} blocks need {needed}";
        if (error != null) _recordErrors.Add(new(GpuRule.CompressedTexture, Frame, _commands.Count, $"{what} '{desc.Name}': {error}."));
    }

    /// <summary>Records <see cref="GpuRule.CompressedTexture"/> for an operation block-compressed textures don't allow.</summary>
    private void CheckNotCompressed(GpuTexture texture, string what)
    {
        if (_textures.TryGet(texture.Value, out var desc) && desc.Format.IsBlockCompressed())
            _recordErrors.Add(new(GpuRule.CompressedTexture, Frame, _commands.Count, $"{what} on '{desc.Name}', a {desc.Format} texture: compressed textures are sampled only."));
    }

    private bool Check(bool valid, string what)
    {
        if (!valid) _recordErrors.Add(new GpuValidationError(GpuRule.InvalidHandle, Frame, _commands.Count, $"{what} is a default, destroyed or stale handle."));
        return valid;
    }

    /// <summary>FNV-1a, 64-bit: a cheap fingerprint of uploaded bytes for command-stream comparisons.</summary>
    internal static ulong Fnv(ReadOnlySpan<byte> data)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in data) hash = (hash ^ b) * 1099511628211UL;
        return hash;
    }
}
