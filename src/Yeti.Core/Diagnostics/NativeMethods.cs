using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yeti.Diagnostics;

/// <summary>The few OS calls crash reporting makes. Only the BCL and libraries that are part of the OS.</summary>
internal static unsafe partial class NativeMethods
{
    /// <summary>macOS: <c>sysctlbyname("machdep.cpu.brand_string")</c>.</summary>
    public static string MacCpuBrand()
    {
        var buffer = stackalloc byte[256];
        nuint length = 256;
        if (SysctlByName("machdep.cpu.brand_string", buffer, ref length, null, 0) != 0 || length == 0) return "";
        var count = (int)length;
        while (count > 0 && buffer[count - 1] == 0) count--;
        return Encoding.UTF8.GetString(buffer, count).Trim();
    }

    [LibraryImport("libc", EntryPoint = "sysctlbyname", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SysctlByName(string name, byte* oldp, ref nuint oldlenp, void* newp, nuint newlen);

    // ------------------------------------------------------------------ Windows: dbghelp (System32 on every Windows)

    /// <summary>The MINIDUMP_TYPE flags for a dump kind.</summary>
    public static uint MiniDumpType(CrashDumpKind kind)
    {
        const uint withIndirectlyReferencedMemory = 0x40, withUnloadedModules = 0x20, withThreadInfo = 0x1000;
        const uint withPrivateReadWriteMemory = 0x200;
        var flags = withThreadInfo | withUnloadedModules | withIndirectlyReferencedMemory;
        return kind == CrashDumpKind.WithHeap ? flags | withPrivateReadWriteMemory : flags;
    }

    /// <summary>Writes a minidump of this process; returns the Win32 error, or 0.</summary>
    public static int WriteMiniDump(SafeFileHandle file, CrashDumpKind kind, nint exceptionPointers)
    {
        var info = new MiniDumpExceptionInformation { ThreadId = GetCurrentThreadId(), ExceptionPointers = exceptionPointers, ClientPointers = 0 };
        var ok = MiniDumpWriteDump(GetCurrentProcess(), (uint)Environment.ProcessId, file, MiniDumpType(kind),
            exceptionPointers != 0 ? &info : null, 0, 0);
        return ok ? 0 : Marshal.GetLastPInvokeError();
    }

    // MINIDUMP_EXCEPTION_INFORMATION is declared under pshpack4.h: 4-byte packing, 16 bytes on 64-bit.
    /// <summary>dbghelp's <c>MINIDUMP_EXCEPTION_INFORMATION</c>.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MiniDumpExceptionInformation
    {
        public uint ThreadId;
        public nint ExceptionPointers;
        public int ClientPointers;
    }

    [LibraryImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MiniDumpWriteDump(nint process, uint processId, SafeFileHandle file, uint dumpType,
        MiniDumpExceptionInformation* exceptionParam, nint userStreamParam, nint callbackParam);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    // ------------------------------------------------------------------ Linux: prctl

    private const int PrSetPtracer = 0x59616d61; // PR_SET_PTRACER ("Yama")

    /// <summary>
    /// Lets <paramref name="processId"/> ptrace this process under Yama's scope 1 (the default on Ubuntu and others), as
    /// the runtime does for its own createdump. Returns false where Yama isn't present or refuses (scopes 2 and 3).
    /// </summary>
    public static bool AllowPtrace(int processId) => Prctl(PrSetPtracer, (nuint)processId, 0, 0, 0) == 0;

    [LibraryImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static partial int Prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
