namespace Yeti.Backend.Raylib;

/// <summary>
/// GL sampler objects (core since GL 3.3; rlgl has no wrapper): filtering and wrapping set per texture unit for one
/// draw, so engine passes that need repeat, clamp or trilinear sampling don't change a texture the game shares (a
/// texture's own parameters are left alone). Loaded on first use, while rendering. When the entry points are missing
/// (an older context), <see cref="Available"/> is false and callers fall back to setting the texture's parameters.
/// </summary>
/// <remarks>
/// Transitional (M19 S3, moved from Yeti.Client): the terrain and sky renderers still bind GL ids directly. Once they
/// run on the device (S7d) they ask <see cref="IGpuDevice.GetSampler"/> for <see cref="SamplerDesc.TiledTrilinear"/> and
/// <see cref="SamplerDesc.ClampedLinear"/> instead, and this class goes away (S11).
/// </remarks>
internal static unsafe class GlSamplers
{
    private static bool _tried;
    private static uint _tiled, _clamped;

    /// <summary>Whether sampler objects work in this context (loading them on first call).</summary>
    public static bool Available
    {
        get
        {
            if (!_tried) Init();
            return _tiled != 0;
        }
    }

    /// <summary>Repeat, trilinear (for tiling textures with mipmaps, such as terrain layers).</summary>
    public static uint TiledTrilinear => Available ? _tiled : 0;

    /// <summary>Clamp to edge, linear, no mipmaps (for sky panoramas and faces).</summary>
    public static uint ClampedLinear => Available ? _clamped : 0;

    private static void Init()
    {
        _tried = true;
        if (!GlApi.HasSamplers) return;
        _tiled = Create(SamplerDesc.TiledTrilinear);
        _clamped = Create(SamplerDesc.ClampedLinear);
    }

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

    /// <summary>Binds <paramref name="sampler"/> to texture unit <paramref name="unit"/> (0 unbinds: the texture's own parameters apply again).</summary>
    public static void Bind(int unit, uint sampler)
    {
        if (GlApi.HasSamplers) GlApi.BindSampler((uint)unit, sampler);
    }

    /// <summary>Frees the sampler objects (at shutdown, while the context exists).</summary>
    public static void Unload()
    {
        if (_tiled != 0 || _clamped != 0)
        {
            var ids = stackalloc uint[2] { _tiled, _clamped };
            GlApi.DeleteSamplers(2, ids);
        }
        _tiled = _clamped = 0;
        _tried = false;
    }
}

/// <summary>
/// Driver limits rlgl doesn't expose, queried once from the GL context (on first use, which is always while rendering,
/// after the window exists). Transitional (moved from Yeti.Client in S3): the device reports the same values in
/// <see cref="GpuCaps"/>.
/// </summary>
internal static class GlLimits
{
    private static int _maxTextureSize = -1;

    /// <summary><c>GL_MAX_TEXTURE_SIZE</c>, or 0 when it couldn't be queried.</summary>
    public static int MaxTextureSize
    {
        get
        {
            if (_maxTextureSize < 0) _maxTextureSize = GlApi.GetInt(GlApi.MaxTextureSize);
            return _maxTextureSize;
        }
    }
}
