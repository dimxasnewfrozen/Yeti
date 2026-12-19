using Yeti.Samples;
using Yeti.Tools.CompareShots;

namespace Yeti.Client.Tests;

/// <summary>M19 S0: the golden-screenshot harness (fixed frame time, --smoke-frames, tools/compare-shots).</summary>
public class GoldenHarnessTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("abc", 0)]
    [InlineData("-0.1", 0)]
    [InlineData("0", 0)]
    [InlineData("NaN", 0)]
    [InlineData("Infinity", 0)]
    [InlineData("0.016666666666666666", 0.016666666666666666)]
    [InlineData("0.5", 0.5)]
    public void Fixed_delta_accepts_only_positive_finite_numbers(string? value, double expected) =>
        Assert.Equal(expected, FixedDelta.Parse(value));

    [Fact]
    public void Smoke_frames_parses_a_positive_count_and_rejects_the_rest()
    {
        Assert.Null(SmokeFrames.Parse(["--smoke", "3"]));
        Assert.Equal(120, SmokeFrames.Parse(["--window", "1280x720", "--smoke-frames", "120"]));
        Assert.Throws<ArgumentException>(() => SmokeFrames.Parse(["--smoke-frames"]));
        Assert.Throws<ArgumentException>(() => SmokeFrames.Parse(["--smoke-frames", "0"]));
        Assert.Throws<ArgumentException>(() => SmokeFrames.Parse(["--smoke-frames", "-5"]));
    }

    private static RgbaImage Gradient(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                px[i] = (byte)(x * 13);
                px[i + 1] = (byte)(y * 29);
                px[i + 2] = (byte)(x ^ y);
                px[i + 3] = (byte)(255 - x);
            }
        return new RgbaImage(w, h, px);
    }

    [Fact]
    public void Png_round_trips_rgba()
    {
        var image = Gradient(17, 9);
        var path = Path.Combine(Path.GetTempPath(), $"yeti-png-{Guid.NewGuid():N}.png");
        try
        {
            Png.Save(path, image);
            var back = Png.Load(path);
            Assert.Equal(17, back.Width);
            Assert.Equal(9, back.Height);
            Assert.Equal(image.Pixels, back.Pixels);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Png_decodes_every_row_filter_of_an_rgb_image()
    {
        // 3x5 RGB, one row per filter type (none, sub, up, average, paeth), stored with the filter applied by hand.
        const int w = 3, h = 5, bpp = 3, stride = w * bpp;
        var rows = new byte[h * stride];
        for (var i = 0; i < rows.Length; i++) rows[i] = (byte)(i * 37 + 11);
        var raw = new byte[h * (stride + 1)];
        for (var y = 0; y < h; y++)
        {
            raw[y * (stride + 1)] = (byte)y;
            for (var x = 0; x < stride; x++)
            {
                var a = x >= bpp ? rows[y * stride + x - bpp] : 0;
                var b = y > 0 ? rows[(y - 1) * stride + x] : 0;
                var c = x >= bpp && y > 0 ? rows[(y - 1) * stride + x - bpp] : 0;
                var p = a + b - c;
                int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                var predictor = y switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) >> 1, _ => pa <= pb && pa <= pc ? a : pb <= pc ? b : c };
                raw[y * (stride + 1) + 1 + x] = (byte)(rows[y * stride + x] - predictor);
            }
        }
        var decoded = Png.Decode(EncodeRaw(w, h, 2, raw));
        for (var i = 0; i < w * h; i++)
        {
            Assert.Equal(rows[i * 3], decoded.Pixels[i * 4]);
            Assert.Equal(rows[i * 3 + 1], decoded.Pixels[i * 4 + 1]);
            Assert.Equal(rows[i * 3 + 2], decoded.Pixels[i * 4 + 2]);
            Assert.Equal(255, decoded.Pixels[i * 4 + 3]);
        }
    }

    private static byte[] EncodeRaw(int w, int h, byte colorType, byte[] raw)
    {
        // Reuse the encoder's chunk writer by saving an RGBA image, then swap in our IHDR color type and IDAT.
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8;
        ihdr[9] = colorType;
        Chunk(ms, "IHDR", ihdr);
        using var z = new MemoryStream();
        using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            zs.Write(raw);
        Chunk(ms, "IDAT", z.ToArray());
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        s.Write(System.Text.Encoding.ASCII.GetBytes(type));
        s.Write(data);
        s.Write(new byte[4]); // the decoder doesn't check CRCs
    }

    [Fact]
    public void Comparer_reports_max_mean_and_count_and_applies_the_tolerance()
    {
        var a = Gradient(10, 10);
        var b = new RgbaImage(10, 10, (byte[])a.Pixels.Clone());
        var same = ShotComparer.Compare(a, b);
        Assert.Equal(0, same.MaxDifference);
        Assert.Equal(0, same.DifferentPixels);
        Assert.True(same.Passes(0, 0));

        b.Pixels[0] = (byte)(a.Pixels[0] + 1);       // pixel 0: 1 LSB
        b.Pixels[4 * 7 + 2] = (byte)(a.Pixels[4 * 7 + 2] + 3); // pixel 7: 3 LSB
        var diffImage = new RgbaImage(10, 10, new byte[400]);
        var d = ShotComparer.Compare(a, b, diffImage);
        Assert.Equal(3, d.MaxDifference);
        Assert.Equal(2, d.DifferentPixels);
        Assert.Equal(4.0 / 400, d.MeanDifference, 9);
        Assert.False(d.Passes(0, 0));
        Assert.False(d.Passes(2, 1));     // 3 LSB is over the tolerance
        Assert.False(d.Passes(3, 0.01));  // 2 % of pixels is over the fraction
        Assert.True(d.Passes(3, 0.02));
        Assert.Equal(255, diffImage.Pixels[0 + 3]);
        Assert.True(diffImage.Pixels[0] >= 128 && diffImage.Pixels[1] == 0); // changed pixels are red

        Assert.False(ShotComparer.Compare(a, Gradient(10, 9)).Passes(255, 1)); // size mismatch never passes
    }
}
