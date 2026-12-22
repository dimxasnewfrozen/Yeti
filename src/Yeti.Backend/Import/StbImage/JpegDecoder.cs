using System.Runtime.InteropServices;
using StbImageSharp;
using StbImageSharp.Hebron.Runtime;

namespace Yeti.Backend
{
    /// <summary>
    /// Decodes JPEG files (baseline and progressive, grey, colour and CMYK) to RGBA8, on every backend: raylib's build has
    /// its own JPEG decoding off. The decoder is the vendored one beside this file. Safe on asset workers.
    /// </summary>
    internal static unsafe class JpegDecoder
    {
        /// <summary>Whether <paramref name="data"/> starts as a JPEG file does, whatever its name says.</summary>
        public static bool IsJpeg(ReadOnlySpan<byte> data) => data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

        /// <summary>Decodes <paramref name="data"/>; false with the reason when it is damaged or uses a rare variant (12-bit, arithmetic coding).</summary>
        public static bool TryDecode(ReadOnlySpan<byte> data, out ImageData? image, out string? error)
        {
            image = null;
            error = null;
            var jpeg = new StbImage.stbi__jpeg { s = new StbImage.stbi__context(data.ToArray()) };
            byte* pixels = null;
            try
            {
                StbImage.stbi__setup_jpeg(jpeg);
                int width, height, channels;
                pixels = StbImage.load_jpeg_image(jpeg, &width, &height, &channels, 4); // frees its work buffers, also on failure
                if (pixels == null)
                {
                    error = $"a damaged or unsupported JPEG ({jpeg.s.Failure ?? "no image"})";
                    return false;
                }
                image = new ImageData(width, height, TextureFormat.Rgba8, new ReadOnlySpan<byte>(pixels, checked(width * height * 4)).ToArray());
                return true;
            }
            catch (IndexOutOfRangeException)
            {
                // The translation's arrays are checked where the C original's weren't: a damaged file ends here.
                StbImage.stbi__cleanup_jpeg(jpeg);
                error = "a damaged JPEG";
                return false;
            }
            finally
            {
                CRuntime.free(pixels);
            }
        }
    }
}

// What StbImage.Generated.Jpg.cs uses from the rest of StbImageSharp, reduced to it: reading from an array instead of a
// stream, and the failure reason kept with the image instead of in a static, so workers decode side by side.
namespace StbImageSharp
{
    internal static unsafe partial class StbImage
    {
        public const int STBI__SCAN_load = 0, STBI__SCAN_type = 1, STBI__SCAN_header = 2;
        public static readonly byte[] stbi__process_marker_tag = "Adobe\0"u8.ToArray();
        public static readonly byte[] stbi__process_frame_header_rgb = "RGB"u8.ToArray();

        [ThreadStatic] private static string? _failure;

        internal sealed class stbi__context(byte[] data)
        {
            public readonly byte[] Data = data;
            public int Position;
            public int img_n;
            public uint img_x, img_y;

            public string? Failure => _failure;
        }

        internal struct stbi__result_info;

        private static int stbi__err(string reason)
        {
            _failure = reason;
            return 0;
        }

        private static byte stbi__get8(stbi__context s) => s.Position < s.Data.Length ? s.Data[s.Position++] : (byte)0;

        private static int stbi__get16be(stbi__context s) => (stbi__get8(s) << 8) + stbi__get8(s);

        private static void stbi__skip(stbi__context s, int count) => s.Position = (int)Math.Clamp((long)s.Position + count, 0, s.Data.Length);

        private static void stbi__rewind(stbi__context s) => s.Position = 0;

        private static int stbi__at_eof(stbi__context s) => s.Position >= s.Data.Length ? 1 : 0;

        private static byte stbi__clamp(int x) => (byte)Math.Clamp(x, 0, 255);

        private static byte stbi__blinn_8x8(byte x, byte y)
        {
            var t = (uint)(x * y + 128);
            return (byte)((t + (t >> 8)) >> 8);
        }

        private static byte stbi__compute_y(int r, int g, int b) => (byte)((r * 77 + g * 150 + 29 * b) >> 8);

        private static int stbi__addints_valid(int a, int b) => (long)a + b is >= int.MinValue and <= int.MaxValue ? 1 : 0;

        private static int stbi__mul2shorts_valid(int a, int b) => (long)a * b is >= short.MinValue and <= short.MaxValue ? 1 : 0;

        private static int stbi__mad3sizes_valid(int a, int b, int c, int add) => Size(a, b, c, add) >= 0 ? 1 : 0;

        private static void* stbi__malloc(ulong size) => CRuntime.malloc(size);

        private static void* stbi__malloc_mad2(int a, int b, int add) => stbi__malloc_mad3(a, b, 1, add);

        private static void* stbi__malloc_mad3(int a, int b, int c, int add) => Size(a, b, c, add) is >= 0 and var size ? CRuntime.malloc((ulong)size) : null;

        /// <summary>a × b × c + add, or -1 past what one block can hold.</summary>
        private static long Size(int a, int b, int c, int add)
        {
            if (a < 0 || b < 0 || c < 0) return -1;
            var size = (Int128)a * b * c + add;
            return size <= Array.MaxLength ? (long)size : -1;
        }
    }
}

namespace StbImageSharp.Hebron.Runtime
{
    internal static unsafe class CRuntime
    {
        /// <summary>Zeroed, unlike C's: a truncated file shows black where data is missing, never another image's memory.</summary>
        public static void* malloc(ulong size) => NativeMemory.AllocZeroed((nuint)size);

        public static void free(void* block) => NativeMemory.Free(block);

        public static void memset(void* block, int value, ulong size) => NativeMemory.Fill(block, (nuint)size, (byte)value);

        public static uint _lrotl(uint x, int y) => uint.RotateLeft(x, y);
    }

    internal static class Utility
    {
        public static T[][] CreateArray<T>(int rows, int columns)
        {
            var result = new T[rows][];
            for (var i = 0; i < rows; i++) result[i] = new T[columns];
            return result;
        }
    }
}
