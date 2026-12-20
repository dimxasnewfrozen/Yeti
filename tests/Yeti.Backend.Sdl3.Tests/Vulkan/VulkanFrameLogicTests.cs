using Vortice.Vulkan;
using Yeti.Backend.Vulkan;
using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A2 (D-077): the native device's pure frame logic, with no GPU: frames in flight on the timeline, deferred
/// destruction ordered by timeline values, timestamp arithmetic, and the swapchain's extent, present mode, image count
/// and format choices.
/// </summary>
public class VulkanFrameLogicTests
{
    [Fact]
    public void Two_frames_in_flight_alternate_slots_and_wait_for_the_frame_two_back()
    {
        var pacing = new FramePacing();
        Assert.Equal(2, FramePacing.FramesInFlight);
        Assert.Equal((0, 0UL, 1UL), (pacing.Slot, pacing.WaitValue, pacing.NextValue)); // frame 0: nothing to wait for
        Assert.Equal(1UL, pacing.SubmitFrame());
        Assert.Equal((1, 0UL), (pacing.Slot, pacing.WaitValue));                          // frame 1: its slot is fresh
        Assert.Equal(2UL, pacing.SubmitFrame());
        Assert.Equal((0, 1UL), (pacing.Slot, pacing.WaitValue));                          // frame 2 waits for frame 0
        Assert.Equal(3UL, pacing.SubmitFrame());
        Assert.Equal((1, 2UL), (pacing.Slot, pacing.WaitValue));                          // frame 3 waits for frame 1
        Assert.Equal(3L, pacing.Frame);
    }

    [Fact]
    public void Load_batches_take_timeline_values_without_moving_the_frame()
    {
        var pacing = new FramePacing();
        pacing.SubmitFrame();               // frame 0 → 1
        Assert.Equal(2UL, pacing.SubmitBatch()); // an upload batch → 2
        Assert.Equal(1L, pacing.Frame);
        pacing.SubmitFrame();               // frame 1 → 3
        Assert.Equal((0, 1UL), (pacing.Slot, pacing.WaitValue));
        Assert.Equal(3UL, pacing.SlotValue(1));
        Assert.Equal(4UL, pacing.NextValue);
    }

    [Fact]
    public void Deferred_objects_are_released_in_order_once_the_timeline_reaches_their_value()
    {
        var queue = new DeferredQueue<int>();
        queue.Enqueue(1, 10);
        queue.Enqueue(2, 20);
        queue.Enqueue(2, 21);
        queue.Enqueue(4, 40);
        Assert.False(queue.TryDequeue(0, out _));
        Assert.True(queue.TryDequeue(1, out var a) && a == 10);
        Assert.False(queue.TryDequeue(1, out _));
        Assert.True(queue.TryDequeue(3, out var b) && b == 20);
        Assert.True(queue.TryDequeue(3, out var c) && c == 21);
        Assert.False(queue.TryDequeue(3, out _)); // 40 waits for value 4
        Assert.Equal(4UL, queue.NextValue);
        Assert.True(queue.TryDequeue(ulong.MaxValue, out var d) && d == 40);
        Assert.Equal(0, queue.Count);
        Assert.Null(queue.NextValue);
    }

    [Fact]
    public void A_lower_value_after_a_higher_one_is_held_back_to_keep_the_queue_in_order()
    {
        var queue = new DeferredQueue<int>();
        queue.Enqueue(5, 1);
        queue.Enqueue(3, 2); // destroyed later but keyed lower: released no earlier than the one before it
        Assert.False(queue.TryDequeue(4, out _));
        Assert.True(queue.TryDequeue(5, out var first) && first == 1);
        Assert.True(queue.TryDequeue(5, out var second) && second == 2);
    }

    [Fact]
    public void The_queue_grows_past_its_ring_and_keeps_the_order()
    {
        var queue = new DeferredQueue<int>();
        for (var i = 0; i < 10; i++) queue.Enqueue((ulong)i, i);
        for (var i = 0; i < 5; i++) Assert.True(queue.TryDequeue(100, out _)); // the head moves, so the ring wraps below
        for (var i = 10; i < 200; i++) queue.Enqueue((ulong)i, i);
        var released = new List<int>();
        while (queue.TryDequeue(ulong.MaxValue, out var item)) released.Add(item);
        Assert.Equal(Enumerable.Range(5, 195), released);
    }

    [Fact]
    public void A_steady_enqueue_and_release_loop_allocates_nothing()
    {
        var queue = new DeferredQueue<long>();
        for (var i = 0; i < 100; i++) { queue.Enqueue((ulong)i, i); queue.TryDequeue((ulong)i, out _); } // warm up
        var next = 100;
        Allocations.AssertNone(() =>
        {
            for (var i = 0; i < 1000; i++, next++) { queue.Enqueue((ulong)next, next); queue.TryDequeue((ulong)(next - 1), out _); }
        });
    }

    [Fact]
    public void Timestamps_mask_their_valid_bits_and_scale_by_the_period()
    {
        Assert.Equal(ulong.MaxValue, TimestampMath.Mask(64));
        Assert.Equal(0xFFFFFFFFFFFFFUL, TimestampMath.Mask(52));
        Assert.Equal(0UL, TimestampMath.Mask(0));
        Assert.Equal(1000UL, TimestampMath.ToNanoseconds(1000, 64, 1f));
        Assert.Equal(52UL, TimestampMath.ToNanoseconds(1, 64, 52.08f)); // lavapipe-style periods round down
        Assert.Equal(15UL, TimestampMath.ToNanoseconds(0xFF0000000000000FUL, 52, 1f)); // bits above the valid ones are noise
        // Across a wrap of 36 valid bits: end < start, but the elapsed time is small.
        var start = (1UL << 36) - 10;
        Assert.Equal(30UL, TimestampMath.Elapsed(start, 20, 36, 1f));
    }

    private static VkSurfaceCapabilitiesKHR Caps(uint currentW, uint currentH, uint minImages = 2, uint maxImages = 8) => new()
    {
        minImageCount = minImages,
        maxImageCount = maxImages,
        currentExtent = new VkExtent2D(currentW, currentH),
        minImageExtent = new VkExtent2D(1, 1),
        maxImageExtent = new VkExtent2D(4096, 4096),
    };

    [Fact]
    public void The_extent_is_the_surfaces_when_it_fixes_one()
    {
        Assert.Equal((1280u, 720u), SwapchainPolicy.Extent(Caps(1280, 720), 1920, 1080)); // Windows, X11: the surface decides
        Assert.Equal((0u, 0u), SwapchainPolicy.Extent(Caps(0, 0), 1280, 720));            // minimised on Windows
    }

    [Fact]
    public void Otherwise_the_extent_is_the_windows_pixels_clamped_to_the_surface()
    {
        const uint undefined = uint.MaxValue; // Wayland, the headless surface: the app decides
        Assert.Equal((2560u, 1440u), SwapchainPolicy.Extent(Caps(undefined, undefined), 2560, 1440)); // DPI: pixels, not points
        Assert.Equal((4096u, 4096u), SwapchainPolicy.Extent(Caps(undefined, undefined), 8000, 5000));
        Assert.Equal((0u, 0u), SwapchainPolicy.Extent(Caps(undefined, undefined), 0, 720));
    }

    [Fact]
    public void Vsync_presents_fifo_and_without_it_mailbox_then_immediate()
    {
        VkPresentModeKHR[] all = [VkPresentModeKHR.Fifo, VkPresentModeKHR.FifoRelaxed, VkPresentModeKHR.Mailbox, VkPresentModeKHR.Immediate];
        Assert.Equal(VkPresentModeKHR.Fifo, SwapchainPolicy.PresentMode(true, all));
        Assert.Equal(VkPresentModeKHR.Mailbox, SwapchainPolicy.PresentMode(false, all));
        Assert.Equal(VkPresentModeKHR.Immediate, SwapchainPolicy.PresentMode(false, [VkPresentModeKHR.Fifo, VkPresentModeKHR.Immediate]));
        Assert.Equal(VkPresentModeKHR.Fifo, SwapchainPolicy.PresentMode(false, [VkPresentModeKHR.Fifo]));
    }

    [Fact]
    public void One_image_more_than_the_minimum_within_the_maximum()
    {
        Assert.Equal(3u, SwapchainPolicy.ImageCount(2, 8));
        Assert.Equal(3u, SwapchainPolicy.ImageCount(3, 3));
        Assert.Equal(4u, SwapchainPolicy.ImageCount(3, 0)); // 0: no maximum
    }

    [Fact]
    public void The_format_is_8_bit_unorm_in_srgb_colour_space_or_the_first_offered()
    {
        VkSurfaceFormatKHR[] nvidia = [new(VkFormat.B8G8R8A8Srgb, VkColorSpaceKHR.SrgbNonLinear), new(VkFormat.B8G8R8A8Unorm, VkColorSpaceKHR.SrgbNonLinear)];
        Assert.Equal(1, SwapchainPolicy.Format(nvidia));
        Assert.Equal(0, SwapchainPolicy.Format([new VkSurfaceFormatKHR(VkFormat.R8G8B8A8Unorm, VkColorSpaceKHR.SrgbNonLinear)]));
        Assert.Equal(0, SwapchainPolicy.Format([new VkSurfaceFormatKHR(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.SrgbNonLinear)]));
        Assert.Equal(-1, SwapchainPolicy.Format([]));
    }
}
