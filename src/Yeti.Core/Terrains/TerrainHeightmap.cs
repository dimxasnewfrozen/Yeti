using System.Buffers.Binary;
using System.IO.Compression;

namespace Yeti.Terrains;

/// <summary>
/// Heightmap PNG import and export: 16-bit grayscale out, 8- or 16-bit grayscale, gray-alpha, RGB or RGBA in (the
/// first channel is the height). Black is height 0 and white is <see cref="TerrainData.HeightScale"/>. Headless, with no
/// image library: a small PNG codec of its own.
/// </summary>
public static class TerrainHeightmap
{
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>Writes the heights as a 16-bit grayscale PNG of SamplesX × SamplesZ pixels (row 0 is z = 0).</summary>
    public static void ExportPng(TerrainData data, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(stream);
        int w = data.SamplesX, h = data.SamplesZ;
        var raw = new byte[h * (1 + w * 2)];
        var scale = 65535f / data.HeightScale;
        var heights = data.Heights;
        for (var y = 0; y < h; y++)
        {
            var row = y * (1 + w * 2);
            raw[row] = 0; // filter: none
            for (var x = 0; x < w; x++)
                BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(row + 1 + x * 2), (ushort)Math.Clamp((int)MathF.Round(heights[y * w + x] * scale), 0, 65535));
        }
        stream.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, w);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], h);
        header[8] = 16; // bit depth
        header[9] = 0;  // grayscale
        header[10] = header[11] = header[12] = 0;
        Chunk(stream, "IHDR"u8, header);
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);
        Chunk(stream, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        Chunk(stream, "IEND"u8, []);
    }

    /// <summary>
    /// Reads a heightmap PNG into <paramref name="data"/>'s heights, resampling bilinearly if the sizes differ, and marks
    /// every height changed.
    /// </summary>
    /// <exception cref="InvalidDataException">Not a PNG this reader supports (interlaced, palette or bit depths below 8).</exception>
    public static void ImportPng(TerrainData data, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(data);
        var (width, height, values) = ReadPng(stream);
        var heights = data.Heights;
        for (var z = 0; z < data.SamplesZ; z++)
            for (var x = 0; x < data.SamplesX; x++)
            {
                var u = data.SamplesX > 1 ? x * (width - 1) / (float)(data.SamplesX - 1) : 0;
                var v = data.SamplesZ > 1 ? z * (height - 1) / (float)(data.SamplesZ - 1) : 0;
                int x0 = (int)u, y0 = (int)v, x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
                float fx = u - x0, fy = v - y0;
                var a = values[y0 * width + x0] + (values[y0 * width + x1] - values[y0 * width + x0]) * fx;
                var b = values[y1 * width + x0] + (values[y1 * width + x1] - values[y1 * width + x0]) * fx;
                heights[z * data.SamplesX + x] = (a + (b - a) * fy) * data.HeightScale;
            }
        data.MarkHeightsChanged();
    }

    /// <summary>Decodes a PNG's first channel as 0..1 values, row by row.</summary>
    internal static (int Width, int Height, float[] Values) ReadPng(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> sig = stackalloc byte[8];
        stream.ReadExactly(sig);
        if (!sig.SequenceEqual(Signature)) throw new InvalidDataException("Not a PNG file.");
        int width = 0, height = 0, depth = 0, color = -1;
        using var idat = new MemoryStream();
        Span<byte> head = stackalloc byte[8];
        while (true)
        {
            stream.ReadExactly(head);
            var length = BinaryPrimitives.ReadInt32BigEndian(head);
            if (length < 0 || length > 1 << 30) throw new InvalidDataException("A PNG chunk is too large.");
            var type = head[4..].ToArray();
            var body = new byte[length];
            stream.ReadExactly(body);
            stream.ReadExactly(head[..4]); // CRC
            if (type.AsSpan().SequenceEqual("IHDR"u8))
            {
                width = BinaryPrimitives.ReadInt32BigEndian(body);
                height = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(4));
                depth = body[8];
                color = body[9];
                if (body[12] != 0) throw new InvalidDataException("Interlaced PNGs aren't supported; save it without interlacing.");
                if (depth is not (8 or 16) || color is not (0 or 2 or 4 or 6))
                    throw new InvalidDataException("Heightmaps must be 8- or 16-bit grayscale, gray-alpha, RGB or RGBA PNGs.");
                if (width < 1 || height < 1 || width > TerrainData.MaxSamples * 2 || height > TerrainData.MaxSamples * 2)
                    throw new InvalidDataException($"A {width}x{height} heightmap is out of range.");
            }
            else if (type.AsSpan().SequenceEqual("IDAT"u8)) idat.Write(body);
            else if (type.AsSpan().SequenceEqual("IEND"u8)) break;
        }
        if (width == 0) throw new InvalidDataException("The PNG has no header.");
        var channels = color switch { 0 => 1, 2 => 3, 4 => 2, _ => 4 };
        var bpp = channels * depth / 8;
        var stride = width * bpp;
        var raw = new byte[(long)height * (stride + 1)];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress)) z.ReadExactly(raw);
        var values = new float[width * height];
        var previous = new byte[stride];
        var current = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (stride + 1)];
            raw.AsSpan(y * (stride + 1) + 1, stride).CopyTo(current);
            Unfilter(filter, current, previous, bpp);
            for (var x = 0; x < width; x++)
                values[y * width + x] = depth == 16
                    ? BinaryPrimitives.ReadUInt16BigEndian(current.AsSpan(x * bpp)) / 65535f
                    : current[x * bpp] / 255f;
            (previous, current) = (current, previous);
        }
        return (width, height, values);
    }

    private static void Unfilter(byte filter, Span<byte> row, ReadOnlySpan<byte> up, int bpp)
    {
        for (var i = 0; i < row.Length; i++)
        {
            int a = i >= bpp ? row[i - bpp] : 0, b = up[i], c = i >= bpp ? up[i - bpp] : 0;
            row[i] = filter switch
            {
                0 => row[i],
                1 => (byte)(row[i] + a),
                2 => (byte)(row[i] + b),
                3 => (byte)(row[i] + ((a + b) >> 1)),
                4 => (byte)(row[i] + Paeth(a, b, c)),
                _ => throw new InvalidDataException($"Unknown PNG filter {filter}."),
            };
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void Chunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, body.Length);
        stream.Write(word);
        stream.Write(type);
        stream.Write(body);
        var crc = Crc(Crc(0xFFFFFFFFu, type), body) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(word, crc);
        stream.Write(word);
    }

    private static readonly uint[] CrcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
