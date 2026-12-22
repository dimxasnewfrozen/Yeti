using System.Runtime.CompilerServices;
using System.Text;
using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>The command list: records straight into the frame's command buffer (uploads into its pre buffer).</summary>
internal sealed unsafe partial class VulkanGpuDevice : ICommandList
{
    // The pass being recorded; it begins on the GPU (vkCmdBeginRendering) at its first command that needs it.
    private bool _inPass;
    private bool _begun;
    private bool _passWindow;
    private int _passColors, _passWidth, _passHeight, _passSamples;
    private readonly ShimTexture?[] _passColor = new ShimTexture?[4];
    private readonly ShimTexture?[] _passResolve = new ShimTexture?[4];
    private readonly VkAttachmentLoadOp[] _passLoad = new VkAttachmentLoadOp[4];
    private readonly VkAttachmentStoreOp[] _passStore = new VkAttachmentStoreOp[4];
    private readonly VkClearValue[] _passClear = new VkClearValue[4];
    private ShimTexture? _passDepth;
    private bool _passOnWindow; // the pass draws on the back buffer (a v1 window pass, or a graph pass on it: A6b)
    private VkAttachmentLoadOp _depthLoad;
    private VkAttachmentStoreOp _depthStore;
    private float _depthClear;

    // Viewport and scissor as set (applied when the pass begins).
    private RectI _viewport;
    private ViewportKind _viewportKind; // the applied viewport's kind (v1 flipped, v1 upright with reverse-Z, v2 upright)
    private float _minDepth, _maxDepth = 1;
    private RectI? _scissor;

    // What the next draw wants, and what the command buffer has.
    private ShimPipeline? _pipeline;
    private VkPipeline _pipelineBound;
    private ShimProgram? _programBound;
    private readonly (VkBuffer Buffer, ulong Offset)[] _vertexWanted = new (VkBuffer, ulong)[VertexLayout.MaxStreams];
    private readonly (VkBuffer Buffer, ulong Offset)[] _vertexBound = new (VkBuffer, ulong)[VertexLayout.MaxStreams + 1];
    private (VkBuffer Buffer, ulong Offset, VkIndexType Type) _indexWanted, _indexBound;
    private readonly ShimTexture?[] _unitTexture = new ShimTexture?[MaxUnits];
    private readonly VkSampler[] _unitSampler = new VkSampler[MaxUnits];
    private int _unitVersion;
    private (ShimProgram? Program, int Units, int Storage) _vertexSetBound, _fragmentSetBound;
    private ShimProgram? _uniformsBound;

    // Read-only storage by logical slot (BindStorage), shared by render and compute passes like the unit table.
    private readonly ShimTexture?[] _storageTexture = new ShimTexture?[StorageSlots.Count];
    private readonly ShimBuffer?[] _storageBuffer = new ShimBuffer?[StorageSlots.Count];
    private int _storageVersion;

    // The compute pass: its declared writes by slot, the pipeline wanted, and what is bound.
    private bool _inCompute;
    private bool _computeGroup;
    private readonly (ShimTexture? Texture, int Mip)[] _writeTexture = new (ShimTexture?, int)[StorageSlots.Count];
    private readonly ShimBuffer?[] _writeBuffer = new ShimBuffer?[StorageSlots.Count];
    private ShimCompute? _computePipeline;
    private VkPipeline _computeBound;
    private (ShimProgram? Program, int Units, int Storage) _computeReadBound;
    private ShimProgram? _computeWriteBound, _computeUniformsBound;
    private int _dispatches;

    private void BeginRecording()
    {
        Array.Clear(_storageTexture);
        Array.Clear(_storageBuffer);
        _storageVersion++;
        _inCompute = false;
        _computePipeline = null;
        _inPass = false;
        _pipeline = null;
        Array.Clear(_vertexWanted);
        _indexWanted = default;
        Array.Clear(_unitTexture);
        Array.Clear(_unitSampler);
        _unitVersion++;
        ForgetBindings();
        _computeBound = default;
        _computeReadBound = default;
        _computeWriteBound = null;
        _computeUniformsBound = null;
    }

    /// <summary>A new pass starts with nothing bound (as on SDL3, where bindings last one pass).</summary>
    private void ForgetBindings()
    {
        Array.Clear(_vertexBound);
        _indexBound = default;
        _pipelineBound = default;
        _programBound = null;
        _vertexSetBound = default;
        _fragmentSetBound = default;
        _uniformsBound = null;
        _graphicsSetsV2 = _computeSetsV2 = _pushValid = false;
    }

    // ------------------------------------------------------------------ uploads (into the pre command buffer)

    /// <inheritdoc />
    /// <remarks>Into the frame's pre command buffer. Inside a pass (a contract violation GL tolerates) it is still hoisted, and reported once.</remarks>
    public void UpdateBuffer(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        RequireUploadPosition("UpdateBuffer");
        RecordBufferUpload(buffer, offset, data);
    }

    /// <inheritdoc />
    public void UpdateTexture(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        RequireUploadPosition("UpdateTexture");
        RecordTextureUpload(texture, region, pixels);
    }

    /// <inheritdoc />
    /// <remarks>In place, in the frame's command buffer.</remarks>
    public void GenerateMipmaps(GpuTexture texture)
    {
        RequireOutsidePass("GenerateMipmaps");
        RecordMipmaps(_cmd, texture);
    }

    /// <inheritdoc />
    /// <remarks>In place, in the frame's command buffer.</remarks>
    public void CopyTexture(in TextureCopy copy)
    {
        RequireOutsidePass("CopyTexture");
        RecordCopy(_cmd, copy);
    }

    /// <inheritdoc />
    /// <remarks>A slice of the slot's mapped ring: the span is the memory the GPU reads, so nothing is copied.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public BufferSlice Transient(int bytes, BufferUsage usage, out Span<byte> data)
    {
        if (!_inFrame) throw new InvalidOperationException("Transient outside a frame.");
        // A uniform slice (M23b B0a: draw records) starts on the uniform alignment, with the uniform set's range after it.
        var (chunk, offset) = (usage & BufferUsage.Uniform) != 0
            ? RingAllocate(bytes, _uniformAlignment, bytes + UniformRange, out data)
            : RingAllocate(bytes, 16, 0, out data);
        return new BufferSlice(_slot.Chunks[chunk].Handle, (int)offset, bytes);
    }

    // ------------------------------------------------------------------ passes

    /// <inheritdoc />
    /// <remarks>Recorded now, begun on the GPU at the first command that needs it, so a whole-target clear first becomes the load operation.</remarks>
    public void BeginRenderPass(in RenderPassDesc pass)
    {
        if (!_inFrame) throw new InvalidOperationException("BeginRenderPass outside a frame.");
        if (_inPass) throw new InvalidOperationException("BeginRenderPass inside a render pass.");
        if (_inCompute) throw new InvalidOperationException("BeginRenderPass inside a compute pass.");
        Array.Clear(_passColor);
        Array.Clear(_passResolve);
        _passDepth = null;
        _passRates = null; // M23b B4: the v1 shim ignores RenderPassDesc.ShadingRate
        (_rate, _rateCombiner) = (ShadingRate.Rate1x1, ShadingRateCombiner.Max);
        _passWindow = pass.IsSwapchain;
        if (_passWindow)
        {
            var c = pass.Color0;
            SetColor(0, _textures.Get(_backColor.Value), c, null);
            _passColors = 1;
            SetDepth(_textures.Get(_backDepth.Value), pass.Depth);
            (_passWidth, _passHeight, _passSamples) = (_backWidth, _backHeight, _backSamples);
        }
        else
        {
            var sizeSet = false;
            _passSamples = 1;
            for (var i = 0; i < pass.ColorCount; i++)
            {
                var c = pass.Color(i);
                var t = _textures.Get(c.Texture.Value);
                var resolve = c.Store == StoreOp.Resolve && !c.Resolve.IsNull ? _textures.Get(c.Resolve.Value) : null;
                SetColor(i, t, c, resolve);
                if (!sizeSet) (_passWidth, _passHeight, _passSamples, sizeSet) = (t.Desc.Width, t.Desc.Height, Math.Max(1, t.Desc.SampleCount), true);
            }
            _passColors = pass.ColorCount;
            if (!pass.Depth.Texture.IsNull)
            {
                var d = _textures.Get(pass.Depth.Texture.Value);
                SetDepth(d, pass.Depth);
                if (!sizeSet) (_passWidth, _passHeight, _passSamples) = (d.Desc.Width, d.Desc.Height, Math.Max(1, d.Desc.SampleCount));
            }
        }
        _inPass = true;
        _begun = false;
        _passOnWindow = _passWindow;
        _viewport = new RectI(0, 0, _passWidth, _passHeight);
        (_minDepth, _maxDepth) = (0, 1);
        _scissor = null;
        _pipeline = null;
        ForgetBindings();
        ResetV2(); // M23 A6c: v2 draws in the shim's own passes (a frame drawn straight) start with zero push constants
    }

    private void SetColor(int i, ShimTexture texture, in ColorAttachment c, ShimTexture? resolve)
    {
        _passColor[i] = texture;
        _passResolve[i] = resolve;
        _passLoad[i] = ShimFormats.Load(c.Load);
        _passStore[i] = c.Store == StoreOp.DontCare || (c.Store == StoreOp.Resolve && resolve != null) ? VkAttachmentStoreOp.DontCare : VkAttachmentStoreOp.Store;
        _passClear[i] = ShimFormats.ClearColor(c.ClearColor);
    }

    private void SetDepth(ShimTexture texture, in DepthAttachment d)
    {
        _passDepth = texture;
        _depthLoad = ShimFormats.Load(d.Load);
        _depthStore = d.Store == StoreOp.DontCare ? VkAttachmentStoreOp.DontCare : VkAttachmentStoreOp.Store;
        _depthClear = Conventions.StoredDepth(d.ClearDepth); // v1's standard depth, stored reversed (A6b)
    }

    /// <summary>Begins the pass on the GPU: the attachments' barriers, <c>vkCmdBeginRendering</c>, the viewport and scissor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EnsureBegun()
    {
        if (_begun) return;
        var barriers = stackalloc VkImageMemoryBarrier2[9];
        var count = 0;
        var colors = stackalloc VkRenderingAttachmentInfo[4];
        for (var i = 0; i < _passColors; i++)
        {
            var t = _passColor[i]!;
            barriers[count++] = ImageBarrier(t, ShimBarriers.Begin(TextureAccess.ColorTarget, t.Resting));
            colors[i] = new VkRenderingAttachmentInfo
            {
                imageView = t.Attachment,
                imageLayout = ShimBarriers.LayoutFor(TextureAccess.ColorTarget, t.Resting),
                loadOp = _passLoad[i],
                storeOp = _passStore[i],
                clearValue = _passClear[i],
            };
            if (_passResolve[i] is { } r)
            {
                barriers[count++] = ImageBarrier(r, ShimBarriers.Begin(TextureAccess.ResolveTarget, r.Resting));
                colors[i].resolveMode = VkResolveModeFlags.Average;
                colors[i].resolveImageView = r.Attachment;
                colors[i].resolveImageLayout = ShimBarriers.LayoutFor(TextureAccess.ResolveTarget, r.Resting);
            }
        }
        var depth = default(VkRenderingAttachmentInfo);
        if (_passDepth is { } d)
        {
            barriers[count++] = ImageBarrier(d, ShimBarriers.Begin(TextureAccess.DepthTarget, d.Resting));
            depth = new VkRenderingAttachmentInfo
            {
                imageView = d.Attachment,
                imageLayout = ShimBarriers.LayoutFor(TextureAccess.DepthTarget, d.Resting),
                loadOp = _depthLoad,
                storeOp = _depthStore,
                clearValue = new VkClearValue(_depthClear, 0),
            };
        }
        Dependency(_cmd, barriers, count);
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, (uint)_passWidth, (uint)_passHeight),
            layerCount = 1,
            colorAttachmentCount = (uint)_passColors,
            pColorAttachments = colors,
            pDepthAttachment = _passDepth != null ? &depth : null,
        };
        _api.vkCmdBeginRendering(_cmd, &rendering);
        _begun = true;
        ApplyShadingRate(); // M23b B4: the shim's passes have no shading-rate image; the draws' own rates still apply
        if (_passWindow) _windowResolved = false;
        ApplyViewport();
        ApplyScissor();
    }

    /// <inheritdoc />
    /// <remarks>A pass that loads everything, draws nothing and resolves nothing is skipped; otherwise its stores and resolves run.</remarks>
    public void EndRenderPass()
    {
        if (!_inPass) throw new InvalidOperationException("EndRenderPass outside a render pass.");
        _inPass = false;
        _pipeline = null;
        if (!_begun)
        {
            var nothing = _passDepth == null || _depthLoad == VkAttachmentLoadOp.Load;
            for (var i = 0; i < _passColors && nothing; i++) nothing = _passLoad[i] == VkAttachmentLoadOp.Load && _passResolve[i] == null;
            if (nothing) return;
            EnsureBegun();
        }
        _api.vkCmdEndRendering(_cmd);
        _begun = false;
        var barriers = stackalloc VkImageMemoryBarrier2[9];
        var count = 0;
        for (var i = 0; i < _passColors; i++)
        {
            var t = _passColor[i]!;
            barriers[count++] = ImageBarrier(t, ShimBarriers.End(TextureAccess.ColorTarget, t.Resting));
            if (_passResolve[i] is { } r) barriers[count++] = ImageBarrier(r, ShimBarriers.End(TextureAccess.ResolveTarget, r.Resting));
        }
        if (_passDepth is { } d) barriers[count++] = ImageBarrier(d, ShimBarriers.End(TextureAccess.DepthTarget, d.Resting));
        Dependency(_cmd, barriers, count);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void SetViewport(in RectI viewport, float minDepth = 0, float maxDepth = 1)
    {
        _viewport = viewport;
        (_minDepth, _maxDepth) = (minDepth, maxDepth);
        if (_begun) ApplyViewport();
    }

    /// <inheritdoc />
    /// <remarks>Null is the whole target.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void SetScissor(in RectI? scissor)
    {
        _scissor = scissor;
        if (_begun) ApplyScissor();
    }

    private void ApplyViewport()
    {
        // v2 graph passes are Y-down (D-077 A4): the viewport isn't flipped, so the SDL3 toolchain's SPIR-V (clip Y negated)
        // comes out upright. v1 programs get reverse-Z everywhere (A6b; D-077 A5 answer 1): the depth range is inverted, so
        // their standard depth lands reversed on the depth targets they share with v2 programs, and their pipelines flip
        // the compare to match. In v1 passes (flipped viewports, only v1 programs) that holds before a pipeline is bound.
        // M23 A6c: v2 programs draw in v1-convention passes too (the frame recorder's passes, and the shim's own when a frame
        // is drawn straight), always through an upright viewport of the same rectangle: v2 clip space is Y-down, so they land
        // on the rows v1 programs' flipped clip Y and flipped viewport land on. Depth follows the pass: a v1-convention pass
        // holds v1's standard depth values, stored reversed by the inverted range, for v2 programs too, which is the finite-far
        // mapping (stored = 1 - standard, D-077 A6b decision 1) bit for bit as their v1 twins store it; a v2 pass's v2
        // programs write the full tier's depth themselves.
        _viewportKind = ViewportKindFor(_pipeline);
        var viewport = _viewportKind switch
        {
            ViewportKind.FlippedV1 => ShimFormats.Viewport(_viewport, _minDepth, _maxDepth, Conventions.ReverseZ),
            ViewportKind.UprightReversed => Conventions.ReverseZ ? ShimFormats.ReverseZViewport(_viewport, _minDepth, _maxDepth) : ShimFormats.UprightViewport(_viewport, _minDepth, _maxDepth),
            _ => ShimFormats.UprightViewport(_viewport, _minDepth, _maxDepth),
        };
        _api.vkCmdSetViewport(_cmd, 0, 1, &viewport);
    }

    /// <summary>How the viewport is set for a draw: by its program and the pass (no pipeline bound: the pass's v1 kind).</summary>
    private enum ViewportKind : byte
    {
        FlippedV1, // a v1 program in a v1-convention pass: flipped, depth range inverted for reverse-Z
        UprightReversed, // a v1 program in a v2 graph pass, or a v2 program in a v1-convention pass: upright, depth range inverted
        UprightV2, // a v2 program in a v2 graph pass: upright, its own depth
    }

    private ViewportKind ViewportKindFor(ShimPipeline? pipeline) =>
        pipeline is { Program.V2: true } ? (_upright ? ViewportKind.UprightV2 : ViewportKind.UprightReversed)
        : _upright ? ViewportKind.UprightReversed : ViewportKind.FlippedV1;

    private void ApplyScissor()
    {
        var rect = ShimFormats.Clip(_scissor ?? new RectI(0, 0, _passWidth, _passHeight), _passWidth, _passHeight);
        _api.vkCmdSetScissor(_cmd, 0, 1, &rect);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Before anything was drawn, a clear of the whole target becomes the pass's load operation; otherwise
    /// <c>vkCmdClearAttachments</c> clears the rectangle (clipped to the target) with the exact values: colour target 0 to
    /// <paramref name="color"/>, the others (M22 S4's G-buffer) to zero.
    /// </remarks>
    public void ClearRect(in RectI rect, Color? color, float? depth)
    {
        RequirePass("ClearRect");
        var clearColor = color.HasValue && _passColors > 0;
        var clearDepth = depth.HasValue && _passDepth != null;
        if (!clearColor && !clearDepth) return;
        // A v1 pass's depth values are v1's standard depth, stored reversed (A6b); a v2 pass's are already the full tier's.
        if (clearDepth && !_upright) depth = Conventions.StoredDepth(depth!.Value);
        if (!_begun && rect.X <= 0 && rect.Y <= 0 && rect.X + rect.Width >= _passWidth && rect.Y + rect.Height >= _passHeight)
        {
            if (clearColor)
                for (var i = 0; i < _passColors; i++)
                {
                    _passLoad[i] = VkAttachmentLoadOp.Clear;
                    _passClear[i] = ShimFormats.ClearColor(i == 0 ? color!.Value : default);
                }
            if (clearDepth)
            {
                _depthLoad = VkAttachmentLoadOp.Clear;
                _depthClear = depth!.Value;
            }
            return;
        }
        var area = ShimFormats.Clip(rect, _passWidth, _passHeight);
        if (area.extent.width == 0 || area.extent.height == 0) return;
        EnsureBegun();
        var attachments = stackalloc VkClearAttachment[5];
        var count = 0;
        if (clearColor)
            for (var i = 0; i < _passColors; i++)
                attachments[count++] = new VkClearAttachment
                {
                    aspectMask = VkImageAspectFlags.Color, colorAttachment = (uint)i, clearValue = ShimFormats.ClearColor(i == 0 ? color!.Value : default),
                };
        if (clearDepth) attachments[count++] = new VkClearAttachment { aspectMask = VkImageAspectFlags.Depth, clearValue = new VkClearValue(depth!.Value, 0) };
        var clear = new VkClearRect { rect = area, baseArrayLayer = 0, layerCount = 1 };
        _api.vkCmdClearAttachments(_cmd, (uint)count, attachments, 1, &clear);
    }

    // ------------------------------------------------------------------ bindings and draws

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindPipeline(GpuPipeline pipeline)
    {
        RequirePass("BindPipeline");
        _pipeline = _pipelines.Get(pipeline).Item;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindVertexBuffers(int firstSlot, ReadOnlySpan<BufferSlice> buffers)
    {
        for (var i = 0; i < buffers.Length; i++)
        {
            var slice = buffers[i];
            _vertexWanted[firstSlot + i] = slice.Buffer.IsNull ? default : (_buffers.Get(slice.Buffer.Value).Native.Handle, (ulong)slice.Offset);
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindIndexBuffer(BufferSlice buffer, IndexFormat format) =>
        _indexWanted = buffer.Buffer.IsNull ? default
            : (_buffers.Get(buffer.Buffer.Value).Native.Handle, (ulong)buffer.Offset, format == IndexFormat.UInt32 ? VkIndexType.Uint32 : VkIndexType.Uint16);

    /// <inheritdoc />
    /// <remarks>Updates the unit table; each stage's descriptor set is written at the next draw that needs it.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void BindTextures(ReadOnlySpan<TextureBinding> textures)
    {
        foreach (var t in textures)
        {
            if ((uint)t.Unit >= MaxUnits) throw new ArgumentOutOfRangeException(nameof(textures), $"Texture unit {t.Unit} is past {MaxUnits - 1}.");
            ShimTexture? texture = null;
            VkSampler sampler = default;
            if (!t.Texture.IsNull)
            {
                texture = SampledTexture(t.Texture);
                sampler = !t.Sampler.IsNull && t.Sampler.Value < _samplerNatives.Count
                    ? _samplerNatives[(int)t.Sampler.Value]
                    : _samplerNatives[(int)GetSampler(texture.Sampler).Value];
            }
            if (ReferenceEquals(_unitTexture[t.Unit], texture) && _unitSampler[t.Unit] == sampler) continue;
            _unitTexture[t.Unit] = texture;
            _unitSampler[t.Unit] = sampler;
            _unitVersion++;
        }
    }

    /// <inheritdoc />
    /// <remarks>Merges the set members into the program's CPU block; it is copied to the ring at the program's next draw or dispatch, only if a member changed.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void PushUniforms(UniformBlock block)
    {
        var program = _shaders.Get(block.Shader.Value);
        var members = program.Reflection.Members;
        if (block.Data.Length < program.Reflection.BlockSize) throw new ArgumentException("The uniform block is too short for its shader.", nameof(block));
        var shadow = program.Shadow.AsSpan();
        for (var i = 0; i < members.Count; i++)
        {
            if (!block.IsSet(i)) continue;
            var m = members[i];
            var value = block.Data.Slice(m.Offset, m.Size);
            var current = shadow.Slice(m.Offset, m.Size);
            if (value.SequenceEqual(current)) continue;
            value.CopyTo(current);
            program.Dirty = true;
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
    {
        PrepareDraw(false, firstInstance);
        _api.vkCmdDraw(_cmd, (uint)vertexCount, (uint)instanceCount, (uint)firstVertex, 0);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
    {
        PrepareDraw(true, firstInstance);
        _api.vkCmdDrawIndexed(_cmd, (uint)indexCount, (uint)instanceCount, (uint)firstIndex, baseVertex, 0);
    }

    /// <summary>
    /// Records what the draw needs that the command buffer doesn't have yet: the pass, the pipeline, vertex streams
    /// (per-instance ones offset by <paramref name="firstInstance"/> × stride, with first instance 0, so
    /// <c>gl_InstanceID</c> matches GL as on SDL3), the defaults stream, the index buffer, each stage's descriptor set,
    /// and the uniform block.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void PrepareDraw(bool indexed, int firstInstance)
    {
        RequirePass(indexed ? "DrawIndexed" : "Draw");
        var pipeline = _pipeline ?? throw new InvalidOperationException("A draw with no pipeline bound in this pass.");
        EnsureBegun();
        // v2 programs take the upright variant in every pass (M23 A6c: they draw in v1-convention passes too).
        var native = PipelineNative(pipeline, _passSamples, _upright || pipeline.Program.V2);
        if (native != _pipelineBound)
        {
            _api.vkCmdBindPipeline(_cmd, VkPipelineBindPoint.Graphics, native);
            _pipelineBound = native;
        }
        if (_viewportKind != ViewportKindFor(pipeline)) ApplyViewport(); // v1 and v2 programs alternate in a pass
        var program = pipeline.Program;
        if (!ReferenceEquals(program, _programBound))
        {
            _programBound = program;
            _vertexSetBound = default;
            _fragmentSetBound = default;
            _uniformsBound = null;
        }
        var streams = program.MeshProgram ? VertexLayout.Empty.Streams : pipeline.Desc.Layout.Streams; // M23 A7: mesh programs have no vertex input
        for (var s = 0; s < streams.Count; s++)
        {
            var (buffer, offset) = _vertexWanted[s];
            if (buffer.IsNull) throw new InvalidOperationException($"A draw with no vertex buffer bound at slot {s}.");
            var stream = streams[s];
            if (stream.PerInstance) offset += (ulong)(firstInstance * stream.Stride);
            if (_vertexBound[s] == (buffer, offset)) continue;
            _api.vkCmdBindVertexBuffers(_cmd, (uint)s, 1, &buffer, &offset);
            _vertexBound[s] = (buffer, offset);
        }
        var slot = pipeline.DefaultsSlot;
        if (slot >= 0)
        {
            var defaults = _buffers.Get(_defaults.Value).Native.Handle;
            if (_vertexBound[slot] != (defaults, 0UL))
            {
                ulong zero = 0;
                _api.vkCmdBindVertexBuffers(_cmd, (uint)slot, 1, &defaults, &zero);
                _vertexBound[slot] = (defaults, 0);
            }
        }
        if (indexed)
        {
            if (_indexWanted.Buffer.IsNull) throw new InvalidOperationException("DrawIndexed with no index buffer bound.");
            if (_indexBound != _indexWanted)
            {
                _api.vkCmdBindIndexBuffer(_cmd, _indexWanted.Buffer, _indexWanted.Offset, _indexWanted.Type);
                _indexBound = _indexWanted;
            }
        }
        if (program.V2)
        {
            BindV2(VkPipelineBindPoint.Graphics); // M23 A5: the heap, the frame constants and the push constants
            return;
        }
        ForgetV2(VkPipelineBindPoint.Graphics); // this program's sets and layout replace v2's
        if (!program.ShimUsed) NoteShimUser(program);
        var compiled = program.Program!;
        var version = (program, _unitVersion, _storageVersion);
        if (program.Shapes[0].Kind != SetKind.Empty && _vertexSetBound != version)
        {
            BindReadSet(VkPipelineBindPoint.Graphics, program, 0, compiled.Vertex.SamplerUnits, compiled.Vertex.StorageTextureSlots, compiled.Vertex.StorageBufferSlots);
            _vertexSetBound = version;
        }
        if (program.Shapes[2].Kind != SetKind.Empty && _fragmentSetBound != version)
        {
            BindReadSet(VkPipelineBindPoint.Graphics, program, 2, compiled.Fragment.SamplerUnits, compiled.Fragment.StorageTextureSlots, compiled.Fragment.StorageBufferSlots);
            _fragmentSetBound = version;
        }
        if (program.FragCoordFlipOffset >= 0) FillFragCoordFlip(program);
        if (program.UniformBytes > 0 && (program.Dirty || !ReferenceEquals(_uniformsBound, program)))
        {
            BindUniforms(VkPipelineBindPoint.Graphics, program, 1, 3);
            _uniformsBound = program;
        }
    }

    /// <summary>
    /// M23 A6b: <c>yetiFragCoordFlip</c> for the pass (<c>yeti_platform.glsl</c> on the native conventions): on the window,
    /// drawn like an off-screen target, <c>yetiFragCoord</c> counts rows from its bottom as on GL ((-1, height)); elsewhere
    /// it is <c>gl_FragCoord</c> ((1, 0)).
    /// </summary>
    private void FillFragCoordFlip(ShimProgram program)
    {
        var value = _passOnWindow ? new System.Numerics.Vector2(-1f, _passHeight) : new System.Numerics.Vector2(1f, 0f);
        var slot = program.Shadow.AsSpan(program.FragCoordFlipOffset, 8);
        var current = System.Runtime.InteropServices.MemoryMarshal.Read<System.Numerics.Vector2>(slot);
        if (current == value) return;
        System.Runtime.InteropServices.MemoryMarshal.Write(slot, in value);
        program.Dirty = true;
    }

    /// <summary>
    /// Writes and binds a read set at <paramref name="set"/>: each sampler slot from the unit table (an unbound unit reads
    /// the 1×1 (0,0,0,1) texture, as an unbound GL unit), then each read-only storage texture and buffer from the slot table.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void BindReadSet(VkPipelineBindPoint point, ShimProgram program, int set, int[] units, int[] textures, int[] buffers)
    {
        var descriptor = AllocateSet(program.SetLayouts[set]);
        var count = units.Length + textures.Length + buffers.Length;
        var writes = stackalloc VkWriteDescriptorSet[count];
        var images = stackalloc VkDescriptorImageInfo[units.Length + textures.Length];
        var infos = stackalloc VkDescriptorBufferInfo[Math.Max(1, buffers.Length)];
        var n = 0;
        for (var i = 0; i < units.Length; i++, n++)
        {
            var texture = _unitTexture[units[i]];
            var sampler = _unitSampler[units[i]];
            if (texture == null)
            {
                texture = _textures.Get(_black.Value);
                sampler = _samplerNatives[(int)GetSampler(texture.Sampler).Value];
            }
            images[n] = new VkDescriptorImageInfo { sampler = sampler, imageView = texture.View, imageLayout = texture.Layout };
            writes[n] = new VkWriteDescriptorSet
            {
                dstSet = descriptor, dstBinding = (uint)n, descriptorCount = 1, descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = &images[n],
            };
        }
        for (var i = 0; i < textures.Length; i++, n++)
        {
            var texture = _storageTexture[textures[i]] ?? throw new InvalidOperationException(
                $"Nothing is bound at storage texture slot {textures[i]}, which the bound shader reads (BindStorage).");
            if (_inCompute && IsWritten(texture))
                throw new InvalidOperationException($"The storage texture at slot {textures[i]} is written by the compute pass; it can't also be bound read-only in it.");
            images[n] = new VkDescriptorImageInfo { imageView = texture.View, imageLayout = texture.Layout };
            writes[n] = new VkWriteDescriptorSet
            {
                dstSet = descriptor, dstBinding = (uint)n, descriptorCount = 1, descriptorType = VkDescriptorType.SampledImage, pImageInfo = &images[n],
            };
        }
        for (var i = 0; i < buffers.Length; i++, n++)
        {
            var buffer = _storageBuffer[buffers[i]] ?? throw new InvalidOperationException(
                $"Nothing is bound at storage buffer slot {buffers[i]}, which the bound shader reads (BindStorage).");
            if (_inCompute && IsWritten(buffer))
                throw new InvalidOperationException($"The storage buffer at slot {buffers[i]} is written by the compute pass; it can't also be bound read-only in it.");
            infos[i] = new VkDescriptorBufferInfo { buffer = buffer.Native.Handle, offset = 0, range = VK_WHOLE_SIZE };
            writes[n] = new VkWriteDescriptorSet
            {
                dstSet = descriptor, dstBinding = (uint)n, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &infos[i],
            };
        }
        _api.vkUpdateDescriptorSets((uint)count, writes, 0, null);
        _api.vkCmdBindDescriptorSets(_cmd, point, program.Layout, (uint)set, 1, &descriptor, 0, null);
    }

    private const ulong VK_WHOLE_SIZE = ~0UL;

    /// <summary>Copies the program's block into the ring and binds the chunk's uniform set at <paramref name="first"/> (and <paramref name="second"/>) with its offset.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void BindUniforms(VkPipelineBindPoint point, ShimProgram program, int first, int second = -1)
    {
        var (chunk, offset) = RingAllocate(program.UniformBytes, _uniformAlignment, UniformRange, out var data);
        program.Shadow.AsSpan(0, program.UniformBytes).CopyTo(data);
        var set = _slot.Chunks[chunk].Uniforms;
        var dynamic = (uint)offset;
        _api.vkCmdBindDescriptorSets(_cmd, point, program.Layout, (uint)first, 1, &set, 1, &dynamic);
        if (second >= 0) _api.vkCmdBindDescriptorSets(_cmd, point, program.Layout, (uint)second, 1, &set, 1, &dynamic);
        program.Dirty = false;
    }

    // ------------------------------------------------------------------ storage, indirect draws, compute

    /// <inheritdoc />
    public void BindStorage(ReadOnlySpan<StorageBinding> storage)
    {
        if (!_inPass && !_inCompute) throw new InvalidOperationException("BindStorage outside a render or compute pass.");
        foreach (var b in storage)
        {
            Check(b, "BindStorage");
            if (b.IsTexture)
            {
                var t = _textures.Get(b.Texture.Value);
                if (_inPass && (t.Desc.Usage & TextureUsage.Sampled) != 0)
                    throw new ArgumentException($"BindStorage in a render pass: storage texture slot {b.Slot} also has Sampled usage; graphics stages "
                        + "read such a texture through a sampler (BindTextures), as on SDL3.", nameof(storage));
                if (ReferenceEquals(_storageTexture[b.Slot], t)) continue;
                _storageTexture[b.Slot] = t;
            }
            else
            {
                var buffer = _buffers.Get(b.Buffer.Value);
                if (ReferenceEquals(_storageBuffer[b.Slot], buffer)) continue;
                _storageBuffer[b.Slot] = buffer;
            }
            _storageVersion++;
        }
    }

    /// <summary>Checks a storage binding: one resource, a slot in range, the Storage usage.</summary>
    private void Check(in StorageBinding b, string what)
    {
        if ((uint)b.Slot >= StorageSlots.Count) throw new ArgumentOutOfRangeException(nameof(b), $"{what}: storage slot {b.Slot} is past {StorageSlots.Count - 1}.");
        if (b.IsTexture == !b.Buffer.IsNull) throw new ArgumentException($"{what}: slot {b.Slot} needs exactly one of a buffer and a texture.", nameof(b));
        if (b.IsTexture)
        {
            var t = _textures.Get(b.Texture.Value);
            if ((t.Desc.Usage & TextureUsage.Storage) == 0) throw new ArgumentException($"{what}: the texture '{t.Desc.Name}' has no Storage usage.", nameof(b));
            return;
        }
        var buffer = _buffers.Get(b.Buffer.Value);
        if ((buffer.Desc.Usage & BufferUsage.Storage) == 0) throw new ArgumentException($"{what}: the buffer '{buffer.Desc.Name}' has no Storage usage.", nameof(b));
    }

    /// <summary>The buffer and offset of indirect arguments: a buffer with the Indirect usage (not a transient slice), at a multiple of 4.</summary>
    private (VkBuffer Buffer, ulong Offset) IndirectBuffer(BufferSlice args, string what)
    {
        var b = _buffers.Get(args.Buffer.Value);
        if ((b.Desc.Usage & BufferUsage.Indirect) == 0) throw new ArgumentException($"{what}: the buffer '{b.Desc.Name}' has no Indirect usage.", nameof(args));
        if (args.Offset < 0 || args.Offset % 4 != 0) throw new ArgumentException($"{what}: offset {args.Offset} isn't a multiple of 4.", nameof(args));
        return (b.Native.Handle, (ulong)args.Offset);
    }

    /// <inheritdoc />
    /// <remarks>One <c>vkCmdDrawIndirect</c> with the count where the GPU has <c>multiDrawIndirect</c>, else one per draw.</remarks>
    public void DrawIndirect(BufferSlice args, int drawCount = 1)
    {
        var (buffer, offset) = IndirectBuffer(args, "DrawIndirect");
        PrepareDraw(false, 0);
        if (_device.MultiDrawIndirect || drawCount <= 1) _api.vkCmdDrawIndirect(_cmd, buffer, offset, (uint)drawCount, Backend.IndirectArgs.DrawBytes);
        else
            for (var i = 0; i < drawCount; i++) _api.vkCmdDrawIndirect(_cmd, buffer, offset + (ulong)(i * Backend.IndirectArgs.DrawBytes), 1, Backend.IndirectArgs.DrawBytes);
    }

    /// <inheritdoc />
    public void DrawIndexedIndirect(BufferSlice args, int drawCount = 1)
    {
        var (buffer, offset) = IndirectBuffer(args, "DrawIndexedIndirect");
        PrepareDraw(true, 0);
        if (_device.MultiDrawIndirect || drawCount <= 1) _api.vkCmdDrawIndexedIndirect(_cmd, buffer, offset, (uint)drawCount, Backend.IndirectArgs.DrawIndexedBytes);
        else
            for (var i = 0; i < drawCount; i++) _api.vkCmdDrawIndexedIndirect(_cmd, buffer, offset + (ulong)(i * Backend.IndirectArgs.DrawIndexedBytes), 1, Backend.IndirectArgs.DrawIndexedBytes);
    }

    /// <inheritdoc />
    /// <remarks>Opens with a barrier after everything earlier (the declared writes may overwrite what earlier passes read).</remarks>
    public void BeginComputePass(ReadOnlySpan<StorageBinding> writes, string? name = null)
    {
        OpenCompute(writes, name);
        // Storage textures rest in General, so the writes need no layout change: one global barrier orders the pass.
        MemoryBarrier(_cmd, ShimBarriers.BufferBegin(VkPipelineStageFlags2.ComputeShader,
            VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.UniformRead));
    }

    /// <summary>Opens a compute pass with its declared writes (no barriers: v1's <see cref="BeginComputePass"/> adds them, the graph has its own).</summary>
    private void OpenCompute(ReadOnlySpan<StorageBinding> writes, string? name)
    {
        if (!_inFrame) throw new InvalidOperationException("BeginComputePass outside a frame.");
        if (_inPass) throw new InvalidOperationException("BeginComputePass inside a render pass.");
        if (_inCompute) throw new InvalidOperationException("BeginComputePass inside a compute pass.");
        Array.Clear(_writeTexture);
        Array.Clear(_writeBuffer);
        foreach (var w in writes)
        {
            Check(w, "BeginComputePass");
            if (w.IsTexture)
            {
                var t = _textures.Get(w.Texture.Value);
                if (w.MipLevel < 0 || w.MipLevel >= Math.Max(1, t.Desc.MipLevels)) throw new ArgumentOutOfRangeException(nameof(writes), $"BeginComputePass: mip {w.MipLevel} of '{t.Desc.Name}'.");
                if (_writeTexture[w.Slot].Texture != null) throw new ArgumentException($"BeginComputePass: two texture writes on slot {w.Slot}.", nameof(writes));
                _writeTexture[w.Slot] = (t, w.MipLevel);
            }
            else
            {
                if (_writeBuffer[w.Slot] != null) throw new ArgumentException($"BeginComputePass: two buffer writes on slot {w.Slot}.", nameof(writes));
                _writeBuffer[w.Slot] = _buffers.Get(w.Buffer.Value);
            }
        }
        _computeGroup = name != null && _debugUtils;
        if (_computeGroup) PushDebugGroup(name!);
        _inCompute = true;
        _computePipeline = null;
        _computeBound = default;
        _computeReadBound = default;
        _computeWriteBound = null;
        _computeUniformsBound = null;
        _dispatches = 0;
    }

    /// <inheritdoc />
    /// <remarks>Closes with a barrier that makes the pass's writes visible to every later command (draws, indirect arguments, copies).</remarks>
    public void EndComputePass()
    {
        if (!_inCompute) throw new InvalidOperationException("EndComputePass outside a compute pass.");
        MemoryBarrier(_cmd, ShimBarriers.BufferEnd(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite));
        CloseCompute();
    }

    /// <summary>Closes the compute pass (no barrier but its acceleration-structure work's, M23b B1).</summary>
    private void CloseCompute()
    {
        FinishStructureWork();
        _inCompute = false;
        Array.Clear(_writeTexture);
        Array.Clear(_writeBuffer);
        if (_computeGroup) PopDebugGroup();
        _computeGroup = false;
    }

    /// <inheritdoc />
    public void BindComputePipeline(GpuComputePipeline pipeline)
    {
        if (!_inCompute) throw new InvalidOperationException("BindComputePipeline outside a compute pass.");
        _computePipeline = _computePipelines.Get(pipeline.Value);
    }

    /// <inheritdoc />
    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1)
    {
        PrepareDispatch("Dispatch");
        _api.vkCmdDispatch(_cmd, (uint)groupsX, (uint)groupsY, (uint)groupsZ);
    }

    /// <inheritdoc />
    public void DispatchIndirect(BufferSlice args)
    {
        var (buffer, offset) = IndirectBuffer(args, "DispatchIndirect");
        PrepareDispatch("DispatchIndirect");
        _api.vkCmdDispatchIndirect(_cmd, buffer, offset);
    }

    /// <summary>
    /// Records what the dispatch needs: the pipeline, a barrier after the pass's previous dispatch, the read set
    /// (samplers, read-only storage), the write set (the pass's declared writes, as the shader's slots take them) and the
    /// uniform block.
    /// </summary>
    private void PrepareDispatch(string what)
    {
        if (!_inCompute) throw new InvalidOperationException($"{what} outside a compute pass.");
        var pipeline = _computePipeline ?? throw new InvalidOperationException($"{what} with no compute pipeline bound in this pass.");
        var program = pipeline.Program;
        var compute = program.Compute!;
        // v1 orders every dispatch after the previous; a graph compute pass only when its dispatches depend on each other.
        if (_dispatches > 0 && (!_graphCompute || _graphDependent)) MemoryBarrier(_cmd, ShimBarriers.BetweenDispatches);
        if (_computeBound != pipeline.Native)
        {
            _api.vkCmdBindPipeline(_cmd, VkPipelineBindPoint.Compute, pipeline.Native);
            _computeBound = pipeline.Native;
            _computeReadBound = default;
            _computeWriteBound = null;
            _computeUniformsBound = null;
        }
        if (program.V2)
        {
            if (!_graphCompute) throw new InvalidOperationException($"{what} of a v2 compute shader in a v1 compute pass: v2 shaders dispatch in render graph passes (M23 A5).");
            BindV2(VkPipelineBindPoint.Compute);
            _dispatches++;
            return;
        }
        ForgetV2(VkPipelineBindPoint.Compute);
        if (!program.ShimUsed) NoteShimUser(program);
        var version = (program, _unitVersion, _storageVersion);
        if (program.Shapes[0].Kind != SetKind.Empty && _computeReadBound != version)
        {
            BindReadSet(VkPipelineBindPoint.Compute, program, 0, compute.SamplerUnits, compute.ReadOnlyTextures, compute.ReadOnlyBuffers);
            _computeReadBound = version;
        }
        if (program.Shapes[1].Kind != SetKind.Empty && !ReferenceEquals(_computeWriteBound, program))
        {
            BindWriteSet(program, compute, what);
            _computeWriteBound = program;
        }
        if (program.UniformBytes > 0 && (program.Dirty || !ReferenceEquals(_computeUniformsBound, program)))
        {
            BindUniforms(VkPipelineBindPoint.Compute, program, 2);
            _computeUniformsBound = program;
        }
        _dispatches++;
    }

    private void BindWriteSet(ShimProgram program, Sdl3.Sdl3CompiledCompute compute, string what)
    {
        var descriptor = AllocateSet(program.SetLayouts[1]);
        var count = compute.ReadWriteTextures.Length + compute.ReadWriteBuffers.Length;
        var writes = stackalloc VkWriteDescriptorSet[count];
        var images = stackalloc VkDescriptorImageInfo[Math.Max(1, compute.ReadWriteTextures.Length)];
        var infos = stackalloc VkDescriptorBufferInfo[Math.Max(1, compute.ReadWriteBuffers.Length)];
        var n = 0;
        for (var i = 0; i < compute.ReadWriteTextures.Length; i++, n++)
        {
            var slot = compute.ReadWriteTextures[i];
            var (texture, mip) = _writeTexture[slot];
            if (texture == null) throw new InvalidOperationException($"{what}: the compute shader writes storage texture slot {slot}, which BeginComputePass didn't declare.");
            images[i] = new VkDescriptorImageInfo { imageView = MipView(texture, mip), imageLayout = VkImageLayout.General };
            writes[n] = new VkWriteDescriptorSet
            {
                dstSet = descriptor, dstBinding = (uint)n, descriptorCount = 1, descriptorType = VkDescriptorType.StorageImage, pImageInfo = &images[i],
            };
        }
        for (var i = 0; i < compute.ReadWriteBuffers.Length; i++, n++)
        {
            var slot = compute.ReadWriteBuffers[i];
            var buffer = _writeBuffer[slot] ?? throw new InvalidOperationException($"{what}: the compute shader writes storage buffer slot {slot}, which BeginComputePass didn't declare.");
            infos[i] = new VkDescriptorBufferInfo { buffer = buffer.Native.Handle, offset = 0, range = VK_WHOLE_SIZE };
            writes[n] = new VkWriteDescriptorSet
            {
                dstSet = descriptor, dstBinding = (uint)n, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &infos[i],
            };
        }
        _api.vkUpdateDescriptorSets((uint)count, writes, 0, null);
        _api.vkCmdBindDescriptorSets(_cmd, VkPipelineBindPoint.Compute, program.Layout, 1, 1, &descriptor, 0, null);
    }

    private bool IsWritten(ShimTexture texture)
    {
        foreach (var (t, _) in _writeTexture)
            if (ReferenceEquals(t, texture)) return true;
        return false;
    }

    private bool IsWritten(ShimBuffer buffer)
    {
        foreach (var b in _writeBuffer)
            if (ReferenceEquals(b, buffer)) return true;
        return false;
    }

    // ------------------------------------------------------------------ readback, timers, labels

    /// <inheritdoc />
    /// <remarks>
    /// Copied at its position in the frame into a mapped buffer; <see cref="EndFrame"/> waits for the frame and delivers
    /// it. The window (default source) is resolved first with MSAA, and its rows are flipped to top-down as on GL and SDL3.
    /// Depth24 stored as X8_D24 is converted to floats (as GL reads it).
    /// </remarks>
    public void Readback(GpuTexture source, Action<ImageData> done)
    {
        RequireOutsidePass("Readback");
        ArgumentNullException.ThrowIfNull(done);
        ShimTexture texture;
        var window = source.IsNull;
        if (window)
        {
            if (_backSamples > 1 && !_windowResolved) ResolveWindow();
            texture = WindowImage;
        }
        else
        {
            texture = _textures.Get(source.Value);
            if (texture.Desc.SampleCount > 1) throw new ArgumentException("A multisampled texture can't be read back; resolve it first.", nameof(source));
            if (texture.Desc.Is3D) throw new ArgumentException($"Readback of '{texture.Desc.Name}', a 3D texture: not supported.", nameof(source));
            if (texture.Desc.Format.IsBlockCompressed())
                throw new ArgumentException($"Readback of '{texture.Desc.Name}', a {texture.Desc.Format} texture: compressed textures can't be read back.", nameof(source));
        }
        var (width, height) = (texture.Desc.Width, texture.Desc.Height);
        var buffer = _device.CreateBuffer((ulong)(width * height * ShimFormats.BytesPerTexel(texture.Format)), VkBufferUsageFlags.TransferDst, BufferMemory.Readback);
        Barrier(_cmd, texture, ShimBarriers.Begin(TextureAccess.CopySource, texture.Resting));
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(texture.Aspect, 0, 0, 1),
            imageExtent = new VkExtent3D((uint)width, (uint)height, 1),
        };
        _api.vkCmdCopyImageToBuffer(_cmd, texture.Image, ShimBarriers.LayoutFor(TextureAccess.CopySource, texture.Resting), buffer.Handle, 1, &region);
        Barrier(_cmd, texture, ShimBarriers.End(TextureAccess.CopySource, texture.Resting));
        _readbacks.Add(new PendingReadback(buffer, width, height, window ? TextureFormat.Rgba8 : texture.Desc.Format, texture.Format, window, done));
    }

    /// <inheritdoc />
    /// <remarks>A native GPU timestamp (<c>vkCmdWriteTimestamp2</c>) at this point of the frame.</remarks>
    public void Timestamp(int query)
    {
        if (_inFrame) _device.WriteTimestamp(query);
    }

    /// <inheritdoc />
    /// <remarks>A <c>VK_EXT_debug_utils</c> label where debug utils are on (Debug builds); nothing otherwise.</remarks>
    public void PushDebugGroup(string name)
    {
        if (!_debugUtils || !_inFrame) return;
        var text = stackalloc byte[1024];
        var length = Encoding.UTF8.GetBytes(name.AsSpan(0, Math.Min(name.Length, 300)), new Span<byte>(text, 1023)); // 300 chars fit in 1023 bytes
        text[length] = 0;
        var label = new VkDebugUtilsLabelEXT { pLabelName = text };
        _device.InstanceApi.vkCmdBeginDebugUtilsLabelEXT(_cmd, &label);
    }

    /// <inheritdoc />
    public void PopDebugGroup()
    {
        if (!_debugUtils || !_inFrame) return;
        _device.InstanceApi.vkCmdEndDebugUtilsLabelEXT(_cmd);
    }

    private void RequirePass(string what)
    {
        if (!_inPass) throw new InvalidOperationException($"{what} outside a render pass{(_inCompute ? " (inside a compute pass)" : "")}.");
    }

    /// <summary>Uploads belong between passes; one inside a pass is still hoisted into the pre buffer (legal for data nothing read yet) and reported once.</summary>
    private void RequireUploadPosition(string what)
    {
        if (!_inPass && !_inCompute)
        {
            RequireOutsidePass(what);
            return;
        }
        if (_reportedUploadInPass) return;
        _reportedUploadInPass = true;
        Warning?.Invoke($"{what} inside a render pass: the native device moves it to the frame's pre command buffer, which is only right if nothing read the region earlier in the frame (upload between passes).");
    }

    private void RequireOutsidePass(string what)
    {
        if (!_inFrame) throw new InvalidOperationException($"{what} on the command list outside a frame (use the device's Upload* calls at load time).");
        if (_inPass || _inCompute)
            throw new InvalidOperationException($"{what} inside a {(_inPass ? "render" : "compute")} pass (uploads, copies and readbacks happen between passes).");
    }
}
