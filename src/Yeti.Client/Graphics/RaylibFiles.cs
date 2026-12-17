using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Raylib_cs;
using Yeti.Assets;

namespace Yeti.Graphics;

/// <summary>
/// Routes raylib's own file reads (<c>LoadFileData</c>/<c>LoadFileText</c>) to an <see cref="AssetLoadContext"/>'s
/// <see cref="IFileProvider"/> for the length of one native call, for loaders that only take a file name (models and
/// their side files: glTF buffers and images, OBJ material libraries and textures; model animations).
/// </summary>
/// <remarks>
/// <para>raylib's file callbacks are global, so a route is installed only on the main thread around one call and removed
/// right after; nothing else reads files through raylib meanwhile (every other loader decodes from memory). Relative
/// names (raylib's OBJ loader changes into the model's directory and asks for <c>x.mtl</c>) resolve against the asset's
/// directory, and a name that isn't found is retried URI-unescaped (glTF image URIs such as <c>my%20image.png</c>).</para>
/// <para>Every file raylib reads this way is recorded, so the caller can report what was missing.</para>
/// </remarks>
internal static unsafe class RaylibFiles
{
    [ThreadStatic] private static AssetLoadContext? _context;
    [ThreadStatic] private static List<string>? _missing;

    /// <summary>Routes raylib's file reads to <paramref name="context"/> until the returned scope is disposed.</summary>
    public static Scope Route(AssetLoadContext context)
    {
        if (_context != null) throw new InvalidOperationException("raylib file reads are already routed.");
        _context = context;
        _missing = null;
        Raylib.SetLoadFileDataCallback(&LoadData);
        Raylib.SetLoadFileTextCallback(&LoadText);
        return new Scope();
    }

    /// <summary>Files raylib asked for that the provider doesn't have, during the current or last route.</summary>
    public static IReadOnlyList<string> Missing => (IReadOnlyList<string>?)_missing ?? [];

    /// <summary>Removes the route: raylib reads the disk again.</summary>
    public readonly struct Scope : IDisposable
    {
        /// <inheritdoc />
        public void Dispose()
        {
            Raylib.SetLoadFileDataCallback(null);
            Raylib.SetLoadFileTextCallback(null);
            _context = null;
        }
    }

    private static byte[]? Read(sbyte* fileName)
    {
        var context = _context;
        string? name = null;
        try
        {
            name = Marshal.PtrToStringUTF8((nint)fileName);
            if (context == null || string.IsNullOrEmpty(name)) return null;
            var path = context.Resolve(name);
            if (!context.Files.Exists(path))
            {
                var unescaped = Uri.UnescapeDataString(name);
                if (unescaped != name && context.Files.Exists(context.Resolve(unescaped))) path = context.Resolve(unescaped);
                else
                {
                    (_missing ??= []).Add(path);
                    return null;
                }
            }
            return context.Files.ReadAllBytes(path);
        }
        catch (Exception)
        {
            // Nothing may escape an [UnmanagedCallersOnly] callback (the process would fail fast): a corrupt zip, a
            // disposed provider or anything a custom provider throws just makes the file missing.
            (_missing ??= []).Add(name ?? "?");
            return null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte* LoadData(sbyte* fileName, int* dataSize)
    {
        *dataSize = 0;
        var bytes = Read(fileName);
        if (bytes == null) return null;
        var memory = (byte*)Raylib.MemAlloc((uint)Math.Max(bytes.Length, 1)); // raylib frees it with UnloadFileData
        if (memory == null) return null;
        bytes.AsSpan().CopyTo(new Span<byte>(memory, bytes.Length));
        *dataSize = bytes.Length;
        return memory;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static sbyte* LoadText(sbyte* fileName)
    {
        var bytes = Read(fileName);
        if (bytes == null) return null;
        // Like raylib's own LoadFileText: the bytes as they are, NUL-terminated (UTF-8 BOM dropped).
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble)) span = span[3..];
        var memory = (byte*)Raylib.MemAlloc((uint)span.Length + 1); // raylib frees it with UnloadFileText
        if (memory == null) return null;
        span.CopyTo(new Span<byte>(memory, span.Length));
        memory[span.Length] = 0;
        return (sbyte*)memory;
    }
}
