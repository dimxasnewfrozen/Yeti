using System.Globalization;
using Yeti.Backend.Sdl3;
using Yeti.Client;

namespace Yeti.Samples;

/// <summary>
/// The samples' window flags, linked into each sample client:
/// <list type="bullet">
///   <item><c>--window WxH</c> (e.g. <c>--window 1920x1080</c>): opens the window at exactly that many pixels, so UI that
///   scales with the screen (and editing it in the editor) can be tried at a scale other than 1.</item>
///   <item><c>--backend raylib|sdl3</c> (M20, D-074): the client backend. raylib (OpenGL 3.3) is the default; sdl3 is
///   SDL3 with SDL_gpu on Vulkan (<see cref="Sdl3Backend.Create"/>).</item>
/// </list>
/// </summary>
internal static class WindowArgs
{
    public const string Flag = "--window";

    /// <summary>The backend flag: <c>--backend raylib</c> or <c>--backend sdl3</c>.</summary>
    public const string BackendFlag = "--backend";

    /// <summary>
    /// <paramref name="config"/> with the size from <c>--window WxH</c>, if given (in physical pixels, so
    /// <see cref="WindowConfig.ScaleWithDpi"/> is turned off), and the backend from <c>--backend</c>, if given. Without
    /// the flags, <paramref name="config"/> as it is.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A flag has no value, the size isn't two positive whole numbers joined by x, or the backend isn't raylib or sdl3.
    /// </exception>
    public static WindowConfig Apply(WindowConfig config, string[] args)
    {
        if (ParseBackend(args) is { } backend)
            config = config with { Backend = backend == "sdl3" ? Sdl3Backend.Create() : null }; // null: raylib, the default
        var at = Array.IndexOf(args, Flag);
        if (at < 0) return config;
        if (at + 1 >= args.Length || !TryParse(args[at + 1], out var width, out var height))
            throw new ArgumentException($"{Flag} takes a size like 1920x1080.");
        return config with { Width = width, Height = height, ScaleWithDpi = false };
    }

    /// <summary>The backend named by <c>--backend</c> (lower case: <c>raylib</c> or <c>sdl3</c>), or null without the flag.</summary>
    /// <exception cref="ArgumentException">The flag has no value, or names another backend.</exception>
    public static string? ParseBackend(string[] args)
    {
        var at = Array.IndexOf(args, BackendFlag);
        if (at < 0) return null;
        var name = at + 1 < args.Length ? args[at + 1].ToLowerInvariant() : "";
        return name is "raylib" or "sdl3" ? name : throw new ArgumentException($"{BackendFlag} takes raylib or sdl3.");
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
