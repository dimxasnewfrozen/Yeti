using System.Collections.Concurrent;
using System.Text;

namespace Yeti.Editor;

/// <summary>Code names as people read them: "Ambient intensity" for <c>AmbientIntensity</c>. Made once per name.</summary>
internal static class FieldNames
{
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    /// <summary>Abbreviations written as words in code (<c>EntityId</c>, <c>LodBias</c>).</summary>
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "ai", "ao", "cpu", "dof", "fov", "fps", "gi", "gpu", "hdr", "hud", "ibl", "id", "ik", "json", "lod", "msaa", "npc", "pbr", "rgb", "rgba", "ssao", "ssr",
        "taa", "ui", "url", "uv", "vfx",
    };

    /// <summary>
    /// The words of a code name: the first capitalised, the rest in lower case, acronyms and single letters as they are
    /// ("Use HDR", "Offset X", "Is 2D", "Uniform 0"). A leading underscore or <c>m_</c> is left out.
    /// </summary>
    public static string Readable(string name) => Cache.GetOrAdd(name, static n => Make(n));

    /// <summary>Whether <paramref name="search"/> is part of the name as written in code or as shown.</summary>
    public static bool Matches(string name, string search) =>
        name.Contains(search, StringComparison.OrdinalIgnoreCase) || Readable(name).Contains(search, StringComparison.OrdinalIgnoreCase);

    private static string Make(string name)
    {
        var s = name.StartsWith("m_", StringComparison.Ordinal) ? name.AsSpan(2) : name.AsSpan();
        var text = new StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length;)
        {
            if (!char.IsLetterOrDigit(s[i]))
            {
                i++;
                continue;
            }
            var end = WordEnd(s, i);
            var word = s[i..end];
            if (text.Length > 0) text.Append(' ');
            Append(text, word, first: text.Length == 0);
            i = end;
        }
        return text.Length > 0 ? text.ToString() : name;
    }

    /// <summary>Where the word starting at <paramref name="i"/> ends.</summary>
    private static int WordEnd(ReadOnlySpan<char> s, int i)
    {
        var end = i + 1;
        if (char.IsDigit(s[i]))
        {
            while (end < s.Length && char.IsDigit(s[end])) end++;
            if (end < s.Length && s[end] == 'D' && (end + 1 == s.Length || !char.IsLower(s[end + 1]))) end++; // 2D, 3D
            return end;
        }
        if (char.IsUpper(s[i]))
        {
            while (end < s.Length && char.IsUpper(s[end])) end++;
            if (end - i > 1)
            {
                // An acronym: it ends before the capital that starts the next word, unless what follows is a plural s (UVs).
                if (end == s.Length || !char.IsLower(s[end])) return end;
                if (s[end] == 's' && (end + 1 == s.Length || !char.IsLower(s[end + 1]))) return end + 1;
                return end - 1;
            }
        }
        while (end < s.Length && char.IsLower(s[end])) end++;
        return end;
    }

    private static void Append(StringBuilder text, ReadOnlySpan<char> word, bool first)
    {
        var letters = word;
        while (letters.Length > 0 && char.IsDigit(letters[0])) letters = letters[1..];
        if (letters.Length == 0 || IsAcronym(word))
        {
            text.Append(word);
            return;
        }
        var lower = word.ToString().ToLowerInvariant();
        var stem = lower.EndsWith('s') && !Abbreviations.Contains(lower) ? lower[..^1] : lower;
        if (Abbreviations.Contains(stem)) text.Append(stem.ToUpperInvariant()).Append(lower.AsSpan(stem.Length)); // Ids: IDs
        else if (first) text.Append(char.ToUpperInvariant(lower[0])).Append(lower.AsSpan(1));
        else text.Append(lower);
    }

    /// <summary>All capitals (HDR, UVs, 2D), or one capital letter on its own (X).</summary>
    private static bool IsAcronym(ReadOnlySpan<char> word)
    {
        var letters = word.Length > 2 && word[^1] == 's' && char.IsUpper(word[^2]) ? word[..^1] : word;
        foreach (var c in letters)
            if (char.IsLower(c)) return false;
        return true;
    }
}
