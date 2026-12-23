using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Backend.Raylib;
using Yeti.Fixtures;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>JPEG decoding through the importers every backend shares, and the message for images that can't load.</summary>
public class JpegTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Colour_files_decode_to_their_pixels(bool progressive)
    {
        var image = Decode(progressive ? Jpegs.Progressive : Jpegs.Baseline);
        Assert.Equal((80, 64, TextureFormat.Rgba8), (image.Width, image.Height, image.Format));
        for (var y = 4; y < 60; y += 7)
            for (var x = 4; x < 76; x += 9)
            {
                var at = (y * 80 + x) * 4;
                Assert.InRange(image.Pixels[at], x * 3 - 10, x * 3 + 10);
                Assert.InRange(image.Pixels[at + 1], y * 4 - 10, y * 4 + 10);
                Assert.InRange(image.Pixels[at + 2], 118, 138);
                Assert.Equal(255, image.Pixels[at + 3]);
            }
    }

    [Fact]
    public void Grey_files_decode_to_equal_channels()
    {
        var image = Decode(Jpegs.Grey);
        var at = (30 * 80 + 40) * 4; // the picture is (120, 120, 128) there
        Assert.Equal(image.Pixels[at], image.Pixels[at + 1]);
        Assert.Equal(image.Pixels[at], image.Pixels[at + 2]);
        Assert.InRange(image.Pixels[at], 114, 128);
    }

    [Fact]
    public void Damaged_files_fail_or_decode_but_never_crash()
    {
        Assert.False(RaylibImporters.Instance.TryDecodeImage([0xFF, 0xD8, 0xFF], ".jpg", out _, out var error));
        Assert.Contains("JPEG", error);
        var random = new Random(7);
        foreach (var file in new[] { Jpegs.Baseline, Jpegs.Progressive })
        {
            for (var length = 0; length < file.Length; length += 13) RaylibImporters.Instance.TryDecodeImage(file.AsSpan(0, length), ".jpg", out _, out _);
            for (var i = 0; i < 300; i++)
            {
                var damaged = (byte[])file.Clone();
                for (var j = 0; j < 4; j++) damaged[random.Next(3, damaged.Length)] = (byte)random.Next(256);
                RaylibImporters.Instance.TryDecodeImage(damaged, ".jpg", out _, out _);
            }
        }
    }

    [Theory]
    [InlineData("old.tga", "TGA images aren't supported")]
    [InlineData("sky.hdr", "HDR images aren't supported")]
    public void Unsupported_images_say_so(string file, string message)
    {
        Assert.False(ImageFiles.IsLoadable(file));
        var loader = new TextureLoader(new Window("t", 8, 8), _ => default, () => null, NullLogger.Instance, RaylibImporters.Instance);
        Assert.Contains(Path.GetExtension(file), loader.Extensions); // reaches the loader, which says why
        var e = Assert.Throws<NotSupportedException>(() => loader.LoadOnWorker(new AssetLoadContext(file, isReload: false)));
        Assert.Contains(message, e.Message);
    }

    private static ImageData Decode(byte[] file)
    {
        Assert.True(RaylibImporters.Instance.TryDecodeImage(file, ".jpg", out var image, out var error), error);
        return image!;
    }
}
