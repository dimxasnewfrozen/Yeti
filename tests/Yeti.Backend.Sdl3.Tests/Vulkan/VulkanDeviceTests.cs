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
    private static VulkanDevice Make()
    {
        try
        {
            return VulkanDevice.Create(new VulkanDeviceOptions { Debug = true, AppName = "Yeti tests" });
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
}
