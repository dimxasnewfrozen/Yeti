using System.Buffers.Binary;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>One mip level of a <see cref="Ktx2Header"/>: its size and where its bytes are in the file.</summary>
/// <param name="Width">Width in texels.</param>
/// <param name="Height">Height in texels.</param>
/// <param name="Offset">The byte offset of its data in the file.</param>
/// <param name="Length">Its data's length: whole 4×4 blocks, or <c>w*h*4</c> for RGBA8.</param>
internal readonly record struct Ktx2Level(int Width, int Height, long Offset, int Length);

/// <summary>
/// A parsed KTX 2.0 header and level index (M21 CT2), as <c>yeti-import</c> writes them (the product spec in
/// docs/design/shipping-essentials.md 3.3): 2D, one layer and face, no supercompression, BC1/BC4/BC5/BC7 or RGBA8.
/// </summary>
/// <remarks>
/// Parsing is bounded like the M20 importer hardening: the identifier, every field and every offset and length is
/// checked against the file's length before anything is read, sizes are capped at <see cref="MaxSize"/>, the level
/// count at a full chain, and each level's byte length must be exactly its blocks. A file that breaks any rule throws
/// <see cref="InvalidDataException"/>; nothing is allocated from a size the file claims until it has been checked.
/// </remarks>
internal sealed class Ktx2Header
{
    /// <summary>The largest width or height accepted.</summary>
    public const int MaxSize = 16384;

    /// <summary>The fixed part: identifier (12), nine uint32 fields (36), the index (32).</summary>
    public const int FixedBytes = 80;

    /// <summary>Bytes per level index entry: byteOffset, byteLength, uncompressedByteLength (uint64 each).</summary>
    public const int LevelEntryBytes = 24;

    private static ReadOnlySpan<byte> Identifier => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    // VkFormat values (the Vulkan spec), the ones the product spec allows.
    internal const uint VkRgba8Unorm = 37, VkRgba8Srgb = 43, VkBc1RgbaUnorm = 133, VkBc1RgbaSrgb = 134, VkBc4Unorm = 139, VkBc5Unorm = 141, VkBc7Unorm = 145, VkBc7Srgb = 146;

    private Ktx2Header(TextureFormat format, bool srgb, int width, int height, Ktx2Level[] levels)
    {
        Format = format;
        Srgb = srgb;
        Width = width;
        Height = height;
        Levels = levels;
    }

    /// <summary>The device format (UNORM; an <c>_SRGB</c> vkFormat maps to the same format, with <see cref="Srgb"/>).</summary>
    public TextureFormat Format { get; }

    /// <summary>Whether the file's vkFormat is an sRGB one (the import sidecar's <c>srgb</c> flag; for M22's PBR).</summary>
    public bool Srgb { get; }

    /// <summary>Level 0's width.</summary>
    public int Width { get; }

    /// <summary>Level 0's height.</summary>
    public int Height { get; }

    /// <summary>The levels, largest (0) first; their data in the file runs the other way, smallest first.</summary>
    public IReadOnlyList<Ktx2Level> Levels { get; }

    /// <summary>
    /// How many bytes from the start of the file <see cref="Parse"/> needs: the fixed part plus the level index. Reads
    /// the level count from the first <see cref="FixedBytes"/> bytes (at least that many must be given).
    /// </summary>
    /// <exception cref="InvalidDataException">Not a KTX2 file, or a level count past any 2D chain.</exception>
    public static int HeaderBytes(ReadOnlySpan<byte> start)
    {
        if (start.Length < FixedBytes || !start[..12].SequenceEqual(Identifier)) throw new InvalidDataException("Not a KTX 2.0 file (bad identifier or too short).");
        var levelCount = BinaryPrimitives.ReadUInt32LittleEndian(start[40..]);
        if (levelCount > 15) throw new InvalidDataException($"KTX2: {levelCount} mip levels; a {MaxSize}-texel texture has at most 15.");
        return FixedBytes + (int)Math.Max(1, levelCount) * LevelEntryBytes;
    }

    /// <summary>
    /// Parses the header and level index from the file's first bytes (<paramref name="head"/>, at least
    /// <see cref="HeaderBytes"/> long), checking every level against <paramref name="fileLength"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The file breaks the product spec (see the remarks).</exception>
    public static Ktx2Header Parse(ReadOnlySpan<byte> head, long fileLength)
    {
        var headerBytes = HeaderBytes(head);
        if (head.Length < headerBytes || fileLength < headerBytes) throw new InvalidDataException("KTX2: the file ends inside its level index.");
        var vkFormat = U32(head, 12);
        var (format, srgb) = vkFormat switch
        {
            VkBc7Unorm => (TextureFormat.Bc7, false),
            VkBc7Srgb => (TextureFormat.Bc7, true),
            VkBc5Unorm => (TextureFormat.Bc5, false),
            VkBc4Unorm => (TextureFormat.Bc4, false),
            VkBc1RgbaUnorm => (TextureFormat.Bc1, false),
            VkBc1RgbaSrgb => (TextureFormat.Bc1, true),
            VkRgba8Unorm => (TextureFormat.Rgba8, false),
            VkRgba8Srgb => (TextureFormat.Rgba8, true),
            _ => throw new InvalidDataException($"KTX2: vkFormat {vkFormat} isn't one Yeti loads (BC1, BC4, BC5, BC7 or RGBA8)."),
        };
        uint typeSize = U32(head, 16), width = U32(head, 20), height = U32(head, 24), depth = U32(head, 28), layers = U32(head, 32), faces = U32(head, 36);
        uint levelCount = Math.Max(1, U32(head, 40)), scheme = U32(head, 44);
        if (typeSize != 1) throw new InvalidDataException($"KTX2: typeSize {typeSize}; these formats have 1.");
        if (width is 0 or > MaxSize || height is 0 or > MaxSize) throw new InvalidDataException($"KTX2: a {width}×{height} texture; 2D textures are 1..{MaxSize} on a side.");
        if (depth != 0 || layers != 0 || faces != 1) throw new InvalidDataException("KTX2: only plain 2D textures load (no depth, array layers or cube faces).");
        if (scheme != 0) throw new InvalidDataException($"KTX2: supercompression scheme {scheme}; Yeti reads uncompressed levels only.");
        var fullChain = 1 + (int)Math.Floor(Math.Log2(Math.Max(width, height)));
        if (levelCount > fullChain) throw new InvalidDataException($"KTX2: {levelCount} levels for {width}×{height} (at most {fullChain}).");

        // The descriptors after the level index: only bounds-checked (the DFD is required by the spec; Yeti doesn't need it).
        CheckRange(U32(head, 48), U32(head, 52), fileLength, "data format descriptor");
        CheckRange(U32(head, 56), U32(head, 60), fileLength, "key/value data");
        if (U64(head, 72) != 0) throw new InvalidDataException("KTX2: supercompression global data without a scheme.");

        var levels = new Ktx2Level[levelCount];
        for (var i = 0; i < levelCount; i++)
        {
            var entry = FixedBytes + i * LevelEntryBytes;
            ulong offset = U64(head, entry), length = U64(head, entry + 8), uncompressed = U64(head, entry + 16);
            var (w, h) = TextureFormats.LevelSize((int)width, (int)height, i);
            var expected = (ulong)format.RegionBytes(w, h);
            if (length != expected || uncompressed != expected)
                throw new InvalidDataException($"KTX2: level {i} ({w}×{h}) holds {length} bytes; its {format} data is {expected}.");
            if (offset < (ulong)headerBytes || offset > (ulong)fileLength || length > (ulong)fileLength - offset)
                throw new InvalidDataException($"KTX2: level {i}'s data ({length} bytes at {offset}) is outside the {fileLength}-byte file.");
            levels[i] = new Ktx2Level(w, h, (long)offset, (int)length);
        }
        return new Ktx2Header(format, srgb, (int)width, (int)height, levels);
    }

    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    private static ulong U64(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt64LittleEndian(data[at..]);

    private static void CheckRange(uint offset, uint length, long fileLength, string what)
    {
        if (length != 0 && (offset < FixedBytes || offset > fileLength || length > fileLength - offset))
            throw new InvalidDataException($"KTX2: the {what} ({length} bytes at {offset}) is outside the file.");
    }

    /// <summary>The data of level <paramref name="level"/> within the whole file <paramref name="file"/>.</summary>
    public ReadOnlySpan<byte> LevelData(ReadOnlySpan<byte> file, int level)
    {
        var l = Levels[level];
        return file.Slice((int)l.Offset, l.Length);
    }

    /// <summary>Bytes of levels <paramref name="first"/>..last (the resident part of a texture whose top level is <paramref name="first"/>).</summary>
    public long BytesFrom(int first)
    {
        long total = 0;
        for (var i = first; i < Levels.Count; i++) total += Levels[i].Length;
        return total;
    }

    /// <summary>Reads level <paramref name="level"/> from a seekable stream of the file (a worker's range read for streaming).</summary>
    public byte[] ReadLevel(Stream file, int level)
    {
        var l = Levels[level];
        var data = new byte[l.Length];
        file.Seek(l.Offset, SeekOrigin.Begin);
        file.ReadExactly(data);
        return data;
    }
}
