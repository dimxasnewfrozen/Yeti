namespace Yeti.Backend;

/// <summary>
/// Contract v2's device (D-077; docs/design/native-vulkan.md D4), internal and next to v1 until the migration ends. It
/// runs a compiled <see cref="RenderGraph"/> inside the open v1 frame: the graph walks its passes and calls these members
/// in order, and the device records them. Two implementations: the native Vulkan device (<see cref="GpuTier.Full"/>:
/// direct recording, the graph's barriers, Vulkan-native conventions) and the generic <see cref="PortableGpuDevice"/>
/// over any v1 device (<see cref="GpuTier.Portable"/>: SDL3, GL, and the recording device in CI).
/// </summary>
/// <remarks>
/// <para>Resources are shared with v1: a <see cref="GpuTexture"/> or <see cref="GpuBuffer"/> is the same object on both
/// contracts (design D6 step 2), created through <see cref="V1"/>; v2 shaders reach them through their heap indices
/// (<see cref="HeapIndexOf(GpuTexture)"/>, step A5).</para>
/// <para>Frames are v1's in A4: <see cref="IGpuDevice.BeginFrame"/>, then any number of graphs, v1 work between them,
/// then <see cref="IGpuDevice.EndFrame"/>. A6 moves the frame onto the graph.</para>
/// <para>Main thread only, like v1.</para>
/// </remarks>
internal interface IGpuDevice2
{
    /// <summary>The v1 device: resources, frames, and the command list v1 islands get.</summary>
    IGpuDevice V1 { get; }

    /// <summary>What the device can do at its tier.</summary>
    GpuCaps2 Caps2 { get; }

    /// <summary>Its v2 conventions.</summary>
    GpuConventions2 Conventions2 { get; }

    /// <summary>
    /// The window back buffer's sample count this frame (M24 A1): above 1 when the window is multisampled, so pipelines
    /// drawing into it can turn on <see cref="PipelineDesc.AlphaToCoverage"/>. 1 by default.
    /// </summary>
    int WindowSamples => 1;

    /// <summary>
    /// The heap index of <paramref name="texture"/> (step A5; D-077 A4: a device lookup, not part of the handle): what a v2
    /// shader passes to <c>yetiSample</c>. The full tier gives every sampled or storage texture a slot in the global heap
    /// when it is created; the portable tier names the texture's handle slot, resolved to a unit per draw. A texture with
    /// neither usage, or a destroyed one, gives slot 0 (the heap's white placeholder) on the full tier and
    /// <see cref="HeapIndex.None"/> on the portable tier.
    /// </summary>
    HeapIndex HeapIndexOf(GpuTexture texture);

    /// <summary>The heap index of a storage buffer (<c>yetiLoad</c>, <c>yetiStore</c>); <see cref="HeapIndex.None"/> for a buffer without the Storage usage.</summary>
    HeapIndex HeapIndexOf(GpuBuffer buffer);

    /// <summary>
    /// The heap index of a sampler (<c>yetiSample</c>'s second argument). A texture's own sampling
    /// (<see cref="IGpuDevice.SetTextureSampler"/>) isn't in the heap: v2 shaders name a sampler from
    /// <see cref="IGpuDevice.GetSampler"/>. A default handle gives slot 0 (nearest, clamped) on the full tier.
    /// </summary>
    HeapIndex HeapIndexOf(GpuSampler sampler);

    /// <summary>
    /// The heap index of the sampler <paramref name="texture"/> samples with by its own sampling
    /// (<see cref="IGpuDevice.TextureSampler"/>): what a v2 draw passes next to <see cref="HeapIndexOf(GpuTexture)"/> to
    /// sample it as a v1 unit would (M23 A6c). Devices may cache it per texture.
    /// </summary>
    HeapIndex SamplerHeapIndexOf(GpuTexture texture) => HeapIndexOf(V1.GetSampler(V1.TextureSampler(texture)));

    /// <summary>
    /// The combined image-sampler heap slot of the 2D <paramref name="texture"/> with <paramref name="sampler"/> (null: its
    /// own sampling, <see cref="IGpuDevice.TextureSampler"/>), made on first use (M23b B0a): what the engine's v2 programs
    /// sample through (<c>yetiHeapCombined</c>, one descriptor fetch where a texture and a sampler slot take two). Slot 0
    /// (white, nearest) for a texture that can't have one (not sampled, multisampled, 3D, destroyed). A texture's slots
    /// are freed with it; a change of its own sampling gives it a new one. Devices without the heap's combined array
    /// answer <see cref="HeapIndexOf(GpuTexture)"/>.
    /// </summary>
    HeapIndex CombinedHeapIndexOf(GpuTexture texture, GpuSampler sampler = default) => HeapIndexOf(texture);

    /// <summary>
    /// A load-time copy (outside passes; like <see cref="IGpuDevice.UploadTexture"/>) of <paramref name="levels"/> whole mip
    /// levels, from <paramref name="sourceLevel"/> of <paramref name="source"/> to <paramref name="destinationLevel"/> of
    /// <paramref name="destination"/>: 2D, single-sample, the same format (block-compressed ones too), and matching level
    /// sizes (M24 A7: texture streaming keeps the mips it has). Full tier only.
    /// </summary>
    void UploadMips(GpuTexture source, int sourceLevel, GpuTexture destination, int destinationLevel, int levels) =>
        throw new NotSupportedException("Mip copies are the full tier's.");

    /// <summary>
    /// The GPU address of a storage buffer (buffer device addresses, <see cref="GpuFeatures2.DeviceAddress"/>, full tier),
    /// for <c>buffer_reference</c> blocks through <c>yetiPushAddress</c>; 0 where the tier has none.
    /// </summary>
    ulong DeviceAddressOf(GpuBuffer buffer);

    /// <summary>
    /// Compiles a v2 program (step A5; <see cref="ShaderInterface2"/>): the full tier through the native toolchain (GLSL 460,
    /// SPIR-V 1.6, the one pipeline layout), the portable tier through the v1 device's (push and frame constants as block
    /// members, heap reads through units). On failure the result has no shader and carries the log. Destroyed with
    /// <see cref="IGpuDevice.Destroy(GpuShader)"/>.
    /// </summary>
    ShaderResult CreateShader2(in ShaderDesc2 desc);

    /// <summary>Compiles a v2 compute shader (<see cref="CreateShader2"/>); needs <see cref="GpuFeatures2.Compute"/>.</summary>
    ShaderResult CreateComputeShader2(in ComputeShaderDesc2 desc);

    /// <summary>
    /// The pipeline for a v2 program (<paramref name="desc"/>'s shader from <see cref="CreateShader2"/>), cached by value. It
    /// draws in v2 graph passes only; its depth test is written in the device's conventions
    /// (<see cref="GpuConventions2.DepthCompare"/>).
    /// </summary>
    GpuPipeline GetPipeline2(in PipelineDesc desc);

    /// <summary>The compute pipeline for a v2 compute shader, cached by value.</summary>
    GpuComputePipeline GetComputePipeline2(in ComputePipelineDesc desc);

    /// <summary>
    /// Records <paramref name="barriers"/> (full tier only; each has its <see cref="GraphBarrier.Texture"/> or
    /// <see cref="GraphBarrier.Buffer"/> filled in). The portable tier never receives any.
    /// </summary>
    void Barriers(ReadOnlySpan<GraphBarrier> barriers);

    /// <summary>Begins a render pass with the graph's attachments (in the layouts the barriers left them in) and returns its encoder.</summary>
    ICommandEncoder BeginRender(in GraphRenderPass pass);

    /// <summary>Ends the render pass (stores and resolves).</summary>
    void EndRender();

    /// <summary>Begins a compute pass with its declared writes and returns its encoder.</summary>
    ICommandEncoder BeginCompute(in GraphComputePass pass);

    /// <summary>Ends the compute pass.</summary>
    void EndCompute();

    /// <summary>Begins a copy pass and returns its encoder.</summary>
    ICommandEncoder BeginCopy(string? name);

    /// <summary>Ends the copy pass.</summary>
    void EndCopy();

    /// <summary>
    /// The window's back buffer as graph resources (M23 A6b, D-077 A6 answer 1): its colour target (multisampled when the
    /// window is, resolved at present) and depth target, which a v1 pass on the swapchain draws into, so the window's
    /// passes become graph passes with derived barriers. False where the window isn't a texture the graph can name (the
    /// portable tier: v1 devices own their swapchain passes, which stay islands).
    /// </summary>
    bool TryGetWindowTargets(out GpuTexture color, out GpuTexture depth);

    /// <summary>Hands the frame's v1 command list to a v1 island (every resource is in its v1 resting state).</summary>
    ICommandList BeginIsland(string? name);

    /// <summary>Ends the island.</summary>
    void EndIsland();

    /// <summary>Records a GPU timestamp (only called with <see cref="GpuFeatures2.Timestamps"/>).</summary>
    void Timestamp(int query);

    /// <summary>The timestamps of the most recent completed frame (v1's <see cref="IGpuDevice.CompletedTimestamps"/>).</summary>
    ReadOnlySpan<GpuTimestamp> CompletedTimestamps { get; }

    /// <summary>
    /// Makes an acceleration structure (M23b B1, D-077): its storage sized for <paramref name="desc"/> (the driver's build
    /// sizes), unbuilt. Needs <see cref="GpuFeatures2.RayQuery"/> (the full tier on a GPU with acceleration structures); the
    /// portable tier has none.
    /// </summary>
    /// <exception cref="NotSupportedException">The device has no acceleration structures.</exception>
    /// <exception cref="ArgumentException"><paramref name="desc"/> is invalid (<see cref="AccelerationStructureDesc.Error"/>).</exception>
    GpuAccelerationStructure CreateAccelerationStructure(in AccelerationStructureDesc desc) =>
        throw new NotSupportedException("Acceleration structures are the full tier's (GpuFeatures2.RayQuery).");

    /// <summary>
    /// Destroys an acceleration structure (and its storage) once the GPU is done with every frame recorded so far. A null
    /// handle is ignored.
    /// </summary>
    void Destroy(GpuAccelerationStructure structure)
    {
    }

    /// <summary>What the device made for <paramref name="structure"/>: its size, scratch needs and state.</summary>
    AccelerationStructureInfo Describe(GpuAccelerationStructure structure) =>
        throw new NotSupportedException("Acceleration structures are the full tier's (GpuFeatures2.RayQuery).");

    /// <summary>
    /// The GPU address of <paramref name="structure"/>: what a top level's instances name a bottom level by
    /// (<see cref="AccelerationStructureInstance.BottomLevelAddress"/>) and what a ray query traces a top level through
    /// (<c>yetiPushTlas</c> in the shader interface). It changes when the structure is compacted; 0 for a null or destroyed
    /// handle.
    /// </summary>
    ulong DeviceAddressOf(GpuAccelerationStructure structure) => 0;

    /// <summary>
    /// The buffer that stands for <paramref name="structure"/> in a <see cref="RenderGraph"/> (its storage, imported as a
    /// buffer): passes declare <see cref="GraphUsage.AccelerationStructureWrite"/> and
    /// <see cref="GraphUsage.AccelerationStructureRead"/> on it. The handle stays the same when the structure is compacted.
    /// </summary>
    GpuBuffer StorageOf(GpuAccelerationStructure structure) => default;

    /// <summary>
    /// The geometries <paramref name="structure"/> was made with (a bottom level's; empty for a top level or a stale handle):
    /// the buffers its builds read, which the frame recorder declares when the frame writes them.
    /// </summary>
    ReadOnlySpan<AccelerationStructureGeometry> GeometriesOf(GpuAccelerationStructure structure) => [];

    /// <summary>
    /// Compacts a bottom level built with <see cref="AccelerationStructureFlags.AllowCompaction"/> once its compacted size is
    /// known (the frame that built it has finished on the GPU, never waited for): a smaller structure is made and the copy
    /// recorded before the open frame's passes, the old one is freed when the GPU is done with it, and the handle, its
    /// storage handle and everything else stay valid (<see cref="DeviceAddressOf(GpuAccelerationStructure)"/> changes, so
    /// call it before writing instances). False when it isn't ready yet, was compacted already, can't be, no frame is
    /// open, or the driver reports no saving (then nothing is copied, and <see cref="AccelerationStructureInfo.Compacted"/>
    /// is set all the same, so callers stop asking).
    /// </summary>
    bool TryCompact(GpuAccelerationStructure structure) => false;

    /// <summary>Opens a debug label (a capture tool's group).</summary>
    void PushLabel(string name);

    /// <summary>Closes the last debug label.</summary>
    void PopLabel();
}

/// <summary>
/// The commands of one graph pass (design D4, Command encoding). The graph owns the pass's begin, end, barriers,
/// timestamps and labels; the encoder records what happens inside. Rectangles are v2's: top-left origin, Y down, in the
/// pass's target pixels (<see cref="GpuConventions2"/>).
/// </summary>
/// <remarks>
/// <para><b>v2 programs (step A5)</b> bind through the one pipeline layout: the heap (<see cref="UseHeap"/> names what a
/// draw reads; the shader gets the indices through <see cref="PushConstants"/>), the frame constants
/// (<see cref="SetFrameConstants"/>) and 128 B of push constants. Push constants and frame constants last until the pass
/// ends; each pass starts with zeros.</para>
/// <para><b>v1 bindings stay until A6</b> (D-077 A4): passes may still draw v1 pipelines and bind like v1
/// (<see cref="BindTextures"/>, <see cref="BindStorage"/>, <see cref="PushUniforms"/>), and the graph checks every bound
/// resource is declared. On the full tier v1 programs come out upright in v2's Y-down targets (the SDL3 toolchain's
/// SPIR-V negates clip Y, and v2 viewports aren't flipped) and with reverse-Z (M23 A6, D-077 A5 answer 1: their upright
/// pipeline variants invert the depth range and flip the compare), so v1 code writes standard depth tests and shares depth
/// targets with v2 programs, which write the full tier's compares themselves (<see cref="GpuConventions2.DepthCompare"/>).</para>
/// </remarks>
internal interface ICommandEncoder
{
    /// <summary>The device's tier.</summary>
    GpuTier Tier { get; }

    /// <summary>
    /// Allocates <paramref name="bytes"/> from the frame's transient ring (the CPU-visible memory the GPU reads directly;
    /// on the native device its per-slot ring, D-077 A4) and returns the slice and the span to fill.
    /// </summary>
    BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data);

    /// <summary>Sets the viewport (top-left origin) and depth range. A render pass starts with the whole target.</summary>
    void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1);

    /// <summary>Sets the scissor (top-left origin), or null for the whole target.</summary>
    void SetScissor(in RectI? scissor);

    /// <summary>
    /// Clears a rectangle (top-left origin) of the pass's attachments with exact values: colour attachment 0 to
    /// <paramref name="color"/> (others to zero), depth to <paramref name="depth"/>. A clear of a whole target belongs in
    /// the attachment's load operation (<see cref="RenderGraph"/> folds <c>AddClear</c> passes into it).
    /// </summary>
    void ClearRect(in RectI rect, Color? color, float? depth);

    /// <summary>Binds a (v1) pipeline for the next draws; its targets must match the pass's attachments.</summary>
    void BindPipeline(GpuPipeline pipeline);

    /// <summary>Binds vertex streams.</summary>
    void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers);

    /// <summary>Binds the index buffer.</summary>
    void BindIndexBuffer(BufferSlice buffer, IndexFormat format);

    /// <summary>Binds textures to v1 units (transitional until A5's heap indices); each must be a declared read of the pass.</summary>
    void BindTextures(ReadOnlySpan<TextureBinding> textures);

    /// <summary>Binds read-only storage to v1 slots (transitional until A5); each must be a declared read of the pass.</summary>
    void BindStorage(ReadOnlySpan<StorageBinding> storage);

    /// <summary>Pushes a v1 uniform block (v1 pipelines; transitional until A6).</summary>
    void PushUniforms(UniformBlock block);

    /// <summary>
    /// Writes <paramref name="data"/> into the push constants at byte <paramref name="offset"/> (a multiple of 4; at most
    /// <see cref="Backend.PushConstants.Bytes"/> in all), for the next v2 draws and dispatches of the pass.
    /// </summary>
    void PushConstants(ReadOnlySpan<byte> data, int offset = 0);

    /// <summary>Sets the frame and view constants (<c>YetiFrameBlock</c>) for the next v2 draws and dispatches of the pass (full tier: a slice of the frame ring).</summary>
    void SetFrameConstants(in FrameConstants constants);

    /// <summary>
    /// Sets the bytes of set 1's uniform block for the next v2 draws of the pass, in place of <see cref="SetFrameConstants"/>
    /// (M23 A6c): a program that declares its own view block at set 1 binding 0 (the lit shaders' view constants, std140)
    /// reads these. At most <see cref="ViewConstantsBytes"/>. Full tier only.
    /// </summary>
    void SetViewConstants(ReadOnlySpan<byte> data) => throw new NotSupportedException("View constants are the full tier's.");

    /// <summary>The bytes <see cref="SetViewConstants"/> takes at most (the frame ring's uniform range on the native device).</summary>
    const int ViewConstantsBytes = 16384;

    /// <summary>
    /// Binds <paramref name="record"/> (a <see cref="RecordArena"/> record in the frame ring, <see cref="RecordRef.Slice"/>)
    /// as the next v2 draws' uniform draw record (M23b B0a): set 2, binding 0, a dynamic offset into the ring, which the
    /// vertex and fragment stages of the engine's v2 programs read through the uniform path. At most
    /// <see cref="ViewConstantsBytes"/>. Full tier only.
    /// </summary>
    void SetDrawRecord(BufferSlice record) => throw new NotSupportedException("Uniform draw records are the full tier's.");

    /// <summary>
    /// Names the heap resources the next v2 draw or dispatch reads or writes, each by its handle (the shader gets the
    /// indices from <see cref="IGpuDevice2.HeapIndexOf(GpuTexture)"/> through push constants). The full tier's heap is
    /// always bound, so this only checks them (the graph: each must be a declared resource of the pass when it is the
    /// graph's); the portable tier binds the textures to <see cref="ShaderInterface2.PortableTextures"/> units and the
    /// buffers to storage slots (a compute pass's heap buffers must be its declared writes). Replaces the previous call's.
    /// </summary>
    void UseHeap(ReadOnlySpan<HeapUse> uses);

    /// <summary>Draws non-indexed primitives.</summary>
    void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0);

    /// <summary>Draws indexed primitives.</summary>
    void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0);

    /// <summary>Draws with arguments from a buffer (a declared <see cref="GraphUsage.Indirect"/> read).</summary>
    void DrawIndirect(BufferSlice args, int drawCount = 1);

    /// <summary>Draws indexed with arguments from a buffer.</summary>
    void DrawIndexedIndirect(BufferSlice args, int drawCount = 1);

    /// <summary>
    /// Draws a mesh-shader program (M23 A7, D-077: <see cref="ShaderDesc2.MeshSource"/>) with
    /// <paramref name="groupsX"/> × <paramref name="groupsY"/> × <paramref name="groupsZ"/> task workgroups (mesh workgroups
    /// when it has no task stage). Needs <see cref="GpuFeatures2.MeshShaders"/> (the full tier).
    /// </summary>
    void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1) => throw new NotSupportedException("Mesh shaders are the full tier's (GpuFeatures2.MeshShaders).");

    /// <summary>
    /// The shading rate of the draws that follow in this render pass (M23b B4, <see cref="GpuFeatures2.VariableRateShading"/>):
    /// <paramref name="rate"/>, combined with the pass's shading-rate image by <paramref name="combiner"/>
    /// (<see cref="ShadingRates.Effective"/>). Every render pass starts at 1×1 with <see cref="ShadingRateCombiner.Max"/>
    /// (the image's rate where there is one). Ignored where the device has no VRS (the portable tier).
    /// </summary>
    void SetShadingRate(ShadingRate rate, ShadingRateCombiner combiner = ShadingRateCombiner.Max) { }

    /// <summary>
    /// Draws indexed with up to <paramref name="maxDraws"/> commands from <paramref name="args"/>, the count read from
    /// <paramref name="count"/> (a <c>uint</c>) on the GPU (M23 A7: <c>vkCmdDrawIndexedIndirectCount</c>, the meshlet
    /// fallback). Both are declared <see cref="GraphUsage.Indirect"/> reads. Needs <see cref="GpuFeatures2.DrawIndirectCount"/>.
    /// </summary>
    void DrawIndexedIndirectCount(BufferSlice args, BufferSlice count, int maxDraws) =>
        throw new NotSupportedException("Draw counts from a buffer are the full tier's (GpuFeatures2.DrawIndirectCount).");

    /// <summary>
    /// Builds (or with <paramref name="update"/>, refits in place) the bottom level <paramref name="structure"/> from its
    /// geometries' buffers as they are now (M23b B1; compute passes, declared <see cref="GraphUsage.AccelerationStructureWrite"/>,
    /// with <see cref="GraphUsage.AccelerationStructureInput"/> for a geometry buffer the frame writes). An update needs
    /// <see cref="AccelerationStructureFlags.AllowUpdate"/> and an earlier build. Scratch memory is the device's. Builds in
    /// one pass don't depend on each other; a later build that reads a structure written earlier in the same pass (a top
    /// level over a bottom level built just before it) is ordered by the device.
    /// </summary>
    void BuildBottomLevel(GpuAccelerationStructure structure, bool update = false) =>
        throw new NotSupportedException("Acceleration structures are the full tier's (GpuFeatures2.RayQuery).");

    /// <summary>
    /// Builds (or refits) the top level <paramref name="structure"/> from <paramref name="count"/>
    /// <see cref="AccelerationStructureInstance"/>s in <paramref name="instances"/> (a transient slice, 16-byte aligned, or a
    /// buffer the frame filled), at most its capacity. An update needs <see cref="AccelerationStructureFlags.AllowUpdate"/>
    /// and keeps the instance count of the last build. Compute passes; the instances' bottom levels are read.
    /// </summary>
    void BuildTopLevel(GpuAccelerationStructure structure, BufferSlice instances, int count, bool update = false) =>
        throw new NotSupportedException("Acceleration structures are the full tier's (GpuFeatures2.RayQuery).");

    /// <summary>Binds a compute pipeline (compute passes).</summary>
    void BindComputePipeline(GpuComputePipeline pipeline);

    /// <summary>
    /// Dispatches. Successive dispatches of a pass that writes storage are ordered (a barrier on the full tier, a new v1
    /// compute pass on the portable tier, as SDL_gpu needs) unless the pass declared them independent.
    /// </summary>
    void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1);

    /// <summary>Dispatches with arguments from a buffer.</summary>
    void DispatchIndirect(BufferSlice args);

    /// <summary>Copies a region between two textures of one format (copy passes; rows as stored).</summary>
    void CopyTexture(in TextureCopy copy);

    /// <summary>
    /// Copies a rectangle of <paramref name="source"/> into one of <paramref name="destination"/>, scaled with
    /// <paramref name="filter"/> when the sizes differ, converting formats, and flipped vertically when
    /// <paramref name="flipY"/> (copy passes; needs <see cref="GpuFeatures2.Blit"/>, the full tier).
    /// </summary>
    void BlitTexture(GpuTexture source, in RectI sourceRect, GpuTexture destination, in RectI destinationRect, Filter filter, bool flipY);
}

/// <summary>
/// A heap resource one v2 draw or dispatch uses (<see cref="ICommandEncoder.UseHeap"/>): a texture with the sampler a
/// shader samples it with (default: its own sampling, <see cref="IGpuDevice.TextureSampler"/>), or a storage buffer
/// read or written.
/// </summary>
/// <param name="Texture">A sampled texture.</param>
/// <param name="Sampler">Its sampler on the portable tier's unit (default: the texture's own).</param>
/// <param name="Buffer">A storage buffer.</param>
/// <param name="Write">The buffer is written (compute).</param>
/// <param name="Structure">A top level traced by ray queries (M23b B1).</param>
internal readonly record struct HeapUse(GpuTexture Texture = default, GpuSampler Sampler = default, GpuBuffer Buffer = default, bool Write = false,
    GpuAccelerationStructure Structure = default)
{
    /// <summary>
    /// A top level that ray queries trace (M23b B1; through its address in push constants, <c>yetiPushTlas</c>): the frame
    /// recorder declares it an <see cref="GraphUsage.AccelerationStructureRead"/> of the pass when the frame builds it.
    /// </summary>
    public static HeapUse Traced(GpuAccelerationStructure structure) => new(Structure: structure);

    /// <summary>Whether it names an acceleration structure.</summary>
    public bool IsStructure => !Structure.IsNull;

    /// <summary>A texture sampled (with <paramref name="sampler"/>, or its own sampling).</summary>
    public static HeapUse Sampled(GpuTexture texture, GpuSampler sampler = default) => new(texture, sampler);

    /// <summary>A storage buffer read.</summary>
    public static HeapUse Read(GpuBuffer buffer) => new(Buffer: buffer);

    /// <summary>
    /// A storage buffer written (and read) by a compute pass; or (M23b B0) by a render pass's shaders through its device
    /// address (the meshlet task stage's visibility): the frame recorder declares it a storage write of that pass.
    /// </summary>
    public static HeapUse ReadWrite(GpuBuffer buffer) => new(Buffer: buffer, Write: true);

    /// <summary>Whether it names a texture.</summary>
    public bool IsTexture => !Texture.IsNull;
}

/// <summary>A colour attachment of a graph render pass, resolved to physical textures.</summary>
/// <param name="Texture">The target.</param>
/// <param name="Load">Load operation (the graph folds clears into it).</param>
/// <param name="Store">Store operation (<see cref="StoreOp.Resolve"/> with <paramref name="Resolve"/>).</param>
/// <param name="Clear">The clear colour with <see cref="LoadOp.Clear"/>.</param>
/// <param name="Resolve">The 1-sample texture a multisampled target resolves into.</param>
internal readonly record struct GraphColorTarget(GpuTexture Texture, LoadOp Load, StoreOp Store, Color Clear, GpuTexture Resolve);

/// <summary>The depth attachment of a graph render pass.</summary>
/// <param name="Texture">The depth texture (default: none).</param>
/// <param name="Load">Load operation.</param>
/// <param name="Store">Store operation.</param>
/// <param name="Clear">The clear depth (<see cref="GpuConventions2.FarDepth"/> for a far clear).</param>
/// <param name="ReadOnly">Tested only (<see cref="GraphUsage.DepthRead"/>).</param>
internal readonly record struct GraphDepthTarget(GpuTexture Texture, LoadOp Load, StoreOp Store, float Clear, bool ReadOnly);

/// <summary>A render pass as the graph hands it to the device: physical attachments and the pass's size.</summary>
/// <param name="Name">The pass's name (a debug label).</param>
/// <param name="ColorCount">Colour attachments used (0..4).</param>
/// <param name="Color0">First colour attachment.</param>
/// <param name="Color1">Second.</param>
/// <param name="Color2">Third.</param>
/// <param name="Color3">Fourth.</param>
/// <param name="Depth">The depth attachment.</param>
/// <param name="Width">The targets' width.</param>
/// <param name="Height">The targets' height.</param>
/// <param name="Samples">The targets' sample count.</param>
/// <param name="V1Conventions">
/// The pass holds v1's conventions (<see cref="GraphPassBuilder.V1Conventions"/>; M23 A6's recorded v1 work): standard
/// depth and v1 rectangles. On the full tier its v2 programs store that standard depth reverse-Z (an inverted depth
/// range, M23b B5c part 2: no v1 programs draw there); the portable tier draws every pass this way.
/// </param>
/// <param name="ShadingRate">
/// The pass's shading-rate image (M23b B4, <see cref="GraphPassBuilder.ShadingRate"/>; default: none), in the shading-rate
/// layout. Its texels cover <see cref="GpuCaps2.ShadingRateTexelSize"/>-pixel tiles from the targets' top-left corner.
/// </param>
internal readonly record struct GraphRenderPass(
    string? Name, int ColorCount, GraphColorTarget Color0, GraphColorTarget Color1, GraphColorTarget Color2, GraphColorTarget Color3,
    GraphDepthTarget Depth, int Width, int Height, int Samples, bool V1Conventions = false, GpuTexture ShadingRate = default)
{
    /// <summary>The colour attachment at <paramref name="index"/>.</summary>
    public GraphColorTarget Color(int index) => index switch
    {
        0 => Color0,
        1 => Color1,
        2 => Color2,
        3 => Color3,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };
}

/// <summary>
/// A compute pass as the graph hands it to the device: its storage writes at their (v1) slots, resolved to physical
/// resources, and whether successive dispatches must be ordered (it writes storage and didn't declare them independent).
/// </summary>
internal readonly ref struct GraphComputePass
{
    /// <summary>Makes a compute pass description.</summary>
    public GraphComputePass(string? name, ReadOnlySpan<StorageBinding> writes, bool dependentDispatches)
    {
        Name = name;
        Writes = writes;
        DependentDispatches = dependentDispatches;
    }

    /// <summary>The pass's name.</summary>
    public string? Name { get; }

    /// <summary>Its storage writes.</summary>
    public ReadOnlySpan<StorageBinding> Writes { get; }

    /// <summary>Whether successive dispatches must be ordered.</summary>
    public bool DependentDispatches { get; }
}

/// <summary>
/// The v2 commands a v1 command list carries on the full tier (M23 A6c, D-077 A6 answer 2): a renderer recording v1 passes
/// draws its moved features with v2 programs in them, so it needs push constants and the heap declaration of the draws.
/// The frame recorder implements it (the commands become encoder calls when the pass replays in the graph) and so does
/// the native device's own command list (a frame drawn straight, without the graph). Lists that can't draw v2 programs (the
/// portable tier's v1 devices) don't implement it, or answer <see cref="DrawsV2"/> false: features keep their v1 path there.
/// </summary>
internal interface ICommandListV2
{
    /// <summary>Whether v2 programs (<see cref="IGpuDevice2.GetPipeline2"/>) can be drawn through this list now (the full tier).</summary>
    bool DrawsV2 { get; }

    /// <summary>The v2 device behind the list: heap indices and v2 pipelines.</summary>
    IGpuDevice2 Device2 { get; }

    /// <summary>
    /// Writes <paramref name="data"/> into the open render or compute pass's push constants at byte <paramref name="offset"/>
    /// (a multiple of 4; at most <see cref="Backend.PushConstants.Bytes"/> in all), for its next v2 draws or dispatches
    /// (<see cref="ICommandEncoder.PushConstants"/>; compute since M23 A6d). Each pass starts with zeros.
    /// </summary>
    void PushConstants(ReadOnlySpan<byte> data, int offset = 0);

    /// <summary>
    /// Names the heap resources the open pass's next v2 draws or dispatches read (<see cref="ICommandEncoder.UseHeap"/>): on
    /// the full tier the heap is always bound, so this declares them, which is what the render graph needs for a resource
    /// some earlier pass of the frame wrote (a shadow atlas, light clusters, the scene a kernel meters).
    /// </summary>
    void UseHeap(ReadOnlySpan<HeapUse> uses);

    /// <summary>
    /// Sets the open pass's view constants for its next v2 draws (<see cref="ICommandEncoder.SetViewConstants"/>): the uniform
    /// block at set 1 that a program declares itself (M23 A6c: the lit shaders' per-view lighting). Each pass starts with zeros.
    /// </summary>
    void SetViewConstants(ReadOnlySpan<byte> data);

    /// <summary>
    /// Binds the open render pass's uniform draw record for its next v2 draws (<see cref="ICommandEncoder.SetDrawRecord"/>;
    /// M23b B0a): a <see cref="RecordArena"/> record, read by the vertex and fragment stages at set 2.
    /// </summary>
    void SetDrawRecord(BufferSlice record);

    /// <summary>
    /// Draws the bound mesh-shader program in the open render pass (<see cref="ICommandEncoder.DrawMeshTasks"/>; M23 A7). Only
    /// when <see cref="IGpuDevice2.Caps2"/> has <see cref="GpuFeatures2.MeshShaders"/>.
    /// </summary>
    void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1);

    /// <summary>
    /// Draws indexed with the draw count read from <paramref name="count"/> (<see cref="ICommandEncoder.DrawIndexedIndirectCount"/>;
    /// M23 A7). Only with <see cref="GpuFeatures2.DrawIndirectCount"/>.
    /// </summary>
    void DrawIndexedIndirectCount(BufferSlice args, BufferSlice count, int maxDraws);

    /// <summary>
    /// The shading rate of the draws that follow in the open render pass (<see cref="ICommandEncoder.SetShadingRate"/>; M23b
    /// B4). Ignored without <see cref="GpuFeatures2.VariableRateShading"/>.
    /// </summary>
    void SetShadingRate(ShadingRate rate, ShadingRateCombiner combiner = ShadingRateCombiner.Max) { }

    /// <summary>
    /// Builds or refits a bottom level in the open compute pass (<see cref="ICommandEncoder.BuildBottomLevel"/>; M23b B1).
    /// Only with <see cref="GpuFeatures2.RayQuery"/>.
    /// </summary>
    void BuildBottomLevel(GpuAccelerationStructure structure, bool update = false) =>
        throw new NotSupportedException("Acceleration structures are the full tier's (GpuFeatures2.RayQuery).");

    /// <summary>
    /// Builds or refits a top level in the open compute pass (<see cref="ICommandEncoder.BuildTopLevel"/>; M23b B1). Only
    /// with <see cref="GpuFeatures2.RayQuery"/>.
    /// </summary>
    void BuildTopLevel(GpuAccelerationStructure structure, BufferSlice instances, int count, bool update = false) =>
        throw new NotSupportedException("Acceleration structures are the full tier's (GpuFeatures2.RayQuery).");
}

/// <summary>
/// The CPU memory of a transient slice (M23 A6c): <see cref="ICommandList.Transient"/> hands its span out once, but a
/// <see cref="RecordArena"/> fills one slice record by record over a frame, so it asks for the slice's memory again.
/// </summary>
internal interface ITransientMemory
{
    /// <summary>
    /// The CPU memory of <paramref name="slice"/>, a slice this list's <see cref="ICommandList.Transient"/> returned in
    /// the open frame (the memory the GPU reads once the frame is submitted).
    /// </summary>
    Span<byte> TransientData(BufferSlice slice);
}

/// <summary>Contract v2 for any device.</summary>
internal static class GpuDevice2
{
    /// <summary>
    /// <paramref name="device"/>'s contract v2: the native device implements it itself (full tier); any other v1 device
    /// gets the generic portable adapter (portable tier).
    /// </summary>
    public static IGpuDevice2 For(IGpuDevice device) => device as IGpuDevice2 ?? new PortableGpuDevice(device);
}
