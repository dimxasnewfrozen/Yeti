using System.Runtime.InteropServices;
using Vortice.Vulkan;
using Yeti.Backend.Vulkan;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A3 (D-077; docs/design/native-vulkan.md D6): the v1 shim's decisions, without a GPU: descriptor layouts derived
/// from the SDL3 toolchain's tables and checked against the bindings its SPIR-V really carries, the frame ring, the
/// resting-layout barriers, SDL3's conventions (viewport flip, front face) and the pipeline cache header.
/// </summary>
public class VulkanShimLogicTests
{
    private const string Vertex = """
        #version 450
        in vec2 vertexPosition;
        uniform sampler2D heightMap;
        uniform vec2 offset;
        layout(std430, binding = 3) readonly buffer Offsets { vec4 offsets[]; };
        void main() { gl_Position = vec4(vertexPosition + offset + texture(heightMap, vertexPosition).xy, 0.0, 1.0) + offsets[0]; }
        """;

    private const string Fragment = """
        #version 450
        uniform sampler2D texture0;
        uniform sampler2DShadow shadowMap;
        uniform vec4 colDiffuse;
        layout(std430, binding = 5) readonly buffer Colors { vec4 colors[]; };
        layout(std430, binding = 3) readonly buffer Offsets { vec4 offsets[]; };
        layout(rgba16f, binding = 2) readonly uniform image2D fog;
        out vec4 finalColor;
        void main()
        {
            finalColor = texture(texture0, vec2(0.5)) * colDiffuse * texture(shadowMap, vec3(0.5)) + colors[0] + offsets[1] + imageLoad(fog, ivec2(0));
        }
        """;

    private static Sdl3CompiledProgram Program()
    {
        var conventions = GpuConventions.Sdl3;
        var result = Sdl3ShaderCompiler.CompileUncached(new ShaderDesc(
            ShaderPreprocessor.Prepare(Vertex, ShaderStage.Vertex, "", _ => null, conventions),
            ShaderPreprocessor.Prepare(Fragment, ShaderStage.Fragment, "", _ => null, conventions), "shim layout test"));
        Assert.True(result.Ok, result.Log);
        return result.Program!;
    }

    private static Sdl3CompiledCompute Compute(string source)
    {
        var result = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(source, "", _ => null, GpuConventions.Sdl3), "shim compute test"));
        Assert.True(result.Ok, result.Log);
        return result.Shader!;
    }

    /// <summary>Every resource of <paramref name="code"/> sits at a set and binding whose type in <paramref name="shapes"/> is the one its kind needs.</summary>
    private static int AssertBindingsMatch(byte[] code, SetShape[] shapes)
    {
        var words = MemoryMarshal.Cast<byte, uint>(code).ToArray();
        var info = SpirvReflector.Reflect(words);
        var checkedCount = 0;
        foreach (var s in info.Samplers)
        {
            var (set, binding) = ((int)words[s.SetWord], (int)words[s.BindingWord]);
            Assert.True(binding < shapes[set].BindingCount, $"sampler {s.Name} at {set}/{binding}");
            Assert.Equal(VkDescriptorType.CombinedImageSampler, shapes[set].TypeOf(binding));
            checkedCount++;
        }
        foreach (var st in info.Storage)
        {
            var (set, binding) = ((int)words[st.SetWord], (int)words[st.BindingWord]);
            Assert.True(binding < shapes[set].BindingCount, $"storage {st.Name} at {set}/{binding}");
            var expected = st.Texture
                ? st.Writable ? VkDescriptorType.StorageImage : VkDescriptorType.SampledImage // read-only images are sampled images (ShaderAbi 5)
                : VkDescriptorType.StorageBuffer;
            Assert.Equal(expected, shapes[set].TypeOf(binding));
            checkedCount++;
        }
        if (info.BlockCount > 0)
        {
            var set = (int)words[info.BlockSetWord];
            Assert.Equal(SetKind.Uniform, shapes[set].Kind);
            Assert.Equal(VkDescriptorType.UniformBufferDynamic, shapes[set].TypeOf(0));
            checkedCount++;
        }
        return checkedCount;
    }

    [Fact]
    public void Graphics_sets_follow_sdls_layout_and_match_the_bindings_in_the_spirv()
    {
        var program = Program();
        var shapes = ShimLayouts.Graphics(program);

        Assert.Equal(4, shapes.Length);
        Assert.Equal(new SetShape(SetKind.Read, VkShaderStageFlags.Vertex, Samplers: 1, Images: 0, Buffers: 1), shapes[0]);
        Assert.Equal(SetShape.Uniform, shapes[1]);
        Assert.Equal(new SetShape(SetKind.Read, VkShaderStageFlags.Fragment, Samplers: 2, Images: 1, Buffers: 2), shapes[2]);
        Assert.Equal(SetShape.Uniform, shapes[3]);
        Assert.Equal([VkDescriptorType.CombinedImageSampler, VkDescriptorType.CombinedImageSampler, VkDescriptorType.SampledImage,
            VkDescriptorType.StorageBuffer, VkDescriptorType.StorageBuffer], Enumerable.Range(0, 5).Select(shapes[2].TypeOf));

        Assert.Equal(3, AssertBindingsMatch(program.Vertex.Code, shapes)); // sampler, buffer, block
        Assert.Equal(6, AssertBindingsMatch(program.Fragment.Code, shapes)); // 2 samplers, image, 2 buffers, block
    }

    [Fact]
    public void Compute_sets_split_reads_and_writes_and_match_the_bindings_in_the_spirv()
    {
        var image = Compute(DeviceSelfTest.ComputeImageSource); // reads a buffer, writes a 2D and a 3D image
        var shapes = ShimLayouts.Compute(image);
        Assert.Equal(new SetShape(SetKind.Read, VkShaderStageFlags.Compute, 0, 0, 1), shapes[0]);
        Assert.Equal(new SetShape(SetKind.Write, VkShaderStageFlags.Compute, 0, 2, 0), shapes[1]);
        Assert.Equal(SetShape.Uniform, shapes[2]);
        Assert.Equal(3, AssertBindingsMatch(image.Code, shapes));

        var probe = Compute(DeviceSelfTest.ComputeProbeSource); // reads two images (sampled), writes a buffer
        var probeShapes = ShimLayouts.Compute(probe);
        Assert.Equal(new SetShape(SetKind.Read, VkShaderStageFlags.Compute, 0, 2, 0), probeShapes[0]);
        Assert.Equal(new SetShape(SetKind.Write, VkShaderStageFlags.Compute, 0, 0, 1), probeShapes[1]);
        Assert.Equal(3, AssertBindingsMatch(probe.Code, probeShapes));
    }

    [Fact]
    public void A_stage_without_resources_has_the_empty_set_and_equal_shapes_share_a_layout_key()
    {
        Assert.Equal(SetShape.Empty, SetShape.Read(VkShaderStageFlags.Vertex, 0, 0, 0));
        Assert.Equal(0, SetShape.Empty.BindingCount);
        Assert.Equal(SetShape.Read(VkShaderStageFlags.Fragment, 3, 0, 1), new SetShape(SetKind.Read, VkShaderStageFlags.Fragment, 3, 0, 1));
        Assert.NotEqual(SetShape.Read(VkShaderStageFlags.Fragment, 3, 0, 1), SetShape.Read(VkShaderStageFlags.Vertex, 3, 0, 1));
        Assert.Equal(1, SetShape.Uniform.BindingCount);
    }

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
        Assert.Equal(expected, ShimBarriers.Resting(new TextureDesc(8, 8, (TextureFormat)format, (TextureUsage)usage, SampleCount: samples)));

    [Fact]
    public void A_command_moves_a_texture_out_of_rest_after_everything_earlier_and_back_visible_to_everything_later()
    {
        var resting = VkImageLayout.ShaderReadOnlyOptimal;
        var begin = ShimBarriers.Begin(TextureAccess.ColorTarget, resting);
        Assert.Equal((resting, VkImageLayout.ColorAttachmentOptimal), (begin.From, begin.To));
        Assert.Equal(VkPipelineStageFlags2.AllCommands, begin.SrcStage); // orders earlier reads (write-after-read) and writes
        Assert.Equal(VkPipelineStageFlags2.ColorAttachmentOutput, begin.DstStage);
        Assert.True((begin.DstAccess & VkAccessFlags2.ColorAttachmentWrite) != 0);

        var end = ShimBarriers.End(TextureAccess.ColorTarget, resting);
        Assert.Equal((VkImageLayout.ColorAttachmentOptimal, resting), (end.From, end.To));
        Assert.Equal(VkPipelineStageFlags2.ColorAttachmentOutput, end.SrcStage);
        Assert.True((end.SrcAccess & VkAccessFlags2.ColorAttachmentWrite) != 0);
        Assert.Equal(VkPipelineStageFlags2.AllCommands, end.DstStage);
        Assert.Equal(VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, end.DstAccess);

        // A read (copy source) makes nothing available, but still orders later writes after it.
        var read = ShimBarriers.End(TextureAccess.CopySource, resting);
        Assert.Equal(VkAccessFlags2.None, read.SrcAccess);
        Assert.Equal(VkPipelineStageFlags2.AllTransfer, read.SrcStage);

        Assert.Equal(VkImageLayout.Undefined, ShimBarriers.Initial(resting).From);
        Assert.Equal(resting, ShimBarriers.Initial(resting).To);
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
        Assert.Equal(expected, ShimBarriers.LayoutFor((TextureAccess)access, resting));

    [Fact]
    public void Buffer_and_dispatch_barriers_order_writes_before_every_later_use()
    {
        var end = ShimBarriers.BufferEnd(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
        Assert.Equal(VkPipelineStageFlags2.AllCommands, end.DstStage); // draws, indirect arguments, copies, other dispatches
        Assert.Equal(VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, end.DstAccess);
        var between = ShimBarriers.BetweenDispatches;
        Assert.Equal((VkPipelineStageFlags2.ComputeShader, VkPipelineStageFlags2.ComputeShader), (between.SrcStage, between.DstStage));
        Assert.True((between.DstAccess & VkAccessFlags2.ShaderStorageWrite) != 0);
    }

    [Fact]
    public void Viewports_flip_as_sdl_gpu_flips_them_and_rectangles_clip_to_the_target()
    {
        // SDL_gpu's Vulkan driver: y at the rectangle's top, negative height, so NDC -1 is row Y (GL's layout).
        var v = ShimFormats.Viewport(new RectI(10, 20, 300, 200), 0.25f, 1f);
        Assert.Equal((10f, 220f, 300f, -200f, 0.25f, 1f), (v.x, v.y, v.width, v.height, v.minDepth, v.maxDepth));

        var clipped = ShimFormats.Clip(new RectI(-5, 30, 20, 100), 64, 64);
        Assert.Equal((0, 30, 15u, 34u), (clipped.offset.x, clipped.offset.y, clipped.extent.width, clipped.extent.height));
        var outside = ShimFormats.Clip(new RectI(100, 100, 5, 5), 64, 64);
        Assert.Equal((0u, 0u), (outside.extent.width, outside.extent.height));
    }

    [Fact]
    public void V1_programs_in_v2_passes_map_standard_depth_to_reverse_z()
    {
        // D-077 A5 answer 1: an upright viewport with the depth range inverted, and the compare flipped to match.
        var v = ShimFormats.ReverseZViewport(new RectI(10, 20, 300, 200), 0f, 1f);
        Assert.Equal((10f, 20f, 300f, 200f, 1f, 0f), (v.x, v.y, v.width, v.height, v.minDepth, v.maxDepth));
        var partial = ShimFormats.ReverseZViewport(new RectI(0, 0, 8, 8), 0.25f, 0.75f);
        Assert.Equal((0.75f, 0.25f), (partial.minDepth, partial.maxDepth));

        Assert.Equal(VkCompareOp.Greater, ShimFormats.DepthCompare(CompareOp.Less, reverseZ: true));
        Assert.Equal(VkCompareOp.GreaterOrEqual, ShimFormats.DepthCompare(CompareOp.LessEqual, reverseZ: true));
        Assert.Equal(VkCompareOp.Less, ShimFormats.DepthCompare(CompareOp.Greater, reverseZ: true));
        Assert.Equal(VkCompareOp.Equal, ShimFormats.DepthCompare(CompareOp.Equal, reverseZ: true));
        Assert.Equal(VkCompareOp.Always, ShimFormats.DepthCompare(CompareOp.Always, reverseZ: true));
        Assert.Equal(VkCompareOp.Less, ShimFormats.DepthCompare(CompareOp.Less, reverseZ: false)); // a device with standard depth
    }

    [Fact]
    public void V1_passes_on_the_native_conventions_store_reverse_z_with_flipped_viewports()
    {
        // M23 A6b: v1 passes keep SDL_gpu's flipped viewport (the renderer flips the projection, so row 0 is the top) and
        // invert the depth range; depth clear values and readbacks convert between v1's standard depth and the stored one.
        var v = ShimFormats.Viewport(new RectI(10, 20, 300, 200), 0f, 1f, reverseZ: true);
        Assert.Equal((10f, 220f, 300f, -200f, 1f, 0f), (v.x, v.y, v.width, v.height, v.minDepth, v.maxDepth));
        var native = GpuConventions.Native;
        Assert.True(native.ReverseZ && native.WindowFlipY && native.TopRowFirst && native.OffscreenFlipY && native.FlipClipY);
        Assert.Equal((0f, 0.75f), (native.StoredDepth(1f), native.StoredDepth(0.25f)));
        Assert.False(GpuConventions.Sdl3.TopRowFirst || GpuConventions.Sdl3.ReverseZ || GpuConventions.OpenGl.TopRowFirst);
        Assert.Equal(0.25f, GpuConventions.Sdl3.StoredDepth(0.25f));
    }

    [Fact]
    public void The_front_face_is_inverted_and_formats_map_as_sdl_maps_them()
    {
        Assert.Equal(VkFrontFace.Clockwise, ShimFormats.FrontFace(frontCcw: true)); // clip Y negated mirrors the winding
        Assert.Equal(VkFrontFace.CounterClockwise, ShimFormats.FrontFace(frontCcw: false));
        Assert.Equal(VkFormat.X8D24UnormPack32, ShimFormats.Texture(TextureFormat.Depth24, VkFormat.X8D24UnormPack32));
        Assert.Equal(VkFormat.D32Sfloat, ShimFormats.Texture(TextureFormat.Depth24, VkFormat.D32Sfloat));
        Assert.Equal(VkFormat.R8G8B8A8Uint, ShimFormats.Vertex(VertexFormat.UByte4)); // uvec4 bone indices
        Assert.Equal(VkFormat.R16G16B16A16Uint, ShimFormats.Vertex(VertexFormat.UShort4));

        var sampler = ShimFormats.Sampler(new SamplerDesc(MipFilter: MipFilter.None, Compare: CompareOp.LessEqual));
        Assert.Equal(0f, sampler.maxLod); // level 0 only
        Assert.True(sampler.compareEnable);
        Assert.Equal(VkCompareOp.LessOrEqual, sampler.compareOp);
        Assert.Equal(1000f, ShimFormats.Sampler(SamplerDesc.TiledTrilinear).maxLod);
    }

    [Fact]
    public void Texture_and_buffer_usage_cover_what_the_shim_does_with_them()
    {
        var storage = ShimFormats.Usage(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Storage));
        Assert.True((storage & VkImageUsageFlags.Sampled) != 0); // read-only storage textures are sampled images
        var msaa = ShimFormats.Usage(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, SampleCount: 4));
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
