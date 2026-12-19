// Text drawing and measuring ported line for line from raylib 6.0's rtext.c (GetGlyphIndex, GetCodepointNext,
// DrawTextEx, DrawTextPro, DrawTextCodepoint, MeasureTextEx), with the same glyph-quad, padding and spacing math, so text
// draws and measures exactly as before (D-073, M19 S6). Altered from the original: translated to C#, reading UTF-16
// strings directly (what raylib reads from their UTF-8 form), drawing into Yeti's Batch2D.
//
// Copyright (c) 2013-2026 Ramon Santamaria (@raysan5). zlib/libpng license:
//   This software is provided "as-is", without any express or implied warranty. In no event will the authors be held
//   liable for any damages arising from the use of this software.
//   Permission is granted to anyone to use this software for any purpose, including commercial applications, and to
//   alter it and redistribute it freely, subject to the following restrictions:
//     1. The origin of this software must not be misrepresented; you must not claim that you wrote the original
//        software. If you use this software in a product, an acknowledgment in the product documentation would be
//        appreciated but is not required.
//     2. Altered source versions must be plainly marked as such, and must not be misrepresented as being the original
//        software.
//     3. This notice may not be removed or altered from any source distribution.

using System.Numerics;

namespace Yeti.Graphics;

/// <summary>One glyph's metrics (raylib's <c>GlyphInfo</c> without the image).</summary>
/// <param name="Value">The codepoint.</param>
/// <param name="OffsetX">Horizontal offset of the glyph's box, in base-size pixels.</param>
/// <param name="OffsetY">Vertical offset of the glyph's box.</param>
/// <param name="AdvanceX">Advance to the next glyph (0: the box width).</param>
internal readonly record struct GlyphMetrics(int Value, int OffsetX, int OffsetY, int AdvanceX);

/// <summary>
/// A font as text is laid out and drawn with: its glyph metrics, the glyph rectangles in its atlas, the padding around
/// them and the atlas texture on the device (raylib's <c>Font</c>, in managed memory). Immutable once built.
/// </summary>
internal sealed class FontGlyphs
{
    private readonly GlyphMetrics[] _glyphs;
    private readonly Rect[] _recs;
    private readonly int[] _ascii = new int[128];
    private readonly Dictionary<int, int>? _other;
    private readonly int _fallback;

    /// <summary>Builds a font from its glyphs and atlas rectangles (index for index).</summary>
    public FontGlyphs(int baseSize, int padding, GlyphMetrics[] glyphs, Rect[] recs, TextureView texture)
    {
        if (glyphs.Length != recs.Length) throw new ArgumentException("One rectangle per glyph.", nameof(recs));
        BaseSize = baseSize;
        Padding = padding;
        _glyphs = glyphs;
        _recs = recs;
        Texture = texture;
        // GetGlyphIndex scans in order: the first glyph with the codepoint wins; a missing one falls back to the last '?'.
        Array.Fill(_ascii, -1);
        for (var i = 0; i < glyphs.Length; i++)
        {
            var value = glyphs[i].Value;
            if (value == '?') _fallback = i;
            if ((uint)value < 128)
            {
                if (_ascii[value] < 0) _ascii[value] = i;
            }
            else
            {
                _other ??= [];
                _other.TryAdd(value, i);
            }
        }
    }

    /// <summary>A font with no glyphs (the default font before the window exists): measures as nothing, draws nothing.</summary>
    public static FontGlyphs Empty { get; } = new(0, 0, [], [], default);

    /// <summary>The size the glyphs were rasterized at.</summary>
    public int BaseSize { get; }

    /// <summary>Pixels of padding around each glyph in the atlas (raylib's <c>glyphPadding</c>).</summary>
    public int Padding { get; }

    /// <summary>The atlas on the device.</summary>
    public TextureView Texture { get; }

    /// <summary>How many glyphs the font has.</summary>
    public int Count => _glyphs.Length;

    /// <summary>raylib's IsFontValid: a base size and glyphs.</summary>
    public bool IsValid => BaseSize > 0 && _glyphs.Length > 0;

    /// <summary>Glyph <paramref name="index"/>'s metrics.</summary>
    public ref readonly GlyphMetrics Glyph(int index) => ref _glyphs[index];

    /// <summary>Glyph <paramref name="index"/>'s rectangle in the atlas.</summary>
    public ref readonly Rect Rec(int index) => ref _recs[index];

    /// <summary>
    /// raylib's GetGlyphIndex: the first glyph for <paramref name="codepoint"/>, else the last <c>?</c> (else 0); 0 for an
    /// invalid font.
    /// </summary>
    public int IndexOf(int codepoint)
    {
        if (!IsValid) return 0;
        int index;
        if ((uint)codepoint < 128) index = _ascii[codepoint];
        else if (_other == null || !_other.TryGetValue(codepoint, out index)) index = -1;
        return index >= 0 ? index : _fallback;
    }

    /// <summary>The advance of one codepoint at <paramref name="size"/> pixels without spacing, as Yeti's line layout computes it (0 for an empty font).</summary>
    public float Advance(int codepoint, float size)
    {
        if (!IsValid) return 0f;
        var i = IndexOf(codepoint);
        var adv = _glyphs[i].AdvanceX;
        return (adv != 0 ? adv : _recs[i].Width) * (size / BaseSize);
    }
}

/// <summary>raylib's text functions on <see cref="Batch2D"/> and <see cref="FontGlyphs"/>.</summary>
internal static class TextRenderer
{
    /// <summary>raylib's <c>textLineSpacing</c> (SetTextLineSpacing's default, never changed by Yeti).</summary>
    public const int LineSpacing = 2;

    /// <summary>
    /// The next codepoint of <paramref name="text"/> at <paramref name="i"/> and the chars it takes (a surrogate pair is
    /// one; a lone surrogate reads as U+FFFD, what its UTF-8 form decodes to). 0 at a NUL, where raylib's C string ends.
    /// </summary>
    public static int NextCodepoint(ReadOnlySpan<char> text, int i, out int length)
    {
        var c = text[i];
        length = 1;
        if (char.IsHighSurrogate(c))
        {
            if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                length = 2;
                return char.ConvertToUtf32(c, text[i + 1]);
            }
            return 0xFFFD;
        }
        return char.IsLowSurrogate(c) ? 0xFFFD : c;
    }

    /// <summary>MeasureTextEx: the size of <paramref name="text"/> (widest line by the height of all lines).</summary>
    public static Vector2 Measure(FontGlyphs font, ReadOnlySpan<char> text, float fontSize, float spacing)
    {
        var textSize = Vector2.Zero;
        if (!font.Texture.IsValid || text.IsEmpty || text[0] == '\0') return textSize;

        var tempByteCounter = 0; // the longest line's codepoint count (raylib names it by bytes)
        var byteCounter = 0;
        var textWidth = 0.0f;
        var tempTextWidth = 0.0f;
        var textHeight = fontSize;
        var scaleFactor = fontSize / (float)font.BaseSize;

        for (var i = 0; i < text.Length && text[i] != '\0';)
        {
            byteCounter++;
            var letter = NextCodepoint(text, i, out var length);
            var index = font.IndexOf(letter);
            i += length;

            if (letter != '\n')
            {
                ref readonly var glyph = ref font.Glyph(index);
                if (glyph.AdvanceX > 0) textWidth += glyph.AdvanceX;
                else textWidth += font.Rec(index).Width + glyph.OffsetX;
            }
            else
            {
                if (tempTextWidth < textWidth) tempTextWidth = textWidth;
                byteCounter = 0;
                textWidth = 0;
                textHeight += fontSize + LineSpacing;
            }
            if (tempByteCounter < byteCounter) tempByteCounter = byteCounter;
        }
        if (tempTextWidth < textWidth) tempTextWidth = textWidth;

        textSize.X = tempTextWidth * scaleFactor + (float)((tempByteCounter - 1) * spacing);
        textSize.Y = textHeight;
        return textSize;
    }

    /// <summary>DrawTextEx: <paramref name="text"/> with its top-left at <paramref name="position"/>; <c>\n</c> starts a line.</summary>
    public static void Draw(Batch2D b, FontGlyphs font, ReadOnlySpan<char> text, Vector2 position, float fontSize, float spacing, Color tint)
    {
        if (!font.IsValid) return;
        var textOffsetY = 0.0f;
        var textOffsetX = 0.0f;
        var scaleFactor = fontSize / font.BaseSize;

        for (var i = 0; i < text.Length && text[i] != '\0';)
        {
            var codepoint = NextCodepoint(text, i, out var length);
            var index = font.IndexOf(codepoint);
            if (codepoint == '\n')
            {
                textOffsetY += fontSize + LineSpacing;
                textOffsetX = 0.0f;
            }
            else
            {
                if (codepoint != ' ' && codepoint != '\t')
                    DrawCodepoint(b, font, codepoint, new Vector2(position.X + textOffsetX, position.Y + textOffsetY), fontSize, tint);

                ref readonly var glyph = ref font.Glyph(index);
                if (glyph.AdvanceX == 0) textOffsetX += (float)font.Rec(index).Width * scaleFactor + spacing;
                else textOffsetX += (float)glyph.AdvanceX * scaleFactor + spacing;
            }
            i += length;
        }
    }

    /// <summary>DrawTextPro: translated to <paramref name="position"/>, rotated (degrees), drawn at -<paramref name="origin"/>.</summary>
    public static void DrawPro(Batch2D b, FontGlyphs font, ReadOnlySpan<char> text, Vector2 position, Vector2 origin, float rotation, float fontSize,
        float spacing, Color tint)
    {
        b.PushMatrix();
        b.Translate(position.X, position.Y, 0.0f);
        b.Rotate(rotation, 0.0f, 0.0f, 1.0f);
        b.Translate(-origin.X, -origin.Y, 0.0f);
        Draw(b, font, text, new Vector2(0.0f, 0.0f), fontSize, spacing, tint);
        b.PopMatrix();
    }

    /// <summary>DrawTextCodepoint: one glyph's padded box from the atlas, scaled to <paramref name="fontSize"/>.</summary>
    public static void DrawCodepoint(Batch2D b, FontGlyphs font, int codepoint, Vector2 position, float fontSize, Color tint)
    {
        if (!font.IsValid) return;
        var index = font.IndexOf(codepoint);
        var scaleFactor = fontSize / font.BaseSize;
        ref readonly var glyph = ref font.Glyph(index);
        ref readonly var rec = ref font.Rec(index);
        var padding = font.Padding;

        var dstRec = new Rect(
            position.X + glyph.OffsetX * scaleFactor - (float)padding * scaleFactor,
            position.Y + glyph.OffsetY * scaleFactor - (float)padding * scaleFactor,
            (rec.Width + 2.0f * padding) * scaleFactor,
            (rec.Height + 2.0f * padding) * scaleFactor);

        var srcRec = new Rect(rec.X - (float)padding, rec.Y - (float)padding, rec.Width + 2.0f * padding, rec.Height + 2.0f * padding);

        Shapes2D.TexturePro(b, font.Texture, srcRec, dstRec, new Vector2(0, 0), 0.0f, tint);
    }

    /// <summary>
    /// Builds a font from raylib's glyph and rectangle arrays (copied: the result owns managed copies), for fonts
    /// raylib rasterized and for its default font.
    /// </summary>
    public static unsafe FontGlyphs FromRaylib(int baseSize, int padding, int count, Raylib_cs.GlyphInfo* glyphs, Raylib_cs.Rectangle* recs, TextureView texture)
    {
        if (count <= 0 || glyphs == null || recs == null) return FontGlyphs.Empty;
        var g = new GlyphMetrics[count];
        var r = new Rect[count];
        for (var i = 0; i < count; i++)
        {
            g[i] = new GlyphMetrics(glyphs[i].Value, glyphs[i].OffsetX, glyphs[i].OffsetY, glyphs[i].AdvanceX);
            r[i] = new Rect(recs[i].X, recs[i].Y, recs[i].Width, recs[i].Height);
        }
        return new FontGlyphs(baseSize, padding, g, r, texture);
    }
}
