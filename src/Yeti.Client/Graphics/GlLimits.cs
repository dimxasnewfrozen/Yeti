using System.Runtime.InteropServices;
using Raylib_cs;

namespace Yeti.Graphics;

/// <summary>
/// Driver limits rlgl doesn't expose, queried once from the GL context (on first use, which is always while rendering,
/// after the window exists). Every query has a safe fallback when the GL entry point can't be found.
/// </summary>
internal static unsafe class GlLimits
{
    private const int GlMaxTextureSize = 0x0D33;
    private static int _maxAtlasSize;

    /// <summary>The largest shadow atlas side: <c>GL_MAX_TEXTURE_SIZE</c>, or <see cref="ShadowMath.DefaultMaxAtlasSize"/>.</summary>
    public static int MaxAtlasSize
    {
        get
        {
            if (_maxAtlasSize == 0) _maxAtlasSize = ShadowMath.AtlasLimit(QueryInt(GlMaxTextureSize));
            return _maxAtlasSize;
        }
    }

    /// <summary><c>glGetIntegerv(name)</c>, or 0 when the entry point can't be resolved.</summary>
    private static int QueryInt(int name)
    {
        try
        {
            var proc = Resolve("glGetIntegerv");
            if (proc == 0) return 0;
            var value = 0;
            ((delegate* unmanaged<int, int*, void>)proc)(name, &value);
            return value;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return 0;
        }
    }

    private static nint Resolve(string proc)
    {
        var bytes = stackalloc sbyte[64];
        var n = 0;
        foreach (var c in proc) bytes[n++] = (sbyte)c;
        bytes[n] = 0;
        var address = (nint)Rlgl.GetProcAddress(bytes);
        if (address != 0) return address;
        // GL 1.x entry points: wglGetProcAddress (behind rlgl on Windows) returns null for them; GLFW's lookup doesn't.
        if (NativeLibrary.TryLoad("raylib", typeof(Raylib).Assembly, null, out var lib)
            && NativeLibrary.TryGetExport(lib, "glfwGetProcAddress", out var glfw))
            return (nint)((delegate* unmanaged<sbyte*, void*>)glfw)(bytes);
        return 0;
    }
}
