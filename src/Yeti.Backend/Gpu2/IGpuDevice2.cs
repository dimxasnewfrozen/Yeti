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
/// contracts (design D6 step 2), created through <see cref="V1"/> until the bindless heap (A5) gives them heap indices.</para>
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

    /// <summary>Hands the frame's v1 command list to a v1 island (every resource is in its v1 resting state).</summary>
    ICommandList BeginIsland(string? name);

    /// <summary>Ends the island.</summary>
    void EndIsland();

    /// <summary>Records a GPU timestamp (only called with <see cref="GpuFeatures2.Timestamps"/>).</summary>
    void Timestamp(int query);

    /// <summary>The timestamps of the most recent completed frame (v1's <see cref="IGpuDevice.CompletedTimestamps"/>).</summary>
    ReadOnlySpan<GpuTimestamp> CompletedTimestamps { get; }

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
/// <b>Binding is transitional until step A5.</b> v2's binding model (the bindless heap, push constants, the frame ring
/// and per-draw storage) arrives with A5's shader interface v2. Until then passes draw with v1 pipelines and bind like v1
/// (<see cref="BindTextures"/>, <see cref="BindStorage"/>, <see cref="PushUniforms"/>), and the graph checks every bound
/// resource is declared. On the full tier v1 programs come out upright in v2's Y-down targets (the SDL3 toolchain's
/// SPIR-V negates clip Y, and v2 viewports aren't flipped); their depth stays standard until v2 programs bring reverse-Z.
/// </remarks>
internal interface ICommandEncoder
{
    /// <summary>The device's tier.</summary>
    GpuTier Tier { get; }

    /// <summary>
    /// Allocates <paramref name="bytes"/> from the frame's transient ring (the CPU-visible memory the GPU reads directly;
    /// on the native device the v1 shim's per-slot ring, D-077 A4) and returns the slice and the span to fill.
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

    /// <summary>Pushes a v1 uniform block (transitional until A5's push constants and frame ring).</summary>
    void PushUniforms(UniformBlock block);

    /// <summary>Draws non-indexed primitives.</summary>
    void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0);

    /// <summary>Draws indexed primitives.</summary>
    void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0);

    /// <summary>Draws with arguments from a buffer (a declared <see cref="GraphUsage.Indirect"/> read).</summary>
    void DrawIndirect(BufferSlice args, int drawCount = 1);

    /// <summary>Draws indexed with arguments from a buffer.</summary>
    void DrawIndexedIndirect(BufferSlice args, int drawCount = 1);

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
internal readonly record struct GraphRenderPass(
    string? Name, int ColorCount, GraphColorTarget Color0, GraphColorTarget Color1, GraphColorTarget Color2, GraphColorTarget Color3,
    GraphDepthTarget Depth, int Width, int Height, int Samples)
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

/// <summary>Contract v2 for any device.</summary>
internal static class GpuDevice2
{
    /// <summary>
    /// <paramref name="device"/>'s contract v2: the native device implements it itself (full tier); any other v1 device
    /// gets the generic portable adapter (portable tier).
    /// </summary>
    public static IGpuDevice2 For(IGpuDevice device) => device as IGpuDevice2 ?? new PortableGpuDevice(device);
}
