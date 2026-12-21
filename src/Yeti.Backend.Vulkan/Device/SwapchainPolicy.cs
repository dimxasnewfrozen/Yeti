using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The swapchain's choices, as pure functions of what the surface reports (design D4): present mode, extent, image count
/// and format.
/// </summary>
internal static class SwapchainPolicy
{
    /// <summary>
    /// FIFO with vsync (always available). Without vsync: mailbox, then immediate, then FIFO, as the SDL3 backend does
    /// since M21 (D-075).
    /// </summary>
    public static VkPresentModeKHR PresentMode(bool vsync, ReadOnlySpan<VkPresentModeKHR> available)
    {
        if (vsync) return VkPresentModeKHR.Fifo;
        if (available.Contains(VkPresentModeKHR.Mailbox)) return VkPresentModeKHR.Mailbox;
        if (available.Contains(VkPresentModeKHR.Immediate)) return VkPresentModeKHR.Immediate;
        return VkPresentModeKHR.Fifo;
    }

    /// <summary>
    /// The swapchain extent. The surface's current extent when it fixes one (Windows, X11); otherwise (Wayland, the
    /// headless surface) the window's pixel size, clamped to the surface's limits. (0, 0) means there is nothing to draw
    /// to (minimised): no swapchain until it grows again.
    /// </summary>
    public static (uint Width, uint Height) Extent(in VkSurfaceCapabilitiesKHR caps, int pixelWidth, int pixelHeight)
    {
        if (caps.currentExtent.width != uint.MaxValue) return (caps.currentExtent.width, caps.currentExtent.height);
        if (pixelWidth <= 0 || pixelHeight <= 0) return (0, 0);
        return (Math.Clamp((uint)pixelWidth, caps.minImageExtent.width, Math.Max(caps.minImageExtent.width, caps.maxImageExtent.width)),
            Math.Clamp((uint)pixelHeight, caps.minImageExtent.height, Math.Max(caps.minImageExtent.height, caps.maxImageExtent.height)));
    }

    /// <summary>One image more than the minimum (so the CPU never waits on the presentation engine), within the maximum (0: none).</summary>
    public static uint ImageCount(uint min, uint max) => max == 0 ? min + 1 : Math.Min(min + 1, max);

    /// <summary>
    /// The surface format: 8-bit BGRA or RGBA UNORM in sRGB non-linear colour space, as the engine writes display values
    /// itself (the v1 swapchain is <c>Rgba8</c>, D-073); otherwise the first format offered.
    /// </summary>
    /// <returns>The index into <paramref name="available"/>, or -1 when it is empty.</returns>
    public static int Format(ReadOnlySpan<VkSurfaceFormatKHR> available)
    {
        for (var i = 0; i < available.Length; i++)
            if (available[i].format is VkFormat.B8G8R8A8Unorm or VkFormat.R8G8B8A8Unorm && available[i].colorSpace == VkColorSpaceKHR.SrgbNonLinear)
                return i;
        return available.Length > 0 ? 0 : -1;
    }
}
