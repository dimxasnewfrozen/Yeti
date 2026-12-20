using Microsoft.Extensions.Logging;
using Yeti.Diagnostics;

namespace Yeti.Tests.Diagnostics;

/// <summary>The code from docs/guides/crash-reports.md, compiled and run so the guide stays correct.</summary>
public sealed class CrashReportsGuideExampleTests : IDisposable
{
    private readonly CrashFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static class MyBackend
    {
        public static readonly List<string> Sent = [];

        public static Task SendFolderAsync(string folder)
        {
            lock (Sent) Sent.Add(folder);
            return Task.CompletedTask;
        }
    }

    private static async Task UploadAsync(CrashReports crashes, CrashReport report)
    {
        await MyBackend.SendFolderAsync(report.Folder);   // report.json, log.txt and the dump
        crashes.MarkHandled(report);                      // keeps the folder, out of Pending from now on
    }

    private static void LoadWorld() => throw new InvalidDataException("bad world");

    [Fact]
    public void The_guide_s_calls_work_as_documented()
    {
        // Settings, and turning it off.
        var settings = new App(new AppConfig
        {
            Name = "My Game",
            CrashReports = new CrashReportConfig
            {
                KeepReports = 5,
                Dump = CrashDumpKind.WithHeap,   // a debug build that wants the heap
            },
        });
        Assert.Equal(5, settings.Resources.Get<CrashReports>().Config.KeepReports);
        var off = new App(new AppConfig { DefaultPlugins = DefaultPlugins.All & ~DefaultPlugins.CrashReports });
        Assert.False(off.Resources.Contains<CrashReports>());

        // A first session: breadcrumbs and a handled error.
        var first = new App(new AppConfig
        {
            Name = "My Game",
            CrashReports = new CrashReportConfig { Folder = _folder.Path, Dump = CrashDumpKind.None, WriteToStdErr = false },
            ConfigureLogging = b => b.ClearProviders(),
        });
        {
            var app = first;
            var crashes = app.Resources.Get<CrashReports>();
            var level = "1-1";
            crashes.AddContext("level", () => level);
            crashes.AddContext("build", () => "nightly-412");
            try
            {
                LoadWorld();
            }
            catch (InvalidDataException e)
            {
                app.Resources.Get<CrashReports>().WriteReport(e, "world file corrupt");
                // show an error screen ...
            }
            Assert.Contains(app.Resources.Get<CrashReports>().RecentLog(), l => l.Contains("Crash report written", StringComparison.Ordinal));
        }

        // The next launch: the upload hook sends it and marks it handled; OnStartup sees what is still pending.
        MyBackend.Sent.Clear();
        var next = new App(new AppConfig
        {
            Name = "My Game",
            CrashReports = new CrashReportConfig
            {
                Folder = _folder.Path,
                Upload = (crashes, report) => _ = UploadAsync(crashes, report),
                WriteToStdErr = false,
            },
            ConfigureLogging = b => b.ClearProviders(),
        });
        var stillPending = -1;
        next.OnStartup(a =>
        {
            var crashes = a.Resources.Get<CrashReports>();
            foreach (var report in crashes.Pending)
                a.Log.LogWarning("The last session crashed: {Report}", report);
            stillPending = crashes.Pending.Count;
        });
        next.Runner = new OneFrame();
        next.Run();

        var sent = Assert.Single(MyBackend.Sent);
        var uploaded = CrashReport.Load(sent)!;
        Assert.True(uploaded.IsHandled);
        Assert.Equal("world file corrupt", uploaded.Reason);
        Assert.Equal("1-1", uploaded.Context["level"]);
        Assert.Equal("nightly-412", uploaded.Context["build"]);
        Assert.Equal(0, stillPending);
    }

    private sealed class OneFrame : IAppRunner
    {
        public void Run(App app)
        {
            app.Startup();
            app.Update(0);
            app.Shutdown();
        }
    }
}
