using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yeti.Diagnostics;
using Yeti.Testing;

namespace Yeti.Tests.Diagnostics;

/// <summary>A clock that stands still, for deterministic report times and log lines.</summary>
internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A temporary folder deleted at the end of the test.</summary>
internal sealed class CrashFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "yeti-crash-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}

public sealed class Boom : GameSystem
{
    protected override void OnUpdate() => throw new InvalidOperationException("boom at frame " + App.Time.Frame);
}

/// <summary>CR1 (D-075): capture, which system threw, the log ring, report files, retention, pending reports and the upload hook.</summary>
public sealed class CrashReportTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private readonly CrashFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private TestApp Create(Func<CrashReportConfig, CrashReportConfig>? configure = null, Action<App>? setup = null) =>
        TestApp.Create(new TestAppOptions
        {
            Config = c => c with
            {
                CrashReports = (configure ?? (x => x))(new CrashReportConfig { Folder = _folder.Path, Dump = CrashDumpKind.None, WriteToStdErr = false }),
            },
        }, setup);

    // ---------------------------------------------------------------- log ring

    [Fact]
    public void Ring_keeps_the_last_lines_oldest_first_in_console_format()
    {
        var clock = new FixedClock(Noon);
        var ring = new LogRing(3, clock);
        for (var i = 1; i <= 5; i++)
        {
            clock.Now = Noon.AddMilliseconds(i * 10);
            ring.Add("Game", i == 5 ? LogLevel.Warning : LogLevel.Information, "line " + i, null);
        }
        Assert.Equal(5, ring.Written);
        Assert.Equal(
            ["12:00:00.030 info Game: line 3", "12:00:00.040 info Game: line 4", "12:00:00.050 warn Game: line 5"],
            ring.FormatLines());
    }

    [Fact]
    public void Ring_before_it_fills_and_with_no_capacity()
    {
        var ring = new LogRing(4, new FixedClock(Noon));
        ring.Add("A", LogLevel.Error, "one", null);
        Assert.Equal(["12:00:00.000 fail A: one"], ring.FormatLines());

        var none = new LogRing(0);
        none.Add("A", LogLevel.Error, "dropped", null);
        Assert.Empty(none.FormatLines());
        Assert.Equal(1, none.Written);
    }

    [Fact]
    public void Ring_lines_carry_the_exception_text()
    {
        var ring = new LogRing(2, new FixedClock(Noon));
        ring.Add("Net", LogLevel.Critical, "lost", new TimeoutException("no reply"));
        var line = Assert.Single(ring.FormatLines());
        Assert.StartsWith("12:00:00.000 crit Net: lost\nSystem.TimeoutException: no reply", line);
    }

    [Fact]
    public void Ring_add_allocates_nothing()
    {
        var ring = new LogRing(8);
        var exception = new InvalidOperationException();
        Action add = () => ring.Add("Category", LogLevel.Information, "message", exception);
        add();
        Allocations.AssertNone(add);
    }

    [Fact]
    public void The_app_log_reaches_the_ring_even_when_the_game_clears_providers()
    {
        using var test = Create();
        test.App.Log.LogInformation("hello {Who}", "ring");
        Assert.Contains(test.Resources.Get<CrashReports>().RecentLog(), l => l.EndsWith("info Yeti Test: hello ring", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- capture

    [Fact]
    public void A_throwing_system_is_named_in_the_report()
    {
        using var test = Create(setup: app => app.AddSystem(Phase.FixedUpdate, new Boom()));
        var crash = test.Resources.Get<CrashReports>();
        crash.AddContext("level", () => "1-2");
        crash.AddContext("skipped", () => null);
        crash.AddContext("broken", () => throw new InvalidOperationException());
        test.App.Log.LogWarning("before the crash");

        var thrown = Assert.Throws<InvalidOperationException>(() => test.Step());
        var report = crash.WriteReport(thrown, "caught in a test");

        Assert.NotNull(report);
        Assert.Equal(CrashKind.Reported, report.Kind);
        Assert.Equal(typeof(Boom).FullName, report.FailedSystem);
        Assert.Equal("FixedUpdate", report.Phase);
        Assert.True(report.MainThread);
        Assert.True(File.Exists(report.ReportFile));
        Assert.Contains("warn Yeti Test: before the crash", File.ReadAllText(report.LogFile));

        // What was written reads back the same.
        var loaded = CrashReport.Load(report.Folder)!;
        Assert.Equal(CrashKind.Reported, loaded.Kind);
        Assert.Equal("caught in a test", loaded.Reason);
        Assert.Equal(typeof(Boom).FullName, loaded.FailedSystem);
        Assert.Equal("FixedUpdate", loaded.Phase);
        Assert.Equal("System.InvalidOperationException", loaded.ExceptionType);
        Assert.Equal("boom at frame 1", loaded.Message);
        Assert.Contains(nameof(Boom), loaded.ExceptionText);
        Assert.Equal("Yeti Test", loaded.App);
        Assert.Equal("1-2", loaded.Context["level"]);
        Assert.False(loaded.Context.ContainsKey("skipped"));
        Assert.Equal("<InvalidOperationException>", loaded.Context["broken"]);
        Assert.Null(loaded.DumpFile);

        using var json = JsonDocument.Parse(File.ReadAllBytes(report.ReportFile));
        Assert.Equal(1, json.RootElement.GetProperty("frame").GetProperty("frame").GetInt64());
        Assert.Equal(Environment.ProcessorCount, json.RootElement.GetProperty("machine").GetProperty("cores").GetInt32());
    }

    [Fact]
    public void A_report_with_odd_values_loads_and_its_dump_stays_in_its_folder()
    {
        // M21 review: a non-string context value used to throw out of Arm (before the runner), so the game could not launch
        // until the crashes folder was deleted; and the dump path came straight from report.json.
        using var folder = new CrashFolder();
        var reportFolder = Path.Combine(folder.Path, "20261220-000000-1");
        Directory.CreateDirectory(reportFolder);
        File.WriteAllText(Path.Combine(reportFolder, "report.json"),
            """{"kind":"exception","context":{"build":42,"beta":true,"name":"x"},"dump":{"file":"../../../secret.bin"}}""");

        var report = CrashReport.Load(reportFolder);

        Assert.NotNull(report);
        Assert.Equal("42", report.Context["build"]);
        Assert.Equal("true", report.Context["beta"]);
        Assert.Equal("x", report.Context["name"]);
        Assert.Equal(Path.Combine(Path.GetFullPath(reportFolder), "secret.bin"), report.DumpFile);
    }

    [Fact]
    public void An_exception_that_did_not_come_from_a_system_names_none()
    {
        using var test = Create(setup: app => app.AddSystem(Phase.Update, new Boom()));
        var crash = test.Resources.Get<CrashReports>();
        Assert.Throws<InvalidOperationException>(() => test.Step());
        var report = crash.WriteReport(new FormatException("elsewhere"), "other")!;
        Assert.Null(report.FailedSystem);
        Assert.Null(report.Phase);
    }

    [Fact]
    public void A_wrapped_system_exception_still_names_the_system()
    {
        using var test = Create(setup: app => app.AddSystem(Phase.PostUpdate, new Boom()));
        var thrown = Assert.Throws<InvalidOperationException>(() => test.Step());
        var report = test.Resources.Get<CrashReports>().WriteReport(new AggregateException(new Exception("outer", thrown)), "wrapped")!;
        Assert.Equal(typeof(Boom).FullName, report.FailedSystem);
        Assert.Equal("PostUpdate", report.Phase);
    }

    [Fact]
    public void An_unhandled_exception_on_a_worker_thread_writes_one_report()
    {
        using var test = Create();
        var crash = test.Resources.Get<CrashReports>();
        CrashReport? seen = null;
        crash.Crashing += r => seen = r;
        CrashReport? first = null, second = null;
        var worker = new Thread(() =>
        {
            first = crash.ReportUnhandled(new InvalidDataException("worker failed"));
            second = crash.ReportUnhandled(new InvalidDataException("and again"));
        })
        { Name = "Loader" };
        worker.Start();
        worker.Join();

        Assert.NotNull(first);
        Assert.Null(second); // only the first unhandled exception is reported
        Assert.Same(first, seen);
        Assert.Equal(CrashKind.UnhandledException, first.Kind);
        Assert.Equal("Loader", first.Thread);
        Assert.False(first.MainThread);
        Assert.Null(first.FailedSystem);
    }

    [Fact]
    public void Report_json_is_deterministic()
    {
        var report = new CrashReport(Path.Combine("x", "20261219-120000-42"))
        {
            Kind = CrashKind.UnhandledException,
            Reason = "unhandled exception",
            Time = Noon.AddMilliseconds(5),
            App = "Game",
            AppVersion = "1.2.0",
            ExceptionType = "System.InvalidOperationException",
            Message = "boom",
            ExceptionText = "System.InvalidOperationException: boom",
            Phase = "FixedUpdate",
            FailedSystem = "Game.Boom",
            Thread = "Main",
            MainThread = true,
            DumpFile = Path.Combine("x", "20261219-120000-42", "dump.dmp"),
            Context = new Dictionary<string, string> { ["z"] = "last", ["a"] = "first" },
        };
        var info = new SystemInfo
        {
            YetiVersion = "0.21.0",
            DotNet = ".NET 10.0.0",
            Os = "TestOS 1",
            OsArchitecture = "X64",
            ProcessArchitecture = "X64",
            Cpu = "Test CPU",
            Cores = 8,
            MemoryBytes = 1024,
            ProcessId = 42,
            UptimeSeconds = 1.23456,
            WorkingSetBytes = 2048,
            Frame = 10,
            FixedTick = 9,
            Scenes = ["scenes/a.scene"],
        };
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
            CrashReport.WriteJson(json, report, info, "Small");
        const string expected = """
            {"format":1,"kind":"unhandled-exception","reason":"unhandled exception","time":"2026-12-19T12:00:00.005Z",
            "app":{"name":"Game","version":"1.2.0","yeti":"0.21.0","dotnet":".NET 10.0.0"},
            "os":{"description":"TestOS 1","architecture":"X64","processArchitecture":"X64"},
            "machine":{"cpu":"Test CPU","cores":8,"memoryBytes":1024},
            "process":{"pid":42,"uptimeSeconds":1.235,"workingSetBytes":2048},
            "frame":{"frame":10,"fixedTick":9,"scenes":["scenes/a.scene"]},
            "thread":{"name":"Main","main":true},"phase":"FixedUpdate","system":"Game.Boom",
            "exception":{"type":"System.InvalidOperationException","message":"boom","text":"System.InvalidOperationException: boom"},
            "dump":{"kind":"Small","file":"dump.dmp"},"context":{"a":"first","z":"last"}}
            """;
        Assert.Equal(expected.ReplaceLineEndings(""), Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public void Home_paths_are_shortened()
    {
        Assert.Equal(@"at ~\game\x.cs and ~/game/y.cs", Privacy.Shorten(@"at C:\Users\Ann\game\x.cs and C:/Users/Ann/game/y.cs", @"C:\Users\Ann"));
        Assert.Equal("/opt/game", Privacy.Shorten("/opt/game", "/home/ann"));
        Assert.Equal("~/.config/x", Privacy.Shorten("/home/ann/.config/x", "/home/ann"));
    }

    [Fact]
    public void A_reported_error_writes_a_small_dump_or_says_why_not()
    {
        using var test = Create(c => c with { Dump = CrashDumpKind.Small });
        var report = test.Resources.Get<CrashReports>().WriteReport(new InvalidOperationException("dump me"), "dump test")!;
        var loaded = CrashReport.Load(report.Folder)!;
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(loaded.DumpError);
            Assert.Equal(Path.Combine(report.Folder, "dump.dmp"), loaded.DumpFile);
            using var dump = File.OpenRead(loaded.DumpFile!);
            var signature = new byte[4];
            dump.ReadExactly(signature);
            Assert.Equal("MDMP"u8.ToArray(), signature); // a minidump header
        }
        else if (OperatingSystem.IsLinux())
        {
            // createdump may be refused by ptrace rules in a container; the report then says why.
            Assert.True(loaded.DumpFile != null ? File.Exists(loaded.DumpFile) : !string.IsNullOrEmpty(loaded.DumpError));
        }
        else
        {
            Assert.Null(loaded.DumpFile);
            Assert.NotNull(loaded.DumpError);
        }
    }

    [Fact]
    public void Dump_flags_match_the_design()
    {
        Assert.Equal(0x1060u, NativeMethods.MiniDumpType(CrashDumpKind.Small));
        Assert.Equal(0x1260u, NativeMethods.MiniDumpType(CrashDumpKind.WithHeap));
        Assert.Null(CrashDumps.Write(CrashDumpKind.None, _folder.Path, TimeSpan.FromSeconds(1), out var error));
        Assert.Null(error);
    }

    // ---------------------------------------------------------------- folders, retention, pending, upload

    [Fact]
    public void Report_folders_are_named_by_utc_time_and_pid_and_never_collide()
    {
        using var test = Create();
        var crash = test.Resources.Get<CrashReports>();
        Directory.CreateDirectory(crash.Folder);
        var a = crash.CreateReportFolder(Noon, 7);
        var b = crash.CreateReportFolder(Noon, 7);
        Assert.Equal("20261219-120000-7", Path.GetFileName(a));
        Assert.Equal("20261219-120000-7-2", Path.GetFileName(b));
        Assert.True(CrashReports.IsReportName("20261219-120000-7-2"));
        Assert.False(CrashReports.IsReportName("session-7.ring"));
    }

    [Fact]
    public void Retention_keeps_the_newest_reports()
    {
        using var test = Create(c => c with { KeepReports = 3 });
        var crash = test.Resources.Get<CrashReports>();
        for (var i = 1; i <= 5; i++) Directory.CreateDirectory(Path.Combine(crash.Folder, $"2026121{i}-120000-1"));
        Directory.CreateDirectory(Path.Combine(crash.Folder, "not-a-report"));
        crash.Prune();
        Assert.Equal(
            ["20261213-120000-1", "20261214-120000-1", "20261215-120000-1", "not-a-report"],
            Directory.GetDirectories(crash.Folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Pending_reports_reach_the_upload_hook_and_handled_ones_stay_out()
    {
        string[] ids;
        using (var first = Create())
        {
            var crash = first.Resources.Get<CrashReports>();
            ids = [crash.WriteReport(new InvalidOperationException("one"), "a")!.Id, crash.WriteReport(new InvalidOperationException("two"), "b")!.Id];
        }

        var uploaded = new List<CrashReport>();
        using (var second = Create(c => c with { Upload = (_, r) => uploaded.Add(r) }))
        {
            var crash = second.Resources.Get<CrashReports>();
            Assert.Empty(uploaded); // nothing until it arms
            Assert.Empty(crash.Pending);
            crash.Arm();
            crash.Arm(); // repeats are ignored
            Assert.True(crash.IsArmed);
            Assert.Equal(ids, uploaded.Select(r => r.Id));
            Assert.Equal(["one", "two"], crash.Pending.Select(r => r.Message));

            crash.MarkHandled(uploaded[0]);
            Assert.True(uploaded[0].IsHandled);
            Assert.Equal([ids[1]], crash.Pending.Select(r => r.Id));
        }

        using (var third = Create())
        {
            var crash = third.Resources.Get<CrashReports>();
            crash.Arm();
            var report = Assert.Single(crash.Pending);
            Assert.Equal(ids[1], report.Id);
            crash.Delete(report);
            Assert.Empty(crash.Pending);
            Assert.False(Directory.Exists(report.Folder));
            Assert.True(Directory.Exists(Path.Combine(crash.Folder, ids[0]))); // handled, kept until retention
        }
    }

    [Fact]
    public void A_failing_upload_hook_is_logged_and_ignored()
    {
        using (var first = Create())
            first.Resources.Get<CrashReports>().WriteReport(new InvalidOperationException("x"), "x");
        using var test = Create(c => c with { Upload = (_, _) => throw new InvalidOperationException("offline") });
        var crash = test.Resources.Get<CrashReports>();
        crash.Arm();
        Assert.Single(crash.Pending);
        Assert.Contains(test.Log.Entries, e => e.Message.Contains("upload hook failed", StringComparison.Ordinal));
    }

    [Fact]
    public void Delete_only_removes_report_folders_inside_the_crash_folder()
    {
        using var test = Create();
        var crash = test.Resources.Get<CrashReports>();
        using var other = new CrashFolder();
        var outside = Path.Combine(other.Path, "20261219-120000-1");
        Directory.CreateDirectory(outside);
        crash.Delete(new CrashReport(outside));
        Assert.True(Directory.Exists(outside));
    }

    // ---------------------------------------------------------------- arming and opting out

    [Fact]
    public void A_test_driven_app_never_arms_or_touches_the_disk()
    {
        using var test = Create();
        var crash = test.Resources.Get<CrashReports>();
        test.Step(3);
        Assert.False(crash.IsArmed);
        Assert.False(Directory.Exists(crash.Folder));
    }

    private sealed class ProbeRunner : IAppRunner
    {
        public bool ArmedWhileRunning;
        public void Run(App app)
        {
            app.Startup();
            ArmedWhileRunning = app.Resources.Get<CrashReports>().IsArmed;
            app.Update(0);
            app.Shutdown();
        }
    }

    [Fact]
    public void Run_arms_and_shutdown_disarms()
    {
        var runner = new ProbeRunner();
        var app = new App(new AppConfig { CrashReports = new CrashReportConfig { Folder = _folder.Path }, ConfigureLogging = b => b.ClearProviders() }) { Runner = runner };
        app.Run();
        Assert.True(runner.ArmedWhileRunning);
        Assert.False(app.Resources.Get<CrashReports>().IsArmed);
        Assert.True(Directory.Exists(_folder.Path));
    }

    [Fact]
    public void ArmOnRun_off_leaves_arming_to_the_game()
    {
        var runner = new ProbeRunner();
        var app = new App(new AppConfig { CrashReports = new CrashReportConfig { Folder = _folder.Path, ArmOnRun = false }, ConfigureLogging = b => b.ClearProviders() }) { Runner = runner };
        app.Run();
        Assert.False(runner.ArmedWhileRunning);
    }

    [Fact]
    public void Leaving_the_flag_out_removes_the_feature()
    {
        var app = new App(new AppConfig { DefaultPlugins = DefaultPlugins.All & ~DefaultPlugins.CrashReports, ConfigureLogging = b => b.ClearProviders() });
        Assert.False(app.HasPlugin<CrashReportPlugin>());
        Assert.False(app.Resources.Contains<CrashReports>());
    }

    [Fact]
    public void The_folder_comes_from_config_then_environment_then_data_directory()
    {
        var data = Path.Combine(_folder.Path, "data");
        // Test runs set YETI_CRASH_DIR (tests/Shared/TestEnvironment.cs), so the environment wins over the data directory
        // here; without it the data directory's crashes folder is the fallback.
        var environment = Environment.GetEnvironmentVariable("YETI_CRASH_DIR");
        var expected = string.IsNullOrEmpty(environment) ? Path.Combine(data, "crashes") : environment;
        Assert.Equal(Path.GetFullPath(expected), Path.GetFullPath(CrashReportPlugin.ResolveFolder(new AppConfig { DataDirectory = data })));
        Assert.Equal(Path.GetFullPath(_folder.Path), CrashReportPlugin.ResolveFolder(new AppConfig { DataDirectory = data, CrashReports = new CrashReportConfig { Folder = _folder.Path } }));
    }

    [Fact]
    public void Running_frames_with_crash_reports_allocates_nothing()
    {
        using var test = Create();
        Action step = () => test.App.Update(test.Time.FixedDelta);
        step();
        Allocations.AssertNone(step);
    }
}
