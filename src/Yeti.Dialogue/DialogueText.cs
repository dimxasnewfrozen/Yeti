namespace Yeti.Dialogue;

/// <summary>
/// Helpers for showing dialogue text that may contain rich text markup (D-067), for a typewriter effect: count the
/// characters a reader sees and cut the text after some of them, keeping the tags intact.
/// </summary>
/// <remarks>
/// The tags recognized are the rich text ones: <c>&lt;b&gt;</c>, <c>&lt;i&gt;</c>, <c>&lt;color=…&gt;</c>, <c>&lt;size=…&gt;</c>,
/// <c>&lt;link=…&gt;</c> and their closing tags, which count as nothing, and <c>&lt;icon=…&gt;</c>, which counts as one
/// character. <c>&lt;&lt;</c> is one visible <c>&lt;</c>; any other <c>&lt;</c> is a visible character. A surrogate pair is one character.
/// </remarks>
public static class DialogueText
{
    /// <summary>How many characters <paramref name="markup"/> shows. Allocation-free.</summary>
    public static int VisibleLength(string? markup)
    {
        if (string.IsNullOrEmpty(markup)) return 0;
        var count = 0;
        for (var i = 0; i < markup.Length;)
            i = Step(markup, i, ref count);
        return count;
    }

    /// <summary>The index in <paramref name="markup"/> just after its first <paramref name="visible"/> visible characters (and any tags that follow them directly are left out). Allocation-free.</summary>
    public static int RevealIndex(string? markup, int visible)
    {
        if (string.IsNullOrEmpty(markup) || visible <= 0) return LeadingTags(markup);
        var count = 0;
        var i = 0;
        while (i < markup.Length && count < visible) i = Step(markup, i, ref count);
        // Only tags left (closing ones, usually): the whole text is visible.
        var rest = 0;
        for (var j = i; j < markup.Length && rest == 0;) j = Step(markup, j, ref rest);
        return rest == 0 ? markup.Length : i;
    }

    /// <summary>
    /// <paramref name="markup"/> cut after <paramref name="visible"/> visible characters, tags kept: the typewriter's text
    /// for that many characters. Returns <paramref name="markup"/> itself (no allocation) when all of it is visible.
    /// A tag opened before the cut and closed after it stays open; rich text closes it at the end.
    /// </summary>
    public static string Reveal(string? markup, int visible)
    {
        if (string.IsNullOrEmpty(markup)) return "";
        var end = RevealIndex(markup, visible);
        return end >= markup.Length ? markup : markup[..end];
    }

    private static int LeadingTags(string? markup)
    {
        if (string.IsNullOrEmpty(markup)) return 0;
        var i = 0;
        while (i < markup.Length && markup[i] == '<' && TagLength(markup, i, out var counts) is > 0 and var length && !counts) i += length;
        return i;
    }

    /// <summary>Moves past one visible character or one tag at <paramref name="i"/>, counting what's visible.</summary>
    private static int Step(string s, int i, ref int count)
    {
        var c = s[i];
        if (c == '<')
        {
            if (i + 1 < s.Length && s[i + 1] == '<')
            {
                count++;
                return i + 2;
            }
            var length = TagLength(s, i, out var visible);
            if (length > 0)
            {
                if (visible) count++;
                return i + length;
            }
        }
        count++;
        return char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? i + 2 : i + 1;
    }

    /// <summary>The length of a well-formed known tag at <paramref name="i"/> (which is a '&lt;'), or 0.</summary>
    private static int TagLength(string s, int i, out bool visible)
    {
        visible = false;
        var close = s.IndexOf('>', i + 1);
        if (close < 0) return 0;
        var inner = s.AsSpan(i + 1, close - i - 1);
        if (inner.IndexOf('<') >= 0) return 0;
        if (inner.Length > 1 && inner[0] == '/')
            return inner[1..] is "b" or "i" or "color" or "size" or "link" ? close - i + 1 : 0;
        if (inner is "b" or "i") return close - i + 1;
        var eq = inner.IndexOf('=');
        if (eq <= 0 || eq == inner.Length - 1) return 0;
        var name = inner[..eq];
        if (name is "icon")
        {
            visible = true;
            return close - i + 1;
        }
        return name is "color" or "size" or "link" ? close - i + 1 : 0;
    }
}
