using System.Reflection;
using System.Runtime.InteropServices;

namespace Yeti.Import;

/// <summary>Finds the import packages' native libraries.</summary>
internal static class NativeLibraries
{
    /// <summary>
    /// Loads <paramref name="library"/> from <c>runtimes/&lt;rid&gt;/native/</c> next to <paramref name="assembly"/> (a project
    /// reference or a RID-less build copies it there) or from the app folder. Returns 0 when it isn't there, so the runtime's
    /// own probing (a published app's deps.json) goes on.
    /// </summary>
    public static nint Load(string library, Assembly assembly)
    {
        var file = OperatingSystem.IsWindows() ? library + ".dll" : OperatingSystem.IsMacOS() ? $"lib{library}.dylib" : $"lib{library}.so";
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        var rid = (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + "-" + arch;
        foreach (var dir in new[] { Path.GetDirectoryName(assembly.Location), AppContext.BaseDirectory })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            foreach (var candidate in new[] { Path.Combine(dir, "runtimes", rid, "native", file), Path.Combine(dir, file) })
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle)) return handle;
        }
        return 0;
    }
}
