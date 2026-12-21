namespace Yeti.Backend;

/// <summary>The rules the render graph checks (design D5, Debugging: the graph validator), at compile time and as passes run.</summary>
internal enum GraphRule
{
    /// <summary>A declaration that makes no sense: an attachment outside a render pass, a storage write outside a compute pass, a copy outside a copy pass, a second depth attachment, an unknown resource.</summary>
    InvalidDeclaration,

    /// <summary>A transient resource read (or loaded as an attachment) before any pass wrote it: its contents are undefined.</summary>
    ReadBeforeWrite,

    /// <summary>A pass reads and writes one texture (a feedback loop): sampled or copied from while it is an attachment or copy destination.</summary>
    ReadWriteConflict,

    /// <summary>A pass writes an import declared <see cref="ImportFlags.ReadOnly"/>.</summary>
    WriteToReadOnly,

    /// <summary>A render pass whose attachments differ in size or sample count, or whose resolve target is multisampled.</summary>
    AttachmentMismatch,

    /// <summary>A transient resource no pass uses (a warning).</summary>
    UnusedResource,

    /// <summary>
    /// Something the device's tier can't do: a compute pass without compute (GL 3.3; the pass is skipped, as M22's compute
    /// features are, and this is a warning), or a read-only depth attachment that is also sampled on the portable tier.
    /// </summary>
    UnsupportedOnTier,

    /// <summary>
    /// The portable tier (SDL_gpu, D-076 S1): a buffer written in the frame is then consumed by two kinds of graphics read
    /// (vertex, index, indirect, storage) before its next write; SDL orders the write before one of them only.
    /// </summary>
    SecondConsumer,

    /// <summary>A pass binds a resource of this graph that it didn't declare (checked as the pass records).</summary>
    UndeclaredResource,

    /// <summary>
    /// A v2 pass on the full tier loads an attachment last written by a v1 island (or the other way round): v1 targets keep
    /// GL's row order, so islands own whole targets (D-077 A4) and a later v2 pass must overwrite, not load, them.
    /// </summary>
    MixedRowOrder,
}

/// <summary>One broken graph rule.</summary>
/// <param name="Rule">Which rule.</param>
/// <param name="Pass">The pass's name, or null for a resource-level finding.</param>
/// <param name="Message">What happened.</param>
internal readonly record struct GraphError(GraphRule Rule, string? Pass, string Message)
{
    /// <summary>Whether it is only a warning (the graph still runs): an unused transient, a compute pass skipped on a device without compute.</summary>
    public bool IsWarning => Rule is GraphRule.UnusedResource || (Rule == GraphRule.UnsupportedOnTier && Message.StartsWith(SkippedPrefix, StringComparison.Ordinal));

    /// <summary>How a skipped pass's message starts.</summary>
    internal const string SkippedPrefix = "skipped:";

    /// <inheritdoc />
    public override string ToString() => $"{Rule}{(Pass != null ? $" in '{Pass}'" : "")}: {Message}";
}

/// <summary>
/// The encoder a pass body gets: the device's, with every binding checked against the pass's declarations
/// (<see cref="GraphRule.UndeclaredResource"/>). Only resources of the graph are checked: textures and buffers the graph
/// never heard of (materials, meshes) are static data with no hazards within the frame.
/// </summary>
internal sealed class CheckedEncoder(RenderGraph graph) : ICommandEncoder
{
    private ICommandEncoder _inner = null!;

    /// <summary>Points the checker at the pass's device encoder.</summary>
    internal ICommandEncoder Wrap(ICommandEncoder inner)
    {
        _inner = inner;
        return this;
    }

    /// <inheritdoc />
    public GpuTier Tier => _inner.Tier;

    /// <inheritdoc />
    public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data) => _inner.Transient(bytes, usage, out data);

    /// <inheritdoc />
    public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1) => _inner.SetViewport(viewport, minDepth, maxDepth);

    /// <inheritdoc />
    public void SetScissor(in RectI? scissor) => _inner.SetScissor(scissor);

    /// <inheritdoc />
    public void ClearRect(in RectI rect, Color? color, float? depth) => _inner.ClearRect(rect, color, depth);

    /// <inheritdoc />
    public void BindPipeline(GpuPipeline pipeline) => _inner.BindPipeline(pipeline);

    /// <inheritdoc />
    public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers)
    {
        foreach (var b in buffers) graph.CheckDeclared(b.Buffer, "BindVertexBuffers");
        _inner.BindVertexBuffers(firstSlot, buffers);
    }

    /// <inheritdoc />
    public void BindIndexBuffer(BufferSlice buffer, IndexFormat format)
    {
        graph.CheckDeclared(buffer.Buffer, "BindIndexBuffer");
        _inner.BindIndexBuffer(buffer, format);
    }

    /// <inheritdoc />
    public void BindTextures(ReadOnlySpan<TextureBinding> textures)
    {
        foreach (var t in textures) graph.CheckDeclared(t.Texture, "BindTextures");
        _inner.BindTextures(textures);
    }

    /// <inheritdoc />
    public void BindStorage(ReadOnlySpan<StorageBinding> storage)
    {
        foreach (var s in storage)
        {
            if (s.IsTexture) graph.CheckDeclared(s.Texture, "BindStorage");
            else graph.CheckDeclared(s.Buffer, "BindStorage");
        }
        _inner.BindStorage(storage);
    }

    /// <inheritdoc />
    public void PushUniforms(UniformBlock block) => _inner.PushUniforms(block);

    /// <inheritdoc />
    public void PushConstants(ReadOnlySpan<byte> data, int offset = 0) => _inner.PushConstants(data, offset);

    /// <inheritdoc />
    public void SetFrameConstants(in FrameConstants constants) => _inner.SetFrameConstants(constants);

    /// <inheritdoc />
    public void SetViewConstants(ReadOnlySpan<byte> data) => _inner.SetViewConstants(data);

    public void SetDrawRecord(BufferSlice record) => _inner.SetDrawRecord(record);

    /// <inheritdoc />
    /// <remarks>Each heap resource of this graph must be declared by the pass, as a bound one must.</remarks>
    public void UseHeap(ReadOnlySpan<HeapUse> uses)
    {
        foreach (var u in uses)
        {
            if (u.IsTexture) graph.CheckDeclared(u.Texture, "UseHeap");
            else if (u.IsStructure) graph.CheckDeclaredStructure(u.Structure, "UseHeap");
            else graph.CheckDeclared(u.Buffer, "UseHeap");
        }
        _inner.UseHeap(uses);
    }

    /// <inheritdoc />
    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0) =>
        _inner.Draw(vertexCount, instanceCount, firstVertex, firstInstance);

    /// <inheritdoc />
    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0) =>
        _inner.DrawIndexed(indexCount, instanceCount, firstIndex, baseVertex, firstInstance);

    /// <inheritdoc />
    public void DrawIndirect(BufferSlice args, int drawCount = 1)
    {
        graph.CheckDeclared(args.Buffer, "DrawIndirect");
        _inner.DrawIndirect(args, drawCount);
    }

    /// <inheritdoc />
    public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1)
    {
        graph.CheckDeclared(args.Buffer, "DrawIndexedIndirect");
        _inner.DrawIndexedIndirect(args, drawCount);
    }

    /// <inheritdoc />
    public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1) => _inner.DrawMeshTasks(groupsX, groupsY, groupsZ);

    public void SetShadingRate(ShadingRate rate, ShadingRateCombiner combiner = ShadingRateCombiner.Max) => _inner.SetShadingRate(rate, combiner);

    /// <inheritdoc />
    public void DrawIndexedIndirectCount(BufferSlice args, BufferSlice count, int maxDraws)
    {
        graph.CheckDeclared(args.Buffer, "DrawIndexedIndirectCount");
        graph.CheckDeclared(count.Buffer, "DrawIndexedIndirectCount");
        _inner.DrawIndexedIndirectCount(args, count, maxDraws);
    }

    /// <inheritdoc />
    /// <remarks>The structure (by its storage, when the device names one) must be a declared write of the pass.</remarks>
    public void BuildBottomLevel(GpuAccelerationStructure structure, bool update = false)
    {
        graph.CheckDeclaredStructure(structure, "BuildBottomLevel");
        _inner.BuildBottomLevel(structure, update);
    }

    /// <inheritdoc />
    public void BuildTopLevel(GpuAccelerationStructure structure, BufferSlice instances, int count, bool update = false)
    {
        graph.CheckDeclaredStructure(structure, "BuildTopLevel");
        graph.CheckDeclared(instances.Buffer, "BuildTopLevel");
        _inner.BuildTopLevel(structure, instances, count, update);
    }

    /// <inheritdoc />
    public void BindComputePipeline(GpuComputePipeline pipeline) => _inner.BindComputePipeline(pipeline);

    /// <inheritdoc />
    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1) => _inner.Dispatch(groupsX, groupsY, groupsZ);

    /// <inheritdoc />
    public void DispatchIndirect(BufferSlice args)
    {
        graph.CheckDeclared(args.Buffer, "DispatchIndirect");
        _inner.DispatchIndirect(args);
    }

    /// <inheritdoc />
    public void CopyTexture(in TextureCopy copy)
    {
        graph.CheckDeclared(copy.Source, "CopyTexture");
        graph.CheckDeclared(copy.Destination, "CopyTexture");
        _inner.CopyTexture(copy);
    }

    /// <inheritdoc />
    public void BlitTexture(GpuTexture source, in RectI sourceRect, GpuTexture destination, in RectI destinationRect, Filter filter, bool flipY)
    {
        graph.CheckDeclared(source, "BlitTexture");
        graph.CheckDeclared(destination, "BlitTexture");
        _inner.BlitTexture(source, sourceRect, destination, destinationRect, filter, flipY);
    }
}
