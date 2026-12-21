using System.Text;

namespace Yeti.Backend.Raylib.Tests;

/// <summary>
/// M23a review: GL's debug-group names are encoded on the stack (no allocation per pass, rule 7), cut to the buffer
/// between characters.
/// </summary>
public class GlDebugGroupTests
{
    [Fact]
    public void A_name_is_encoded_without_allocating()
    {
        Span<byte> buffer = stackalloc byte[256];
        var length = GlDevice.Utf8Prefix("shadow atlas", buffer);
        Assert.Equal("shadow atlas", Encoding.UTF8.GetString(buffer[..length]));

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) GlDevice.Utf8Prefix("shadow atlas", buffer);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void A_long_name_is_cut_between_characters()
    {
        Span<byte> buffer = stackalloc byte[8];
        Assert.Equal("abcdefgh", Encoding.UTF8.GetString(buffer[..GlDevice.Utf8Prefix("abcdefghij", buffer)]));
        // 'é' is two bytes and an emoji a surrogate pair (four bytes): neither is split.
        Assert.Equal("abcdefg", Encoding.UTF8.GetString(buffer[..GlDevice.Utf8Prefix("abcdefgé", buffer)]));
        Assert.Equal("abcde", Encoding.UTF8.GetString(buffer[..GlDevice.Utf8Prefix("abcde\U0001F600", buffer)]));
        Assert.Equal(0, GlDevice.Utf8Prefix("", buffer));
    }
}
