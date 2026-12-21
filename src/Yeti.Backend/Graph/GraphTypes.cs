namespace Yeti.Backend;

/// <summary>A texture in a <see cref="RenderGraph"/>: imported (persistent) or transient (made by the graph). Default = none.</summary>
/// <param name="Id">The graph's resource index plus one.</param>
internal readonly record struct GraphTexture(int Id)
{
    /// <summary>Whether this names a resource.</summary>
    public bool IsValid => Id > 0;
}

/// <summary>A buffer in a <see cref="RenderGraph"/>: imported or transient. Default = none.</summary>
/// <param name="Id">The graph's resource index plus one.</param>
internal readonly record struct GraphBuffer(int Id)
{
    /// <summary>Whether this names a resource.</summary>
    public bool IsValid => Id > 0;
}

/// <summary>What a graph pass does (design D5, Passes).</summary>
internal enum GraphPassKind : byte
{
    /// <summary>A render pass: attachments, draws.</summary>
    Render,

    /// <summary>A compute pass: declared storage writes, dispatches.</summary>
    Compute,

    /// <summary>Copies and blits between textures.</summary>
    Copy,

    /// <summary>
    /// A v1 island (design D6 step 3): v1 code that hasn't moved to v2 runs inside the graph with the v1 command list. Its
    /// reads and writes are declared by hand; it owns whole targets (it begins and ends its own v1 passes, in v1's
    /// conventions). The graph returns every resource to the v1 device's resting state before it and assumes nothing
    /// after it.
    /// </summary>
    Island,

    /// <summary>A clear of one target (<see cref="RenderGraph.AddClear(string, GraphTexture, Color)"/>): folded into the next pass's load operation when it can be.</summary>
    Clear,
}

/// <summary>How a pass uses a resource it declares (design D5: sampled, storage, attachment, indirect, vertex, ...).</summary>
internal enum GraphUsage : byte
{
    /// <summary>Read through a sampler (any shader stage of the pass).</summary>
    Sampled,

    /// <summary>Read as a read-only storage buffer or image.</summary>
    StorageRead,

    /// <summary>
    /// Written (and possibly read) as storage by a compute pass; or (M23b B0) a storage buffer written by a render pass's
    /// shaders (the meshlet task stage's visibility), on the full tier.
    /// </summary>
    StorageWrite,

    /// <summary>A colour attachment (written; read too when it loads).</summary>
    ColorAttachment,

    /// <summary>The depth attachment, tested and written (read too when it loads).</summary>
    DepthAttachment,

    /// <summary>The depth attachment, tested only: read-only (it may also be sampled in the pass on the full tier).</summary>
    DepthRead,

    /// <summary>The resolve target of a multisampled colour attachment.</summary>
    Resolve,

    /// <summary>The source of a copy or blit.</summary>
    CopySource,

    /// <summary>The destination of a copy or blit.</summary>
    CopyDestination,

    /// <summary>Vertex streams.</summary>
    Vertex,

    /// <summary>Indices.</summary>
    Index,

    /// <summary>Indirect draw or dispatch arguments.</summary>
    Indirect,

    /// <summary>Uniform data.</summary>
    Uniform,

    /// <summary>Read in any way by a v1 island (it declares by hand; the graph only orders around it).</summary>
    IslandRead,

    /// <summary>Written in any way by a v1 island.</summary>
    IslandWrite,

    /// <summary>
    /// A buffer an acceleration-structure build reads (M23b B1): a bottom level's vertex or index buffer, a top level's
    /// instances. Compute passes.
    /// </summary>
    AccelerationStructureInput,

    /// <summary>
    /// An acceleration structure built, refitted or compacted into (M23b B1; its storage, <see cref="IGpuDevice2.StorageOf"/>).
    /// Compute passes.
    /// </summary>
    AccelerationStructureWrite,

    /// <summary>
    /// An acceleration structure traced by ray queries (compute and render passes), or read by a build in a compute pass
    /// (a top level's bottom levels).
    /// </summary>
    AccelerationStructureRead,

    /// <summary>
    /// The shading-rate attachment of a render pass (M23b B4, <see cref="GpuFeatures2.VariableRateShading"/>): read by the
    /// rasterizer in the fragment-shading-rate stage, in its own layout. Full tier only.
    /// </summary>
    ShadingRateAttachment,
}

/// <summary>Pipeline stages, backend-agnostic: the synchronization2 stages the graph's barriers name (the native device maps them one to one).</summary>
[Flags]
internal enum GraphStage
{
    /// <summary>No stage.</summary>
    None = 0,

    /// <summary>Reading indirect arguments.</summary>
    DrawIndirect = 1 << 0,

    /// <summary>Vertex and index fetch.</summary>
    VertexInput = 1 << 1,

    /// <summary>Vertex shaders.</summary>
    VertexShader = 1 << 2,

    /// <summary>Fragment shaders.</summary>
    FragmentShader = 1 << 3,

    /// <summary>Early depth tests.</summary>
    EarlyFragmentTests = 1 << 4,

    /// <summary>Late depth tests and writes.</summary>
    LateFragmentTests = 1 << 5,

    /// <summary>Colour attachment writes, blending and resolves.</summary>
    ColorAttachmentOutput = 1 << 6,

    /// <summary>Compute shaders.</summary>
    ComputeShader = 1 << 7,

    /// <summary>Copies, blits and clears outside passes.</summary>
    Transfer = 1 << 8,

    /// <summary>Every stage (what the v1 world around the graph may do).</summary>
    AllCommands = 1 << 9,

    /// <summary>Acceleration-structure builds, updates and copies (M23b B1).</summary>
    AccelerationStructureBuild = 1 << 10,

    /// <summary>The rasterizer reading a render pass's shading-rate attachment (M23b B4).</summary>
    FragmentShadingRateAttachment = 1 << 11,
}

/// <summary>Memory accesses, backend-agnostic (synchronization2 access flags).</summary>
[Flags]
internal enum GraphAccess
{
    /// <summary>No access (an execution dependency only).</summary>
    None = 0,

    /// <summary>Indirect argument reads.</summary>
    IndirectRead = 1 << 0,

    /// <summary>Index reads.</summary>
    IndexRead = 1 << 1,

    /// <summary>Vertex attribute reads.</summary>
    VertexAttributeRead = 1 << 2,

    /// <summary>Uniform reads.</summary>
    UniformRead = 1 << 3,

    /// <summary>Sampled image reads.</summary>
    ShaderSampledRead = 1 << 4,

    /// <summary>Storage reads.</summary>
    ShaderStorageRead = 1 << 5,

    /// <summary>Storage writes.</summary>
    ShaderStorageWrite = 1 << 6,

    /// <summary>Colour attachment reads (load, blending).</summary>
    ColorAttachmentRead = 1 << 7,

    /// <summary>Colour attachment writes.</summary>
    ColorAttachmentWrite = 1 << 8,

    /// <summary>Depth attachment reads.</summary>
    DepthStencilRead = 1 << 9,

    /// <summary>Depth attachment writes.</summary>
    DepthStencilWrite = 1 << 10,

    /// <summary>Copy and blit reads.</summary>
    TransferRead = 1 << 11,

    /// <summary>Copy and blit writes.</summary>
    TransferWrite = 1 << 12,

    /// <summary>Any read.</summary>
    MemoryRead = 1 << 13,

    /// <summary>Any write.</summary>
    MemoryWrite = 1 << 14,

    /// <summary>Acceleration-structure reads: ray queries, and builds reading bottom levels or a source to update or copy (M23b B1).</summary>
    AccelerationStructureRead = 1 << 15,

    /// <summary>Acceleration-structure writes: builds, updates and copies (M23b B1).</summary>
    AccelerationStructureWrite = 1 << 16,

    /// <summary>Shader reads of any kind: what an acceleration-structure build's reads of its input buffers are (M23b B1).</summary>
    ShaderRead = 1 << 17,

    /// <summary>Shading-rate attachment reads (M23b B4).</summary>
    FragmentShadingRateAttachmentRead = 1 << 18,

    /// <summary>Every write access above.</summary>
    AnyWrite = ShaderStorageWrite | ColorAttachmentWrite | DepthStencilWrite | TransferWrite | MemoryWrite | AccelerationStructureWrite,
}

/// <summary>Image layouts, backend-agnostic (the native device maps them to <c>VkImageLayout</c>; the portable tier has none).</summary>
internal enum GraphLayout : byte
{
    /// <summary>Contents undefined (a discarded or new image).</summary>
    Undefined,

    /// <summary>Every access (storage images rest here).</summary>
    General,

    /// <summary>A colour attachment or resolve target.</summary>
    ColorAttachment,

    /// <summary>A depth attachment, written.</summary>
    DepthAttachment,

    /// <summary>A read-only depth attachment, which shaders may sample at the same time.</summary>
    DepthReadOnly,

    /// <summary>Sampled by shaders.</summary>
    ShaderReadOnly,

    /// <summary>The source of a copy or blit.</summary>
    TransferSource,

    /// <summary>The destination of a copy or blit.</summary>
    TransferDestination,

    /// <summary>Handed to the presentation engine.</summary>
    Present,

    /// <summary>A render pass's shading-rate attachment (M23b B4: <c>FRAGMENT_SHADING_RATE_ATTACHMENT_OPTIMAL</c>).</summary>
    ShadingRateAttachment,
}

/// <summary>
/// One derived barrier (design D5, compile step 3): a resource leaves one state and enters another. Textures change
/// layout (or not); buffers have no layout. Produced by <see cref="RenderGraph.Compile"/> for the full tier; the native
/// device records it as a synchronization2 image or buffer barrier.
/// </summary>
/// <param name="Resource">The physical resource (an index into the graph's physical table).</param>
/// <param name="IsBuffer">Whether it is a buffer.</param>
/// <param name="From">The old layout (textures).</param>
/// <param name="To">The new layout (textures).</param>
/// <param name="SrcStage">The stages that must finish first.</param>
/// <param name="SrcAccess">The writes made available.</param>
/// <param name="DstStage">The stages that wait.</param>
/// <param name="DstAccess">The accesses the writes become visible to.</param>
internal readonly record struct GraphBarrier(
    int Resource, bool IsBuffer, GraphLayout From, GraphLayout To, GraphStage SrcStage, GraphAccess SrcAccess, GraphStage DstStage, GraphAccess DstAccess)
{
    /// <summary>The texture, filled in when the graph executes (default before).</summary>
    public GpuTexture Texture { get; init; }

    /// <summary>The buffer, filled in when the graph executes (default before).</summary>
    public GpuBuffer Buffer { get; init; }

    /// <summary>Whether it changes the layout.</summary>
    public bool IsTransition => !IsBuffer && From != To;
}

/// <summary>How an imported texture enters and leaves the graph.</summary>
[Flags]
internal enum ImportFlags
{
    /// <summary>Its contents matter; it rests in its v1 resting layout before and after the graph.</summary>
    None = 0,

    /// <summary>Its contents don't matter (the first use may start from undefined).</summary>
    Discard = 1 << 0,

    /// <summary>The graph must not write it.</summary>
    ReadOnly = 1 << 1,

    /// <summary>It leaves the graph handed to the presentation engine (the window's swapchain image).</summary>
    Present = 1 << 2,
}

/// <summary>
/// The v1 devices' resting layouts, shared with the native device's v1 shim (A3), so the graph imports shim textures in
/// the state they really rest in (D-077 A4: the graph imports v1 textures with the shim's resting layout).
/// </summary>
internal static class GraphLayouts
{
    /// <summary>
    /// The layout a v1 texture rests in between commands: <c>General</c> for storage textures, shader-read-only for sampled
    /// ones (depth too), and the attachment layout for render targets nothing samples (multisampled targets, the window's
    /// depth).
    /// </summary>
    public static GraphLayout Resting(in TextureDesc desc)
    {
        if ((desc.Usage & (TextureUsage.Storage | TextureUsage.ShadingRate)) != 0) return GraphLayout.General; // M23b B4: shading-rate images too
        var sampled = (desc.Usage & TextureUsage.Sampled) != 0 && Math.Max(1, desc.SampleCount) == 1;
        if (!sampled && (desc.Usage & TextureUsage.RenderTarget) != 0)
            return desc.Format.IsDepth() ? GraphLayout.DepthAttachment : GraphLayout.ColorAttachment;
        return GraphLayout.ShaderReadOnly;
    }

    /// <summary>Whether <paramref name="usage"/> writes the resource.</summary>
    public static bool Writes(GraphUsage usage) => usage is GraphUsage.StorageWrite or GraphUsage.ColorAttachment or GraphUsage.DepthAttachment
        or GraphUsage.Resolve or GraphUsage.CopyDestination or GraphUsage.IslandWrite or GraphUsage.AccelerationStructureWrite;

    /// <summary>
    /// The stages, accesses and layout of <paramref name="usage"/> in a pass of <paramref name="kind"/>, for a texture
    /// resting in <paramref name="resting"/> (<c>General</c> serves every access). <paramref name="loads"/>: an attachment
    /// that keeps its contents (it is read as well as written).
    /// </summary>
    public static (GraphStage Stage, GraphAccess Access, GraphLayout Layout) Of(GraphUsage usage, GraphPassKind kind, GraphLayout resting, bool loads)
    {
        var shaders = kind == GraphPassKind.Compute ? GraphStage.ComputeShader : GraphStage.VertexShader | GraphStage.FragmentShader;
        var general = resting == GraphLayout.General;
        GraphLayout L(GraphLayout layout) => general ? GraphLayout.General : layout;
        return usage switch
        {
            GraphUsage.Sampled => (shaders, GraphAccess.ShaderSampledRead, L(GraphLayout.ShaderReadOnly)),
            GraphUsage.StorageRead => (shaders, GraphAccess.ShaderStorageRead | GraphAccess.ShaderSampledRead, L(GraphLayout.ShaderReadOnly)),
            // A storage write's pass may also sample the texture's other mips (a mip chain built in one pass: M23 A6's recorded compute).
            GraphUsage.StorageWrite => (kind == GraphPassKind.Compute ? GraphStage.ComputeShader : shaders, GraphAccess.ShaderStorageRead | GraphAccess.ShaderStorageWrite | GraphAccess.ShaderSampledRead, GraphLayout.General),
            GraphUsage.ColorAttachment => (GraphStage.ColorAttachmentOutput,
                GraphAccess.ColorAttachmentWrite | (loads ? GraphAccess.ColorAttachmentRead : GraphAccess.None), L(GraphLayout.ColorAttachment)),
            GraphUsage.Resolve => (GraphStage.ColorAttachmentOutput, GraphAccess.ColorAttachmentWrite, L(GraphLayout.ColorAttachment)),
            GraphUsage.DepthAttachment => (GraphStage.EarlyFragmentTests | GraphStage.LateFragmentTests,
                GraphAccess.DepthStencilWrite | GraphAccess.DepthStencilRead, L(GraphLayout.DepthAttachment)),
            GraphUsage.DepthRead => (GraphStage.EarlyFragmentTests | GraphStage.LateFragmentTests, GraphAccess.DepthStencilRead, L(GraphLayout.DepthReadOnly)),
            GraphUsage.CopySource => (GraphStage.Transfer, GraphAccess.TransferRead, L(GraphLayout.TransferSource)),
            GraphUsage.CopyDestination => (GraphStage.Transfer, GraphAccess.TransferWrite, L(GraphLayout.TransferDestination)),
            GraphUsage.Vertex => (GraphStage.VertexInput, GraphAccess.VertexAttributeRead, resting),
            GraphUsage.Index => (GraphStage.VertexInput, GraphAccess.IndexRead, resting),
            GraphUsage.Indirect => (GraphStage.DrawIndirect, GraphAccess.IndirectRead, resting),
            GraphUsage.Uniform => (shaders, GraphAccess.UniformRead, resting),
            GraphUsage.IslandRead => (GraphStage.AllCommands, GraphAccess.MemoryRead, resting),
            // M23b B1: builds read their inputs as shader reads in the build stage; a structure written is also read (an
            // update's source); ray queries read in the pass's shader stages, a build reads bottom levels in its own stage.
            GraphUsage.AccelerationStructureInput => (GraphStage.AccelerationStructureBuild, GraphAccess.ShaderRead, resting),
            GraphUsage.AccelerationStructureWrite => (GraphStage.AccelerationStructureBuild,
                GraphAccess.AccelerationStructureWrite | GraphAccess.AccelerationStructureRead, resting),
            GraphUsage.AccelerationStructureRead => (shaders | GraphStage.AccelerationStructureBuild, GraphAccess.AccelerationStructureRead, resting),
            // M23b B4: always its own layout (General isn't one a shading-rate attachment may be in on every driver's fast path).
            GraphUsage.ShadingRateAttachment => (GraphStage.FragmentShadingRateAttachment, GraphAccess.FragmentShadingRateAttachmentRead, GraphLayout.ShadingRateAttachment),
            _ => (GraphStage.AllCommands, GraphAccess.MemoryRead | GraphAccess.MemoryWrite, resting), // IslandWrite
        };
    }
}
