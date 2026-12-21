using SDL3;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23 A5 (D-077; docs/design/native-vulkan.md D3, D4): the bindless heap and shader interface v2 on SDL_gpu through the
/// portable adapter: the bindless self-test (8 heap textures by non-uniform index in one draw on the adapter's units, push
/// constants and frame constants as v1 block members, standard depth, a heap kernel with its buffer at the pass's write
/// slot; device addresses and slot reuse are the full tier's) on a real SDL3 device. Skipped where SDL can't create one.
/// </summary>
[Collection(Sdl3DeviceCollection.Name)]
public class Sdl3BindlessDeviceTests
{
    [Fact]
    public void The_bindless_self_test_passes_through_the_portable_adapter()
    {
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("DISPLAY") == null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") == null
            && Environment.GetEnvironmentVariable("SDL_VIDEO_DRIVER") == null)
            SDL.SetHint(SDL.Hints.VideoDriver, "offscreen");
        Assert.SkipUnless(SDL.InitSubSystem(SDL.InitFlags.Video), "SDL3 has no video driver here: " + SDL.GetError());
        Sdl3GpuDevice device;
        try
        {
            device = new Sdl3GpuDevice(SdlGpu.Create(0, debug: true), null, new DeviceOptions(Debug: true, ShaderCacheDirectory: ""));
        }
        catch (InvalidOperationException e)
        {
            SDL.QuitSubSystem(SDL.InitFlags.Video);
            Assert.Skip("No SDL3 GPU device here: " + e.Message);
            throw; // unreachable: Skip throws
        }
        try
        {
            var v2 = GpuDevice2.For(device);
            Assert.Equal((GpuTier.Portable, ShaderInterface2.PortableTextures, PushConstants.Bytes), (v2.Caps2.Tier, v2.Caps2.HeapTextures, v2.Caps2.MaxPushConstantBytes));

            var result = BindlessSelfTest.Execute(v2, 64, 64);

            Assert.True(result.Passed, result.Report);
            Assert.Contains("8 heap textures by non-uniform index", result.Report, StringComparison.Ordinal);
            Assert.Contains("kernel: a compute shader read a texture and wrote a buffer by heap index", result.Report, StringComparison.Ordinal);
            Assert.Contains("device address: buffer addresses are the full tier's (skipped)", result.Report, StringComparison.Ordinal);
        }
        finally
        {
            device.Dispose();
            SDL.QuitSubSystem(SDL.InitFlags.Video);
        }
    }
}
