using Microsoft.Extensions.Logging;
using Yeti.Persistence;

namespace Yeti.Diagnostics;

/// <summary>
/// Crash reporting (D-075): adds the <see cref="CrashReports"/> resource and a ring of recent log lines, configured by
/// <see cref="AppConfig.CrashReports"/>. <see cref="App"/> adds it automatically unless
/// <see cref="AppConfig.DefaultPlugins"/> leaves out <see cref="DefaultPlugins.CrashReports"/>. Headless: the BCL plus
/// OS calls only, so it runs on servers too.
/// </summary>
public sealed class CrashReportPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<CrashReports>()) return;
        var config = app.Config.CrashReports;
        var ring = new LogRing(config.LogLines);
        if (ring.Capacity > 0) app.Resources.Get<ILoggerFactory>().AddProvider(new LogRingProvider(ring));
        var reports = app.Resources.Insert(new CrashReports(app, config, ResolveFolder(app.Config), ring));
        if (config.ArmOnRun) app.OnRun(_ => reports.Arm());
    }

    /// <summary>
    /// The report folder: <see cref="CrashReportConfig.Folder"/>, else <c>YETI_CRASH_DIR</c>, else
    /// <c>&lt;DataDirectory&gt;/crashes</c>.
    /// </summary>
    internal static string ResolveFolder(AppConfig config)
    {
        if (!string.IsNullOrEmpty(config.CrashReports.Folder)) return Path.GetFullPath(config.CrashReports.Folder);
        var fromEnvironment = Environment.GetEnvironmentVariable("YETI_CRASH_DIR");
        if (!string.IsNullOrEmpty(fromEnvironment)) return Path.GetFullPath(fromEnvironment);
        return Path.GetFullPath(Path.Combine(config.DataDirectory ?? SaveGames.GetDefaultDataDirectory(config.Name), "crashes"));
    }
}
