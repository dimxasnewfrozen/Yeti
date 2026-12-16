using System.Numerics;

namespace Yeti.Tests;

public class ColorRectTests
{
    [Theory]
    [InlineData("#fff", 255, 255, 255, 255)]
    [InlineData("08f", 0, 136, 255, 255)]
    [InlineData("#08f8", 0, 136, 255, 136)]
    [InlineData("#3366CC", 0x33, 0x66, 0xCC, 255)]
    [InlineData("  3366cc80 ", 0x33, 0x66, 0xCC, 0x80)]
    [InlineData("#00000000", 0, 0, 0, 0)]
    public void FromHex_parses_3_4_6_and_8_digit_forms(string hex, int r, int g, int b, int a)
    {
        Assert.Equal(new Color((byte)r, (byte)g, (byte)b, (byte)a), Color.FromHex(hex));
    }

    [Theory]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("#12")]
    [InlineData("#12345")]
    [InlineData("#1234567")]
    [InlineData("#123456789")]
    [InlineData("#ggg")]
    [InlineData("-123")]
    public void FromHex_rejects_bad_input(string hex)
    {
        Assert.Throws<FormatException>(() => Color.FromHex(hex));
    }

    [Fact]
    public void Rgba_round_trips()
    {
        var c = new Color(1, 2, 3, 4);
        Assert.Equal(0x01020304u, c.ToRgba());
        Assert.Equal(c, Color.FromRgba(c.ToRgba()));
        Assert.Equal("#01020304", c.ToString());
        Assert.Equal(new Color(1, 2, 3, 128), c.WithAlpha(0.5f));
    }

    [Fact]
    public void Lerp_interpolates_rounds_and_clamps()
    {
        var a = new Color(0, 100, 200, 0);
        var b = new Color(255, 200, 0, 255);
        Assert.Equal(a, Color.Lerp(a, b, 0));
        Assert.Equal(b, Color.Lerp(a, b, 1));
        Assert.Equal(new Color(128, 150, 100, 128), Color.Lerp(a, b, 0.5f));
        Assert.Equal(b, Color.Lerp(a, b, 7));
        Assert.Equal(a, Color.Lerp(a, b, -3));
        Assert.Equal(a, Color.Lerp(a, b, float.NaN));
    }

    [Fact]
    public void Rect_contains_is_half_open()
    {
        var r = new Rect(10, 20, 30, 40);
        Assert.True(r.Contains(new Vector2(10, 20)));
        Assert.True(r.Contains(new Vector2(39.9f, 59.9f)));
        Assert.False(r.Contains(new Vector2(40, 30)));
        Assert.False(r.Contains(new Vector2(20, 60)));
        Assert.False(r.Contains(new Vector2(9.9f, 30)));
        Assert.Equal(new Vector2(25, 40), r.Center);
        Assert.Equal((40f, 60f), (r.Right, r.Bottom));
    }

    [Fact]
    public void Rect_overlaps_excludes_touching_edges()
    {
        var r = new Rect(0, 0, 10, 10);
        Assert.True(r.Overlaps(new Rect(5, 5, 10, 10)));
        Assert.True(r.Overlaps(new Rect(2, 2, 1, 1))); // contained
        Assert.True(new Rect(2, 2, 1, 1).Overlaps(r));
        Assert.False(r.Overlaps(new Rect(10, 0, 5, 5))); // touching on the right
        Assert.False(r.Overlaps(new Rect(0, -5, 5, 5))); // touching above
        Assert.False(r.Overlaps(new Rect(20, 20, 5, 5)));
        Assert.True(new Rect(0, 0, 0, 5).IsEmpty);
        Assert.False(r.IsEmpty);
    }
}
