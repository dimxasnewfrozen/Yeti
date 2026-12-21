namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23 A6 (D-077 A5, answer 4; rule 10): the native backend's bindless heap sizes are public <see cref="WindowConfig"/>
/// settings with documented defaults, and the client runner hands them (and the other device settings) to the device.
/// </summary>
public class HeapSettingsTests
{
    [Fact]
    public void The_defaults_are_the_documented_sizes()
    {
        var config = new WindowConfig();

        Assert.Equal((16384, 256, 4096), (config.GpuHeapTextures, config.GpuHeapSamplers, config.GpuHeapBuffers));
        Assert.Equal((WindowConfig.DefaultGpuHeapTextures, WindowConfig.DefaultGpuHeapSamplers, WindowConfig.DefaultGpuHeapBuffers),
            (config.GpuHeapTextures, config.GpuHeapSamplers, config.GpuHeapBuffers));
    }

    [Fact]
    public void The_runner_passes_the_heap_sizes_to_the_device()
    {
        var config = new WindowConfig { GpuHeapTextures = 1000, GpuHeapSamplers = 32, GpuHeapBuffers = 64, GpuTimestampsPerFrame = 1024, ShaderCacheDirectory = "" };

        var options = ClientRunner.DeviceOptionsFor(config, "Game");

        Assert.Equal((1000, 32, 64), (options.HeapTextures, options.HeapSamplers, options.HeapBuffers));
        Assert.Equal((1024, "", "Game"), (options.TimestampsPerFrame, options.ShaderCacheDirectory, options.AppName));
    }

    [Fact]
    public void Settings_from_the_player_keep_the_heap_sizes()
    {
        var config = new WindowConfig { GpuHeapTextures = 2048 };

        var applied = config.With(new Yeti.Graphics.GraphicsSettings { VSync = false });

        Assert.Equal(2048, applied.GpuHeapTextures);
    }
}
