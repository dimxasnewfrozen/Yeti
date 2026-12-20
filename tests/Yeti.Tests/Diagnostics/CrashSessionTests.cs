using Microsoft.Extensions.Logging;
using Yeti.Diagnostics;
using Yeti.Testing;

namespace Yeti.Tests.Diagnostics;

/// <summary>CR3 (D-075): the session marker, the memory-mapped log ring, abnormal-exit reports and the stderr summary.</summary>
public sealed class CrashSessionTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private readonly CrashFolder _folder = new();

    public CrashSessionTests() => Directory.CreateDirectory(_folder.Path);

    public void Dispose() => _folder.Dispose();

    private TestApp Create(Func<CrashReportConfig, CrashReportConfig>? configure = null) =>
        TestApp.Create(new TestAppOptions
        {
            Name = "Session Test",
            Config = c => c with
            {
                CrashReports = (configure ?? (x => x))(new CrashReportConfig { Folder = _folder.Path, Dump = CrashDumpKind.None, WriteToStdErr = false }),
            },
        });

    private string[] Markers() => Directory.GetFiles(_folder.Path, "session-*");

    // ---------------------------------------------------------------- persisted ring

    [Fact]
    public void Persisted_ring_keeps_the_last_lines_after_its_writer_is_gone()
    {
        var path = Path.Combine(_folder.Path, "test.ring");
        using (var ring = PersistedLogRing.Create(path, 3, 128))
            for (var i = 1; i <= 5; i++)
                ring.Write(Noon.AddSeconds(i).UtcTicks, LogLevel.Information, "Game", "line " + i, i == 5 ? new TimeoutException() : null);
        Assert.Equal(
            ["12:00:03.000 info Game: line 3", "12:00:04.000 info Game: line 4", "12:00:05.000 info Game: line 5 [TimeoutException]"],
            PersistedLogRing.Read(path));
    }

    [Fact]
    public void Persisted_lines_are_cut_to_the_slot_without_splitting_a_character()
    {
        var path = Path.Combine(_folder.Path, "cut.ring");
        using (var ring = PersistedLogRing.Create(path, 2, 64))
            ring.Write(Noon.UtcTicks, LogLevel.Warning, "C", new string('é', 100), null);
        var line = Assert.Single(PersistedLogRing.Read(path));
        Assert.StartsWith("12:00:00.000 warn C: éé", line);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(line) <= 62);
        Assert.DoesNotContain('�', line);
    }

    [Fact]
    public void Reading_a_missing_or_foreign_ring_gives_nothing()
    {
        Assert.Empty(PersistedLogRing.Read(Path.Combine(_folder.Path, "missing.ring")));
        var junk = Path.Combine(_folder.Path, "junk.ring");
        File.WriteAllText(junk, "not a ring at all, just some text that is long enough");
        Assert.Empty(PersistedLogRing.Read(junk));
    }

    [Fact]
    public void Persisted_ring_write_allocates_nothing()
    {
        using var ring = PersistedLogRing.Create(Path.Combine(_folder.Path, "alloc.ring"), 8, 256);
        var exception = new InvalidOperationException();
        Action write = () => ring.Write(Noon.UtcTicks, LogLevel.Information, "Category", "a message", exception);
        write();
        Allocations.AssertNone(write);
    }

    // ---------------------------------------------------------------- session marker

    [Fact]
    public void An_unclean_previous_exit_becomes_an_abnormal_exit_report_with_its_log()
    {
        // A session that dies: its files stay, and nobody holds the marker any more.
        using (var first = Create())
        {
            var crash = first.Resources.Get<CrashReports>();
            first.App.Log.LogInformation("before arming");
            crash.Arm();
            first.App.Log.LogWarning("last words");
            Assert.NotNull(crash.SessionMarker);
            Assert.Equal(2, Markers().Length); // .lock and .ring
            crash.AbandonSession();
        }
        Assert.Equal(2, Markers().Length);

        using var next = Create();
        var reports = next.Resources.Get<CrashReports>();
        reports.Arm();
        var report = Assert.Single(reports.Pending);
        Assert.Equal(CrashKind.AbnormalExit, report.Kind);
        Assert.Equal("Session Test", report.App);
        Assert.Null(report.ExceptionType);
        Assert.Contains("without a clean exit", report.Reason);
        var log = File.ReadAllLines(report.LogFile);
        Assert.Contains(log, l => l.EndsWith("info Session Test: before arming", StringComparison.Ordinal)); // replayed into the mirror
        Assert.Contains(log, l => l.EndsWith("warn Session Test: last words", StringComparison.Ordinal));
        Assert.Single(Markers(), m => m.EndsWith(".lock", StringComparison.Ordinal)); // only the new session's
    }

    [Fact]
    public void A_live_session_is_not_mistaken_for_a_dead_one()
    {
        using var running = Create();
        running.Resources.Get<CrashReports>().Arm();
        using var second = Create();
        var crash = second.Resources.Get<CrashReports>();
        crash.Arm();
        Assert.Empty(crash.Pending);
        Assert.Equal(2, Markers().Count(m => m.EndsWith(".lock", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_clean_shutdown_removes_the_marker()
    {
        using (var test = Create())
        {
            test.Resources.Get<CrashReports>().Arm();
            Assert.NotEmpty(Markers());
        }
        Assert.Empty(Markers());
        using var next = Create();
        next.Resources.Get<CrashReports>().Arm();
        Assert.Empty(next.Resources.Get<CrashReports>().Pending);
    }

    [Fact]
    public void A_reported_crash_removes_the_marker_so_it_is_not_reported_twice()
    {
        using (var test = Create())
        {
            var crash = test.Resources.Get<CrashReports>();
            crash.Arm();
            Assert.NotNull(crash.ReportUnhandled(new InvalidOperationException("managed")));
            Assert.Empty(Markers());
            crash.AbandonSession(); // the process would end here
        }
        using var next = Create();
        var reports = next.Resources.Get<CrashReports>();
        reports.Arm();
        Assert.Equal(CrashKind.UnhandledException, Assert.Single(reports.Pending).Kind);
    }

    [Fact]
    public void Without_the_persisted_ring_the_marker_still_detects_the_exit()
    {
        using (var first = Create(c => c with { PersistLogRing = false }))
        {
            var crash = first.Resources.Get<CrashReports>();
            crash.Arm();
            Assert.Single(Markers());
            crash.AbandonSession();
        }
        using var next = Create();
        var reports = next.Resources.Get<CrashReports>();
        reports.Arm();
        Assert.Equal(CrashKind.AbnormalExit, Assert.Single(reports.Pending).Kind);
        Assert.Empty(File.ReadAllLines(reports.Pending[0].LogFile));
    }

    [Fact]
    public void An_exception_escaping_run_is_reported_when_the_runner_shuts_down()
    {
        var app = new App(new AppConfig
        {
            Name = "Escape",
            HeadlessTickHz = 1000,
            CrashReports = new CrashReportConfig { Folder = _folder.Path, Dump = CrashDumpKind.None, WriteToStdErr = false },
            ConfigureLogging = b => b.ClearProviders(),
        });
        app.AddSystem(Phase.FixedUpdate, new Boom());
        Assert.Throws<InvalidOperationException>(app.Run); // HeadlessRunner shuts down in its finally, then it escapes
        var crash = app.Resources.Get<CrashReports>();
        Assert.Empty(Markers());
        Assert.True(crash.IsArmed); // the game caught it: still armed until a normal process exit
        crash.Disarm();

        var folder = Assert.Single(Directory.GetDirectories(_folder.Path));
        var report = CrashReport.Load(folder)!;
        Assert.Equal(CrashKind.UnhandledException, report.Kind);
        Assert.Equal("the game loop ended with an exception", report.Reason);
        Assert.Equal(typeof(Boom).FullName, report.FailedSystem);
        Assert.Equal("FixedUpdate", report.Phase);
    }

    // ---------------------------------------------------------------- stderr

    [Fact]
    public void Stderr_summary_is_one_json_line_then_the_exception()
    {
        var report = new CrashReport(Path.Combine("crashes", "20261219-120000-42"))
        {
            Kind = CrashKind.UnhandledException,
            App = "Server",
            AppVersion = "1.0.0",
            ExceptionType = "System.InvalidOperationException",
            Message = "boom",
            ExceptionText = "System.InvalidOperationException: boom\n   at Game.Boom.OnUpdate()",
            Phase = "FixedUpdate",
            FailedSystem = "Game.Boom",
            Thread = "Main",
        };
        var lines = CrashReports.FormatStdErrSummary(report).Split(Environment.NewLine, 2);
        Assert.Equal(
            """{"event":"yeti-crash","kind":"unhandled-exception","app":"Server","version":"1.0.0","type":"System.InvalidOperationException","message":"boom","system":"Game.Boom","phase":"FixedUpdate","thread":"Main","report":"crashes/20261219-120000-42"}""".Replace("crashes/", "crashes" + Path.DirectorySeparatorChar.ToString().Replace("\\", "\\\\")),
            lines[0]);
        Assert.Equal(report.ExceptionText, lines[1]);
    }

    [Fact]
    public void Stderr_is_on_for_headless_runs_unless_set()
    {
        var headless = new App(new AppConfig { CrashReports = new CrashReportConfig { Folder = _folder.Path }, ConfigureLogging = b => b.ClearProviders() });
        Assert.True(headless.Resources.Get<CrashReports>().WritesToStdErr);
        headless.Runner = new OtherRunner();
        Assert.False(headless.Resources.Get<CrashReports>().WritesToStdErr);
        var forced = new App(new AppConfig { CrashReports = new CrashReportConfig { Folder = _folder.Path, WriteToStdErr = false }, ConfigureLogging = b => b.ClearProviders() });
        Assert.False(forced.Resources.Get<CrashReports>().WritesToStdErr);
    }

    private sealed class OtherRunner : IAppRunner
    {
        public void Run(App app) { }
    }
}
