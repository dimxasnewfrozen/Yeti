using Microsoft.Extensions.Logging;

namespace Yeti;

/// <summary>Settings shared by all runners.</summary>
public sealed record AppConfig
{
    /// <summary>Application name, used for the window title and log category.</summary>
    public string Name { get; init; } = "Yeti App";

    /// <summary>Fixed simulation rate in Hz for <see cref="Phase.FixedUpdate"/>.</summary>
    public double FixedHz { get; init; } = 60;

    /// <summary>
    /// Maximum fixed steps per frame. Prevents the "spiral of death" when a frame is slow;
    /// leftover time is dropped.
    /// </summary>
    public int MaxFixedStepsPerFrame { get; init; } = 8;

    /// <summary>Largest frame delta accepted, in seconds (e.g. after a breakpoint or a hitch).</summary>
    public double MaxFrameDelta { get; init; } = 0.25;

    /// <summary>Loop rate of the headless runner in Hz.</summary>
    public double HeadlessTickHz { get; init; } = 60;

    /// <summary>Extra logging setup (filters, providers). A single-line console logger is always added.</summary>
    public Action<ILoggingBuilder>? ConfigureLogging { get; init; }

    /// <summary>
    /// The per-user folder for save games (in its <c>saves</c> subfolder) and settings (<c>settings.json</c>), see
    /// <see cref="Persistence.SaveGames"/>. <c>null</c> (the default) means
    /// <c>ApplicationData/&lt;sanitised Name&gt;</c>: <c>%APPDATA%</c> on Windows, <c>~/.config</c> on Linux. Set it for
    /// tests, dedicated servers and portable installs.
    /// </summary>
    public string? DataDirectory { get; init; }

    /// <summary>Asset loading: root directory, hot reload and loader concurrency (see <see cref="Assets.AssetServer"/>).</summary>
    public Assets.AssetConfig Assets { get; init; } = new();
}
