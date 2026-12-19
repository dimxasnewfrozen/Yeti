using System.Globalization;
using Yeti.Graphics;

namespace Yeti.Samples;

/// <summary>
/// The samples' <c>--smoke-frames N</c> flag, for golden screenshots (tools/capture-goldens.ps1): runs exactly N frames
/// with a fixed frame time, saves the screenshot at the end of frame N and exits. Unlike <c>--smoke S</c>, which waits
/// S seconds of real time, two runs show the same simulation and animation state. Linked into each sample client.
/// </summary>
internal static class SmokeFrames
{
    public const string Flag = "--smoke-frames";

    /// <summary>The frame time used when <c>YETI_DEBUG_FIXED_DELTA</c> isn't already set: 1/60 s.</summary>
    public const string DefaultDelta = "0.016666666666666666";

    /// <summary>N from <c>--smoke-frames N</c>, or null without the flag.</summary>
    /// <exception cref="ArgumentException">The flag has no value, or it isn't a positive whole number.</exception>
    public static int? Parse(string[] args)
    {
        var at = Array.IndexOf(args, Flag);
        if (at < 0) return null;
        if (at + 1 >= args.Length || !int.TryParse(args[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var frames) || frames <= 0)
            throw new ArgumentException($"{Flag} takes a positive frame count, like 120.");
        return frames;
    }

    /// <summary>
    /// With <c>--smoke-frames N</c>: turns on the engine's fixed frame time (unless the environment already sets it), and
    /// adds a system that saves <paramref name="screenshot"/> at the end of frame N and exits. Without the flag, does
    /// nothing. True when the flag was given.
    /// </summary>
    public static bool Add(App app, string[] args, string screenshot)
    {
        if (Parse(args) is not { } frames) return false;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("YETI_DEBUG_FIXED_DELTA")))
            Environment.SetEnvironmentVariable("YETI_DEBUG_FIXED_DELTA", DefaultDelta);
        var window = app.Resources.Get<Window>();
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            if (app.Time.Frame < frames) return;
            window.Screenshot(screenshot); // end of this frame, UI and overlays included
            app.RequestExit();
        }));
        return true;
    }
}
