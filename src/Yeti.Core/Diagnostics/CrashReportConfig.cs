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
    /// Whether the log ring is also mirrored into a memory-mapped file next to the session marker (default <c>true</c>),
    /// so the last lines survive a native crash, a kill or a driver reset and reach the next launch's
    /// <see cref="CrashKind.AbnormalExit"/> report. Without it the marker still detects the unclean exit, with no log.
    /// </summary>
    public bool PersistLogRing { get; init; } = true;

    /// <summary>
    /// The size of each line's slot in the persisted ring, in bytes (default 512, so 1000 lines take about 500 KB). Longer
    /// lines are cut; exceptions keep only their type name there (the in-memory ring keeps the full text). Clamped to 64–65535.
    /// </summary>
    public int PersistedLineBytes { get; init; } = 512;

    /// <summary>
    /// Whether each report is also summarised on stderr: one JSON line (<c>{"event":"yeti-crash",...}</c>) and the
    /// exception text, which container logs keep. <c>null</c> (the default) means on when the app runs on
    /// <see cref="HeadlessRunner"/> (dedicated servers and tools) and off otherwise.
    /// </summary>
    public bool? WriteToStdErr { get; init; }

    /// <summary>
    /// The dump written with each report (default <see cref="CrashDumpKind.Small"/>): <c>dump.dmp</c> through
    /// <c>MiniDumpWriteDump</c> on Windows, <c>core.&lt;pid&gt;</c> through the .NET runtime's own <c>createdump</c> on
    /// Linux. macOS writes none (the report says so). Dumps are written in-process for managed exceptions; native
    /// crashes are covered at the next launch (<see cref="CrashKind.AbnormalExit"/>) and, on servers, by the runtime's
    /// <c>DOTNET_DbgEnableMiniDump</c> variables that the generated Dockerfile sets.
    /// </summary>
    public CrashDumpKind Dump { get; init; } = CrashDumpKind.Small;

    /// <summary>
    /// How long a report waits for Linux's <c>createdump</c> before giving up on the dump (default 30 seconds). The
    /// report is written either way, with the reason when there is no dump.
    /// </summary>
    public TimeSpan DumpTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When crash reporting arms: <c>true</c> (the default) when <see cref="App.Run"/> starts the runner
    /// (<see cref="App.OnRun"/>). An app driven by a test through <see cref="App.Startup"/> and <see cref="App.Update"/>
    /// never arms, so tests don't install process-wide handlers or write files. <c>false</c> leaves it to the game,
    /// which calls <see cref="CrashReports.Arm"/> itself.
    /// </summary>
    public bool ArmOnRun { get; init; } = true;

    /// <summary>
    /// The upload hook: called with the <see cref="CrashReports"/> resource and each report in
    /// <see cref="CrashReports.Pending"/>, once, when crash reporting arms (at
    /// the next launch after a crash), on the thread that arms it, before <see cref="App.Startup"/>. <c>null</c> (the
    /// default) uploads nothing. Ask the player for consent if the game wants to, send the report folder
    /// (<see cref="CrashReport.Folder"/>) with the game's own client, then call <see cref="CrashReports.MarkHandled"/> or
    /// <see cref="CrashReports.Delete"/>. Start long uploads on another thread rather than blocking startup; both calls
    /// are thread-safe. Exceptions it throws are logged and ignored.
    /// </summary>
    public Action<CrashReports, CrashReport>? Upload { get; init; }
}

/// <summary>How much of the process a crash dump holds (<see cref="CrashReportConfig.Dump"/>).</summary>
public enum CrashDumpKind
{
    /// <summary>No dump; the report and the log are still written.</summary>
    None,

    /// <summary>
    /// Stacks, thread and module lists and the memory they point at: a few MB. Windows:
    /// <c>MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules | MiniDumpWithIndirectlyReferencedMemory</c>; Linux:
    /// <c>createdump --triage</c>.
    /// </summary>
    Small,

    /// <summary>
    /// Also the managed heap, so SOS can inspect objects: hundreds of MB. Windows adds
    /// <c>MiniDumpWithPrivateReadWriteMemory</c>; Linux: <c>createdump --withheap</c>.
    /// </summary>
    WithHeap,
}
