using System.Buffers.Binary;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M21 CT2: the KTX2 reader against hand-written files that follow the product spec (docs/design/shipping-essentials.md
/// 3.3), malformed files (each rejected with <see cref="InvalidDataException"/>, never an out-of-range read or a huge
/// allocation), and the texture loader's choice between uploading blocks and decoding them on the CPU.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class Ktx2Tests
{
    /// <summary>Writes a KTX2 file as the product spec says: smallest level first, 16-byte aligned, a stub DFD.</summary>
    internal static byte[] Write(uint vkFormat, TextureFormat format, int width, int height, int levels, Func<int, byte[]>? level = null)
    {
        const int dfdBytes = 44; // a stub: the reader only bounds-checks it
        var index = Ktx2Header.FixedBytes + levels * Ktx2Header.LevelEntryBytes;
        var data = new byte[levels][];
        for (var i = 0; i < levels; i++)
        {
            var (w, h) = TextureFormats.LevelSize(width, height, i);
            data[i] = level?.Invoke(i) ?? Enumerable.Range(0, (int)format.RegionBytes(w, h)).Select(b => (byte)(b + i)).ToArray();
        }
        var offsets = new long[levels];
        var at = Align(index + dfdBytes);
        for (var i = levels - 1; i >= 0; i--) // smallest first
        {
            offsets[i] = at;
            at = Align(at + data[i].Length);
        }
        var file = new byte[at];
        ReadOnlySpan<byte> id = [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
        id.CopyTo(file);
        uint[] fields = [vkFormat, 1, (uint)width, (uint)height, 0, 0, 1, (uint)levels, 0, (uint)index, dfdBytes, 0, 0];
        for (var i = 0; i < fields.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(12 + i * 4), fields[i]);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(index), dfdBytes);
        for (var i = 0; i < levels; i++)
        {
            var entry = file.AsSpan(Ktx2Header.FixedBytes + i * Ktx2Header.LevelEntryBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(entry, (ulong)offsets[i]);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], (ulong)data[i].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[16..], (ulong)data[i].Length);
            data[i].CopyTo(file, offsets[i]);
        }
        return file;
    }

    private static int Align(int n) => (n + 15) & ~15;

    [Fact]
    public void A_spec_file_parses_with_levels_smallest_first_in_the_file()
    {
        var file = Write(Ktx2Header.VkBc7Srgb, TextureFormat.Bc7, 16, 8, 5);
        var header = Ktx2Header.Parse(file, file.Length);
        Assert.Equal(TextureFormat.Bc7, header.Format);
        Assert.True(header.Srgb);
        Assert.Equal((16, 8), (header.Width, header.Height));
        Assert.Equal(5, header.Levels.Count);
        Assert.Equal([(16, 8), (8, 4), (4, 2), (2, 1), (1, 1)], header.Levels.Select(l => (l.Width, l.Height)));
        Assert.Equal([128, 32, 16, 16, 16], header.Levels.Select(l => l.Length));
        Assert.True(header.Levels[4].Offset < header.Levels[0].Offset); // smallest first
        Assert.Equal((byte)2, header.LevelData(file, 2)[0]);
        Assert.Equal(16 * 3, header.BytesFrom(2));
        using var stream = new MemoryStream(file);
        Assert.Equal(header.LevelData(file, 1).ToArray(), header.ReadLevel(stream, 1));
    }

    [Theory]
    [InlineData(Ktx2Header.VkBc1RgbaUnorm, (int)TextureFormat.Bc1)]
    [InlineData(Ktx2Header.VkBc4Unorm, (int)TextureFormat.Bc4)]
    [InlineData(Ktx2Header.VkBc5Unorm, (int)TextureFormat.Bc5)]
    [InlineData(Ktx2Header.VkBc7Unorm, (int)TextureFormat.Bc7)]
    [InlineData(Ktx2Header.VkRgba8Unorm, (int)TextureFormat.Rgba8)]
    public void Every_product_format_maps_to_its_device_format(uint vkFormat, int format)
    {
        var file = Write(vkFormat, (TextureFormat)format, 8, 8, 1);
        var header = Ktx2Header.Parse(file, file.Length);
        Assert.Equal((TextureFormat)format, header.Format);
        Assert.False(header.Srgb);
    }

    /// <summary>Each case corrupts a valid 8×8 BC7 file with 4 levels.</summary>
    public static TheoryData<string, int, ulong> Corruptions => new()
    {
        { "identifier", 0, 0x00 },
        { "vkFormat", 12, 999 },
        { "typeSize", 16, 4 },
        { "width 0", 20, 0 },
        { "width huge", 20, 1u << 20 },
        { "height 0 (1D)", 24, 0 },
        { "depth", 28, 2 },
        { "layers", 32, 3 },
        { "faces", 36, 6 },
        { "levels past the chain", 40, 5 },
        { "levels absurd", 40, 0xFFFFFFFF },
        { "supercompression", 44, 2 },
        { "dfd outside", 52, 0x7FFFFFFF },
        { "kvd outside", 60, 0x10000 },
        { "sgd length", 72, 4 },
        { "level offset outside", 80, 0x7FFFFFFF },
        { "level offset into the index", 80, 8 },
        { "level length", 88, 15 },
        { "level length huge", 88, 0xFFFFFFFFFFFF },
        { "level offset wraps", 80, 0xFFFFFFFFFFFFFFF0 },
        { "uncompressed length", 96, 32 },
    };

    [Theory]
    [MemberData(nameof(Corruptions))]
    public void Malformed_files_are_rejected_without_reading_outside_them(string what, int at, ulong value)
    {
        var file = Write(Ktx2Header.VkBc7Unorm, TextureFormat.Bc7, 8, 8, 4);
        if (what == "identifier") file[0] = 0;
        else if (at is 80 or 88 or 96 or 72) BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(at), value);
        else BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at), (uint)value);
        Assert.Throws<InvalidDataException>(() => Ktx2Header.Parse(file, file.Length));
    }

    [Fact]
    public void Truncated_files_are_rejected_at_every_length()
    {
        var file = Write(Ktx2Header.VkBc5Unorm, TextureFormat.Bc5, 8, 8, 4);
        for (var length = 0; length < file.Length; length += 7)
        {
            var cut = file.AsSpan(0, length).ToArray();
            Assert.Throws<InvalidDataException>(() => Ktx2Header.Parse(cut, cut.Length));
        }
        Assert.Throws<InvalidDataException>(() => Ktx2Header.Parse(file, file.Length - 1)); // the last level ends past the file
    }

    [Fact]
    public void Level_count_zero_reads_as_one_level()
    {
        var file = Write(Ktx2Header.VkBc4Unorm, TextureFormat.Bc4, 4, 4, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(40), 0);
        Assert.Single(Ktx2Header.Parse(file, file.Length).Levels);
    }

    [Fact]
    public void Supported_formats_upload_their_blocks_and_unsupported_ones_decode_to_rgba8()
    {
        // One solid BC4 block per level: alpha0 = alpha1 = 100 + level, every index 0.
        var file = Write(Ktx2Header.VkBc4Unorm, TextureFormat.Bc4, 8, 4, 4, i => i == 0 ? [100, 100, 0, 0, 0, 0, 0, 0, 100, 100, 0, 0, 0, 0, 0, 0] : [(byte)(100 + i), (byte)(100 + i), 0, 0, 0, 0, 0, 0]);
        var header = Ktx2Header.Parse(file, file.Length);

        var blocks = TextureLoader.PrepareLevels(header, file, 0, _ => true);
        Assert.Equal(TextureFormat.Bc4, blocks.Format);
        Assert.False(blocks.Decoded);
        Assert.Equal([16, 8, 8, 8], blocks.Data.Select(d => d.Length));

        var decoded = TextureLoader.PrepareLevels(header, file, 1, _ => false);
        Assert.Equal(TextureFormat.Rgba8, decoded.Format);
        Assert.True(decoded.Decoded);
        Assert.Equal((4, 2), (decoded.Width, decoded.Height));
        Assert.Equal([4 * 2 * 4, 2 * 1 * 4, 1 * 1 * 4], decoded.Data.Select(d => d.Length));
        Assert.Equal([102, 0, 0, 255], decoded.Data[1][..4]);
    }

    [Fact]
    public void A_compressed_texture_is_created_with_its_file_mips_and_validates()
    {
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            Assert.True(GpuInterop.SupportsFormat(TextureFormat.Bc7));
            var file = Write(Ktx2Header.VkBc7Unorm, TextureFormat.Bc7, 16, 16, 5);
            var levels = TextureLoader.PrepareLevels(Ktx2Header.Parse(file, file.Length), file, 0, GpuInterop.SupportsFormat);
            var texture = TextureLoader.CreateFromLevels(levels, TextureFilter.Bilinear, "rock.png.ktx2");
            var desc = device.Describe(texture);
            Assert.Equal((16, 16, TextureFormat.Bc7, 5), (desc.Width, desc.Height, desc.Format, desc.MipLevels));
            Assert.Equal(MipFilter.Nearest, device.TextureSampler(texture).MipFilter);
            Assert.Equal(5, device.Commands.Count(c => c.Kind == RecordedKind.UploadTexture));
            Assert.Empty(device.Validate());
        }
        finally
        {
            GpuInterop.Detach(device);
        }
        Assert.False(GpuInterop.SupportsFormat(TextureFormat.Bc7)); // nothing attached
    }

    [Fact]
    public void The_device_snapshot_reports_what_it_lacks()
    {
        using var device = new RecordingDevice { UnsupportedFormats = [TextureFormat.Bc7] };
        GpuInterop.Attach(device);
        try
        {
            Assert.False(GpuInterop.SupportsFormat(TextureFormat.Bc7));
            Assert.True(GpuInterop.SupportsFormat(TextureFormat.Bc5));
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Theory]
    [InlineData("C:/game/assets/rock.png.ktx2", "C:/game/assets/rock.png")]
    [InlineData("C:/game/assets/rock.ktx2", "C:/game/assets/rock.ktx2")]
    [InlineData("C:/game/assets/rock.png", "C:/game/assets/rock.png")]
    public void Products_name_their_source(string product, string source) => Assert.Equal(source, TextureLoader.SourceOfProduct(product));
}
