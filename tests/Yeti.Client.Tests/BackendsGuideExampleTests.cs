using Yeti.Backend.Vulkan;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// The M23 native Vulkan examples from docs/guides/backends.md, compiled so the guide stays correct. Nothing opens a
/// window: the configs are only built and checked.
/// </summary>
public class BackendsGuideExampleTests
{
    [Fact]
    public void Backends_guide_native_vulkan_examples_compile()
    {
        // backends.md: Choosing it.
        var config = new WindowConfig
        {
            Width = 1280,
            Height = 720,
            Backend = VulkanBackend.Create(), // native Vulkan; falls back to SDL3's device below the baseline
        };
        Assert.Equal("vulkan", config.Backend!.Name);

        // backends.md: the settings menu registration.
        var settings = new GraphicsSettingsPlugin { Backends = { ["vulkan"] = VulkanBackend.Create } };
        Assert.NotNull(settings);

        // backends.md: Settings, with the documented defaults.
        Assert.Equal(512, config.GpuTimestampsPerFrame);
        Assert.Equal(16384, config.GpuHeapTextures);
        Assert.Equal(256, config.GpuHeapSamplers);
        Assert.Equal(4096, config.GpuHeapBuffers);
        var large = new WindowConfig
        {
            Backend = VulkanBackend.Create(),
            GpuTimestampsPerFrame = 1024,  // a frame with more than 256 timed passes
            GpuHeapTextures = 32768,       // a very large open world
        };
        Assert.Equal(1024, large.GpuTimestampsPerFrame);
        Assert.Equal(32768, large.GpuHeapTextures);
    }
}
