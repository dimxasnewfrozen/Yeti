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
internal sealed class RecordingDevice : IGpuDevice, ICommandList
{
    private readonly HandlePool<BufferDesc> _buffers = new();
    private readonly HandlePool<TextureDesc> _textures = new();
    private readonly Dictionary<uint, SamplerDesc> _textureSamplers = [];
    private readonly HandlePool<ShaderReflection> _shaders = new();
    private readonly Dictionary<SamplerDesc, GpuSampler> _samplers = [];
    private readonly PipelineCache<PipelineDesc> _pipelines = new(d => d);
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
    public int PendingDestroys => _buffers.PendingCount + _textures.PendingCount + _shaders.PendingCount;

    /// <summary>Distinct pipelines created.</summary>
    public int PipelineCount => _pipelines.Count;

    /// <summary>The transient ring.</summary>
    public TransientRing Ring => _ring;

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
                $"CreateBuffer '{desc.Name}' with initial data inside render pass '{_openPass}'."));
        return new GpuBuffer(_buffers.Add(desc));
    }

    /// <inheritdoc />
    public GpuTexture CreateTexture(in TextureDesc desc)
    {
        if (!SupportsFormat(desc.Format))
            _recordErrors.Add(new(GpuRule.UnsupportedFormat, Frame, _commands.Count, $"CreateTexture '{desc.Name}': this device doesn't support {desc.Format}."));
        if (TextureFormats.CompressedDescError(desc) is { } error)
            _recordErrors.Add(new(GpuRule.CompressedTexture, Frame, _commands.Count, $"CreateTexture '{desc.Name}': {error}."));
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
        Check(_shaders.IsValid(desc.Shader.Value), "GetPipeline: the shader");
        return _pipelines.Get(desc);
    }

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
        _inFrame = false;
        _openPass = null;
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
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _buffers.Clear();
        _textures.Clear();
        _textureSamplers.Clear();
        _shaders.Clear();
        _pipelines.Clear();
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
    ///   both checked as calls are recorded).</item>
    /// </list>
    /// Returns every broken rule; empty when the stream is legal.
    /// </summary>
    public IReadOnlyList<GpuValidationError> Validate() => new Validator(this).Run();

    private sealed class Validator(RecordingDevice device)
    {
        private enum Access { Write, Read, Attachment }

        private readonly List<GpuValidationError> _errors = [.. device._recordErrors];
        private readonly Dictionary<uint, List<(int Start, int End, Access Access)>> _bufferAccess = [];
        private readonly Dictionary<uint, List<(int Mip, RectI Rect, Access Access)>> _textureAccess = [];
        private readonly Dictionary<int, BufferSlice> _vertex = [];
        private readonly Dictionary<int, GpuTexture> _bound = [];
        private BufferSlice? _index;
        private GpuPipeline _pipeline;
        private RenderPassDesc? _pass;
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
                        _pass = null;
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
                        if (InPass("BindTextures"))
                            foreach (var t in c.Textures) _bound[t.Unit] = t.Texture;
                        break;
                    case RecordedKind.PushUniforms:
                        break;
                    case RecordedKind.Draw or RecordedKind.DrawIndexed:
                        Draw(c.Kind == RecordedKind.DrawIndexed);
                        break;
                }
            }
            return _errors;
        }

        private void ResetBindings()
        {
            _vertex.Clear();
            _bound.Clear();
            _index = null;
            _pipeline = default;
        }

        private void Draw(bool indexed)
        {
            if (!InPass(indexed ? "DrawIndexed" : "Draw")) return;
            if (!device._pipelines.IsValid(_pipeline))
            {
                Error(GpuRule.InvalidHandle, "A draw with no pipeline bound in this pass.");
                return;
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
            foreach (var (unit, texture) in _bound)
            {
                if (IsAttachment(pass, texture))
                    Error(GpuRule.SampledWhileAttachment, $"The texture on unit {unit} is an attachment of the current pass.");
                ReadTexture(texture.Value);
            }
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
            Error(GpuRule.OutsidePass, $"{what} outside a render pass.");
            return false;
        }

        private void Upload(string what)
        {
            if (_pass != null) Error(GpuRule.UploadInsidePass, $"{what} inside render pass '{_pass.Value.Name}'.");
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
