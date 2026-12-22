using Yeti.Backend.Vulkan;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23b (D-077): the real probes behind the default backend's chain run on any machine without throwing, and agree
/// with each other where SDL could start its video: where a GPU meets the native baseline, SDL3's device can run too;
/// without Vulkan, neither can. In the SDL3 device collection, since the SDL probe starts SDL's video subsystem and
/// loads the GPU driver.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class BackendProbeTests
{
    [Fact]
    public void The_probes_never_throw_and_agree()
    {
        var native = VulkanSupport.Probe();
        Assert.False(string.IsNullOrEmpty(native.Reason));
        var (sdl3, reason) = Sdl3GpuSupport.Probe();
        Assert.False(string.IsNullOrEmpty(reason));
        var sdlAsked = !reason.Contains("video subsystem", StringComparison.Ordinal); // no display (a headless runner): SDL never got to the GPU
        if (native.Level == VulkanSupportLevel.Baseline && sdlAsked && !OperatingSystem.IsMacOS()) Assert.True(sdl3, reason);
        if (native.Level == VulkanSupportLevel.None && !OperatingSystem.IsMacOS()) Assert.False(sdl3, reason);
    }

    [Fact]
    public void The_default_backends_probe_keeps_its_instance_for_the_native_device_until_released()
    {
        // The M23b review: destroying the probe's instance unloads the drivers just before the device loads them again.
        Assert.False(VulkanSupport.HoldsProbeInstance);
        var native = VulkanSupport.Probe(keepInstance: true);
        try
        {
            Assert.Equal(native.Level == VulkanSupportLevel.Baseline, VulkanSupport.HoldsProbeInstance); // kept only when a native device comes next
        }
        finally
        {
            VulkanSupport.ReleaseProbeInstance();
        }
        Assert.False(VulkanSupport.HoldsProbeInstance);
        VulkanSupport.ReleaseProbeInstance(); // again: nothing to do
    }
}
