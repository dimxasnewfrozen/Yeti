using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Yeti.Diagnostics;

namespace Yeti.Tests.Diagnostics;

/// <summary>
/// Real crashes in a child process (CR2/CR3, D-075): the stand-in game <c>Yeti.Tests.CrashChild</c> crashes on purpose
/// and the test checks what it left. A separate process, because the test host keeps itself alive through unhandled
/// exceptions. Opt-in, because it ends processes and writes dumps: set <c>YETI_CRASH_TESTS=1</c>.
/// </summary>
public sealed class CrashChildProcessTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("YETI_CRASH_TESTS") == "1";

    [Fact]
    public void An_unhandled_exception_in_a_child_process_leaves_a_report_and_a_dump()
    {
        Assert.SkipUnless(Enabled, "Opt-in: set YETI_CRASH_TESTS=1 (crashes a child process on purpose).");
        using var folder = new CrashFolder();
        var (exit, output) = RunChild(folder.Path, "managed");
        Assert.True(exit != 0, "The child should exit non-zero:\n" + output);

        var reports = Directory.GetDirectories(folder.Path).Where(d => CrashReports.IsReportName(Path.GetFileName(d))).ToArray();
        Assert.True(reports.Length == 1, "Expected one report folder:\n" + output);
        var report = CrashReport.Load(reports[0]);
        Assert.NotNull(report);
        Assert.Equal(CrashKind.UnhandledException, report.Kind);
        Assert.Equal("Crash Child", report.App);
        Assert.Equal("BoomSystem", report.FailedSystem);
        Assert.Equal("FixedUpdate", report.Phase);
        Assert.Equal("Main", report.Thread);
        Assert.True(report.MainThread);
        Assert.Contains("child started in managed mode", File.ReadAllText(report.LogFile));
        Assert.Empty(Directory.GetFiles(folder.Path, "session-*")); // the report covers the exit
        if (OperatingSystem.IsWindows() || report.DumpError == null)
        {
            Assert.True(report.DumpError == null, report.DumpError);
            Assert.True(new FileInfo(report.DumpFile!).Length > 0);
        }
        // Headless: the stderr summary.
        Assert.Contains("\"event\":\"yeti-crash\"", output);
    }

    [Fact]
    public void A_native_crash_in_a_child_process_is_reported_at_the_next_launch()
    {
        Assert.SkipUnless(Enabled, "Opt-in: set YETI_CRASH_TESTS=1 (crashes a child process on purpose).");
        using var folder = new CrashFolder();
        var (exit, output) = RunChild(folder.Path, "native");
        Assert.True(exit != 0, "The child should exit non-zero:\n" + output);
        Assert.DoesNotContain(Directory.GetDirectories(folder.Path), d => CrashReports.IsReportName(Path.GetFileName(d)));
        Assert.Equal(2, Directory.GetFiles(folder.Path, "session-*").Length); // the marker and the mapped log survived

        // The next launch.
        var app = new App(new AppConfig
        {
            CrashReports = new CrashReportConfig { Folder = folder.Path, Dump = CrashDumpKind.None, WriteToStdErr = false },
            ConfigureLogging = b => b.ClearProviders(),
        });
        var crash = app.Resources.Get<CrashReports>();
        crash.Arm();
        var report = Assert.Single(crash.Pending);
        crash.Disarm();
        Assert.Equal(CrashKind.AbnormalExit, report.Kind);
        Assert.Equal("Crash Child", report.App);
        Assert.Contains("child started in native mode", File.ReadAllText(report.LogFile));
        Assert.Empty(Directory.GetFiles(folder.Path, "session-*"));
    }

    /// <summary>Runs the stand-in game; returns its exit code and output.</summary>
    private static (int Exit, string Output) RunChild(string folder, string mode)
    {
        var start = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Yeti.Tests.CrashChild.dll"));
        start.ArgumentList.Add(folder);
        start.ArgumentList.Add(mode);
        start.Environment["DOTNET_DbgEnableMiniDump"] = null; // only the engine's own dump
        start.Environment["YETI_CRASH_DIR"] = null;
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            child.Kill(entireProcessTree: true);
            Assert.Fail("The crashing child didn't exit within 2 minutes.");
        }
        child.WaitForExit();
        return (child.ExitCode, output.Result + errors.Result);
    }

    private static string DotnetHost
    {
        get
        {
            if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)) return host;
            if (Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return self;
            return OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        }
    }
}
