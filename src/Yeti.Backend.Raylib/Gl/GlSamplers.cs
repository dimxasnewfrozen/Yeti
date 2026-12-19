namespace Yeti.Backend.Raylib;

/// <summary>
/// GL sampler objects (core since GL 3.3) for the device's <see cref="GlDevice.GetSampler"/>, and the GL values of a
/// <see cref="SamplerDesc"/>'s filtering and wrapping (also set as a texture's own parameters).
/// </summary>
internal static unsafe class GlSamplers
{
    /// <summary>Creates a sampler object for <paramref name="desc"/> (0 when it couldn't).</summary>
    internal static uint Create(in SamplerDesc desc)
    {
        uint id;
        GlApi.GenSamplers(1, &id);
        if (id == 0) return 0;
        GlApi.SamplerParameteri(id, GlApi.TextureMinFilter, MinFilter(desc));
        GlApi.SamplerParameteri(id, GlApi.TextureMagFilter, desc.MagFilter == Filter.Nearest ? GlApi.Nearest : GlApi.Linear);
        GlApi.SamplerParameteri(id, GlApi.TextureWrapS, Wrap(desc.WrapU));
        GlApi.SamplerParameteri(id, GlApi.TextureWrapT, Wrap(desc.WrapV));
        if (desc.Compare != CompareOp.Always)
        {
            GlApi.SamplerParameteri(id, GlApi.TextureCompareMode, GlApi.CompareRefToTexture);
            GlApi.SamplerParameteri(id, GlApi.TextureCompareFunc, GlDevice.Compare(desc.Compare));
        }
        return id;
    }

    /// <summary>The GL minification filter for a sampler description.</summary>
    internal static int MinFilter(in SamplerDesc desc) => (desc.MinFilter, desc.MipFilter) switch
    {
        (Filter.Nearest, MipFilter.None) => GlApi.Nearest,
        (Filter.Linear, MipFilter.None) => GlApi.Linear,
        (Filter.Nearest, MipFilter.Nearest) => GlApi.NearestMipmapNearest,
        (Filter.Linear, MipFilter.Nearest) => GlApi.LinearMipmapNearest,
        (Filter.Nearest, MipFilter.Linear) => GlApi.NearestMipmapLinear,
        _ => GlApi.LinearMipmapLinear,
    };

    /// <summary>The GL wrap mode.</summary>
    internal static int Wrap(WrapMode mode) => mode switch
    {
        WrapMode.Clamp => GlApi.ClampToEdge,
        WrapMode.Mirror => GlApi.MirroredRepeat,
        _ => GlApi.Repeat,
    };
}
