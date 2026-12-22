namespace Yeti.Editor.Tests;

/// <summary>
/// M19 S3 (D-073): the GL device on a real context. Sandbox3D's hidden <c>--device-selftest</c> opens the window,
/// renders a test image with the device (cleared pass, draw, scissored clear, transient indexed draw), reads it back,
/// logs one PASS/FAIL line per check and exits; exit code 1 on failure. A GUI test: it opens a window and needs
/// OpenGL 3.3, so it runs only with <c>YETI_GUI_TESTS=1</c>.
/// </summary>
[Collection(GuiCollection.Name)]
public sealed class DeviceSelfTestGuiTests
{
    [Fact]
    public void Gl_device_self_test_passes()
    {
        Assert.SkipUnless(Gui.Enabled, "GUI test: set YETI_GUI_TESTS=1 (opens a window, needs OpenGL 3.3)");
        var folder = Path.Combine(Repo.Root, "samples", "Sandbox3D.Client");
        var dll = Path.Combine(folder, "bin", Repo.Configuration, "net10.0", "Sandbox3D.Client.dll");
        Assert.True(File.Exists(dll), $"{dll} isn't built (dotnet build -c {Repo.Configuration})");

        // M23b B0a: raylib is no longer the default backend; name it.
        var result = Run.Dotnet(folder, Gui.Timeout(120), [dll, "--device-selftest", "--backend", "raylib"]);

        Assert.False(result.TimedOut, result.ToString());
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("Device self-test on OpenGL 3.3", result.Output);
        Assert.Contains("): PASS", result.Output);
        Assert.DoesNotContain("  FAIL ", result.Output);
    }
}
