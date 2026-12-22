using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Yeti.EditorApp;

/// <summary>
/// Keeps the editor's child processes from outliving it when it crashes (README "Crashes"):
/// <list type="bullet">
/// <item>Windows: Job Objects with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>. The supervisor puts each editor process in
/// a job (closed, so everything in it is killed, when the supervisor dies or the editor process exits); the editor
/// puts the games it starts in a job of its own (killed when the editor process dies, crash included).</item>
/// <item>Linux: the editor process asks for <c>SIGTERM</c> when the supervisor dies (<c>PR_SET_PDEATHSIG</c>), and the
/// <see cref="ProcessTracker"/> records the games it starts in <c>.yeti/children.json</c>; the supervisor kills the
/// recorded processes that are still running after each editor process exits.</item>
/// </list>
/// Everything here is private to the app (not engine API).
/// </summary>
internal static partial class ChildProcesses
{
    /// <summary>Environment variable that tells an editor process its supervisor's pid (Linux parent-death check).</summary>
    public const string SupervisorPidVariable = "YETI_EDITOR_SUPERVISOR_PID";

    /// <summary>The file the editor records its running games in, under the project's <c>.yeti</c> folder.</summary>
    public static string RecordPath(string stateDirectory) => Path.Combine(stateDirectory, "children.json");

    // ------------------------------------------------------------------ Windows job objects

    /// <summary>A Windows Job Object whose processes are killed when its last handle closes.</summary>
    public sealed partial class Job : IDisposable
    {
        private nint _handle;

        private Job(nint handle) => _handle = handle;

        /// <summary>
        /// Creates a kill-on-close job, or null when not on Windows or the job can't be created.
        /// <paramref name="silentBreakaway"/>: processes started by members don't join the job (only processes assigned
        /// explicitly are in it).
        /// </summary>
        public static Job? Create(bool silentBreakaway)
        {
            if (!OperatingSystem.IsWindows()) return null;
            var handle = CreateJobObjectW(0, 0);
            if (handle == 0) return null;
            var info = new JobExtendedLimitInformation();
            info.Basic.LimitFlags = KillOnJobClose | (silentBreakaway ? SilentBreakawayOk : 0);
            bool ok;
            unsafe { ok = SetInformationJobObject(handle, ExtendedLimitInformationClass, &info, (uint)sizeof(JobExtendedLimitInformation)); }
            if (!ok)
            {
                CloseHandle(handle);
                return null;
            }
            return new Job(handle);
        }

        /// <summary>Adds <paramref name="process"/> (and the processes it starts later) to the job (best effort).</summary>
        public void Assign(Process process)
        {
            if (_handle == 0) return;
            try { AssignProcessToJobObject(_handle, process.Handle); }
            catch (InvalidOperationException) { } // it already exited
        }

        /// <summary>Kills every process in the job now.</summary>
        public void Terminate()
        {
            if (_handle != 0) TerminateJobObject(_handle, 1);
        }

        /// <summary>Closes the job: its processes are killed.</summary>
        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _handle, 0);
            if (handle != 0) CloseHandle(handle);
        }

        private const int ExtendedLimitInformationClass = 9;
        private const uint SilentBreakawayOk = 0x1000;
        private const uint KillOnJobClose = 0x2000;

        /// <summary>Win32's <c>JOBOBJECT_BASIC_LIMIT_INFORMATION</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct JobBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        /// <summary>Win32's <c>IO_COUNTERS</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        /// <summary>Win32's <c>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct JobExtendedLimitInformation
        {
            public JobBasicLimitInformation Basic;
            public IoCounters Io;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [LibraryImport("kernel32", SetLastError = true)]
        private static partial nint CreateJobObjectW(nint attributes, nint name);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool SetInformationJobObject(nint job, int infoClass, void* info, uint length);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool AssignProcessToJobObject(nint job, nint process);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool TerminateJobObject(nint job, uint exitCode);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint handle);
    }

    /// <summary>
    /// The editor process's own job for the games it starts (Windows), created on first use; null elsewhere. Never
    /// closed explicitly: the OS closes it when the editor process exits, however it exits, and kills the games.
    /// </summary>
    public static Job? GamesJob => LazyGamesJob.Value;

    private static readonly Lazy<Job?> LazyGamesJob = new(() => Job.Create(silentBreakaway: false));

    // ------------------------------------------------------------------ Linux parent death

    /// <summary>
    /// Linux: asks the kernel to send this (editor) process SIGTERM when the supervisor that started it dies, so it
    /// stops its games (<see cref="ProcessTracker"/> on process exit) instead of running on alone. If the supervisor
    /// is already gone, exits. Does nothing elsewhere or without a supervisor.
    /// </summary>
    public static void DieWithSupervisor()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (!int.TryParse(Environment.GetEnvironmentVariable(SupervisorPidVariable), out var supervisor) || supervisor <= 0) return;
        try
        {
            const int prSetPdeathsig = 1, sigTerm = 15;
            if (prctl(prSetPdeathsig, sigTerm, 0, 0, 0) != 0) return;
            if (getppid() != supervisor) Environment.Exit(1); // it died before the request took effect
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not glibc/musl as expected: the supervisor's children.json cleanup still applies.
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [LibraryImport("libc")]
    private static partial int getppid();

    // ------------------------------------------------------------------ children.json

    /// <summary>One recorded game process: its pid and start time (to tell it from a later process with the same pid).</summary>
    public sealed record Entry(int Pid, long StartedUtcTicks, string Name);

    /// <summary>Writes the record (atomically); an empty list deletes it.</summary>
    public static void Write(string file, IReadOnlyList<Entry> entries)
    {
        try
        {
            if (entries.Count == 0)
            {
                if (File.Exists(file)) File.Delete(file); // (File.Delete throws when the folder doesn't exist)
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries, YetiProject.Json));
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"YetiEditor: could not record the running games in {file}: {e.Message}");
        }
    }

    /// <summary>
    /// Kills the processes recorded in <paramref name="file"/> that still run (with their child processes), then
    /// deletes the record. Returns how many were killed. Called by the supervisor after an editor process exits.
    /// </summary>
    public static int KillRecorded(string file)
    {
        if (!File.Exists(file)) return 0;
        List<Entry>? entries = null;
        try { entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(file), YetiProject.Json); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"YetiEditor: unreadable {file}: {e.Message}");
        }
        var killed = 0;
        foreach (var entry in entries ?? [])
        {
            try
            {
                using var p = Process.GetProcessById(entry.Pid);
                if (Math.Abs(p.StartTime.ToUniversalTime().Ticks - entry.StartedUtcTicks) > TimeSpan.TicksPerSecond) continue; // pid reused
                if (p.HasExited) continue;
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
                killed++;
                Console.WriteLine($"YetiEditor: stopped {entry.Name} (pid {entry.Pid}), left running by the editor");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // Gone already, or not ours to touch.
            }
        }
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return killed;
    }
}
