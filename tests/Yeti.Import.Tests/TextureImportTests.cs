using System.Buffers.Binary;
using System.Text;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using Xunit;

namespace Yeti.Import.Tests;

public class TextureImportTests
{
    /// <summary>A KTX2 file read back independently of <see cref="Ktx2Writer"/>, straight from the spec's layout.</summary>
    private sealed record Ktx2(uint VkFormat, uint TypeSize, uint Width, uint Height, uint Depth, uint Layers, uint Faces, uint LevelCount,
        uint Supercompression, (ulong Offset, ulong Length, ulong Uncompressed)[] Levels, byte[] Dfd, Dictionary<string, string> KeyValues,
        List<string> KeyOrder, byte[] File)
    {
        public byte[] Level(int i) => File.AsSpan((int)Levels[i].Offset, (int)Levels[i].Length).ToArray();
    }

    private static Ktx2 Parse(byte[] file)
    {
        byte[] identifier = [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.Equal(identifier, file[..12]);
        uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(o));
        ulong U64(int o) => BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(o));
        var levelCount = U32(40);
        var levels = new (ulong, ulong, ulong)[Math.Max(1, levelCount)];
        for (var i = 0; i < levels.Length; i++) levels[i] = (U64(80 + 24 * i), U64(88 + 24 * i), U64(96 + 24 * i));
        var dfd = file.AsSpan((int)U32(48), (int)U32(52)).ToArray();
        var kvdOffset = (int)U32(56);
        var kvdEnd = kvdOffset + (int)U32(60);
        var kv = new Dictionary<string, string>();
        var order = new List<string>();
        for (var p = kvdOffset; p < kvdEnd;)
        {
            var size = (int)U32(p);
            var entry = file.AsSpan(p + 4, size);
            var nul = entry.IndexOf((byte)0);
            var key = Encoding.UTF8.GetString(entry[..nul]);
            var value = Encoding.UTF8.GetString(entry[(nul + 1)..]).TrimEnd('\0');
            kv[key] = value;
            order.Add(key);
            p += 4 + size;
            p = (p + 3) & ~3;
        }
        Assert.Equal(0ul, U64(64)); // sgdByteOffset
        Assert.Equal(0ul, U64(72)); // sgdByteLength
        return new Ktx2(U32(12), U32(16), U32(20), U32(24), U32(28), U32(32), U32(36), levelCount, U32(44), levels, dfd, kv, order, file);
    }

    private static byte[] Encode(TextureCompression compression, int width, int height, byte[] rgba, bool mips = true, bool srgb = false, TextureUsage usage = TextureUsage.Color)
    {
        var processor = new TextureProcessor();
        var settings = new ImportSettings { Compression = compression, Mips = mips, Srgb = srgb, Usage = usage, Quality = TextureQuality.Fast };
        var result = processor.Process(new ImportContext("t.png", TestImages.Png(width, height, rgba), settings));
        Assert.NotNull(result.Product);
        return result.Product;
    }

    [Theory]
    [InlineData(TextureCompression.Bc7, 145u, 16, 128, new[] { 0, 1, 2, 3 }, 38.0)]
    [InlineData(TextureCompression.Bc5, 141u, 16, 64, new[] { 0, 1 }, 40.0)]
    [InlineData(TextureCompression.Bc4, 139u, 8, 64, new[] { 0 }, 40.0)]
    [InlineData(TextureCompression.Bc1, 133u, 8, 64, new[] { 0, 1, 2 }, 30.0)]
    public void Encoded_levels_decode_back_close_to_the_source(TextureCompression compression, uint vkFormat, int blockBytes, int bits, int[] channels, double minPsnr)
    {
        const int w = 128, h = 64;
        var source = TestImages.Gradient(w, h);
        var ktx = Parse(Encode(compression, w, h, source));

        Assert.Equal(vkFormat, ktx.VkFormat);
        Assert.Equal(8u, ktx.LevelCount);                              // 128x64 down to 1x1
        Assert.Equal((ulong)(w / 4 * (h / 4) * blockBytes), ktx.Levels[0].Length);
        Assert.Equal((uint)bits, ((BinaryPrimitives.ReadUInt32LittleEndian(ktx.Dfd.AsSpan(28)) >> 16) & 0xFF) + 1); // first sample's bit length

        var format = compression switch
        {
            TextureCompression.Bc7 => CompressionFormat.Bc7,
            TextureCompression.Bc5 => CompressionFormat.Bc5,
            TextureCompression.Bc4 => CompressionFormat.Bc4,
            _ => CompressionFormat.Bc1WithAlpha,
        };
        var decoded = new BcDecoder().DecodeRaw(ktx.Level(0), w, h, format);
        var bytes = new byte[w * h * 4];
        for (var i = 0; i < decoded.Length; i++)
            (bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]) = (decoded[i].r, decoded[i].g, decoded[i].b, decoded[i].a);
        var psnr = TestImages.Psnr(source, bytes, channels);
        Assert.True(psnr >= minPsnr, $"{compression}: PSNR {psnr:F1} dB, below {minPsnr} dB");

        // The smallest level decodes too, and is the average colour of the image (roughly).
        var last = new BcDecoder().DecodeRaw(ktx.Level(7), 1, 1, format);
        Assert.InRange((int)last[0].r, 100, 155);
    }

    [Fact]
    public void Ktx2_header_index_and_levels_follow_the_spec()
    {
        const int w = 100, h = 60; // not multiples of 4: block rows round up
        var ktx = Parse(Encode(TextureCompression.Bc7, w, h, TestImages.Gradient(w, h)));

        Assert.Equal(1u, ktx.TypeSize);
        Assert.Equal((uint)w, ktx.Width);
        Assert.Equal((uint)h, ktx.Height);
        Assert.Equal(0u, ktx.Depth);
        Assert.Equal(0u, ktx.Layers);
        Assert.Equal(1u, ktx.Faces);
        Assert.Equal(7u, ktx.LevelCount);                              // 100 -> 50, 25, 12, 6, 3, 1
        Assert.Equal(0u, ktx.Supercompression);

        // The level index lists level 0 first; the data is stored smallest first, each 16-byte aligned (lcm(16, 4)).
        for (var i = 0; i < ktx.LevelCount; i++)
        {
            int lw = Math.Max(1, w >> i), lh = Math.Max(1, h >> i);
            Assert.Equal((ulong)((lw + 3) / 4 * ((lh + 3) / 4) * 16), ktx.Levels[i].Length);
            Assert.Equal(ktx.Levels[i].Length, ktx.Levels[i].Uncompressed);
            Assert.Equal(0ul, ktx.Levels[i].Offset % 16);
            if (i > 0) Assert.True(ktx.Levels[i].Offset < ktx.Levels[i - 1].Offset, "smaller mips come first in the file");
        }
        Assert.Equal((ulong)ktx.File.Length, ktx.Levels[0].Offset + ktx.Levels[0].Length);

        // The index points just past the level index: DFD, then key/values, then (aligned) the smallest level.
        var dfdOffset = BinaryPrimitives.ReadUInt32LittleEndian(ktx.File.AsSpan(48));
        Assert.Equal(80u + 24 * ktx.LevelCount, dfdOffset);

        // Basic DFD: total size, KDF 1.3, BC7 model, BT.709, linear, 4x4 blocks of 16 bytes, one 128-bit sample.
        var d = ktx.Dfd;
        Assert.Equal((uint)d.Length, BinaryPrimitives.ReadUInt32LittleEndian(d));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(8)));
        Assert.Equal(24 + 16, BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(10)));
        Assert.Equal([134, 1, 1, 0, 3, 3, 0, 0, 16, 0, 0, 0, 0, 0, 0, 0], d[12..28]);
        Assert.Equal(127u << 16, BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(28)));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(40)));

        // Key/values: sorted by key, with the orientation and Yeti's usage.
        Assert.Equal(["KTXorientation", "KTXwriter", "YetiUsage"], ktx.KeyOrder);
        Assert.Equal("rd", ktx.KeyValues["KTXorientation"]);
        Assert.StartsWith("Yeti.Import", ktx.KeyValues["KTXwriter"]);
        Assert.Equal("color", ktx.KeyValues["YetiUsage"]);
    }

    [Fact]
    public void Srgb_picks_the_srgb_format_and_transfer_function()
    {
        var ktx = Parse(Encode(TextureCompression.Bc7, 64, 64, TestImages.Gradient(64, 64), srgb: true));
        Assert.Equal(146u, ktx.VkFormat);
        Assert.Equal(2, ktx.Dfd[14]); // KHR_DF_TRANSFER_SRGB
    }

    [Fact]
    public void Bc5_describes_two_samples_and_records_the_normal_usage()
    {
        var ktx = Parse(Encode(TextureCompression.Bc5, 64, 64, TestImages.Gradient(64, 64), usage: TextureUsage.Normal));
        Assert.Equal(132, ktx.Dfd[12]);                                // KHR_DF_MODEL_BC5
        Assert.Equal(24 + 32, BinaryPrimitives.ReadUInt16LittleEndian(ktx.Dfd.AsSpan(10)));
        Assert.Equal((64u << 0) | (63u << 16) | (1u << 24), BinaryPrimitives.ReadUInt32LittleEndian(ktx.Dfd.AsSpan(44)));
        Assert.Equal("normal", ktx.KeyValues["YetiUsage"]);
    }

    [Fact]
    public void Without_mips_there_is_one_level()
    {
        var ktx = Parse(Encode(TextureCompression.Bc4, 64, 64, TestImages.Gradient(64, 64), mips: false));
        Assert.Equal(1u, ktx.LevelCount);
        Assert.Equal(0ul, ktx.Levels[0].Offset % 8);
    }

    [Theory]
    [InlineData(TextureCompression.Auto, TextureUsage.Color, 256, 256, true, TextureCompression.Bc7)]
    [InlineData(TextureCompression.Auto, TextureUsage.Normal, 256, 256, true, TextureCompression.Bc5)]
    [InlineData(TextureCompression.Auto, TextureUsage.Mask, 256, 256, true, TextureCompression.Bc4)]
    [InlineData(TextureCompression.Auto, TextureUsage.Color, 32, 256, true, TextureCompression.None)]   // under the minimum size
    [InlineData(TextureCompression.Auto, TextureUsage.Color, 256, 256, false, TextureCompression.None)] // project compression off
    [InlineData(TextureCompression.Bc1, TextureUsage.Color, 16, 16, false, TextureCompression.Bc1)]     // explicit wins
    [InlineData(TextureCompression.None, TextureUsage.Color, 512, 512, true, TextureCompression.None)]
    public void Choose_picks_compressed_or_uncompressed_per_texture(TextureCompression requested, TextureUsage usage, int w, int h, bool compress, TextureCompression expected)
    {
        var processor = new TextureProcessor(new TextureProcessorOptions { Compress = compress, MinSize = 64 });
        Assert.Equal(expected, processor.Choose(new ImportSettings { Compression = requested, Usage = usage }, w, h));
    }

    [Fact]
    public void Uncompressed_textures_ship_as_their_source()
    {
        var processor = new TextureProcessor();
        var small = processor.Process(new ImportContext("icon.png", TestImages.Png(16, 16, TestImages.Gradient(16, 16)), ImportSettings.Default));
        Assert.Null(small.Product);
        Assert.Contains("minimum", small.Note);

        var off = new TextureProcessor(new TextureProcessorOptions { Compress = false })
            .Process(new ImportContext("rock.png", TestImages.Png(128, 128, TestImages.Gradient(128, 128)), ImportSettings.Default));
        Assert.Null(off.Product);

        // Without a decoder for the format, the file ships as it is rather than failing the build.
        var jpg = processor.Process(new ImportContext("photo.jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, ImportSettings.Default));
        Assert.Null(jpg.Product);
    }

    [Fact]
    public void Png_decoder_reads_rgba_and_grey()
    {
        var rgba = TestImages.Gradient(9, 7);
        Assert.Equal(rgba, PngDecoder.Decode(TestImages.Png(9, 7, rgba)).Rgba);

        var grey = new byte[] { 0, 64, 128, 255 };
        var decoded = PngDecoder.Decode(TestImages.Png(2, 2, grey, grey: true)).Rgba;
        Assert.Equal(new byte[] { 64, 64, 64, 255 }, decoded[4..8]);
    }

    [Fact]
    public void Png_decoder_refuses_malformed_files()
    {
        var good = TestImages.Png(8, 8, TestImages.Gradient(8, 8));
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode([1, 2, 3]));
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(good.AsSpan(0, 40))); // truncated
        var huge = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(huge.AsSpan(16), 1_000_000);            // width over the limit
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(huge));
        var corrupt = (byte[])good.Clone();
        for (var i = 41; i < corrupt.Length - 12; i++) corrupt[i] ^= 0x5A;           // scramble the image data
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(corrupt));
    }
}
