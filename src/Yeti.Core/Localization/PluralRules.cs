namespace Yeti.Localization;

/// <summary>A CLDR plural category: which form of a counted string to use.</summary>
public enum PluralCategory
{
    /// <summary>Zero (Arabic and a few others).</summary>
    Zero,

    /// <summary>One, singular.</summary>
    One,

    /// <summary>Two, the dual (Arabic, Slovenian and a few others).</summary>
    Two,

    /// <summary>Few (Slavic 2-4, Arabic 3-10).</summary>
    Few,

    /// <summary>Many (Slavic 5+, Arabic 11-99).</summary>
    Many,

    /// <summary>Everything else; every plural string should have this form.</summary>
    Other,
}

/// <summary>
/// Picks the <see cref="PluralCategory"/> of a count for a language: a documented subset of the CLDR plural rules.
/// </summary>
/// <remarks>
/// <para>Built in, by language (the part of the locale before <c>-</c>):</para>
/// <list type="bullet">
/// <item><b>No plural</b> (always <see cref="PluralCategory.Other"/>): ja, zh, ko, vi, th, id, ms, lo, my.</item>
/// <item><b>One for 0 and 1</b>, else other: fr, pt (Brazilian usage), hy, kab, ff.</item>
/// <item><b>East Slavic</b> (one / few / many, fractions other): ru, uk, be.</item>
/// <item><b>Polish</b> (one / few / many): pl.</item>
/// <item><b>Czech and Slovak</b> (one / few / other, fractions many): cs, sk.</item>
/// <item><b>Arabic</b> (zero / one / two / few / many / other): ar.</item>
/// <item><b>Everything else</b>, including English, German, Spanish, Italian, Dutch and the Nordic languages: one for
/// exactly 1, else other.</item>
/// </list>
/// <para>Fractions follow the simplified rule "a count with a fractional part is <see cref="PluralCategory.Other"/>",
/// except where noted. Add or replace a language with <see cref="Localizer.SetPluralRule"/>.</para>
/// </remarks>
public static class PluralRules
{
    /// <summary>The category of <paramref name="count"/> in <paramref name="locale"/> (a code such as <c>en</c> or <c>pt-BR</c>).</summary>
    public static PluralCategory Select(string locale, double count)
    {
        ArgumentNullException.ThrowIfNull(locale);
        return SelectLanguage(Language(locale), count);
    }

    /// <summary>The language part of a locale code, lower-case: <c>pt-BR</c> and <c>pt_BR</c> give <c>pt</c>.</summary>
    public static string Language(string locale)
    {
        ArgumentNullException.ThrowIfNull(locale);
        var cut = locale.IndexOfAny(['-', '_']);
        return (cut < 0 ? locale : locale[..cut]).ToLowerInvariant();
    }

    private static PluralCategory SelectLanguage(ReadOnlySpan<char> language, double count)
    {
        var n = Math.Abs(count);
        var integer = n == Math.Floor(n) && n < long.MaxValue;
        var i = integer ? (long)n : 0;
        switch (language)
        {
            case "ja" or "zh" or "ko" or "vi" or "th" or "id" or "ms" or "lo" or "my":
                return PluralCategory.Other;
            case "fr" or "pt" or "hy" or "kab" or "ff":
                return n < 2 ? PluralCategory.One : PluralCategory.Other;
            case "ru" or "uk" or "be":
                if (!integer) return PluralCategory.Other;
                if (i % 10 == 1 && i % 100 != 11) return PluralCategory.One;
                if (i % 10 is >= 2 and <= 4 && i % 100 is < 12 or > 14) return PluralCategory.Few;
                return PluralCategory.Many;
            case "pl":
                if (!integer) return PluralCategory.Other;
                if (i == 1) return PluralCategory.One;
                if (i % 10 is >= 2 and <= 4 && i % 100 is < 12 or > 14) return PluralCategory.Few;
                return PluralCategory.Many;
            case "cs" or "sk":
                if (!integer) return PluralCategory.Many;
                if (i == 1) return PluralCategory.One;
                if (i is >= 2 and <= 4) return PluralCategory.Few;
                return PluralCategory.Other;
            case "ar":
                if (!integer) return PluralCategory.Other;
                if (i == 0) return PluralCategory.Zero;
                if (i == 1) return PluralCategory.One;
                if (i == 2) return PluralCategory.Two;
                if (i % 100 is >= 3 and <= 10) return PluralCategory.Few;
                if (i % 100 is >= 11 and <= 99) return PluralCategory.Many;
                return PluralCategory.Other;
            default:
                return integer && i == 1 ? PluralCategory.One : PluralCategory.Other;
        }
    }
}
