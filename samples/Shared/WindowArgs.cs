using System.Globalization;
using Yeti.Client;

namespace Yeti.Samples;

/// <summary>
/// The samples' <c>--window WxH</c> flag (e.g. <c>--window 1920x1080</c>): opens the window at exactly that many pixels,
/// so UI that scales with the screen (and editing it in the editor) can be tried at a scale other than 1. Linked into
/// each sample client.
/// </summary>
internal static class WindowArgs
{
    public const string Flag = "--window";

    /// <summary>
    /// <paramref name="config"/> with the size from <c>--window WxH</c>, if given: in physical pixels, so
    /// <see cref="WindowConfig.ScaleWithDpi"/> is turned off. Without the flag, <paramref name="config"/> as it is.
    /// </summary>
    /// <exception cref="ArgumentException">The flag has no value, or it isn't two positive whole numbers joined by x.</exception>
    public static WindowConfig Apply(WindowConfig config, string[] args)
    {
        var at = Array.IndexOf(args, Flag);
        if (at < 0) return config;
        if (at + 1 >= args.Length || !TryParse(args[at + 1], out var width, out var height))
            throw new ArgumentException($"{Flag} takes a size like 1920x1080.");
        return config with { Width = width, Height = height, ScaleWithDpi = false };
    }

    /// <summary>Parses <c>WxH</c> (also <c>W*H</c> or with a capital X): two positive whole numbers.</summary>
    public static bool TryParse(string text, out int width, out int height)
    {
        width = height = 0;
        var parts = text.Split('x', 'X', '*');
        return parts.Length == 2
               && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out width) && width > 0
               && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out height) && height > 0;
    }
}
