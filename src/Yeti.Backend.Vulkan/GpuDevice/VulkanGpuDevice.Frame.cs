using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vma;

namespace Yeti.Backend.Vulkan;

/// <summary>Frames, the frame ring, descriptor pools, uploads (in-frame and load-time), readbacks and the present.</summary>
internal sealed unsafe partial class VulkanGpuDevice
{
    /// <summary>A frame slot's own state: its ring (and chunk buffers), reused once its frame completes.</summary>
    private sealed class SlotState(long ringBytes)
    {
        public readonly RingAllocator Ring = new(ringBytes);
        public readonly List<RingChunk> Chunks = [];
        public VulkanBuffer Scratch; // M23b B1: acceleration-structure build scratch
        public ulong ScratchHead;
    }

    /// <summary>One ring chunk: a mapped buffer the GPU reads directly, its handle, and its dynamic uniform descriptor set.</summary>
    private readonly record struct RingChunk(GpuBuffer Handle, VulkanBuffer Buffer, VkDescriptorSet Uniforms);

    /// <summary>A readback recorded in the frame, delivered at its end.</summary>
    private sealed record PendingReadback(VulkanBuffer Buffer, int Width, int Height, TextureFormat Format, VkFormat NativeFormat, bool Window, Action<ImageData> Done);

    /// <summary>A command pool for load batches, free again once the timeline passes its value.</summary>
    private record struct BatchPool(VkCommandPool Pool, VkCommandBuffer Commands, ulong Value);

    private bool _inFrame;
    private VulkanFrame _frame;
    private VkCommandBuffer _cmd;
    private SlotState _slot = null!;
    private bool _preOpen;
    private bool _windowResolved;
    private bool _reportedUploadInPass;
    private readonly List<PendingReadback> _readbacks = [];

    // The load batch: a command buffer recording load-time uploads, its staging buffers, and the pools it rotates through.
    private readonly List<BatchPool> _batchPools = [];
    private readonly List<VulkanBuffer> _staging = [];
    private int _batch = -1;
    private long _stagingHead;
    private long _loadBytes;

    // ------------------------------------------------------------------ frames

    /// <inheritdoc />
    /// <remarks>
    /// Null when minimized. Otherwise it submits pending load-time uploads, starts the native frame (which waits for this
    /// slot's previous frame, reads its timestamps and acquires the swapchain image), resets the slot's ring, and (re)creates the back buffer for the window's pixel size and MSAA.
    /// </remarks>
    public ICommandList? BeginFrame(int width, int height)
    {
        if (_inFrame) throw new InvalidOperationException("BeginFrame twice without EndFrame.");
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width <= 0 || height <= 0 || _window?.Minimized == true) return null;
        FlushLoads();
        if (_device.BeginFrame(width, height) is not { } frame) return null;
        _frame = frame;
        // The native device's frame number (it may have run frames before this device existed: its own self-test), so the
        // frames GpuTimestamp carries are this device's frames (D-077 A4: the graph matches pass timings by frame).
        Frame = frame.Number;
        _cmd = frame.Commands;
        _slot = _slots[frame.Slot];
        _slot.Ring.Reset();
        _slot.ScratchHead = 0;
        _heap.Collect(_device.CompletedValue()); // M23 A5: heap slots freed in frames the GPU has finished
        _preOpen = false;
        _inFrame = true;
        EnsureBackBuffer(width, height);
        BeginRecording();
        return this;
    }

    private void EnsureBackBuffer(int width, int height)
    {
        var wanted = Math.Max(1, _window?.MsaaSamples ?? WindowlessMsaa);
        var samples = 1;
        while (samples * 2 <= Math.Min(wanted, Caps.MaxMsaa)) samples *= 2;
        if (width == _backWidth && height == _backHeight && samples == _backSamples) return;
        if (!_backColor.IsNull) Destroy(_backColor);
        if (!_backResolve.IsNull) Destroy(_backResolve);
        if (!_backDepth.IsNull) Destroy(_backDepth);
        var usage = TextureUsage.Sampled | TextureUsage.RenderTarget;
        _backColor = CreateTexture(new TextureDesc(width, height, TextureFormat.Rgba8, usage, SampleCount: samples, Name: "back buffer"));
        _backResolve = samples > 1 ? CreateTexture(new TextureDesc(width, height, TextureFormat.Rgba8, usage, Name: "back buffer resolve")) : default;
        _backDepth = CreateTexture(new TextureDesc(width, height, TextureFormat.Depth24, TextureUsage.RenderTarget, SampleCount: samples, Name: "back buffer depth"));
        (_backWidth, _backHeight, _backSamples) = (width, height, samples);
        _windowResolved = false;
    }

    /// <summary>The 1-sample texture holding the window's image (the resolve texture with MSAA).</summary>
    private NativeTexture WindowImage => _textures.Get((_backSamples > 1 ? _backResolve : _backColor).Value);

    /// <inheritdoc />
    /// <remarks>
    /// Resolves the window (MSAA) unless the last window pass did, blits it to the swapchain (unflipped since A6b), closes the pre
    /// command buffer, flushes the ring and submits (pre first); with readbacks it waits for the frame and delivers them.
    /// Then it hands objects destroyed up to this frame to the timeline's deferred destruction.
    /// </remarks>
    public void EndFrame(ICommandList commands)
    {
        if (!_inFrame || !ReferenceEquals(commands, this)) throw new InvalidOperationException("EndFrame without a matching BeginFrame.");
        if (_inPass) throw new InvalidOperationException("EndFrame inside a render pass.");
        if (_inCompute) throw new InvalidOperationException("EndFrame inside a compute pass.");
        try
        {
            Present();
            if (_readbacks.Count > 0)
                MemoryBarrier(_cmd, (VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead));
            if (_preOpen) MemoryBarrier(_frame.Pre, TextureBarriers.BufferEnd(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite));
            FlushRing();
            var value = _device.EndFrame();
            if (_readbacks.Count > 0)
            {
                _device.WaitForValue(value);
                DeliverReadbacks();
            }
        }
        finally
        {
            foreach (var r in _readbacks) _device.Destroy(r.Buffer);
            _readbacks.Clear();
            CollectHandles();
            _inFrame = false;
            Frame++;
        }
    }

    /// <summary>
    /// Resolves the window if needed, then blits it into the frame's swapchain image (skipped without one), through the
    /// present graph (D-077 A4: the first frame work on the render graph, with derived barriers).
    /// </summary>
    private void Present()
    {
        if (!_frame.HasImage) return;
        PresentThroughGraph();
    }

    /// <summary>Resolves the multisampled back buffer into its resolve texture (an empty pass that loads, stores and resolves, as SDL3 does).</summary>
    private void ResolveWindow()
    {
        var color = _textures.Get(_backColor.Value);
        var resolve = _textures.Get(_backResolve.Value);
        var barriers = stackalloc VkImageMemoryBarrier2[2];
        barriers[0] = ImageBarrier(color, TextureBarriers.Begin(TextureAccess.ColorTarget, color.Resting));
        barriers[1] = ImageBarrier(resolve, TextureBarriers.Begin(TextureAccess.ResolveTarget, resolve.Resting));
        Dependency(_cmd, barriers, 2);
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = color.Attachment,
            imageLayout = TextureBarriers.LayoutFor(TextureAccess.ColorTarget, color.Resting),
            resolveMode = VkResolveModeFlags.Average,
            resolveImageView = resolve.Attachment,
            resolveImageLayout = TextureBarriers.LayoutFor(TextureAccess.ResolveTarget, resolve.Resting),
            loadOp = VkAttachmentLoadOp.Load,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, (uint)_backWidth, (uint)_backHeight),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &attachment,
        };
        _api.vkCmdBeginRendering(_cmd, &rendering);
        _api.vkCmdEndRendering(_cmd);
        barriers[0] = ImageBarrier(color, TextureBarriers.End(TextureAccess.ColorTarget, color.Resting));
        barriers[1] = ImageBarrier(resolve, TextureBarriers.End(TextureAccess.ResolveTarget, resolve.Resting));
        Dependency(_cmd, barriers, 2);
        _windowResolved = true;
    }

    /// <summary>Maps each readback, converts it to the contract's layout and runs its callback.</summary>
    private void DeliverReadbacks()
    {
        foreach (var r in _readbacks)
        {
            var rowBytes = r.Width * r.Format.BytesPerPixel();
            var pixels = new byte[rowBytes * r.Height];
            var size = r.Width * r.Height * NativeFormats.BytesPerTexel(r.NativeFormat);
            VulkanDevice.Check(vmaInvalidateAllocation(_device.Allocator, r.Buffer.Allocation, 0, (ulong)size), "vmaInvalidateAllocation");
            var source = new ReadOnlySpan<byte>((void*)r.Buffer.Mapped, size);
            var reverse = Conventions.ReverseZ;
            if (r.NativeFormat == VkFormat.X8D24UnormPack32)
            {
                // X8_D24 read as floats, as GL reads Depth24 (SDL3 converts the same way); reverse-Z back to v1's standard depth.
                for (var i = 0; i < r.Width * r.Height; i++)
                {
                    var bits = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(i * 4)) & 0xFFFFFF;
                    BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(i * 4), reverse ? (16777215 - bits) / 16777215f : bits / 16777215f);
                }
            }
            else
            {
                source[..pixels.Length].CopyTo(pixels);
                if (reverse && r.NativeFormat == VkFormat.D32Sfloat)
                    for (var i = 0; i < r.Width * r.Height; i++)
                        BinaryPrimitives.WriteSingleLittleEndian(pixels.AsSpan(i * 4), 1f - BinaryPrimitives.ReadSingleLittleEndian(pixels.AsSpan(i * 4)));
            }
            // The window's row 0 is its top since A6b (drawn like an off-screen target): already top-down for the contract.
            if (r.Window && !Conventions.TopRowFirst) FlipRows(pixels, rowBytes, r.Height);
            r.Done(new ImageData(r.Width, r.Height, r.Format, pixels));
        }
    }

    private static void FlipRows(byte[] pixels, int rowBytes, int height)
    {
        var row = new byte[rowBytes];
        for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
        {
            var a = pixels.AsSpan(top * rowBytes, rowBytes);
            var b = pixels.AsSpan(bottom * rowBytes, rowBytes);
            a.CopyTo(row);
            b.CopyTo(a);
            row.CopyTo(b);
        }
    }

    // ------------------------------------------------------------------ the frame ring

    /// <summary>
    /// <paramref name="bytes"/> of the slot's ring, aligned, with <paramref name="tail"/> bytes of the chunk after it; the
    /// chunk index, offset and the CPU span to fill (the GPU reads it directly once the frame is submitted).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw
    private (int Chunk, long Offset) RingAllocate(int bytes, long alignment, long tail, out Span<byte> data)
    {
        var (chunk, offset) = _slot.Ring.Allocate(bytes, alignment, tail, out var added);
        if (added) AddChunk(_slot, chunk);
        data = new Span<byte>((byte*)_slot.Chunks[chunk].Buffer.Mapped + offset, bytes);
        return (chunk, offset);
    }

    private void AddChunk(SlotState slot, int index)
    {
        var size = slot.Ring.ChunkSize(index);
        // M23 A6c: storage too, with a heap slot, so v2 draws read their per-draw and per-view records straight from the
        // ring (RecordArena; D-077 A6 answer 2).
        var desc = new BufferDesc((int)size, BufferUsage.Vertex | BufferUsage.Index | BufferUsage.Uniform | BufferUsage.Storage, Dynamic: true, Name: "transient");
        var native = _device.CreateBuffer((ulong)size,
            VkBufferUsageFlags.VertexBuffer | VkBufferUsageFlags.IndexBuffer | VkBufferUsageFlags.UniformBuffer | VkBufferUsageFlags.StorageBuffer
            | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.ShaderDeviceAddress
            | (_asInputs ? VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR : 0), BufferMemory.Upload); // M23b B0a: records by address; B1: instances
        var handle = new GpuBuffer(_buffers.Add(new NativeBuffer(native, desc, RegisterBuffer(native.Handle, desc))));
        // The chunk's uniform descriptor: a fixed range, offset per draw (dynamic); allocations leave the range inside the chunk.
        var set = AllocateUniformSet();
        var info = new VkDescriptorBufferInfo { buffer = native.Handle, offset = 0, range = UniformRange };
        var write = new VkWriteDescriptorSet
        {
            dstSet = set, dstBinding = 0, descriptorCount = 1, descriptorType = VkDescriptorType.UniformBufferDynamic, pBufferInfo = &info,
        };
        _api.vkUpdateDescriptorSets(1, &write, 0, null);
        slot.Chunks.Add(new RingChunk(handle, native, set));
    }

    /// <summary>Flushes the bytes written to the slot's ring this frame (a no-op on host-coherent memory).</summary>
    private void FlushRing()
    {
        for (var i = 0; i < _slot.Chunks.Count; i++)
        {
            var used = _slot.Ring.Used(i);
            if (used > 0) VulkanDevice.Check(vmaFlushAllocation(_device.Allocator, _slot.Chunks[i].Buffer.Allocation, 0, (ulong)used), "vmaFlushAllocation");
        }
    }

    // ------------------------------------------------------------------ the ring's uniform sets

    /// <summary>
    /// The layout of the ring chunks' uniform sets: one dynamic uniform buffer for every stage, which contract v2's frame
    /// or view constants (set 1) and draw records (set 2) both bind with an offset. Made with the one pipeline layout.
    /// </summary>
    private VkDescriptorSetLayout UniformSetLayout()
    {
        if (_uniformSetLayout.IsNotNull) return _uniformSetLayout;
        var binding = new VkDescriptorSetLayoutBinding
        {
            binding = 0, descriptorType = VkDescriptorType.UniformBufferDynamic, descriptorCount = 1, stageFlags = _pushStages,
        };
        var info = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &binding };
        VkDescriptorSetLayout layout;
        VulkanDevice.Check(_api.vkCreateDescriptorSetLayout(&info, &layout), "vkCreateDescriptorSetLayout (uniforms)");
        return _uniformSetLayout = layout;
    }

    private VkDescriptorSet AllocateUniformSet()
    {
        var layout = UniformSetLayout();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_uniformPools.Count == 0 || attempt == 1) _uniformPools.Add(CreatePool(64, [(VkDescriptorType.UniformBufferDynamic, 64)], VkDescriptorPoolCreateFlags.None));
            var info = new VkDescriptorSetAllocateInfo { descriptorPool = _uniformPools[^1], descriptorSetCount = 1, pSetLayouts = &layout };
            VkDescriptorSet set;
            var result = _api.vkAllocateDescriptorSets(&info, &set);
            if (result == VkResult.Success) return set;
            if (result is not (VkResult.ErrorOutOfPoolMemory or VkResult.ErrorFragmentedPool)) VulkanDevice.Check(result, "vkAllocateDescriptorSets (uniforms)");
        }
        throw new InvalidOperationException("vkAllocateDescriptorSets (uniforms): a new pool had no room.");
    }

    private VkDescriptorPool CreatePool(int sets, (VkDescriptorType Type, uint Count)[] sizes, VkDescriptorPoolCreateFlags flags)
    {
        var poolSizes = stackalloc VkDescriptorPoolSize[sizes.Length];
        for (var i = 0; i < sizes.Length; i++) poolSizes[i] = new VkDescriptorPoolSize { type = sizes[i].Type, descriptorCount = sizes[i].Count };
        var info = new VkDescriptorPoolCreateInfo { flags = flags, maxSets = (uint)sets, poolSizeCount = (uint)sizes.Length, pPoolSizes = poolSizes };
        VkDescriptorPool pool;
        VulkanDevice.Check(_api.vkCreateDescriptorPool(&info, &pool), "vkCreateDescriptorPool");
        return pool;
    }

    // ------------------------------------------------------------------ uploads

    /// <summary>
    /// Where uploads record now: inside a frame, the frame's "pre" command buffer (submitted before the frame's, so the
    /// write-once rule makes it legal, D-073); outside, the load batch. The first use opens it with a barrier after
    /// everything earlier on the queue (earlier frames may still read what it overwrites).
    /// </summary>
    private VkCommandBuffer UploadCommands()
    {
        if (_inFrame)
        {
            if (!_preOpen)
            {
                MemoryBarrier(_frame.Pre, TextureBarriers.BufferBegin(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite | VkAccessFlags2.TransferRead));
                _preOpen = true;
            }
            return _frame.Pre;
        }
        if (_batch < 0) OpenBatch();
        return _batchPools[_batch].Commands;
    }

    /// <summary>Staging memory for an upload of <paramref name="bytes"/>: the frame ring inside a frame, the load batch's staging buffers outside.</summary>
    private (VkBuffer Buffer, ulong Offset) Stage(int bytes, out Span<byte> data)
    {
        if (_inFrame)
        {
            var (chunk, offset) = RingAllocate(bytes, 16, 0, out data);
            return (_slot.Chunks[chunk].Buffer.Handle, (ulong)offset);
        }
        _ = UploadCommands();
        var head = RingAllocator.Align(_stagingHead, 16);
        if (_staging.Count == 0 || head + bytes > (long)_staging[^1].Size)
        {
            var size = Math.Max(1L << 20, (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)bytes));
            _staging.Add(_device.CreateBuffer((ulong)size, VkBufferUsageFlags.TransferSrc, BufferMemory.Upload));
            head = 0;
        }
        _stagingHead = head + bytes;
        _loadBytes += bytes;
        var buffer = _staging[^1];
        data = new Span<byte>((byte*)buffer.Mapped + head, bytes);
        return (buffer.Handle, (ulong)head);
    }

    private void OpenBatch()
    {
        var completed = _device.CompletedValue();
        _batch = _batchPools.FindIndex(p => p.Value <= completed);
        if (_batch < 0)
        {
            var (pool, commands) = _device.CreateCommands();
            _batchPools.Add(new BatchPool(pool, commands, 0));
            _batch = _batchPools.Count - 1;
        }
        var batch = _batchPools[_batch];
        VulkanDevice.Check(_api.vkResetCommandPool(batch.Pool, VkCommandPoolResetFlags.None), "vkResetCommandPool (batch)");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        VulkanDevice.Check(_api.vkBeginCommandBuffer(batch.Commands, &begin), "vkBeginCommandBuffer (batch)");
        _batchPools[_batch] = batch with { Value = ulong.MaxValue }; // in use until submitted
        MemoryBarrier(batch.Commands, TextureBarriers.BufferBegin(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite | VkAccessFlags2.TransferRead));
        _stagingHead = 0;
        _loadBytes = 0;
    }

    /// <summary>
    /// Submits the pending load batch (no wait: the queue runs it before the next frame), then hands its staging buffers
    /// to deferred destruction. Called at each frame's start, past <see cref="DeviceOptions.LoadBatchBytes"/>, before a
    /// readback for tests, and when idle.
    /// </summary>
    private void FlushLoads()
    {
        if (_batch < 0) return;
        var index = _batch;
        var batch = _batchPools[index];
        _batch = -1;
        MemoryBarrier(batch.Commands, TextureBarriers.BufferEnd(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite));
        VulkanDevice.Check(_api.vkEndCommandBuffer(batch.Commands), "vkEndCommandBuffer (batch)");
        foreach (var buffer in _staging) VulkanDevice.Check(vmaFlushAllocation(_device.Allocator, buffer.Allocation, 0, buffer.Size), "vmaFlushAllocation");
        var value = _device.SubmitBatch(batch.Commands);
        _batchPools[index] = batch with { Value = value };
        foreach (var buffer in _staging) _device.Destroy(buffer);
        _staging.Clear();
        _stagingHead = 0;
        _loadBytes = 0;
    }

    private void LoadGrew()
    {
        if (!_inFrame && _loadBytes >= _loadBatchBytes) FlushLoads();
    }

    private void RecordBufferUpload(GpuBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        var b = _buffers.Get(buffer.Value);
        if (offset < 0 || offset + data.Length > b.Desc.Size)
            throw new ArgumentOutOfRangeException(nameof(offset), $"Writing {data.Length} bytes at {offset} overruns the {b.Desc.Size}-byte buffer.");
        var (staging, at) = Stage(data.Length, out var span);
        data.CopyTo(span);
        var region = new VkBufferCopy { srcOffset = at, dstOffset = (ulong)offset, size = (ulong)data.Length };
        _api.vkCmdCopyBuffer(UploadCommands(), staging, b.Native.Handle, 1, &region);
        LoadGrew();
    }

    private void RecordTextureUpload(GpuTexture texture, in TextureRegion region, ReadOnlySpan<byte> pixels)
    {
        var t = _textures.Get(texture.Value);
        var blocks = t.Desc.Format.IsBlockCompressed();
        if (blocks && TextureFormats.CompressedRegionError(t.Desc, region) is { } error) throw new ArgumentException($"UpdateTexture '{t.Desc.Name}': {error}.", nameof(region));
        var slices = Math.Max(1, region.Depth);
        var bytes = blocks ? (int)t.Desc.Format.RegionBytes(region.Width, region.Height) : region.Width * region.Height * slices * NativeFormats.BytesPerTexel(t.Format);
        if (region.Width <= 0 || region.Height <= 0) return;
        var levelDepth = Math.Max(1, t.Desc.Depth >> region.MipLevel);
        if (region.Z < 0 || region.Z + slices > levelDepth) throw new ArgumentOutOfRangeException(nameof(region), $"Slices {region.Z}..{region.Z + slices} of a {levelDepth}-slice level.");
        if (pixels.Length < bytes) throw new ArgumentException($"{pixels.Length} bytes for a {region.Width}×{region.Height} {t.Desc.Format} region ({bytes} needed).", nameof(pixels));
        var levelWidth = Math.Max(1, t.Desc.Width >> region.MipLevel);
        var levelHeight = Math.Max(1, t.Desc.Height >> region.MipLevel);
        if (region.X < 0 || region.Y < 0 || region.X + region.Width > levelWidth || region.Y + region.Height > levelHeight)
            throw new ArgumentOutOfRangeException(nameof(region), $"{region} is outside the {levelWidth}×{levelHeight} level.");
        var (staging, at) = Stage(bytes, out var span);
        pixels[..bytes].CopyTo(span);
        var cmd = UploadCommands();
        Barrier(cmd, t, TextureBarriers.Begin(TextureAccess.CopyDestination, t.Resting));
        // Rows top-down, as stored. Block-compressed data is whole 4×4 blocks: the row length is rounded up to blocks.
        var copy = new VkBufferImageCopy
        {
            bufferOffset = at,
            bufferRowLength = blocks ? (uint)((region.Width + 3) & ~3) : 0,
            bufferImageHeight = blocks ? (uint)((region.Height + 3) & ~3) : 0,
            imageSubresource = new VkImageSubresourceLayers(t.Aspect, (uint)region.MipLevel, 0, 1),
            imageOffset = new VkOffset3D(region.X, region.Y, region.Z),
            imageExtent = new VkExtent3D((uint)region.Width, (uint)region.Height, (uint)slices),
        };
        _api.vkCmdCopyBufferToImage(cmd, staging, t.Image, TextureBarriers.LayoutFor(TextureAccess.CopyDestination, t.Resting), 1, &copy);
        Barrier(cmd, t, TextureBarriers.End(TextureAccess.CopyDestination, t.Resting));
        LoadGrew();
    }

    /// <summary>Fills a texture's mip levels from level 0 with linear blits, level by level (SDL_gpu's mipmap generation).</summary>
    private void RecordMipmaps(VkCommandBuffer cmd, GpuTexture texture)
    {
        var t = _textures.Get(texture.Value);
        if (t.Desc.Format.IsBlockCompressed()) throw new InvalidOperationException($"GenerateMipmaps on '{t.Desc.Name}', a {t.Desc.Format} texture: its mips come from the file.");
        var levels = Math.Max(1, t.Desc.MipLevels);
        if (levels <= 1 || t.Desc.Format.IsDepth() || t.Desc.Is3D) return;
        Barrier(cmd, t, TextureBarriers.Begin(TextureAccess.CopyDestination, t.Resting));
        for (var level = 1; level < levels; level++)
        {
            Barrier(cmd, t, TextureBarriers.MipSource, level - 1, 1);
            var (w0, h0) = TextureFormats.LevelSize(t.Desc.Width, t.Desc.Height, level - 1);
            var (w1, h1) = TextureFormats.LevelSize(t.Desc.Width, t.Desc.Height, level);
            var blit = new VkImageBlit
            {
                srcSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, (uint)(level - 1), 0, 1),
                dstSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, (uint)level, 0, 1),
            };
            blit.srcOffsets[1] = new VkOffset3D(w0, h0, 1);
            blit.dstOffsets[1] = new VkOffset3D(w1, h1, 1);
            _api.vkCmdBlitImage(cmd, t.Image, VkImageLayout.TransferSrcOptimal, t.Image, VkImageLayout.TransferDstOptimal, 1, &blit, VkFilter.Linear);
        }
        // Levels 0..n-2 are blit sources now, the last a destination: both back to rest, the writes visible to everything after.
        var end = TextureBarriers.End(TextureAccess.CopyDestination, t.Resting);
        Barrier(cmd, t, end with { From = VkImageLayout.TransferSrcOptimal }, 0, levels - 1);
        Barrier(cmd, t, end, levels - 1, 1);
    }

    /// <summary>Copies a region between two textures of one format (colour or depth).</summary>
    private void RecordCopy(VkCommandBuffer cmd, in TextureCopy copy, bool barriers = true)
    {
        var source = _textures.Get(copy.Source.Value);
        var destination = _textures.Get(copy.Destination.Value);
        if (source.Desc.Is3D || destination.Desc.Is3D) throw new ArgumentException("CopyTexture with a 3D texture: not supported.", nameof(copy));
        if (source.Desc.Format.IsBlockCompressed() || destination.Desc.Format.IsBlockCompressed())
            throw new ArgumentException("CopyTexture with a block-compressed texture: compressed textures are sampled only (as on GL).", nameof(copy));
        if (source.Format != destination.Format)
            throw new ArgumentException($"CopyTexture between {source.Desc.Format} and {destination.Desc.Format}: the formats must match.", nameof(copy));
        if (source.Desc.SampleCount != destination.Desc.SampleCount)
            throw new ArgumentException($"CopyTexture from a {source.Desc.SampleCount}-sample to a {destination.Desc.SampleCount}-sample texture: copies can't resolve "
                + "multisampling; resolve in the render pass instead (ColorAttachment with StoreOp.Resolve and a resolve texture).", nameof(copy));
        var images = stackalloc VkImageMemoryBarrier2[2];
        if (barriers)
        {
            images[0] = ImageBarrier(source, TextureBarriers.Begin(TextureAccess.CopySource, source.Resting));
            images[1] = ImageBarrier(destination, TextureBarriers.Begin(TextureAccess.CopyDestination, destination.Resting));
            Dependency(cmd, images, 2);
        }
        var r = copy.Region;
        var region = new VkImageCopy
        {
            srcSubresource = new VkImageSubresourceLayers(source.Aspect, 0, 0, 1),
            srcOffset = new VkOffset3D(r.X, r.Y, 0),
            dstSubresource = new VkImageSubresourceLayers(destination.Aspect, 0, 0, 1),
            dstOffset = new VkOffset3D(r.X, r.Y, 0),
            extent = new VkExtent3D((uint)r.Width, (uint)r.Height, 1),
        };
        // In a graph copy pass the graph's barriers put both in their copy layouts already (their current Layout).
        _api.vkCmdCopyImage(cmd, source.Image, barriers ? TextureBarriers.LayoutFor(TextureAccess.CopySource, source.Resting) : source.Layout,
            destination.Image, barriers ? TextureBarriers.LayoutFor(TextureAccess.CopyDestination, destination.Resting) : destination.Layout, 1, &region);
        if (!barriers) return;
        images[0] = ImageBarrier(source, TextureBarriers.End(TextureAccess.CopySource, source.Resting));
        images[1] = ImageBarrier(destination, TextureBarriers.End(TextureAccess.CopyDestination, destination.Resting));
        Dependency(cmd, images, 2);
    }

    /// <summary>Copies whole mip levels between two textures of one format, block-compressed ones included (M24 A7).</summary>
    private void RecordMipCopy(VkCommandBuffer cmd, GpuTexture from, int sourceLevel, GpuTexture to, int destinationLevel, int levels)
    {
        var source = _textures.Get(from.Value);
        var destination = _textures.Get(to.Value);
        if (source.Desc.Is3D || destination.Desc.Is3D || Math.Max(1, source.Desc.SampleCount) > 1 || Math.Max(1, destination.Desc.SampleCount) > 1)
            throw new ArgumentException("UploadMips copies 2D, single-sample textures.", nameof(from));
        if (source.Format != destination.Format)
            throw new ArgumentException($"UploadMips between {source.Desc.Format} and {destination.Desc.Format}: the formats must match.", nameof(to));
        if (levels <= 0) return;
        if (sourceLevel < 0 || destinationLevel < 0 || sourceLevel + levels > Math.Max(1, source.Desc.MipLevels) || destinationLevel + levels > Math.Max(1, destination.Desc.MipLevels))
            throw new ArgumentOutOfRangeException(nameof(levels), $"{levels} levels from {sourceLevel} to {destinationLevel}: outside the textures' chains.");
        var regions = stackalloc VkImageCopy[32];
        for (var i = 0; i < levels; i++)
        {
            var (w, h) = TextureFormats.LevelSize(source.Desc.Width, source.Desc.Height, sourceLevel + i);
            if ((w, h) != TextureFormats.LevelSize(destination.Desc.Width, destination.Desc.Height, destinationLevel + i))
                throw new ArgumentException($"UploadMips: source level {sourceLevel + i} is {w}x{h}, not the destination level's size.", nameof(to));
            regions[i] = new VkImageCopy
            {
                srcSubresource = new VkImageSubresourceLayers(source.Aspect, (uint)(sourceLevel + i), 0, 1),
                dstSubresource = new VkImageSubresourceLayers(destination.Aspect, (uint)(destinationLevel + i), 0, 1),
                extent = new VkExtent3D((uint)w, (uint)h, 1),
            };
        }
        var images = stackalloc VkImageMemoryBarrier2[2];
        images[0] = ImageBarrier(source, TextureBarriers.Begin(TextureAccess.CopySource, source.Resting));
        images[1] = ImageBarrier(destination, TextureBarriers.Begin(TextureAccess.CopyDestination, destination.Resting));
        Dependency(cmd, images, 2);
        _api.vkCmdCopyImage(cmd, source.Image, TextureBarriers.LayoutFor(TextureAccess.CopySource, source.Resting),
            destination.Image, TextureBarriers.LayoutFor(TextureAccess.CopyDestination, destination.Resting), (uint)levels, regions);
        images[0] = ImageBarrier(source, TextureBarriers.End(TextureAccess.CopySource, source.Resting));
        images[1] = ImageBarrier(destination, TextureBarriers.End(TextureAccess.CopyDestination, destination.Resting));
        Dependency(cmd, images, 2);
    }

    // ------------------------------------------------------------------ barriers

    private const uint QueueFamilyIgnored = ~0u;

    /// <summary>A barrier of <paramref name="texture"/>'s mips <paramref name="baseMip"/>.. (all by default) as data.</summary>
    private static VkImageMemoryBarrier2 ImageBarrier(NativeTexture texture, in Transition t, int baseMip = 0, int mips = -1) => new()
    {
        srcStageMask = t.SrcStage,
        srcAccessMask = t.SrcAccess,
        dstStageMask = t.DstStage,
        dstAccessMask = t.DstAccess,
        oldLayout = t.From,
        newLayout = t.To,
        srcQueueFamilyIndex = QueueFamilyIgnored,
        dstQueueFamilyIndex = QueueFamilyIgnored,
        image = texture.Image,
        subresourceRange = new VkImageSubresourceRange(texture.Aspect, (uint)baseMip, mips < 0 ? ~0u : (uint)mips, 0, 1),
    };

    /// <summary>Records one image barrier.</summary>
    private void Barrier(VkCommandBuffer cmd, NativeTexture texture, in Transition t, int baseMip = 0, int mips = -1)
    {
        var barrier = ImageBarrier(texture, t, baseMip, mips);
        Dependency(cmd, &barrier, 1);
    }

    private void Dependency(VkCommandBuffer cmd, VkImageMemoryBarrier2* barriers, int count)
    {
        if (count == 0) return;
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = (uint)count, pImageMemoryBarriers = barriers };
        _api.vkCmdPipelineBarrier2(cmd, &dependency);
    }

    /// <summary>Records a global memory barrier (buffers, and images whose layout doesn't change).</summary>
    private void MemoryBarrier(VkCommandBuffer cmd, (VkPipelineStageFlags2 SrcStage, VkAccessFlags2 SrcAccess, VkPipelineStageFlags2 DstStage, VkAccessFlags2 DstAccess) b)
    {
        var barrier = new VkMemoryBarrier2 { srcStageMask = b.SrcStage, srcAccessMask = b.SrcAccess, dstStageMask = b.DstStage, dstAccessMask = b.DstAccess };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _api.vkCmdPipelineBarrier2(cmd, &dependency);
    }
}
