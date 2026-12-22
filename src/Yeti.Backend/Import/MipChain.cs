namespace Yeti.Backend;

/// <summary>Which part of an image a texture holds (M24 A7): glTF's metallic-roughness image becomes two grey textures.</summary>
internal enum ImageChannel : byte
{
    /// <summary>The image as it is.</summary>
    All,

    /// <summary>The green channel as opaque grey (roughness).</summary>
    Green,

    /// <summary>The blue channel as opaque grey (metalness).</summary>
    Blue,
}

/// <summary>
/// Where an imported image can be read again (M24 A7, texture streaming): bytes of a file in the asset server's provider.
/// </summary>
/// <param name="Path">The file.</param>
/// <param name="Offset">Where the encoded image starts in it.</param>
/// <param name="Length">Its length in bytes, or -1 for the whole file.</param>
/// <param name="Extension">The image format's extension, with its dot.</param>
/// <param name="Channel">The part of the image the texture holds.</param>
internal sealed record ImageSource(string Path, long Offset, int Length, string Extension, ImageChannel Channel = ImageChannel.All);

/// <summary>A model material map that can stream its mips (<see cref="ModelData.Streamed"/>).</summary>
/// <param name="Material">The material's index.</param>
/// <param name="Map">The map's index.</param>
/// <param name="Source">Where its image is.</param>
/// <param name="Width">The image's width (mip 0).</param>
/// <param name="Height">The image's height (mip 0).</param>
/// <param name="Top">The image's mip that is level 0 of the texture made at import.</param>
internal readonly record struct StreamedMap(int Material, int Map, ImageSource Source, int Width, int Height, int Top);

/// <summary>
/// Mip chains of RGBA8 images on the CPU (M24 A7), for streaming images whose file holds no mips. Each level is the
/// average of 2×2 texels of the one above, as the GPU's linear blits generate them. Pure; runs on asset workers.
/// </summary>
internal static class MipChain
{
    /// <summary>The most detailed mip whose chain (from it down to 1×1, as RGBA8) fits <paramref name="bytes"/>; the last one at least.</summary>
    public static int StartLevel(int width, int height, long bytes)
    {
        var levels = Levels(width, height);
        long total = 0;
        var top = levels - 1;
        for (var i = levels - 1; i >= 0; i--)
        {
            var (w, h) = TextureFormats.LevelSize(width, height, i);
            total += (long)w * h * 4;
            if (total > bytes) break;
            top = i;
        }
        return top;
    }

    /// <summary>A full chain's level count.</summary>
    public static int Levels(int width, int height) => 1 + System.Numerics.BitOperations.Log2((uint)Math.Max(1, Math.Max(width, height)));

    /// <summary>Levels <paramref name="first"/> to <paramref name="first"/> + <paramref name="count"/> - 1 of <paramref name="image"/> (RGBA8).</summary>
    public static byte[][] Build(ImageData image, int first, int count)
    {
        if (image.Format != TextureFormat.Rgba8) throw new ArgumentException($"A {image.Format} image: only RGBA8 has a CPU mip chain.", nameof(image));
        var result = new byte[count][];
        var (level, w, h) = (image.Pixels, image.Width, image.Height);
        for (var i = 0; i < first + count; i++)
        {
            if (i > 0) (level, w, h) = Half(level, w, h);
            if (i >= first) result[i - first] = level;
        }
        return result;
    }

    /// <summary><paramref name="image"/> with only <paramref name="channel"/>, as the importer splits it.</summary>
    public static ImageData Extract(ImageData image, ImageChannel channel)
    {
        if (channel == ImageChannel.All || image.Format != TextureFormat.Rgba8) return image;
        var pixels = image.Pixels; // the caller's own decoded copy: rewritten in place
        var offset = channel == ImageChannel.Green ? 1 : 2;
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            pixels[i] = pixels[i + 1] = pixels[i + 2] = pixels[i + offset];
            pixels[i + 3] = 255;
        }
        return image;
    }

    private static (byte[] Pixels, int Width, int Height) Half(byte[] source, int width, int height)
    {
        int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2);
        var result = GC.AllocateUninitializedArray<byte>(w * h * 4);
        int right = width > 1 ? 4 : 0, below = height > 1 ? width * 4 : 0;
        for (var y = 0; y < h; y++)
        {
            var from = source.AsSpan(y * (height > 1 ? 2 : 1) * width * 4);
            var to = result.AsSpan(y * w * 4, w * 4);
            for (int x = 0, s = 0; x < to.Length; x += 4, s += width > 1 ? 8 : 4)
                for (var c = 0; c < 4; c++)
                    to[x + c] = (byte)((from[s + c] + from[s + right + c] + from[s + below + c] + from[s + below + right + c] + 2) >> 2);
        }
        return (result, w, h);
    }
}
