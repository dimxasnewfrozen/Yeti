using System.Reflection;
using System.Runtime.InteropServices;

namespace Yeti.Diagnostics;

/// <summary>
/// The machine and process facts in a crash report. No user name, machine name, command line or environment
/// variables, ever; paths under the user's home folder are shortened to <c>~</c> (<see cref="Privacy.Shorten(string)"/>).
/// </summary>
internal sealed record SystemInfo
{
    public string YetiVersion { get; init; } = "";
    public string DotNet { get; init; } = "";
    public string Os { get; init; } = "";
    public string OsArchitecture { get; init; } = "";
    public string ProcessArchitecture { get; init; } = "";
    public string Cpu { get; init; } = "";
    public int Cores { get; init; }
    public long MemoryBytes { get; init; }
    public int ProcessId { get; init; }
    public double UptimeSeconds { get; init; }
    public long WorkingSetBytes { get; init; }
    public long Frame { get; init; }
    public long FixedTick { get; init; }
    public IReadOnlyList<string> Scenes { get; init; } = [];

    private static SystemInfo? _machine;

    /// <summary>
    /// The facts that don't change while the process runs, read once and cached (the CPU name reads the registry or
    /// <c>/proc</c>). Called when crash reporting arms, so the crash handler itself reads nothing.
    /// </summary>
    public static SystemInfo Machine => _machine ??= ReadMachine();

    private static SystemInfo ReadMachine() => new()
    {
        YetiVersion = VersionOf(typeof(App).Assembly),
        DotNet = RuntimeInformation.FrameworkDescription,
        Os = RuntimeInformation.OSDescription,
        OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
        ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
        Cpu = ReadCpuName(),
        Cores = Environment.ProcessorCount,
        MemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
        ProcessId = Environment.ProcessId,
    };

    /// <summary>An assembly's informational version (without a source-link <c>+commit</c> suffix), else its version.</summary>
    public static string VersionOf(Assembly? assembly)
    {
        if (assembly == null) return "";
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(informational))
        {
            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? informational[..plus] : informational;
        }
        return assembly.GetName().Version?.ToString() ?? "";
    }

    private static string ReadCpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "";
            }
            if (OperatingSystem.IsLinux())
            {
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                {
                    // x86: "model name"; some ARM kernels: "Hardware" or "Processor".
                    if (!line.StartsWith("model name", StringComparison.Ordinal) && !line.StartsWith("Hardware", StringComparison.Ordinal)) continue;
                    var colon = line.IndexOf(':', StringComparison.Ordinal);
                    if (colon > 0) return line[(colon + 1)..].Trim();
                }
                return "";
            }
            if (OperatingSystem.IsMacOS()) return NativeMethods.MacCpuBrand();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return "";
    }
}

/// <summary>Keeps personal details out of reports.</summary>
internal static class Privacy
{
    private static readonly string Home = ReadHome();

    private static string ReadHome()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        return home.Length > 1 ? home.TrimEnd('/', '\\') : "";
    }

    /// <summary>Replaces the user's home folder (which usually holds the user name) with <c>~</c>.</summary>
    public static string Shorten(string text) => Shorten(text, Home);

    internal static string Shorten(string text, string home)
    {
        if (home.Length == 0 || string.IsNullOrEmpty(text)) return text;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var result = text.Replace(home, "~", comparison);
        // Windows paths also appear with forward slashes (file URIs, some stack traces).
        if (home.Contains('\\', StringComparison.Ordinal))
            result = result.Replace(home.Replace('\\', '/'), "~", comparison);
        return result;
    }

    public static string? ShortenOrNull(string? text) => text == null ? null : Shorten(text);
}
