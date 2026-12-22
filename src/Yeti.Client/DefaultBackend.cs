using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client;

/// <summary>How much Vulkan the machine has, for <see cref="DefaultBackend.Choose"/> (the native probe's verdict).</summary>
internal enum NativeVulkan
{
    /// <summary>No Vulkan loader, driver or GPU.</summary>
    None,

    /// <summary>Vulkan works, but no GPU meets the native baseline.</summary>
    BelowBaseline,

    /// <summary>A GPU meets the native baseline.</summary>
    Baseline,
}

/// <summary>The native probe's result: the verdict and why.</summary>
internal readonly record struct NativeProbe(NativeVulkan Level, string Reason);

/// <summary>SDL3's GPU probe's result: whether SDL can create its device (Vulkan, or Metal on macOS) and why.</summary>
internal readonly record struct Sdl3Probe(bool Supported, string Reason);

/// <summary>
/// The default backend's choice: its name (<see cref="ClientBackends"/>), why, whether it is a fallback worth a warning,
/// and the graphics API it means.
/// </summary>
internal readonly record struct BackendChoice(string Name, string Reason, bool Degraded, string Api)
{
    /// <summary>The line the client logs at startup, e.g. "No Vulkan driver (...): using raylib (OpenGL 3.3)".</summary>
    public string LogLine => $"{Reason}: using {Name} ({Api})";
}

/// <summary>
/// The engine's default client backend, the one factory everything that needs it goes through (M23b B0a, D-077 Q4):
/// <see cref="ClientPlugin"/> when <c>WindowConfig.Backend</c> is null, the CPU importers loaders use without a plugin
/// (<c>GpuInterop.Importers</c>), and the backends <see cref="ClientBackends"/> registers.
/// </summary>
/// <remarks>
/// The default is a chain, decided once per process before any window opens (<see cref="Choose"/>):
/// <list type="number">
/// <item><b>Native Vulkan</b> (Windows and Linux) when a GPU meets its baseline. If its device still fails on the
/// window, it runs SDL3's device on the same window (<c>VulkanDeviceFactory</c>).</item>
/// <item><b>SDL3</b> (SDL_gpu on Vulkan; Metal on macOS) when SDL can create its device: below the native baseline,
/// and on macOS.</item>
/// <item><b>raylib</b> (OpenGL 3.3, frozen) otherwise: no Vulkan driver (some VMs, remote desktop sessions, old GPUs,
/// CI's software GL), or no Metal device.</item>
/// </list>
/// The probes are the gate: SDL3's device failing on the window after its probe passed stops the game with SDL's error,
/// because raylib needs a window of its own. A backend the game or the player names is never switched.
/// </remarks>
internal static class DefaultBackend
{
    private const string OpenGl = "OpenGL 3.3";

    private static readonly Lazy<BackendChoice> Probed = new(() => Choose(OperatingSystem.IsMacOS(), ProbeNative, ProbeSdl3));

    /// <summary>The default backend's name on this machine: <c>"vulkan"</c>, <c>"sdl3"</c> or <c>"raylib"</c> (probes once per process).</summary>
    public static string Name => Probed.Value.Name;

    /// <summary>This machine's choice (probes once per process).</summary>
    public static BackendChoice Choice => Probed.Value;

    /// <summary>
    /// The decision, pure: native Vulkan when a GPU meets its baseline (never on macOS); else SDL3 when its device can
    /// run; else raylib. The probes run lazily, only as far as needed; one that throws counts as "not supported".
    /// </summary>
    public static BackendChoice Choose(bool macOS, Func<NativeProbe> native, Func<Sdl3Probe> sdl3)
    {
        if (macOS)
        {
            var metal = Safe(sdl3);
            return metal.Supported
                ? new BackendChoice(ClientBackends.Sdl3, "macOS", Degraded: false, "Metal")
                : new BackendChoice(ClientBackends.Raylib, $"No Metal GPU device ({metal.Reason})", Degraded: true, OpenGl);
        }
        NativeProbe vk;
        try { vk = native(); }
        catch (Exception e) { vk = new NativeProbe(NativeVulkan.None, e.Message); }
        switch (vk.Level)
        {
            case NativeVulkan.Baseline:
                return new BackendChoice(ClientBackends.Vulkan, $"Vulkan GPU meets the native baseline ({vk.Reason})", Degraded: false, "native Vulkan 1.3");
            case NativeVulkan.None:
                return new BackendChoice(ClientBackends.Raylib, $"No Vulkan driver ({vk.Reason})", Degraded: true, OpenGl);
            default:
                var sdl = Safe(sdl3);
                return sdl.Supported
                    ? new BackendChoice(ClientBackends.Sdl3, $"Vulkan GPU below the native baseline ({vk.Reason})", Degraded: false, "SDL_gpu on Vulkan")
                    : new BackendChoice(ClientBackends.Raylib, $"Vulkan GPU below the native baseline ({vk.Reason}) and SDL3's device can't run ({sdl.Reason})", Degraded: true, OpenGl);
        }

        static Sdl3Probe Safe(Func<Sdl3Probe> probe)
        {
            try { return probe(); }
            catch (Exception e) { return new Sdl3Probe(false, e.Message); }
        }
    }

    /// <summary>
    /// Creates the default backend for this machine and logs one line saying which and why. Never inlined, so an app
    /// that picks another backend doesn't load the default's assemblies (or probe) for it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ClientBackend Create(ILogger? log = null) => Create(Probed.Value, log);

    /// <summary>Creates the backend <paramref name="choice"/> names and logs it.</summary>
    internal static ClientBackend Create(BackendChoice choice, ILogger? log)
    {
        if (log != null)
        {
            if (choice.Degraded) log.LogWarning("{Choice}", choice.LogLine);
            else log.LogInformation("{Choice}", choice.LogLine);
        }
        return choice.Name switch
        {
            ClientBackends.Vulkan => CreateVulkan(),
            ClientBackends.Sdl3 => CreateSdl3(),
            _ => CreateRaylib(),
        };
    }

    /// <summary>
    /// The CPU importers a loader uses without a plugin (tests): SDL3's (raylib's decoders, C# glTF/OBJ), which the
    /// native and SDL3 backends share, with no probe. <see cref="ClientPlugin"/> installs its backend's own.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IAssetImporters CreateImporters() => CreateSdl3().CreateImporters()!;

    /// <summary>The SDL3 backend (registered by name for the graphics settings).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ClientBackend CreateSdl3() => Backend.Sdl3.Sdl3Backend.Create();

    /// <summary>The native Vulkan backend (registered by name for the graphics settings).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ClientBackend CreateVulkan() => Backend.Vulkan.VulkanBackend.Create();

    /// <summary>The raylib backend (OpenGL 3.3, frozen; registered by name for the graphics settings).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ClientBackend CreateRaylib() => Backend.Raylib.RaylibBackend.Create();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeProbe ProbeNative()
    {
        var result = Backend.Vulkan.VulkanSupport.Probe(keepInstance: true); // the native device takes over its drivers (VulkanSupport's remarks)
        return new NativeProbe(result.Level switch
        {
            Backend.Vulkan.VulkanSupportLevel.Baseline => NativeVulkan.Baseline,
            Backend.Vulkan.VulkanSupportLevel.BelowBaseline => NativeVulkan.BelowBaseline,
            _ => NativeVulkan.None,
        }, result.Reason);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Sdl3Probe ProbeSdl3()
    {
        var (supported, reason) = Backend.Sdl3.Sdl3GpuSupport.Probe();
        return new Sdl3Probe(supported, reason);
    }
}
