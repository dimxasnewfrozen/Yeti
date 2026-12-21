using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The window's swapchain (design D4, Synchronization): created from <see cref="SwapchainPolicy"/>'s choices, re-created
/// when the window's size or vsync changes or the presentation engine says it is out of date, and absent while the window
/// is minimised. Each image has its own present semaphore (the semaphore-reuse rule: a binary semaphore a present waits
/// on may be signalled again only once that image is acquired again); acquire semaphores belong to the frame slots.
/// </summary>
internal sealed unsafe class VulkanSwapchain : IDisposable
{
    private readonly VulkanDevice _device;
    private readonly IVulkanWindow _window;
    private VkSurfaceFormatKHR _format;
    private bool _vsync;
    private bool _outOfDate;

    /// <summary>Makes the swapchain object for <paramref name="surface"/> (owned: destroyed with it); the first image set comes with the first frame.</summary>
    public VulkanSwapchain(VulkanDevice device, IVulkanWindow window, VkSurfaceKHR surface)
    {
        _device = device;
        _window = window;
        Surface = surface;
        _format = ChooseFormat();
    }

    /// <summary>The window's surface.</summary>
    public VkSurfaceKHR Surface { get; }

    /// <summary>The swapchain, or null while there is none (minimised, or before the first frame).</summary>
    public VkSwapchainKHR Handle { get; private set; }

    /// <summary>The images' format.</summary>
    public VkFormat Format => _format.format;

    /// <summary>The images' size.</summary>
    public VkExtent2D Extent { get; private set; }

    /// <summary>The present mode in use.</summary>
    public VkPresentModeKHR PresentMode { get; private set; }

    /// <summary>The images.</summary>
    public VkImage[] Images { get; private set; } = [];

    /// <summary>A colour view of each image.</summary>
    public VkImageView[] Views { get; private set; } = [];

    /// <summary>Each image's present semaphore (signalled by the frame's submit, waited on by the present).</summary>
    public VkSemaphore[] PresentSemaphores { get; private set; } = [];

    /// <summary>Times the swapchain was (re)created, for tests and the self-test.</summary>
    public int Generation { get; private set; }

    /// <summary>Marks the swapchain for re-creation before the next frame (out of date, or suboptimal).</summary>
    public void Invalidate() => _outOfDate = true;

    /// <summary>
    /// Makes sure there is a swapchain for a <paramref name="width"/>×<paramref name="height"/> pixel frame, re-creating
    /// it when the size, vsync or the surface changed. False when there is nothing to present to (minimised).
    /// </summary>
    public bool Ensure(int width, int height)
    {
        if (_window.Minimized) return false;
        var api = _device.InstanceApi;
        VkSurfaceCapabilitiesKHR caps;
        Check(api.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(_device.PhysicalDevice, Surface, &caps), "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        if (width <= 0 || height <= 0) (width, height) = _window.PixelSize;
        var (w, h) = SwapchainPolicy.Extent(caps, width, height);
        if (w == 0 || h == 0) return false;
        var vsync = _window.VSync;
        if (Handle.IsNotNull && !_outOfDate && vsync == _vsync && w == Extent.width && h == Extent.height) return true;
        Recreate(caps, w, h, vsync);
        return true;
    }

    private void Recreate(in VkSurfaceCapabilitiesKHR caps, uint width, uint height, bool vsync)
    {
        var api = _device.Api;
        // Resizes are rare, so wait for the GPU before replacing the images. The old swapchain is passed
        // as oldSwapchain, so the presentation engine can hand its resources over.
        _device.WaitIdle();
        ReleaseImages();

        uint modeCount = 0;
        _device.InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(_device.PhysicalDevice, Surface, &modeCount, null);
        Span<VkPresentModeKHR> modes = stackalloc VkPresentModeKHR[(int)Math.Max(1, modeCount)];
        fixed (VkPresentModeKHR* m = modes) _device.InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(_device.PhysicalDevice, Surface, &modeCount, m);
        PresentMode = SwapchainPolicy.PresentMode(vsync, modes[..(int)modeCount]);

        var old = Handle;
        var info = new VkSwapchainCreateInfoKHR
        {
            surface = Surface,
            minImageCount = SwapchainPolicy.ImageCount(caps.minImageCount, caps.maxImageCount),
            imageFormat = _format.format,
            imageColorSpace = _format.colorSpace,
            imageExtent = new VkExtent2D(width, height),
            imageArrayLayers = 1,
            // Copies and blits into the window (screenshots read back from it) as well as rendering.
            imageUsage = VkImageUsageFlags.ColorAttachment | (caps.supportedUsageFlags & (VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst)),
            imageSharingMode = VkSharingMode.Exclusive,
            preTransform = caps.currentTransform,
            compositeAlpha = (caps.supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.Opaque) != 0 ? VkCompositeAlphaFlagsKHR.Opaque : FirstBit(caps.supportedCompositeAlpha),
            presentMode = PresentMode,
            clipped = true,
            oldSwapchain = old,
        };
        VkSwapchainKHR handle;
        Check(api.vkCreateSwapchainKHR(&info, &handle), "vkCreateSwapchainKHR");
        if (old.IsNotNull) api.vkDestroySwapchainKHR(old);
        Handle = handle;
        Extent = new VkExtent2D(width, height);
        _vsync = vsync;
        _outOfDate = false;
        Generation++;

        uint count = 0;
        api.vkGetSwapchainImagesKHR(handle, &count, null);
        var images = new VkImage[count];
        fixed (VkImage* p = images) api.vkGetSwapchainImagesKHR(handle, &count, p);
        Images = images;
        Views = new VkImageView[count];
        PresentSemaphores = new VkSemaphore[count];
        for (var i = 0; i < count; i++)
        {
            var view = new VkImageViewCreateInfo
            {
                image = images[i],
                viewType = VkImageViewType.Image2D,
                format = _format.format,
                components = VkComponentMapping.Identity,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            VkImageView v;
            Check(api.vkCreateImageView(&view, &v), "vkCreateImageView (swapchain)");
            Views[i] = v;
            var semaphoreInfo = new VkSemaphoreCreateInfo();
            VkSemaphore s;
            Check(api.vkCreateSemaphore(&semaphoreInfo, &s), "vkCreateSemaphore (present)");
            PresentSemaphores[i] = s;
        }
    }

    private VkSurfaceFormatKHR ChooseFormat()
    {
        var api = _device.InstanceApi;
        uint count = 0;
        api.vkGetPhysicalDeviceSurfaceFormatsKHR(_device.PhysicalDevice, Surface, &count, null);
        var formats = new VkSurfaceFormatKHR[count];
        fixed (VkSurfaceFormatKHR* p = formats) api.vkGetPhysicalDeviceSurfaceFormatsKHR(_device.PhysicalDevice, Surface, &count, p);
        var index = SwapchainPolicy.Format(formats);
        if (index < 0) throw new InvalidOperationException("The window's Vulkan surface offers no format.");
        return formats[index];
    }

    private static VkCompositeAlphaFlagsKHR FirstBit(VkCompositeAlphaFlagsKHR flags) => (VkCompositeAlphaFlagsKHR)((int)flags & -(int)flags);

    private void ReleaseImages()
    {
        var api = _device.Api;
        foreach (var view in Views) api.vkDestroyImageView(view);
        foreach (var semaphore in PresentSemaphores) api.vkDestroySemaphore(semaphore);
        Views = [];
        PresentSemaphores = [];
        Images = [];
    }

    private static void Check(VkResult result, string call)
    {
        if (result != VkResult.Success) throw new InvalidOperationException($"{call} failed: {result}");
    }

    /// <inheritdoc />
    /// <remarks>The device has waited for the GPU; destroys the images' views and semaphores, the swapchain and the surface.</remarks>
    public void Dispose()
    {
        ReleaseImages();
        if (Handle.IsNotNull) _device.Api.vkDestroySwapchainKHR(Handle);
        Handle = default;
        _device.InstanceApi.vkDestroySurfaceKHR(Surface);
    }
}
