using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Diagnostics;

namespace Yeti.Client.Tests;

/// <summary>D-075 CR3: the client runner adds its backend, device and window to crash reports, cached at startup.</summary>
public sealed class CrashContextTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "yeti-crash-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    [Fact]
    public void A_client_report_names_the_backend_device_and_window()
    {
        var backend = new NullBackend(new NullPlatformOptions { Size = (800, 600) });
        var app = new App(new AppConfig
        {
            Name = "Crash Context",
            CrashReports = new CrashReportConfig { Folder = _folder, Dump = CrashDumpKind.None, WriteToStdErr = false },
            ConfigureLogging = b => b.ClearProviders(),
        });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 640, Height = 360, Backend = backend }));
        CrashReport? report = null;
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            report = app.Resources.Get<CrashReports>().WriteReport(new InvalidOperationException("context"), "test");
            app.RequestExit();
        }));

        app.Run();

        Assert.NotNull(report);
        Assert.Equal(backend.Platform!.Name, report.Context["client.backend"]);
        Assert.True(report.Context.ContainsKey("client.device"));
        Assert.StartsWith("800x600 scale ", report.Context["client.window"]); // the null platform's window size
    }

    [Fact]
    public void The_gl_device_is_described_by_its_driver_strings()
    {
        Assert.Equal("OpenGL 4.6.0 NVIDIA 560.94 (NVIDIA GeForce RTX 4070/PCIe/SSE2, NVIDIA Corporation)",
            Yeti.Backend.Raylib.GlDevice.Describe("NVIDIA GeForce RTX 4070/PCIe/SSE2", "4.6.0 NVIDIA 560.94", "NVIDIA Corporation"));
        Assert.Equal("OpenGL 4.5 (Mesa Intel(R) UHD)", Yeti.Backend.Raylib.GlDevice.Describe("Mesa Intel(R) UHD", "4.5", null));
        Assert.Equal("OpenGL 3.3", Yeti.Backend.Raylib.GlDevice.Describe(null, null, null));
    }
}
