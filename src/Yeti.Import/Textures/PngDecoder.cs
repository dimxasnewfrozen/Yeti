using System.Buffers.Binary;
using System.IO.Compression;

namespace Yeti.Import;

/// <summary>
/// A small, defensive PNG decoder for the import pipeline, so <c>Yeti.Import</c> reads the most common texture format
/// with no native library. Every colour type, bit depths 1 to 16 (16-bit keeps the high byte), palettes with
/// transparency, and Adam7 interlacing. Gamma, ICC and other ancillary chunks are ignored, as the runtime's decoder
/// does. Sizes and lengths are checked before anything is allocated.
/// </summary>
internal static class PngDecoder
{
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsPng(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..8].SequenceEqual(Signature);

    /// <exception cref="InvalidDataException">The file isn't a valid PNG, or exceeds <paramref name="maxSide"/>.</exception>
    public static DecodedImage Decode(ReadOnlySpan<byte> data, int maxSide = 16384)
    {
        if (!IsPng(data)) throw new InvalidDataException("not a PNG file (bad signature)");
        int width = 0, height = 0, bitDepth = 0, colorType = -1, interlace = 0;
        byte[]? palette = null;
        byte[]? paletteAlpha = null;
        ushort[]? transparentKey = null;
        using var idat = new MemoryStream();
        var position = 8;
        var sawHeader = false;
        while (true)
        {
            if (position + 8 > data.Length) throw new InvalidDataException("truncated PNG (no IEND)");
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            var type = data.Slice(position + 4, 4);
            if (length > int.MaxValue || position + 12L + length > data.Length) throw new InvalidDataException("truncated PNG chunk");
            var body = data.Slice(position + 8, (int)length);
            position += 12 + (int)length;

            if (type.SequenceEqual("IHDR"u8))
            {
                if (sawHeader || length != 13) throw new InvalidDataException("bad PNG header");
                sawHeader = true;
                width = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(body), int.MaxValue);
                height = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(body[4..]), int.MaxValue);
                bitDepth = body[8];
                colorType = body[9];
                interlace = body[12];
                if (width <= 0 || height <= 0) throw new InvalidDataException("PNG has no pixels");
                if (width > maxSide || height > maxSide) throw new InvalidDataException($"PNG is {width}x{height}; the import limit is {maxSide} per side");
                if (body[10] != 0 || body[11] != 0 || interlace > 1) throw new InvalidDataException("unsupported PNG compression, filter or interlace method");
                var validDepth = colorType switch
                {
                    0 => bitDepth is 1 or 2 or 4 or 8 or 16,
                    3 => bitDepth is 1 or 2 or 4 or 8,
                    2 or 4 or 6 => bitDepth is 8 or 16,
                    _ => false,
                };
                if (!validDepth) throw new InvalidDataException($"unsupported PNG colour type {colorType} with bit depth {bitDepth}");
            }
            else if (!sawHeader)
            {
                throw new InvalidDataException("PNG doesn't start with IHDR");
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (length % 3 != 0 || length > 768) throw new InvalidDataException("bad PNG palette");
                palette = body.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (colorType == 3) paletteAlpha = body.ToArray();
                else if (colorType == 0 && length == 2) transparentKey = [BinaryPrimitives.ReadUInt16BigEndian(body)];
                else if (colorType == 2 && length == 6)
                    transparentKey = [BinaryPrimitives.ReadUInt16BigEndian(body), BinaryPrimitives.ReadUInt16BigEndian(body[2..]), BinaryPrimitives.ReadUInt16BigEndian(body[4..])];
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (idat.Length + length > 1L << 31) throw new InvalidDataException("PNG image data too large");
                idat.Write(body);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
            else if ((type[0] & 0x20) == 0)
            {
                throw new InvalidDataException($"unknown critical PNG chunk {System.Text.Encoding.ASCII.GetString(type)}");
            }
        }
        if (!sawHeader) throw new InvalidDataException("PNG has no header");
        if (colorType == 3 && palette is null) throw new InvalidDataException("palette PNG without a palette");

        var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };
        var bitsPerPixel = channels * bitDepth;
        var bytesPerPixel = Math.Max(1, bitsPerPixel / 8);

        // The exact size of the inflated stream, from the header alone, so a decompression bomb is cut off.
        long expected = 0;
        var passes = interlace == 1 ? Adam7 : [(0, 0, 1, 1)];
        foreach (var (x0, y0, dx, dy) in passes)
        {
            var (pw, ph) = PassSize(width, height, x0, y0, dx, dy);
            if (pw > 0 && ph > 0) expected += ph * (1 + ((long)pw * bitsPerPixel + 7) / 8);
        }
        if (expected > 1L << 31) throw new InvalidDataException("PNG image data too large");

        var raw = new byte[expected];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        {
            var read = 0;
            while (read < raw.Length)
            {
                int n;
                try { n = z.Read(raw, read, raw.Length - read); }
                catch (InvalidDataException e) { throw new InvalidDataException($"corrupt PNG image data ({e.Message})", e); }
                if (n == 0) throw new InvalidDataException("PNG image data is shorter than its size");
                read += n;
            }
        }

        var rgba = new byte[(long)width * height * 4];
        var offset = 0;
        foreach (var (x0, y0, dx, dy) in passes)
        {
            var (pw, ph) = PassSize(width, height, x0, y0, dx, dy);
            if (pw == 0 || ph == 0) continue;
            var stride = (int)(((long)pw * bitsPerPixel + 7) / 8);
            var previous = new byte[stride];
            var current = new byte[stride];
            for (var y = 0; y < ph; y++)
            {
                var filter = raw[offset];
                raw.AsSpan(offset + 1, stride).CopyTo(current);
                offset += 1 + stride;
                Unfilter(filter, current, previous, bytesPerPixel);
                for (var x = 0; x < pw; x++)
                {
                    var target = (((long)(y0 + y * dy) * width) + x0 + x * dx) * 4;
                    WritePixel(current, x, colorType, bitDepth, palette, paletteAlpha, transparentKey, rgba.AsSpan((int)target, 4));
                }
                (previous, current) = (current, previous);
            }
        }
        return new DecodedImage(width, height, rgba);
    }

    private static readonly (int X0, int Y0, int Dx, int Dy)[] Adam7 =
        [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    private static (int Width, int Height) PassSize(int width, int height, int x0, int y0, int dx, int dy) =>
        (width > x0 ? (width - x0 + dx - 1) / dx : 0, height > y0 ? (height - y0 + dy - 1) / dy : 0);

    private static void Unfilter(byte filter, Span<byte> row, ReadOnlySpan<byte> up, int bpp)
    {
        switch (filter)
        {
            case 0: break;
            case 1: for (var i = bpp; i < row.Length; i++) row[i] += row[i - bpp]; break;
            case 2: for (var i = 0; i < row.Length; i++) row[i] += up[i]; break;
            case 3:
                for (var i = 0; i < row.Length; i++) row[i] += (byte)(((i >= bpp ? row[i - bpp] : 0) + up[i]) >> 1);
                break;
            case 4:
                for (var i = 0; i < row.Length; i++)
                {
                    int a = i >= bpp ? row[i - bpp] : 0, b = up[i], c = i >= bpp ? up[i - bpp] : 0;
                    int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    row[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
                }
                break;
            default: throw new InvalidDataException($"bad PNG filter type {filter}");
        }
    }

    private static int Sample(ReadOnlySpan<byte> row, int index, int bitDepth)
    {
        switch (bitDepth)
        {
            case 16: return BinaryPrimitives.ReadUInt16BigEndian(row[(index * 2)..]);
            case 8: return row[index];
            default:
                var perByte = 8 / bitDepth;
                var shift = 8 - bitDepth * (index % perByte + 1);
                return (row[index / perByte] >> shift) & ((1 << bitDepth) - 1);
        }
    }

    private static byte To8(int value, int bitDepth) => bitDepth switch
    {
        16 => (byte)(value >> 8),
        8 => (byte)value,
        _ => (byte)(value * 255 / ((1 << bitDepth) - 1)),
    };

    private static void WritePixel(ReadOnlySpan<byte> row, int x, int colorType, int bitDepth, byte[]? palette, byte[]? paletteAlpha, ushort[]? key, Span<byte> o)
    {
        switch (colorType)
        {
            case 0:
            {
                var g = Sample(row, x, bitDepth);
                o[0] = o[1] = o[2] = To8(g, bitDepth);
                o[3] = key is not null && key[0] == g ? (byte)0 : (byte)255;
                break;
            }
            case 2:
            {
                int r = Sample(row, x * 3, bitDepth), g = Sample(row, x * 3 + 1, bitDepth), b = Sample(row, x * 3 + 2, bitDepth);
                o[0] = To8(r, bitDepth); o[1] = To8(g, bitDepth); o[2] = To8(b, bitDepth);
                o[3] = key is not null && key[0] == r && key[1] == g && key[2] == b ? (byte)0 : (byte)255;
                break;
            }
            case 3:
            {
                var i = Sample(row, x, bitDepth);
                if (i * 3 + 2 >= palette!.Length) throw new InvalidDataException("PNG palette index out of range");
                o[0] = palette[i * 3]; o[1] = palette[i * 3 + 1]; o[2] = palette[i * 3 + 2];
                o[3] = paletteAlpha is not null && i < paletteAlpha.Length ? paletteAlpha[i] : (byte)255;
                break;
            }
            case 4:
                o[0] = o[1] = o[2] = To8(Sample(row, x * 2, bitDepth), bitDepth);
                o[3] = To8(Sample(row, x * 2 + 1, bitDepth), bitDepth);
                break;
            default:
                for (var c = 0; c < 4; c++) o[c] = To8(Sample(row, x * 4 + c, bitDepth), bitDepth);
                break;
        }
    }
}
