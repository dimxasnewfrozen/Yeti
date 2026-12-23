using Yeti.Backend;
using Yeti.Backend.Raylib;

namespace Yeti.Import.Tool;

/// <summary>
/// Decodes the non-PNG formats the game itself can load (JPEG and BMP), with the decoders the game uses at run time on
/// every backend, so a product has exactly the pixels its source would have shown. It needs no window or GL context. PNG
/// never comes here: Yeti.Import reads it.
/// </summary>
/// <remarks>
/// TGA decodes neither here nor at run time (raylib's build has it off): it ships as it is, with a warning
/// (<see cref="Unsupported"/>).
/// </remarks>
internal sealed class RaylibTextureDecoder : ITextureDecoder
{
    /// <summary>Texture extensions the texture processor knows but the engine can't decode: they ship as they are.</summary>
    public static readonly string[] Unsupported = [".tga"];

    public bool TryDecode(ReadOnlySpan<byte> data, string extension, out DecodedImage? image, out string? error)
    {
        image = null;
        if (!RaylibImporters.Instance.TryDecodeImage(data, extension, out var decoded, out error) || decoded is null)
        {
            error ??= "not an image the game decodes";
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
