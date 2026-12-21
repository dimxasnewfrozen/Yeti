using SDL3;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23 A4 (D-077; docs/design/native-vulkan.md D3): the render graph on SDL_gpu through the generic portable adapter:
/// the graph self-test (transients, clear folding into load operations, culling, islands, depth conventions, dependent
/// dispatches split into one SDL compute pass each, no barriers, no timestamps) on a real SDL3 device. Skipped where SDL
/// can't create one.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class Sdl3GraphDeviceTests
{
    /// <summary>A real SDL_gpu device (debug, validation on where the driver has it), or a skip.</summary>
    private static Sdl3GpuDevice RealDevice()
    {
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("DISPLAY") == null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") == null
            && Environment.GetEnvironmentVariable("SDL_VIDEO_DRIVER") == null)
            SDL.SetHint(SDL.Hints.VideoDriver, "offscreen");
        Assert.SkipUnless(SDL.InitSubSystem(SDL.InitFlags.Video), "SDL3 has no video driver here: " + SDL.GetError());
        try
        {
            return new Sdl3GpuDevice(SdlGpu.Create(0, debug: true), null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
        }
        catch (InvalidOperationException e)
        {
            SDL.QuitSubSystem(SDL.InitFlags.Video);
            Assert.Skip("No SDL3 GPU device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
    }

    [Fact]
    public void The_render_graph_self_test_passes_through_the_portable_adapter()
    {
        var device = RealDevice();
        try
        {
            var v2 = GpuDevice2.For(device);
            Assert.IsType<PortableGpuDevice>(v2);
            Assert.Equal(GpuTier.Portable, v2.Caps2.Tier);
            Assert.False(v2.Caps2.Has(GpuFeatures2.Timestamps));

            var result = GraphSelfTest.Execute(v2, 64, 64);

            Assert.True(result.Passed, result.Report);
            Assert.Contains("split the pass into two v1 compute passes", result.Report, StringComparison.Ordinal);
        }
        finally
        {
            device.Dispose();
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }
    }
}
