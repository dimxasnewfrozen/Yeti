using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Backend.Vulkan;
using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A2 (D-077): the native device on a real GPU, without a window: the caps report, VMA, an off-screen clear read
/// back, timestamps, deferred destruction and the frame loop. Skipped where there is no Vulkan driver or no GPU meets the
/// baseline. In the SDL3 device collection, so never beside another real device (debug Vulkan devices created at once
/// could hang the driver, M22 S9). With the validation layers installed (Debug), any validation error fails the test.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class VulkanDeviceTests
{
    private static VulkanDevice Make(string? pipelineCache = null)
    {
        try
        {
            return VulkanDevice.Create(new VulkanDeviceOptions { Debug = true, AppName = "Yeti tests", PipelineCacheFile = pipelineCache });
        }
        catch (VulkanUnsupportedException e)
        {
            Assert.Skip("No native Vulkan device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
    }

    private static void AssertPassed(SelfTestReport report, VulkanDevice device)
    {
        Assert.True(report.Passed, report.ToString());
        Assert.True(device.Instance.ValidationErrors == 0, $"{device.Instance.ValidationErrors} Vulkan validation errors (see the log)");
    }

    [Fact]
    public void A_headless_device_meets_the_baseline_and_reports_its_caps()
    {
        using var device = Make();
        var report = new SelfTestReport();
        VulkanSelfTest.Describe(device, report);
        AssertPassed(report, device);
        Assert.Null(device.Swapchain);
        Assert.False(string.IsNullOrEmpty(device.Name));
        Assert.True(device.Caps.Has(NativeCaps.Bindless | NativeCaps.DeviceAddress | NativeCaps.DrawIndirectCount), device.Caps.FlagsText());
        Assert.True(device.Caps.MaxTextureSize >= 4096);
        Assert.True(device.Caps.MaxPushConstantBytes >= 128);
    }

    [Fact]
    public void VMA_allocates_and_frees_gpu_and_mapped_buffers()
    {
        using var device = Make();
        var report = new SelfTestReport();
        VulkanSelfTest.Allocation(device, report);
        AssertPassed(report, device);
    }

    [Fact]
    public void An_off_screen_clear_with_dynamic_rendering_reads_back_its_colour()
    {
        using var device = Make();
        var report = new SelfTestReport();
        VulkanSelfTest.OffscreenClear(device, report);
        device.WaitIdle();
        AssertPassed(report, device);
        Assert.Equal(0, device.PendingReleases);
    }

    [Fact]
    public void Timestamps_round_trip_directly_and_through_the_frame_loop_with_no_wait()
    {
        using var device = Make();
        if (!device.Caps.Has(NativeCaps.Timestamps)) Assert.Skip($"{device.Name} has no GPU timestamps.");
        var report = new SelfTestReport();
        VulkanSelfTest.TimestampRoundTrip(device, report);
        AssertPassed(report, device);
    }

    [Fact]
    public void A_buffer_destroyed_in_a_frame_is_held_until_that_frames_timeline_value()
    {
        using var device = Make();
        var report = new SelfTestReport();
        VulkanSelfTest.DeferredDestruction(device, report);
        AssertPassed(report, device);
    }

    [Fact]
    public void Headless_frames_go_through_the_timeline_and_a_steady_frame_allocates_nothing()
    {
        using var device = Make();
        var report = new SelfTestReport();
        VulkanSelfTest.FrameLoop(device, report, frames: 4);
        AssertPassed(report, device);
        Assert.Equal(4L, device.Frame);

        void Frames()
        {
            for (var i = 0; i < 8; i++)
            {
                if (device.BeginFrame(64, 64) is not { } frame) continue;
                device.WriteTimestamp(1);
                device.ClearSwapchain(frame, 0, 0, 0, 1);
                device.WriteTimestamp(2);
                device.EndFrame();
            }
        }
        Action run = Frames;
        run(); // warm up
        Allocations.AssertNone(run);
        device.WaitIdle();
        Assert.Equal(0, device.Instance.ValidationErrors);
    }

    [Fact]
    public void A_failure_after_device_creation_destroys_the_surface_so_sdl3_can_claim_the_window()
    {
        var platform = new Sdl3Platform();
        try
        {
            try
            {
                platform.Window.Create(new WindowOptions("Yeti native fallback", 320, 180, Resizable: false, VSync: false, MsaaSamples: 0,
                    ExitOnEscape: false, ScaleWithDpi: false, Maximized: false), NullLogger.Instance);
            }
            catch (InvalidOperationException e)
            {
                Assert.Skip("No SDL3 window here: " + e.Message);
            }
            VulkanDevice? failed = null;
            var options = new VulkanDeviceOptions
            {
                Window = new Sdl3VulkanWindow(platform.Surface),
                Debug = true,
                AppName = "Yeti tests",
                AfterLogicalDevice = device =>
                {
                    failed = device;
                    throw new InvalidOperationException("injected failure after vkCreateDevice");
                },
            };
            try
            {
                VulkanDevice.Create(options).Dispose();
                Assert.Fail("The injected failure didn't stop the device.");
            }
            catch (VulkanUnsupportedException e)
            {
                Assert.Skip("No native Vulkan device here: " + e.Message);
            }
            catch (InvalidOperationException e) when (e.Message.Contains("injected", StringComparison.Ordinal))
            {
            }

            // The surface went before the instance (no swapchain had taken it), and SDL_gpu claims the window.
            Assert.NotNull(failed);
            Assert.True(failed!.SurfaceDestroyed);
            Assert.False(failed.HasSurface);
            Assert.Equal(0, failed.Instance.ValidationErrors);
            using var fallback = Sdl3GpuDevice.Create(platform.Surface, new DeviceOptions());
            Assert.NotNull(fallback);
        }
        finally
        {
            platform.Dispose();
        }
    }

    [Fact]
    public void A_pipeline_cache_with_a_corrupt_body_starts_empty_and_is_rewritten()
    {
        var directory = Path.Combine(Path.GetTempPath(), "yeti-pipeline-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "vulkan-pipelines.bin");
        try
        {
            // This GPU's header, so the file is handed to the driver, then a body of garbage.
            using (var probe = Make())
            {
                var header = PipelineCacheHeader.Of(probe.InstanceApi, probe.PhysicalDevice);
                var corrupt = new byte[header.Length + 4096];
                header.CopyTo(corrupt, 0);
                new Random(7).NextBytes(corrupt.AsSpan(header.Length));
                corrupt[header.Length] = 0xFF; // past the header: no valid entry layout
                File.WriteAllBytes(file, corrupt);
            }

            using (var device = Make(file))
            {
                Assert.True(device.PipelineCache.IsNotNull); // created either way: from the data, or empty after a rejection
                Assert.Equal(0, device.Instance.ValidationErrors);
            }

            // Saved through a per-process temporary file, renamed into place: the file is a valid cache of this GPU again.
            Assert.EndsWith($".{Environment.ProcessId}.tmp", VulkanDevice.TemporaryCacheFile(file), StringComparison.Ordinal);
            Assert.False(File.Exists(VulkanDevice.TemporaryCacheFile(file)));
            using var again = Make(file);
            Assert.False(again.PipelineCacheRejected);
            Assert.True(PipelineCacheHeader.Matches(File.ReadAllBytes(file), PipelineCacheHeader.Of(again.InstanceApi, again.PhysicalDevice)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
