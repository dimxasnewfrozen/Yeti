using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace Yeti.Editor.Tests;

/// <summary>Where things are: the repo this test assembly was built from, and its build configuration.</summary>
internal static class Repo
{
    public static string Root { get; } = Metadata("RepoRoot") ?? throw new InvalidOperationException("No RepoRoot metadata.");

    public static string Configuration { get; } = Metadata("Configuration") ?? "Debug";

    /// <summary>The Sleeper stand-in game, copied next to the tests.</summary>
    public static string Sleeper => Path.Combine(AppContext.BaseDirectory, "Yeti.Editor.Tests.Sleeper.dll");

    /// <summary>
    /// YetiEditor in its own build output (not the copy next to the tests: it loads every <c>Yeti.*.dll</c> beside it), or
    /// <c>$YETI_EDITOR_DLL</c>, e.g. a scratch build (<c>dotnet build src/Yeti.EditorApp -p:OutDir=...</c>) while the
    /// usual one is open and locked.
    /// </summary>
    public static string Editor => Environment.GetEnvironmentVariable("YETI_EDITOR_DLL") is { Length: > 0 } custom
        ? Path.GetFullPath(custom)
        : Path.Combine(Root, "src", "Yeti.EditorApp", "bin", Configuration, "net10.0", "YetiEditor.dll");

    private static string? Metadata(string key)
    {
        foreach (var a in typeof(Repo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            if (a.Key == key) return a.Value;
        return null;
    }
}

/// <summary>A fresh temporary folder, deleted (best effort) on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(RealTemp(), "yeti-editor-tests", Guid.NewGuid().ToString("N")[..12]);

    /// <summary>
    /// The temp folder without symlinks: on macOS it is under <c>/var</c>, a link to <c>/private/var</c>, and MSBuild sees
    /// one spelling in some places and the other elsewhere, which breaks relative project references.
    /// </summary>
    private static string RealTemp()
    {
        var temp = System.IO.Path.GetTempPath();
        return OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) && Directory.Exists("/private/var")
            ? "/private" + temp
            : temp;
    }

    public TempDir() => Directory.CreateDirectory(Path);

    public string this[string relative] => System.IO.Path.Combine(Path, relative);

    public void Dispose()
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}

/// <summary>The result of <see cref="Run.Dotnet"/>.</summary>
internal sealed record RunResult(int ExitCode, string Output, bool TimedOut, TimeSpan Elapsed)
{
    /// <summary>The last lines of the output, for assertion messages.</summary>
    public string Tail(int lines = 60)
    {
        var all = Output.Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
    }

    public override string ToString() => $"exit {ExitCode}{(TimedOut ? " (timed out, killed)" : "")} after {Elapsed.TotalSeconds:0} s; output tail:\n{Tail()}";
}

internal static class Run
{
    /// <summary>The dotnet host running these tests (or the one on PATH).</summary>
    public static string DotnetHost
    {
        get
        {
            if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)) return host;
            if (Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return self;
            return OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        }
    }

    /// <summary>
    /// Runs <c>dotnet args…</c> in <paramref name="workingDirectory"/> to completion, capturing stdout and stderr. After
    /// <paramref name="timeout"/> it kills the whole process tree and reports <see cref="RunResult.TimedOut"/>.
    /// </summary>
    public static RunResult Dotnet(string workingDirectory, TimeSpan timeout, IEnumerable<string> args, IDictionary<string, string?>? environment = null)
    {
        var psi = new ProcessStartInfo(DotnetHost)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // A child build must not inherit the test host's MSBuild state.
        foreach (var key in psi.Environment.Keys.ToArray())
            if (key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase)) psi.Environment.Remove(key);
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["MSBUILDTERMINALLOGGER"] = "off";
        if (environment != null)
            foreach (var (k, v) in environment) psi.Environment[k] = v;
        var output = new StringBuilder();
        var watch = Stopwatch.StartNew();
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        p.Start();
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        var timedOut = !p.WaitForExit(timeout);
        if (timedOut)
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            p.WaitForExit(10_000);
        }
        else p.WaitForExit(); // drains the output
        lock (output)
            return new RunResult(timedOut ? -1 : p.ExitCode, output.ToString(), timedOut, watch.Elapsed);
    }

    /// <summary>Whether the process <paramref name="pid"/> is running.</summary>
    public static bool Alive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Waits up to <paramref name="timeout"/> until <paramref name="condition"/> holds.</summary>
    public static bool Until(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }

    /// <summary>Kills <paramref name="pid"/> and its tree if it still runs (test cleanup).</summary>
    public static void Kill(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            p.WaitForExit(5000);
        }
        catch (Exception) { }
    }
}

#if !YETI_LINKED_TESTKIT // Yeti.Client.Tests links this file for Run, Repo and TempDir only
/// <summary>
/// Tests that change process-wide state (environment variables, <see cref="Environment.ExitCode"/>, the editor's
/// user-folder override) run one at a time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessStateCollection
{
    public const string Name = "process state";
}
#endif
