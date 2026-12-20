using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Diagnostics;

/// <summary>The few OS calls crash reporting makes. Only the BCL and libraries that are part of the OS (D-075).</summary>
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
}
