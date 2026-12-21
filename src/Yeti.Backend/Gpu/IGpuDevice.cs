namespace Yeti.Backend;

/// <summary>
/// The low-level GPU device, shaped like SDL3 GPU (docs/design/backend-abstraction.md 2.3, D-073): handles with
/// generations, immutable pipelines cached by value, explicit render passes, one uniform block per program pushed per
/// draw, a per-frame transient ring, uploads only outside passes, asynchronous readback and timestamps.
/// </summary>
/// <remarks>
/// Main thread only. The platform creates it once the window exists (<see cref="IPlatform.CreateDevice"/>).
/// <para>
/// Lifetime: <c>Destroy</c> invalidates a handle at once; the object is freed once no frame in flight can use it
/// (GL: at the end of the frame; SDL3: SDL defers the release itself).
/// </para>
/// </remarks>
internal interface IGpuDevice : IDisposable
{
    /// <summary>A short name for logs (<c>OpenGL 3.3</c>, <c>recording</c>).</summary>
    string Name { get; }

    /// <summary>
    /// The real device, for crash reports and support logs: the GL version, renderer and vendor strings, or the GPU name
    /// SDL3 reports. Read once when the device is created (a crash handler must not call into the driver). Defaults to
    /// <see cref="Name"/>.
    /// </summary>
    string Description => Name;

    /// <summary>
    /// Where the device reports problems it recovers from (a stale texture handle bound, drawn as white); set by the
    /// client runner to the app's log. Debug devices report each problem once; null drops them.
    /// </summary>
    Action<string>? Warning { get; set; }

    /// <summary>What the device can do.</summary>
    GpuCaps Caps { get; }

    /// <summary>Its coordinate conventions (C# works in GL clip space).</summary>
    GpuConventions Conventions { get; }

    /// <summary>A 1×1 opaque white texture (replaces <c>rlGetTextureIdDefault</c>).</summary>
    GpuTexture White { get; }

    /// <summary>The window's colour format.</summary>
    TextureFormat SwapchainFormat { get; }

    /// <summary>The current frame number: increases by one at each <see cref="EndFrame"/>.</summary>
    long Frame { get; }

    /// <summary>The timestamps of the most recent frame whose GPU results are in, refreshed by <see cref="EndFrame"/>.</summary>
    ReadOnlySpan<GpuTimestamp> CompletedTimestamps { get; }

    /// <summary>Creates a buffer, optionally filled with <paramref name="initial"/> (at most <see cref="BufferDesc.Size"/> bytes).</summary>
    GpuBuffer CreateBuffer(in BufferDesc desc, ReadOnlySpan<byte> initial = default);

    /// <summary>
    /// Creates a 2D texture (contents undefined until uploaded or rendered). A block-compressed format
    /// (<see cref="TextureFormats.IsBlockCompressed"/>) must be supported (<see cref="SupportsFormat"/>) and is sampled
    /// only: no render target, no multisampling.
    /// </summary>
    GpuTexture CreateTexture(in TextureDesc desc);

    /// <summary>
    /// Whether textures of <paramref name="format"/> can be created and sampled (M21 CT1). Every uncompressed format is;
    /// block-compressed ones depend on the GPU: GL 3.3 has BC4/BC5 in core, BC7 with <c>ARB_texture_compression_bptc</c>
    /// and BC1 with <c>EXT_texture_compression_s3tc</c>; SDL3 asks <c>SDL_GPUTextureSupportsFormat</c>. Where it is
    /// false, loaders decode the blocks on the CPU instead (RGBA8).
    /// </summary>
    bool SupportsFormat(TextureFormat format);

    /// <summary>The sampler for <paramref name="desc"/>, created on first use and then cached.</summary>
    GpuSampler GetSampler(in SamplerDesc desc);

    /// <summary>Compiles and links a program; on failure the result has no shader and carries the log.</summary>
    ShaderResult CreateShader(in ShaderDesc desc);

    /// <summary>The pipeline for <paramref name="desc"/>, created on first use and then cached by value.</summary>
    GpuPipeline GetPipeline(in PipelineDesc desc);

    /// <summary>
    /// Compiles a compute shader (M22, D-076; <see cref="ComputeShaderDesc"/>); on failure the result has no shader and
    /// carries the log. Its reflection gives the uniform block, samplers, storage slots and
    /// <see cref="ShaderReflection.WorkgroupSize"/>. <see cref="Destroy(GpuShader)"/> frees it with its pipelines.
    /// </summary>
    /// <exception cref="NotSupportedException">The device has no compute (<see cref="GpuCaps.Compute"/> false: GL 3.3).</exception>
    ShaderResult CreateComputeShader(in ComputeShaderDesc desc);

    /// <summary>The compute pipeline for <paramref name="desc"/>, created on first use and then cached by value.</summary>
    /// <exception cref="NotSupportedException">The device has no compute.</exception>
    GpuComputePipeline GetComputePipeline(in ComputePipelineDesc desc);

    /// <summary>
    /// Tests only (D-076: no readback in the frame): waits for the GPU to finish everything submitted, then copies
    /// <paramref name="size"/> bytes of <paramref name="buffer"/> from <paramref name="offset"/>. Outside a frame only.
    /// The recording device returns zeros.
    /// </summary>
    /// <exception cref="NotSupportedException">The device can't read buffers back (GL).</exception>
    byte[] ReadBufferForTests(GpuBuffer buffer, int offset, int size);

    /// <summary>The description of a live texture.</summary>
    TextureDesc Describe(GpuTexture texture);

    /// <summary>
    /// The open frame's command list (between <see cref="BeginFrame"/> and <see cref="EndFrame"/>), or null between
    /// frames. Code that may run either at load time or during a frame picks its upload path with it: the command list
    /// inside a frame, the <c>Upload*</c> calls below outside one.
    /// </summary>
    ICommandList? FrameCommands { get; }

    /// <summary>
    /// Sets the sampling a texture gets when it is bound with a default sampler (<see cref="TextureBinding.Sampler"/>
    /// unset). New textures start nearest, repeat,
    /// no mipmaps (raylib's default); depth textures clamp. GL: the texture's own parameters; SDL3: the sampler the
    /// backend binds for it. Allowed at any time, also inside a frame: it is state, not an upload.
    /// </summary>
    void SetTextureSampler(GpuTexture texture, in SamplerDesc sampler);

    /// <summary>The sampling set by <see cref="SetTextureSampler"/> (or the default) for a live texture.</summary>
    SamplerDesc TextureSampler(GpuTexture texture);

    /// <summary>
    /// A load-time write into a buffer: <see cref="ICommandList.UpdateBuffer"/> for use <b>outside a frame</b> (asset
    /// loading, startup). GL runs it at once; SDL3 submits its own copy command buffer. Inside a frame, write through
    /// <see cref="FrameCommands"/> instead, before the passes that read the data (<see cref="RecordingDevice.Validate"/>
    /// reports a load-time upload made while a frame is open).
    /// </summary>
    void UploadBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data);

    /// <summary>A load-time <see cref="ICommandList.UpdateTexture"/> (outside a frame only; see <see cref="UploadBuffer"/>).</summary>
    void UploadTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels);

    /// <summary>A load-time <see cref="ICommandList.GenerateMipmaps"/> (outside a frame only; see <see cref="UploadBuffer"/>).</summary>
    void UploadMipmaps(GpuTexture texture);

    /// <summary>A load-time <see cref="ICommandList.CopyTexture"/> (outside a frame only; see <see cref="UploadBuffer"/>).</summary>
    void UploadCopy(in TextureCopy copy);

    /// <summary>The reflection of a live shader.</summary>
    ShaderReflection Reflect(GpuShader shader);

    /// <summary>Destroys a buffer: the handle is invalid now, the memory is freed after the frames using it.</summary>
    void Destroy(GpuBuffer buffer);

    /// <summary>Destroys a texture (deferred like buffers).</summary>
    void Destroy(GpuTexture texture);

    /// <summary>Destroys a shader and every pipeline made from it (deferred like buffers).</summary>
    void Destroy(GpuShader shader);

    /// <summary>
    /// Starts a frame of <paramref name="width"/>×<paramref name="height"/> swapchain pixels and returns the command list
    /// to record it into; null when there is nothing to draw to (a minimized window).
    /// </summary>
    ICommandList? BeginFrame(int width, int height);

    /// <summary>
    /// Submits the frame: completes due readbacks and timestamps and frees objects destroyed in frames the GPU has
    /// finished. Presenting is the window's (<see cref="IWindowSurface.Present"/>).
    /// </summary>
    void EndFrame(ICommandList commands);

    /// <summary>
    /// Called instead of a frame when <see cref="BeginFrame"/> returned null (a minimized window): frees objects
    /// destroyed since the last frame once the GPU has finished every frame that may use them, so a game that keeps
    /// streaming or rebuilding GPU objects while minimized doesn't hold them all until it is restored. Every device
    /// implements it; a device with nothing to free states that with an explicit empty body.
    /// </summary>
    void CollectIdle();
}

/// <summary>
/// One frame's commands. The contract is record-then-submit: GL executes each call as it is recorded, while SDL3
/// replays the frame at <see cref="IGpuDevice.EndFrame"/> with every upload moved into one copy pass at the start. Two
/// rules keep that replay legal, and <see cref="RecordingDevice.Validate"/> checks them:
/// <list type="bullet">
///   <item>uploads (<see cref="UpdateBuffer"/>, <see cref="UpdateTexture"/>, <see cref="GenerateMipmaps"/>,
///   <see cref="CopyTexture"/>, <see cref="Readback"/>) happen only outside render and compute passes;</item>
///   <item>a region is written at most once per frame, before anything reads it (or a compute pass writes it); data
///   that changes within a frame goes through <see cref="Transient"/>.</item>
/// </list>
/// </summary>
internal interface ICommandList
{
    /// <summary>Writes <paramref name="data"/> into a buffer at <paramref name="offset"/>. Outside passes only.</summary>
    void UpdateBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data);

    /// <summary>
    /// Writes pixels (rows top-down, tightly packed in the texture's format) into a region. Outside passes only. For a
    /// block-compressed texture the data is whole 4×4 blocks, block rows top-down, and the region starts on a block and
    /// covers whole blocks or reaches the level's edge (<see cref="TextureFormats.CompressedRegionError"/>).
    /// </summary>
    void UpdateTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels);

    /// <summary>Fills a texture's mip levels from level 0. Outside passes only. Not for block-compressed textures (their mips come from the file).</summary>
    void GenerateMipmaps(GpuTexture texture);

    /// <summary>Copies a region between two textures of the same format (colour or depth). Outside passes only. Not for block-compressed textures.</summary>
    void CopyTexture(in TextureCopy copy);

    /// <summary>
    /// Allocates <paramref name="bytes"/> from this frame's ring and returns the slice to bind and the CPU span to fill
    /// before the draw that reads it. Valid until <see cref="IGpuDevice.EndFrame"/>; allowed inside passes, because the
    /// ring is CPU-visible.
    /// </summary>
    BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data);

    /// <summary>Begins a render pass: binds its targets, applies load operations, sets the viewport to the whole target.</summary>
    void BeginRenderPass(in RenderPassDesc pass);

    /// <summary>Ends the current pass: applies store operations (resolving multisampled targets).</summary>
    void EndRenderPass();

    /// <summary>Sets the viewport (GL window coordinates, <see cref="RectI"/>) and depth range.</summary>
    void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1);

    /// <summary>Sets the scissor rectangle, or null for none.</summary>
    void SetScissor(in RectI? scissor);

    /// <summary>
    /// Clears a rectangle of the pass's targets: colour when <paramref name="color"/> is given, depth when
    /// <paramref name="depth"/> is. The pass's other state (pipeline, scissor) is unaffected. GL: scissored
    /// <c>glClear</c>; SDL3: a clear-quad pipeline. Only the first colour attachment takes <paramref name="color"/>;
    /// further ones (M22 S4: a camera's motion-vector and surface targets) are cleared to transparent black.
    /// </summary>
    void ClearRect(in RectI rect, Color? color, float? depth);

    /// <summary>Binds a pipeline for the next draws.</summary>
    void BindPipeline(GpuPipeline pipeline);

    /// <summary>Binds buffer slices to vertex stream slots <paramref name="firstSlot"/>, <paramref name="firstSlot"/>+1, ...</summary>
    void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers);

    /// <summary>Binds the index buffer.</summary>
    void BindIndexBuffer(BufferSlice buffer, IndexFormat format);

    /// <summary>Binds textures (and samplers) to logical units.</summary>
    void BindTextures(ReadOnlySpan<TextureBinding> textures);

    /// <summary>Applies the members set in <paramref name="block"/> to its program, for the next draws with it.</summary>
    void PushUniforms(UniformBlock block);

    /// <summary>Draws non-indexed primitives.</summary>
    void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0);

    /// <summary>Draws indexed primitives.</summary>
    void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0);

    /// <summary>
    /// Draws <paramref name="drawCount"/> non-indexed draws whose arguments are in <paramref name="args"/>
    /// (<see cref="IndirectArgs.DrawBytes"/> each, consecutive, at a multiple of 4; a buffer with
    /// <see cref="BufferUsage.Indirect"/>, not a transient slice), typically written by a compute pass (M22), or by
    /// <see cref="UpdateBuffer"/>. The count comes from the CPU: SDL_gpu has no draw count from a buffer. Needs
    /// <see cref="GpuCaps.IndirectDraws"/>. A buffer that holds arguments should hold nothing a draw reads otherwise
    /// (SDL synchronizes a written buffer for one use; see <see cref="BufferUsage.Indirect"/>).
    /// </summary>
    void DrawIndirect(BufferSlice args, int drawCount = 1);

    /// <summary>Draws <paramref name="drawCount"/> indexed draws from <paramref name="args"/> (<see cref="IndirectArgs.DrawIndexedBytes"/> each); see <see cref="DrawIndirect"/>.</summary>
    void DrawIndexedIndirect(BufferSlice args, int drawCount = 1);

    /// <summary>
    /// Binds storage buffers and textures read-only to logical storage slots (M22; <see cref="StorageBinding"/>), for
    /// the next draws (any stage reads them with <c>readonly</c> declarations) or dispatches. Inside a render or compute
    /// pass, like <see cref="BindTextures"/>. A resource the current compute pass writes can't also be bound here.
    /// </summary>
    void BindStorage(ReadOnlySpan<StorageBinding> storage);

    /// <summary>
    /// Begins a compute pass (M22, D-076): no render pass may be open. SDL_gpu declares a compute pass's written
    /// resources up front, so <paramref name="writes"/> lists every storage buffer and texture (mip level) its dispatches
    /// write, at the slots the compute shaders declare them; each needs the <c>Storage</c> usage. Inside it:
    /// <see cref="BindComputePipeline"/>, <see cref="BindTextures"/>, <see cref="BindStorage"/>, <see cref="PushUniforms"/>
    /// and dispatches. No uploads, copies or readbacks inside. The next passes see its writes (the backend orders them).
    /// </summary>
    void BeginComputePass(ReadOnlySpan<StorageBinding> writes, string? name = null);

    /// <summary>Ends the compute pass.</summary>
    void EndComputePass();

    /// <summary>Binds a compute pipeline for the next dispatches (inside a compute pass).</summary>
    void BindComputePipeline(GpuComputePipeline pipeline);

    /// <summary>Runs the bound compute pipeline over <paramref name="groupsX"/>×<paramref name="groupsY"/>×<paramref name="groupsZ"/> workgroups.</summary>
    void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1);

    /// <summary>Dispatches with the group counts in <paramref name="args"/> (<see cref="IndirectArgs.DispatchBytes"/>; <see cref="BufferUsage.Indirect"/>).</summary>
    void DispatchIndirect(BufferSlice args);

    /// <summary>
    /// Reads a texture (default = the swapchain, as drawn so far; not a block-compressed one) back to the CPU, rows top-down. Asynchronous:
    /// <paramref name="done"/> runs at this frame's <see cref="IGpuDevice.EndFrame"/> or later. Outside passes only.
    /// </summary>
    void Readback(GpuTexture source, Action<ImageData> done);

    /// <summary>
    /// Records a GPU timestamp under <paramref name="query"/>; results arrive in <see cref="IGpuDevice.CompletedTimestamps"/>
    /// a few frames later (the latest completed frame's, kept until a newer one is in). Allowed inside and outside passes;
    /// a no-op without <see cref="GpuCaps.TimestampQueries"/>. GL (M19 S9): it takes nothing from raylib, only submits
    /// raylib's batch first.
    /// </summary>
    void Timestamp(int query);

    /// <summary>Opens a labelled group for capture tools (RenderDoc).</summary>
    void PushDebugGroup(string name);

    /// <summary>Closes the last group.</summary>
    void PopDebugGroup();
}
