using System.Globalization;

namespace Yeti;

/// <summary>
/// An 8-bit-per-channel RGBA color. Headless, so shared gameplay code (and servers) can store colors in components.
/// </summary>
/// <remarks>The named colors match raylib's palette, so they look the same as in raylib examples.</remarks>
public struct Color : IEquatable<Color>
{
    /// <summary>Red, 0..255.</summary>
    public byte R;

    /// <summary>Green, 0..255.</summary>
    public byte G;

    /// <summary>Blue, 0..255.</summary>
    public byte B;

    /// <summary>Alpha (opacity), 0..255; 255 is opaque.</summary>
    public byte A;

    /// <summary>Creates a color from its channels.</summary>
    public Color(byte r, byte g, byte b, byte a = 255)
    {
        R = r;
        G = g;
        B = b;
        A = a;
    }

    /// <summary>Creates a color from a packed <c>0xRRGGBBAA</c> value, e.g. <c>0xFF8000FF</c> for opaque orange.</summary>
    public static Color FromRgba(uint rgba) => new((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);

    /// <summary>
    /// Parses a hex color: <c>RGB</c>, <c>RGBA</c>, <c>RRGGBB</c> or <c>RRGGBBAA</c>, with or without a leading <c>#</c>.
    /// Colors without alpha are opaque.
    /// </summary>
    /// <exception cref="FormatException">The text is not a hex color.</exception>
    public static Color FromHex(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        var s = hex.AsSpan().Trim();
        if (s.Length > 0 && s[0] == '#') s = s[1..];
        if (!uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v))
            throw new FormatException($"'{hex}' is not a hex color.");
        return s.Length switch
        {
            3 => new((byte)(((v >> 8) & 0xF) * 17), (byte)(((v >> 4) & 0xF) * 17), (byte)((v & 0xF) * 17)),
            4 => new((byte)(((v >> 12) & 0xF) * 17), (byte)(((v >> 8) & 0xF) * 17), (byte)(((v >> 4) & 0xF) * 17), (byte)((v & 0xF) * 17)),
            6 => FromRgba((v << 8) | 0xFF),
            8 => FromRgba(v),
            _ => throw new FormatException($"'{hex}' is not a hex color (expected 3, 4, 6 or 8 digits)."),
        };
    }

    /// <summary>Packs the color as <c>0xRRGGBBAA</c>.</summary>
    public readonly uint ToRgba() => ((uint)R << 24) | ((uint)G << 16) | ((uint)B << 8) | A;

    /// <summary>This color with its alpha replaced.</summary>
    public readonly Color WithAlpha(byte alpha) => new(R, G, B, alpha);

    /// <summary>This color with its alpha replaced by <paramref name="alpha"/> (0..1, clamped).</summary>
    public readonly Color WithAlpha(float alpha) => new(R, G, B, ToByte(alpha * 255f));

    /// <summary>Blends per channel from <paramref name="a"/> (t = 0) to <paramref name="b"/> (t = 1); t is clamped to 0..1.</summary>
    public static Color Lerp(Color a, Color b, float t)
    {
        t = float.IsNaN(t) ? 0f : Math.Clamp(t, 0f, 1f);
        return new(
            ToByte(a.R + (b.R - a.R) * t),
            ToByte(a.G + (b.G - a.G) * t),
            ToByte(a.B + (b.B - a.B) * t),
            ToByte(a.A + (b.A - a.A) * t));
    }

    private static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v), 0f, 255f);

    /// <summary>Fully transparent black.</summary>
    public static Color Transparent => new(0, 0, 0, 0);
    /// <summary>White.</summary>
    public static Color White => new(255, 255, 255);
    /// <summary>Black.</summary>
    public static Color Black => new(0, 0, 0);
    /// <summary>Off-white (raylib's RAYWHITE).</summary>
    public static Color OffWhite => new(245, 245, 245);
    /// <summary>Light gray.</summary>
    public static Color LightGray => new(200, 200, 200);
    /// <summary>Gray.</summary>
    public static Color Gray => new(130, 130, 130);
    /// <summary>Dark gray.</summary>
    public static Color DarkGray => new(80, 80, 80);
    /// <summary>Red.</summary>
    public static Color Red => new(230, 41, 55);
    /// <summary>Maroon.</summary>
    public static Color Maroon => new(190, 33, 55);
    /// <summary>Pink.</summary>
    public static Color Pink => new(255, 109, 194);
    /// <summary>Orange.</summary>
    public static Color Orange => new(255, 161, 0);
    /// <summary>Gold.</summary>
    public static Color Gold => new(255, 203, 0);
    /// <summary>Yellow.</summary>
    public static Color Yellow => new(253, 249, 0);
    /// <summary>Lime.</summary>
    public static Color Lime => new(0, 158, 47);
    /// <summary>Green.</summary>
    public static Color Green => new(0, 228, 48);
    /// <summary>Dark green.</summary>
    public static Color DarkGreen => new(0, 117, 44);
    /// <summary>Sky blue.</summary>
    public static Color SkyBlue => new(102, 191, 255);
    /// <summary>Blue.</summary>
    public static Color Blue => new(0, 121, 241);
    /// <summary>Dark blue.</summary>
    public static Color DarkBlue => new(0, 82, 172);
    /// <summary>Purple.</summary>
    public static Color Purple => new(200, 122, 255);
    /// <summary>Violet.</summary>
    public static Color Violet => new(135, 60, 190);
    /// <summary>Magenta.</summary>
    public static Color Magenta => new(255, 0, 255);
    /// <summary>Beige.</summary>
    public static Color Beige => new(211, 176, 131);
    /// <summary>Brown.</summary>
    public static Color Brown => new(127, 106, 79);

    /// <inheritdoc />
    public readonly bool Equals(Color other) => R == other.R && G == other.G && B == other.B && A == other.A;

    /// <inheritdoc />
    public override readonly bool Equals(object? obj) => obj is Color other && Equals(other);

    /// <inheritdoc />
    public override readonly int GetHashCode() => (int)ToRgba();

    /// <summary>Whether two colors have identical channels.</summary>
    public static bool operator ==(Color left, Color right) => left.Equals(right);

    /// <summary>Whether two colors differ in any channel.</summary>
    public static bool operator !=(Color left, Color right) => !left.Equals(right);

    /// <summary>The color as <c>#RRGGBBAA</c>.</summary>
    public override readonly string ToString() => $"#{ToRgba():X8}";
}
