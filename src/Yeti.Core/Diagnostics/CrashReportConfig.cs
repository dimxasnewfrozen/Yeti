namespace Yeti.Diagnostics;

/// <summary>
/// Settings for crash reporting (<see cref="CrashReportPlugin"/>, D-075), set through
/// <see cref="AppConfig.CrashReports"/>. Every value has a default; turn the whole feature off by leaving
/// <see cref="DefaultPlugins.CrashReports"/> out of <see cref="AppConfig.DefaultPlugins"/>.
/// </summary>
/// <remarks>
/// Reports are local files only. Nothing is uploaded unless the game does it, from <see cref="Upload"/> or
/// <see cref="CrashReports.Pending"/>.
/// </remarks>
public sealed record CrashReportConfig
{
    /// <summary>
    /// The folder that holds one subfolder per report. <c>null</c> (the default) means the <c>YETI_CRASH_DIR</c>
    /// environment variable when it is set (the generated server Dockerfile sets it to <c>/data/crashes</c>), else
    /// <c>&lt;DataDirectory&gt;/crashes</c>, where <c>DataDirectory</c> is <see cref="AppConfig.DataDirectory"/> or the
    /// default per-user folder. Reports are written with <see cref="File"/> directly, never through
    /// <see cref="AppConfig.SaveStorage"/>: a dying process must not go through a cloud storage backend.
    /// </summary>
    public string? Folder { get; init; }

    /// <summary>
    /// How many report folders are kept (default 10). When a new one is written, the oldest beyond this count are deleted,
    /// handled or not. 0 or less keeps every report.
    /// </summary>
    public int KeepReports { get; init; } = 10;

    /// <summary>
    /// How many recent log lines are kept in memory and written to each report's <c>log.txt</c> (default 1000). 0 turns
    /// the ring off.
    /// </summary>
    public int LogLines { get; init; } = 1000;

    /// <summary>
    /// When crash reporting arms: <c>true</c> (the default) when <see cref="App.Run"/> starts the runner
    /// (<see cref="App.OnRun"/>). An app driven by a test through <see cref="App.Startup"/> and <see cref="App.Update"/>
    /// never arms, so tests don't install process-wide handlers or write files. <c>false</c> leaves it to the game,
    /// which calls <see cref="CrashReports.Arm"/> itself.
    /// </summary>
    public bool ArmOnRun { get; init; } = true;

    /// <summary>
    /// The upload hook: called once for each report in <see cref="CrashReports.Pending"/> when crash reporting arms (at
    /// the next launch after a crash), on the thread that arms it, before <see cref="App.Startup"/>. <c>null</c> (the
    /// default) uploads nothing. Ask the player for consent if the game wants to, send the report folder
    /// (<see cref="CrashReport.Folder"/>) with the game's own client, then call <see cref="CrashReports.MarkHandled"/> or
    /// <see cref="CrashReports.Delete"/>. Start long uploads on another thread rather than blocking startup; both calls
    /// are thread-safe. Exceptions it throws are logged and ignored.
    /// </summary>
    public Action<CrashReport>? Upload { get; init; }
}
