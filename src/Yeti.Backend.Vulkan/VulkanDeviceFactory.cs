using Microsoft.Extensions.Logging;
using Yeti.Backend.Sdl3;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// Makes the GPU device for the native backend on SDL3's window (design D10's seam, <see cref="Sdl3DeviceFactory"/>).
/// </summary>
/// <remarks>
/// <para>
/// The native device core exists, but the v1 contract (<see cref="IGpuDevice"/>) on it is the next step's shim (M23 A3).
/// Until then this factory brings the native device up on the window, runs its self-test when one is asked for
/// (<see cref="DeviceSelfTest.Variable"/>), logs what it found, releases the window, and hands the frame loop to SDL3's
/// SDL_gpu device on the same window. A3 replaces the hand-over with the shim.
/// </para>
/// <para>
/// Below the native baseline (design D7), or without a Vulkan driver, it logs the reason and falls back to SDL_gpu:
/// the "reports unsupported so the app can fall back to SDL3" rule. Other failures fall back too, logged as errors, and
/// fail a self-test run.
/// </para>
/// </remarks>
internal static class VulkanDeviceFactory
{
#if DEBUG
    private const bool DebugBuild = true;
#else
    private const bool DebugBuild = false;
#endif

    /// <summary>The native device on <paramref name="window"/>, then (for now) SDL_gpu's device on it; see the remarks.</summary>
    public static IGpuDevice? Create(Sdl3WindowSurface window, in DeviceOptions options)
    {
        var log = Sdl3Platform.Log;
        var selfTest = DeviceSelfTest.Requested;
        VulkanDevice? native = null;
        try
        {
            native = VulkanDevice.Create(VulkanDeviceOptions.FromEnvironment(new Sdl3VulkanWindow(window), options.Debug || DebugBuild, options.AppName, log));
        }
        catch (VulkanUnsupportedException e)
        {
            log.LogWarning("Native Vulkan is not supported here ({Reason}); the vulkan backend falls back to SDL3's SDL_gpu device.", e.Message);
            if (selfTest) log.LogWarning("Native Vulkan device self-test: SKIPPED ({Reason})", e.Message);
        }
        catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            log.LogError(e, "The native Vulkan device failed to start; the vulkan backend falls back to SDL3's SDL_gpu device.");
            if (selfTest)
            {
                log.LogError("Native Vulkan device self-test: FAIL (the device did not start: {Error})", e.Message);
                Environment.ExitCode = 1;
            }
        }

        if (native != null)
        {
            using (native)
            {
                if (selfTest) RunSelfTest(native, log);
            }
            log.LogInformation("The native Vulkan device does not draw the engine yet; SDL3's SDL_gpu device renders on this window.");
        }
        return Sdl3GpuDevice.Create(window, options);
    }

    private static void RunSelfTest(VulkanDevice device, ILogger log)
    {
        SelfTestReport report;
        try
        {
            report = VulkanSelfTest.Run(device);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            report = new SelfTestReport();
            report.Check(false, "the self-test threw: " + e.Message);
        }
        log.LogInformation("Native Vulkan device self-test on {Device} ({Caps}): {Verdict}\n{Report}",
            device.Name, device.Caps.FlagsText(), report.Passed ? "PASS" : "FAIL", report);
        if (!report.Passed) Environment.ExitCode = 1;
    }
}
