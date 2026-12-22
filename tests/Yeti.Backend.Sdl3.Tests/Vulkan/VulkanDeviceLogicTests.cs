using Vortice.Vulkan;
using Yeti.Backend.Vulkan;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A3 (D-077; docs/design/native-vulkan.md D6): the native device's decisions, without a GPU: the frame ring, the
/// resting-layout barriers, the viewports and depth conventions v2 programs draw with (M23b B5c part 2: the v1 shim's
/// descriptor layouts and flipped viewports are gone), the formats and the pipeline cache header.
/// </summary>
public class VulkanDeviceLogicTests
{
    [Fact]
    public void The_ring_bump_allocates_aligned_grows_into_a_new_chunk_and_reuses_its_chunks_after_reset()
    {
        var ring = new RingAllocator(1024);
        var (c0, o0) = ring.Allocate(100, 16, 0, out var added);
        Assert.True(added);
        Assert.Equal((0, 0L), (c0, o0));
        var (_, o1) = ring.Allocate(10, 256, 0, out added);
        Assert.False(added);
        Assert.Equal(256L, o1);

        // A uniform block needs its descriptor's range inside the chunk: it moves on when the tail doesn't fit.
        var (c2, o2) = ring.Allocate(64, 256, 900, out added);
        Assert.True(added);
        Assert.Equal((1, 0L), (c2, o2));
        Assert.Equal(2048, ring.ChunkSize(1)); // twice the last
        Assert.Equal(266, ring.Used(0));

        ring.Reset();
        Assert.Equal(0, ring.Used(0));
        var (c3, o3) = ring.Allocate(2000, 16, 0, out added);
        Assert.False(added); // the 2 KB chunk is reused
        Assert.Equal((1, 0L), (c3, o3));
        Assert.Equal(2, ring.ChunkCount);
    }

    [Fact]
    public void An_allocation_bigger_than_every_chunk_gets_a_chunk_of_its_own_size()
    {
        var ring = new RingAllocator(1024);
        var (chunk, offset) = ring.Allocate(5000, 16, 0, out var added);
        Assert.True(added);
        Assert.Equal((0, 0L), (chunk, offset));
        Assert.Equal(8192, ring.ChunkSize(0));
    }

    [Theory]
    [InlineData((int)(TextureUsage.Sampled), (int)TextureFormat.Rgba8, 1, VkImageLayout.ShaderReadOnlyOptimal)]
    [InlineData((int)(TextureUsage.Sampled | TextureUsage.RenderTarget), (int)TextureFormat.Rgba16F, 1, VkImageLayout.ShaderReadOnlyOptimal)]
    [InlineData((int)(TextureUsage.Sampled | TextureUsage.RenderTarget), (int)TextureFormat.Depth24, 1, VkImageLayout.ShaderReadOnlyOptimal)]
    [InlineData((int)(TextureUsage.Sampled | TextureUsage.RenderTarget), (int)TextureFormat.Rgba8, 4, VkImageLayout.ColorAttachmentOptimal)] // MSAA: only resolves
    [InlineData((int)(TextureUsage.RenderTarget), (int)TextureFormat.Depth24, 4, VkImageLayout.DepthStencilAttachmentOptimal)]
    [InlineData((int)(TextureUsage.Sampled | TextureUsage.Storage), (int)TextureFormat.Rgba16F, 1, VkImageLayout.General)]
    [InlineData((int)(TextureUsage.Storage), (int)TextureFormat.R32F, 1, VkImageLayout.General)]
    public void Textures_rest_in_one_layout_by_usage(int usage, int format, int samples, VkImageLayout expected) =>
        Assert.Equal(expected, TextureBarriers.Resting(new TextureDesc(8, 8, (TextureFormat)format, (TextureUsage)usage, SampleCount: samples)));

    [Fact]
    public void A_command_moves_a_texture_out_of_rest_after_everything_earlier_and_back_visible_to_everything_later()
    {
        var resting = VkImageLayout.ShaderReadOnlyOptimal;
        var begin = TextureBarriers.Begin(TextureAccess.ColorTarget, resting);
        Assert.Equal((resting, VkImageLayout.ColorAttachmentOptimal), (begin.From, begin.To));
        Assert.Equal(VkPipelineStageFlags2.AllCommands, begin.SrcStage); // orders earlier reads (write-after-read) and writes
        Assert.Equal(VkPipelineStageFlags2.ColorAttachmentOutput, begin.DstStage);
        Assert.True((begin.DstAccess & VkAccessFlags2.ColorAttachmentWrite) != 0);

        var end = TextureBarriers.End(TextureAccess.ColorTarget, resting);
        Assert.Equal((VkImageLayout.ColorAttachmentOptimal, resting), (end.From, end.To));
        Assert.Equal(VkPipelineStageFlags2.ColorAttachmentOutput, end.SrcStage);
        Assert.True((end.SrcAccess & VkAccessFlags2.ColorAttachmentWrite) != 0);
        Assert.Equal(VkPipelineStageFlags2.AllCommands, end.DstStage);
        Assert.Equal(VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, end.DstAccess);

        // A read (copy source) makes nothing available, but still orders later writes after it.
        var read = TextureBarriers.End(TextureAccess.CopySource, resting);
        Assert.Equal(VkAccessFlags2.None, read.SrcAccess);
        Assert.Equal(VkPipelineStageFlags2.AllTransfer, read.SrcStage);

        Assert.Equal(VkImageLayout.Undefined, TextureBarriers.Initial(resting).From);
        Assert.Equal(resting, TextureBarriers.Initial(resting).To);
    }

    [Theory]
    [InlineData((int)TextureAccess.ColorTarget, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.ColorAttachmentOptimal)]
    [InlineData((int)TextureAccess.DepthTarget, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.DepthStencilAttachmentOptimal)]
    [InlineData((int)TextureAccess.ResolveTarget, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.ColorAttachmentOptimal)]
    [InlineData((int)TextureAccess.CopySource, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferSrcOptimal)]
    [InlineData((int)TextureAccess.CopyDestination, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferDstOptimal)]
    [InlineData((int)TextureAccess.Sampled, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.ShaderReadOnlyOptimal)]
    [InlineData((int)TextureAccess.CopyDestination, VkImageLayout.General, VkImageLayout.General)] // storage textures stay General
    [InlineData((int)TextureAccess.StorageWrite, VkImageLayout.General, VkImageLayout.General)]
    [InlineData((int)TextureAccess.DepthTarget, VkImageLayout.DepthStencilAttachmentOptimal, VkImageLayout.DepthStencilAttachmentOptimal)]
    public void Each_access_has_its_layout(int access, VkImageLayout resting, VkImageLayout expected) =>
        Assert.Equal(expected, TextureBarriers.LayoutFor((TextureAccess)access, resting));

    [Fact]
    public void Buffer_and_dispatch_barriers_order_writes_before_every_later_use()
    {
        var end = TextureBarriers.BufferEnd(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
        Assert.Equal(VkPipelineStageFlags2.AllCommands, end.DstStage); // draws, indirect arguments, copies, other dispatches
        Assert.Equal(VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, end.DstAccess);
        var between = TextureBarriers.BetweenDispatches;
        Assert.Equal((VkPipelineStageFlags2.ComputeShader, VkPipelineStageFlags2.ComputeShader), (between.SrcStage, between.DstStage));
        Assert.True((between.DstAccess & VkAccessFlags2.ShaderStorageWrite) != 0);
    }

    [Fact]
    public void V2_viewports_are_upright_and_rectangles_clip_to_the_target()
    {
        // D-077 A4: v2 passes are Y-down, so the rectangle passes straight through.
        var v = NativeFormats.UprightViewport(new RectI(10, 20, 300, 200), 0.25f, 1f);
        Assert.Equal((10f, 20f, 300f, 200f, 0.25f, 1f), (v.x, v.y, v.width, v.height, v.minDepth, v.maxDepth));

        var clipped = NativeFormats.Clip(new RectI(-5, 30, 20, 100), 64, 64);
        Assert.Equal((0, 30, 15u, 34u), (clipped.offset.x, clipped.offset.y, clipped.extent.width, clipped.extent.height));
        var outside = NativeFormats.Clip(new RectI(100, 100, 5, 5), 64, 64);
        Assert.Equal((0u, 0u), (outside.extent.width, outside.extent.height));
    }

    [Fact]
    public void V2_programs_in_v1_convention_passes_store_standard_depth_reverse_z()
    {
        // M23 A6c: an upright viewport with the depth range inverted, so the standard depth v1 code expects is stored
        // reversed (the finite-far mapping, D-077 A6b decision 1); v2 passes' programs compare in the full tier's terms.
        var v = NativeFormats.ReverseZViewport(new RectI(10, 20, 300, 200), 0f, 1f);
        Assert.Equal((10f, 20f, 300f, 200f, 1f, 0f), (v.x, v.y, v.width, v.height, v.minDepth, v.maxDepth));
        var partial = NativeFormats.ReverseZViewport(new RectI(0, 0, 8, 8), 0.25f, 0.75f);
        Assert.Equal((0.75f, 0.25f), (partial.minDepth, partial.maxDepth));

        Assert.Equal(VkCompareOp.Greater, NativeFormats.Compare(GpuConventions2.Full.DepthCompare(CompareOp.Less)));
        Assert.Equal(VkCompareOp.GreaterOrEqual, NativeFormats.Compare(GpuConventions2.Full.DepthCompare(CompareOp.LessEqual)));
        Assert.Equal(VkCompareOp.Equal, NativeFormats.Compare(GpuConventions2.Full.DepthCompare(CompareOp.Equal)));
        Assert.Equal(VkCompareOp.Always, NativeFormats.Compare(GpuConventions2.Full.DepthCompare(CompareOp.Always)));
        Assert.Equal(VkCompareOp.Less, NativeFormats.Compare(CompareOp.Less));

        // Depth clear values and readbacks convert between v1's standard depth and the stored one.
        var native = GpuConventions.Native;
        Assert.True(native.ReverseZ && native.WindowFlipY && native.TopRowFirst && native.OffscreenFlipY && native.FlipClipY);
        Assert.Equal((0f, 0.75f), (native.StoredDepth(1f), native.StoredDepth(0.25f)));
        Assert.False(GpuConventions.Sdl3.TopRowFirst || GpuConventions.Sdl3.ReverseZ || GpuConventions.OpenGl.TopRowFirst);
        Assert.Equal(0.25f, GpuConventions.Sdl3.StoredDepth(0.25f));
    }

    [Fact]
    public void The_front_face_is_the_descriptions_and_formats_map_as_sdl_maps_them()
    {
        // v2 clip space is Y-down in a Y-down viewport: the two mirrors cancel, so a counter-clockwise front stays one.
        Assert.Equal(VkFrontFace.CounterClockwise, NativeFormats.FrontFace(frontCcw: true));
        Assert.Equal(VkFrontFace.Clockwise, NativeFormats.FrontFace(frontCcw: false));
        Assert.Equal(VkFormat.X8D24UnormPack32, NativeFormats.Texture(TextureFormat.Depth24, VkFormat.X8D24UnormPack32));
        Assert.Equal(VkFormat.D32Sfloat, NativeFormats.Texture(TextureFormat.Depth24, VkFormat.D32Sfloat));
        Assert.Equal(VkFormat.R8G8B8A8Uint, NativeFormats.Vertex(VertexFormat.UByte4)); // uvec4 bone indices
        Assert.Equal(VkFormat.R16G16B16A16Uint, NativeFormats.Vertex(VertexFormat.UShort4));

        var sampler = NativeFormats.Sampler(new SamplerDesc(MipFilter: MipFilter.None, Compare: CompareOp.LessEqual));
        Assert.Equal(0f, sampler.maxLod); // level 0 only
        Assert.True(sampler.compareEnable);
        Assert.Equal(VkCompareOp.LessOrEqual, sampler.compareOp);
        Assert.Equal(1000f, NativeFormats.Sampler(SamplerDesc.TiledTrilinear).maxLod);
    }

    [Fact]
    public void The_mip_bias_reaches_mipmapped_samplers_within_the_device_limit()
    {
        var biased = SamplerDesc.TiledTrilinear with { MipLodBias = -1f };
        Assert.Equal(-1f, NativeFormats.Sampler(biased, deviceMaxLodBias: 15).mipLodBias);
        Assert.Equal(-0.5f, NativeFormats.Sampler(biased, deviceMaxLodBias: 0.5f).mipLodBias); // clamped to maxSamplerLodBias
        Assert.Equal(-4f, NativeFormats.Sampler(biased with { MipLodBias = -10f }, deviceMaxLodBias: 15).mipLodBias); // and to 4
        Assert.Equal(0f, NativeFormats.Sampler(biased with { MipFilter = MipFilter.None }).mipLodBias); // no mipmaps
        Assert.Equal(0f, NativeFormats.Sampler(SamplerDesc.TiledTrilinear).mipLodBias);
    }

    [Fact]
    public void Samplers_filter_anisotropically_when_asked_with_mipmaps_and_within_the_device_limit()
    {
        var tiled = SamplerDesc.TiledTrilinear with { MaxAnisotropy = 8 };
        var on = NativeFormats.Sampler(tiled, deviceMaxAnisotropy: 16);
        Assert.True(on.anisotropyEnable);
        Assert.Equal(8f, on.maxAnisotropy);
        Assert.Equal(4f, NativeFormats.Sampler(tiled, deviceMaxAnisotropy: 4).maxAnisotropy); // clamped to maxSamplerAnisotropy
        Assert.Equal(16f, NativeFormats.Sampler(tiled with { MaxAnisotropy = 64 }, deviceMaxAnisotropy: 32).maxAnisotropy); // and to 16

        // Off: no samplerAnisotropy feature (limit 1), not asked for, no mipmaps, point filtering or a depth comparison.
        Assert.False(NativeFormats.Sampler(tiled, deviceMaxAnisotropy: 1).anisotropyEnable);
        Assert.False(NativeFormats.Sampler(SamplerDesc.TiledTrilinear, deviceMaxAnisotropy: 16).anisotropyEnable);
        Assert.False(NativeFormats.Sampler(tiled with { MipFilter = MipFilter.None }, 16).anisotropyEnable);
        Assert.False(NativeFormats.Sampler(tiled with { MinFilter = Filter.Nearest }, 16).anisotropyEnable);
        var shadow = NativeFormats.Sampler(tiled with { Compare = CompareOp.LessEqual }, 16);
        Assert.False(shadow.anisotropyEnable);
        Assert.Equal(1f, shadow.maxAnisotropy);
    }

    [Fact]
    public void Texture_and_buffer_usage_cover_what_the_device_does_with_them()
    {
        var storage = NativeFormats.Usage(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Storage));
        Assert.True((storage & VkImageUsageFlags.Sampled) != 0); // read-only storage textures are sampled images
        var msaa = NativeFormats.Usage(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, SampleCount: 4));
        Assert.True((msaa & VkImageUsageFlags.Sampled) == 0);
        Assert.True((msaa & VkImageUsageFlags.ColorAttachment) != 0);

        var indirect = VulkanGpuDevice.BufferUsageOf(BufferUsage.Storage | BufferUsage.Indirect);
        Assert.True((indirect & (VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndirectBuffer)) == (VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndirectBuffer));
        Assert.True((indirect & VkBufferUsageFlags.VertexBuffer) == 0);
        Assert.True((indirect & VkBufferUsageFlags.ShaderDeviceAddress) != 0); // M23 A5: storage buffers have GPU addresses
        Assert.True((VulkanGpuDevice.BufferUsageOf(BufferUsage.Vertex) & VkBufferUsageFlags.ShaderDeviceAddress) == 0);
        Assert.True((VulkanGpuDevice.BufferUsageOf(BufferUsage.Vertex) & VkBufferUsageFlags.IndexBuffer) != 0); // a plain buffer is vertices and indices
    }

    [Fact]
    public void The_pipeline_cache_header_names_the_gpu_and_driver()
    {
        var uuid = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var header = PipelineCacheHeader.Of(0x10DE, 0x28E0, uuid);
        Assert.Equal(32, header.Length);
        Assert.Equal(32u, BitConverter.ToUInt32(header, 0));
        Assert.Equal(1u, BitConverter.ToUInt32(header, 4));
        Assert.Equal(0x10DEu, BitConverter.ToUInt32(header, 8));
        Assert.True(PipelineCacheHeader.Matches([.. header, 9, 9, 9], header));
        var otherDriver = PipelineCacheHeader.Of(0x10DE, 0x28E0, uuid.Reverse().ToArray());
        Assert.False(PipelineCacheHeader.Matches(otherDriver, header));
        Assert.False(PipelineCacheHeader.Matches(header.AsSpan(0, 20), header));
    }
}
