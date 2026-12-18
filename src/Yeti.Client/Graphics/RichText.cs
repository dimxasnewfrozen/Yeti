using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Raylib_cs;
using RlColor = Raylib_cs.Color;
using RlFont = Raylib_cs.Font;

namespace Yeti.Graphics;

/// <summary>An inline icon for rich text (<c>&lt;icon=name&gt;</c>): part of a texture, drawn at the line's text size.</summary>
/// <param name="Texture">The texture (an atlas, or one image).</param>
/// <param name="Source">The part to draw, in texture pixels; empty draws the whole texture.</param>
/// <param name="Tinted">Multiply the icon by the text color (for white glyph-style icons); false draws it untinted.</param>
/// <param name="Scale">Height relative to the text size; 1 is one line.</param>
public readonly record struct RichTextIcon(Texture Texture, Rect Source = default, bool Tinted = false, float Scale = 1f);

/// <summary>
/// Inline markup for text: colors, bold, italic, sizes, icons and links. A resource added by
/// <see cref="Client.ClientPlugin"/>; it holds the icon registry, named colors and font variants the markup uses.
/// </summary>
/// <remarks>
/// <para>Markup is opt-in: set <c>UiText.Markup</c> or <see cref="Text2D.Markup"/>, or draw with
/// <see cref="DrawList.RichText(Font, string, Vector2, float, Color, float)"/>. The tags:</para>
/// <list type="table">
/// <listheader><term>Tag</term><description>Effect</description></listheader>
/// <item><term><c>&lt;b&gt;…&lt;/b&gt;</c></term><description>Bold: the font's bold variant (<see cref="SetFontVariants"/>), else faux bold (drawn twice, offset).</description></item>
/// <item><term><c>&lt;i&gt;…&lt;/i&gt;</c></term><description>Italic: the italic variant, else faux italic (skewed by <see cref="FauxItalicSkew"/>).</description></item>
/// <item><term><c>&lt;color=#RGB&gt;</c>, <c>#RRGGBB</c>, <c>#RRGGBBAA</c> or a name, then <c>&lt;/color&gt;</c></term><description>Text color. Names: the <see cref="Color"/> presets (red, gold, skyblue, ...) and <see cref="SetColor"/>. The tag's alpha is multiplied by the base color's.</description></item>
/// <item><term><c>&lt;size=N&gt;</c> or <c>&lt;size=N%&gt;</c>, then <c>&lt;/size&gt;</c></term><description>Size: N in the text's own units (layout units in UI, pixels on screen, world units for <see cref="Text2D"/>), or a percentage of the current size.</description></item>
/// <item><term><c>&lt;icon=name&gt;</c></term><description>An inline icon from the registry (<see cref="SetIcon(string, RichTextIcon)"/>), as high as the current size; no closing tag. An unknown name draws nothing.</description></item>
/// <item><term><c>&lt;link=id&gt;…&lt;/link&gt;</c></term><description>A link drawn in <see cref="LinkColor"/> (underlined with <see cref="UnderlineLinks"/>). In UI text a click reports <c>UiEvents.LinkClicked</c> with the id.</description></item>
/// <item><term><c>&lt;&lt;</c></term><description>A literal <c>&lt;</c> (the escape; <see cref="Escape"/> applies it to a whole string).</description></item>
/// </list>
/// <para>A <c>&lt;</c> that doesn't start a well-formed known tag is drawn as written, so <c>a &lt; b</c> works, but
/// escape text you don't control (player names, chat). A closing tag closes the most recent open tag of its kind and
/// everything opened after it; closing a tag that isn't open does nothing. Tags nest up to 16 deep; deeper tags are
/// ignored. Lines wrap at spaces, and a size change makes its line taller (items sit on a shared bottom line).</para>
/// <para>Parsing works directly on the string, without allocating or caching anything.</para>
/// </remarks>
public sealed class RichText
{
    private readonly Fonts? _fonts;
    private readonly Textures? _textures;
    private readonly Dictionary<string, RichTextIcon> _icons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RichTextIcon>.AlternateLookup<ReadOnlySpan<char>> _iconLookup;
    private readonly Dictionary<string, Color> _colors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Color>.AlternateLookup<ReadOnlySpan<char>> _colorLookup;
    private readonly Dictionary<int, (Font Bold, Font Italic, Font BoldItalic)> _variants = [];
    private FontGlyphMetrics? _metrics;

    internal RichText(Fonts? fonts, Textures? textures)
    {
        _fonts = fonts;
        _textures = textures;
        _iconLookup = _icons.GetAlternateLookup<ReadOnlySpan<char>>();
        _colorLookup = _colors.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var p in typeof(Color).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            if (p.PropertyType == typeof(Color)) _colors[p.Name] = (Color)p.GetValue(null)!;
    }

    /// <summary>Creates a registry without fonts or textures, for measuring with fake metrics in tests and tools.</summary>
    internal static RichText Headless() => new(null, null);

    /// <summary>The color of link text. Defaults to a light blue (100, 180, 255).</summary>
    public Color LinkColor { get; set; } = new(100, 180, 255);

    /// <summary>Whether links are underlined. Defaults to true.</summary>
    public bool UnderlineLinks { get; set; } = true;

    /// <summary>Faux bold offset as a fraction of the text size (at least one pixel). Defaults to 0.05.</summary>
    public float FauxBoldStrength { get; set; } = 0.05f;

    /// <summary>Faux italic slant: horizontal shift of a glyph's top per unit of its height. Defaults to 0.2.</summary>
    public float FauxItalicSkew { get; set; } = 0.2f;

    /// <summary>The number of registered icons.</summary>
    public int IconCount => _icons.Count;

    /// <summary>Registers (or replaces) the icon <c>&lt;icon=<paramref name="name"/>&gt;</c> draws.</summary>
    /// <exception cref="ArgumentException">The name is empty or contains <c>&gt;</c>, <c>&lt;</c> or whitespace.</exception>
    public void SetIcon(string name, RichTextIcon icon)
    {
        CheckName(name);
        _icons[name] = icon;
    }

    /// <summary>Registers (or replaces) an icon: <paramref name="source"/> of <paramref name="texture"/> (empty: all of it).</summary>
    public void SetIcon(string name, Texture texture, Rect source = default, bool tinted = false) =>
        SetIcon(name, new RichTextIcon(texture, source, tinted));

    /// <summary>
    /// Registers icons from a grid atlas: cell <c>i</c> (row-major, <paramref name="columns"/> per row, each
    /// <paramref name="cellSize"/> texture pixels) is named <c>names[i]</c>. Null names skip a cell.
    /// </summary>
    public void SetIconGrid(Texture atlas, Vector2 cellSize, int columns, params string?[] names)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        if (!(cellSize.X > 0) || !(cellSize.Y > 0)) throw new ArgumentOutOfRangeException(nameof(cellSize), "Cells need a positive size.");
        for (var i = 0; i < names.Length; i++)
            if (names[i] is { } name)
                SetIcon(name, new RichTextIcon(atlas, new Rect(i % columns * cellSize.X, i / columns * cellSize.Y, cellSize.X, cellSize.Y)));
    }

    /// <summary>Removes an icon; text naming it then draws nothing there.</summary>
    public bool RemoveIcon(string name) => _icons.Remove(name);

    /// <summary>The icon registered as <paramref name="name"/>.</summary>
    public bool TryGetIcon(ReadOnlySpan<char> name, out RichTextIcon icon) => _iconLookup.TryGetValue(name, out icon);

    /// <summary>Adds or replaces a color name for <c>&lt;color=name&gt;</c> (case-insensitive).</summary>
    public void SetColor(string name, Color color)
    {
        CheckName(name);
        _colors[name] = color;
    }

    /// <summary>
    /// Sets the fonts <c>&lt;b&gt;</c>, <c>&lt;i&gt;</c> and both together use for text in <paramref name="regular"/>.
    /// <c>default</c> for a variant means "none": faux bold or italic is used instead.
    /// </summary>
    public void SetFontVariants(Font regular, Font bold = default, Font italic = default, Font boldItalic = default) =>
        _variants[regular.Id] = (bold, italic, boldItalic);

    /// <summary>The font to draw a style in, and which effects to fake because no variant exists.</summary>
    internal Font Resolve(Font regular, bool bold, bool italic, out bool fauxBold, out bool fauxItalic)
    {
        fauxBold = bold;
        fauxItalic = italic;
        if (!bold && !italic || !_variants.TryGetValue(regular.Id, out var v)) return regular;
        if (bold && italic && !v.BoldItalic.IsDefault)
        {
            fauxBold = fauxItalic = false;
            return v.BoldItalic;
        }
        if (bold && !v.Bold.IsDefault)
        {
            fauxBold = false;
            return v.Bold;
        }
        if (italic && !v.Italic.IsDefault)
        {
            fauxItalic = false;
            return v.Italic;
        }
        return regular;
    }

    /// <summary>The faux bold offset in pixels at <paramref name="size"/>.</summary>
    internal float BoldOffset(float size) => MathF.Max(1f, MathF.Round(size * FauxBoldStrength));

    internal bool TryColor(ReadOnlySpan<char> value, out Color color)
    {
        if (value.Length > 1 && value[0] == '#')
        {
            var hex = value[1..];
            if (!uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v))
            {
                color = default;
                return false;
            }
            switch (hex.Length)
            {
                case 3:
                    color = new Color((byte)((v >> 8 & 0xF) * 17), (byte)((v >> 4 & 0xF) * 17), (byte)((v & 0xF) * 17));
                    return true;
                case 6:
                    color = new Color((byte)(v >> 16), (byte)(v >> 8), (byte)v);
                    return true;
                case 8:
                    color = Color.FromRgba(v);
                    return true;
            }
            color = default;
            return false;
        }
        return _colorLookup.TryGetValue(value, out color);
    }

    /// <summary>Escapes <paramref name="text"/> so markup shows it literally: every <c>&lt;</c> becomes <c>&lt;&lt;</c>.</summary>
    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Contains('<') ? text.Replace("<", "<<") : text;
    }

    /// <summary>The text <paramref name="markup"/> shows, without tags (icons removed, <c>&lt;&lt;</c> as <c>&lt;</c>). Allocates.</summary>
    public string Strip(string markup)
    {
        ArgumentNullException.ThrowIfNull(markup);
        var sb = new StringBuilder(markup.Length);
        var r = new RichReader(this, markup, default, 20f, 1f, true);
        while (r.Next(out var t))
        {
            if (t.Kind == RichTokenKind.Newline) sb.Append('\n');
            else if (t.Kind == RichTokenKind.Glyph) sb.Append(new Rune(t.CodePoint).ToString());
        }
        return sb.ToString();
    }

    /// <summary>
    /// The size of <paramref name="markup"/> drawn in <paramref name="font"/> at line height <paramref name="size"/>
    /// pixels, wrapped at <paramref name="maxWidth"/> (infinite: only at newlines): the widest line by the sum of line
    /// heights. Allocation-free.
    /// </summary>
    public Vector2 Measure(Font font, string markup, float size, float maxWidth = float.PositiveInfinity)
    {
        ArgumentNullException.ThrowIfNull(markup);
        return RichLayout.Measure(this, Metrics(), markup, font, size, 1f, maxWidth);
    }

    internal IRichMetrics Metrics() =>
        _metrics ??= new FontGlyphMetrics(_fonts ?? throw new InvalidOperationException("This RichText has no fonts."), this);

    private static void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (var c in name)
            if (c is '<' or '>' or '=' || char.IsWhiteSpace(c))
                throw new ArgumentException($"'{name}' can't be used in markup: no '<', '>', '=' or whitespace.", nameof(name));
    }

    // ---------------------------------------------------------------- drawing (main thread, inside a draw pass)

    private const int Quads = 0x0007; // RL_QUADS

    /// <summary>Optional receiver of link rectangles while drawing (for UI hit testing).</summary>
    internal interface ILinkSink
    {
        void Add(Rect rect, int idStart, int idLength);
    }

    /// <summary>
    /// Draws markup with its block's top-left corner at <paramref name="origin"/>, lines aligned by
    /// <paramref name="align"/> (0 left, 1 center, 2 right) inside <paramref name="blockWidth"/> (0: the text's own
    /// width). <paramref name="alpha"/> fades everything.
    /// </summary>
    internal void Draw(string text, Font font, float size, float unitScale, Color color, Vector2 origin, float maxWidth,
        int align, float blockWidth, float alpha, ILinkSink? links, int visible = int.MaxValue)
    {
        var metrics = Metrics();
        var left = visible; // glyphs, icons and line breaks still to draw (UiText.MaxVisibleCharacters); the layout is the whole text's
        var r = new RichReader(this, text, color, size, unitScale, true);
        var y = origin.Y;
        while (RichLayout.NextLine(metrics, ref r, maxWidth, font, out var line))
        {
            var x = align switch
            {
                1 => origin.X + (blockWidth - line.Width) * 0.5f,
                2 => origin.X + blockWidth - line.Width,
                _ => origin.X,
            };
            x = MathF.Round(x);
            var lineTop = y;
            var bottom = MathF.Round(y + line.Height);
            var e = line.Start;
            var first = true;
            var linkStart = -1;
            var linkLength = 0;
            var linkX = 0f;
            while (e.Next(out var t) && t.Index < line.End)
            {
                if (left <= 0) break;
                left--;
                if (t.Kind == RichTokenKind.Newline) break;
                var style = t.Style;
                var drawFont = Resolve(font, style.Bold, style.Italic, out var fauxBold, out var fauxItalic);
                if (!first) x += metrics.Spacing(drawFont, style.Size);
                first = false;
                var width = RichLayout.Width(this, metrics, in t, font);
                var top = bottom - style.Size;
                var c = Fade(style.Color, alpha).ToRaylib();

                if (style.LinkStart != linkStart || style.LinkLength == 0)
                {
                    if (linkStart >= 0 && linkLength > 0) links?.Add(new Rect(linkX, lineTop, x - linkX, bottom - lineTop), linkStart, linkLength);
                    linkStart = style.LinkLength > 0 ? style.LinkStart : -1;
                    linkLength = style.LinkLength;
                    linkX = x;
                }

                if (t.Kind == RichTokenKind.Icon)
                {
                    if (t.Icon.Texture.IsValid && _textures != null)
                    {
                        var tex = _textures.Resolve(t.Icon.Texture.Id);
                        if (tex.Id != 0)
                        {
                            var src = t.Icon.Source.IsEmpty ? new Rect(0, 0, tex.Width, tex.Height) : t.Icon.Source;
                            var h = style.Size * (t.Icon.Scale > 0 ? t.Icon.Scale : 1f);
                            var tint = t.Icon.Tinted ? c : Fade(Color.White, alpha * (style.Color.A / 255f)).ToRaylib();
                            Raylib.DrawTexturePro(tex, new Rectangle(src.X, src.Y, src.Width, src.Height),
                                new Rectangle(x, bottom - h, width, h), Vector2.Zero, 0, tint);
                        }
                    }
                }
                else if (t.CodePoint != ' ' && t.CodePoint != '	')
                {
                    var native = _fonts!.Native(drawFont);
                    var skew = fauxItalic ? FauxItalicSkew : 0f;
                    DrawGlyph(native, t.CodePoint, new Vector2(x, top), style.Size, c, skew);
                    if (fauxBold) DrawGlyph(native, t.CodePoint, new Vector2(x + BoldOffset(style.Size), top), style.Size, c, skew);
                }
                if (style.LinkLength > 0 && UnderlineLinks)
                {
                    var thick = MathF.Max(1f, MathF.Round(style.Size / 16f));
                    var gap = e.PeekLinkContinues(line.End) ? metrics.Spacing(drawFont, style.Size) : 0f;
                    Raylib.DrawRectangleRec(new Rectangle(x, bottom - thick, width + gap, thick), c);
                }
                x += width;
            }
            if (linkStart >= 0 && linkLength > 0) links?.Add(new Rect(linkX, lineTop, x - linkX, bottom - lineTop), linkStart, linkLength);
            if (left <= 0) return;
            y += line.Height;
        }
    }

    private static Color Fade(Color c, float alpha) => alpha >= 1f ? c : c.WithAlpha((byte)MathF.Round(c.A * Math.Clamp(alpha, 0f, 1f)));

    /// <summary>Draws one glyph with its line box's top-left at <paramref name="position"/>, skewed for faux italic.</summary>
    internal static unsafe void DrawGlyph(RlFont font, int codePoint, Vector2 position, float size, RlColor color, float skew)
    {
        if (skew == 0f)
        {
            Raylib.DrawTextCodepoint(font, codePoint, position, size, color);
            return;
        }
        var i = Raylib.GetGlyphIndex(font, codePoint);
        var scale = size / font.BaseSize;
        float pad = font.GlyphPadding;
        var rec = font.Recs[i];
        var g = font.Glyphs[i];
        var dx = position.X + (g.OffsetX - pad) * scale;
        var dy = position.Y + (g.OffsetY - pad) * scale;
        var dw = (rec.Width + 2 * pad) * scale;
        var dh = (rec.Height + 2 * pad) * scale;
        float tw = font.Texture.Width, th = font.Texture.Height;
        if (tw <= 0 || th <= 0) return;
        var u0 = (rec.X - pad) / tw;
        var v0 = (rec.Y - pad) / th;
        var u1 = (rec.X + rec.Width + pad) / tw;
        var v1 = (rec.Y + rec.Height + pad) / th;
        // Shear around the line's bottom: a glyph's top moves right by skew times its height above the bottom.
        var bottom = position.Y + size;
        var topShift = (bottom - dy) * skew;
        var bottomShift = (bottom - (dy + dh)) * skew;
        Rlgl.CheckRenderBatchLimit(4);
        Rlgl.SetTexture(font.Texture.Id);
        Rlgl.Begin(Quads);
        Rlgl.Color4ub(color.R, color.G, color.B, color.A);
        Rlgl.Normal3f(0, 0, 1);
        Rlgl.TexCoord2f(u0, v0);
        Rlgl.Vertex2f(dx + topShift, dy);
        Rlgl.TexCoord2f(u0, v1);
        Rlgl.Vertex2f(dx + bottomShift, dy + dh);
        Rlgl.TexCoord2f(u1, v1);
        Rlgl.Vertex2f(dx + dw + bottomShift, dy + dh);
        Rlgl.TexCoord2f(u1, v0);
        Rlgl.Vertex2f(dx + dw + topShift, dy);
        Rlgl.End();
        Rlgl.SetTexture(0);
    }
}

/// <summary>Glyph metrics for rich text layout: a seam so wrapping and measuring are testable without a window.</summary>
internal interface IRichMetrics
{
    /// <summary>The advance of one code point at <paramref name="size"/> pixels, without letter spacing.</summary>
    float Advance(Font font, int codePoint, float size);

    /// <summary>Letter spacing between two items at <paramref name="size"/>.</summary>
    float Spacing(Font font, float size);

    /// <summary>Width over height of an icon; 1 when unknown.</summary>
    float IconAspect(in RichTextIcon icon);
}

/// <summary>Metrics from the loaded fonts, as raylib lays text out.</summary>
internal sealed unsafe class FontGlyphMetrics(Fonts fonts, RichText rich) : IRichMetrics
{
    private int _fontId = -1;
    private RlFont _native;

    public float Advance(Font font, int codePoint, float size)
    {
        if (font.Id != _fontId)
        {
            _native = fonts.Native(font);
            _fontId = font.Id;
        }
        var i = Raylib.GetGlyphIndex(_native, codePoint);
        var adv = _native.Glyphs[i].AdvanceX;
        return (adv != 0 ? adv : _native.Recs[i].Width) * (size / _native.BaseSize);
    }

    /// <summary>Forgets the cached native font (a font was reloaded or unloaded).</summary>
    public void Invalidate() => _fontId = -1;

    public float Spacing(Font font, float size) => Fonts.Spacing(font, size);

    public float IconAspect(in RichTextIcon icon)
    {
        _ = rich;
        var src = icon.Source;
        if (!src.IsEmpty) return src.Width / src.Height;
        var t = icon.Texture;
        return t.Width > 0 && t.Height > 0 ? (float)t.Width / t.Height : 1f;
    }
}

internal enum RichTokenKind : byte { Glyph, Icon, Newline }

internal enum RichTagKind : byte { None, Bold, Italic, Color, Size, Link }

/// <summary>The style in effect at a point of rich text.</summary>
internal struct RichStyle
{
    public Color Color;
    public float Size;     // pixels
    public bool Bold, Italic;
    public int LinkStart, LinkLength; // the link id in the source string; length 0: not a link
}

/// <summary>A visible item of rich text.</summary>
internal struct RichToken
{
    public RichTokenKind Kind;
    public int CodePoint;
    public int Index;      // source index of the item's first char
    public int Length;     // source chars of the item
    public RichStyle Style;
    public RichTextIcon Icon;
}

[InlineArray(RichReader.MaxDepth)]
internal struct RichStack
{
    private (RichTagKind Kind, RichStyle Saved) _first;
}

/// <summary>
/// Walks rich text item by item, applying tags as it goes. A value type: copying it snapshots the position and the
/// tag stack, which line layout uses to rewind. Allocation-free.
/// </summary>
internal struct RichReader
{
    public const int MaxDepth = 16;
    private const int MaxTagLength = 96;

    private readonly RichText _rich;
    private readonly string _s;
    private readonly bool _markup;
    private readonly float _unitScale;
    private readonly byte _baseAlpha;
    private int _pos;
    private int _depth;
    private RichStack _stack;

    public RichStyle Style;

    public RichReader(RichText rich, string text, Color color, float size, float unitScale, bool markup)
    {
        _rich = rich;
        _s = text;
        _markup = markup;
        _unitScale = unitScale > 0 ? unitScale : 1f;
        _baseAlpha = color.A;
        Style = new RichStyle { Color = color, Size = size };
    }

    public readonly int Position => _pos;

    public readonly RichText Rich => _rich;

    public readonly string Source => _s;

    /// <summary>Whether, after skipping tags, the next item is part of the same link as the current style (for continuous underlines).</summary>
    public readonly bool PeekLinkContinues(int lineEnd)
    {
        var copy = this;
        var link = Style.LinkStart;
        return copy.Next(out var t) && t.Index < lineEnd && t.Kind != RichTokenKind.Newline && t.Style.LinkLength > 0 && t.Style.LinkStart == link;
    }

    public bool Next(out RichToken token)
    {
        var s = _s;
        while (_pos < s.Length)
        {
            var c = s[_pos];
            if (c == '<' && _markup)
            {
                if (_pos + 1 < s.Length && s[_pos + 1] == '<')
                {
                    token = new RichToken { Kind = RichTokenKind.Glyph, CodePoint = '<', Index = _pos, Length = 2, Style = Style };
                    _pos += 2;
                    return true;
                }
                if (TryTag(out var end, out var icon, out var iconToken))
                {
                    var at = _pos;
                    _pos = end + 1;
                    if (icon)
                    {
                        token = iconToken;
                        token.Index = at;
                        token.Length = end + 1 - at;
                        return true;
                    }
                    continue;
                }
            }
            if (c == '\n')
            {
                token = new RichToken { Kind = RichTokenKind.Newline, CodePoint = '\n', Index = _pos, Length = 1, Style = Style };
                _pos++;
                return true;
            }
            var start = _pos;
            int cp = c;
            if (char.IsHighSurrogate(c) && _pos + 1 < s.Length && char.IsLowSurrogate(s[_pos + 1]))
            {
                cp = char.ConvertToUtf32(c, s[_pos + 1]);
                _pos += 2;
            }
            else _pos++;
            token = new RichToken { Kind = RichTokenKind.Glyph, CodePoint = cp, Index = start, Length = _pos - start, Style = Style };
            return true;
        }
        token = default;
        return false;
    }

    /// <summary>Parses a tag at <see cref="_pos"/> and applies it; false leaves the <c>&lt;</c> literal.</summary>
    private bool TryTag(out int end, out bool isIcon, out RichToken iconToken)
    {
        isIcon = false;
        iconToken = default;
        var s = _s;
        end = -1;
        var limit = Math.Min(s.Length, _pos + MaxTagLength);
        for (var i = _pos + 1; i < limit; i++)
        {
            var ch = s[i];
            if (ch == '>')
            {
                end = i;
                break;
            }
            if (ch is '<' or '\n') return false;
        }
        if (end < 0) return false;
        var body = s.AsSpan(_pos + 1, end - _pos - 1);
        if (body.Length == 0) return false;

        if (body[0] == '/')
        {
            var kind = body[1..] switch
            {
                "b" => RichTagKind.Bold,
                "i" => RichTagKind.Italic,
                "color" => RichTagKind.Color,
                "size" => RichTagKind.Size,
                "link" => RichTagKind.Link,
                _ => RichTagKind.None,
            };
            if (kind == RichTagKind.None) return false;
            for (var d = _depth - 1; d >= 0; d--)
            {
                if (_stack[d].Kind != kind) continue;
                Style = _stack[d].Saved;
                _depth = d;
                break;
            }
            return true;
        }

        if (body.SequenceEqual("b")) return Push(RichTagKind.Bold, Style with { Bold = true });
        if (body.SequenceEqual("i")) return Push(RichTagKind.Italic, Style with { Italic = true });
        var eq = body.IndexOf('=');
        if (eq <= 0) return false;
        var name = body[..eq];
        var value = body[(eq + 1)..];
        if (value.Length == 0) return false;
        switch (name)
        {
            case "color":
                if (!_rich.TryColor(value, out var color)) return false;
                color.A = (byte)(color.A * _baseAlpha / 255);
                return Push(RichTagKind.Color, Style with { Color = color });
            case "size":
                var percent = value[^1] == '%';
                if (!float.TryParse(percent ? value[..^1] : value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !(n > 0) || !float.IsFinite(n))
                    return false;
                return Push(RichTagKind.Size, Style with { Size = percent ? Style.Size * n / 100f : n * _unitScale });
            case "icon":
                isIcon = true;
                _rich.TryGetIcon(value, out var icon);
                iconToken = new RichToken { Kind = RichTokenKind.Icon, Style = Style, Icon = icon };
                return true;
            case "link":
                var linkStart = _pos + 1 + eq + 1;
                var linkColor = _rich.LinkColor;
                linkColor.A = (byte)(linkColor.A * _baseAlpha / 255);
                return Push(RichTagKind.Link, Style with { LinkStart = linkStart, LinkLength = value.Length, Color = linkColor });
            default:
                return false;
        }
    }

    private bool Push(RichTagKind kind, in RichStyle next)
    {
        if (_depth < MaxDepth)
        {
            _stack[_depth++] = (kind, Style);
            Style = next;
        }
        return true; // too deep: the tag is still consumed, just not applied
    }
}

/// <summary>A laid-out line of rich text: where it starts, where it ends, and its size.</summary>
internal struct RichLine
{
    public RichReader Start;
    public int End;       // source index: items at or after it belong to later lines
    public float Width;
    public float Height;
    public int Items;
}

/// <summary>Line breaking and measuring for rich text. Allocation-free.</summary>
internal static class RichLayout
{
    /// <summary>The width of one item.</summary>
    public static float Width(RichText rich, IRichMetrics m, in RichToken t, Font font)
    {
        var s = t.Style;
        if (t.Kind == RichTokenKind.Icon)
        {
            if (!t.Icon.Texture.IsValid && t.Icon.Source.IsEmpty) return 0f;
            var h = s.Size * (t.Icon.Scale > 0 ? t.Icon.Scale : 1f);
            return h * m.IconAspect(in t.Icon);
        }
        var f = rich.Resolve(font, s.Bold, s.Italic, out var fauxBold, out _);
        var w = m.Advance(f, t.CodePoint, s.Size);
        return fauxBold ? w + rich.BoldOffset(s.Size) : w;
    }

    /// <summary>
    /// The next line from <paramref name="r"/>: up to a newline, or the last space that keeps it within
    /// <paramref name="maxWidth"/> (a hard break inside a word that is too long on its own). False at the end. Empty
    /// text has no lines, and a trailing newline adds no empty line.
    /// </summary>
    public static bool NextLine(IRichMetrics m, ref RichReader r, float maxWidth, Font font, out RichLine line)
    {
        line = default;
        line.Start = r;
        var rich = r.Rich;
        float w = 0, h = 0;
        var n = 0;
        var hasSpace = false;
        int spaceIndex = 0, spaceItems = 0;
        float spaceWidth = 0, spaceHeight = 0;
        RichReader afterSpace = default;
        while (true)
        {
            var before = r;
            if (!r.Next(out var t))
            {
                if (n == 0) return false;
                line.End = int.MaxValue;
                break;
            }
            if (t.Kind == RichTokenKind.Newline)
            {
                line.End = t.Index;
                break;
            }
            var f = t.Kind == RichTokenKind.Glyph ? rich.Resolve(font, t.Style.Bold, t.Style.Italic, out _, out _) : font;
            var add = Width(rich, m, in t, font) + (n > 0 ? m.Spacing(f, t.Style.Size) : 0f);
            if (w + add > maxWidth && n > 0)
            {
                if (hasSpace)
                {
                    line.End = spaceIndex;
                    r = afterSpace;
                    w = spaceWidth;
                    h = spaceHeight;
                    n = spaceItems;
                }
                else
                {
                    line.End = t.Index;
                    if (t.Kind != RichTokenKind.Glyph || t.CodePoint != ' ') r = before; // an overflowing space is dropped
                }
                break;
            }
            if (t.Kind == RichTokenKind.Glyph && t.CodePoint == ' ')
            {
                hasSpace = true;
                spaceIndex = t.Index;
                spaceWidth = w;
                spaceHeight = h;
                spaceItems = n;
                afterSpace = r;
            }
            w += add;
            h = MathF.Max(h, t.Kind == RichTokenKind.Icon ? t.Style.Size * (t.Icon.Scale > 0 ? t.Icon.Scale : 1f) : t.Style.Size);
            n++;
        }
        line.Width = w;
        line.Height = h > 0 ? h : line.Start.Style.Size;
        line.Items = n;
        return true;
    }

    /// <summary>The widest line by the sum of line heights.</summary>
    public static Vector2 Measure(RichText rich, IRichMetrics m, string text, Font font, float size, float unitScale, float maxWidth)
    {
        if (text.Length == 0 || !(size > 0)) return Vector2.Zero;
        var r = new RichReader(rich, text, Color.White, size, unitScale, true);
        float w = 0, h = 0;
        while (NextLine(m, ref r, maxWidth, font, out var line))
        {
            w = MathF.Max(w, line.Width);
            h += line.Height;
        }
        return new Vector2(MathF.Ceiling(w), h);
    }
}
