using System.Buffers.Binary;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A C# port of <c>bcdec.h</c> v0.985 by Sergii Kudlai (https://github.com/iOrange/bcdec, MIT or Unlicense; the
/// licence ships as <c>licenses/LICENSE-bcdec.txt</c>, approved as D-075 A2): the CPU fallback that decodes BC1, BC4,
/// BC5 and BC7 blocks to RGBA8 when the device lacks the format (<see cref="IGpuDevice.SupportsFormat"/>; GL drivers
/// without BPTC). It decodes byte-for-byte as bcdec's default build does (BC4/BC5 without <c>BCDEC_BC4BC5_PRECISE</c>).
/// </summary>
/// <remarks>
/// BC4 and BC5 expand the way a GPU samples them: BC4 to (r, 0, 0, 255), BC5 to (r, g, 0, 255). Pure and thread-safe:
/// loaders call it on workers.
/// </remarks>
internal static class Bcdec
{
    /// <summary>
    /// Decodes a whole mip level of <paramref name="format"/> (<paramref name="width"/>×<paramref name="height"/>
    /// texels, whole 4×4 blocks, block rows top-down) to tightly packed RGBA8, rows top-down. Edge blocks are cropped.
    /// </summary>
    /// <exception cref="ArgumentException">The format isn't one of BC1/BC4/BC5/BC7, or <paramref name="blocks"/> is shorter than the level's blocks.</exception>
    public static byte[] DecodeLevel(TextureFormat format, ReadOnlySpan<byte> blocks, int width, int height)
    {
        if (format is not (TextureFormat.Bc1 or TextureFormat.Bc4 or TextureFormat.Bc5 or TextureFormat.Bc7))
            throw new ArgumentException($"bcdec decodes BC1, BC4, BC5 and BC7, not {format}.", nameof(format));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var needed = format.RegionBytes(width, height);
        if (blocks.Length < needed) throw new ArgumentException($"{blocks.Length} bytes for a {width}×{height} {format} level ({needed} needed).", nameof(blocks));
        var blockBytes = format.BlockBytes();
        var output = new byte[width * height * 4];
        Span<byte> tile = stackalloc byte[64];
        int blocksX = (width + 3) / 4, blocksY = (height + 3) / 4;
        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                DecodeBlock(format, blocks.Slice((by * blocksX + bx) * blockBytes, blockBytes), tile, 16);
                var rows = Math.Min(4, height - by * 4);
                var columns = Math.Min(4, width - bx * 4);
                for (var row = 0; row < rows; row++)
                    tile.Slice(row * 16, columns * 4).CopyTo(output.AsSpan(((by * 4 + row) * width + bx * 4) * 4));
            }
        }
        return output;
    }

    /// <summary>Decodes one block of <paramref name="format"/> into a 4×4 RGBA8 tile whose rows are <paramref name="pitch"/> bytes apart.</summary>
    public static void DecodeBlock(TextureFormat format, ReadOnlySpan<byte> block, Span<byte> rgba, int pitch)
    {
        switch (format)
        {
            case TextureFormat.Bc1:
                Bc1(block, rgba, pitch);
                break;
            case TextureFormat.Bc4:
                Fill(rgba, pitch, 0, 0, 0, 255);
                SmoothAlphaBlock(block, rgba, pitch, 4);
                break;
            case TextureFormat.Bc5:
                Fill(rgba, pitch, 0, 0, 0, 255);
                SmoothAlphaBlock(block, rgba, pitch, 4);
                SmoothAlphaBlock(block[8..], rgba[1..], pitch, 4);
                break;
            case TextureFormat.Bc7:
                Bc7(block, rgba, pitch);
                break;
            default:
                throw new ArgumentException($"bcdec decodes BC1, BC4, BC5 and BC7, not {format}.", nameof(format));
        }
    }

    private static void Fill(Span<byte> rgba, int pitch, byte r, byte g, byte b, byte a)
    {
        for (var i = 0; i < 4; i++)
            for (var j = 0; j < 4; j++)
            {
                var at = i * pitch + j * 4;
                rgba[at] = r;
                rgba[at + 1] = g;
                rgba[at + 2] = b;
                rgba[at + 3] = a;
            }
    }

    /// <summary><c>bcdec_bc1</c> (<c>bcdec__color_block</c> with <c>onlyOpaqueMode</c> 0).</summary>
    public static void Bc1(ReadOnlySpan<byte> block, Span<byte> rgba, int pitch)
    {
        Span<uint> refColors = stackalloc uint[4]; // 0xAABBGGRR
        uint c0 = BinaryPrimitives.ReadUInt16LittleEndian(block), c1 = BinaryPrimitives.ReadUInt16LittleEndian(block[2..]);

        // Unpack 565 ref colors
        uint r0 = (c0 >> 11) & 0x1F, g0 = (c0 >> 5) & 0x3F, b0 = c0 & 0x1F;
        uint r1 = (c1 >> 11) & 0x1F, g1 = (c1 >> 5) & 0x3F, b1 = c1 & 0x1F;

        // Expand 565 ref colors to 888
        uint r = (r0 * 527 + 23) >> 6, g = (g0 * 259 + 33) >> 6, b = (b0 * 527 + 23) >> 6;
        refColors[0] = 0xFF000000 | (b << 16) | (g << 8) | r;
        r = (r1 * 527 + 23) >> 6;
        g = (g1 * 259 + 33) >> 6;
        b = (b1 * 527 + 23) >> 6;
        refColors[1] = 0xFF000000 | (b << 16) | (g << 8) | r;

        if (c0 > c1)
        {
            // Standard BC1 mode: color_2 = 2/3*color_0 + 1/3*color_1, color_3 = 1/3*color_0 + 2/3*color_1
            r = ((2 * r0 + r1) * 351 + 61) >> 7;
            g = ((2 * g0 + g1) * 2763 + 1039) >> 11;
            b = ((2 * b0 + b1) * 351 + 61) >> 7;
            refColors[2] = 0xFF000000 | (b << 16) | (g << 8) | r;
            r = ((r0 + r1 * 2) * 351 + 61) >> 7;
            g = ((g0 + g1 * 2) * 2763 + 1039) >> 11;
            b = ((b0 + b1 * 2) * 351 + 61) >> 7;
            refColors[3] = 0xFF000000 | (b << 16) | (g << 8) | r;
        }
        else
        {
            // BC1A mode: color_2 = 1/2*color_0 + 1/2*color_1, color_3 = 0
            r = ((r0 + r1) * 1053 + 125) >> 8;
            g = ((g0 + g1) * 4145 + 1019) >> 11;
            b = ((b0 + b1) * 1053 + 125) >> 8;
            refColors[2] = 0xFF000000 | (b << 16) | (g << 8) | r;
            refColors[3] = 0;
        }

        var colorIndices = BinaryPrimitives.ReadUInt32LittleEndian(block[4..]);
        for (var i = 0; i < 4; i++)
        {
            for (var j = 0; j < 4; j++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(rgba[(i * pitch + j * 4)..], refColors[(int)(colorIndices & 0x03)]);
                colorIndices >>= 2;
            }
        }
    }

    /// <summary><c>bcdec__smooth_alpha_block</c>: one BC4 channel, written every <paramref name="pixelSize"/> bytes.</summary>
    private static void SmoothAlphaBlock(ReadOnlySpan<byte> compressed, Span<byte> output, int pitch, int pixelSize)
    {
        Span<byte> alpha = stackalloc byte[8];
        var block = BinaryPrimitives.ReadUInt64LittleEndian(compressed);
        alpha[0] = (byte)(block & 0xFF);
        alpha[1] = (byte)((block >> 8) & 0xFF);
        int a0 = alpha[0], a1 = alpha[1];
        if (a0 > a1)
        {
            // 6 interpolated alpha values.
            alpha[2] = (byte)((6 * a0 + a1) / 7);
            alpha[3] = (byte)((5 * a0 + 2 * a1) / 7);
            alpha[4] = (byte)((4 * a0 + 3 * a1) / 7);
            alpha[5] = (byte)((3 * a0 + 4 * a1) / 7);
            alpha[6] = (byte)((2 * a0 + 5 * a1) / 7);
            alpha[7] = (byte)((a0 + 6 * a1) / 7);
        }
        else
        {
            // 4 interpolated alpha values.
            alpha[2] = (byte)((4 * a0 + a1) / 5);
            alpha[3] = (byte)((3 * a0 + 2 * a1) / 5);
            alpha[4] = (byte)((2 * a0 + 3 * a1) / 5);
            alpha[5] = (byte)((a0 + 4 * a1) / 5);
            alpha[6] = 0x00;
            alpha[7] = 0xFF;
        }

        var indices = block >> 16;
        for (var i = 0; i < 4; i++)
        {
            for (var j = 0; j < 4; j++)
            {
                output[i * pitch + j * pixelSize] = alpha[(int)(indices & 0x07)];
                indices >>= 3;
            }
        }
    }

    // ------------------------------------------------------------------ BC7

    /// <summary><c>bcdec__bitstream</c>: 128 bits read from the low end.</summary>
    private ref struct BitStream(ulong low, ulong high)
    {
        private ulong _low = low, _high = high;

        public int ReadBits(int numBits)
        {
            var mask = (1u << numBits) - 1;
            var bits = (uint)(_low & mask);
            _low >>= numBits;
            _low |= (_high & mask) << (64 - numBits); // the low N bits of "high" into the high 64-N bits of "low"
            _high >>= numBits;
            return (int)bits;
        }

        public int ReadBit() => ReadBits(1);
    }

    private static ReadOnlySpan<byte> ActualBitsRgb => [4, 6, 5, 7, 5, 7, 7, 5];

    private static ReadOnlySpan<byte> ActualBitsAlpha => [0, 0, 0, 0, 6, 8, 7, 5];

    private static ReadOnlySpan<byte> Weight2 => [0, 21, 43, 64];

    private static ReadOnlySpan<byte> Weight3 => [0, 9, 18, 27, 37, 46, 55, 64];

    private static ReadOnlySpan<byte> Weight4 => [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private const int ModeHasPBits = 0b11001011;

    private static int Interpolate(int a, int b, ReadOnlySpan<byte> weights, int index) => (a * (64 - weights[index]) + b * weights[index] + 32) >> 6;

    /// <summary>The partition set of texel (<paramref name="i"/> row, <paramref name="j"/> column); bit 7 marks a fix-up index.</summary>
    private static int PartitionSet(int numPartitions, int partition, int i, int j) =>
        numPartitions == 1 ? ((i | j) != 0 ? 0 : 128)
        : (numPartitions == 2 ? Partition2 : Partition3)[partition * 16 + i * 4 + j];

    /// <summary><c>bcdec_bc7</c>.</summary>
    public static void Bc7(ReadOnlySpan<byte> block, Span<byte> rgba, int pitch)
    {
        var stream = new BitStream(BinaryPrimitives.ReadUInt64LittleEndian(block), BinaryPrimitives.ReadUInt64LittleEndian(block[8..]));
        int mode;
        for (mode = 0; mode < 8 && stream.ReadBit() == 0; mode++)
        {
        }

        // unexpected mode, clear the block (transparent black)
        if (mode >= 8)
        {
            Fill(rgba, pitch, 0, 0, 0, 0);
            return;
        }

        int partition = 0, numPartitions = 1, rotation = 0, indexSelectionBit = 0;
        if (mode is 0 or 1 or 2 or 3 or 7)
        {
            numPartitions = mode is 0 or 2 ? 3 : 2;
            partition = stream.ReadBits(mode == 0 ? 4 : 6);
        }
        var numEndpoints = numPartitions * 2;
        if (mode is 4 or 5)
        {
            rotation = stream.ReadBits(2);
            if (mode == 4) indexSelectionBit = stream.ReadBit();
        }

        // Extract endpoints: RGB, then alpha (if any)
        Span<int> endpoints = stackalloc int[6 * 4];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < numEndpoints; j++)
                endpoints[j * 4 + i] = stream.ReadBits(ActualBitsRgb[mode]);
        if (ActualBitsAlpha[mode] > 0)
            for (var j = 0; j < numEndpoints; j++)
                endpoints[j * 4 + 3] = stream.ReadBits(ActualBitsAlpha[mode]);

        // Fully decode endpoints. First the modes that have P-bits.
        if (mode is 0 or 1 or 3 or 6 or 7)
        {
            for (var i = 0; i < numEndpoints; i++)
                for (var j = 0; j < 4; j++)
                    endpoints[i * 4 + j] <<= 1; // component-wise left-shift

            if (mode == 1)
            {
                // the P-bit is shared: rgb component-wise insert pbits
                var p0 = stream.ReadBit();
                var p1 = stream.ReadBit();
                for (var k = 0; k < 3; k++)
                {
                    endpoints[0 * 4 + k] |= p0;
                    endpoints[1 * 4 + k] |= p0;
                    endpoints[2 * 4 + k] |= p1;
                    endpoints[3 * 4 + k] |= p1;
                }
            }
            else if ((ModeHasPBits & (1 << mode)) != 0)
            {
                // unique P-bit per endpoint
                for (var i = 0; i < numEndpoints; i++)
                {
                    var p = stream.ReadBit();
                    for (var k = 0; k < 4; k++) endpoints[i * 4 + k] |= p;
                }
            }
        }

        for (var i = 0; i < numEndpoints; i++)
        {
            // color components' precision including the pbit
            var bits = ActualBitsRgb[mode] + ((ModeHasPBits >> mode) & 1);
            for (var k = 0; k < 3; k++)
            {
                // left shift so the MSB lies in bit 7, then replicate the MSBs into the revealed LSBs
                endpoints[i * 4 + k] <<= 8 - bits;
                endpoints[i * 4 + k] |= endpoints[i * 4 + k] >> bits;
            }
            bits = ActualBitsAlpha[mode] + ((ModeHasPBits >> mode) & 1);
            endpoints[i * 4 + 3] <<= 8 - bits;
            endpoints[i * 4 + 3] |= endpoints[i * 4 + 3] >> bits;
        }

        // If this mode does not explicitly define the alpha component, alpha is 1.0
        if (ActualBitsAlpha[mode] == 0)
            for (var j = 0; j < numEndpoints; j++)
                endpoints[j * 4 + 3] = 0xFF;

        // Weight tables
        var indexBits = mode is 0 or 1 ? 3 : mode == 6 ? 4 : 2;
        var indexBits2 = mode == 4 ? 3 : mode == 5 ? 2 : 0;
        var weights = indexBits == 2 ? Weight2 : indexBits == 3 ? Weight3 : Weight4;
        var weights2 = indexBits2 == 2 ? Weight2 : Weight3;

        // Pass 1: the color indices (a fix-up index has one bit less)
        Span<byte> indices = stackalloc byte[16];
        for (var i = 0; i < 4; i++)
        {
            for (var j = 0; j < 4; j++)
            {
                var bitsHere = (PartitionSet(numPartitions, partition, i, j) & 0x80) != 0 ? indexBits - 1 : indexBits;
                indices[i * 4 + j] = (byte)stream.ReadBits(bitsHere);
            }
        }

        // Pass 2: the alpha indices (if any), interpolation and rotation
        for (var i = 0; i < 4; i++)
        {
            for (var j = 0; j < 4; j++)
            {
                var set = PartitionSet(numPartitions, partition, i, j) & 0x03;
                var index = indices[i * 4 + j];
                var e0 = set * 2 * 4;
                var e1 = e0 + 4;
                int r, g, b, a;
                if (indexBits2 == 0)
                {
                    r = Interpolate(endpoints[e0], endpoints[e1], weights, index);
                    g = Interpolate(endpoints[e0 + 1], endpoints[e1 + 1], weights, index);
                    b = Interpolate(endpoints[e0 + 2], endpoints[e1 + 2], weights, index);
                    a = Interpolate(endpoints[e0 + 3], endpoints[e1 + 3], weights, index);
                }
                else
                {
                    var index2 = stream.ReadBits((i | j) != 0 ? indexBits2 : indexBits2 - 1);
                    // Colour reads the secondary indices when the index selection bit is set, the primary ones otherwise;
                    // alpha the other way round.
                    if (indexSelectionBit == 0)
                    {
                        r = Interpolate(endpoints[e0], endpoints[e1], weights, index);
                        g = Interpolate(endpoints[e0 + 1], endpoints[e1 + 1], weights, index);
                        b = Interpolate(endpoints[e0 + 2], endpoints[e1 + 2], weights, index);
                        a = Interpolate(endpoints[e0 + 3], endpoints[e1 + 3], weights2, index2);
                    }
                    else
                    {
                        r = Interpolate(endpoints[e0], endpoints[e1], weights2, index2);
                        g = Interpolate(endpoints[e0 + 1], endpoints[e1 + 1], weights2, index2);
                        b = Interpolate(endpoints[e0 + 2], endpoints[e1 + 2], weights2, index2);
                        a = Interpolate(endpoints[e0 + 3], endpoints[e1 + 3], weights, index);
                    }
                }

                switch (rotation)
                {
                    case 1: // Scalar(R) Vector(AGB): swap A and R
                        (a, r) = (r, a);
                        break;
                    case 2: // Scalar(G) Vector(RAB): swap A and G
                        (a, g) = (g, a);
                        break;
                    case 3: // Scalar(B) Vector(RGA): swap A and B
                        (a, b) = (b, a);
                        break;
                }

                var at = i * pitch + j * 4;
                rgba[at] = (byte)r;
                rgba[at + 1] = (byte)g;
                rgba[at + 2] = (byte)b;
                rgba[at + 3] = (byte)a;
            }
        }
    }

    // The partition tables for 2- and 3-subset BPTC (64 shapes each, texels row by row), copied from bcdec.h
    // mechanically. Every fix-up index has bit 7 set.
    private static ReadOnlySpan<byte> Partition2 =>
    [
        128, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 129,
        128, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 129,
        128, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 129,
        128, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1, 129,
        128, 0, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 1, 1, 1, 129,
        128, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 1, 1, 1, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 129,
        128, 0, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 1, 1, 1, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 129,
        128, 0, 0, 1, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 129,
        128, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 129,
        128, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0, 1, 1, 1, 129,
        128, 1, 129, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0,
        128, 0, 0, 0, 0, 0, 0, 0, 129, 0, 0, 0, 1, 1, 1, 0,
        128, 1, 129, 1, 0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0,
        128, 0, 129, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0,
        128, 0, 0, 0, 1, 0, 0, 0, 129, 1, 0, 0, 1, 1, 1, 0,
        128, 0, 0, 0, 0, 0, 0, 0, 129, 0, 0, 0, 1, 1, 0, 0,
        128, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 0, 129,
        128, 0, 129, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0,
        128, 0, 0, 0, 1, 0, 0, 0, 129, 0, 0, 0, 1, 1, 0, 0,
        128, 1, 129, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0,
        128, 0, 129, 1, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 0, 0,
        128, 0, 0, 1, 0, 1, 1, 1, 129, 1, 1, 0, 1, 0, 0, 0,
        128, 0, 0, 0, 1, 1, 1, 1, 129, 1, 1, 1, 0, 0, 0, 0,
        128, 1, 129, 1, 0, 0, 0, 1, 1, 0, 0, 0, 1, 1, 1, 0,
        128, 0, 129, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 1, 0, 0,
        128, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 129,
        128, 0, 0, 0, 1, 1, 1, 1, 0, 0, 0, 0, 1, 1, 1, 129,
        128, 1, 0, 1, 1, 0, 129, 0, 0, 1, 0, 1, 1, 0, 1, 0,
        128, 0, 1, 1, 0, 0, 1, 1, 129, 1, 0, 0, 1, 1, 0, 0,
        128, 0, 129, 1, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1, 0, 0,
        128, 1, 0, 1, 0, 1, 0, 1, 129, 0, 1, 0, 1, 0, 1, 0,
        128, 1, 1, 0, 1, 0, 0, 1, 0, 1, 1, 0, 1, 0, 0, 129,
        128, 1, 0, 1, 1, 0, 1, 0, 1, 0, 1, 0, 0, 1, 0, 129,
        128, 1, 129, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 1, 0,
        128, 0, 0, 1, 0, 0, 1, 1, 129, 1, 0, 0, 1, 0, 0, 0,
        128, 0, 129, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 1, 0, 0,
        128, 0, 129, 1, 1, 0, 1, 1, 1, 1, 0, 1, 1, 1, 0, 0,
        128, 1, 129, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0, 1, 1, 0,
        128, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 1, 129,
        128, 1, 1, 0, 0, 1, 1, 0, 1, 0, 0, 1, 1, 0, 0, 129,
        128, 0, 0, 0, 0, 1, 129, 0, 0, 1, 1, 0, 0, 0, 0, 0,
        128, 1, 0, 0, 1, 1, 129, 0, 0, 1, 0, 0, 0, 0, 0, 0,
        128, 0, 129, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0,
        128, 0, 0, 0, 0, 0, 129, 0, 0, 1, 1, 1, 0, 0, 1, 0,
        128, 0, 0, 0, 0, 1, 0, 0, 129, 1, 1, 0, 0, 1, 0, 0,
        128, 1, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 129,
        128, 0, 1, 1, 0, 1, 1, 0, 1, 1, 0, 0, 1, 0, 0, 129,
        128, 1, 129, 0, 0, 0, 1, 1, 1, 0, 0, 1, 1, 1, 0, 0,
        128, 0, 129, 1, 1, 0, 0, 1, 1, 1, 0, 0, 0, 1, 1, 0,
        128, 1, 1, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 0, 0, 129,
        128, 1, 1, 0, 0, 0, 1, 1, 0, 0, 1, 1, 1, 0, 0, 129,
        128, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 0, 0, 0, 0, 129,
        128, 0, 0, 1, 1, 0, 0, 0, 1, 1, 1, 0, 0, 1, 1, 129,
        128, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 129,
        128, 0, 129, 1, 0, 0, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0,
        128, 0, 129, 0, 0, 0, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0,
        128, 1, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0, 1, 1, 129,
    ];

    private static ReadOnlySpan<byte> Partition3 =>
    [
        128, 0, 1, 129, 0, 0, 1, 1, 0, 2, 2, 1, 2, 2, 2, 130,
        128, 0, 0, 129, 0, 0, 1, 1, 130, 2, 1, 1, 2, 2, 2, 1,
        128, 0, 0, 0, 2, 0, 0, 1, 130, 2, 1, 1, 2, 2, 1, 129,
        128, 2, 2, 130, 0, 0, 2, 2, 0, 0, 1, 1, 0, 1, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 0, 129, 1, 2, 2, 1, 1, 2, 130,
        128, 0, 1, 129, 0, 0, 1, 1, 0, 0, 2, 2, 0, 0, 2, 130,
        128, 0, 2, 130, 0, 0, 2, 2, 1, 1, 1, 1, 1, 1, 1, 129,
        128, 0, 1, 1, 0, 0, 1, 1, 130, 2, 1, 1, 2, 2, 1, 129,
        128, 0, 0, 0, 0, 0, 0, 0, 129, 1, 1, 1, 2, 2, 2, 130,
        128, 0, 0, 0, 1, 1, 1, 1, 129, 1, 1, 1, 2, 2, 2, 130,
        128, 0, 0, 0, 1, 1, 129, 1, 2, 2, 2, 2, 2, 2, 2, 130,
        128, 0, 1, 2, 0, 0, 129, 2, 0, 0, 1, 2, 0, 0, 1, 130,
        128, 1, 1, 2, 0, 1, 129, 2, 0, 1, 1, 2, 0, 1, 1, 130,
        128, 1, 2, 2, 0, 129, 2, 2, 0, 1, 2, 2, 0, 1, 2, 130,
        128, 0, 1, 129, 0, 1, 1, 2, 1, 1, 2, 2, 1, 2, 2, 130,
        128, 0, 1, 129, 2, 0, 0, 1, 130, 2, 0, 0, 2, 2, 2, 0,
        128, 0, 0, 129, 0, 0, 1, 1, 0, 1, 1, 2, 1, 1, 2, 130,
        128, 1, 1, 129, 0, 0, 1, 1, 130, 0, 0, 1, 2, 2, 0, 0,
        128, 0, 0, 0, 1, 1, 2, 2, 129, 1, 2, 2, 1, 1, 2, 130,
        128, 0, 2, 130, 0, 0, 2, 2, 0, 0, 2, 2, 1, 1, 1, 129,
        128, 1, 1, 129, 0, 1, 1, 1, 0, 2, 2, 2, 0, 2, 2, 130,
        128, 0, 0, 129, 0, 0, 0, 1, 130, 2, 2, 1, 2, 2, 2, 1,
        128, 0, 0, 0, 0, 0, 129, 1, 0, 1, 2, 2, 0, 1, 2, 130,
        128, 0, 0, 0, 1, 1, 0, 0, 130, 2, 129, 0, 2, 2, 1, 0,
        128, 1, 2, 130, 0, 129, 2, 2, 0, 0, 1, 1, 0, 0, 0, 0,
        128, 0, 1, 2, 0, 0, 1, 2, 129, 1, 2, 2, 2, 2, 2, 130,
        128, 1, 1, 0, 1, 2, 130, 1, 129, 2, 2, 1, 0, 1, 1, 0,
        128, 0, 0, 0, 0, 1, 129, 0, 1, 2, 130, 1, 1, 2, 2, 1,
        128, 0, 2, 2, 1, 1, 0, 2, 129, 1, 0, 2, 0, 0, 2, 130,
        128, 1, 1, 0, 0, 129, 1, 0, 2, 0, 0, 2, 2, 2, 2, 130,
        128, 0, 1, 1, 0, 1, 2, 2, 0, 1, 130, 2, 0, 0, 1, 129,
        128, 0, 0, 0, 2, 0, 0, 0, 130, 2, 1, 1, 2, 2, 2, 129,
        128, 0, 0, 0, 0, 0, 0, 2, 129, 1, 2, 2, 1, 2, 2, 130,
        128, 2, 2, 130, 0, 0, 2, 2, 0, 0, 1, 2, 0, 0, 1, 129,
        128, 0, 1, 129, 0, 0, 1, 2, 0, 0, 2, 2, 0, 2, 2, 130,
        128, 1, 2, 0, 0, 129, 2, 0, 0, 1, 130, 0, 0, 1, 2, 0,
        128, 0, 0, 0, 1, 1, 129, 1, 2, 2, 130, 2, 0, 0, 0, 0,
        128, 1, 2, 0, 1, 2, 0, 1, 130, 0, 129, 2, 0, 1, 2, 0,
        128, 1, 2, 0, 2, 0, 1, 2, 129, 130, 0, 1, 0, 1, 2, 0,
        128, 0, 1, 1, 2, 2, 0, 0, 1, 1, 130, 2, 0, 0, 1, 129,
        128, 0, 1, 1, 1, 1, 130, 2, 2, 2, 0, 0, 0, 0, 1, 129,
        128, 1, 0, 129, 0, 1, 0, 1, 2, 2, 2, 2, 2, 2, 2, 130,
        128, 0, 0, 0, 0, 0, 0, 0, 130, 1, 2, 1, 2, 1, 2, 129,
        128, 0, 2, 2, 1, 129, 2, 2, 0, 0, 2, 2, 1, 1, 2, 130,
        128, 0, 2, 130, 0, 0, 1, 1, 0, 0, 2, 2, 0, 0, 1, 129,
        128, 2, 2, 0, 1, 2, 130, 1, 0, 2, 2, 0, 1, 2, 2, 129,
        128, 1, 0, 1, 2, 2, 130, 2, 2, 2, 2, 2, 0, 1, 0, 129,
        128, 0, 0, 0, 2, 1, 2, 1, 130, 1, 2, 1, 2, 1, 2, 129,
        128, 1, 0, 129, 0, 1, 0, 1, 0, 1, 0, 1, 2, 2, 2, 130,
        128, 2, 2, 130, 0, 1, 1, 1, 0, 2, 2, 2, 0, 1, 1, 129,
        128, 0, 0, 2, 1, 129, 1, 2, 0, 0, 0, 2, 1, 1, 1, 130,
        128, 0, 0, 0, 2, 129, 1, 2, 2, 1, 1, 2, 2, 1, 1, 130,
        128, 2, 2, 2, 0, 129, 1, 1, 0, 1, 1, 1, 0, 2, 2, 130,
        128, 0, 0, 2, 1, 1, 1, 2, 129, 1, 1, 2, 0, 0, 0, 130,
        128, 1, 1, 0, 0, 129, 1, 0, 0, 1, 1, 0, 2, 2, 2, 130,
        128, 0, 0, 0, 0, 0, 0, 0, 2, 1, 129, 2, 2, 1, 1, 130,
        128, 1, 1, 0, 0, 129, 1, 0, 2, 2, 2, 2, 2, 2, 2, 130,
        128, 0, 2, 2, 0, 0, 1, 1, 0, 0, 129, 1, 0, 0, 2, 130,
        128, 0, 2, 2, 1, 1, 2, 2, 129, 1, 2, 2, 0, 0, 2, 130,
        128, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 129, 1, 130,
        128, 0, 0, 130, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 129,
        128, 2, 2, 2, 1, 2, 2, 2, 0, 2, 2, 2, 129, 2, 2, 130,
        128, 1, 0, 129, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 130,
        128, 1, 1, 129, 2, 0, 1, 1, 130, 2, 0, 1, 2, 2, 2, 0,
    ];
}
