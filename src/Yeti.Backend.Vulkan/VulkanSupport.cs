using Microsoft.Extensions.Logging.Abstractions;
using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>What <see cref="VulkanSupport.Probe"/> found.</summary>
internal enum VulkanSupportLevel
{
    /// <summary>No Vulkan at all: no loader, no driver (no ICD), or no physical device. SDL3's Vulkan device can't run either.</summary>
    None,

    /// <summary>Vulkan works, but no GPU meets the native baseline (or the loader is below 1.3): SDL3's device may still run.</summary>
    BelowBaseline,

    /// <summary>A GPU meets the native baseline (design D7).</summary>
    Baseline,
}

/// <summary>The probe's verdict and why (the device it would pick, or what is missing).</summary>
internal readonly record struct VulkanSupportResult(VulkanSupportLevel Level, string Reason);

/// <summary>
/// The cheap check behind the default backend's choice (M23b, D-077): before any window exists, it loads the Vulkan
/// loader, creates an instance with no extensions or layers, reads each physical device and asks
/// <see cref="DevicePicker"/> (without the present check, which needs a window) whether one meets the baseline. Never throws.
/// </summary>
/// <remarks>
/// <para>
/// <b>The probe's instance is handed over</b> (the M23b review, the rare NVIDIA exit crash in <c>nvoglv64.dll_unloaded</c>).
/// Destroying the last instance makes the Khronos loader unload the drivers (ICDs), and the device's own instance loads
/// them again moments later. A driver thread started during the probe can outlive that first unload, and fault once the
/// driver is unloaded for good at exit. So with <c>keepInstance</c>, when a GPU meets the baseline (the native device
/// comes next), the probe keeps its instance, and with it the drivers, until <see cref="ReleaseProbeInstance"/>, which
/// <see cref="VulkanDevice.Create"/> calls once its own instance exists, so the drivers stay loaded from the probe to the
/// device's last destroy, with no unload in between. If no native device follows (a tool that only asks which backend is the default), the
/// instance stays until the process exits: a few kilobytes, and the drivers stay loaded.
/// </para>
/// </remarks>
internal static class VulkanSupport
{
    private static VulkanInstance? _probeInstance;

    /// <summary>
    /// Probes this machine. Start-up only, on the main thread. With <paramref name="keepInstance"/> and a GPU that meets
    /// the baseline, the probe's instance is kept until <see cref="ReleaseProbeInstance"/> (see the remarks).
    /// </summary>
    public static VulkanSupportResult Probe(bool keepInstance = false)
    {
        VulkanInstance? instance = null;
        try
        {
            instance = VulkanInstance.Create("Yeti backend probe", [], debug: false, syncValidation: false, NullLogger.Instance);
            var physical = VulkanProbe.Enumerate(instance);
            if (physical.Length == 0) return new VulkanSupportResult(VulkanSupportLevel.None, "Vulkan lists no physical device");
            var probed = new VulkanFeatureSet[physical.Length];
            for (var i = 0; i < physical.Length; i++) probed[i] = VulkanProbe.Read(instance, physical[i], VkSurfaceKHR.Null);
            var choice = DevicePicker.Pick(probed, present: false, Environment.GetEnvironmentVariable(DevicePicker.Variable));
            if (choice.Index < 0) return new VulkanSupportResult(VulkanSupportLevel.BelowBaseline, choice.Reason);
            if (keepInstance)
            {
                Interlocked.Exchange(ref _probeInstance, instance)?.Dispose();
                instance = null; // handed over: the finally block leaves it alone
            }
            return new VulkanSupportResult(VulkanSupportLevel.Baseline, $"{probed[choice.Index].Name}, {choice.Reason}");
        }
        catch (VulkanUnsupportedException e)
        {
            // A loader below 1.3 still runs Vulkan 1.0 drivers, which SDL3's device may take; the rest is no Vulkan at all.
            return new VulkanSupportResult(e.VulkanPresent ? VulkanSupportLevel.BelowBaseline : VulkanSupportLevel.None, e.Message);
        }
        catch (InvalidOperationException e)
        {
            // The driver refused the 1.3 instance for another reason: let SDL3's own check decide.
            return new VulkanSupportResult(VulkanSupportLevel.BelowBaseline, e.Message);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new VulkanSupportResult(VulkanSupportLevel.None, e.Message);
        }
        finally
        {
            instance?.Dispose();
        }
    }

    /// <summary>
    /// Destroys the instance a <see cref="Probe(bool)"/> kept, if any: once another instance holds the drivers (the
    /// native device's, right after it is created). Safe to call any number of times.
    /// </summary>
    public static void ReleaseProbeInstance() => Interlocked.Exchange(ref _probeInstance, null)?.Dispose();

    /// <summary>Whether a probe's instance is being kept (tests).</summary>
    internal static bool HoldsProbeInstance => Volatile.Read(ref _probeInstance) != null;
}
