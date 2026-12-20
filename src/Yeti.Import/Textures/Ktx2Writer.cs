using System.Buffers.Binary;
using System.Text;

namespace Yeti.Import;

/// <summary>
/// Writes KTX 2.0 files (Khronos, https://registry.khronos.org/KTX/specs/2.0/ktxspec.v2.html) for Yeti's texture
/// products, exactly as docs/guides/textures-and-import.md ("The KTX2 files") specifies for the loader:
/// <list type="bullet">
/// <item>2D, one layer, one face, no supercompression (<c>supercompressionScheme</c> 0, no SGD).</item>
/// <item><c>levelCount</c> is the real number of levels (never 0); level 0 is the full-size image.</item>
/// <item>Level data is stored smallest mip first, each level at an offset aligned to lcm(texel block size, 4):
/// 16 for BC7 and BC5, 8 for BC4 and BC1, 4 for RGBA8. <c>uncompressedByteLength</c> equals <c>byteLength</c>.</item>
/// <item>A basic data format descriptor (Khronos Data Format 1.3) matching the format; BC formats use their BC colour
/// models, with the transfer function sRGB for <c>_SRGB</c> formats and linear otherwise.</item>
/// <item>Key/values, sorted: <c>KTXorientation</c> = <c>rd</c>, <c>KTXwriter</c>, and <c>YetiUsage</c>
/// (<c>color</c>, <c>normal</c> or <c>mask</c>).</item>
/// </list>
/// </summary>
internal static class Ktx2Writer
{
    public static ReadOnlySpan<byte> Identifier => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Vulkan format numbers (VkFormat) used by Yeti's products.</summary>
    public const uint VkR8G8B8A8Unorm = 37, VkR8G8B8A8Srgb = 43,
        VkBc1RgbaUnorm = 133, VkBc1RgbaSrgb = 134, VkBc4Unorm = 139, VkBc5Unorm = 141, VkBc7Unorm = 145, VkBc7Srgb = 146;

    /// <summary>Data format descriptor colour models (KHR_DF_MODEL_*).</summary>
    private const byte ModelRgbsda = 1, ModelBc1A = 128, ModelBc4 = 131, ModelBc5 = 132, ModelBc7 = 134;

    public const int HeaderBytes = 80; // identifier 12 + header 36 + index 32

    /// <summary>One format's layout: block size in texels and bytes, and how it is described.</summary>
    public readonly record struct Format(uint VkFormat, int BlockWidth, int BlockHeight, int BlockBytes, bool Srgb);

    public static Format Describe(TextureCompression compression, bool srgb) => compression switch
    {
        TextureCompression.Bc7 => new(srgb ? VkBc7Srgb : VkBc7Unorm, 4, 4, 16, srgb),
        TextureCompression.Bc5 => new(VkBc5Unorm, 4, 4, 16, false),   // two data channels: no sRGB variant
        TextureCompression.Bc4 => new(VkBc4Unorm, 4, 4, 8, false),    // one data channel: no sRGB variant
        TextureCompression.Bc1 => new(srgb ? VkBc1RgbaSrgb : VkBc1RgbaUnorm, 4, 4, 8, srgb),
        TextureCompression.None => new(srgb ? VkR8G8B8A8Srgb : VkR8G8B8A8Unorm, 1, 1, 4, srgb),
        _ => throw new ArgumentOutOfRangeException(nameof(compression), compression, "Auto must be resolved to a format first."),
    };

    /// <summary>Bytes of one level: whole blocks.</summary>
    public static long LevelBytes(Format format, int width, int height) =>
        (long)((width + format.BlockWidth - 1) / format.BlockWidth) * ((height + format.BlockHeight - 1) / format.BlockHeight) * format.BlockBytes;

    /// <summary>
    /// Writes a KTX2 file. <paramref name="levels"/>[0] is the full-size image, each next one half the size (at least 1).
    /// </summary>
    public static byte[] Write(TextureCompression compression, bool srgb, int width, int height, IReadOnlyList<byte[]> levels, TextureUsage usage, string writer)
    {
        var format = Describe(compression, srgb);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (levels.Count == 0) throw new ArgumentException("At least one level.", nameof(levels));
        for (var i = 0; i < levels.Count; i++)
        {
            var expected = LevelBytes(format, Math.Max(1, width >> i), Math.Max(1, height >> i));
            if (levels[i].Length != expected)
                throw new ArgumentException($"Level {i} is {levels[i].Length} bytes; {expected} expected for {Math.Max(1, width >> i)}x{Math.Max(1, height >> i)}.", nameof(levels));
        }

        var dfd = BuildDfd(compression, format);
        var kvd = BuildKvd(writer, usage);
        var levelIndexBytes = 24 * levels.Count;
        var dfdOffset = HeaderBytes + levelIndexBytes;
        var kvdOffset = dfdOffset + dfd.Length;
        var end = kvdOffset + kvd.Length;
        var alignment = Lcm(format.BlockBytes, 4);

        // Level data: smallest first (spec 3.9, "mip level array"), each aligned.
        var offsets = new long[levels.Count];
        long cursor = end;
        for (var i = levels.Count - 1; i >= 0; i--)
        {
            cursor = Align(cursor, alignment);
            offsets[i] = cursor;
            cursor += levels[i].Length;
        }
        if (cursor > int.MaxValue) throw new InvalidDataException("The texture is too large for one file (over 2 GB).");

        var file = new byte[cursor];
        var span = file.AsSpan();
        Identifier.CopyTo(span);
        var h = span[12..];
        BinaryPrimitives.WriteUInt32LittleEndian(h[0..], format.VkFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], 1);              // typeSize: 1 for block-compressed and 8-bit formats
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], 0);             // pixelDepth: 2D
        BinaryPrimitives.WriteUInt32LittleEndian(h[20..], 0);             // layerCount: not an array
        BinaryPrimitives.WriteUInt32LittleEndian(h[24..], 1);             // faceCount
        BinaryPrimitives.WriteUInt32LittleEndian(h[28..], (uint)levels.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(h[32..], 0);             // supercompressionScheme: none
        // Index.
        BinaryPrimitives.WriteUInt32LittleEndian(span[48..], (uint)dfdOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(span[52..], (uint)dfd.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[56..], (uint)kvdOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(span[60..], (uint)kvd.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(span[64..], 0);          // sgdByteOffset
        BinaryPrimitives.WriteUInt64LittleEndian(span[72..], 0);          // sgdByteLength
        // Level index: level 0 first.
        for (var i = 0; i < levels.Count; i++)
        {
            var entry = span[(HeaderBytes + 24 * i)..];
            BinaryPrimitives.WriteUInt64LittleEndian(entry, (ulong)offsets[i]);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], (ulong)levels[i].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[16..], (ulong)levels[i].Length);
            levels[i].CopyTo(span[(int)offsets[i]..]);
        }
        dfd.CopyTo(span[dfdOffset..]);
        kvd.CopyTo(span[kvdOffset..]);
        return file;
    }

    private static byte[] BuildDfd(TextureCompression compression, Format format)
    {
        // One sample per data channel. (channelId, bitOffset, bitLength, lower, upper)
        (byte Channel, ushort Offset, byte Length, uint Lower, uint Upper, bool LinearQualifier)[] samples;
        byte model;
        switch (compression)
        {
            case TextureCompression.Bc7: model = ModelBc7; samples = [(0, 0, 128, 0, uint.MaxValue, false)]; break;
            case TextureCompression.Bc5: model = ModelBc5; samples = [(0, 0, 64, 0, uint.MaxValue, false), (1, 64, 64, 0, uint.MaxValue, false)]; break;
            case TextureCompression.Bc4: model = ModelBc4; samples = [(0, 0, 64, 0, uint.MaxValue, false)]; break;
            // BC1 with alpha: the BC1A model's "alpha present" channel (1).
            case TextureCompression.Bc1: model = ModelBc1A; samples = [(1, 0, 64, 0, uint.MaxValue, false)]; break;
            default:
                model = ModelRgbsda;
                // R, G, B, A (channel 15); alpha is always linear, so it carries the linear qualifier in sRGB.
                samples = [(0, 0, 8, 0, 255, false), (1, 8, 8, 0, 255, false), (2, 16, 8, 0, 255, false), (15, 24, 8, 0, 255, format.Srgb)];
                break;
        }
        var blockSize = 24 + 16 * samples.Length;
        var dfd = new byte[4 + blockSize];
        var s = dfd.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)dfd.Length);    // dfdTotalSize
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 0);              // vendorId 0 (Khronos), descriptorType 0 (basic)
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..], 2);              // versionNumber: KDF 1.3
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..], (ushort)blockSize);
        s[12] = model;
        s[13] = 1;                                                        // colorPrimaries: BT.709 / sRGB
        s[14] = (byte)(format.Srgb ? 2 : 1);                              // transferFunction: sRGB or linear
        s[15] = 0;                                                        // flags: straight alpha
        s[16] = (byte)(format.BlockWidth - 1);                            // texelBlockDimension0..3, each minus one
        s[17] = (byte)(format.BlockHeight - 1);
        s[18] = 0;
        s[19] = 0;
        s[20] = (byte)format.BlockBytes;                                  // bytesPlane0; planes 1..7 are 0
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = s[(28 + 16 * i)..];
            var (channel, offset, length, lower, upper, linear) = samples[i];
            // bitOffset (16 bits), bitLength - 1 (8), channelType (4) and qualifiers (4; 0x1 = KHR_DF_SAMPLE_DATATYPE_LINEAR).
            var word0 = offset | ((uint)(length - 1) << 16) | ((uint)channel << 24) | (linear ? 1u << 28 : 0);
            BinaryPrimitives.WriteUInt32LittleEndian(sample, word0);
            BinaryPrimitives.WriteUInt32LittleEndian(sample[4..], 0);     // samplePosition0..3
            BinaryPrimitives.WriteUInt32LittleEndian(sample[8..], lower);
            BinaryPrimitives.WriteUInt32LittleEndian(sample[12..], upper);
        }
        return dfd;
    }

    private static byte[] BuildKvd(string writer, TextureUsage usage)
    {
        // Sorted by key, byte-wise (spec 3.11.1): "KTXorientation" < "KTXwriter" < "YetiUsage".
        var entries = new (string Key, string Value)[]
        {
            ("KTXorientation", "rd"),
            ("KTXwriter", writer),
            ("YetiUsage", usage switch { TextureUsage.Normal => "normal", TextureUsage.Mask => "mask", _ => "color" }),
        };
        using var stream = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var (key, value) in entries)
        {
            var keyBytes = Encoding.UTF8.GetBytes(key);
            var valueBytes = Encoding.UTF8.GetBytes(value);
            var size = keyBytes.Length + 1 + valueBytes.Length + 1;       // key NUL, value NUL (string values are NUL-terminated)
            BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)size);
            stream.Write(length);
            stream.Write(keyBytes);
            stream.WriteByte(0);
            stream.Write(valueBytes);
            stream.WriteByte(0);
            while (stream.Length % 4 != 0) stream.WriteByte(0);         // valuePadding
        }
        return stream.ToArray();
    }

    private static long Align(long value, int alignment) => (value + alignment - 1) / alignment * alignment;

    private static int Lcm(int a, int b)
    {
        int x = a, y = b;
        while (y != 0) (x, y) = (y, x % y);
        return a / x * b;
    }
}
