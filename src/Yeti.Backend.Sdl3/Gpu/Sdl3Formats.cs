using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>Maps the device contract's enums onto SDL_gpu's (docs/design/sdl3-backend.md 2.2, 2.5, 2.6).</summary>
internal static class Sdl3Formats
{
    /// <summary>The SDL format for <paramref name="format"/>; <paramref name="depth24"/> is what Depth24 maps to on this GPU (D24, else D32F).</summary>
    public static SDL.GPUTextureFormat Texture(TextureFormat format, SDL.GPUTextureFormat depth24) => format switch
    {
        TextureFormat.Rgba8 => SDL.GPUTextureFormat.R8G8B8A8Unorm,
        TextureFormat.Rgba16F => SDL.GPUTextureFormat.R16G16B16A16Float,
        TextureFormat.Rgba32F => SDL.GPUTextureFormat.R32G32B32A32Float,
        TextureFormat.R32F => SDL.GPUTextureFormat.R32Float,
        TextureFormat.Rg16F => SDL.GPUTextureFormat.R16G16Float,
        TextureFormat.R8 => SDL.GPUTextureFormat.R8Unorm,
        TextureFormat.Depth24 => depth24,
        TextureFormat.Depth32F => SDL.GPUTextureFormat.D32Float,
        TextureFormat.Bc1 => SDL.GPUTextureFormat.BC1RGBAUnorm,
        TextureFormat.Bc4 => SDL.GPUTextureFormat.BC4RUnorm,
        TextureFormat.Bc5 => SDL.GPUTextureFormat.BC5RGUnorm,
        TextureFormat.Bc7 => SDL.GPUTextureFormat.BC7RGBAUnorm,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "No SDL texture format."),
    };

    /// <summary>The sample count enum for 1, 2, 4 or 8 samples (anything else rounds down to one of them).</summary>
    public static SDL.GPUSampleCount Samples(int count) => count switch
    {
        >= 8 => SDL.GPUSampleCount.SampleCount8,
        >= 4 => SDL.GPUSampleCount.SampleCount4,
        >= 2 => SDL.GPUSampleCount.SampleCount2,
        _ => SDL.GPUSampleCount.SampleCount1,
    };

    /// <summary>0..3 for 1, 2, 4, 8 samples (the index of a pipeline's variant).</summary>
    public static int SampleIndex(int count) => count switch
    {
        >= 8 => 3,
        >= 4 => 2,
        >= 2 => 1,
        _ => 0,
    };

    /// <summary>The vertex element format; <c>UByte4</c>/<c>UShort4</c> are integer inputs (the shader's <c>uvec4</c>, design 3.1).</summary>
    public static SDL.GPUVertexElementFormat Vertex(VertexFormat format) => format switch
    {
        VertexFormat.Float => SDL.GPUVertexElementFormat.Float,
        VertexFormat.Float2 => SDL.GPUVertexElementFormat.Float2,
        VertexFormat.Float3 => SDL.GPUVertexElementFormat.Float3,
        VertexFormat.Float4 => SDL.GPUVertexElementFormat.Float4,
        VertexFormat.UByte4Norm => SDL.GPUVertexElementFormat.Ubyte4Norm,
        VertexFormat.UByte4 => SDL.GPUVertexElementFormat.Ubyte4,
        VertexFormat.UShort4 => SDL.GPUVertexElementFormat.Ushort4,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "No SDL vertex format."),
    };

    /// <summary>A blend factor.</summary>
    public static SDL.GPUBlendFactor Blend(BlendFactor factor) => factor switch
    {
        BlendFactor.Zero => SDL.GPUBlendFactor.Zero,
        BlendFactor.One => SDL.GPUBlendFactor.One,
        BlendFactor.SrcColor => SDL.GPUBlendFactor.SrcColor,
        BlendFactor.OneMinusSrcColor => SDL.GPUBlendFactor.OneMinusSrcColor,
        BlendFactor.SrcAlpha => SDL.GPUBlendFactor.SrcAlpha,
        BlendFactor.OneMinusSrcAlpha => SDL.GPUBlendFactor.OneMinusSrcAlpha,
        BlendFactor.DstColor => SDL.GPUBlendFactor.DstColor,
        BlendFactor.OneMinusDstColor => SDL.GPUBlendFactor.OneMinusDstColor,
        BlendFactor.DstAlpha => SDL.GPUBlendFactor.DstAlpha,
        BlendFactor.OneMinusDstAlpha => SDL.GPUBlendFactor.OneMinusDstAlpha,
        _ => SDL.GPUBlendFactor.One,
    };

    /// <summary>A blend equation.</summary>
    public static SDL.GPUBlendOp Blend(BlendOp op) => op switch
    {
        BlendOp.Subtract => SDL.GPUBlendOp.Subtract,
        BlendOp.ReverseSubtract => SDL.GPUBlendOp.ReverseSubtract,
        BlendOp.Min => SDL.GPUBlendOp.Min,
        BlendOp.Max => SDL.GPUBlendOp.Max,
        _ => SDL.GPUBlendOp.Add,
    };

    /// <summary>A comparison (depth tests and shadow samplers).</summary>
    public static SDL.GPUCompareOp Compare(CompareOp op) => op switch
    {
        CompareOp.Less => SDL.GPUCompareOp.Less,
        CompareOp.LessEqual => SDL.GPUCompareOp.LessOrEqual,
        CompareOp.Equal => SDL.GPUCompareOp.Equal,
        CompareOp.Greater => SDL.GPUCompareOp.Greater,
        CompareOp.GreaterEqual => SDL.GPUCompareOp.GreaterOrEqual,
        CompareOp.Never => SDL.GPUCompareOp.Never,
        _ => SDL.GPUCompareOp.Always,
    };

    /// <summary>The colour write mask.</summary>
    public static SDL.GPUColorComponentFlags Mask(ColorMask mask)
    {
        SDL.GPUColorComponentFlags flags = 0;
        if ((mask & ColorMask.R) != 0) flags |= SDL.GPUColorComponentFlags.R;
        if ((mask & ColorMask.G) != 0) flags |= SDL.GPUColorComponentFlags.G;
        if ((mask & ColorMask.B) != 0) flags |= SDL.GPUColorComponentFlags.B;
        if ((mask & ColorMask.A) != 0) flags |= SDL.GPUColorComponentFlags.A;
        return flags;
    }

    /// <summary>A wrap mode.</summary>
    public static SDL.GPUSamplerAddressMode Wrap(WrapMode wrap) => wrap switch
    {
        WrapMode.Clamp => SDL.GPUSamplerAddressMode.ClampToEdge,
        WrapMode.Mirror => SDL.GPUSamplerAddressMode.MirroredRepeat,
        _ => SDL.GPUSamplerAddressMode.Repeat,
    };

    /// <summary>
    /// The sampler for <paramref name="desc"/>: <see cref="MipFilter.None"/> samples level 0 only (max LOD 0).
    /// Anisotropic filtering is on when the description uses it (<see cref="SamplerDesc.UsesAnisotropy"/>), up to 16
    /// (SDL clamps it to the device's limit). The mip bias (<see cref="SamplerDesc.MipLodBias"/>) is passed on, clamped to
    /// <see cref="SamplerDesc.MaxMipLodBias"/>.
    /// </summary>
    public static SDL.GPUSamplerCreateInfo Sampler(in SamplerDesc desc)
    {
        var info = new SDL.GPUSamplerCreateInfo
        {
            MinFilter = desc.MinFilter == Filter.Linear ? SDL.GPUFilter.Linear : SDL.GPUFilter.Nearest,
            MagFilter = desc.MagFilter == Filter.Linear ? SDL.GPUFilter.Linear : SDL.GPUFilter.Nearest,
            MipmapMode = desc.MipFilter == MipFilter.Linear ? SDL.GPUSamplerMipmapMode.Linear : SDL.GPUSamplerMipmapMode.Nearest,
            AddressModeU = Wrap(desc.WrapU),
            AddressModeV = Wrap(desc.WrapV),
            AddressModeW = Wrap(desc.WrapV),
            MinLod = 0,
            MaxLod = desc.MipFilter == MipFilter.None ? 0 : 1000,
            CompareOp = Compare(desc.Compare),
        };
        info.EnableCompare = desc.Compare != CompareOp.Always;
        var anisotropy = desc.AnisotropyFor(SamplerDesc.MaxAnisotropyLimit);
        info.EnableAnisotropy = anisotropy > 1;
        info.MaxAnisotropy = anisotropy;
        info.MipLodBias = desc.MipLodBiasFor(SamplerDesc.MaxMipLodBias);
        return info;
    }

    /// <summary>
    /// The SDL clear colour for a <see cref="Color"/> (0..255 to 0..1), as GL's <c>glClearColor</c> gets it from the
    /// GL device.
    /// </summary>
    public static SDL.FColor Clear(Color color) => new() { R = color.R / 255f, G = color.G / 255f, B = color.B / 255f, A = color.A / 255f };

    /// <summary>Bytes per texel as SDL stores and downloads <paramref name="format"/>.</summary>
    public static int BytesPerPixel(SDL.GPUTextureFormat format) => format switch
    {
        SDL.GPUTextureFormat.R8Unorm => 1,
        SDL.GPUTextureFormat.R16G16B16A16Float => 8,
        SDL.GPUTextureFormat.R32G32B32A32Float => 16,
        _ => 4,
    };
}
