using System.Globalization;
using System.Text;

namespace Yeti.Graphics;

/// <summary>An inclusive range of Unicode codepoints, for choosing which glyphs a font rasterizes (<see cref="FontOptions.Glyphs"/>).</summary>
/// <param name="First">The first codepoint, 0..0x10FFFF.</param>
/// <param name="Last">The last codepoint, at least <paramref name="First"/>.</param>
public readonly record struct CodepointRange(int First, int Last)
{
    /// <summary>A range holding one codepoint.</summary>
    public static CodepointRange Single(int codepoint) => new(codepoint, codepoint);

    /// <summary>How many codepoints the range holds.</summary>
    public int Count => Last - First + 1;

    /// <summary>Whether <paramref name="codepoint"/> is in the range.</summary>
    public bool Contains(int codepoint) => codepoint >= First && codepoint <= Last;

    /// <summary>Whether the range is well formed: 0 &lt;= <see cref="First"/> &lt;= <see cref="Last"/> &lt;= 0x10FFFF.</summary>
    public bool IsValid => First >= 0 && Last >= First && Last <= 0x10FFFF;
}

/// <summary>
/// Common Unicode blocks for <see cref="FontOptions.Glyphs"/>. Combine them (e.g. <c>[UnicodeRanges.Ascii,
/// UnicodeRanges.Latin1, UnicodeRanges.Cyrillic]</c>), add your own <see cref="CodepointRange"/>s, or take exactly the
/// characters of some text with <see cref="FromText"/>.
/// </summary>
public static class UnicodeRanges
{
    /// <summary>Printable ASCII, U+0020..U+007E: the default glyph set.</summary>
    public static CodepointRange Ascii { get; } = new(0x20, 0x7E);

    /// <summary>Latin-1 Supplement, U+00A0..U+00FF: Western European accents (é, ñ, ü, ß), ©, °, £, ¿.</summary>
    public static CodepointRange Latin1 { get; } = new(0xA0, 0xFF);

    /// <summary>Latin Extended-A, U+0100..U+017F: Central and Eastern European letters (ł, č, ő, ş).</summary>
    public static CodepointRange LatinExtendedA { get; } = new(0x100, 0x17F);

    /// <summary>Latin Extended-B, U+0180..U+024F: more Latin letters (Romanian ș ț, African and Pinyin forms).</summary>
    public static CodepointRange LatinExtendedB { get; } = new(0x180, 0x24F);

    /// <summary>Greek and Coptic, U+0370..U+03FF.</summary>
    public static CodepointRange Greek { get; } = new(0x370, 0x3FF);

    /// <summary>Cyrillic, U+0400..U+04FF: Russian, Ukrainian, Bulgarian, Serbian and others.</summary>
    public static CodepointRange Cyrillic { get; } = new(0x400, 0x4FF);

    /// <summary>General Punctuation, U+2000..U+206F: typographic quotes, dashes, ellipsis, bullets.</summary>
    public static CodepointRange Punctuation { get; } = new(0x2000, 0x206F);

    /// <summary>Currency Symbols, U+20A0..U+20CF: €, ₽, ₹ and others.</summary>
    public static CodepointRange Currency { get; } = new(0x20A0, 0x20CF);

    /// <summary>Hiragana, U+3040..U+309F.</summary>
    public static CodepointRange Hiragana { get; } = new(0x3040, 0x309F);

    /// <summary>Katakana, U+30A0..U+30FF.</summary>
    public static CodepointRange Katakana { get; } = new(0x30A0, 0x30FF);

    /// <summary>
    /// Exactly the codepoints used in <paramref name="text"/> (merged into ranges, sorted), for scripts with too many
    /// characters to bake whole, such as CJK: pass all the strings the game shows in that font. Control characters are
    /// left out. Add <see cref="Ascii"/> too if the text is mixed with numbers or other ASCII.
    /// </summary>
    public static CodepointRange[] FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var set = new SortedSet<int>();
        foreach (var rune in text.EnumerateRunes())
            if (!Rune.IsControl(rune)) set.Add(rune.Value);
        var ranges = new List<CodepointRange>();
        foreach (var cp in set)
        {
            if (ranges.Count > 0 && ranges[^1].Last == cp - 1) ranges[^1] = ranges[^1] with { Last = cp };
            else ranges.Add(CodepointRange.Single(cp));
        }
        return ranges.ToArray();
    }

    /// <summary>
    /// Exactly the codepoints a set of localization string tables needs: every string and plural form, with inline
    /// markup tags removed (when <paramref name="markup"/> is true), plus <see cref="Ascii"/> for numbers, placeholders
    /// and the game's own text. Use it per locale to keep a CJK font's atlas small:
    /// <c>fonts.Load("fonts/cjk.ttf", new FontOptions { Glyphs = UnicodeRanges.FromStringTables([jaTable]) })</c>.
    /// </summary>
    public static CodepointRange[] FromStringTables(IEnumerable<Localization.StringTable> tables, bool markup = true)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var sb = new StringBuilder();
        for (var c = (char)Ascii.First; c <= Ascii.Last; c++) sb.Append(c);
        var rich = markup ? RichText.Headless() : null;
        foreach (var table in tables)
            foreach (var text in table.AllText())
                sb.Append(rich != null ? rich.Strip(text) : text).Append(' ');
        return FromText(sb.ToString());
    }

    /// <summary>The names used in font asset paths (<c>glyphs=ascii,latin1</c>), in key order.</summary>
    internal static readonly (string Name, CodepointRange Range)[] Named =
    [
        ("ascii", Ascii), ("latin1", Latin1), ("latin-ext-a", LatinExtendedA), ("latin-ext-b", LatinExtendedB),
        ("greek", Greek), ("cyrillic", Cyrillic), ("punctuation", Punctuation), ("currency", Currency),
        ("hiragana", Hiragana), ("katakana", Katakana),
    ];
}

/// <summary>
/// How <see cref="Fonts.Load(string, FontOptions)"/> rasterizes a font: pixel size, which glyphs, and the texture
/// filter. <c>new FontOptions()</c> is today's default: 32 px, printable ASCII, bilinear.
/// </summary>
/// <remarks>
/// <para>The options are part of the font's asset path, so scenes save them: <c>ui.ttf?size=48&amp;glyphs=ascii,latin1,0400-04FF&amp;filter=point</c>.
/// That key syntax also works anywhere a font path is accepted (a scene file, <see cref="Fonts.Load(string, int)"/>):
/// <c>size=N</c>; <c>glyphs=</c> a comma-separated list of range names (<c>ascii</c>, <c>latin1</c>, <c>latin-ext-a</c>,
/// <c>latin-ext-b</c>, <c>greek</c>, <c>cyrillic</c>, <c>punctuation</c>, <c>currency</c>, <c>hiragana</c>,
/// <c>katakana</c>), hex codepoints (<c>20AC</c>) and hex ranges (<c>0400-04FF</c>); <c>filter=point</c> or
/// <c>bilinear</c>.</para>
/// <para>Text drawing decodes UTF-8/UTF-16 into codepoints and draws one glyph per codepoint, left to right. Right-to-left
/// scripts, bidirectional text and shaping (Arabic joining, Indic clusters, ligatures, combining marks positioned per
/// font) are out of scope.</para>
/// </remarks>
public sealed record FontOptions
{
    /// <summary>The default pixel size, 32.</summary>
    public const int DefaultSize = 32;

    /// <summary>The pixel size the glyphs are rasterized at; text is sharpest drawn at this size. Defaults to 32.</summary>
    public int Size { get; init; } = DefaultSize;

    /// <summary>
    /// The codepoints to rasterize. Null or empty means <see cref="UnicodeRanges.Ascii"/> only (the default). The list
    /// replaces the default, so include <see cref="UnicodeRanges.Ascii"/> when you add other scripts.
    /// </summary>
    public IReadOnlyList<CodepointRange>? Glyphs { get; init; }

    /// <summary>How the glyph atlas is sampled: <see cref="TextureFilter.Bilinear"/> (the default) scales smoothly;
    /// <see cref="TextureFilter.Point"/> keeps pixel fonts crisp at whole multiples of <see cref="Size"/>.</summary>
    public TextureFilter Filter { get; init; } = TextureFilter.Bilinear;
}

/// <summary>Parses and writes font asset paths: <c>file?size=N&amp;glyphs=...&amp;filter=...</c>.</summary>
internal readonly record struct FontKey(string File, int Size, CodepointRange[] Glyphs, TextureFilter Filter)
{
    private static readonly CodepointRange[] DefaultGlyphs = [UnicodeRanges.Ascii];

    /// <summary>Parses a font path; a path without a query uses the defaults.</summary>
    /// <exception cref="ArgumentException">An option is malformed or unknown.</exception>
    public static FontKey Parse(string path)
    {
        var q = path.LastIndexOf('?');
        if (q < 0) return new FontKey(path, FontOptions.DefaultSize, DefaultGlyphs, TextureFilter.Bilinear);
        var file = path[..q];
        var size = FontOptions.DefaultSize;
        var glyphs = DefaultGlyphs;
        var filter = TextureFilter.Bilinear;
        foreach (var part in path[(q + 1)..].Split('&'))
        {
            var eq = part.IndexOf('=');
            var name = eq < 0 ? part : part[..eq];
            var value = eq < 0 ? "" : part[(eq + 1)..];
            switch (name)
            {
                case "size":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size) || size <= 0)
                        throw new ArgumentException($"Invalid font size in '{path}'.", nameof(path));
                    break;
                case "glyphs":
                    glyphs = ParseGlyphs(value, path);
                    break;
                case "filter":
                    filter = value switch
                    {
                        "point" => TextureFilter.Point,
                        "bilinear" => TextureFilter.Bilinear,
                        _ => throw new ArgumentException($"Invalid font filter '{value}' in '{path}'; expected point or bilinear.", nameof(path)),
                    };
                    break;
                default:
                    throw new ArgumentException($"Unknown font option '{name}' in '{path}'; expected size, glyphs or filter.", nameof(path));
            }
        }
        return new FontKey(file, size, glyphs, filter);
    }

    private static CodepointRange[] ParseGlyphs(string value, string path)
    {
        var list = new List<CodepointRange>();
        foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var named = Array.FindIndex(UnicodeRanges.Named, n => n.Name == token);
            if (named >= 0)
            {
                list.Add(UnicodeRanges.Named[named].Range);
                continue;
            }
            var dash = token.IndexOf('-');
            var first = dash < 0 ? token : token[..dash];
            var last = dash < 0 ? token : token[(dash + 1)..];
            if (!int.TryParse(first, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var a)
                || !int.TryParse(last, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)
                || !new CodepointRange(a, b).IsValid)
                throw new ArgumentException($"Invalid glyph range '{token}' in '{path}'; expected a range name, a hex codepoint or FIRST-LAST.", nameof(path));
            list.Add(new CodepointRange(a, b));
        }
        if (list.Count == 0) throw new ArgumentException($"Empty glyph list in '{path}'.", nameof(path));
        return list.ToArray();
    }

    /// <summary>The canonical path for a file with options: default options are left out of the query.</summary>
    /// <exception cref="ArgumentException">A glyph range is invalid.</exception>
    public static string Join(string file, FontOptions options)
    {
        var sb = new StringBuilder();
        void Sep() => sb.Append(sb.Length == 0 ? '?' : '&');
        if (options.Size != FontOptions.DefaultSize)
        {
            Sep();
            sb.Append("size=").Append(options.Size.ToString(CultureInfo.InvariantCulture));
        }
        var glyphs = options.Glyphs;
        if (glyphs is { Count: > 0 } && !(glyphs.Count == 1 && glyphs[0] == UnicodeRanges.Ascii))
        {
            Sep();
            sb.Append("glyphs=");
            for (var i = 0; i < glyphs.Count; i++)
            {
                var r = glyphs[i];
                if (!r.IsValid) throw new ArgumentException($"Invalid glyph range {r.First:X}-{r.Last:X}.", nameof(options));
                if (i > 0) sb.Append(',');
                var named = Array.FindIndex(UnicodeRanges.Named, n => n.Range == r);
                if (named >= 0) sb.Append(UnicodeRanges.Named[named].Name);
                else if (r.First == r.Last) sb.Append(r.First.ToString("X4", CultureInfo.InvariantCulture));
                else sb.Append(r.First.ToString("X4", CultureInfo.InvariantCulture)).Append('-').Append(r.Last.ToString("X4", CultureInfo.InvariantCulture));
            }
        }
        if (options.Filter != TextureFilter.Bilinear)
        {
            Sep();
            sb.Append("filter=point");
        }
        return file + sb;
    }

    /// <summary>The sorted, distinct codepoints of <paramref name="ranges"/>.</summary>
    public static int[] Codepoints(CodepointRange[] ranges)
    {
        var set = new SortedSet<int>();
        foreach (var r in ranges)
            for (var cp = r.First; cp <= r.Last; cp++)
                if (cp is < 0xD800 or > 0xDFFF) set.Add(cp); // surrogates aren't characters
        var result = new int[set.Count];
        set.CopyTo(result);
        return result;
    }
}
