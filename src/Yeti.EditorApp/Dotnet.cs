using System.Diagnostics;

namespace Yeti.EditorApp;

/// <summary>Runs the .NET SDK (<c>dotnet build</c>, <c>dotnet new</c>, <c>dotnet run</c>) with its output in an <see cref="OutputLog"/>.</summary>
internal static class Dotnet
{
    /// <summary>
    /// The absolute path of the <c>dotnet</c> host, never a bare name (a bare name would let a <c>dotnet.exe</c> in the
    /// current folder, e.g. a downloaded project, run instead). In order: <c>DOTNET_HOST_PATH</c>, the host running this
    /// app, <c>DOTNET_ROOT</c>, the PATH entries (absolute ones other than the current folder), then the usual install
    /// locations.
    /// </summary>
    /// <exception cref="FileNotFoundException">No .NET host was found.</exception>
    public static string Host => LazyHost.Value ?? throw new FileNotFoundException(
        "The .NET SDK (dotnet) wasn't found on PATH, in DOTNET_ROOT or in the usual install locations. Install .NET 10 (https://dotnet.microsoft.com/download).");

    private static readonly Lazy<string?> LazyHost = new(FindHost);

    private static string? FindHost()
    {
        var exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        static string? Existing(string? path) => path is { Length: > 0 } && Path.IsPathFullyQualified(path) && File.Exists(path) ? Path.GetFullPath(path) : null;

        if (Existing(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")) is { } hostPath) return hostPath;
        if (Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && Existing(self) is { } running) return running;
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root && Existing(Path.Combine(root, exe)) is { } fromRoot) return fromRoot;

        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.CurrentDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = entry.Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue; // ".", relative entries: they depend on the current folder
            if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)), current, comparison)) continue;
            if (Existing(Path.Combine(dir, exe)) is { } onPath) return onPath;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] known = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"),
               Path.Combine(home, ".dotnet")]
            : ["/usr/share/dotnet", "/usr/lib/dotnet", "/usr/lib64/dotnet", "/usr/local/share/dotnet", "/opt/dotnet",
               "/snap/dotnet-sdk/current", Path.Combine(home, ".dotnet")];
        foreach (var dir in known)
            if (dir.Length > 0 && Existing(Path.Combine(dir, exe)) is { } installed) return installed;
        return null;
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
    public static Task<int> RunAsync(string workingDirectory, OutputLog log, params string[] args) => RunAsync(workingDirectory, log, CancellationToken.None, args);

    /// <summary>
    /// <see cref="RunAsync(string, OutputLog, string[])"/>, killing the process and everything it started (MSBuild nodes,
    /// the <c>dotnet publish</c> runs a publish starts, the compilers under them) when <paramref name="cancel"/> fires; it
    /// then returns -1.
    /// </summary>
    /// <remarks>
    /// Cancelling doesn't block the caller: on Windows the run is in its own kill-on-close Job Object, which
    /// <see cref="CancellationTokenSource.Cancel()"/> terminates at once (and which takes the tree with it if the editor
    /// process dies); the process-tree kill, the only way on Linux, runs on a worker thread. After a cancel the task waits
    /// at most <see cref="CancelWait"/> for the process to go, and doesn't wait for output pipes a stray grandchild still
    /// holds.
    /// </remarks>
    public static async Task<int> RunAsync(string workingDirectory, OutputLog log, CancellationToken cancel, params string[] args)
    {
        log.Add("> dotnet " + string.Join(' ', args.Select(Quote)), OutputKind.Process);
        using var p = new Process();
        using var job = cancel.CanBeCanceled ? ChildProcesses.Job.Create(silentBreakaway: false) : null;
        p.OutputDataReceived += (_, e) => { if (e.Data != null) log.Add(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) log.Add(e.Data, OutputKind.Error); };
        try
        {
            p.StartInfo = StartInfo(workingDirectory, args);
            p.Start();
        }
        catch (Exception e)
        {
            log.Add($"Could not start dotnet: {e.Message}. Install the .NET SDK (https://dotnet.microsoft.com/download).", OutputKind.Error);
            return -1;
        }
        job?.Assign(p); // before dotnet gets to start anything: its children join the job too
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var onCancel = cancel.Register(() =>
        {
            job?.Terminate();
            _ = Task.Run(() => { try { p.Kill(entireProcessTree: true); } catch (Exception) { } });
        });
        try
        {
            await p.WaitForExitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { await p.WaitForExitAsync(CancellationToken.None).WaitAsync(CancelWait).ConfigureAwait(false); }
            catch (TimeoutException) { } // it didn't exit in time; report the cancel anyway
            log.Add("Cancelled.", OutputKind.Warning);
            return -1;
        }
        return p.ExitCode;
    }

    /// <summary>How long a cancelled <see cref="RunAsync(string, OutputLog, CancellationToken, string[])"/> waits for the process to go.</summary>
    public static readonly TimeSpan CancelWait = TimeSpan.FromSeconds(5);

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

    /// <summary>
    /// The installed SDK's version (<c>dotnet --version</c>), or null when no SDK is found. Run from the user's profile
    /// folder, so a <c>global.json</c> in whatever folder the editor was started from doesn't decide it.
    /// </summary>
    public static Task<string?> SdkVersionAsync() =>
        CaptureAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home ? home : AppContext.BaseDirectory, "--version");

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
    private readonly string? _record;
    private int _generation;

    /// <param name="log">Where the games' output goes.</param>
    /// <param name="recordFile">Where the running games are recorded for the supervisor's crash cleanup
    /// (<see cref="ChildProcesses.RecordPath"/>), or null.</param>
    public ProcessTracker(OutputLog log, string? recordFile = null)
    {
        _log = log;
        _record = recordFile;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopAll();
    }

    /// <summary>
    /// Changes with every <see cref="StopAll"/>. Work that starts games after waiting (a build, a delay) passes the value
    /// it saw first to <see cref="Start(int?, string, string, string[])"/>, so a Stop in between cancels it.
    /// </summary>
    public int Generation => Volatile.Read(ref _generation);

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
    public Process? Start(string name, string workingDirectory, params string[] args) => Start(null, name, workingDirectory, args);

    /// <summary>
    /// <see cref="Start(string, string, string[])"/>, unless <see cref="StopAll"/> ran since <paramref name="generation"/>
    /// was read (then nothing starts and it returns null).
    /// </summary>
    public Process? Start(int? generation, string name, string workingDirectory, params string[] args)
    {
        if (generation is { } g && g != Generation) return null;
        ProcessStartInfo psi;
        try { psi = Dotnet.StartInfo(workingDirectory, args); }
        catch (FileNotFoundException e)
        {
            _log.Add($"[{name}] could not start: {e.Message}", OutputKind.Error);
            return null;
        }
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
        // Windows: in the editor's kill-on-close job before `dotnet run` gets to start the game, so a crashed editor
        // takes its games with it (ChildProcesses).
        ChildProcesses.GamesJob?.Assign(p);
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        lock (_running)
        {
            if (generation is { } g2 && g2 != Generation)
            {
                // StopAll ran while it started: stop it too.
                try { p.Kill(entireProcessTree: true); } catch (Exception) { }
                p.Dispose();
                _log.Add($"{prefix}cancelled (games were stopped meanwhile)", OutputKind.Process);
                return null;
            }
            _running.Add((name, p));
            Record();
        }
        _log.Add($"{prefix}started (pid {p.Id})", OutputKind.Process);
        return p;
    }

    /// <summary>Writes the running games to the record file (under the lock).</summary>
    private void Record()
    {
        if (_record == null) return;
        var entries = new List<ChildProcesses.Entry>();
        foreach (var (name, p) in _running)
        {
            try
            {
                if (!p.HasExited) entries.Add(new ChildProcesses.Entry(p.Id, p.StartTime.ToUniversalTime().Ticks, name));
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }
        ChildProcesses.Write(_record, entries);
    }

    /// <summary>Kills every tracked process (with its children: <c>dotnet run</c> starts the game as a child).</summary>
    public void StopAll()
    {
        lock (_running)
        {
            Interlocked.Increment(ref _generation);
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
            Record();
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
