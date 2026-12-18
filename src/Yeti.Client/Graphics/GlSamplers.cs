using Raylib_cs;

namespace Yeti.Graphics;

/// <summary>
/// GL sampler objects (core since GL 3.3; rlgl has no wrapper): filtering and wrapping set per texture unit for one
/// draw, so engine passes that need repeat, clamp or trilinear sampling don't change a texture the game shares (a
/// texture's own parameters are left alone). Loaded on first use, while rendering. When the entry points are missing
/// (an older context), <see cref="Available"/> is false and callers fall back to setting the texture's parameters.
/// </summary>
internal static unsafe class GlSamplers
{
    private const int GlTextureMagFilter = 0x2800, GlTextureMinFilter = 0x2801, GlTextureWrapS = 0x2802, GlTextureWrapT = 0x2803;
    private const int GlLinear = 0x2601, GlLinearMipmapLinear = 0x2703, GlRepeat = 0x2901, GlClampToEdge = 0x812F;

    private static bool _tried;
    private static delegate* unmanaged<int, uint*, void> _gen;
    private static delegate* unmanaged<int, uint*, void> _delete;
    private static delegate* unmanaged<uint, int, int, void> _parameter;
    private static delegate* unmanaged<uint, uint, void> _bind;
    private static uint _tiled, _clamped;

    /// <summary>Whether sampler objects work in this context (loading them on first call).</summary>
    public static bool Available
    {
        get
        {
            if (!_tried) Init();
            return _bind != null && _tiled != 0;
        }
    }

    /// <summary>Repeat, trilinear (for tiling textures with mipmaps, such as terrain layers).</summary>
    public static uint TiledTrilinear => Available ? _tiled : 0;

    /// <summary>Clamp to edge, linear, no mipmaps (for sky panoramas and faces).</summary>
    public static uint ClampedLinear => Available ? _clamped : 0;

    private static void Init()
    {
        _tried = true;
        try
        {
            if (Rlgl.GetVersion() < GlVersion.OpenGl33) return;
            _gen = (delegate* unmanaged<int, uint*, void>)Proc("glGenSamplers"u8);
            _delete = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteSamplers"u8);
            _parameter = (delegate* unmanaged<uint, int, int, void>)Proc("glSamplerParameteri"u8);
            _bind = (delegate* unmanaged<uint, uint, void>)Proc("glBindSampler"u8);
            if (_gen == null || _delete == null || _parameter == null || _bind == null)
            {
                _bind = null;
                return;
            }
            _tiled = Create(GlLinearMipmapLinear, GlRepeat);
            _clamped = Create(GlLinear, GlClampToEdge);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            _bind = null;
        }
    }

    private static uint Create(int minFilter, int wrap)
    {
        uint id;
        _gen(1, &id);
        if (id == 0) return 0;
        _parameter(id, GlTextureMinFilter, minFilter);
        _parameter(id, GlTextureMagFilter, GlLinear);
        _parameter(id, GlTextureWrapS, wrap);
        _parameter(id, GlTextureWrapT, wrap);
        return id;
    }

    /// <summary>Binds <paramref name="sampler"/> to texture unit <paramref name="unit"/> (0 unbinds: the texture's own parameters apply again).</summary>
    public static void Bind(int unit, uint sampler)
    {
        if (_bind != null) _bind((uint)unit, sampler);
    }

    /// <summary>Frees the sampler objects (at shutdown, while the context exists).</summary>
    public static void Unload()
    {
        if (_delete != null)
        {
            var ids = stackalloc uint[2] { _tiled, _clamped };
            _delete(2, ids);
        }
        _tiled = _clamped = 0;
        _tried = false;
        _gen = null;
        _delete = null;
        _parameter = null;
        _bind = null;
    }

    private static void* Proc(ReadOnlySpan<byte> name)
    {
        fixed (byte* p = name) return Rlgl.GetProcAddress((sbyte*)p);
    }
}
