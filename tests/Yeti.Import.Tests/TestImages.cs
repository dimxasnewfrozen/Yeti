using System.Buffers.Binary;
using System.IO.Compression;

namespace Yeti.Import.Tests;

/// <summary>Deterministic test images and a minimal PNG encoder (filter 0, one IDAT), so the tests need no image files.</summary>
internal static class TestImages
{
    /// <summary>A smooth gradient with a soft alpha ramp: the kind of content BC formats encode well.</summary>
    public static byte[] Gradient(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                rgba[i] = (byte)(x * 255 / Math.Max(1, width - 1));
                rgba[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                rgba[i + 2] = (byte)((x + y) * 255 / Math.Max(1, width + height - 2));
                rgba[i + 3] = (byte)(128 + x * 127 / Math.Max(1, width - 1));
            }
        return rgba;
    }

    /// <summary>Encodes RGBA8 (colour type 6) or grey (colour type 0) pixels as a PNG.</summary>
    public static byte[] Png(int width, int height, byte[] pixels, bool grey = false)
    {
        var channels = grey ? 1 : 4;
        var raw = new byte[height * (1 + width * channels)];
        for (var y = 0; y < height; y++)
            Array.Copy(pixels, y * width * channels, raw, y * (1 + width * channels) + 1, width * channels);
        using var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(raw);

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = 8;
        header[9] = (byte)(grey ? 0 : 6);
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", z.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] body)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(four, (uint)body.Length);
        s.Write(four);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(four, Crc32([.. typeBytes, .. body]));
        s.Write(four);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>Peak signal-to-noise ratio (dB) over the given channels of two RGBA8 images.</summary>
    public static double Psnr(byte[] a, byte[] b, int[] channels)
    {
        double sum = 0;
        long n = 0;
        for (var i = 0; i < a.Length; i += 4)
            foreach (var c in channels)
            {
                var d = a[i + c] - b[i + c];
                sum += d * d;
                n++;
            }
        var mse = sum / n;
        return mse == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }
}
