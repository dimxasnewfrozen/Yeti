using System.Diagnostics;
using System.Globalization;

// Yeti.Editor.Tests.Sleeper [seconds] [spawn]
//   Prints "pid <id>", optionally starts a child copy of itself (printing "child <id>"), then "ready", and sleeps.
//   The tests kill it; the sleep (default 300 s) only bounds a leak if a test fails to.
var seconds = args.Length > 0 ? double.Parse(args[0], CultureInfo.InvariantCulture) : 300;
Console.WriteLine($"pid {Environment.ProcessId}");
if (args.Contains("spawn"))
{
    var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        psi.ArgumentList.Add(typeof(Program).Assembly.Location);
    psi.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
    using var child = Process.Start(psi)!;
    Console.WriteLine($"child {child.Id}");
}
Console.WriteLine("ready");
Console.Out.Flush();
Thread.Sleep(TimeSpan.FromSeconds(seconds));
