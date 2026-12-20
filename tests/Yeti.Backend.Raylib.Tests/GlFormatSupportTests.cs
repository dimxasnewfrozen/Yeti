namespace Yeti.Backend.Raylib.Tests;

/// <summary>M21 CT1: which block-compressed formats the GL device offers, from the context's version and extensions.</summary>
public class GlFormatSupportTests
{
    [Fact]
    public void Gl33_without_extensions_has_rgtc_only()
    {
        var support = GlFormatSupport.Decide(3, 3, new HashSet<string>(), compressedUploads: true);
        Assert.True(support.Supports(TextureFormat.Bc4));
        Assert.True(support.Supports(TextureFormat.Bc5));
        Assert.False(support.Supports(TextureFormat.Bc7));
        Assert.False(support.Supports(TextureFormat.Bc1));
        Assert.True(support.Supports(TextureFormat.Rgba8));
        Assert.False(support.Supports(TextureFormat.None));
    }

    [Fact]
    public void Extensions_add_bc7_and_bc1()
    {
        var support = GlFormatSupport.Decide(3, 3, new HashSet<string> { GlFormatSupport.BptcExtension, GlFormatSupport.S3tcExtension }, true);
        Assert.True(support.Supports(TextureFormat.Bc7));
        Assert.True(support.Supports(TextureFormat.Bc1));
    }

    [Theory]
    [InlineData(4, 1, false)]
    [InlineData(4, 2, true)]
    [InlineData(4, 6, true)]
    public void Bptc_is_core_from_gl42(int major, int minor, bool bc7)
    {
        Assert.Equal(bc7, GlFormatSupport.Decide(major, minor, new HashSet<string>(), true).Supports(TextureFormat.Bc7));
    }

    [Fact]
    public void Without_compressed_upload_entry_points_nothing_compressed_is_supported()
    {
        var support = GlFormatSupport.Decide(4, 6, new HashSet<string> { GlFormatSupport.BptcExtension }, compressedUploads: false);
        Assert.False(support.Supports(TextureFormat.Bc4));
        Assert.False(support.Supports(TextureFormat.Bc7));
        Assert.True(support.Supports(TextureFormat.Rgba8));
    }
}
