using System.Globalization;

namespace Wildwood.Client;

/// <summary>
/// The developer panel's command line (<c>--golden</c>, <c>--rt</c>, <c>--vrs</c>, <c>--meshlets</c>, <c>--frame-times</c>,
/// <c>--measure</c>, <c>--pan</c>, <c>--hour</c>, <c>--panel</c>). Pure, so the tests parse it without a window. A switch
/// that isn't given is null: the level's and the engine's own setting stays.
/// </summary>
internal sealed class DevOptions
{
    /// <summary>The frame a golden shot is taken at (4 s: the temporal history, the exposure and the acceleration structures have settled).</summary>
    public const int GoldenFrames = 240;

    /// <summary>The golden shots; each is a data file, <see cref="GoldenPath"/>.</summary>
    public static readonly string[] Goldens = ["path", "clearing", "night", "rain"];

    /// <summary><c>--hour H</c>: the time of day.</summary>
    public float? Hour;

    /// <summary><c>--golden NAME</c>: the fixed shot to save.</summary>
    public string? Golden;

    /// <summary><c>--rt on|off|LIST</c>: which effects are ray traced; null without the flag.</summary>
    public bool? RtShadows, RtOcclusion, RtReflections, RtGi;

    /// <summary><c>--vrs on|off</c> and <c>--meshlets on|off</c>.</summary>
    public bool? Vrs, Meshlets;

    /// <summary><c>--frame-times N</c>: log the median of N frame times and exit; 0 without the flag.</summary>
    public int FrameTimes;

    /// <summary><c>--measure F</c>: the feature to measure, then exit.</summary>
    public Feature? Measure;

    /// <summary><c>--pan R</c>: turn the camera at R radians per second of game time.</summary>
    public float Pan;

    /// <summary><c>--panel</c>: start with the panel open (F1 opens it otherwise).</summary>
    public bool Panel;

    /// <summary>
    /// Whether to make the meshlet buffers at load, so meshlets can be switched live. Only in a run started for the tools:
    /// it costs a player memory and load time for something that is off.
    /// </summary>
    public bool BuildMeshlets => Panel || Meshlets != null || Measure == Feature.Meshlets;

    /// <summary>The asset with a golden shot's camera and extras.</summary>
    public static string GoldenPath(string name) => $"goldens/{name}.prefab.json";

    /// <summary>Reads the flags.</summary>
    /// <exception cref="ArgumentException">A flag has no value or one it doesn't take.</exception>
    public static DevOptions Parse(string[] args)
    {
        string? After(string flag)
        {
            var i = Array.IndexOf(args, flag);
            if (i < 0) return null;
            return i + 1 < args.Length ? args[i + 1] : throw new ArgumentException($"{flag} needs a value.");
        }

        float? Number(string flag) => After(flag) is not { } text ? null
            : float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && float.IsFinite(v) ? v
            : throw new ArgumentException($"{flag} takes a number, not '{text}'.");

        bool? Switch(string flag) => After(flag) switch
        {
            null => null,
            "on" => true,
            "off" => false,
            var other => throw new ArgumentException($"{flag} takes on or off, not '{other}'."),
        };

        var options = new DevOptions
        {
            Hour = Number("--hour"), Vrs = Switch("--vrs"), Meshlets = Switch("--meshlets"), Pan = Number("--pan") ?? 0f, Panel = args.Contains("--panel"),
        };
        if (After("--golden") is { } golden)
            options.Golden = Array.Find(Goldens, g => g.Equals(golden, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"--golden takes one of {string.Join(", ", Goldens)}, not '{golden}'.");
        if (After("--measure") is { } feature) options.Measure = Features.Find(feature);
        if (After("--frame-times") is { } frames)
            options.FrameTimes = int.TryParse(frames, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n
                : throw new ArgumentException($"--frame-times takes a positive frame count, not '{frames}'.");
        if (After("--rt") is { } rt)
        {
            var list = rt.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in list)
                if (part is not ("on" or "off" or "shadow" or "shadows" or "ao" or "reflection" or "reflections" or "gi"))
                    throw new ArgumentException($"--rt takes on, off or a list of shadows, ao, reflections and gi, not '{part}'.");
            bool Has(params string[] names) => rt == "on" || list.Any(names.Contains);
            (options.RtShadows, options.RtOcclusion, options.RtReflections, options.RtGi) =
                (Has("shadow", "shadows"), Has("ao"), Has("reflection", "reflections"), Has("gi"));
        }
        return options;
    }
}
