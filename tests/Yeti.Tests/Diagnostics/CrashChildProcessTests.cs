using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Yeti.Diagnostics;

namespace Yeti.Tests.Diagnostics;

/// <summary>
/// A real crash in a child process (CR2/CR3, D-075). The parent test starts this test executable again, filtered to
/// <see cref="Child"/>, which crashes on purpose; the parent then checks the files it left. Opt-in, because it ends a
/// process on purpose and writes dumps: set <c>YETI_CRASH_TESTS=1</c>.
/// </summary>
public sealed class CrashChildProcessTests
{
    private const string ChildFolderVariable = "YETI_CRASH_CHILD";
    private const string ChildModeVariable = "YETI_CRASH_CHILD_MODE";

    private static bool Enabled => Environment.GetEnvironmentVariable("YETI_CRASH_TESTS") == "1";

    /// <summary>The child: does nothing unless the parent set <see cref="ChildFolderVariable"/>.</summary>
    [Fact]
    public void Child()
    {
        var folder = Environment.GetEnvironmentVariable(ChildFolderVariable);
        Assert.SkipWhen(string.IsNullOrEmpty(folder), "Runs only as the child process of the crash tests (YETI_CRASH_TESTS=1).");
        var mode = Environment.GetEnvironmentVariable(ChildModeVariable);
        var app = new App(new AppConfig
        {
            Name = "Crash Child",
            HeadlessTickHz = 1000,
            CrashReports = new CrashReportConfig { Folder = folder },
        });
        app.AddSystem(Phase.FixedUpdate, mode == "native" ? new FailFast() : new Boom());
        app.OnStartup(a => a.Log.LogInformation("child started in {Mode} mode", mode));
        // Its own thread, so the exception is unhandled (the test framework would catch it on this one).
        var thread = new Thread(app.Run) { Name = "Game" };
        thread.Start();
        thread.Join();
        Assert.Fail("The child should have crashed.");
    }

    private sealed class FailFast : GameSystem
    {
        // Stands in for a native crash: no managed handler runs, so only the session marker and the mapped log survive.
        protected override void OnUpdate() => Environment.FailFast("simulated native crash");
    }

    [Fact]
    public void An_unhandled_exception_in_a_child_process_leaves_a_report_and_a_dump()
    {
        Assert.SkipUnless(Enabled, "Opt-in: set YETI_CRASH_TESTS=1 (crashes a child process on purpose).");
        using var folder = new CrashFolder();
        var exit = RunChild(folder.Path, "managed");
        Assert.NotEqual(0, exit);

        var reports = Directory.GetDirectories(folder.Path).Where(d => CrashReports.IsReportName(Path.GetFileName(d))).ToArray();
        var report = CrashReport.Load(Assert.Single(reports));
        Assert.NotNull(report);
        Assert.Equal(CrashKind.UnhandledException, report.Kind);
        Assert.Equal("Crash Child", report.App);
        Assert.Equal(typeof(Boom).FullName, report.FailedSystem);
        Assert.Equal("FixedUpdate", report.Phase);
        Assert.Equal("Game", report.Thread);
        Assert.True(report.MainThread);
        Assert.Contains("child started in managed mode", File.ReadAllText(report.LogFile));
        if (OperatingSystem.IsWindows() || report.DumpError == null)
        {
            Assert.Null(report.DumpError);
            Assert.True(new FileInfo(report.DumpFile!).Length > 0);
        }
    }

    /// <summary>Runs this test executable again, filtered to <see cref="Child"/>; returns its exit code.</summary>
    internal static int RunChild(string folder, string mode)
    {
        var self = Environment.ProcessPath!;
        var start = new ProcessStartInfo(self) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(self) == "dotnet")
        {
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        }
        start.ArgumentList.Add("--filter-method");
        start.ArgumentList.Add(typeof(CrashChildProcessTests).FullName + "." + nameof(Child));
        start.Environment[ChildFolderVariable] = folder;
        start.Environment[ChildModeVariable] = mode;
        start.Environment["YETI_CRASH_TESTS"] = null;
        start.Environment["DOTNET_DbgEnableMiniDump"] = null; // only the engine's own dump
        using var child = Process.Start(start)!;
        _ = child.StandardOutput.ReadToEndAsync();
        _ = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            child.Kill(entireProcessTree: true);
            Assert.Fail("The crashing child didn't exit within 2 minutes.");
        }
        return child.ExitCode;
    }
}
