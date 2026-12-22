using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// Contract v2 on the native device, the full tier (D-077 A4; docs/design/native-vulkan.md D4): render graphs run inside
/// the open v1 frame and record straight into the frame's command buffer, with the graph's derived synchronization2
/// barriers and none of the v1 contract's resting-layout brackets.
/// </summary>
/// <remarks>
/// <para><b>Shared resources:</b> a graph's textures and buffers are the device's own objects (one handle space, design D6
/// step 2). Each texture's <see cref="NativeTexture.Layout"/> follows the graph's barriers while a graph runs, and
/// descriptors name it; the graph's final barriers return everything to its resting layout, so v1 code before and after
/// a graph (and v1 islands inside one) see what the device always promised.</para>
/// <para><b>Conventions:</b> v2 passes are Y-down (top row first, top-left rectangles, unflipped viewports), so the SDL3
/// toolchain's SPIR-V drawn in them comes out upright, with the pipeline variant whose front face is inverted back
/// (<see cref="NativePipeline.Natives"/>). Reverse-Z is the convention (<see cref="GpuConventions2.Full"/>): v2 programs (A5,
/// <c>VulkanGpuDevice.Bindless.cs</c>) draw with it, and so do v1 programs in v2 passes (A6, D-077 A5 answer 1: an
/// inverted depth range and a flipped compare in their upright variants).</para>
/// <para><b>The window (A4's frame wiring):</b> the frame's end runs a small graph: the MSAA resolve (when the last window
/// pass didn't resolve) and the present blit into the swapchain image, with derived barriers, the swapchain image
/// imported from undefined and handed to presentation. Since A6b the frame recorder draws the window's passes on the back
/// buffer as graph passes too (<see cref="TryGetWindowTargets"/>), and the back buffer is top row first (no flip).</para>
/// </remarks>
internal sealed unsafe partial class VulkanGpuDevice : IGpuDevice2, ICommandListV2, ITransientMemory
{
    /// <summary>The present graph's timestamp queries (clear of the default graph base and the profiler's ids).</summary>
    internal const int PresentTimestampBase = RenderGraph.DefaultTimestampBase + (1 << 12);

    private static readonly Action<GraphContext, object?> PresentBody = static (context, state) => ((VulkanGpuDevice)state!).BlitWindow(context);

    private NativeEncoder? _nativeEncoder;
    private bool _upright; // a v2 graph render pass: Y-down viewports, upright pipeline variants
    private bool _graphRender; // a graph render pass (upright, or in v1's conventions: M23 A6's recorded v1 work)
    private bool _graphCompute, _graphDependent, _graphCopy;
    private RenderGraph? _presentGraph;
    private GraphTexture _presentSource, _presentWindow;
    private GpuTexture[] _swapchainTextures = [];
    private int _swapchainGeneration = -1;

    /// <inheritdoc />
    public IGpuDevice V1 => this;

    /// <inheritdoc />
    public GpuCaps2 Caps2 { get; }

    /// <inheritdoc />
    public GpuConventions2 Conventions2 => GpuConventions2.Full;

    /// <summary>The graph that presents the window each frame (tests read its barriers).</summary>
    internal RenderGraph? PresentGraph => _presentGraph;

    private NativeEncoder Encoder2 => _nativeEncoder ??= new NativeEncoder(this);

    /// <inheritdoc />
    /// <remarks>One <c>vkCmdPipelineBarrier2</c> for the lot: image barriers (each texture's current layout updated) and whole-buffer barriers.</remarks>
    public void Barriers(ReadOnlySpan<GraphBarrier> barriers)
    {
        if (!_inFrame) throw new InvalidOperationException("Graph barriers outside a frame.");
        if (_inPass || _inCompute) throw new InvalidOperationException("Graph barriers inside a pass.");
        const int chunk = 32;
        var images = stackalloc VkImageMemoryBarrier2[chunk];
        var buffers = stackalloc VkBufferMemoryBarrier2[chunk];
        var memory = stackalloc VkMemoryBarrier2[chunk];
        const GraphAccess structureAccess = GraphAccess.AccelerationStructureRead | GraphAccess.AccelerationStructureWrite;
        for (var start = 0; start < barriers.Length; start += chunk)
        {
            int imageCount = 0, bufferCount = 0, memoryCount = 0;
            for (var i = start; i < Math.Min(barriers.Length, start + chunk); i++)
            {
                var b = barriers[i];
                if (b.IsBuffer && ((b.SrcAccess | b.DstAccess) & structureAccess) != 0)
                {
                    // M23b B1: an acceleration structure's barrier is a global one (the structures' recommended form).
                    memory[memoryCount++] = new VkMemoryBarrier2
                    {
                        srcStageMask = GraphVk.Stage(b.SrcStage, _meshShaders),
                        srcAccessMask = GraphVk.Access(b.SrcAccess),
                        dstStageMask = GraphVk.Stage(b.DstStage, _meshShaders),
                        dstAccessMask = GraphVk.Access(b.DstAccess),
                    };
                    continue;
                }
                if (b.IsBuffer)
                {
                    buffers[bufferCount++] = new VkBufferMemoryBarrier2
                    {
                        srcStageMask = GraphVk.Stage(b.SrcStage, _meshShaders),
                        srcAccessMask = GraphVk.Access(b.SrcAccess),
                        dstStageMask = GraphVk.Stage(b.DstStage, _meshShaders),
                        dstAccessMask = GraphVk.Access(b.DstAccess),
                        srcQueueFamilyIndex = QueueFamilyIgnored,
                        dstQueueFamilyIndex = QueueFamilyIgnored,
                        buffer = _buffers.Get(b.Buffer.Value).Native.Handle,
                        offset = 0,
                        size = VK_WHOLE_SIZE,
                    };
                    continue;
                }
                var t = _textures.Get(b.Texture.Value);
                var to = GraphVk.Layout(b.To);
                images[imageCount++] = ImageBarrier(t, new Transition(GraphVk.Layout(b.From), to, GraphVk.Stage(b.SrcStage, _meshShaders), GraphVk.Access(b.SrcAccess),
                    GraphVk.Stage(b.DstStage, _meshShaders), GraphVk.Access(b.DstAccess)));
                t.Layout = to;
            }
            var dependency = new VkDependencyInfo
            {
                memoryBarrierCount = (uint)memoryCount,
                pMemoryBarriers = memory,
                imageMemoryBarrierCount = (uint)imageCount,
                pImageMemoryBarriers = images,
                bufferMemoryBarrierCount = (uint)bufferCount,
                pBufferMemoryBarriers = buffers,
            };
            _api.vkCmdPipelineBarrier2(_cmd, &dependency);
        }
    }

    /// <inheritdoc />
    /// <remarks>Begins dynamic rendering at once, with the layouts the graph's barriers left the attachments in.</remarks>
    public ICommandEncoder BeginRender(in GraphRenderPass pass)
    {
        if (!_inFrame) throw new InvalidOperationException("A graph render pass outside a frame.");
        if (_inPass || _inCompute) throw new InvalidOperationException("A graph render pass inside another pass.");
        Array.Clear(_passColor);
        Array.Clear(_passResolve);
        _passDepth = null;
        _passWindow = false;
        var colors = stackalloc VkRenderingAttachmentInfo[4];
        for (var i = 0; i < pass.ColorCount; i++)
        {
            var c = pass.Color(i);
            if (c.Texture.IsNull)
            {
                colors[i] = new VkRenderingAttachmentInfo { imageView = default };
                continue;
            }
            var t = _textures.Get(c.Texture.Value);
            if (c.Texture == _backColor) _windowResolved = false; // the window's pass on the graph (A6b): the present resolves it again
            var resolve = c.Resolve.IsNull ? null : _textures.Get(c.Resolve.Value);
            _passColor[i] = t;
            _passResolve[i] = resolve;
            _passLoad[i] = NativeFormats.Load(c.Load);
            _passStore[i] = c.Store == StoreOp.DontCare || c.Store == StoreOp.Resolve ? VkAttachmentStoreOp.DontCare : VkAttachmentStoreOp.Store;
            _passClear[i] = NativeFormats.ClearColor(c.Clear);
            colors[i] = new VkRenderingAttachmentInfo
            {
                imageView = t.Attachment, imageLayout = t.Layout, loadOp = _passLoad[i], storeOp = _passStore[i], clearValue = _passClear[i],
            };
            if (resolve != null)
            {
                colors[i].resolveMode = VkResolveModeFlags.Average;
                colors[i].resolveImageView = resolve.Attachment;
                colors[i].resolveImageLayout = resolve.Layout;
            }
        }
        var depth = default(VkRenderingAttachmentInfo);
        if (!pass.Depth.Texture.IsNull)
        {
            var d = _textures.Get(pass.Depth.Texture.Value);
            _passDepth = d;
            _depthLoad = pass.Depth.ReadOnly ? VkAttachmentLoadOp.Load : NativeFormats.Load(pass.Depth.Load);
            // A read-only depth attachment stores nothing (STORE would be a write in a read-only layout).
            _depthStore = pass.Depth.ReadOnly ? VkAttachmentStoreOp.None : pass.Depth.Store == StoreOp.DontCare ? VkAttachmentStoreOp.DontCare : VkAttachmentStoreOp.Store;
            // A v1-conventions pass (the frame recorder's v1 work) clears to v1's standard depth: stored reversed (A6b).
            _depthClear = pass.V1Conventions ? Conventions.StoredDepth(pass.Depth.Clear) : pass.Depth.Clear;
            depth = new VkRenderingAttachmentInfo
            {
                imageView = d.Attachment, imageLayout = d.Layout, loadOp = _depthLoad, storeOp = _depthStore, clearValue = new VkClearValue(_depthClear, 0),
            };
        }
        _passColors = pass.ColorCount;
        _passOnWindow = pass.ColorCount > 0 && pass.Color0.Texture == _backColor; // the window's pass on the graph (A6b)
        (_passWidth, _passHeight, _passSamples) = (pass.Width, pass.Height, Math.Max(1, pass.Samples));
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, (uint)_passWidth, (uint)_passHeight),
            layerCount = 1,
            colorAttachmentCount = (uint)_passColors,
            pColorAttachments = colors,
            pDepthAttachment = _passDepth != null ? &depth : null,
        };
        // M23b B4: the shading-rate image, in the layout the graph's barrier left it in. Only in a pass with a depth
        // attachment: NVIDIA's driver (560.94, RTX 4060) reads a depth-less pass's image as zeros and zeroes it (found by the
        // device self-test), so there the draws' own rates apply alone (the engine's camera passes always have depth).
        var rates = new VkRenderingFragmentShadingRateAttachmentInfoKHR();
        _passRates = null;
        if (!pass.ShadingRate.IsNull && VrsOn && _passDepth != null)
        {
            var r = _textures.Get(pass.ShadingRate.Value);
            _passRates = r;
            rates = new VkRenderingFragmentShadingRateAttachmentInfoKHR
            {
                imageView = r.Attachment,
                imageLayout = r.Layout,
                shadingRateAttachmentTexelSize = new VkExtent2D((uint)Caps2.ShadingRateTexelSize, (uint)Caps2.ShadingRateTexelSize),
            };
            rendering.pNext = &rates;
        }
        _api.vkCmdBeginRendering(_cmd, &rendering);
        ResetShadingRate();
        _inPass = true;
        _begun = true;
        _graphRender = true;
        _upright = !pass.V1Conventions; // v1's conventions: standard depth, stored reversed (ApplyViewport)
        _viewport = new RectI(0, 0, _passWidth, _passHeight);
        (_minDepth, _maxDepth) = (0, 1);
        _scissor = null;
        _pipeline = null;
        ForgetBindings();
        ResetV2();
        ApplyViewport();
        ApplyScissor();
        return Encoder2;
    }

    /// <inheritdoc />
    public void EndRender()
    {
        if (!_inPass || !_graphRender) throw new InvalidOperationException("EndRender without a graph render pass.");
        _api.vkCmdEndRendering(_cmd);
        _inPass = false;
        _begun = false;
        _passRates = null;
        _upright = false;
        _graphRender = false;
        _pipeline = null;
    }

    /// <inheritdoc />
    /// <remarks>No barriers around it (the graph's); between dispatches only when they depend on each other.</remarks>
    public ICommandEncoder BeginCompute(in GraphComputePass pass)
    {
        OpenCompute(pass.Writes, pass.Name);
        ResetV2();
        _graphCompute = true;
        _graphDependent = pass.DependentDispatches;
        return Encoder2;
    }

    /// <inheritdoc />
    public void EndCompute()
    {
        if (!_inCompute || !_graphCompute) throw new InvalidOperationException("EndCompute without a graph compute pass.");
        CloseCompute();
        _graphCompute = false;
    }

    /// <inheritdoc />
    public ICommandEncoder BeginCopy(string? name)
    {
        RequireOutsidePass("A graph copy pass");
        _graphCopy = true;
        return Encoder2;
    }

    /// <inheritdoc />
    public void EndCopy() => _graphCopy = false;

    /// <inheritdoc />
    /// <remarks>The device's back buffer (A6b): top row first like every camera image, presented without a flip.</remarks>
    public bool TryGetWindowTargets(out GpuTexture color, out GpuTexture depth)
    {
        color = _backColor;
        depth = _backDepth;
        return !color.IsNull;
    }

    /// <inheritdoc />
    /// <remarks>The device itself: the graph returned every resource to rest before it, and the island's v1 calls bracket themselves.</remarks>
    public ICommandList BeginIsland(string? name)
    {
        RequireOutsidePass("A v1 island");
        return this;
    }

    /// <inheritdoc />
    public void EndIsland()
    {
        if (_inPass || _inCompute) throw new InvalidOperationException("A v1 island ended inside a pass it began.");
    }

    /// <inheritdoc />
    void IGpuDevice2.Timestamp(int query) => _device.WriteTimestamp(query);

    /// <inheritdoc />
    public void PushLabel(string name) => PushDebugGroup(name);

    /// <inheritdoc />
    public void PopLabel() => PopDebugGroup();

    /// <summary>A graph copy pass's copy: the graph put both textures in their copy layouts.</summary>
    private void GraphCopy(in TextureCopy copy)
    {
        if (!_graphCopy) throw new InvalidOperationException("CopyTexture outside a graph copy pass.");
        RecordCopy(_cmd, copy, barriers: false);
    }

    /// <summary>A graph copy pass's blit (<c>vkCmdBlitImage</c>), scaled with <paramref name="filter"/> and flipped vertically when asked.</summary>
    private void GraphBlit(GpuTexture source, in RectI from, GpuTexture destination, in RectI to, Filter filter, bool flipY)
    {
        if (!_graphCopy) throw new InvalidOperationException("BlitTexture outside a graph copy pass.");
        var s = _textures.Get(source.Value);
        var d = _textures.Get(destination.Value);
        var blit = new VkImageBlit
        {
            srcSubresource = new VkImageSubresourceLayers(s.Aspect, 0, 0, 1),
            dstSubresource = new VkImageSubresourceLayers(d.Aspect, 0, 0, 1),
        };
        blit.srcOffsets[0] = new VkOffset3D(from.X, flipY ? from.Y + from.Height : from.Y, 0);
        blit.srcOffsets[1] = new VkOffset3D(from.X + from.Width, flipY ? from.Y : from.Y + from.Height, 1);
        blit.dstOffsets[0] = new VkOffset3D(to.X, to.Y, 0);
        blit.dstOffsets[1] = new VkOffset3D(to.X + to.Width, to.Y + to.Height, 1);
        _api.vkCmdBlitImage(_cmd, s.Image, s.Layout, d.Image, d.Layout, 1, &blit, filter == Filter.Linear ? VkFilter.Linear : VkFilter.Nearest);
    }

    // ------------------------------------------------------------------ the window, through a graph

    /// <summary>
    /// Presents the back buffer through a graph: the MSAA resolve when the last window pass didn't resolve, then the blit
    /// into the swapchain image (not flipped since A6b: the back buffer is top row first, as the graph's row order
    /// tracks), with derived barriers. The swapchain image enters from undefined and leaves in the present layout; the
    /// acquire semaphore is waited for at the transfer stage.
    /// </summary>
    private void PresentThroughGraph()
    {
        var graph = _presentGraph ??= new RenderGraph(PresentTimestampBase);
        graph.Reset();
        var color = _textures.Get(_backColor.Value);
        var back = graph.Import(_backColor, color.Desc, "back buffer");
        var source = back;
        if (_backSamples > 1)
        {
            var resolve = graph.Import(_backResolve, _textures.Get(_backResolve.Value).Desc, "back buffer resolve");
            if (!_windowResolved) graph.AddRenderPass("window resolve", null).Color(back, LoadOp.Load, StoreOp.Store, resolve: resolve);
            source = resolve;
        }
        var swapchain = SwapchainTexture();
        _presentSource = source;
        _presentWindow = graph.Import(swapchain, _textures.Get(swapchain.Value).Desc, "swapchain", ImportFlags.Discard | ImportFlags.Present);
        graph.AddCopyPass("present", PresentBody, this).CopyFrom(source).CopyTo(_presentWindow);
        if (!graph.Compile(Caps2)) throw new InvalidOperationException("The present graph is invalid: " + graph.Errors[0]);
        graph.Execute(this);
        if (_backSamples > 1) _windowResolved = true;
        _device.SwapchainPresented(VkPipelineStageFlags2.AllTransfer);
    }

    private void BlitWindow(GraphContext context)
    {
        var extent = _frame.Extent;
        var same = _backWidth == (int)extent.width && _backHeight == (int)extent.height;
        var flip = context.TopRowFirst(_presentSource) != Conventions2.TopRowFirst; // the swapchain presents row 0 at the top
        if (flip) context.MarkFlipped();
        context.Encoder.BlitTexture(context.Texture(_presentSource), new RectI(0, 0, _backWidth, _backHeight), context.Texture(_presentWindow),
            new RectI(0, 0, (int)extent.width, (int)extent.height), same ? Filter.Nearest : Filter.Linear, flip);
    }

    /// <summary>The frame's swapchain image as a texture the device doesn't own (made once per image and swapchain).</summary>
    private GpuTexture SwapchainTexture()
    {
        var swapchain = _device.Swapchain!;
        if (_swapchainGeneration != swapchain.Generation || _swapchainTextures.Length != swapchain.Images.Length)
        {
            foreach (var t in _swapchainTextures)
                if (!t.IsNull) _textures.Destroy(t.Value, Frame);
            _swapchainTextures = new GpuTexture[swapchain.Images.Length];
            _swapchainGeneration = swapchain.Generation;
        }
        var index = _frame.ImageIndex;
        if (_swapchainTextures[index].IsNull)
        {
            var extent = swapchain.Extent;
            var record = new NativeTexture
            {
                Image = swapchain.Images[index],
                View = swapchain.Views[index],
                Attachment = swapchain.Views[index],
                Desc = new TextureDesc((int)extent.width, (int)extent.height, TextureFormat.Rgba8, TextureUsage.RenderTarget, Name: "swapchain"),
                Format = swapchain.Format,
                Aspect = VkImageAspectFlags.Color,
                Resting = VkImageLayout.PresentSrcKHR,
                Layout = VkImageLayout.Undefined,
                Owned = false,
            };
            _swapchainTextures[index] = new GpuTexture(_textures.Add(record));
        }
        return _swapchainTextures[index];
    }

    /// <summary>The v2 encoder: the device's recording, in graph mode (no barriers of its own, Y-down passes).</summary>
    private sealed class NativeEncoder(VulkanGpuDevice device) : ICommandEncoder
    {
        public GpuTier Tier => GpuTier.Full;

        public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data) => device.Transient(bytes, usage, out data);

        public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1) => device.SetViewport(viewport, minDepth, maxDepth);

        public void SetScissor(in RectI? scissor) => device.SetScissor(scissor);

        public void ClearRect(in RectI rect, Color? color, float? depth) => device.ClearRect(rect, color, depth);

        public void BindPipeline(GpuPipeline pipeline) => device.BindPipeline(pipeline);

        public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers) => device.BindVertexBuffers(firstSlot, buffers);

        public void BindIndexBuffer(BufferSlice buffer, IndexFormat format) => device.BindIndexBuffer(buffer, format);

        public void BindTextures(ReadOnlySpan<TextureBinding> textures) => device.BindTextures(textures);

        public void BindStorage(ReadOnlySpan<StorageBinding> storage) => device.BindStorage(storage);

        public void PushUniforms(UniformBlock block) => device.PushUniforms(block);

        public void PushConstants(ReadOnlySpan<byte> data, int offset = 0) => device.SetPushConstants(data, offset);

        public void SetFrameConstants(in FrameConstants constants) => device.SetFrame(constants);

        public void SetViewConstants(ReadOnlySpan<byte> data) => device.SetFrameData(data);

        public void SetDrawRecord(BufferSlice record) => device.SetDrawRecord(record);

        public void UseHeap(ReadOnlySpan<HeapUse> uses) => device.CheckHeapUses(uses);

        public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0) =>
            device.Draw(vertexCount, instanceCount, firstVertex, firstInstance);

        public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0) =>
            device.DrawIndexed(indexCount, instanceCount, firstIndex, baseVertex, firstInstance);

        public void DrawIndirect(BufferSlice args, int drawCount = 1) => device.DrawIndirect(args, drawCount);

        public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1) => device.DrawIndexedIndirect(args, drawCount);

        public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1) => device.DrawMeshTasks(groupsX, groupsY, groupsZ);

        public void SetShadingRate(ShadingRate rate, ShadingRateCombiner combiner = ShadingRateCombiner.Max) => device.SetShadingRate(rate, combiner);

        public void DrawIndexedIndirectCount(BufferSlice args, BufferSlice count, int maxDraws) => device.DrawIndexedIndirectCount(args, count, maxDraws);

        public void BindComputePipeline(GpuComputePipeline pipeline) => device.BindComputePipeline(pipeline);

        public void BuildBottomLevel(GpuAccelerationStructure structure, bool update = false) => device.BuildBottomLevel(structure, update);

        public void BuildTopLevel(GpuAccelerationStructure structure, BufferSlice instances, int count, bool update = false) =>
            device.BuildTopLevel(structure, instances, count, update);

        public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1) => device.Dispatch(groupsX, groupsY, groupsZ);

        public void DispatchIndirect(BufferSlice args) => device.DispatchIndirect(args);

        public void CopyTexture(in TextureCopy copy) => device.GraphCopy(copy);

        public void BlitTexture(GpuTexture source, in RectI sourceRect, GpuTexture destination, in RectI destinationRect, Filter filter, bool flipY) =>
            device.GraphBlit(source, sourceRect, destination, destinationRect, filter, flipY);
    }
}
