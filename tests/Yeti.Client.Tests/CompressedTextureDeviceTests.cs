using Yeti.Backend;

namespace Yeti.Client.Tests;

/// <summary>
/// M21 CT1 (docs/design/shipping-essentials.md 3.2): the block-compressed texture contract on the recording device:
/// sizes and regions in 4×4 blocks, sampled-only use, and support checks, each with a legal and an illegal stream.
/// </summary>
public class CompressedTextureDeviceTests
{
    [Theory]
    [InlineData((int)TextureFormat.Bc1, 8)]
    [InlineData((int)TextureFormat.Bc4, 8)]
    [InlineData((int)TextureFormat.Bc5, 16)]
    [InlineData((int)TextureFormat.Bc7, 16)]
    public void Block_sizes_and_region_bytes_round_up_to_whole_blocks(int formatValue, int blockBytes)
    {
        var format = (TextureFormat)formatValue;
        Assert.True(format.IsBlockCompressed());
        Assert.Equal(blockBytes, format.BlockBytes());
        Assert.Equal(blockBytes, format.RegionBytes(1, 1));
        Assert.Equal(blockBytes, format.RegionBytes(4, 4));
        Assert.Equal(blockBytes * 4, format.RegionBytes(5, 8));
        Assert.Equal(blockBytes * 64 * 64, format.RegionBytes(256, 256));
        Assert.False(TextureFormat.Rgba8.IsBlockCompressed());
        Assert.Equal(4 * 3 * 2, TextureFormat.Rgba8.RegionBytes(3, 2));
    }

    [Fact]
    public void Compressed_regions_must_be_whole_blocks_or_reach_the_level_edge()
    {
        var desc = new TextureDesc(10, 6, TextureFormat.Bc7, MipLevels: 3);
        Assert.Null(TextureFormats.CompressedRegionError(desc, new TextureRegion(0, 0, 10, 6)));
        Assert.Null(TextureFormats.CompressedRegionError(desc, new TextureRegion(4, 4, 4, 2)));
        Assert.Null(TextureFormats.CompressedRegionError(desc, new TextureRegion(8, 0, 2, 4)));
        Assert.Null(TextureFormats.CompressedRegionError(desc, new TextureRegion(0, 0, 2, 1, MipLevel: 2))); // 2×1 level
        Assert.NotNull(TextureFormats.CompressedRegionError(desc, new TextureRegion(2, 0, 4, 4))); // not on a block
        Assert.NotNull(TextureFormats.CompressedRegionError(desc, new TextureRegion(0, 0, 3, 4))); // partial block mid-level
        Assert.NotNull(TextureFormats.CompressedRegionError(desc, new TextureRegion(0, 0, 12, 8))); // past the level
        Assert.NotNull(TextureFormats.CompressedRegionError(desc, new TextureRegion(0, 0, 4, 4, MipLevel: 3))); // no such level
        Assert.Null(TextureFormats.CompressedRegionError(desc with { Format = TextureFormat.Rgba8 }, new TextureRegion(1, 1, 3, 3)));
    }

    [Fact]
    public void A_legal_compressed_stream_validates()
    {
        var device = new RecordingDevice();
        var texture = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc7, MipLevels: 4, Name: "bc7"));
        for (var level = 0; level < 4; level++)
        {
            var (w, h) = TextureFormats.LevelSize(8, 8, level);
            device.UploadTexture(texture, new TextureRegion(0, 0, w, h, level), new byte[TextureFormat.Bc7.RegionBytes(w, h)]);
        }
        var cmd = device.BeginFrame(8, 8)!;
        cmd.UpdateTexture(texture, new TextureRegion(4, 4, 4, 4), new byte[16]);
        device.EndFrame(cmd);
        Assert.Empty(device.Validate());
    }

    [Fact]
    public void Compressed_misuse_is_reported()
    {
        var device = new RecordingDevice();
        device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc5, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "target"));
        device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc4, SampleCount: 4, Name: "msaa"));
        var texture = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc1, MipLevels: 2, Name: "bc1"));
        var other = device.CreateTexture(new TextureDesc(8, 8, TextureFormat.Bc1, Name: "other"));
        device.UploadTexture(texture, new TextureRegion(2, 0, 4, 4), new byte[8]); // off the block grid
        device.UploadTexture(texture, new TextureRegion(0, 0, 8, 8), new byte[16]); // short: 4 blocks need 32 bytes
        device.UploadMipmaps(texture);
        device.UploadCopy(new TextureCopy(texture, other, new RectI(0, 0, 8, 8)));
        var cmd = device.BeginFrame(8, 8)!;
        cmd.GenerateMipmaps(texture);
        cmd.CopyTexture(new TextureCopy(texture, other, new RectI(0, 0, 8, 8)));
        cmd.Readback(texture, _ => { });
        device.EndFrame(cmd);
        var errors = device.Validate().Where(e => e.Rule == GpuRule.CompressedTexture).ToList();
        Assert.Equal(9, errors.Count);
        Assert.Contains(errors, e => e.Message.Contains("render target", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Message.Contains("multisampled", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Message.Contains("need 32", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Message.StartsWith("Readback", StringComparison.Ordinal));
    }

    [Fact]
    public void Unsupported_formats_are_reported_and_answered()
    {
        var device = new RecordingDevice { UnsupportedFormats = [TextureFormat.Bc7] };
        Assert.False(device.SupportsFormat(TextureFormat.Bc7));
        Assert.True(device.SupportsFormat(TextureFormat.Bc5));
        Assert.True(device.SupportsFormat(TextureFormat.Rgba8));
        Assert.False(device.SupportsFormat(TextureFormat.None));
        device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Bc7));
        device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Bc5));
        Assert.Single(device.Validate(), e => e.Rule == GpuRule.UnsupportedFormat);
    }
}
