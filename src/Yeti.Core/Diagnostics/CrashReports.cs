using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yeti.Scenes;

namespace Yeti.Diagnostics;

/// <summary>
/// Crash reporting (D-075), a resource added by <see cref="CrashReportPlugin"/>. When an exception escapes on any
/// thread it writes a report folder under <see cref="Folder"/>: <c>report.json</c> (what threw, which system, the
/// machine), <c>log.txt</c> (the last <see cref="CrashReportConfig.LogLines"/> log lines) and a dump where the platform
/// allows. At the next launch the game finds unhandled reports in <see cref="Pending"/>, and may upload them
/// (<see cref="CrashReportConfig.Upload"/>). Nothing leaves the machine unless the game sends it.
/// </summary>
/// <remarks>
/// <para>
/// It arms (installs its handlers and looks for reports) when <see cref="App.Run"/> starts, or when the game calls
/// <see cref="Arm"/>; an app that a test drives with <see cref="App.Startup"/>/<see cref="App.Update"/> keeps only the
/// in-memory log ring. It disarms at <see cref="App.Shutdown"/>.
/// </para>
/// <para>
/// Native crashes, kills and power loss reach no managed handler. While armed it holds a session marker in
/// <see cref="Folder"/> and mirrors the log ring into a memory-mapped file next to it
/// (<see cref="CrashReportConfig.PersistLogRing"/>); a clean exit deletes both. A marker that no running process holds at
/// the next launch becomes a <see cref="CrashKind.AbnormalExit"/> report with the lines that survived.
/// </para>
/// <para>
/// Exceptions the engine already contains stay contained and write no report: asset loads that fail (their
/// <c>Failed</c> events) and scripts that throw (<c>DisableOnException</c>). An unobserved task exception is logged as a
/// warning (so it is in the next report's log) and doesn't end the process.
/// </para>
/// </remarks>
public sealed class CrashReports
{
    private const int MaxContextLength = 4096;

    private readonly App _app;
    private readonly LogRing _ring;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly Lock _lock = new();
    private readonly List<CrashReport> _pending = [];
    private readonly Dictionary<string, Func<string?>> _context = new(StringComparer.Ordinal);
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly UnhandledExceptionEventHandler _onUnhandled;
    private readonly EventHandler<UnobservedTaskExceptionEventArgs> _onUnobserved;
    private readonly EventHandler _onProcessExit;
    private int _mainThreadId = Environment.CurrentManagedThreadId;
    private int _crashing;
    private bool _armed;
    private CrashSession? _session;

    internal CrashReports(App app, CrashReportConfig config, string folder, LogRing ring, TimeProvider? clock = null)
    {
        _app = app;
        Config = config;
        Folder = folder;
        _ring = ring;
        _clock = clock ?? TimeProvider.System;
        _log = app.CreateLogger<CrashReports>();
        _onUnhandled = (_, e) =>
        {
            if (e.ExceptionObject is Exception exception) ReportUnhandled(exception);
        };
        _onUnobserved = (_, e) => _log.LogWarning(e.Exception, "A task's exception was never observed");
        _onProcessExit = (_, _) => Disarm(); // a normal process exit is a clean one
    }

    /// <summary>The settings it was created with (<see cref="AppConfig.CrashReports"/>).</summary>
    public CrashReportConfig Config { get; }

    /// <summary>The folder that holds the report folders (see <see cref="CrashReportConfig.Folder"/> for how it is chosen).</summary>
    public string Folder { get; }

    /// <summary>Whether the handlers are installed (from <see cref="Arm"/> until <see cref="App.Shutdown"/>).</summary>
    public bool IsArmed
    {
        get { lock (_lock) return _armed; }
    }

    /// <summary>
    /// Reports found when crash reporting armed that the game hasn't handled yet (no <see cref="MarkHandled"/>), oldest
    /// first. Empty until <see cref="Arm"/>. A snapshot: it allocates, so read it at startup, not per frame.
    /// </summary>
    public IReadOnlyList<CrashReport> Pending
    {
        get { lock (_lock) return _pending.ToArray(); }
    }

    /// <summary>
    /// Raised in-process right after a report is written, on the thread that crashed, before the process ends. Best
    /// effort: keep it short (flush a save, write a line), and don't touch the GPU or wait on other threads. Exceptions
    /// it throws are ignored.
    /// </summary>
    public event Action<CrashReport>? Crashing;

    /// <summary>
    /// Installs the handlers for unhandled and unobserved exceptions, makes <see cref="Folder"/>, loads
    /// <see cref="Pending"/>, deletes the oldest reports beyond <see cref="CrashReportConfig.KeepReports"/> and calls the
    /// <see cref="CrashReportConfig.Upload"/> hook for each pending report. Called by <see cref="App.Run"/> unless
    /// <see cref="CrashReportConfig.ArmOnRun"/> is off; repeats are ignored. Call it on the app's main thread.
    /// </summary>
    public void Arm()
    {
        lock (_lock)
        {
            if (_armed) return;
            _armed = true;
        }
        _mainThreadId = Environment.CurrentManagedThreadId;
        _ = SystemInfo.Machine; // read now (registry, /proc), so the crash handler reads nothing
        try
        {
            Directory.CreateDirectory(Folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log.LogWarning("Crash reports can't be written to {Folder}: {Error}", Privacy.Shorten(Folder), e.Message);
        }
        ReportStaleSessions();
        StartSession();
        LoadPending();
        Prune();
        AppDomain.CurrentDomain.UnhandledException += _onUnhandled;
        TaskScheduler.UnobservedTaskException += _onUnobserved;
        AppDomain.CurrentDomain.ProcessExit += _onProcessExit;
        _app.OnShutdown(_ => OnAppShutdown());

        if (Config.Upload is not { } upload) return;
        foreach (var report in Pending)
        {
            try
            {
                upload(this, report);
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "The crash report upload hook failed for {Report}", report.Id);
            }
        }
    }

    /// <summary>
    /// Marks a report as handled (uploaded, or declined by the player): a <c>handled</c> file in its folder keeps it out of
    /// <see cref="Pending"/> from now on. The folder stays until retention deletes it. Thread-safe.
    /// </summary>
    public void MarkHandled(CrashReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        try
        {
            File.WriteAllBytes(Path.Combine(report.Folder, CrashReport.HandledFileName), []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Couldn't mark crash report {Report} handled: {Error}", report.Id, e.Message);
        }
        Forget(report);
    }

    /// <summary>Deletes a report's folder and removes it from <see cref="Pending"/>. Only folders inside <see cref="Folder"/> are deleted. Thread-safe.</summary>
    public void Delete(CrashReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        Forget(report);
        if (!IsReportFolder(report.Folder)) return;
        try
        {
            Directory.Delete(report.Folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Couldn't delete crash report {Report}: {Error}", report.Id, e.Message);
        }
    }

    /// <summary>
    /// Adds a value to every report's <c>context</c> (a breadcrumb: the level, a build id, the game mode), replacing one
    /// with the same key. <paramref name="value"/> runs while the report is written, possibly on a crashing worker
    /// thread: return a cached string, don't compute or lock. A <c>null</c> result leaves the key out. The game decides
    /// what goes here, so keep personal data out of it.
    /// </summary>
    public void AddContext(string key, Func<string?> value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock) _context[key] = value;
    }

    /// <summary>Removes a value added with <see cref="AddContext"/>; false if there was none.</summary>
    public bool RemoveContext(string key)
    {
        lock (_lock) return _context.Remove(key);
    }

    /// <summary>The recent log lines the next report would hold, oldest first (e.g. for an in-game bug report). Allocates.</summary>
    public string[] RecentLog() => _ring.FormatLines();

    /// <summary>
    /// Writes a report now, for an error the game caught but can't recover from (kind <see cref="CrashKind.Reported"/>),
    /// with a dump if <see cref="CrashReportConfig.Dump"/> asks for one. The process carries on. It works before
    /// <see cref="Arm"/> too. Returns the report, or <c>null</c> if it couldn't be written (the reason goes to stderr).
    /// </summary>
    /// <param name="exception">The error.</param>
    /// <param name="reason">A short reason for the report.</param>
    public CrashReport? WriteReport(Exception exception, string reason)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return Write(CrashKind.Reported, string.IsNullOrEmpty(reason) ? "reported" : reason, exception);
    }

    /// <summary>The <see cref="AppDomain.UnhandledException"/> handler: the first unhandled exception writes a report.</summary>
    internal CrashReport? ReportUnhandled(Exception exception, string reason = "unhandled exception")
    {
        // Only the first: a second thread failing meanwhile, or the same exception seen by both the unhandled-exception
        // event and the shutdown in the runner's finally (their order differs between the main and other threads).
        if (Interlocked.Exchange(ref _crashing, 1) != 0) return null;
        var report = Write(CrashKind.UnhandledException, reason, exception);
        // The report covers this exit, so the next launch mustn't add an abnormal-exit one. Without a report, the marker
        // stays and the next launch reports what the mapped log kept.
        if (report != null) EndSession();
        return report;
    }

    /// <summary>Whether reports are summarised on stderr (<see cref="CrashReportConfig.WriteToStdErr"/>).</summary>
    internal bool WritesToStdErr => Config.WriteToStdErr ?? _app.Runner is HeadlessRunner;

    /// <summary>
    /// Whether the session of process <paramref name="processId"/>, started no earlier than <paramref name="since"/>,
    /// ended without a clean exit: its marker is still in <see cref="Folder"/> with nobody holding it (a native crash, a
    /// kill, a hang the player ended, power loss), or it wrote a crash report (a managed crash). Read before
    /// <see cref="Arm"/> turns stale markers into reports, and after it too. The seam for the client's backend
    /// crash-loop guard (D-075 SR3/CR3); a launch that crashed with crash reporting armed is caught either way.
    /// </summary>
    internal bool SessionEndedUncleanly(int processId, DateTimeOffset since)
    {
        foreach (var stale in CrashSession.FindStale(Folder))
            if (stale.ProcessId == processId) return true;
        string[] folders;
        try
        {
            folders = Directory.Exists(Folder) ? Directory.GetDirectories(Folder) : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        var floor = since.UtcDateTime.AddSeconds(-1); // folder names keep whole seconds
        foreach (var folder in folders)
        {
            // yyyyMMdd-HHmmss-<pid>, with -2, -3... when the name was taken.
            var parts = Path.GetFileName(folder).Split('-');
            if (parts.Length < 3 || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid != processId) continue;
            if (DateTime.TryParseExact(parts[0] + parts[1], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) && time >= floor)
                return true;
        }
        return false;
    }

    /// <summary>The live session marker's path, while armed (tests).</summary>
    internal string? SessionMarker => _session?.LockPath;

    private void StartSession()
    {
        try
        {
            var ringLines = Config.PersistLogRing ? _ring.Capacity : 0;
            var session = CrashSession.Start(Folder, _app.Config.Name, SystemInfo.VersionOf(System.Reflection.Assembly.GetEntryAssembly()),
                _clock.GetUtcNow(), ringLines, Config.PersistedLineBytes);
            _session = session;
            if (session.Ring is { } persisted) _ring.AttachMirror(persisted.Write);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log.LogWarning("No session marker in {Folder}, so native crashes won't be reported: {Error}", Privacy.Shorten(Folder), e.Message);
        }
    }

    /// <summary>Closes the session's files without deleting them and disarms, as a process that dies would (tests).</summary>
    internal void AbandonSession()
    {
        var session = Interlocked.Exchange(ref _session, null);
        _ring.DetachMirror();
        session?.Dispose();
        Disarm();
    }

    private void EndSession()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session == null) return;
        _ring.DetachMirror();
        session.End();
    }

    /// <summary>Turns markers left by sessions that died without a report into <see cref="CrashKind.AbnormalExit"/> reports.</summary>
    private void ReportStaleSessions()
    {
        foreach (var stale in CrashSession.FindStale(Folder))
        {
            try
            {
                var now = _clock.GetUtcNow();
                var folder = CreateReportFolder(now, stale.ProcessId);
                var report = new CrashReport(folder)
                {
                    Kind = CrashKind.AbnormalExit,
                    Reason = "the session that started at " + stale.Started + " ended without a clean exit or a report: "
                        + "a native crash, the process was killed, or power was lost",
                    Time = now,
                    App = stale.App,
                    AppVersion = stale.Version,
                    Context = new Dictionary<string, string> { ["sessionStarted"] = stale.Started },
                };
                var info = SystemInfo.Machine with { ProcessId = stale.ProcessId };
                WriteFiles(report, info, PersistedLogRing.Read(stale.RingPath), dumpKind: null);
                if (WritesToStdErr) TryStdErr(FormatStdErrSummary(report));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("Couldn't report the unclean exit of session {Marker}: {Error}", Path.GetFileName(stale.LockPath), e.Message);
                continue;
            }
            CrashSession.TryDelete(stale.RingPath);
            CrashSession.TryDelete(stale.LockPath);
        }
    }

    /// <summary>
    /// The stderr summary: one JSON line a log pipeline can match (<c>"event":"yeti-crash"</c>), then the exception text.
    /// </summary>
    internal static string FormatStdErrSummary(CrashReport report)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("event", "yeti-crash");
            json.WriteString("kind", CrashReport.KindName(report.Kind));
            json.WriteString("app", report.App);
            json.WriteString("version", report.AppVersion);
            if (report.ExceptionType != null) json.WriteString("type", report.ExceptionType);
            if (report.Message != null) json.WriteString("message", report.Message);
            if (report.FailedSystem != null) json.WriteString("system", report.FailedSystem);
            if (report.Phase != null) json.WriteString("phase", report.Phase);
            if (report.Thread != null) json.WriteString("thread", report.Thread);
            json.WriteString("report", Privacy.Shorten(report.Folder));
            json.WriteEndObject();
        }
        var line = Encoding.UTF8.GetString(stream.ToArray());
        return report.ExceptionText != null ? line + Environment.NewLine + report.ExceptionText : line;
    }

    /// <summary>
    /// A shutdown is a clean exit, unless an exception is escaping <see cref="App.Run"/>: the runner's <c>finally</c>
    /// shuts the app down before the runtime raises <see cref="AppDomain.UnhandledException"/>, so the report is written
    /// here, while the frame, the failing system and the log are still known. If the game catches that exception after
    /// all, the process carries on armed and a normal exit disarms it.
    /// </summary>
    private void OnAppShutdown()
    {
        if (_app.RunException is { } exception)
        {
            ReportUnhandled(exception, "the game loop ended with an exception");
            return;
        }
        Disarm();
    }

    internal void Disarm()
    {
        lock (_lock)
        {
            if (!_armed) return;
            _armed = false;
        }
        AppDomain.CurrentDomain.UnhandledException -= _onUnhandled;
        TaskScheduler.UnobservedTaskException -= _onUnobserved;
        AppDomain.CurrentDomain.ProcessExit -= _onProcessExit;
        EndSession(); // a clean exit
    }

    private CrashReport? Write(CrashKind kind, string reason, Exception exception)
    {
        try
        {
            var now = _clock.GetUtcNow();
            var folder = CreateReportFolder(now, Environment.ProcessId);
            var fault = FindFault(exception);
            var thread = Thread.CurrentThread;
            var dump = CrashDumps.Write(Config.Dump, folder, Config.DumpTimeout, out var dumpError);
            var report = new CrashReport(folder)
            {
                Kind = kind,
                Reason = reason,
                Time = now,
                App = _app.Config.Name,
                AppVersion = SystemInfo.VersionOf(System.Reflection.Assembly.GetEntryAssembly()),
                ExceptionType = exception.GetType().FullName,
                Message = Privacy.Shorten(exception.Message),
                ExceptionText = Privacy.Shorten(exception.ToString()),
                Phase = fault?.Phase.ToString(),
                FailedSystem = fault?.System,
                Thread = thread.Name,
                MainThread = thread.ManagedThreadId == _mainThreadId,
                DumpFile = dump,
                DumpError = dumpError,
                Context = ReadContext(),
            };
            WriteFiles(report, CurrentInfo(), _ring.FormatLines(), Config.Dump == CrashDumpKind.None ? null : Config.Dump.ToString());
            Prune();
            if (WritesToStdErr) TryStdErr(FormatStdErrSummary(report));
            try
            {
                _log.LogCritical("Crash report written to {Folder}", Privacy.Shorten(folder));
                Crashing?.Invoke(report);
            }
            catch (Exception)
            {
                // Best effort: a failing handler must not stop the report from being returned.
            }
            return report;
        }
        catch (Exception e)
        {
            TryStdErr($"Yeti: couldn't write a crash report to {Privacy.Shorten(Folder)}: {e.Message}");
            return null;
        }
    }

    /// <summary>Writes <c>log.txt</c>, then <c>report.json</c> last, so a report file means a complete report.</summary>
    internal static void WriteFiles(CrashReport report, SystemInfo info, string[] logLines, string? dumpKind)
    {
        File.WriteAllLines(report.LogFile, logLines, new UTF8Encoding(false));
        using var stream = new FileStream(report.ReportFile, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        CrashReport.WriteJson(json, report, info, dumpKind);
    }

    /// <summary>A new folder <c>yyyyMMdd-HHmmss-&lt;pid&gt;</c> (UTC), with <c>-2</c>, <c>-3</c>... if it exists.</summary>
    internal string CreateReportFolder(DateTimeOffset time, int processId)
    {
        var name = time.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + processId.ToString(CultureInfo.InvariantCulture);
        var folder = Path.Combine(Folder, name);
        for (var n = 2; Directory.Exists(folder); n++)
            folder = Path.Combine(Folder, name + "-" + n.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>The system that threw, if <paramref name="exception"/> (or one it wraps) escaped a system.</summary>
    private SystemFault? FindFault(Exception exception)
    {
        if (_app.LastSystemFault is not { } fault) return null;
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (ReferenceEquals(e, fault.Exception)) return fault;
            if (e is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions)
                    if (ReferenceEquals(inner, fault.Exception)) return fault;
        }
        return null;
    }

    private Dictionary<string, string> ReadContext()
    {
        KeyValuePair<string, Func<string?>>[] entries;
        lock (_lock) entries = [.. _context];
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, read) in entries)
        {
            string? value;
            try
            {
                value = read();
            }
            catch (Exception e)
            {
                value = "<" + e.GetType().Name + ">";
            }
            if (value == null) continue;
            if (value.Length > MaxContextLength) value = value[..MaxContextLength];
            values[key] = Privacy.Shorten(value);
        }
        return values;
    }

    /// <summary>The machine facts plus this moment's process and frame state.</summary>
    internal SystemInfo CurrentInfo()
    {
        string[] scenes = [];
        try
        {
            if (_app.Resources.TryGet<SceneManager>(out var manager)) scenes = manager.LoadedPaths();
        }
        catch (Exception)
        {
            // Best effort: another thread may be changing the list.
        }
        return SystemInfo.Machine with
        {
            UptimeSeconds = Stopwatch.GetElapsedTime(_started).TotalSeconds,
            WorkingSetBytes = Environment.WorkingSet,
            Frame = _app.Time.Frame,
            FixedTick = _app.Time.FixedTick,
            Scenes = scenes,
        };
    }

    private void LoadPending()
    {
        var found = new List<CrashReport>();
        foreach (var folder in ReportFolders())
            if (CrashReport.Load(folder) is { IsHandled: false } report)
                found.Add(report);
        lock (_lock)
        {
            _pending.Clear();
            _pending.AddRange(found);
        }
    }

    /// <summary>Deletes the oldest report folders beyond <see cref="CrashReportConfig.KeepReports"/>.</summary>
    internal void Prune()
    {
        if (Config.KeepReports <= 0) return;
        var folders = ReportFolders();
        for (var i = 0; i < folders.Count - Config.KeepReports; i++)
        {
            try
            {
                Directory.Delete(folders[i], recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            lock (_lock) _pending.RemoveAll(r => PathsEqual(r.Folder, folders[i]));
        }
    }

    /// <summary>The report folders in <see cref="Folder"/>, oldest first (their names start with the UTC time).</summary>
    private List<string> ReportFolders()
    {
        var folders = new List<string>();
        try
        {
            if (!Directory.Exists(Folder)) return folders;
            foreach (var folder in Directory.EnumerateDirectories(Folder))
                if (IsReportName(Path.GetFileName(folder)))
                    folders.Add(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return folders;
        }
        folders.Sort(StringComparer.Ordinal);
        return folders;
    }

    /// <summary><c>yyyyMMdd-HHmmss-&lt;pid&gt;</c>, optionally <c>-n</c>.</summary>
    internal static bool IsReportName(string name)
    {
        if (name.Length < 17 || name[8] != '-' || name[15] != '-') return false;
        for (var i = 0; i < name.Length; i++)
            if (i != 8 && i != 15 && !char.IsAsciiDigit(name[i]) && name[i] != '-')
                return false;
        return true;
    }

    private bool IsReportFolder(string folder)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(folder));
        return parent != null && PathsEqual(parent, Path.GetFullPath(Folder)) && IsReportName(Path.GetFileName(folder));
    }

    private void Forget(CrashReport report)
    {
        lock (_lock) _pending.RemoveAll(r => PathsEqual(r.Folder, report.Folder));
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void TryStdErr(string text)
    {
        try
        {
            Console.Error.WriteLine(text);
        }
        catch (Exception)
        {
            // Nothing left to tell.
        }
    }
}
