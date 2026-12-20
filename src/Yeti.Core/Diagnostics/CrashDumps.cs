using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Yeti.Diagnostics;

/// <summary>
/// Writes a dump of this process into a report folder (CR2, D-075): <c>MiniDumpWriteDump</c> from dbghelp on Windows,
/// the runtime's own <c>createdump</c> on Linux, nothing on macOS. No library: dbghelp ships with Windows and
/// createdump with the .NET runtime (self-contained publishes include it).
/// </summary>
internal static class CrashDumps
{
    private static readonly Lock DbgHelpLock = new(); // dbghelp is single-threaded

    /// <summary>The dump's file name on this OS: <c>dump.dmp</c> (Windows) or <c>core.&lt;pid&gt;</c> (Linux).</summary>
    public static string FileName => OperatingSystem.IsWindows()
        ? "dump.dmp"
        : "core." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Writes the dump. Returns its full path, or null with <paramref name="error"/> saying why there is none. Never
    /// throws: a crash handler must get to write its report.
    /// </summary>
    public static string? Write(CrashDumpKind kind, string folder, TimeSpan timeout, out string? error)
    {
        error = null;
        if (kind == CrashDumpKind.None) return null;
        var path = Path.Combine(folder, FileName);
        try
        {
            if (OperatingSystem.IsWindows()) error = WriteWindows(kind, path);
            else if (OperatingSystem.IsLinux()) error = WriteLinux(kind, path, timeout);
            else error = "dumps aren't supported on this OS";
        }
        catch (Exception e)
        {
            error = e.GetType().Name + ": " + e.Message;
        }
        if (error == null && File.Exists(path)) return path;
        error ??= "no dump file was written";
        try
        {
            if (File.Exists(path)) File.Delete(path); // a partial dump only misleads
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Leave it; the error says the dump failed.
        }
        return null;
    }

    private static string? WriteWindows(CrashDumpKind kind, string path)
    {
        lock (DbgHelpLock)
        {
            using var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            // Non-zero only inside an exception filter or handler on the throwing thread; the dump then records it.
            var pointers = Marshal.GetExceptionPointers();
            var result = NativeMethods.WriteMiniDump(stream.SafeFileHandle, kind, pointers);
            return result == 0 ? null : "MiniDumpWriteDump failed: " + new Win32Exception(result).Message;
        }
    }

    private static string? WriteLinux(CrashDumpKind kind, string path, TimeSpan timeout)
    {
        var createdump = FindCreateDump();
        if (createdump == null) return "createdump wasn't found next to the runtime";
        var start = new ProcessStartInfo(createdump)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add(path);
        start.ArgumentList.Add(kind == CrashDumpKind.WithHeap ? "--withheap" : "--triage");
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var process = Process.Start(start);
        if (process == null) return "createdump didn't start";
        // The child attaches with ptrace; under Yama scope 1 it needs our permission, as the runtime gives its own.
        NativeMethods.AllowPtrace(process.Id);
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            return "createdump timed out after " + timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s";
        }
        process.WaitForExit();
        if (process.ExitCode == 0) return null;
        var text = (errors.Result + " " + output.Result).Trim();
        if (text.Length > 500) text = text[..500];
        return "createdump exited with " + process.ExitCode.ToString(CultureInfo.InvariantCulture)
            + " (ptrace may be refused: Yama scope 2 or 3, or a seccomp profile): " + text;
    }

    private static string? FindCreateDump()
    {
        foreach (var folder in new[] { RuntimeEnvironment.GetRuntimeDirectory(), AppContext.BaseDirectory })
        {
            if (string.IsNullOrEmpty(folder)) continue;
            var path = Path.Combine(folder, "createdump");
            if (File.Exists(path)) return path;
        }
        return null;
    }
}
