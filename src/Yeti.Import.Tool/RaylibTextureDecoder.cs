using Yeti.Backend;
using Yeti.Backend.Raylib;

namespace Yeti.Import.Tool;

/// <summary>
/// Decodes the non-PNG formats the game itself can load, with raylib's CPU decoder (stb_image through
/// <c>LoadImageFromMemory</c>): the same decoder the game uses at run time on both backends, so a product has exactly the
/// pixels its source would have shown. It needs no window or GL context. PNG never comes here: Yeti.Import reads it.
/// </summary>
/// <remarks>
/// That is <b>BMP only</b>. The raylib build Raylib-cs ships keeps raylib's default <c>config.h</c>, where
/// <c>SUPPORT_FILEFORMAT_JPG</c> and <c>SUPPORT_FILEFORMAT_TGA</c> are off, so JPEG and TGA decode neither here nor at run
/// time (checked: <c>LoadImageFromMemory</c> answers "Data format not supported"). They ship as they are, with a warning
/// (<see cref="Unsupported"/>); decoding them would take a new image library, which isn't approved (AGENTS rule 8).
/// </remarks>
internal sealed class RaylibTextureDecoder : ITextureDecoder
{
    /// <summary>The extensions this decoder handles.</summary>
    public static readonly string[] Extensions = [".bmp"];

    /// <summary>Texture extensions the texture processor knows but raylib's build can't decode: they ship as they are.</summary>
    public static readonly string[] Unsupported = [".jpg", ".jpeg", ".tga"];

    public bool TryDecode(ReadOnlySpan<byte> data, string extension, out DecodedImage? image, out string? error)
    {
        image = null;
        if (!RaylibImporters.Instance.TryDecodeImage(data, extension, out var decoded, out error) || decoded is null)
        {
            error ??= "not an image raylib decodes";
            return false;
        }
        if (decoded.Format != TextureFormat.Rgba8)
        {
            error = $"a {decoded.Format} image: only 8-bit images are block compressed";
            return false;
        }
        image = new DecodedImage(decoded.Width, decoded.Height, decoded.Pixels);
        return true;
    }
}
