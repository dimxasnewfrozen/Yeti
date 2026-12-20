using System.Runtime.CompilerServices;

namespace Yeti.Testing;

/// <summary>
/// Keeps test runs out of the developer's real per-user folders. Linked into every <c>*.Tests</c> project by
/// <c>tests/Directory.Build.props</c>.
/// </summary>
internal static class TestEnvironment
{
    /// <summary>
    /// Points crash reports at a temporary folder unless the run already chose one (<c>YETI_CRASH_DIR</c>). Tests that call
    /// <c>App.Run</c> arm crash reporting, which scans, prunes and writes session markers in the crash folder; a killed run
    /// would otherwise leave markers in <c>%APPDATA%</c> that the next run reports as abnormal exits (M21 review).
    /// </summary>
#pragma warning disable CA2255 // A test assembly's module initializer is the one place that runs before every test.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("YETI_CRASH_DIR")))
            Environment.SetEnvironmentVariable("YETI_CRASH_DIR", Path.Combine(Path.GetTempPath(), "yeti-test-crashes", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }
}
