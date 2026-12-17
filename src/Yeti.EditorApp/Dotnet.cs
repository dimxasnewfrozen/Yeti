using System.Diagnostics;

namespace Yeti.EditorApp;

/// <summary>Runs the .NET SDK (<c>dotnet build</c>, <c>dotnet new</c>, <c>dotnet run</c>) with its output in an <see cref="OutputLog"/>.</summary>
internal static class Dotnet
{
    /// <summary>The <c>dotnet</c> host: the one running this app when launched through it, else from PATH.</summary>
    public static string Host
    {
        get
        {
            if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)) return host;
            if (Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return self;
            return "dotnet";
        }
    }

    /// <summary>A start info for <c>dotnet args…</c>, with output redirected and a clean, English, non-interactive environment.</summary>
    public static ProcessStartInfo StartInfo(string workingDirectory, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(Host)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Clean(psi);
        return psi;
    }

    /// <summary>
    /// Drops the MSBuild variables a parent <c>dotnet run</c>/<c>dotnet build</c> leaves behind (they would point a child
    /// build at the wrong SDK or targets) and asks for plain English output.
    /// </summary>
    public static void Clean(ProcessStartInfo psi)
    {
        foreach (var key in psi.Environment.Keys.ToArray())
            if (key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) || key.StartsWith("MSBUILD", StringComparison.Ordinal))
                psi.Environment.Remove(key);
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        psi.Environment["MSBUILDTERMINALLOGGER"] = "off";
    }

    /// <summary>Runs <c>dotnet args…</c> to completion, adding each output line to <paramref name="log"/>. Returns the exit code.</summary>
    public static async Task<int> RunAsync(string workingDirectory, OutputLog log, params string[] args)
    {
        log.Add("> dotnet " + string.Join(' ', args.Select(Quote)), OutputKind.Process);
        var psi = StartInfo(workingDirectory, args);
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) log.Add(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) log.Add(e.Data, OutputKind.Error); };
        try { p.Start(); }
        catch (Exception e)
        {
            log.Add($"Could not start dotnet: {e.Message}. Install the .NET SDK (https://dotnet.microsoft.com/download).", OutputKind.Error);
            return -1;
        }
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync().ConfigureAwait(false);
        return p.ExitCode;
    }

    /// <summary>Runs <c>dotnet args…</c> and returns its trimmed standard output, or null if it failed.</summary>
    public static async Task<string?> CaptureAsync(string workingDirectory, params string[] args)
    {
        try
        {
            using var p = Process.Start(StartInfo(workingDirectory, args))!;
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync().ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            return p.ExitCode == 0 ? (await stdout.ConfigureAwait(false)).Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Builds a project in Debug, the configuration the editor loads.</summary>
    public static Task<int> BuildAsync(string project, OutputLog log) =>
        RunAsync(Path.GetDirectoryName(project)!, log, "build", project, "-c", "Debug", "-nologo", "-v", "minimal", "-tl:off", "-clp:NoSummary");

    /// <summary>The built assembly of a project (its <c>TargetPath</c> in Debug), or null.</summary>
    public static async Task<string?> TargetPathAsync(string project)
    {
        var path = await CaptureAsync(Path.GetDirectoryName(project)!, "msbuild", project, "-getProperty:TargetPath", "-p:Configuration=Debug", "-nologo").ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(path) ? null : path.Split('\n')[^1].Trim();
    }

    /// <summary>The installed SDK's version (<c>dotnet --version</c>), or null when no SDK is found.</summary>
    public static Task<string?> SdkVersionAsync() => CaptureAsync(Environment.CurrentDirectory, "--version");

    private static string Quote(string a) => a.Contains(' ') ? $"\"{a}\"" : a;
}

/// <summary>
/// The game processes the editor started (Build &amp; Run, Server + Clients). Stops them all when the editor exits or
/// reloads, so nothing is left holding <c>bin/</c> (AGENTS.md process-cleanup rule).
/// </summary>
internal sealed class ProcessTracker : IDisposable
{
    private readonly List<(string Name, Process Process)> _running = [];
    private readonly OutputLog _log;

    public ProcessTracker(OutputLog log)
    {
        _log = log;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopAll();
    }

    /// <summary>How many tracked processes are still running.</summary>
    public int RunningCount
    {
        get
        {
            lock (_running)
            {
                var n = 0;
                foreach (var (_, p) in _running)
                    if (!HasExited(p)) n++;
                return n;
            }
        }
    }

    /// <summary>Starts <c>dotnet args…</c> as a tracked child whose output goes to the log, prefixed with <paramref name="name"/>.</summary>
    public Process? Start(string name, string workingDirectory, params string[] args)
    {
        var psi = Dotnet.StartInfo(workingDirectory, args);
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var prefix = $"[{name}] ";
        p.OutputDataReceived += (_, e) => { if (e.Data != null) _log.Add(prefix + e.Data, OutputKind.Process); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) _log.Add(prefix + e.Data, OutputKind.Warning); };
        p.Exited += (_, _) => _log.Add($"{prefix}exited ({SafeExitCode(p)})", OutputKind.Process);
        try { p.Start(); }
        catch (Exception e)
        {
            _log.Add($"{prefix}could not start: {e.Message}", OutputKind.Error);
            p.Dispose();
            return null;
        }
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        lock (_running) _running.Add((name, p));
        _log.Add($"{prefix}started (pid {p.Id})", OutputKind.Process);
        return p;
    }

    /// <summary>Kills every tracked process (with its children: <c>dotnet run</c> starts the game as a child).</summary>
    public void StopAll()
    {
        lock (_running)
        {
            foreach (var (name, p) in _running)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                        _log.Add($"[{name}] stopped", OutputKind.Process);
                    }
                }
                catch (Exception e) { _log.Add($"[{name}] could not stop: {e.Message}", OutputKind.Warning); }
                p.Dispose();
            }
            _running.Clear();
        }
    }

    public void Dispose() => StopAll();

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private static string SafeExitCode(Process p)
    {
        try { return "code " + p.ExitCode; }
        catch (InvalidOperationException) { return "stopped"; }
    }
}
