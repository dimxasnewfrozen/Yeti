using System.Runtime.CompilerServices;
using Yeti.Backend;

namespace Yeti.Client;

/// <summary>
/// The engine's default client backend, the one factory everything that needs it goes through (M23b B0a, D-077 Q4):
/// <see cref="ClientPlugin"/> when <c>WindowConfig.Backend</c> is null, the CPU importers loaders use without a plugin
/// (<c>GpuInterop.Importers</c>), and the backends <see cref="Yeti.Graphics.ClientBackends"/> registers.
/// <list type="bullet">
/// <item><b>Windows and Linux:</b> native Vulkan (<c>VulkanBackend.Create()</c>). Below its baseline, or without a Vulkan
/// driver, it logs why and runs on SDL3's device on the same window.</item>
/// <item><b>macOS:</b> SDL3 (Metal); MoltenVK lacks the native tier's features.</item>
/// </list>
/// raylib (OpenGL 3.3, frozen) is used only when a game asks for it (<c>RaylibBackend.Create()</c>).
/// </summary>
internal static class DefaultBackend
{
    /// <summary>The default backend's name on this OS: <c>"vulkan"</c>, or <c>"sdl3"</c> on macOS.</summary>
    public static string Name => OperatingSystem.IsMacOS() ? Yeti.Graphics.ClientBackends.Sdl3 : Yeti.Graphics.ClientBackends.Vulkan;

    /// <summary>
    /// Creates the default backend. Never inlined, so an app that picks another backend doesn't load the default's
    /// assemblies for it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ClientBackend Create() => OperatingSystem.IsMacOS() ? Backend.Sdl3.Sdl3Backend.Create() : Backend.Vulkan.VulkanBackend.Create();

    /// <summary>The SDL3 backend (registered by name for the graphics settings).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ClientBackend CreateSdl3() => Backend.Sdl3.Sdl3Backend.Create();

    /// <summary>The native Vulkan backend (registered by name for the graphics settings).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ClientBackend CreateVulkan() => Backend.Vulkan.VulkanBackend.Create();

    /// <summary>The raylib backend (OpenGL 3.3, frozen; registered by name for the graphics settings).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ClientBackend CreateRaylib() => Backend.Raylib.RaylibBackend.Create();
}
