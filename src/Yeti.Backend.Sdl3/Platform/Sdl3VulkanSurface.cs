using SDL3;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// SDL's Vulkan window-system integration for a device that brings its own <c>VkInstance</c> (M23, D-077 design D10:
/// the native Vulkan backend). SDL picks the platform's surface extension (<c>VK_KHR_win32_surface</c>,
/// <c>VK_KHR_xlib_surface</c>/<c>wayland</c>, or <c>VK_EXT_headless_surface</c> on SDL's offscreen driver in CI), so
/// the native backend never names a window system. SDL types stay inside this backend; the handles are plain numbers.
/// </summary>
/// <remarks>Main thread only, after the window exists (it was created with <c>SDL_WINDOW_VULKAN</c>).</remarks>
internal static class Sdl3VulkanSurface
{
    /// <summary>The instance extensions SDL needs for window surfaces (<c>SDL_Vulkan_GetInstanceExtensions</c>), or empty when SDL has no Vulkan.</summary>
    public static string[] InstanceExtensions() => SDL.VulkanGetInstanceExtensions(out _) ?? [];

    /// <summary>
    /// Creates a <c>VkSurfaceKHR</c> for <paramref name="window"/> on <paramref name="instance"/> (a <c>VkInstance</c>
    /// made with <see cref="InstanceExtensions"/>) through <c>SDL_Vulkan_CreateSurface</c>. The caller destroys it with
    /// <c>vkDestroySurfaceKHR</c> before the instance.
    /// </summary>
    /// <exception cref="InvalidOperationException">SDL could not create the surface (its error is in the message).</exception>
    public static ulong Create(Sdl3WindowSurface window, nint instance)
    {
        if (window.Handle == 0) throw new InvalidOperationException("The Vulkan surface needs the window: create it first (IWindowSurface.Create).");
        if (!SDL.VulkanCreateSurface(window.Handle, instance, 0, out var surface))
            throw new InvalidOperationException("SDL3 could not create a Vulkan surface for the window: " + SDL.GetError());
        return (ulong)surface;
    }

    /// <summary>The window's drawable size in pixels (<c>SDL_GetWindowSizeInPixels</c>): the swapchain extent where the surface leaves it to the app (Wayland).</summary>
    public static (int Width, int Height) PixelSize(Sdl3WindowSurface window)
    {
        if (window.Handle == 0) return default;
        SDL.GetWindowSizeInPixels(window.Handle, out var w, out var h);
        return (w, h);
    }
}
