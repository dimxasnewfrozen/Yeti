using Yeti.Backend.Sdl3;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The window the native device presents to: what the swapchain needs from it, and nothing of SDL (design D10: the
/// window, input and surface stay SDL3's). Tests make devices without one.
/// </summary>
internal interface IVulkanWindow
{
    /// <summary>The instance extensions the window's surface needs.</summary>
    string[] InstanceExtensions();

    /// <summary>Creates the window's <c>VkSurfaceKHR</c> on <paramref name="instance"/>.</summary>
    ulong CreateSurface(nint instance);

    /// <summary>The drawable size in pixels (0×0 while minimised).</summary>
    (int Width, int Height) PixelSize { get; }

    /// <summary>Whether the player wants vsync now (it may change while running).</summary>
    bool VSync { get; }

    /// <summary>Whether the window is minimised (nothing to present).</summary>
    bool Minimized { get; }

    /// <summary>The multisample count asked for the window's back buffer (0 or 1: none).</summary>
    int MsaaSamples { get; }
}

/// <summary>The SDL3 window (<see cref="Sdl3WindowSurface"/>) as the native device's window.</summary>
internal sealed class Sdl3VulkanWindow(Sdl3WindowSurface window) : IVulkanWindow
{
    /// <inheritdoc />
    public string[] InstanceExtensions() => Sdl3VulkanSurface.InstanceExtensions();

    /// <inheritdoc />
    public ulong CreateSurface(nint instance) => Sdl3VulkanSurface.Create(window, instance);

    /// <inheritdoc />
    public (int Width, int Height) PixelSize => Sdl3VulkanSurface.PixelSize(window);

    /// <inheritdoc />
    public bool VSync => window.VSync;

    /// <inheritdoc />
    public bool Minimized => window.Minimized;

    /// <inheritdoc />
    public int MsaaSamples => window.MsaaSamples;
}
