using Yeti.Backend.Sdl3;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The native Vulkan backend (Windows and Linux): an SDL3 window and input with Yeti's own Vulkan 1.3 device. The
/// default where the GPU meets its baseline; <c>WindowConfig.Backend = VulkanBackend.Create()</c> asks for it.
/// </summary>
/// <remarks>
/// Needs a GPU and driver with Vulkan 1.3, descriptor indexing, buffer device addresses and <c>drawIndirectCount</c>
/// (roughly NVIDIA Turing, AMD RDNA1, Intel Xe and newer). Below that, or without a Vulkan driver, the backend logs why
/// and falls back to the SDL3 backend's device on the same window, so the game still runs. The Vulkan loader comes with
/// the GPU driver and is not shipped. Audio, images, fonts, models and shaders work as on the SDL3 backend, and the
/// engine renders the same images from the same shader sources, with GPU timings in the profiler. See
/// the "Choosing a backend" guide.
/// </remarks>
public static class VulkanBackend
{
    /// <summary>Creates a native Vulkan backend for one app's <c>WindowConfig</c>.</summary>
    public static ClientBackend Create() => new VulkanClientBackend();
}

/// <summary>The native Vulkan <see cref="ClientBackend"/>: SDL3's platform with the native device (design D10).</summary>
internal sealed class VulkanClientBackend : ClientBackend
{
    /// <inheritdoc />
    public override string Name => "vulkan";

    /// <summary>SDL3's platform (window, input, clipboard, cursor; audio through raylib), with the native device factory.</summary>
    internal override IPlatform CreatePlatform() => new Sdl3Platform(Name, VulkanDeviceFactory.Create);

    /// <summary>SDL3's CPU importers (raylib's image and font decoders, C# glTF/OBJ, default font and meshes).</summary>
    internal override IAssetImporters? CreateImporters() => Sdl3Importers.Instance;
}
