using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Diagnostics;

// Yeti.Tests.CrashChild <crash folder> managed|native
//   Runs a headless app whose first fixed step crashes: "managed" throws from a system (an unhandled exception),
//   "native" calls Environment.FailFast, which no managed handler sees, as a native crash wouldn't be.
var folder = args[0];
var native = args.Length > 1 && args[1] == "native";
var app = new App(new AppConfig
{
    Name = "Crash Child",
    HeadlessTickHz = 1000,
    CrashReports = new CrashReportConfig { Folder = folder },
});
app.AddSystem(Phase.FixedUpdate, native ? new FailFastSystem() : new BoomSystem());
app.OnStartup(a => a.Log.LogInformation("child started in {Mode} mode", native ? "native" : "managed"));
Thread.CurrentThread.Name = "Main";
app.Run();
return 0;

internal sealed class BoomSystem : GameSystem
{
    protected override void OnUpdate() => throw new InvalidOperationException("boom at frame " + App.Time.Frame);
}

internal sealed class FailFastSystem : GameSystem
{
    protected override void OnUpdate() => Environment.FailFast("simulated native crash");
}
