using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Import;
using ImportUsage = Yeti.Import.TextureUsage;
using TextureFormat = Yeti.Backend.TextureFormat;

namespace Yeti.Client.Tests;

/// <summary>
/// M21 CT2 against CT3: KTX2 files written by <c>Yeti.Import</c>'s <see cref="TextureProcessor"/> (BC7, BC5, BC4 and BC1,
/// UNORM and sRGB, an odd size with edge blocks and a full mip chain) parse, decode with the bcdec port close to the
/// source image, and load and stream through the texture loader on the recording device.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public sealed class ImportProductLoadTests : IDisposable
{
    private const int Width = 100, Height = 70;

    private readonly string _root = Directory.CreateTempSubdirectory("yeti-products-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Hands the processor a smooth RGBA gradient as if it were decoded from the source file.</summary>
    private sealed class Gradient : ITextureDecoder
    {
        public static byte[] Pixels { get; } = Make();

        private static byte[] Make()
        {
            var rgba = new byte[Width * Height * 4];
            for (var y = 0; y < Height; y++)
                for (var x = 0; x < Width; x++)
                {
                    var i = (y * Width + x) * 4;
                    rgba[i] = (byte)(x * 255 / (Width - 1));
                    rgba[i + 1] = (byte)(y * 255 / (Height - 1));
                    rgba[i + 2] = 128;
                    rgba[i + 3] = 255;
                }
            return rgba;
        }

        public bool TryDecode(ReadOnlySpan<byte> data, string extension, out DecodedImage? image, out string? error)
        {
            image = new DecodedImage(Width, Height, Pixels);
            error = null;
            return true;
        }
    }

    private static byte[] Product(TextureCompression compression, bool srgb)
    {
        var processor = new TextureProcessor(new TextureProcessorOptions { Decoder = new Gradient() });
        var usage = compression switch { TextureCompression.Bc5 => ImportUsage.Normal, TextureCompression.Bc4 => ImportUsage.Mask, _ => ImportUsage.Color };
        var settings = new ImportSettings { Compression = compression, Srgb = srgb, Usage = usage, Quality = TextureQuality.Fast };
        var result = processor.Process(new ImportContext("gradient.tga", new byte[] { 1 }, settings));
        return result.Product ?? throw new InvalidOperationException($"no product: {result.Note}");
    }

    [Theory]
    [InlineData(TextureCompression.Bc7, false, (int)TextureFormat.Bc7, 4)]
    [InlineData(TextureCompression.Bc7, true, (int)TextureFormat.Bc7, 4)]
    [InlineData(TextureCompression.Bc5, false, (int)TextureFormat.Bc5, 2)]
    [InlineData(TextureCompression.Bc4, false, (int)TextureFormat.Bc4, 1)]
    [InlineData(TextureCompression.Bc1, false, (int)TextureFormat.Bc1, 3)]
    [InlineData(TextureCompression.Bc1, true, (int)TextureFormat.Bc1, 3)]
    public void Real_products_parse_and_decode_close_to_their_source(TextureCompression compression, bool srgb, int format, int channels)
    {
        var file = Product(compression, srgb);
        var header = Ktx2Header.Parse(file, file.Length);
        Assert.Equal((TextureFormat)format, header.Format);
        Assert.Equal(srgb, header.Srgb);
        Assert.Equal((Width, Height), (header.Width, header.Height));
        Assert.Equal(1 + (int)Math.Floor(Math.Log2(Width)), header.Levels.Count);
        Assert.True(header.Levels[^1].Offset < header.Levels[0].Offset); // smallest first

        var rgba = Bcdec.DecodeLevel(header.Format, header.LevelData(file, 0), Width, Height);
        var worst = 0;
        for (var i = 0; i < Width * Height; i++)
            for (var c = 0; c < channels; c++)
                worst = Math.Max(worst, Math.Abs(rgba[i * 4 + c] - Gradient.Pixels[i * 4 + c]));
        Assert.True(worst <= 24, $"{compression}: the worst channel error is {worst}");
    }

    [Fact]
    public void A_real_product_loads_whole_or_streams_through_the_texture_loader()
    {
        File.WriteAllBytes(Path.Combine(_root, "gradient.tga.ktx2"), Product(TextureCompression.Bc7, srgb: true));
        using var device = new RecordingDevice { UnsupportedFormats = [TextureFormat.Bc1] };
        GpuInterop.Attach(device);
        try
        {
            using var assets = new AssetServer(new AssetConfig { Root = _root });
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var textures = new Textures(window, assets)
            {
                Streaming = new TextureStreaming(assets, NullLogger.Instance) { Enabled = true, StartResidentBytes = 1024, CooldownSeconds = 0, EvictAfterSeconds = 0, LingerSeconds = 0, GraceSeconds = 0, ReadInline = true },
            };
            var texture = textures.Load("gradient.tga.ktx2");
            var small = device.Describe(textures.Handle(texture.Id));
            Assert.Equal(TextureFormat.Bc7, small.Format);
            Assert.True(small.Width < Width);
            textures.Streaming.Update(1);
            textures.Streaming.Update(2); // never reported: streamed in whole
            var full = device.Describe(textures.Handle(texture.Id));
            Assert.Equal((Width, Height, 7), (full.Width, full.Height, full.MipLevels));
            Assert.Empty(device.Validate());
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void A_mipmapped_bilinear_product_is_filtered_anisotropically_and_follows_the_level()
    {
        File.WriteAllBytes(Path.Combine(_root, "gradient.tga.ktx2"), Product(TextureCompression.Bc7, srgb: true));
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            using var assets = new AssetServer(new AssetConfig { Root = _root });
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var textures = new Textures(window, assets);
            GpuInterop.Anisotropy = 8;
            var texture = textures.Load("gradient.tga.ktx2");
            var handle = textures.Handle(texture.Id);
            Assert.Equal(1, device.TextureSampler(handle).MaxAnisotropy); // point filtering (the default): none
            textures.SetFilter(texture, TextureFilter.Bilinear);
            Assert.Equal(8, device.TextureSampler(handle).MaxAnisotropy);

            GpuInterop.Anisotropy = 2; // what the AnisotropySystem does when RenderQuality.Anisotropy changes
            Assert.Equal(1, textures.ApplyAnisotropy());
            Assert.Equal(2, device.TextureSampler(handle).MaxAnisotropy);
            Assert.Equal(0, textures.ApplyAnisotropy()); // nothing left to change
            Assert.Empty(device.Validate());
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void A_real_bc1_product_decodes_on_the_cpu_where_the_device_lacks_bc1()
    {
        File.WriteAllBytes(Path.Combine(_root, "gradient.tga.ktx2"), Product(TextureCompression.Bc1, srgb: false));
        using var device = new RecordingDevice { UnsupportedFormats = [TextureFormat.Bc1] };
        GpuInterop.Attach(device);
        try
        {
            using var assets = new AssetServer(new AssetConfig { Root = _root });
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var textures = new Textures(window, assets);
            var desc = device.Describe(textures.Handle(textures.Load("gradient.tga.ktx2").Id));
            Assert.Equal((TextureFormat.Rgba8, Width, 7), (desc.Format, desc.Width, desc.MipLevels));
            Assert.Empty(device.Validate());
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }
}
