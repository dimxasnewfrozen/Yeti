using System.Text;
using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Diagnostics;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// M21: the backend crash-loop guard (SR3) asks the crash reports (CR3) whether the launch that tried a backend really
/// ended badly, and a crash during the trial is caught both ways: the next launch falls back, and the report names the
/// backend being tried.
/// </summary>
public sealed class LaunchGuardTests : IDisposable
{
    private const int DeadPid = 999_999_9;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "yeti-guard-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private App NewApp(MemorySaveStorage storage, NullBackend? backend = null)
    {
        var app = new App(new AppConfig
        {
            Name = "GuardTest",
            SaveStorage = storage,
            CrashReports = new CrashReportConfig { Folder = _folder, Dump = CrashDumpKind.None, WriteToStdErr = false },
            ConfigureLogging = b => b.ClearProviders(),
        });
        var created = backend ?? new NullBackend();
        app.AddPlugin(new GraphicsSettingsPlugin { Backends = { ["null"] = () => created } }).AddPlugin(new ClientPlugin()); // the game's default is raylib
        return app;
    }

    private static MemorySaveStorage Storage(byte[]? marker)
    {
        var storage = new MemorySaveStorage();
        storage.Write(GraphicsSettings.DefaultKey, Encoding.UTF8.GetBytes("""{ "Backend": "null" }"""));
        if (marker != null) storage.Write(GraphicsSettingsPlugin.PendingMarkerKey, marker);
        return storage;
    }

    private static readonly DateTimeOffset Started = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_tracked_launch_that_ended_cleanly_keeps_the_backend()
    {
        var app = NewApp(Storage(LaunchGuard.Marker("null", DeadPid, Started, crashReportsArmed: true)));
        Assert.IsType<NullPlatform>(app.Resources.Get<IPlatform>());
        Assert.Null(app.Resources.Get<GraphicsSettingsState>().BackendFallback);
    }

    [Fact]
    public void A_stale_session_marker_of_that_process_falls_back()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, $"session-{DeadPid}-1.lock"), $"pid={DeadPid}\nstarted=2026-12-19T12:00:00.000Z\napp=GuardTest\nversion=1\n");
        var app = NewApp(Storage(LaunchGuard.Marker("null", DeadPid, Started, crashReportsArmed: true)));
        Assert.Equal(Yeti.Graphics.ClientBackends.Default, app.Resources.Get<IPlatform>().Name); // the game's default (M23b: native Vulkan)
        Assert.Equal("null", app.Resources.Get<GraphicsSettingsState>().BackendFallback);
    }

    [Fact]
    public void A_crash_report_of_that_process_falls_back_but_an_older_one_does_not()
    {
        Directory.CreateDirectory(Path.Combine(_folder, $"20261218-110000-{DeadPid}")); // a day before: pid reuse
        var app = NewApp(Storage(LaunchGuard.Marker("null", DeadPid, Started, crashReportsArmed: true)));
        Assert.Null(app.Resources.Get<GraphicsSettingsState>().BackendFallback);

        Directory.CreateDirectory(Path.Combine(_folder, $"20261219-120003-{DeadPid}-2"));
        var again = NewApp(Storage(LaunchGuard.Marker("null", DeadPid, Started, crashReportsArmed: true)));
        Assert.Equal("null", again.Resources.Get<GraphicsSettingsState>().BackendFallback);
    }

    [Fact]
    public void An_untracked_or_old_marker_still_falls_back()
    {
        Assert.Equal("null", NewApp(Storage(Encoding.UTF8.GetBytes("null"))).Resources.Get<GraphicsSettingsState>().BackendFallback);
        Assert.Equal("null", NewApp(Storage(LaunchGuard.Marker("null", DeadPid, Started, crashReportsArmed: false)))
            .Resources.Get<GraphicsSettingsState>().BackendFallback);
    }

    [Fact]
    public void A_crash_while_trying_a_backend_is_caught_both_ways()
    {
        var storage = Storage(null);
        var app = NewApp(storage);
        var marker = "";
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            marker = Encoding.UTF8.GetString(storage.TryRead(GraphicsSettingsPlugin.PendingMarkerKey, out var b) ? b : []);
            throw new InvalidOperationException("the trial backend broke");
        }));
        Assert.Throws<InvalidOperationException>(app.Run);

        Assert.Contains("crashReports=armed", marker); // armed by App.Run, then recorded
        Assert.True(storage.Exists(GraphicsSettingsPlugin.PendingMarkerKey)); // a crash isn't a clean exit
        var report = Assert.Single(Directory.GetFiles(_folder, "report.json", SearchOption.AllDirectories));
        Assert.Contains("\"client.backendTrial\": \"null\"", File.ReadAllText(report));

        var next = NewApp(storage);
        Assert.Equal(Yeti.Graphics.ClientBackends.Default, next.Resources.Get<IPlatform>().Name); // the game's default (M23b: native Vulkan)
        Assert.Equal("null", next.Resources.Get<GraphicsSettingsState>().BackendFallback);
    }

    [Fact]
    public void Markers_round_trip()
    {
        var last = LaunchGuard.Parse(LaunchGuard.Marker("sdl3", 42, Started, crashReportsArmed: true));
        Assert.Equal(new LaunchGuard.LastLaunch("sdl3", 42, Started, true), last);
        Assert.False(LaunchGuard.Parse(Encoding.UTF8.GetBytes("sdl3\n")).Tracked);
    }
}
