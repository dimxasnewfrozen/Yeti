using Microsoft.Extensions.Logging;
using Yeti.Backend.Sdl3;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// Makes the GPU device for the native backend on SDL3's window (design D10's seam, <see cref="Sdl3DeviceFactory"/>).
/// </summary>
/// <remarks>
/// <para>
/// It brings the native device up on the window, runs its own self-test first when one is asked for
/// (<see cref="DeviceSelfTest.Variable"/>; the client runner then runs the device and contract v2 self-tests on the
/// returned device, the device self-test with v2 twins of its programs since M23b B5c part 2), and returns the GPU device
/// on it (<see cref="VulkanGpuDevice"/>, M23 A3), so the engine renders natively.
/// </para>
/// <para>
/// Below the native baseline (design D7), or without a Vulkan driver, it logs the reason and falls back to SDL3's
/// SDL_gpu device on the same window: the "reports unsupported so the app can fall back to SDL3" rule. Other failures
/// fall back too, logged as errors, and fail a self-test run.
/// </para>
/// </remarks>
internal static class VulkanDeviceFactory
{
#if DEBUG
    private const bool DebugBuild = true;
#else
    private const bool DebugBuild = false;
#endif

    /// <summary>The file name of the persistent pipeline cache, next to the shader cache.</summary>
    internal const string PipelineCacheFileName = "vulkan-pipelines.bin";

    /// <summary>The native device on <paramref name="window"/> and its GPU device (<see cref="VulkanGpuDevice"/>), or SDL3's device when native Vulkan can't run here.</summary>
    public static IGpuDevice? Create(Sdl3WindowSurface window, in DeviceOptions options)
    {
        var log = Sdl3Platform.Log;
        var selfTest = DeviceSelfTest.Requested;
        VulkanDevice? native = null;
        try
        {
            var cache = VulkanGpuDevice.ShaderCacheDirectory(options);
            native = VulkanDevice.Create(VulkanDeviceOptions.FromEnvironment(new Sdl3VulkanWindow(window), options.Debug || DebugBuild, options.AppName, log) with
            {
                PipelineCacheFile = cache == null ? null : Path.Combine(cache, PipelineCacheFileName),
                TimestampsPerFrame = options.TimestampCapacity,
            });
            if (selfTest) RunSelfTest(native, log);
            var device = new VulkanGpuDevice(native, new Sdl3VulkanWindow(window), options);
            native = null; // owned by the GPU device now
            return device;
        }
        catch (VulkanUnsupportedException e)
        {
            log.LogWarning("Native Vulkan is not supported here ({Reason}); the vulkan backend falls back to SDL3's SDL_gpu device.", e.Message);
            if (selfTest) log.LogWarning("Native Vulkan device self-test: SKIPPED ({Reason})", e.Message);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or DllNotFoundException or EntryPointNotFoundException)
        {
            log.LogError(e, "The native Vulkan device failed to start; the vulkan backend falls back to SDL3's SDL_gpu device.");
            if (selfTest)
            {
                log.LogError("Native Vulkan device self-test: FAIL (the device did not start: {Error})", e.Message);
                Environment.ExitCode = 1;
            }
        }
        native?.Dispose(); // releases the window's surface, so SDL_gpu can claim the window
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
