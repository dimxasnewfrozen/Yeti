using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// Maps the v1 device contract's enums onto Vulkan's for the v1 shim (M23 A3; docs/design/native-vulkan.md D6). Every
/// mapping is the one SDL_gpu's Vulkan driver makes for the same SDL value (<c>Sdl3Formats</c>), so the SDL3 toolchain's
/// SPIR-V runs unchanged and renders the same pixels: GL's framebuffer layout through SDL3's conventions
/// (<see cref="GpuConventions.Sdl3"/>), a viewport flipped as SDL flips it, and the front face inverted.
/// </summary>
internal static class ShimFormats
{
    /// <summary>The Vulkan format for <paramref name="format"/>; <paramref name="depth24"/> is what Depth24 maps to here (X8_D24, else D32F).</summary>
    public static VkFormat Texture(TextureFormat format, VkFormat depth24) => format switch
    {
        TextureFormat.Rgba8 => VkFormat.R8G8B8A8Unorm,
        TextureFormat.Rgba16F => VkFormat.R16G16B16A16Sfloat,
        TextureFormat.Rgba32F => VkFormat.R32G32B32A32Sfloat,
        TextureFormat.R32F => VkFormat.R32Sfloat,
        TextureFormat.Rg16F => VkFormat.R16G16Sfloat,
        TextureFormat.R8 => VkFormat.R8Unorm,
        TextureFormat.R8Uint => VkFormat.R8Uint,
        TextureFormat.Depth24 => depth24,
        TextureFormat.Depth32F => VkFormat.D32Sfloat,
        TextureFormat.Bc1 => VkFormat.Bc1RgbaUnormBlock,
        TextureFormat.Bc4 => VkFormat.Bc4UnormBlock,
        TextureFormat.Bc5 => VkFormat.Bc5UnormBlock,
        TextureFormat.Bc7 => VkFormat.Bc7UnormBlock,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "No Vulkan texture format."),
    };

    /// <summary>Bytes per texel as stored and read back (D24 is stored in 32 bits).</summary>
    public static int BytesPerTexel(VkFormat format) => format switch
    {
        VkFormat.R8Unorm or VkFormat.R8Uint => 1,
        VkFormat.R16G16B16A16Sfloat => 8,
        VkFormat.R32G32B32A32Sfloat => 16,
        _ => 4,
    };

    /// <summary>The image aspect of a format: depth for depth formats, else colour.</summary>
    public static VkImageAspectFlags Aspect(TextureFormat format) => format.IsDepth() ? VkImageAspectFlags.Depth : VkImageAspectFlags.Color;

    /// <summary>The sample count flag for 1, 2, 4 or 8 samples (anything else rounds down to one of them).</summary>
    public static VkSampleCountFlags Samples(int count) => count switch
    {
        >= 8 => VkSampleCountFlags.Count8,
        >= 4 => VkSampleCountFlags.Count4,
        >= 2 => VkSampleCountFlags.Count2,
        _ => VkSampleCountFlags.Count1,
    };

    /// <summary>0..3 for 1, 2, 4, 8 samples (the index of a pipeline's variant).</summary>
    public static int SampleIndex(int count) => count switch
    {
        >= 8 => 3,
        >= 4 => 2,
        >= 2 => 1,
        _ => 0,
    };

    /// <summary>The vertex input format; <c>UByte4</c>/<c>UShort4</c> are integer inputs (the shader's <c>uvec4</c>, D-074).</summary>
    public static VkFormat Vertex(VertexFormat format) => format switch
    {
        VertexFormat.Float => VkFormat.R32Sfloat,
        VertexFormat.Float2 => VkFormat.R32G32Sfloat,
        VertexFormat.Float3 => VkFormat.R32G32B32Sfloat,
        VertexFormat.Float4 => VkFormat.R32G32B32A32Sfloat,
        VertexFormat.UByte4Norm => VkFormat.R8G8B8A8Unorm,
        VertexFormat.UByte4 => VkFormat.R8G8B8A8Uint,
        VertexFormat.UShort4 => VkFormat.R16G16B16A16Uint,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "No Vulkan vertex format."),
    };

    /// <summary>A blend factor.</summary>
    public static VkBlendFactor Blend(BlendFactor factor) => factor switch
    {
        BlendFactor.Zero => VkBlendFactor.Zero,
        BlendFactor.One => VkBlendFactor.One,
        BlendFactor.SrcColor => VkBlendFactor.SrcColor,
        BlendFactor.OneMinusSrcColor => VkBlendFactor.OneMinusSrcColor,
        BlendFactor.SrcAlpha => VkBlendFactor.SrcAlpha,
        BlendFactor.OneMinusSrcAlpha => VkBlendFactor.OneMinusSrcAlpha,
        BlendFactor.DstColor => VkBlendFactor.DstColor,
        BlendFactor.OneMinusDstColor => VkBlendFactor.OneMinusDstColor,
        BlendFactor.DstAlpha => VkBlendFactor.DstAlpha,
        BlendFactor.OneMinusDstAlpha => VkBlendFactor.OneMinusDstAlpha,
        _ => VkBlendFactor.One,
    };

    /// <summary>A blend equation.</summary>
    public static VkBlendOp Blend(BlendOp op) => op switch
    {
        BlendOp.Subtract => VkBlendOp.Subtract,
        BlendOp.ReverseSubtract => VkBlendOp.ReverseSubtract,
        BlendOp.Min => VkBlendOp.Min,
        BlendOp.Max => VkBlendOp.Max,
        _ => VkBlendOp.Add,
    };

    /// <summary>A comparison (depth tests and shadow samplers).</summary>
    public static VkCompareOp Compare(CompareOp op) => op switch
    {
        CompareOp.Less => VkCompareOp.Less,
        CompareOp.LessEqual => VkCompareOp.LessOrEqual,
        CompareOp.Equal => VkCompareOp.Equal,
        CompareOp.Greater => VkCompareOp.Greater,
        CompareOp.GreaterEqual => VkCompareOp.GreaterOrEqual,
        CompareOp.Never => VkCompareOp.Never,
        _ => VkCompareOp.Always,
    };

    /// <summary>The colour write mask.</summary>
    public static VkColorComponentFlags Mask(ColorMask mask)
    {
        VkColorComponentFlags flags = 0;
        if ((mask & ColorMask.R) != 0) flags |= VkColorComponentFlags.R;
        if ((mask & ColorMask.G) != 0) flags |= VkColorComponentFlags.G;
        if ((mask & ColorMask.B) != 0) flags |= VkColorComponentFlags.B;
        if ((mask & ColorMask.A) != 0) flags |= VkColorComponentFlags.A;
        return flags;
    }

    /// <summary>
    /// A colour target's blend state: the same for every target of a pipeline, as SDL makes it. With blending off the
    /// factors are the neutral One/Zero/Add.
    /// </summary>
    public static VkPipelineColorBlendAttachmentState BlendAttachment(in BlendState blend, ColorMask mask) => new()
    {
        blendEnable = blend.Enabled,
        srcColorBlendFactor = blend.Enabled ? Blend(blend.SrcRgb) : VkBlendFactor.One,
        dstColorBlendFactor = blend.Enabled ? Blend(blend.DstRgb) : VkBlendFactor.Zero,
        colorBlendOp = blend.Enabled ? Blend(blend.OpRgb) : VkBlendOp.Add,
        srcAlphaBlendFactor = blend.Enabled ? Blend(blend.SrcAlpha) : VkBlendFactor.One,
        dstAlphaBlendFactor = blend.Enabled ? Blend(blend.DstAlpha) : VkBlendFactor.Zero,
        alphaBlendOp = blend.Enabled ? Blend(blend.OpAlpha) : VkBlendOp.Add,
        colorWriteMask = Mask(mask),
    };

    /// <summary>A wrap mode.</summary>
    public static VkSamplerAddressMode Wrap(WrapMode wrap) => wrap switch
    {
        WrapMode.Clamp => VkSamplerAddressMode.ClampToEdge,
        WrapMode.Mirror => VkSamplerAddressMode.MirroredRepeat,
        _ => VkSamplerAddressMode.Repeat,
    };

    /// <summary>The sampler for <paramref name="desc"/>: <see cref="MipFilter.None"/> samples level 0 only (max LOD 0), W wraps as V (SDL's mapping).</summary>
    public static VkSamplerCreateInfo Sampler(in SamplerDesc desc) => new()
    {
        magFilter = desc.MagFilter == Filter.Linear ? VkFilter.Linear : VkFilter.Nearest,
        minFilter = desc.MinFilter == Filter.Linear ? VkFilter.Linear : VkFilter.Nearest,
        mipmapMode = desc.MipFilter == MipFilter.Linear ? VkSamplerMipmapMode.Linear : VkSamplerMipmapMode.Nearest,
        addressModeU = Wrap(desc.WrapU),
        addressModeV = Wrap(desc.WrapV),
        addressModeW = Wrap(desc.WrapV),
        mipLodBias = 0,
        anisotropyEnable = false,
        maxAnisotropy = 1,
        compareEnable = desc.Compare != CompareOp.Always,
        compareOp = Compare(desc.Compare),
        minLod = 0,
        maxLod = desc.MipFilter == MipFilter.None ? 0 : 1000,
        borderColor = VkBorderColor.FloatTransparentBlack,
        unnormalizedCoordinates = false,
    };

    /// <summary>The primitive topology.</summary>
    public static VkPrimitiveTopology Topology(Primitive primitive) => primitive switch
    {
        Primitive.Lines => VkPrimitiveTopology.LineList,
        Primitive.Points => VkPrimitiveTopology.PointList,
        _ => VkPrimitiveTopology.TriangleList,
    };

    /// <summary>The culled faces.</summary>
    public static VkCullModeFlags Cull(CullMode cull) => cull switch
    {
        CullMode.Back => VkCullModeFlags.Back,
        CullMode.Front => VkCullModeFlags.Front,
        _ => VkCullModeFlags.None,
    };

    /// <summary>
    /// The front face, inverted as on SDL3 (D-074): the vertex wrapper negates clip Y, which mirrors the winding, so a
    /// counter-clockwise front (GL's default) is clockwise here, and culling and <c>gl_FrontFacing</c> match GL.
    /// </summary>
    public static VkFrontFace FrontFace(bool frontCcw) => frontCcw ? VkFrontFace.Clockwise : VkFrontFace.CounterClockwise;

    /// <summary>A load operation.</summary>
    public static VkAttachmentLoadOp Load(LoadOp op) => op switch
    {
        LoadOp.Clear => VkAttachmentLoadOp.Clear,
        LoadOp.DontCare => VkAttachmentLoadOp.DontCare,
        _ => VkAttachmentLoadOp.Load,
    };

    /// <summary>A colour clear value from a <see cref="Color"/> (0..255 to 0..1), as SDL gets it.</summary>
    public static VkClearValue ClearColor(Color color) => new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);

    /// <summary>
    /// The Vulkan viewport for a v1 viewport (GL window coordinates). The framebuffer keeps GL's layout (memory row 0 is
    /// GL's bottom row), so the rectangle passes straight through; like SDL_gpu's Vulkan driver, the viewport is flipped
    /// (negative height, from its top edge), which together with the vertex wrapper's negated clip Y puts NDC -1 on row
    /// <see cref="RectI.Y"/>, as on GL.
    /// </summary>
    /// <remarks>
    /// <paramref name="reverseZ"/> (M23 A6b: the native backend's v1 conventions, <see cref="GpuConventions.ReverseZ"/>):
    /// the depth range is inverted as in <see cref="ReverseZViewport"/>, so v1 programs' standard depth is stored reversed.
    /// </remarks>
    public static VkViewport Viewport(in RectI viewport, float minDepth, float maxDepth, bool reverseZ = false) => new()
    {
        x = viewport.X,
        y = viewport.Y + viewport.Height,
        width = viewport.Width,
        height = -viewport.Height,
        minDepth = reverseZ ? 1f - minDepth : minDepth,
        maxDepth = reverseZ ? 1f - maxDepth : maxDepth,
    };

    /// <summary>A viewport that isn't flipped: v2's Y-down convention (D-077 A4), where row 0 of the rectangle is the target's top row.</summary>
    public static VkViewport UprightViewport(in RectI viewport, float minDepth, float maxDepth) => new()
    {
        x = viewport.X,
        y = viewport.Y,
        width = viewport.Width,
        height = viewport.Height,
        minDepth = minDepth,
        maxDepth = maxDepth,
    };

    /// <summary>
    /// An upright viewport whose depth range is inverted (D-077 A5 answer 1): a v1 program drawn in a v2 graph pass writes
    /// standard depth (near 0, far 1 after the SDL3 toolchain's 0..1 fix-up), which this maps to reverse-Z (near 1, far 0),
    /// so v1 and v2 draws share depth targets without shader changes. Vulkan allows <c>minDepth &gt; maxDepth</c>.
    /// </summary>
    public static VkViewport ReverseZViewport(in RectI viewport, float minDepth, float maxDepth) => new()
    {
        x = viewport.X,
        y = viewport.Y,
        width = viewport.Width,
        height = viewport.Height,
        minDepth = 1f - minDepth,
        maxDepth = 1f - maxDepth,
    };

    /// <summary>
    /// The depth compare of a v1 program's pipeline: as written in a v1 pass, flipped for reverse-Z in a v2 graph pass
    /// (<paramref name="reverseZ"/>; less becomes greater), to go with <see cref="ReverseZViewport"/>.
    /// </summary>
    public static VkCompareOp DepthCompare(CompareOp op, bool reverseZ) => Compare(reverseZ ? GpuConventions2.Full.DepthCompare(op) : op);

    /// <summary>A rectangle clipped to a <paramref name="width"/>×<paramref name="height"/> target (Vulkan rejects negative offsets); empty when outside.</summary>
    public static VkRect2D Clip(in RectI rect, int width, int height)
    {
        var x0 = Math.Clamp(rect.X, 0, width);
        var y0 = Math.Clamp(rect.Y, 0, height);
        var x1 = Math.Clamp(rect.X + rect.Width, x0, width);
        var y1 = Math.Clamp(rect.Y + rect.Height, y0, height);
        return new VkRect2D(x0, y0, (uint)(x1 - x0), (uint)(y1 - y0));
    }

    /// <summary>The image usage for a v1 texture (transfers always: uploads, copies, mipmaps, readbacks and blits).</summary>
    public static VkImageUsageFlags Usage(in TextureDesc desc)
    {
        var samples = Math.Max(1, desc.SampleCount);
        var usage = VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst;
        if ((desc.Usage & TextureUsage.Sampled) != 0 && samples == 1) usage |= VkImageUsageFlags.Sampled; // MSAA textures only resolve
        if ((desc.Usage & TextureUsage.RenderTarget) != 0)
            usage |= desc.Format.IsDepth() ? VkImageUsageFlags.DepthStencilAttachment : VkImageUsageFlags.ColorAttachment;
        // Read-only storage textures are sampled images in the SDL3 toolchain's SPIR-V (ShaderAbi 5), so storage is sampled too.
        if ((desc.Usage & TextureUsage.Storage) != 0) usage |= VkImageUsageFlags.Storage | VkImageUsageFlags.Sampled;
        if ((desc.Usage & TextureUsage.ShadingRate) != 0) usage |= VkImageUsageFlags.FragmentShadingRateAttachmentKHR; // M23b B4
        if ((usage & (VkImageUsageFlags.Sampled | VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.DepthStencilAttachment | VkImageUsageFlags.Storage | VkImageUsageFlags.FragmentShadingRateAttachmentKHR)) == 0)
            usage |= VkImageUsageFlags.Sampled;
        return usage;
    }
}
