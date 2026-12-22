using System.Text;

namespace Yeti.Animation;

/// <summary>
/// Clip and bone name lookup shared by the client's clips and bones and Core's <see cref="AnimationTiming"/>: exact
/// first, then ignoring case, then (M24 A8) a name cut to <see cref="AnimationTiming.MaxNameLength"/> as before M24
/// matches the first name it begins, so scenes, graphs and tables saved with cut names keep working.
/// </summary>
internal static class AnimationNames
{
    /// <summary>The index of <paramref name="name"/> in <paramref name="names"/>, or -1 (also for null or empty).</summary>
    public static int Find(IReadOnlyList<string> names, string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        for (var i = 0; i < names.Count; i++)
            if (string.Equals(names[i], name, StringComparison.Ordinal)) return i;
        for (var i = 0; i < names.Count; i++)
            if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        if (!WasCut(name)) return -1;
        for (var i = 0; i < names.Count; i++)
            if (names[i] is { } full && full.Length > name.Length && full.StartsWith(name, StringComparison.Ordinal)) return i;
        for (var i = 0; i < names.Count; i++)
            if (names[i] is { } full && full.Length > name.Length && full.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>
    /// Whether <paramref name="name"/> has the length the old cut left: 31 characters (Core's cut) or 31 UTF-8 bytes
    /// (raylib's 32-byte fields).
    /// </summary>
    public static bool WasCut(string name) =>
        name.Length == AnimationTiming.MaxNameLength || Encoding.UTF8.GetByteCount(name) == AnimationTiming.MaxNameLength;
}
